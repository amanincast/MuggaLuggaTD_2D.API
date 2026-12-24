using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The Earth Kingdom's delve (design earth-kingdom §5, Unity repo; queue earth-kingdom #3). A leg is an ordinary PvE run
/// at <c>world:earth:{depth}</c>: a cave fight whose level, tier, boss, elites and modifiers come from
/// <see cref="DelveRules"/>. It is begun by a company abroad in the Earth Kingdom, from any checkpoint the player has
/// reached; a win sets the deepest checkpoint (<see cref="PlayerDelve"/>) and pays a run at that level and tier. A loss
/// keeps nothing (Mike's Q6) and takes nobody: the player is back where the leg began.
/// </summary>
public partial class WorldPveService
{
    /// <summary>Opens leg <c>depth</c> of the delve with the company the request names.</summary>
    public async Task<(PveOutcome Outcome, Guid RunId, DelveEncounterDto? Encounter)> BeginDelveAsync(
        Guid gameInstanceId, string userId, PveBeginRequest request)
    {
        if (!ContractMatches(request.SharedContractVersion, out var mismatch))
            return (mismatch, Guid.Empty, null);
        if (!DelveRules.TryParseSiteId(request.SiteId, out int depth))
            return (new PveOutcome(PveError.LocationNotFound, "There is no such leg."), Guid.Empty, null);

        var (refused, leg) = await CheckDelveAsync(gameInstanceId, userId, depth, request.PartyId);
        if (leg == null) return (refused, Guid.Empty, null);

        // The leg's Glimmer (earth-kingdom #4), burned after every other check (the siege-declare order).
        var tooLittle = await BurnGlimmerAsync(gameInstanceId, userId, depth);
        if (tooLittle != null) return (tooLittle, Guid.Empty, null);

        var (run, encounter) = await OpenDelveAsync(gameInstanceId, userId, leg);
        return (new PveOutcome(PveError.None), run.Id, encounter);
    }

    /// <summary>A leg a player may begin: everything checked but the Glimmer, and nothing spent.</summary>
    /// <param name="Deepest">The player's deepest checkpoint before it.</param>
    public sealed record DelveLeg(int Depth, int Deepest, PlayerParty Company, List<string> Fighters);

    /// <summary>
    /// Whether the player may begin leg <paramref name="depth"/> with this company, or with <paramref name="heroes"/> of it
    /// (co-op: only the two named go in). Reads only: the Glimmer is asked for last, by whoever burns it.
    /// </summary>
    public async Task<(PveOutcome Outcome, DelveLeg? Leg)> CheckDelveAsync(Guid gameInstanceId, string userId, int depth,
        Guid? partyId, IReadOnlyCollection<string>? heroes = null)
    {
        bool unlocked = await DelveService.IsUnlockedAsync(_context, gameInstanceId, userId);
        int deepest = await DelveService.DeepestOfAsync(_context, gameInstanceId, userId);

        PlayerParty? company = null;
        if (partyId != null)
        {
            company = await _context.PlayerParties.FirstOrDefaultAsync(p =>
                p.Id == partyId.Value && p.GameInstanceId == gameInstanceId && p.UserId == userId);
        }
        string? why = DelveRules.WhyNotBegin(depth, deepest, unlocked, company?.Name, company?.WorldId,
            company?.State ?? CompanyState.Idle);
        if (why != null)
        {
            var error = !unlocked || depth - 1 > deepest ? PveError.NotPveTarget : PveError.NoCompanyThere;
            return (new PveOutcome(error, why), null);
        }

        var fighters = MarchingArmy.ReadIds(company!.CharacterIdsJson)
            .Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        if (heroes != null)
        {
            var notThese = CoopRules.WhyNotHeroes(heroes, fighters);
            if (notThese != null) return (new PveOutcome(PveError.FightersUnavailable, notThese), null);
            fighters = heroes.ToList();
        }
        var cannot = await PartyService.WhyCannotFightAsync(_context, _logger, null, gameInstanceId, userId, fighters,
            abroadMayFight: true);
        if (cannot != null)
            return (new PveOutcome(PveError.FightersUnavailable, cannot), null);
        return (new PveOutcome(PveError.None), new DelveLeg(depth, deepest, company, fighters));
    }

    /// <summary>Burns the leg's Glimmer; what to say when the player has too little, or null.</summary>
    public async Task<PveOutcome?> BurnGlimmerAsync(Guid gameInstanceId, string userId, int depth)
    {
        var burned = await _wallet.SpendAsync(gameInstanceId, userId,
            new List<MaterialGrant> { new MaterialGrant { MaterialName = GlimmerRules.Name, Quantity = GlimmerRules.Cost(depth) } },
            $"delve-leg depth={depth}");
        return burned.Succeeded ? null
            : new PveOutcome(PveError.NotEnoughMaterials, GlimmerRules.WhyShort(depth, await GlimmerOfAsync(gameInstanceId, userId)));
    }

