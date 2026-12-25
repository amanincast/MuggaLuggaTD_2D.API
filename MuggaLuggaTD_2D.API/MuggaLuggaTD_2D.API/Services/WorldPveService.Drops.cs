using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// Run drops (ClickUp 32, docs/design/server-run-drops.md in the Unity repo; Mike, 2026-12-01: "what falls is what you
/// keep"). A site, horde or warband run rolls what it drops when it opens (<see cref="RunDropPlan"/>), stores it on the
/// run and sends it with the run id, so the fight drops exactly those. The claim grants the plan's drops up to the kills
/// the client reports (held to the planned fight) and rolls no gear or materials of its own. A run opened before 1.94.0
/// has no plan and is paid as before, by rolling at the claim.
///
/// <para>Phase 2 (1.98.0): rifts, bounties and caches plan the same way, at their encounter's level and tier; ambushes and
/// caravan fights plan in <see cref="PartyService"/>, through <see cref="StoreDrops"/>. Multipliers a kind applies at the
/// claim (a rift's ×1.25, a plague, a boon, a hunting season) still scale its materials there, as in phase 1.</para>
/// </summary>
public partial class WorldPveService
{
    private static readonly JsonSerializerOptions DropJson = new(JsonSerializerDefaults.Web);

    /// <summary>Rolls a run's drops and stores them on it (before it is saved).</summary>
    /// <param name="lowestTier">Each piece's lowest gear tier, asked per piece (riftborn-world §8: the road and the deep delve); none is 1.</param>
    private async Task<List<RunDrop>> PlanDropsAsync(PveRun run, int level, int tier, LocationType site, int? kills = null, int? items = null,
        Func<Random, int>? lowestTier = null)
    {
        var plan = RunDropPlan.Roll(level, tier, _content.RunTuning, _content.DroppableItems, _content.Materials, Random.Shared, site,
            lowestTier: lowestTier, odds: await RealmRarities.OddsAsync(_context, run.GameInstanceId));
        // A warband is a camp's fight cut to its size: the drops of its first kills, and at most one piece of gear.
        if (kills.HasValue) plan = RunDropPlan.Reached(plan, kills.Value);
        if (items.HasValue)
        {
            int kept = 0;
            plan = plan.Where(d => d.Item == null || kept++ < items.Value).ToList();
        }
        StoreDrops(run, plan);
        return plan;
    }

    /// <summary>
    /// Closes this player's open attempts at <paramref name="siteId"/> (one open run per player per site) and returns the
    /// drops the latest of them planned, while it lasts (<see cref="RunExpiry"/>), or null to roll afresh.
    ///
    /// <para>Starting a fight again keeps what it was going to drop (epic review, 2026-12-10). The begin response shows
    /// the plan, so a plan rolled anew on every begin let a player start over and over, free, until it showed the drop
    /// they wanted, a rift's boosted piece above all. Only winning (the claim) ends a plan; the next attempt rolls its own.
    /// Giving up does not (Gate B, 2026-12-21): since no-capture it costs nothing, so a plan ended by abandon would be a free
    /// reroll. A run given up (<see cref="PveRun.GivenUpAt"/>) after the last win there hands its plan on, while it lasts.
    /// Horde fights and warbands replace their open run here too but ignore what is carried.</para>
    /// </summary>
    private async Task<List<RunDrop>?> ReplaceOpenRunsAsync(Guid gameInstanceId, string userId, string siteId, DateTime now) =>
        (await ReplaceOpenRunsCarryingAsync(gameInstanceId, userId, siteId, now)).Plan;

