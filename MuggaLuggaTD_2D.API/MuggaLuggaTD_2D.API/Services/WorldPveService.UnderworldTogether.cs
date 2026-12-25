using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services.Coop;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The gate fights of the Underworld with a party (design underworld §9; <see cref="UnderworldKind"/>). The host fights their own place at their
/// step and easing, and keeps what a win alone gives. A guest is paid their share of that fight and has their own Deathless roll, at the
/// step of that fight.
///
/// <para><b>One roll for each player, place and refill</b> (§2), alone or together: a guest's is kept on their own region's row, under the key
/// their own fight there uses. Every claim that pays it spends it (<see cref="SpendTop"/>), so no order of fights and claims pays it twice.</para>
/// </summary>
public partial class WorldPveService
{
    /// <summary>The host's side of a gate fight together, checked: their company, who fights, and the fight as it stands.</summary>
    internal sealed record UnderworldLeg(PlayerParty Company, List<string> Fighters, UnderworldEncounterDto Fight);

    /// <summary>As a begin alone checks it, and writes nothing: open runs alone are left for the next begin alone to count.</summary>
    internal async Task<(PveOutcome Outcome, UnderworldLeg? Leg)> CheckUnderworldAsync(Guid gameInstanceId, string userId, string siteId, Guid? partyId,
        IReadOnlyCollection<string> heroes)
    {
        var (company, fighters, unready) = await UnderworldCompanyAsync(gameInstanceId, userId, partyId, heroes);
        if (company == null) return (unready!, null);
        var (fight, why, refill) = await NextUnderworldFightAsync(gameInstanceId, userId, siteId);
        if (fight == null) return (new PveOutcome(PveError.NotPveTarget, why ?? "That land is not open to you yet."), null);
        // A place won together in this refill is the host's to claim, or to win alone: never led again, or a win left unclaimed would pay
        // a guest over and over while the place stays held.
        if ((await WonTogetherThisSeasonAsync(gameInstanceId, userId, siteId, asHost: true)).Any(r => UnderworldRunData.Read(r)?.Refill == refill))
            return (new PveOutcome(PveError.NotPveTarget, "You won this place with your party already. Claim it, or free it alone."), null);
        return (new PveOutcome(PveError.None), new UnderworldLeg(company, fighters, fight));
    }

    internal async Task<bool> IsUnderworldOpenAsync(Guid gameInstanceId) => _underworld != null && await _underworld.IsOpenAsync(gameInstanceId);

    /// <summary>The fight a player would meet next at a place, their refills settled, or why it can't be fought. Reads only.</summary>
    internal async Task<(UnderworldEncounterDto? Fight, string? Why, int Refill)> NextUnderworldFightAsync(Guid gameInstanceId, string userId, string siteId)
    {
        if (!UnderworldRules.TryParsePlace(siteId, out int region, out int place)) return (null, "There is no such place.", 0);
        var (season, days, rows) = await SettledUnderworldAsync(gameInstanceId, userId, DateTime.UtcNow, tracked: false);
        rows.TryGetValue(region, out var here);
        if (UnderworldRules.WhyNotPlace(region, place, here?.Freed ?? PathRules.StartFreed(days), UnderworldService.FirstFreedMask(rows.Values)) is { } why)
            return (null, why, 0);
        return (UnderworldEncounter(gameInstanceId, season, region, place, here?.Step ?? 0, UnderworldService.EasedAt(here, region, place)), null, here?.Refill ?? 0);
    }

