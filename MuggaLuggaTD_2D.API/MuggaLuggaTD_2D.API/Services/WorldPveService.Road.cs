using System.Text.Json;
using StateManagement.Models;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// A road of the Riftborn's world (design riftborn-world §6, Unity repo; next-direction #19). Each place of a region is a fight
/// of its own kind (the seat a Rift Lord's field), begun by a company abroad there, at the region's tier and step. To the client
/// it is a rift fight (the encounter in the begin's <c>rift</c> slot, with its site, key, land and step), but it is priced,
/// planned and paid here, never through a rift's empower: the strength is the land's.
///
/// <para>A fight begun and never won is a loss: given up or fallen (the client says so, <see cref="LoseRoadAsync"/>), or found
/// still open at the next begin. Each loss drops its region a step and, until the region is first freed, counts toward easing
/// that place. A begin sent again because its answer was lost is the same attempt, and no loss. Everything here runs under the
/// realm's lock, in the season.</para>
/// </summary>
public partial class WorldPveService
{
    /// <summary>What a road run was begun at, kept on the run (<see cref="PveRun.RiftbornJson"/>).</summary>
    public sealed record RoadRunData(int V, int Road, int Region, int Place, int Refill, int Step, int Eased)
    {
        public const int Version = 1;

        public static RoadRunData? Read(string? json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                var data = JsonSerializer.Deserialize<RoadRunData>(json, DropJson);
                return data != null && data.V == Version && data.Road >= 1 && data.Road <= RiftbornWorldRules.Roads
                       && data.Region >= 1 && data.Region <= RiftbornWorldRules.RegionsPerRoad
                       && data.Place >= 0 && data.Place < RiftbornWorldRules.Places ? data : null;
            }
            catch (JsonException) { return null; }
        }

