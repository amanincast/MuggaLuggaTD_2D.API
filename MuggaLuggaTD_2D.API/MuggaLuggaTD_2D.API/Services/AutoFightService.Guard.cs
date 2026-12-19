using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The guards' half of auto mode (bases B3d, <see cref="GuardRules"/>): the day of a player's GUARD companies, played together with their
/// land's trouble in one order of time. <see cref="RegionTendingService"/> runs it under the realm's lock, as part of settling the land: a
/// trouble beaten frees its place and slot for the next from then, and one that comes calls a guard off the roads. Everything it pays is
/// saved in that one transaction, and a lost race is left to the lock, which runs the whole again.
/// </summary>
public partial class AutoFightService
{
    /// <summary>What playing the guards gave the settle it was part of.</summary>
    public sealed class GuardDay
    {
        public List<(TendedRegion Region, TroubleStanding Trouble)> Came { get; } = new();

        /// <summary>What got to the walls, and how it fared there.</summary>
        public List<TroubleEvent> Strikes { get; } = new();

        /// <summary>Trouble a guard beat, on the road or where it had settled.</summary>
        public List<(string RegionId, TroubleStanding Trouble, string Company, DateTime At)> Beaten { get; } = new();

        internal void Note(TroubleEvent moment)
        {
            if (moment.Strike == null) Came.Add((moment.Region, moment.Trouble));
            else Strikes.Add(moment);
        }

        /// <summary>Trouble that came to guarded land and is too strong for its guard.</summary>
        public List<(string RegionId, TroubleStanding Trouble, string Company, int Level)> Above { get; } = new();

        /// <summary>The companies under GUARD, as the day left them.</summary>
        public List<PlayerParty> Guards { get; } = new();

        /// <summary>Whether who guards, or who is steward, changed anywhere: what the land earns is to be rated again.</summary>
        public bool StampsChanged { get; set; }

        internal UserSaveData? Save { get; set; }
    }

    /// <summary>A day with guards in it: what <see cref="Day"/> has, and the land's side.</summary>
    private sealed class Watch
    {
        public required Day Day { get; init; }
        public required GuardDay Result { get; init; }
        public required Dictionary<string, TendedRegion> Tended { get; init; }
        /// <summary>The places the player has an open hunt on, and since when.</summary>
        public required Dictionary<string, DateTime> PlayerHunts { get; init; }
        /// <summary>Fights the player began, claimed or not: place and moment.</summary>
        public required List<(string SiteId, DateTime At)> PlayerFights { get; init; }
        public List<PlayerParty> Guards => Result.Guards;

        private readonly Dictionary<string, List<SiteSpec>> _places = new(StringComparer.Ordinal);

        /// <summary>The places of a region that may be hunted: the land itself doesn't change in a day's replay.</summary>
        public List<SiteSpec> PlacesOf(WorldRegionData region, RegionLayout layout) =>
            _places.TryGetValue(region.RegionId, out var known) ? known : _places[region.RegionId] = HuntRules.Places(region, layout).ToList();
    }

    /// <summary>How often a guard with nobody to send, or no way to its land, looks again: not at every read.</summary>
    internal static readonly TimeSpan LookAgain = TimeSpan.FromMinutes(1);

    /// <summary>Whether any of this player's guards has a step that has ended, or none begun.</summary>
    public static Task<bool> GuardsDueAsync(ApplicationDbContext context, Guid realm, string userId, DateTime now)
    {
        var looked = now - LookAgain;
        return context.PlayerParties.AnyAsync(p => p.GameInstanceId == realm && p.UserId == userId && p.AutoMode
            && p.AutoOrder == AutoOrder.Guard
            && (p.AutoStepEndsAt <= now
                || (p.AutoStepEndsAt == null && (p.AutoStatus == AutoStatus.Ready || p.AutoSettledAt == null || p.AutoSettledAt <= looked))));
    }