    /// <summary>
    /// A run of a gate fight together, after <see cref="CheckUnderworldAsync"/>, both at the host's fight. The host's is begun on their region
    /// as alone. A guest's keeps the host's step and easing, for its price, beside their own refill, which their roll belongs to.
    /// </summary>
    internal async Task<PveRun> OpenUnderworldTogetherAsync(Guid gameInstanceId, string userId, UnderworldEncounterDto fight, List<string> fighters,
        PlayerParty? company, CoopFightOf coopFight, bool guest)
    {
        var now = DateTime.UtcNow;
        var (season, days, rows) = await SettledUnderworldAsync(gameInstanceId, userId, now, tracked: true);
        if (company != null) PartyService.ClearPurpose(company);
        rows.TryGetValue(fight.Region, out var here);
        if (!guest) here ??= UnderworldService.RowOf(_context, rows, gameInstanceId, season, userId, fight.Region, days);
        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LocationId = fight.SiteId,
            LocationType = (int)UnderworldRules.TypeOf(fight.Place),
            FighterIdsJson = MarchingArmy.WriteIds(fighters),
            StartedAt = now,
            FightLevel = fight.Level,
            CoopFightId = coopFight.Id,
            CoopPlayers = coopFight.Players,
            CoopHeroes = coopFight.Heroes,
            CoopGuest = guest,
            UnderworldJson = new UnderworldRunData(UnderworldRunData.Version, season, fight.Region, fight.Place, here?.Refill ?? 0, fight.Step, fight.Eased).Write(),
        };
        if (guest)
        {
            // Their own plan is kept from their last try there together at a fight as strong, lost or left: a guest loses nothing by either, so
            // a plan rolled anew could be fished for.
            var (carried, _) = await ReplaceOpenRunsCarryingAsync(gameInstanceId, userId, fight.SiteId, now, coop: true,
                same: r => UnderworldRunData.Read(r) is { } before && (before.Season, before.Step, before.Eased) == (season, fight.Step, fight.Eased));
            var plan = carried != null ? TopRarityRules.Without(carried) : await RollUnderworldPlanAsync(run, fight);
            // Their roll is theirs only where they could fight it themselves (§9): a region open to them, its place still held. It is the one their
            // own fight there has, read at the step of the fight they are in.
            RunDrop? top = null;
            if (UnderworldRules.WhyNotPlace(fight.Region, fight.Place, here?.Freed ?? PathRules.StartFreed(days), UnderworldService.FirstFreedMask(rows.Values)) == null)
            {
                here ??= UnderworldService.RowOf(_context, rows, gameInstanceId, season, userId, fight.Region, days);
                top = await UnderworldTopAsync(here, gameInstanceId,
                    UnderworldEncounter(gameInstanceId, season, fight.Region, fight.Place, here.Step, UnderworldService.EasedAt(here, fight.Region, fight.Place)), plan, helpingAt: fight.Step);
            }
            StoreDrops(run, WithTop(plan, top));
        }
        else await PlanUnderworldAsync(run, here!, fight);
        _context.PveRuns.Add(run);
        await _context.SaveChangesAsync();