    /// <summary>What every leg's site id begins with. Not every other world's: a fight at the Riftborn's gate is not a leg.</summary>
    private static readonly string LegPrefix = OtherWorldRules.Id(DelveRules.World) + ":";

    /// <summary>The Glimmer a player holds.</summary>
    public async Task<long> GlimmerOfAsync(Guid gameInstanceId, string userId) =>
        (await _wallet.ReadAsync(gameInstanceId, userId)).FirstOrDefault(m => m.MaterialName == GlimmerRules.Name)?.Quantity ?? 0;

    /// <summary>
    /// Opens a leg already checked and burned for: its drops are rolled and it is saved. With <paramref name="coopFight"/> it is
    /// one player's run of a fight together (<paramref name="guest"/>: a guest's), paid that player's share.
    /// </summary>
    public async Task<(PveRun Run, DelveEncounterDto Encounter)> OpenDelveAsync(Guid gameInstanceId, string userId, DelveLeg leg,
        CoopFightOf? coopFight = null, bool guest = false)
    {
        var (depth, deepest, company, fighters) = leg;

        // One leg open at a time: a new one closes whichever was left (a crash, a closed game). Not one of a fight together: that
        // is settled with its other player (CoopService), and a won one still waits for its claim.
        var open = await _context.PveRuns
            .Where(r => r.GameInstanceId == gameInstanceId && r.UserId == userId && r.ClaimedAt == null && r.CoopFightId == null
                        && r.LocationId.StartsWith(LegPrefix))
            .ToListAsync();
        if (open.Count > 0) _context.PveRuns.RemoveRange(open);

        var encounter = await DelveEncounterAsync(gameInstanceId, depth);
        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LocationId = DelveRules.SiteId(depth),
            LocationType = (int)DelveRules.SiteType,
            FighterIdsJson = MarchingArmy.WriteIds(fighters),
            StartedAt = DateTime.UtcNow,
            CoopFightId = coopFight?.Id,
            CoopPlayers = coopFight?.Players,
            CoopHeroes = coopFight?.Heroes,
            CoopGuest = coopFight == null ? null : guest,
            GlimmerPaid = coopFight == null || guest ? null : GlimmerRules.Cost(depth)   // the host paid for both
        };
        // A leg together keeps what the last try at it was going to drop: a helper pays nothing to go in again, and a host is paid back a
        // fight they never reached, so a new plan each time would be a free reroll. Alone each try is paid for, and rolls its own.
        var carried = coopFight == null ? null
            : (await ReplaceOpenRunsCarryingAsync(gameInstanceId, userId, run.LocationId, run.StartedAt, coop: true)).Plan;
        if (carried != null)
        {
            StoreDrops(run, carried);
            return await SavedAsync();
        }
        // Deep legs pay better gear: each piece's lowest tier climbs with depth (riftborn-world §8, D14).
        // Kept at the leg's share (DelveRules.PayShare): a shallow leg is a long cave at level 10 and paid far too well.
        var plan = RunDropPlan.Kept(
            await PlanDropsAsync(run, encounter.Level, encounter.Tier, DelveRules.SiteType, lowestTier: r => DelveRules.LowestGearTier(depth, r)),
            DelveRules.PayShare(depth), Random.Shared);
        // A boss chamber gives some Glimmer back the first time it is won, to carry the push on; an ordinary one none. A
        // boss already beaten (a leg at or above the deepest checkpoint) gives none back, so replaying one never pays for
        // itself: leg 10 burns 1 and its boss gave 2 (Mike, 2026-12-10).
        // Whole for each player of a shared fight the first time they beat it, a guest too, though the leader alone burned (Mike, 2026-12-24).
        if (depth > deepest)
        {
            var back = GlimmerRules.Drops(GlimmerRules.ForLeg(depth),
                RunRewardCalculator.PlannedEnemies(encounter.Tier, _content.RunTuning, DelveRules.SiteType));
            foreach (var drop in back) drop.Draw = 0;   // whole
            plan.AddRange(back);
        }
        // Every chamber holds a Geode; a boss's a Deep Geode, a stratum boss's both (§7). Split like the rest.
        plan.AddRange(GemRules.Drops(depth,
            RunRewardCalculator.PlannedEnemies(encounter.Tier, _content.RunTuning, DelveRules.SiteType)));
        StoreDrops(run, plan);
        return await SavedAsync();