    /// <summary>
    /// Runs <paramref name="timeline"/> to <paramref name="now"/> with this player's guards in it, pays them, and stamps who guards each of
    /// their regions on <paramref name="world"/>. With no guards it is the timeline alone. Under the realm's lock only.
    /// </summary>
    public async Task<GuardDay> PlayGuardsAsync(Guid realm, string userId, JsonNode world, IReadOnlyList<WorldRegionData> regions,
        IEnumerable<TendedRegion> tended, TroubleTimeline timeline, DateTime now, KingdomTending seen)
    {
        var result = new GuardDay();
        await HoldCompaniesAsync(_context, realm, userId, autoOnly: true);
        await Concurrency.RefreshAsync<PlayerParty>(_context, p => p.GameInstanceId == realm && p.UserId == userId);
        var companies = await _context.PlayerParties
            .Where(p => p.GameInstanceId == realm && p.UserId == userId && p.AutoMode && p.AutoOrder != AutoOrder.None).ToListAsync();

        // ROAM and PATROL ended when GUARD came: what still runs one (a Development realm of before) is its player's to lead.
        foreach (var old in companies.Where(p => p.AutoOrder != AutoOrder.Guard)) HandBack(old);
        result.Guards.AddRange(companies.Where(p => p.AutoOrder == AutoOrder.Guard).OrderBy(p => p.Id));

        if (result.Guards.Count == 0)
        {
            while (timeline.Advance(now) is { } only) result.Note(only);
            result.StampsChanged = StampGuards(world, regions, userId, result);
            return result;
        }

        // Goods gathered since the last read arrive first, so a larder that has been restocked feeds them.
        if (_hiring != null) await _hiring.SettleAllAsync(realm, regions, now, userId);

        var (day, save) = await OpenDayAsync(realm, userId, now, world, regions,
            result.Guards.Where(p => p.AutoGuardSince != null && p.AutoRegionId != null).Select(p => p.AutoRegionId!));
        day.Paid = seen.IsPaidAt;
        result.Save = save;
        var since = now - AutoFightRules.MaximumReplay - GuardRules.PlayerHolds;
        var watch = new Watch
        {
            Day = day,
            Result = result,
            Tended = tended.ToDictionary(t => t.Region.RegionId, StringComparer.Ordinal),
            PlayerHunts = (await _context.RegionHunts.AsNoTracking()
                .Where(h => h.GameInstanceId == realm && h.UserId == userId && h.State == HuntState.Open && h.SiteId != null)
                .Select(h => new { h.SiteId, h.OpenedAt }).ToListAsync())
                .GroupBy(h => h.SiteId!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Min(h => h.OpenedAt ?? DateTime.MinValue), StringComparer.Ordinal),
            PlayerFights = (await _context.PveRuns.AsNoTracking()
                .Where(r => r.GameInstanceId == realm && r.UserId == userId && r.StartedAt > since)
                .Select(r => new { r.LocationId, r.StartedAt }).ToListAsync())
                .Select(r => (r.LocationId, DateTime.SpecifyKind(r.StartedAt, DateTimeKind.Utc))).ToList(),
        };

        Play(watch, timeline, now);

        foreach (var party in watch.Guards)
        {
            party.AutoSettledAt = now;
            party.UpdatedAt = now;
        }
        await _context.SaveChangesAsync();
        await PayDayAsync(day);
        if (_quests != null) await RecordQuestDeedsAsync(day);
        LogDay(day, watch.Guards.Count);

        result.StampsChanged = StampGuards(world, regions, userId, result);
        return result;
    }

    /// <summary>The guards' steps and the land's trouble, each at its moment, the earliest first.</summary>
    private void Play(Watch watch, TroubleTimeline timeline, DateTime now)
    {
        var floor = now - AutoFightRules.MaximumReplay;
        foreach (var party in watch.Guards)
        {
            // Nobody to send, or no way there: it looks again each time, as a siege ends or a hero comes home with no word to it.
            if (IsStep(party.AutoStatus) && party.AutoStepEndsAt != null)
            {
                Reserve(watch, party, true);
                continue;
            }
            var from = party.AutoStatus == AutoStatus.Ready ? party.AutoSettledAt ?? now : now;
            party.AutoStatus = AutoStatus.Ready;
            DecideGuard(party, watch, from < floor ? floor : from > now ? now : from);
        }

        // Bounded however many companies and however long: 12 of them for 48 hours is some 6,000 steps.
        for (int turns = 0; turns < 50000; turns++)
        {
            var next = watch.Guards.Where(p => IsStep(p.AutoStatus) && p.AutoStepEndsAt <= now)
                .OrderBy(p => p.AutoStepEndsAt).ThenBy(p => p.Id).FirstOrDefault();
            var until = next == null ? now : next.AutoStepEndsAt!.Value < floor ? floor : next.AutoStepEndsAt.Value;

            // At one moment a guard's step ends first: a fight won as the march ends is won (TroubleTimeline).
            if (timeline.Advance(until, upTo: next != null) is { } moment)
            {
                watch.Result.Note(moment);
                if (moment.Strike == null) Called(watch, moment.Region.Region.RegionId, moment.Trouble, moment.At);
                continue;
            }
            if (next == null) return;
            FinishGuard(next, watch, until);
            if (!IsStep(next.AutoStatus)) DecideGuard(next, watch, until);
        }
        // Never reached; the timeline is still owed its end.
        while (timeline.Advance(now) is { } rest) watch.Result.Note(rest);
    }