    /// <summary>
    /// <see cref="ReplaceOpenRunsAsync"/>, with the level the carried plan was rolled at (<see cref="PveRun.FightLevel"/>,
    /// null when none was kept), so a site's re-begin keeps pricing at the level its drops came from.
    /// </summary>
    /// <param name="coop">A fight together (coop-fights #8): it reads only the player's tries together there and closes nothing: their solo
    /// run stays, and a fight's runs are settled with its other players (CoopService). A try together ends its plan only when it is won;
    /// leaving it, losing it or the server going does not, or leaving would be a free reroll. The plan is whole, whatever the party's
    /// size was; one from before party sizes was cut to its half, and is not carried.</param>
    /// <param name="same">Which earlier tries were at the fight begun now, where the level alone doesn't say: a plan of another is passed over.</param>
    private async Task<(List<RunDrop>? Plan, int? Level)> ReplaceOpenRunsCarryingAsync(Guid gameInstanceId, string userId,
        string siteId, DateTime now, DateTime? startedFrom = null, bool coop = false, Func<PveRun, bool>? same = null)
    {
        // A solo try never reads a run of a fight together: that fight was the host's, at the host's level, and is settled by CoopService.
        var since = now - RunExpiry;
        var recent = await _context.PveRuns
            .Where(r => r.GameInstanceId == gameInstanceId && r.UserId == userId && r.LocationId == siteId
                        && (coop ? r.CoopFightId != null : r.CoopFightId == null) && (r.ClaimedAt == null || r.StartedAt >= since))
            .OrderByDescending(r => r.StartedAt)
            .ToListAsync();
        var open = coop ? new List<PveRun>() : recent.Where(r => r.ClaimedAt == null).ToList();
        _context.PveRuns.RemoveRange(open);
        // The latest plan since the last win here: an open try's, or one given up. Given-up rows stay (counts of tries read them).
        foreach (var r in recent)
        {
            bool won = coop ? r.CoopOutcome == CoopOutcome.Won : r.ClaimedAt != null && r.GivenUpAt == null;
            if (won) break;   // that plan is spent
            if (now - r.StartedAt > RunExpiry || (startedFrom != null && r.StartedAt < startedFrom)) continue;
            if (coop && r.CoopPlayers == null || same != null && !same(r)) continue;
            if (DropsOf(r) is { } plan) return (plan, r.FightLevel);
        }
        return (null, null);
    }

    /// <summary>
    /// Closes this player's open tries at the Warlord of the Marches, wherever his camp stood, and returns what he drops: the
    /// plan of the latest try, open, lost or given up, so that no way of starting again can fish for better. Unlike
    /// <see cref="ReplaceOpenRunsAsync"/> it looks past the runs still open and never grows old: a realm's runs go when its
    /// season closes or the player leaves, and he is only ever beaten once. Null at the first try.
    ///
    /// <para>Only the latest settled try is kept: giving up is free, so tries kept for ever could be piled up until every begin,
    /// which holds the realm, had thousands to read.</para>
    ///
    /// <para>A fight together only reads (<paramref name="remove"/> false), and one they led hands its plan on too, to the next try alone or
    /// together: it is the same warlord.</para>
    /// </summary>
    private async Task<List<RunDrop>?> ReplaceMarchesRunsAsync(Guid gameInstanceId, string userId, bool remove = true)
    {
        var tries = await _context.PveRuns
            .Where(r => r.GameInstanceId == gameInstanceId && r.UserId == userId && r.LocationId.EndsWith(MarchesRules.Suffix)
                        && (r.CoopFightId == null || (r.CoopGuest == false && r.CoopPlayers != null)))
            .OrderByDescending(r => r.StartedAt)
            .ToListAsync();
        var plan = tries.Select(DropsOf).FirstOrDefault(p => p != null);
        // A fight together's are settled with its other players: never taken away here.
        var alone = tries.Where(r => r.CoopFightId == null).ToList();
        var keep = alone.FirstOrDefault(r => r.ClaimedAt != null);
        if (remove) _context.PveRuns.RemoveRange(alone.Where(r => r != keep));
        return plan;
    }