        async Task<(PveRun Run, DelveEncounterDto Encounter)> SavedAsync()
        {
            _context.PveRuns.Add(run);
            await _context.SaveChangesAsync();

            _logger.LogInformation("Delve leg {Depth} opened by {User} with {Company} (run {RunId}, level {Level}, tier {Tier}, {Mutators}{Coop}).",
                depth, userId, company.Name, run.Id, encounter.Level, encounter.Tier, string.Join("+", encounter.Mutators),
                coopFight == null ? "" : $", co-op fight {coopFight.Id}");
            return (run, encounter);
        }
    }

    /// <summary>What waits on leg <paramref name="depth"/> in this realm this season.</summary>
    public async Task<DelveEncounterDto> DelveEncounterAsync(Guid gameInstanceId, int depth)
    {
        int season = await _context.GameInstances.AsNoTracking()
            .Where(g => g.Id == gameInstanceId).Select(g => g.SeasonNumber).FirstOrDefaultAsync();
        return EncounterOfLeg(gameInstanceId, season, depth);
    }

    private static DelveEncounterDto EncounterOfLeg(Guid gameInstanceId, int season, int depth) =>
        new(depth, DelveRules.Level(depth), DelveRules.Tier(depth), DelveRules.IsBoss(depth), DelveRules.ChamberElites(depth),
            DelveRules.Stratum(depth), DelveRules.Modifiers(gameInstanceId.ToString(), season, depth));

    /// <summary>Pays a won leg: a run at its level and tier (its planned drops up to the kills), and the checkpoint.</summary>
    private async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimDelveAsync(
        Guid gameInstanceId, string userId, PveRun run, PveClaimRequest request)
    {
        DelveRules.TryParseSiteId(run.LocationId, out int depth);
        var encounter = await DelveEncounterAsync(gameInstanceId, depth);
        await TakeRunAsync(run, DateTime.UtcNow);

        var (deepest, isNew) = await DelveService.ReachAsync(_context, gameInstanceId, userId, depth, run.ClaimedAt.Value);

        var rewards = RunRewardCalculator.Calculate(encounter.Level, encounter.Tier, _content.RunTuning,
            null, Random.Shared, site: DelveRules.SiteType);
        rewards.Experience = DelveRules.PaidExperience(rewards.Experience, depth);
        rewards.Gold = GoldRules.GoldForClear(rewards.Experience);
        SplitPay(run, rewards);   // split, not doubled (Mike, 2026-12-21)
        var (dropped, materials) = DropsForClaim(run, request.KillCount,
            RunRewardCalculator.PlannedEnemies(encounter.Tier, _content.RunTuning, DelveRules.SiteType),
            encounter.Level, encounter.Tier, DelveRules.SiteType, lowestTier: DelveRules.LowestGearTier(depth, Random.Shared));
        rewards.Items = dropped;
        // A boss's first-win Glimmer was planned when the leg opened. A won co-op run waits for its claim beside others, alone or together, so
        // one opened before another was claimed planned it again: only the claim that reaches the depth pays it.
        if (!isNew) materials = materials.Where(m => m.MaterialName != GlimmerRules.Name).ToList();

        // A stratum boss leaves a piece carrying its influence (earth-kingdom #13): rolled at the claim, since only a won
        // leg is claimed and the boss falls last. Its first defeat this season (a new deepest at a stratum boss) always
        // drops one and pays season points, which the controller awards; a replay drops one 25% of the time.
        var influenced = BossInfluenceRules.Roll(depth, encounter.Level, _content.DroppableItems.ToList(), isNew, Random.Shared,
            DelveRules.LowestGearTier(depth, Random.Shared), await RealmRarities.OddsAsync(_context, gameInstanceId));
        // A replay together leaves one for each at their share (the split). Its first defeat is each player's own, as its Glimmer is.
        if (influenced != null && run.CoopFightId != null && !isNew && Random.Shared.NextDouble() >= CoopRules.Share(PlayersOf(run))) influenced = null;
        if (influenced != null) rewards.Items.Add(influenced);
        double firstDefeatPoints = isNew ? BossInfluenceRules.FirstDefeatPoints(depth) : 0;

        await _wallet.GrantAsync(gameInstanceId, userId, materials, $"delve-claim run={run.Id}");
        await _items.GrantAsync(gameInstanceId, userId, rewards.Items, $"delve-claim run={run.Id}");
        long goldBalance = await _gold.GrantAsync(gameInstanceId, userId, rewards.Gold, $"delve-claim run={run.Id}");

        if (_quests != null)
        {
            var info = OtherWorldRules.Info(DelveRules.World);
            await _quests.RecordAsync(gameInstanceId, userId, new QuestDeed
            {
                Kills = new Dictionary<string, int>(_quests.ClampKills(
                    request.Kills, info.Biome, encounter.Tier, DelveRules.SiteType))
            }, guest: run.CoopGuest == true);
        }

        _logger.LogInformation("Delve leg {Depth} won by {User} (run {RunId}): {Xp} XP, {Items} item(s), deepest {Deepest}{New}{Influence}.",
            depth, userId, run.Id, rewards.Experience, rewards.Items.Count, deepest, isNew ? " (new)" : "",
            influenced != null ? $", influence {influenced.BossInfluence} on a {influenced.Rarity} {influenced.ItemType}" : "");

        return (new PveOutcome(PveError.None), new PveClaimResponse(
            run.LocationId, nameof(ConquestOutcome.RemoveLocation), rewards.Experience, rewards.Items, 0, materials,
            rewards.Gold, goldBalance, WorldRewards: true, LockedUntil: null, WorldRewardsBackAt: null,
            Delve: new DelveWinDto(depth, deepest, isNew, influenced?.Id, firstDefeatPoints)));
    }
}