    /// <summary>Trouble has come: a company walking that land's roads and up to it goes at once. Its guard not being up to it is told.</summary>
    private void Called(Watch watch, string regionId, TroubleStanding trouble, DateTime at)
    {
        foreach (var party in watch.Guards.Where(p => p.AutoRegionId == regionId && p.AutoStatus == AutoStatus.Patrolling).ToList())
        {
            if (!GuardRules.CanTake(LevelOf(party, watch.Day), trouble)) continue;
            var begun = party.AutoStepEndsAt!.Value - GuardRules.Stint;
            party.AutoStatus = AutoStatus.Ready;
            party.AutoStepEndsAt = null;
            DecideGuard(party, watch, at > begun ? at : begun);
        }
        if (GuardOf(watch.Guards, regionId) is { } guard && LevelOf(guard, watch.Day) is var level && !GuardRules.CanTake(level, trouble))
            watch.Result.Above.Add((regionId, trouble, guard.Name, level));
    }

    /// <summary>The company that guards a region: the first of those under orders there to have arrived.</summary>
    public static PlayerParty? GuardOf(IEnumerable<PlayerParty> companies, string regionId) =>
        companies.Where(p => p.AutoMode && p.AutoOrder == AutoOrder.Guard && p.AutoRegionId == regionId && p.AutoGuardSince != null)
            .OrderBy(p => p.AutoGuardSince).ThenBy(p => p.Id).FirstOrDefault();

    /// <summary>What a guard does next, from <paramref name="t"/>: rest, get there, see off trouble, hunt, or walk the roads.</summary>
    private void DecideGuard(PlayerParty party, Watch watch, DateTime t)
    {
        var day = watch.Day;
        party.AutoTargetTroubleId = null;
        var fighters = FightersOf(party, day);
        if (fighters.Count == 0) { Stop(party, AutoStatus.NobodyFree); return; }

        var recovers = fighters.Select(id => day.Bloodied.TryGetValue(id, out var until) ? until : DateTime.MinValue).Max();
        if (recovers > t)
        {
            party.AutoStatus = AutoStatus.Resting;
            party.AutoStepEndsAt = recovers;
            return;
        }

        if (party.AutoRegionId == null || !day.Regions.TryGetValue(party.AutoRegionId, out var region)
            || GuardRules.WhyNotGuard(region, day.UserId) != null)
        {
            // Its land's end ends its order (GuardEndings); this is only for an order nobody ended.
            Stop(party, AutoStatus.RegionLost);
            return;
        }

        var layout = day.LayoutOf(region);
        var keep = layout.Sites.FirstOrDefault(s => s.Type == LocationType.Castle) ?? layout.Sites.FirstOrDefault();
        if (keep == null) { Stop(party, AutoStatus.NothingToFight); return; }
        if (!string.Equals(party.RegionId, region.RegionId, StringComparison.Ordinal) || string.IsNullOrEmpty(party.SiteId))
        {
            if (!Walk(party, day, keep, t)) { Stop(party, AutoStatus.NothingToFight); return; }
            if (party.AutoStatus == AutoStatus.Walking) { Reserve(watch, party, true); return; }
        }

        // It is here: from now until it leaves it keeps the land, whatever else it does.
        if (party.AutoGuardSince == null)
        {
            party.AutoGuardSince = t;
            // What its steward gives the land counts from here, not from the next settle.
            if (watch.Tended.TryGetValue(party.AutoRegionId!, out var taken)) Stamp(taken.Region, watch.Result);
        }
        day.Patrolled.Add(region.RegionId);

        int level = AutoFightRules.CompanyLevel(fighters.Select(id => day.Levels.TryGetValue(id, out var l) ? l : 1));
        if (GoToTrouble(party, watch, region, layout, level, t)) return;
        if (day.Paid(t) && GoHunting(party, watch, region, layout, level, t)) return;

        if (!string.Equals(party.SiteId, keep.SiteId, StringComparison.Ordinal) && Walk(party, day, keep, t)
            && party.AutoStatus == AutoStatus.Walking) { Reserve(watch, party, true); return; }
        party.AutoTargetSiteId = party.SiteId;
        party.AutoStatus = AutoStatus.Patrolling;
        party.AutoStepEndsAt = t + GuardRules.Stint;
    }