        public string Write() => JsonSerializer.Serialize(this, DropJson);
    }

    /// <summary>A road place's land, the kind of fight it is, and the encounter the client is sent.</summary>
    public sealed record RoadFightOf(WorldRegionData Land, LocationType Type, RiftEncounterDto Encounter);

    /// <summary>What waits at a road place for this player: the same land for everyone on that road in that realm and season.</summary>
    public static RoadFightOf RoadEncounter(Guid gameInstanceId, int season, int road, int region, int place, int step, int eased)
    {
        var land = RiftbornWorldRules.RoadRegion(gameInstanceId.ToString(), season, road, region);
        string key = RiftbornWorldRules.FightKey(land), siteId = RiftbornWorldRules.PlaceId(road, region, place);
        var type = RegionGenerator.Generate(land).Sites.FirstOrDefault(s => s.SiteId == siteId)?.Type ?? RiftRules.SiteType;
        // The seat is fought as a Heart, so the client brings its Rift Lord; a held place as a Breach, with none.
        int asSite = place == RiftbornWorldRules.SeatIndex ? RiftRules.HeartIndex : 0;
        var encounter = new RiftEncounterDto(Guid.Empty, RiftKind.Great, asSite, land.RegionId,
            RiftbornWorldRules.RoadLevel(land.Tier, step, eased), RiftbornWorldRules.WaveTier, RiftRules.DonorBiome(key, land.Biome),
            RiftbornWorldRules.Modifiers(key, land.Tier), Empower: 0, SiteId: siteId, Key: key, Land: land.Biome, Step: step);
        return new RoadFightOf(land, type, encounter);
    }

    /// <summary>The kind of fight a road place is, from its region's layout (the seat a Portal's field).</summary>
    private async Task<LocationType> RoadTypeOfAsync(Guid gameInstanceId, string siteId)
    {
        if (!RiftbornWorldRules.TryParseRoadPlace(siteId, out int road, out int region, out int place)) return RiftRules.SiteType;
        int season = await RiftbornWorldService.SeasonAsync(_context, gameInstanceId);
        return RoadEncounter(gameInstanceId, season, road, region, place, 0, 0).Type;
    }

    /// <summary>The level a road win is priced at (§8: as a level 30 fight pays), whatever its land's level or easing.</summary>
    public const int RoadPriceLevel = 30;

    /// <summary>What a road win would pay, before the share per hero: priced at level 30, then the tier's and the step's tenths.</summary>
    private PvePayDto RoadPayOf(RiftEncounterDto encounter, LocationType type)
    {
        var r = Price(RoadPriceLevel, RiftbornWorldRules.WaveTier, type);
        int tier = RiftbornWorldRules.TierOf(RiftbornWorldRules.TryParseRoadPlace(encounter.SiteId, out _, out int region, out _) ? region : 1);
        return new PvePayDto(RiftbornWorldRules.Paid(r.Experience, tier, encounter.Step), RiftbornWorldRules.Paid(r.Gold, tier, encounter.Step),
            RunRewardCalculator.PlannedEnemies(RiftbornWorldRules.WaveTier, _content.RunTuning, type));
    }

    /// <summary>Opens a fight at a place of the player's road with the company the request names.</summary>
    public async Task<(PveOutcome Outcome, Guid RunId, RiftEncounterDto? Encounter)> BeginRoadAsync(
        Guid gameInstanceId, string userId, PveBeginRequest request)
    {
        if (!ContractMatches(request.SharedContractVersion, out var mismatch))
            return (mismatch, Guid.Empty, null);
        if (!RiftbornWorldRules.TryParseRoadPlace(request.SiteId, out int road, out int region, out int place))
            return (new PveOutcome(PveError.LocationNotFound, "There is no such place."), Guid.Empty, null);
        if (request.Empower != 0)
            return (new PveOutcome(PveError.NotPveTarget, "The Riftborn's own land can't be empowered: it is as strong as it is."), Guid.Empty, null);

        int season = await RiftbornWorldService.SeasonAsync(_context, gameInstanceId);
        int days = await RiftbornWorldService.SeasonLengthAsync(_context, gameInstanceId);

        // Sent again because its answer was lost: the same fight, and no loss.
        var resent = await SameAttemptAsync(gameInstanceId, userId, request);
        if (resent != null && RoadRunData.Read(resent.RiftbornJson) is { } was)
            return (new PveOutcome(PveError.None), resent.Id,
                RoadEncounter(gameInstanceId, season, was.Road, was.Region, was.Place, was.Step, was.Eased).Encounter);

        if (!await RiftbornWorldService.IsOpenAsync(_context, gameInstanceId, userId))
            return (new PveOutcome(PveError.NotPveTarget, "The Riftborn's world is not open to you: pass the trial at its gate first."), Guid.Empty, null);
        // A road given by this begin is told to the realm only by a path that saves it (#20): a refusal below drops it unsaved.
        bool given = await RiftbornWorldService.RoadOfAsync(_context, gameInstanceId, season, userId, give: false) == 0;
        int mine = await RiftbornWorldService.RoadOfAsync(_context, gameInstanceId, season, userId, give: true);
        if (mine != road)
            return (new PveOutcome(PveError.NotPveTarget, "That road is not yours. Each player walks the road they were given."), Guid.Empty, null);

        var (company, fighters, unready) = await BeyondTheGateAsync(gameInstanceId, userId, request.PartyId);
        if (company == null) return (unready!, Guid.Empty, null);

        var traveller = await RiftbornWorldService.TravellerAsync(_context, gameInstanceId, season, userId);
        var rows = await RiftbornWorldService.RegionsOfAsync(_context, traveller.Id, tracked: true);
        var now = DateTime.UtcNow;
        foreach (var row in rows.Values) RiftbornWorldService.Settle(row, days, now);

        // One fight open on the road at a time: any left open was lost. Only the road's: the gate's and the delve's are their own.
        // Not a fight together's: that is settled with the other player (CoopService), and a won one waits for its claim.
        var open = await _context.PveRuns.Where(r => r.GameInstanceId == gameInstanceId && r.UserId == userId && r.ClaimedAt == null
                                                     && r.CoopFightId == null && r.LocationId.StartsWith(RoadPlacePrefix)).ToListAsync();
        foreach (var lost in open)
        {
            if (RoadRunData.Read(lost.RiftbornJson) is { } data && data.Road == road)
                await CountRoadLossAsync(traveller, rows, data, days, lost.StartedAt, now);
            _context.PveRuns.Remove(lost);
        }

        // A region not yet open gets no row: only what the player could fight is written.
        bool regionOpen = RiftbornWorldRules.IsRegionOpen(region, RiftbornWorldService.FirstFreedMask(rows.Values));
        var here = regionOpen ? await RiftbornWorldService.RegionRowAsync(_context, traveller, region, days) : null;
        if (here != null) rows[region] = here;
        var why = RiftbornWorldRules.WhyNotRoadPlace(regionOpen, here?.Freed ?? 0, place);
        if (why != null || here == null)
        {
            await _context.SaveChangesAsync();   // the losses found stand, whatever is refused now
            if (given) await RiftbornWorldService.TellStarAsync(_context, _hub, gameInstanceId, season);
            return (new PveOutcome(PveError.NotPveTarget, why ?? "That land is not open to you yet."), Guid.Empty, null);
        }

        int eased = RiftbornWorldService.EasedAt(here, place);
        var fight = RoadEncounter(gameInstanceId, season, road, region, place, here.Step, eased);
        PartyService.ClearPurpose(company);

        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LocationId = request.SiteId,
            LocationType = (int)fight.Type,
            FighterIdsJson = MarchingArmy.WriteIds(fighters),
            StartedAt = now,
            AttemptKey = request.AttemptKey,
            FightLevel = fight.Encounter.Level,
            RiftbornJson = new RoadRunData(RoadRunData.Version, road, region, place, here.Refill, here.Step, eased).Write(),
        };

        // What the place drops is settled at its first begin in this refill and kept until it is won (§6.4).
        var plans = RoadPlansOf(here);
        bool settled = plans.TryGetValue(place, out var plan) && plan != null;
        if (!settled) plan = await PlanRoadDropsAsync(run, fight, place);
        if (!settled || Undrawn(plan!)) here.DropsJson = Keep(plans, place, plan!);
        StoreDrops(run, TopRarityRules.With(plan, await RoadTopAsync(here, run, fight, place, plan)));
        _context.PveRuns.Add(run);
        await _context.SaveChangesAsync();
        if (given) await RiftbornWorldService.TellStarAsync(_context, _hub, gameInstanceId, season);

        _logger.LogInformation("Road fight at {Site} opened by {User} with {Company} (run {RunId}, level {Level}, step {Step}, eased {Eased}, {Type}, refill {Refill}).",
            request.SiteId, userId, company.Name, run.Id, fight.Encounter.Level, here.Step, eased, fight.Type, here.Refill);
        return (new PveOutcome(PveError.None), run.Id, fight.Encounter);
    }

    /// <summary>
    /// The player's company beyond the Riftborn's gate and who of it fights, or why it can't. A fight together names the two
    /// <paramref name="heroes"/> of the company that go in.
    /// </summary>
    private Task<(PlayerParty? Company, List<string> Fighters, PveOutcome? Refusal)> BeyondTheGateAsync(Guid gameInstanceId,
        string userId, Guid? partyId, IReadOnlyCollection<string>? heroes = null) =>
        AbroadCompanyAsync(gameInstanceId, userId, partyId, OtherWorld.Riftborn, "the Riftborn's gate", heroes);

    /// <summary>The same for any world behind a gate: <paramref name="gate"/> is what a company goes through. Its heroes are of the world's level.</summary>
    private Task<(PlayerParty? Company, List<string> Fighters, PveOutcome? Refusal)> AbroadCompanyAsync(Guid gameInstanceId,
        string userId, Guid? partyId, OtherWorld world, string gate, IReadOnlyCollection<string>? heroes = null) =>
        AbroadCompanyAsync(_context, _logger, gameInstanceId, userId, partyId, world, gate, heroes);

    internal static async Task<(PlayerParty? Company, List<string> Fighters, PveOutcome? Refusal)> AbroadCompanyAsync(ApplicationDbContext context,
        ILogger logger, Guid gameInstanceId, string userId, Guid? partyId, OtherWorld world, string gate, IReadOnlyCollection<string>? heroes = null)
    {
        var none = new List<string>();
        var company = partyId == null ? null : await context.PlayerParties.FirstOrDefaultAsync(p =>
            p.Id == partyId.Value && p.GameInstanceId == gameInstanceId && p.UserId == userId);
        if (company == null)
            return (null, none, new PveOutcome(PveError.NoCompanyThere, $"Send a company through {gate} first."));
        if (!string.Equals(company.WorldId, OtherWorldRules.Key(world), StringComparison.Ordinal))
            return (null, none, new PveOutcome(PveError.NoCompanyThere, $"{company.Name} is not beyond {gate}."));
        if (company.State != CompanyState.Abroad)
            return (null, none, new PveOutcome(PveError.NoCompanyThere, $"{company.Name} is not ready to fight."));
        var fighters = MarchingArmy.ReadIds(company.CharacterIdsJson)
            .Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        if (heroes != null)
        {
            var notThese = CoopRules.WhyNotHeroes(heroes, fighters);
            if (notThese != null) return (null, none, new PveOutcome(PveError.FightersUnavailable, notThese));
            fighters = heroes.ToList();
        }
        var cannot = await PartyService.WhyCannotFightAsync(context, logger, null, gameInstanceId, userId, fighters, abroadMayFight: true)
                     ?? await PartyService.WhyTooLowAsync(context, logger, gameInstanceId, userId, OtherWorldRules.Info(world), fighters);
        return cannot == null ? (company, fighters, null) : (null, none, new PveOutcome(PveError.FightersUnavailable, cannot));
    }

    internal static readonly string RoadPlacePrefix = OtherWorldRules.Id(OtherWorld.Riftborn) + ":r";

    /// <summary>A road fight lost: its region a step weaker, and its place a loss nearer easing while the region was never freed.</summary>
    private async Task CountRoadLossAsync(RiftbornTraveller traveller, Dictionary<int, RiftbornRegion> rows, RoadRunData lost, int days,
        DateTime startedAt, DateTime endedAt)
    {
        // Given up before it was fought is no loss (Gate B): else begin-and-quit would ease a place and weaken its region for nothing.
        if ((endedAt - startedAt).TotalSeconds < LeastLossSeconds) return;
        if (!rows.TryGetValue(lost.Region, out var row))
        {
            row = await RiftbornWorldService.RegionRowAsync(_context, traveller, lost.Region, days);
            rows[lost.Region] = row;
        }
        // A fight of an earlier refill says nothing about this one.
        if (row.Refill != lost.Refill) return;
        int before = row.Step;
        row.Step = RiftbornWorldRules.StepAfterLoss(row.Step);
        if (row.FirstFreedAt == null) row.Losses = RiftbornWorldRules.WithLoss(row.Losses, lost.Place);
        // Plans rolled at a stronger step are not kept for a weaker fight: the places roll again at their next begin.
        if (row.Step != before) row.DropsJson = null;
    }

    /// <summary>How long a road fight must have gone on for its end to count as a loss.</summary>
    public const int LeastLossSeconds = 60;

    private static Dictionary<int, List<RunDrop>> RoadPlansOf(RiftbornRegion row) => PlansOf(row.DropsJson);

    /// <summary>A region's kept plans, place to plan: the road's and the Underworld's.</summary>
    private static Dictionary<int, List<RunDrop>> PlansOf(string? json)
    {
        if (string.IsNullOrEmpty(json)) return new();
        try { return JsonSerializer.Deserialize<Dictionary<int, List<RunDrop>>>(json, DropJson) ?? new(); }
        catch (JsonException) { return new(); }
    }

    /// <summary>A region's kept rolls for the rarities above Legendary, by refill and place.</summary>
    private static Dictionary<string, RunDrop?> TopRollsOf(string? json)
    {
        if (string.IsNullOrEmpty(json)) return new();
        try { return JsonSerializer.Deserialize<Dictionary<string, RunDrop?>>(json, DropJson) ?? new(); }
        catch (JsonException) { return new(); }
    }

    /// <summary>A road place's drops: as a fight of its kind and level, with the Rift Shards of a Great Rift's Breach, or its Heart at the seat.</summary>
    private async Task<List<RunDrop>> PlanRoadDropsAsync(PveRun run, RoadFightOf fight, int place)
    {
        var encounter = fight.Encounter;
        // Every piece is of the region's lowest gear tier or better (§8).
        int lowest = RiftbornWorldRules.LowestGearTier(fight.Land.Tier, encounter.Step);
        var plan = await PlanDropsAsync(run, encounter.Level, encounter.Tier, fight.Type, lowestTier: _ => lowest);
        plan.AddRange(RiftLoot.Roll(RiftKind.Great, encounter.SiteIndex, encounter.Level,
            RunRewardCalculator.PlannedEnemies(encounter.Tier, _content.RunTuning, fight.Type),
            WavePlan.Waves(_content.RunTuning, encounter.Tier), _content.DroppableItems, Random.Shared, lowest,
            await RealmRarities.OddsAsync(_context, run.GameInstanceId)));
        return plan;
    }

    /// <summary>
    /// The Riftforged piece this fight holds, or null (worlds-story §6.1): one roll a fight, made at the first begin here in this
    /// refill and written on the region, so a loss, a step down or a new start never rolls it again. A friend who helps
    /// (<paramref name="guest"/>) has a roll of their own there. The caller saves. None in a season from before the worlds' rarities.
    /// </summary>
    private async Task<RunDrop?> RoadTopAsync(RiftbornRegion here, PveRun run, RoadFightOf fight, int place, List<RunDrop> plan, bool guest = false)
    {
        if (await RealmRarities.OddsAsync(_context, run.GameInstanceId) != RarityOdds.Worlds) return null;
        var rolled = TopRollsOf(here.TopDropsJson);

        // The refill is in the key too: a roll of an earlier one never answers for this, whoever settled the region.
        string key = guest ? $"{here.Refill}:{place}:{run.UserId}" : $"{here.Refill}:{place}";
        if (rolled.TryGetValue(key, out var settled)) return settled;

        int tier = fight.Land.Tier, step = fight.Encounter.Step;
        bool hit = Random.Shared.NextDouble() < TopRarityRules.RiftbornChance(tier, step);
        var top = !hit ? null : TopRarityRules.Roll(plan, Enums.ItemRarityTypes.Riftforged, fight.Encounter.Level,
            RunRewardCalculator.PlannedEnemies(fight.Encounter.Tier, _content.RunTuning, fight.Type), _content.DroppableItems, Random.Shared,
            RiftbornWorldRules.LowestGearTier(tier, step));
        if (top != null) top.Draw = Random.Shared.NextDouble();   // settled with the roll, for a plan with no piece to take the place of
        rolled[key] = top;
        here.TopDropsJson = JsonSerializer.Serialize(rolled, DropJson);
        return top;
    }

    /// <summary>
    /// The player gave up or fell at a road place (the client says so; a fight never won is found at the next begin anyway). The
    /// run is closed, the loss counted, and nobody is Bloodied or taken. Under the realm's lock, in the season.
    /// </summary>
    public async Task<(PveOutcome Outcome, PveAbandonResponse? Response)> LoseRoadAsync(Guid gameInstanceId, string userId, Guid runId)
    {
        var run = await _context.PveRuns.FirstOrDefaultAsync(r => r.Id == runId && r.GameInstanceId == gameInstanceId && r.UserId == userId);
        if (run == null) return (new PveOutcome(PveError.RunNotFound, "No such run for this player."), null);
        if (run.ClaimedAt != null) return (new PveOutcome(PveError.RunAlreadyClaimed, "That run has already been settled."), null);
        // A fight together ends with its other player (CoopService), which counts the host's loss: a helper's run is no road of theirs.
        if (run.CoopFightId != null)
            return (new PveOutcome(PveError.CoopFight, "That fight has two players: leave it instead."), null);

        run.ClaimedAt = DateTime.UtcNow;
        await CountRoadLossOfAsync(run, run.ClaimedAt.Value);
        await _context.SaveChangesAsync();
        _logger.LogInformation("Road fight at {Site} lost by {User} (run {RunId}).", run.LocationId, userId, run.Id);
        return (new PveOutcome(PveError.None), new PveAbandonResponse(new List<BloodiedDto>()));
    }

    /// <summary>
    /// A road run ended lost at <paramref name="endedAt"/>, alone or as the host of two: its region a step weaker, as
    /// <see cref="CountRoadLossAsync"/> says, if the road is still the player's this season. Unsaved.
    /// </summary>
    internal async Task CountRoadLossOfAsync(PveRun run, DateTime endedAt)
    {
        if (RoadRunData.Read(run.RiftbornJson) is not { } data) return;
        int season = await RiftbornWorldService.SeasonAsync(_context, run.GameInstanceId);
        if (await RiftbornWorldService.RoadOfAsync(_context, run.GameInstanceId, season, run.UserId, give: false) != data.Road) return;
        int days = await RiftbornWorldService.SeasonLengthAsync(_context, run.GameInstanceId);
        var traveller = await RiftbornWorldService.TravellerAsync(_context, run.GameInstanceId, season, run.UserId);
        var rows = await RiftbornWorldService.RegionsOfAsync(_context, traveller.Id, tracked: true);
        foreach (var row in rows.Values) RiftbornWorldService.Settle(row, days, endedAt);
        await CountRoadLossAsync(traveller, rows, data, days, run.StartedAt, endedAt);
    }

    /// <summary>The host's side of a road fight together, checked: the company beyond the gate, who fights, and the fight as it stands.</summary>
    internal sealed record RoadLeg(PlayerParty Company, List<string> Fighters, RoadFightOf Fight);

    /// <summary>
    /// Whether this player may fight at a place of their own road now, with two heroes of a company beyond the gate (coop-fights #6):
    /// as a begin alone checks it, but writes nothing. A road not yet given is refused: the host walks the road they were given, and
    /// a fight together gives none. Open runs alone are left for the next begin alone to count.
    /// </summary>
    internal async Task<(PveOutcome Outcome, RoadLeg? Leg)> CheckRoadAsync(Guid gameInstanceId, string userId, string siteId, Guid? partyId,
        IReadOnlyCollection<string> heroes)
    {
        if (!RiftbornWorldRules.TryParseRoadPlace(siteId, out int road, out _, out _))
            return (new PveOutcome(PveError.LocationNotFound, "There is no such place."), null);
        if (!await RiftbornWorldService.IsOpenAsync(_context, gameInstanceId, userId))
            return (new PveOutcome(PveError.NotPveTarget, "The Riftborn's world is not open to you: pass the trial at its gate first."), null);
        int season = await RiftbornWorldService.SeasonAsync(_context, gameInstanceId);
        if (await RiftbornWorldService.RoadOfAsync(_context, gameInstanceId, season, userId, give: false) != road)
            return (new PveOutcome(PveError.NotPveTarget, "That road is not yours. Each player walks the road they were given."), null);

        var (company, fighters, unready) = await BeyondTheGateAsync(gameInstanceId, userId, partyId, heroes);
        if (company == null) return (unready!, null);

        var (fight, why, refill) = await NextRoadFightAsync(gameInstanceId, userId, siteId);
        if (fight == null) return (new PveOutcome(PveError.NotPveTarget, why ?? "That land is not open to you yet."), null);
        // A place won together in this refill is the host's to claim, or to win alone (Gate B, #6): never led again, so a win left
        // unclaimed can't pay a helper over and over while the place stays held.
        if ((await WonTogetherThisSeasonAsync(gameInstanceId, userId, siteId, asHost: true))
            .Any(r => RoadRunData.Read(r.RiftbornJson)?.Refill == refill))
            return (new PveOutcome(PveError.NotPveTarget, "You won this place with your party already. Claim it, or free it alone."), null);
        return (new PveOutcome(PveError.None), new RoadLeg(company, fighters, fight));
    }

    /// <summary>
    /// The fight a player would meet next at a place of their road, as a begin alone would find it (refills settled, their step and
    /// their easing there), or why it can't be fought. Reads only.
    /// </summary>
    internal async Task<(RoadFightOf? Fight, string? Why, int Refill)> NextRoadFightAsync(Guid gameInstanceId, string userId, string siteId)
    {
        if (!RiftbornWorldRules.TryParseRoadPlace(siteId, out int road, out int region, out int place)) return (null, "There is no such place.", 0);
        int season = await RiftbornWorldService.SeasonAsync(_context, gameInstanceId);
        int days = await RiftbornWorldService.SeasonLengthAsync(_context, gameInstanceId);
        var traveller = await _context.RiftbornTravellers.AsNoTracking().FirstOrDefaultAsync(t =>
            t.GameInstanceId == gameInstanceId && t.SeasonNumber == season && t.UserId == userId);
        if (traveller == null || traveller.Road != road) return (null, "That road is not yours.", 0);
        var rows = await RiftbornWorldService.RegionsOfAsync(_context, traveller.Id, tracked: false);
        var now = DateTime.UtcNow;
        foreach (var row in rows.Values) RiftbornWorldService.Settle(row, days, now);

        bool regionOpen = RiftbornWorldRules.IsRegionOpen(region, RiftbornWorldService.FirstFreedMask(rows.Values));
        rows.TryGetValue(region, out var here);
        // A region open but never fought has no row yet: as the one a begin would make.
        int freed = !regionOpen ? 0 : here?.Freed ?? RiftbornWorldRules.StartFreed(days);
        var why = RiftbornWorldRules.WhyNotRoadPlace(regionOpen, freed, place);
        if (why != null) return (null, why, 0);
        return (RoadEncounter(gameInstanceId, season, road, region, place, here?.Step ?? 0, RiftbornWorldService.EasedAt(here, place)), null,
            here?.Refill ?? 0);
    }

    /// <summary>
    /// A road run of a fight together, after <see cref="CheckRoadAsync"/>, both at the host's fight (<paramref name="hostFight"/>). The
    /// host's is begun on their region's row as alone (made if new, a refill settled), its plan settled there whole at the first begin
    /// in the refill and paid at their share. The helper's keeps the host's road, step and level for its claim's price, and
    /// nothing of theirs: no row, no road given, no plan kept. <paramref name="guestOf"/> is the host they help; null for the host.
    /// </summary>
    internal async Task<PveRun> OpenRoadForTwoAsync(Guid gameInstanceId, string userId, string siteId, RoadFightOf hostFight,
        List<string> fighters, PlayerParty? company, CoopFightOf coopFight, string? guestOf)
    {
        bool guest = guestOf != null;
        RiftbornWorldRules.TryParseRoadPlace(siteId, out int road, out int region, out int place);
        var now = DateTime.UtcNow;
        if (company != null) PartyService.ClearPurpose(company);

        var encounter = hostFight.Encounter;
        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LocationId = siteId,
            LocationType = (int)hostFight.Type,
            FighterIdsJson = MarchingArmy.WriteIds(fighters),
            StartedAt = now,
            FightLevel = encounter.Level,
            CoopFightId = coopFight.Id,
            CoopPlayers = coopFight.Players,
            CoopHeroes = coopFight.Heroes,
            CoopGuest = guest,
        };

        int season = await RiftbornWorldService.SeasonAsync(_context, gameInstanceId);
        int days = await RiftbornWorldService.SeasonLengthAsync(_context, gameInstanceId);
        List<RunDrop> plan;
        RunDrop? top = null;
        if (guest)
        {
            // Eased 0: the helper's claim prices at the run's own level (FightLevel), which is the host's, easing and all.
            run.RiftbornJson = new RoadRunData(RoadRunData.Version, road, region, place, 0, encounter.Step, 0).Write();
            // Their own plan is kept from their last try there together, while the host's fight is as strong: another host's place of the same
            // name is another fight.
            var (carried, carriedLevel) = await ReplaceOpenRunsCarryingAsync(gameInstanceId, userId, siteId, now, coop: true);
            plan = carried != null && carriedLevel == encounter.Level ? TopRarityRules.Without(carried) : await PlanRoadDropsAsync(run, hostFight, place);
            // Their own roll for the world's rarity is kept with the place, on the host's row (another player can be on the same road).
            var owner = await _context.RiftbornTravellers.FirstOrDefaultAsync(t => t.GameInstanceId == gameInstanceId && t.SeasonNumber == season && t.UserId == guestOf);
            if (owner != null)
            {
                var theirs = await RiftbornWorldService.RegionRowAsync(_context, owner, region, days);
                RiftbornWorldService.Settle(theirs, days, now);
                top = await RoadTopAsync(theirs, run, hostFight, place, plan, guest: true);
            }
        }
        else
        {
            var traveller = await RiftbornWorldService.TravellerAsync(_context, gameInstanceId, season, userId);
            var here = await RiftbornWorldService.RegionRowAsync(_context, traveller, region, days);
            RiftbornWorldService.Settle(here, days, now);
            run.RiftbornJson = new RoadRunData(RoadRunData.Version, road, region, place, here.Refill, here.Step,
                RiftbornWorldService.EasedAt(here, place)).Write();
            // What the place drops is settled at its first begin in this refill and kept until it is won (§6.4).
            var plans = RoadPlansOf(here);
            bool settled = plans.TryGetValue(place, out var kept) && kept != null;
            if (!settled) kept = await PlanRoadDropsAsync(run, hostFight, place);
            if (!settled || Undrawn(kept!)) here.DropsJson = Keep(plans, place, kept!);
            plan = kept!;
            top = await RoadTopAsync(here, run, hostFight, place, plan);
        }
        // The world's own piece is thinned as the piece it stands in for would be (Mike, 2026-12-23).
        StoreDrops(run, TopRarityRules.With(plan, top));
        _context.PveRuns.Add(run);
        await _context.SaveChangesAsync();

        _logger.LogInformation("Road fight together at {Site} opened by {User} as {Role} (run {RunId}, level {Level}, step {Step}, {Type}).",
            siteId, userId, guest ? "guest" : "host", run.Id, encounter.Level, encounter.Step, hostFight.Type);
        return run;
    }

    /// <summary>
    /// The helper's side of a road fight won together (coop-fights #6): the road's pay for the host's fight at its share, their
    /// drops and kills. Nothing of the road: no place freed, no region, star, prize or points, and no road of theirs touched. The run
    /// is already taken.
    /// </summary>
    internal async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimRoadGuestAsync(Guid gameInstanceId, string userId,
        PveRun run, PveClaimRequest request)
    {
        var data = RoadRunData.Read(run.RiftbornJson);
        if (data == null || run.LocationId != RiftbornWorldRules.PlaceId(data.Road, data.Region, data.Place))
        {
            run.ClaimedAt = null;   // given back: the caller took it
            await _context.SaveChangesAsync();
            return (new PveOutcome(PveError.RunNotFound, "That fight can't be read, so it can't be counted."), null);
        }
        int season = await RiftbornWorldService.SeasonAsync(_context, gameInstanceId);
        var fight = RoadEncounter(gameInstanceId, season, data.Road, data.Region, data.Place, data.Step, data.Eased);
        if (run.FightLevel is int level) fight = fight with { Encounter = fight.Encounter with { Level = level } };

        int tier = RiftbornWorldRules.TierOf(data.Region);
        var (rewards, materials, goldBalance) = await PayRoadWinAsync(gameInstanceId, userId, run, request, fight, tier, data.Step);
        _logger.LogInformation("Co-op helper {User} paid at road place {Site} (run {RunId}): {Xp} XP, {Gold} gold, {Items} item(s).",
            userId, run.LocationId, run.Id, rewards.Experience, rewards.Gold, rewards.Items.Count);
        return (new PveOutcome(PveError.None), new PveClaimResponse(run.LocationId, nameof(ConquestOutcome.None), rewards.Experience,
            rewards.Items, 0, materials, rewards.Gold, goldBalance, WorldRewards: false, LockedUntil: null, WorldRewardsBackAt: null));
    }

    /// <summary>Pays a won road fight, if its place is still held in the refill it was begun in, and frees the place.</summary>
    private async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimRoadAsync(
        Guid gameInstanceId, string userId, PveRun run, PveClaimRequest request)
    {
        var data = RoadRunData.Read(run.RiftbornJson);
        if (data == null || data.Place != OtherWorldRules.PlaceOf(run.LocationId)
            || run.LocationId != RiftbornWorldRules.PlaceId(data.Road, data.Region, data.Place))
            return (new PveOutcome(PveError.RunNotFound, "That fight can't be read, so it can't be counted."), null);

        int season = await RiftbornWorldService.SeasonAsync(_context, gameInstanceId);
        int days = await RiftbornWorldService.SeasonLengthAsync(_context, gameInstanceId);
        var fight = RoadEncounter(gameInstanceId, season, data.Road, data.Region, data.Place, data.Step, data.Eased);
        var now = DateTime.UtcNow;

        int tier = RiftbornWorldRules.TierOf(data.Region);
        var tooFast = WhyTooFast(run, userId, RiftbornWorldRules.MinimumRoadSeconds(tier), now,
            $"tier {tier} road place", "The Riftborn still hold it");
        if (tooFast != null) return (tooFast, null);

        await TakeRunAsync(run, now);

        if (await RiftbornWorldService.RoadOfAsync(_context, gameInstanceId, season, userId, give: false) != data.Road)
            return (new PveOutcome(PveError.NotPveTarget, "That road is not yours this season."), null);
        var traveller = await RiftbornWorldService.TravellerAsync(_context, gameInstanceId, season, userId);
        var rows = await RiftbornWorldService.RegionsOfAsync(_context, traveller.Id, tracked: true);
        foreach (var r in rows.Values) RiftbornWorldService.Settle(r, days, now);
        if (!rows.TryGetValue(data.Region, out var row) || row.Refill != data.Refill || !RiftbornWorldRules.IsHeld(row.Freed, data.Place))
        {
            await _context.SaveChangesAsync();
            return (new PveOutcome(PveError.RunAlreadyClaimed, "That place was freed already in this refill, so this win pays nothing."), null);
        }

        row.Freed |= 1 << data.Place;
        var plans = RoadPlansOf(row);
        plans.Remove(data.Place);
        row.DropsJson = plans.Count == 0 ? null : JsonSerializer.Serialize(plans, DropJson);
        bool lordFell = data.Place == RiftbornWorldRules.SeatIndex, nextOpened = false, firstFreed = false;
        if (lordFell)
        {
            row.LordFellAt = now;
            firstFreed = row.FirstFreedAt == null;
            nextOpened = firstFreed && data.Region < RiftbornWorldRules.RegionsPerRoad;
            row.FirstFreedAt ??= now;
        }
        await _context.SaveChangesAsync();
        // The first freeing moves the player's banner on the star (#20), the last region's too; a refill freed again does not.
        if (firstFreed) await RiftbornWorldService.TellStarAsync(_context, _hub, gameInstanceId, season);

        var (rewards, materials, goldBalance) = await PayRoadWinAsync(gameInstanceId, userId, run, request, fight, tier, data.Step);
        var prizes = RoadPrizes(data.Region, tier, data.Step, lordFell, firstFreed, await RealmRarities.OddsAsync(_context, gameInstanceId));
        if (prizes.Items.Count > 0)
        {
            // In the claim's items, so the client adds them with the rest; the DTO only says which they are.
            rewards.Items.AddRange(prizes.Items);
            await _items.GrantAsync(gameInstanceId, userId, prizes.Items, $"riftborn-road prize run={run.Id}");
        }

        _logger.LogInformation("Road fight at {Site} won by {User} (run {RunId}): {Xp} XP, {Items} item(s), freed {Freed}, lord {Lord}, next {Next}.",
            run.LocationId, userId, run.Id, rewards.Experience, rewards.Items.Count, row.Freed, lordFell, nextOpened);
        return (new PveOutcome(PveError.None), new PveClaimResponse(
            run.LocationId, nameof(ConquestOutcome.RemoveLocation), rewards.Experience, rewards.Items, 0, materials,
            rewards.Gold, goldBalance, WorldRewards: true, LockedUntil: null, WorldRewardsBackAt: null,
            Road: new RiftbornRoadWinDto(data.Region, data.Place, row.Freed, lordFell, nextOpened,
                RiftbornWorldRules.RefillsAt(row.LordFellAt) is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
                prizes.InfluenceItemId, prizes.ChestItemIds, prizes.Points)));
    }

    /// <summary>What a road win brings beyond its fight (§8).</summary>
    internal sealed record RoadPrize(List<ItemSaveData> Items, string? InfluenceItemId, List<string>? ChestItemIds, double Points);

    /// <summary>
    /// A road win's prizes beyond the fight (§8): a region's first freeing gives a chest (at level 30, the region's lowest gear tier)
    /// and season points the controller awards; a lord's fall may leave his tier's influenced piece, certain on the player's first
    /// win over a lord of that tier this season (<see cref="RiftbornWorldRules.FirstLordOfTier"/>), else a quarter of the time.
    /// Rolled at the claim, as the delve's: a claim pays once a refill, so nothing here can be rolled again for free.
    /// </summary>
    internal RoadPrize RoadPrizes(int region, int tier, int step, bool lordFell, bool firstFreed, RarityOdds odds = RarityOdds.Worlds)
    {
        var items = new List<ItemSaveData>();
        if (!lordFell) return new RoadPrize(items, null, null, 0);
        var templates = _content.DroppableItems.ToList();
        int lowest = RiftbornWorldRules.LowestGearTier(tier, step);

        List<string>? chest = null;
        double points = 0;
        if (firstFreed)
        {
            var pieces = QuestRules.RollChest(templates, Random.Shared, RiftbornWorldRules.PrizeLevel, RiftbornWorldRules.ChestRarity(tier), lowest);
            items.AddRange(pieces);
            chest = pieces.Select(p => p.Id).ToList();
            points = RiftbornWorldRules.FirstFreedPoints(tier);
        }

        string? influenceId = null;
        if (RiftbornWorldRules.LordLeavesInfluence(region, firstFreed, Random.Shared.NextDouble()))
        {
            var piece = RiftbornWorldRules.LordPiece(tier, step, templates, Random.Shared, odds);
            if (piece != null)
            {
                items.Add(piece);
                influenceId = piece.Id;
            }
        }
        return new RoadPrize(items, influenceId, chest, points);
    }

    /// <summary>
    /// What a won road fight pays: priced as a level 30 fight of its kind, with a tenth more a tier above IV and a step (§8), its
    /// planned drops up to the kills made, all granted here. Rift Shards come as rolled. Its kills count for quests, in no region.
    /// </summary>
    private async Task<(RunRewards Rewards, List<MaterialGrant> Materials, long GoldBalance)> PayRoadWinAsync(Guid gameInstanceId,
        string userId, PveRun run, PveClaimRequest request, RoadFightOf fight, int tier, int step)
    {
        var encounter = fight.Encounter;
        var rewards = RunRewardCalculator.Calculate(RoadPriceLevel, RiftbornWorldRules.WaveTier, _content.RunTuning, null, Random.Shared, site: fight.Type);
        rewards.Experience = RiftbornWorldRules.Paid(rewards.Experience, tier, step);
        rewards.Gold = RiftbornWorldRules.Paid(rewards.Gold, tier, step);
        var (dropped, materials) = DropsForClaim(run, request.KillCount,
            RunRewardCalculator.PlannedEnemies(encounter.Tier, _content.RunTuning, fight.Type), encounter.Level, encounter.Tier, fight.Type,
            lowestTier: RiftbornWorldRules.LowestGearTier(tier, step));
        rewards.Items = dropped;
        foreach (var grant in materials.Where(g => g.MaterialName != RiftLoot.ShardName))
            grant.Quantity = (int)RiftbornWorldRules.Paid(grant.Quantity, tier, step);
        // A fight together, either player (coop-fights #6): split, not doubled. The prizes are the host's, whole.
        SplitPay(run, rewards);

        string source = run.CoopGuest == true ? $"coop-helper-claim run={run.Id}" : $"riftborn-road run={run.Id}";
        await _wallet.GrantAsync(gameInstanceId, userId, materials, source);
        await _items.GrantAsync(gameInstanceId, userId, rewards.Items, source);
        long goldBalance = await _gold.GrantAsync(gameInstanceId, userId, rewards.Gold, source);

        if (_quests != null)
        {
            await _quests.RecordAsync(gameInstanceId, userId, new QuestDeed
            {
                RegionId = null,
                Kills = new Dictionary<string, int>(_quests.ClampKills(request.Kills, encounter.DonorBiome, encounter.Tier, fight.Type))
            }, guest: run.CoopGuest == true);
        }
        return (rewards, materials, goldBalance);
    }
}
