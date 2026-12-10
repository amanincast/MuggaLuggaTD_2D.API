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

        bool unlocked = await DelveService.IsUnlockedAsync(_context, gameInstanceId, userId);
        int deepest = await DelveService.DeepestOfAsync(_context, gameInstanceId, userId);

        PlayerParty? company = null;
        if (request.PartyId != null)
        {
            company = await _context.PlayerParties.FirstOrDefaultAsync(p =>
                p.Id == request.PartyId.Value && p.GameInstanceId == gameInstanceId && p.UserId == userId);
        }
        string? why = DelveRules.WhyNotBegin(depth, deepest, unlocked, company?.Name, company?.WorldId,
            company?.State ?? CompanyState.Idle);
        if (why != null)
        {
            var error = !unlocked || depth - 1 > deepest ? PveError.NotPveTarget : PveError.NoCompanyThere;
            return (new PveOutcome(error, why), Guid.Empty, null);
        }

        var fighters = MarchingArmy.ReadIds(company!.CharacterIdsJson)
            .Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        var cannot = await PartyService.WhyCannotFightAsync(_context, _logger, null, gameInstanceId, userId, fighters,
            abroadMayFight: true);
        if (cannot != null)
            return (new PveOutcome(PveError.FightersUnavailable, cannot), Guid.Empty, null);

        // The leg's Glimmer (earth-kingdom #4), burned after every other check (the siege-declare order).
        var burned = await _wallet.SpendAsync(gameInstanceId, userId,
            new List<MaterialGrant> { new MaterialGrant { MaterialName = GlimmerRules.Name, Quantity = GlimmerRules.Cost(depth) } },
            $"delve-leg depth={depth}");
        if (!burned.Succeeded)
        {
            long held = (await _wallet.ReadAsync(gameInstanceId, userId))
                .FirstOrDefault(m => m.MaterialName == GlimmerRules.Name)?.Quantity ?? 0;
            return (new PveOutcome(PveError.NotEnoughMaterials, GlimmerRules.WhyShort(depth, held)), Guid.Empty, null);
        }

        // One leg open at a time: a new one closes whichever was left (a crash, a closed game).
        var open = await _context.PveRuns
            .Where(r => r.GameInstanceId == gameInstanceId && r.UserId == userId && r.ClaimedAt == null
                        && r.LocationId.StartsWith(OtherWorldRules.Prefix))
            .ToListAsync();
        if (open.Count > 0) _context.PveRuns.RemoveRange(open);

        var encounter = await DelveEncounterAsync(gameInstanceId, depth);
        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LocationId = request.SiteId,
            LocationType = (int)DelveRules.SiteType,
            FighterIdsJson = MarchingArmy.WriteIds(fighters),
            StartedAt = DateTime.UtcNow
        };
        var plan = PlanDrops(run, encounter.Level, encounter.Tier, DelveRules.SiteType);
        // A boss chamber gives some Glimmer back the first time it is won, to carry the push on; an ordinary one none. A
        // boss already beaten (a leg at or above the deepest checkpoint) gives none back, so replaying one never pays for
        // itself: leg 10 burns 1 and its boss gave 2 (Mike, 2026-12-10).
        if (depth > deepest)
            plan.AddRange(GlimmerRules.Drops(GlimmerRules.ForLeg(depth),
                RunRewardCalculator.PlannedEnemies(encounter.Tier, _content.RunTuning, DelveRules.SiteType)));
        // Every chamber holds a Geode; a boss's a Deep Geode, a stratum boss's both (§7).
        plan.AddRange(GemRules.Drops(depth,
            RunRewardCalculator.PlannedEnemies(encounter.Tier, _content.RunTuning, DelveRules.SiteType)));
        StoreDrops(run, plan);
        _context.PveRuns.Add(run);
        await _context.SaveChangesAsync();

        _logger.LogInformation("Delve leg {Depth} opened by {User} with {Company} (run {RunId}, level {Level}, tier {Tier}, {Mutators}).",
            depth, userId, company.Name, run.Id, encounter.Level, encounter.Tier, string.Join("+", encounter.Mutators));
        return (new PveOutcome(PveError.None), run.Id, encounter);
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
        var (dropped, materials) = DropsForClaim(run, request.KillCount,
            RunRewardCalculator.PlannedEnemies(encounter.Tier, _content.RunTuning, DelveRules.SiteType),
            encounter.Level, encounter.Tier, DelveRules.SiteType);
        rewards.Items = dropped;

        // A stratum boss leaves a piece carrying its influence (earth-kingdom #13): rolled at the claim, since only a won
        // leg is claimed and the boss falls last. Its first defeat this season (a new deepest at a stratum boss) always
        // drops one and pays season points, which the controller awards; a replay drops one 25% of the time.
        var influenced = BossInfluenceRules.Roll(depth, encounter.Level, _content.DroppableItems.ToList(), isNew, Random.Shared);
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
            });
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