    private bool GoToTrouble(PlayerParty party, Watch watch, WorldRegionData region, RegionLayout layout, int level, DateTime t)
    {
        if (!watch.Tended.TryGetValue(region.RegionId, out var land)) return false;
        var free = land.State.Troubles.Where(x => !PlayerHolds(watch, x, t)
            && !watch.Guards.Any(o => o != party && o.AutoRegionId == party.AutoRegionId && o.AutoTargetTroubleId == x.Id && IsStep(o.AutoStatus)));
        var trouble = GuardRules.NextTrouble(free, level, t,
            siteId => layout.FindSite(siteId) is { } site ? RoadTo(party, watch.Day, site, t)?.Duration : null);
        if (trouble == null) return false;

        party.AutoTargetTroubleId = trouble.Id;
        SetOut(party, watch, layout.FindSite(trouble.SiteId)!, t);
        return true;
    }

    private bool GoHunting(PlayerParty party, Watch watch, WorldRegionData region, RegionLayout layout, int level, DateTime t)
    {
        var day = watch.Day;
        var candidates = new List<AutoFightCandidate>();
        foreach (var place in watch.PlacesOf(region, layout))
        {
            if (!MayHunt(party, watch, region.RegionId, place.SiteId, t)) continue;
            // With no Hides it still hunts where none are eaten.
            if (!CanSpend(day, ProvisionRules.CostOfFight(place.Type))) continue;
            if (GuardRules.HuntLevel(level, place.Level) is not { } at || RoadTo(party, day, place, t) is not { } road) continue;
            candidates.Add(new AutoFightCandidate(place.SiteId, place.Type, at, road.Duration));
        }
        var nextId = AutoFightRules.NextSite(candidates, level, ReadRecent(party));
        if (nextId == null) return false;
        var next = layout.FindSite(nextId)!;
        // Out of Grain it has no place to choose, and goes on guarding.
        if (!Spend(day, ProvisionRules.CostOfFight(next.Type))) return false;
        SetOut(party, watch, next, t);
        return true;
    }

    /// <summary>Whether a guard may hunt a place then: no trouble has it, the player hunts elsewhere, and no other company of theirs is at it.</summary>
    private static bool MayHunt(PlayerParty party, Watch watch, string regionId, string siteId, DateTime at) =>
        !(watch.PlayerHunts.TryGetValue(siteId, out var opened) && opened <= at)
        && !(watch.Tended.TryGetValue(regionId, out var land) && land.State.Troubles.Any(x => x.SiteId == siteId))
        && !watch.Guards.Any(o => o != party && o.AutoTargetSiteId == siteId && o.AutoStatus is AutoStatus.Walking or AutoStatus.Fighting);

    /// <summary>
    /// A fight the player has begun against this trouble holds it for them, once, for <see cref="GuardRules.PlayerHolds"/>: on the road
    /// (<see cref="TroubleRoad"/>), or where it settled.
    /// </summary>
    private static bool PlayerHolds(Watch watch, TroubleStanding trouble, DateTime at)
    {
        if (trouble.IsHeldByPlayer(at)) return true;
        var fights = watch.PlayerFights.Where(f => f.SiteId == trouble.SiteId && f.At.Ticks >= trouble.SettlesAtUtcTicks).Select(f => f.At).ToList();
        return fights.Count > 0 && fights.Min() <= at && at < fights.Min() + GuardRules.PlayerHolds;
    }

    private static RoutePlan? RoadTo(PlayerParty party, Day day, SiteSpec site, DateTime t) =>
        string.Equals(site.SiteId, party.SiteId, StringComparison.Ordinal) ? RoutePlanHere : PlanTo(party, day, site, t);

    private static readonly RoutePlan RoutePlanHere = new(null!);