    /// <summary>
    /// Runs one begin for this player at a time (epic review, 2026-12-10). Begins sent at once would each read the
    /// player's open runs before the others had saved theirs, so none replaced the rest: N runs at one site, each with
    /// its own plan, every one claimable. In a transaction holding a lock on (realm, player), a second begin waits for
    /// the first and then sees, and replaces, its run. A Postgres advisory lock: no row or schema of its own, and gone
    /// with the transaction. The in-memory store (tests) runs the begin as it is.
    /// </summary>
    public Task<T> OneBeginAtATimeAsync<T>(Guid gameInstanceId, string userId, Func<Task<T>> begin) =>
        Concurrency.TransactionAsync(_context, async () =>
        {
            if (_context.Database.IsRelational())
            {
                long key = unchecked((long)Naming.Hash($"pve-begin:{gameInstanceId}:{userId}"));
                await _context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})");
            }
            return await begin();
        });

    /// <summary>Stores a plan on a run (before it is saved), whole: the record the claim grants the run's share of.</summary>
    public static void StoreDrops(PveRun run, List<RunDrop> plan) =>
        run.DropsJson = JsonSerializer.Serialize(Drawn(plan ?? new List<RunDrop>()), DropJson);

    /// <summary>Each piece's one draw (<see cref="RunDrop.Draw"/>), taken once: a plan kept or carried has them already.</summary>
    internal static List<RunDrop> Drawn(List<RunDrop> plan)
    {
        foreach (var drop in plan) if (drop != null) drop.Draw ??= Random.Shared.NextDouble();
        return plan;
    }

    /// <summary>
    /// A plan kept on a player's record until its place is won (the gate, the road), written with its draws: without them each try together
    /// would draw again which pieces its share holds. One kept from before draws were stored (<see cref="Undrawn"/>) gets them once.
    /// </summary>
    private static string Keep(Dictionary<int, List<RunDrop>> plans, int place, List<RunDrop> plan)
    {
        plans[place] = Drawn(plan);
        return JsonSerializer.Serialize(plans, DropJson);
    }

    private static bool Undrawn(List<RunDrop> plan) => plan.Any(d => d is { Draw: null });

    /// <summary>The part of its plan a run is paid: all of it alone, and of a plan already cut as it was stored (before party sizes).</summary>
    internal static double ShareOf(PveRun run) => run.CoopFightId != null && run.CoopPlayers is int players ? CoopRules.Share(players) : 1.0;

    /// <summary>The drops stored on a run, or null when it has none (opened before 1.94.0, or of a kind that has none).</summary>
    public static List<RunDrop>? DropsOf(PveRun run)
    {
        if (string.IsNullOrEmpty(run?.DropsJson)) return null;
        try { return JsonSerializer.Deserialize<List<RunDrop>>(run.DropsJson, DropJson); }
        catch (JsonException) { return null; }
    }

    /// <summary>The drops of a run just opened, for the begin response: what the fight will drop.</summary>
    public async Task<List<RunDrop>?> DropsOfAsync(Guid runId)
    {
        if (runId == Guid.Empty) return null;
        var run = await _context.PveRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId);
        if (run == null || RunDropPlan.AtEmpower(DropsOf(run), run.RiftEmpower ?? 0) is not { } plan) return null;
        var mine = RunDropPlan.AtShare(plan, ShareOf(run));
        foreach (var drop in mine) { drop.Draw = null; drop.InPlaceOf = null; }   // the server's own
        return mine;
    }

    /// <summary>
    /// What a won claim grants of its run's plan: the drops on the kills made, the client's count held to
    /// <paramref name="planned"/>. Null when the run has no plan, and the caller rolls at the claim as before.
    /// </summary>
    private (List<ItemSaveData> Items, List<MaterialGrant> Materials, int Kills)? PlannedGrant(PveRun run, int? reportedKills, int planned, int empower = 0)
    {
        var plan = RunDropPlan.AtShare(RunDropPlan.AtEmpower(DropsOf(run), empower), ShareOf(run));
        if (plan == null) return null;
        int kills = RunDropPlan.ClampKills(reportedKills ?? 0, planned);
        var reached = RunDropPlan.Reached(plan, kills);
        return (RunDropPlan.Items(reached), RunDropPlan.Materials(reached), kills);
    }

    /// <summary>
    /// A claim's gear and materials: its run's plan up to the kills made, or, for a run with none, rolled here as before.
    /// <paramref name="rewards"/> was priced with no templates when there is a plan, so it holds no gear of its own.
    /// </summary>
    private (List<ItemSaveData> Items, List<MaterialGrant> Materials) DropsForClaim(
        PveRun run, int? reportedKills, int planned, int level, int tier, LocationType site, int empower = 0, int lowestTier = 1)
    {
        var granted = PlannedGrant(run, reportedKills, planned, empower);
        if (granted != null)
        {
            _logger.LogInformation("Run {RunId}: {Kills}/{Planned} kill(s) reached {Items} item(s) and {Materials} material(s) of its plan.",
                run.Id, granted.Value.Kills, planned, granted.Value.Items.Count, granted.Value.Materials.Sum(m => m.Quantity));
            return (granted.Value.Items, granted.Value.Materials);
        }
        var items = RunRewardCalculator.Calculate(level, tier, _content.RunTuning, _content.DroppableItems, Random.Shared, site: site,
            lowestTier: lowestTier).Items;
        var materials = MaterialRewardCalculator.Calculate(level, tier, _content.RunTuning, _content.Materials, Random.Shared, site: site);
        return (items, materials);
    }
}