        _logger.LogInformation("Gate fight together at {Site} opened by {User} as {Role} (run {RunId}, level {Level}, empower {Empower}, step {Step}, {Gates} gate(s)).",
            run.LocationId, userId, guest ? "guest" : "host", run.Id, fight.Level, fight.Empower, fight.Step, fight.Gates);
        return run;
    }

    /// <summary>The host's fight together lost: their region a step weaker, as alone. Unsaved.</summary>
    internal async Task CountUnderworldLossOfAsync(PveRun hostRun, DateTime endedAt)
    {
        var (season, days, rows) = await SettledUnderworldAsync(hostRun.GameInstanceId, hostRun.UserId, endedAt, tracked: true);
        CountUnderworldLoss(hostRun, rows, season, days, endedAt);
    }

    /// <summary>
    /// The guest's side of a gate fight won together: its pay at their share, their drops and kills, and their own Deathless roll if it is still
    /// theirs. No place freed, no chest, no influenced piece, no points, no fall of the Lord of Death. The run is already taken.
    /// </summary>
    internal async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimUnderworldGuestAsync(Guid gameInstanceId, string userId, PveRun run, PveClaimRequest request)
    {
        var data = UnderworldRunData.Read(run);
        var (season, _, rows) = await SettledUnderworldAsync(gameInstanceId, userId, DateTime.UtcNow, tracked: true);
        // As the host's claim asks: of this season, and the way down still open.
        var refused = data == null ? new PveOutcome(PveError.RunNotFound, "That fight can't be read, so it can't be counted.")
            : data.Season != season ? new PveOutcome(PveError.NotPveTarget, "That fight was in a season that is over.")
            : _underworld == null || !await _underworld.IsOpenAsync(gameInstanceId) ? new PveOutcome(PveError.NotPveTarget, "The way to the Underworld is shut.") : null;
        if (refused != null)
        {
            run.ClaimedAt = null;   // given back: the caller took it
            await _context.SaveChangesAsync();
            return (refused, null);
        }
        SpendTop(run, data!, rows.GetValueOrDefault(data!.Region), season);
        await _context.SaveChangesAsync();

        var (rewards, materials, goldBalance) = await PayUnderworldWinAsync(gameInstanceId, userId, run, request, EncounterOf(gameInstanceId, data));
        _logger.LogInformation("Co-op helper {User} paid at gate fight {Site} (run {RunId}): {Xp} XP, {Gold} gold, {Items} item(s).",
            userId, run.LocationId, run.Id, rewards.Experience, rewards.Gold, rewards.Items.Count);
        return (new PveOutcome(PveError.None), new PveClaimResponse(run.LocationId, nameof(ConquestOutcome.None), rewards.Experience,
            rewards.Items, 0, materials, rewards.Gold, goldBalance, WorldRewards: false, LockedUntil: null, WorldRewardsBackAt: null));
    }

    /// <summary>
    /// A run about to be paid takes its place's roll with it. The piece is the run's only while the player's own region still holds that very one,
    /// in the same refill, at a place not yet won; otherwise it was paid already, and the run pays the plain piece it stood in for. Unsaved.
    /// </summary>
    private static void SpendTop(PveRun run, UnderworldRunData data, UnderworldRegion? row, int season)
    {
        if (DropsOf(run) is not { } plan || plan.FirstOrDefault(d => d?.InPlaceOf != null) is not { Item: { } piece }) return;
        var rolled = TopRollsOf(row?.TopDropsJson);
        string key = TopKey(data.Refill, data.Place);
        var kept = rolled.Keys.Where(k => k == key || k.StartsWith(key + ":", StringComparison.Ordinal)).ToList();   // the one roll, at every step
        bool held = row != null && data.Season == season && row.Refill == data.Refill && (row.Freed & (1 << data.Place)) == 0
                    && kept.Any(k => rolled[k]?.Item?.Id == piece.Id);
        if (!held)
        {
            StoreDrops(run, TopRarityRules.Without(plan));
            return;
        }
        foreach (var k in kept) rolled[k] = null;   // rolled, and paid
        row!.TopDropsJson = System.Text.Json.JsonSerializer.Serialize(rolled, DropJson);
    }

    private static string TopKey(int refill, int place) => $"{refill}:{place}";

    /// <summary>
    /// <paramref name="plan"/> with the fight's piece above Legendary in it. It never falls to a share of a fight together: the roll is one
    /// player's own, and co-op doesn't thin it (§2).
    /// </summary>
    private static List<RunDrop> WithTop(List<RunDrop> plan, RunDrop? top)
    {
        var all = TopRarityRules.With(plan, top);
        foreach (var drop in all) if (drop.InPlaceOf != null) drop.Draw = 0;
        return all;
    }

    /// <summary>The player's regions this season with every refill due at <paramref name="now"/> settled (unsaved when tracked).</summary>
    private async Task<(int Season, int Days, Dictionary<int, UnderworldRegion> Rows)> SettledUnderworldAsync(Guid gameInstanceId, string userId, DateTime now, bool tracked)
    {
        int season = await RiftbornWorldService.SeasonAsync(_context, gameInstanceId);
        int days = await RiftbornWorldService.SeasonLengthAsync(_context, gameInstanceId);
        var rows = await UnderworldService.RegionsOfAsync(_context, gameInstanceId, season, userId, tracked);
        foreach (var row in rows.Values) UnderworldService.Settle(row, days, now);
        return (season, days, rows);
    }
}