    private void SetOut(PlayerParty party, Watch watch, SiteSpec site, DateTime t)
    {
        party.AutoTargetSiteId = site.SiteId;
        var road = RoadTo(party, watch.Day, site, t)!;
        if (road.Duration <= TimeSpan.Zero)
        {
            BeginFight(party, watch.Day, site, t);
            HoldTrouble(party, watch);
        }
        else StartWalk(party, watch.Day, site, road, t);
        // Once it is under way, as a settle that begins here finds it.
        Reserve(watch, party, true);
    }

    /// <summary>A trouble a guard has begun to fight on the road goes no further until the fight ends.</summary>
    private static void HoldTrouble(PlayerParty party, Watch watch)
    {
        if (party.AutoTargetTroubleId is not { } id || party.AutoStepEndsAt is not { } ends) return;
        if (!watch.Tended.TryGetValue(SiteSpec.RegionIdOf(party.AutoTargetSiteId) ?? "", out var land)) return;
        if (land.State.Troubles.FirstOrDefault(x => x.Id == id) is { Judged: false } trouble) trouble.GuardUntilUtcTicks = ends.Ticks;
    }

    /// <summary>
    /// Keeps new trouble off the place a guard is bound for or fighting in, or lets it go again. Only then: a guard at rest still names the
    /// place it last fought in, and holding that would make the day depend on how often the land is settled.
    /// </summary>
    private static void Reserve(Watch watch, PlayerParty party, bool held)
    {
        if (party.AutoStatus is not (AutoStatus.Walking or AutoStatus.Fighting) || party.AutoTargetSiteId is not { } site) return;
        if (!watch.Tended.TryGetValue(SiteSpec.RegionIdOf(site) ?? "", out var land)) return;
        if (held) land.InUse.Add(site);
        else land.InUse.Remove(site);
    }

    /// <summary>Ends a guard's step at <paramref name="at"/>.</summary>
    private void FinishGuard(PlayerParty party, Watch watch, DateTime at)
    {
        var day = watch.Day;
        var status = party.AutoStatus;
        Reserve(watch, party, false);
        party.AutoStepEndsAt = null;
        party.AutoStatus = AutoStatus.Ready;

        switch (status)
        {
            case AutoStatus.Walking:
                if (party.AmbushAt != null && party.ArrivesAt is DateTime arrives && at < arrives)
                {
                    Ambushed(party, day, at);
                    if (party.AutoStatus == AutoStatus.Walking) Reserve(watch, party, true);
                    else party.AutoTargetTroubleId = null;
                    break;
                }
                Arrive(party, at);
                // No guard of any land yet: a walk begun under an older order only ends, and nothing was eaten for a fight at its end.
                if (party.AutoGuardSince != null && FindSite(day, party.AutoTargetSiteId) is { IsFightable: true } site && WorthFighting(party, watch, site, at))
                {
                    BeginFight(party, day, site, at);
                    HoldTrouble(party, watch);
                    Reserve(watch, party, true);
                }
                break;

            case AutoStatus.Fighting:
                party.State = CompanyState.Idle;
                if (FindSite(day, party.AutoTargetSiteId) is { } fought && WorthFighting(party, watch, fought, at)) FightOut(party, watch, fought, at);
                break;

            case AutoStatus.FallingBack:
                Arrive(party, at);
                break;
        }
    }

    /// <summary>Whether what it came for is still there to fight: the trouble stands and isn't the player's to fight now, or the place is free to hunt.</summary>
    private static bool WorthFighting(PlayerParty party, Watch watch, SiteSpec site, DateTime at)
    {
        var regionId = SiteSpec.RegionIdOf(site.SiteId) ?? "";
        if (party.AutoTargetTroubleId is not { } id) return MayHunt(party, watch, regionId, site.SiteId, at);
        return watch.Tended.TryGetValue(regionId, out var land) && land.State.Troubles.FirstOrDefault(x => x.Id == id) is { } trouble
            && !PlayerHolds(watch, trouble, at);
    }

    private void FightOut(PlayerParty party, Watch watch, SiteSpec site, DateTime at)
    {
        var regionId = SiteSpec.RegionIdOf(site.SiteId) ?? "";
        if (party.AutoTargetTroubleId is { } id)
        {
            var land = watch.Tended[regionId];
            var trouble = land.State.Troubles.First(x => x.Id == id);
            if (!SettleFight(party, watch.Day, site, trouble.Level, at, trouble.Kind)) return;
            TroubleRules.Clear(land.State, id, at, StewardBonusRules.UnrestDrop(land.Region));
            watch.Result.Beaten.Add((regionId, trouble, party.Name, at));
            return;
        }
        int level = GuardRules.HuntLevel(LevelOf(party, watch.Day), site.Level) ?? HuntRules.LevelOf(site.Level, HuntDifficulty.Easy);
        SettleFight(party, watch.Day, site, level, at, hunt: true);
    }

    private static int LevelOf(PlayerParty party, Day day) =>
        AutoFightRules.CompanyLevel(FightersOf(party, day).Select(id => day.Levels.TryGetValue(id, out var l) ? l : 1));

    // -----------------------------------------------------------------
    // The land's copy
    // -----------------------------------------------------------------

    /// <summary>
    /// Works out from the companies who guards each of the player's regions and who is its steward, and writes it on the map where it
    /// differs: the companies are the record, the map a copy, so a stamp gone stale mends itself here.
    /// </summary>
    private bool StampGuards(JsonNode world, IReadOnlyList<WorldRegionData> regions, string userId, GuardDay played)
    {
        bool changed = false;
        foreach (var region in regions.Where(r => r.IsOwnedByPlayer(userId)))
        {
            if (WorldRegionBlob.FindRegion(world, region.RegionId) is not { } node) continue;
            if (!Stamp(region, played)) return false;
            changed |= WorldRegionBlob.SetGuard(node, region.GuardId, region.StewardId, region.StewardClass, region.StewardLevel);
        }
        return changed;
    }

    /// <summary>Who guards this region and who is its steward, written on the copy in hand. False, and nothing written, when their save could not be read: they stay as they are, not struck off for it.</summary>
    private bool Stamp(WorldRegionData region, GuardDay played)
    {
        if (played.Guards.Count > 0 && played.Save == null) return false;
        CharacterSaveData? Hero(string id) => played.Save?.Characters?.FirstOrDefault(c => c?.Id == id);
        int Level(string id) => Hero(id) is { } hero ? (int)Math.Max(1, hero.Level) : 0;
        var guard = HordeRules.IsOverrun(region) ? null : GuardOf(played.Guards, region.RegionId);
        var steward = guard == null ? null
            : GuardRules.StewardOf(region, MarchingArmy.ReadIds(guard.CharacterIdsJson), guard.AutoStewardId, Level);
        region.GuardId = guard?.Id.ToString();
        region.StewardId = steward;
        region.StewardClass = steward == null ? null : StewardBonusRules.ClassOf(Hero(steward), _content.Signatures, _content.RecruitSheets);
        region.StewardLevel = steward == null ? 0 : Level(steward);
        return true;
    }

    /// <summary>The letters a returning player gets of what their guards did while they were away: one a company, not one a settle.</summary>
    public async Task<List<Letter>> AwayLettersAsync(Guid realm, string userId, DateTime from, DateTime until)
    {
        var written = new List<Letter>();
        if (_letters == null) return written;
        var guards = await _context.PlayerParties.AsNoTracking()
            .Where(p => p.GameInstanceId == realm && p.UserId == userId && p.AutoMode && p.AutoOrder == AutoOrder.Guard).Select(p => p.Id).ToListAsync();
        if (guards.Count == 0) return written;
        var reports = await _context.AutoFightReports.AsNoTracking()
            .Where(r => r.GameInstanceId == realm && r.UserId == userId && r.At > from && r.At <= until && guards.Contains(r.PartyId)
                // Its fights with trouble are in the trouble report (§4.1, "one report").
                && r.Trouble == null).ToListAsync();
        foreach (var company in reports.GroupBy(r => r.PartyId))
        {
            var last = company.Max(r => r.At);
            var (regionId, detail) = LetterOf(company.ToList());
            if (await _letters.AddAsync(realm, userId, LetterKind.AutoReport, last, $"auto:{company.Key}:{last.Ticks}", company.Key.ToString(), detail, regionId) is { } letter)
                written.Add(letter);
        }
        return written;
    }

    /// <summary>Clears what only GUARD uses on a company: read under no other order.</summary>
    internal static void EndGuard(PlayerParty party)
    {
        party.AutoStewardId = null;
        party.AutoGuardSince = null;
        party.AutoTargetTroubleId = null;
    }
}
