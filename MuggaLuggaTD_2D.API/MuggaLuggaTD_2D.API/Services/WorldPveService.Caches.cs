using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using System.Text.Json.Nodes;

namespace MuggaLuggaTD_2D.API.Services;

public partial class WorldPveService
{
    // -----------------------------------------------------------------
    // Treasure maps' caches (Active Content D)
    // -----------------------------------------------------------------

    /// <summary>
    /// Opens a run against a map's cache (<c>cache:{map id}</c>). The map must be the player's, held and unopened, and a
    /// company of theirs at rest in the region it points into. A lost fight keeps the map, to try again.
    /// </summary>
    public async Task<(PveOutcome Outcome, Guid RunId, CacheEncounterDto? Encounter)> BeginCacheAsync(
        Guid gameInstanceId, string userId, PveBeginRequest request)
    {
        if (!ContractMatches(request.SharedContractVersion, out var mismatch))
            return (mismatch, Guid.Empty, null);
        var (refused, dig) = await CheckCacheAsync(gameInstanceId, userId, request.SiteId, request.PartyId);
        if (dig == null) return (refused, Guid.Empty, null);
        var run = await OpenCacheAsync(gameInstanceId, userId, request.SiteId, dig.State, dig.Fighters, dig.Company);
        var encounter = EncounterOf(dig.State);
        _logger.LogInformation("Cache run {RunId} opened by {User} for map {Map} in {Region} (tier {Tier}, level {Level}).",
            run.Id, userId, encounter.MapId, encounter.RegionId, encounter.Tier, encounter.Level);
        return (new PveOutcome(PveError.None), run.Id, encounter);
    }

    /// <summary>A cache a player may dig with this company: everything checked, nothing written.</summary>
    internal sealed record CacheDig(TreasureMapState State, PlayerParty Company, List<string> Fighters);

    /// <summary>The fight at a map's cache, as <c>pve/begin</c> sends it.</summary>
    internal static CacheEncounterDto EncounterOf(TreasureMapState state) =>
        new(state.Map.Id, state.Region.RegionId, state.Map.LandmarkSiteId, state.Region.Biome, state.Level, state.Tier);

    /// <summary>
    /// Whether the player may dig the cache <paramref name="siteId"/> names with this company, or with <paramref name="heroes"/> of it
    /// (co-op: only the two named go in): the map theirs, held and unopened, the company at rest in its region. Reads only.
    /// </summary>
    internal async Task<(PveOutcome Outcome, CacheDig? Dig)> CheckCacheAsync(Guid gameInstanceId, string userId, string siteId,
        Guid? partyId, IReadOnlyCollection<string>? heroes = null)
    {
        if (_maps == null || !TreasureMapRules.TryParseSiteId(siteId, out var mapId))
            return (new PveOutcome(PveError.LocationNotFound, "No such cache."), null);

        var state = await _maps.HeldAsync(gameInstanceId, userId, mapId);
        if (state == null)
            return (new PveOutcome(PveError.NotPveTarget, "You hold no map to that cache."), null);

        if (partyId == null)
            return (new PveOutcome(PveError.NoCompanyThere, "Send a company there first."), null);
        var company = await PartyService.CompanyInRegionAsync(_context, gameInstanceId, userId, partyId.Value, state.Region.RegionId);
        if (company == null)
            return (new PveOutcome(PveError.NoCompanyThere,
                "That company is not at rest where the map points. Send it there, and dig when it arrives."), null);

        var worldRow = await _context.WorldViewGameData.AsNoTracking().FirstAsync(w => w.GameInstanceId == gameInstanceId);
        var fighters = MarchingArmy.ReadIds(company.CharacterIdsJson)
            .Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        if (heroes != null)
        {
            var notTwo = CoopRules.WhyNotHeroes(heroes, fighters);
            if (notTwo != null) return (new PveOutcome(PveError.FightersUnavailable, notTwo), null);
            fighters = heroes.ToList();
        }
        var why = await PartyService.WhyCannotFightAsync(_context, _logger, JsonNode.Parse(worldRow.GameData), gameInstanceId, userId, fighters);
        if (why != null)
            return (new PveOutcome(PveError.FightersUnavailable, why), null);
        return (new PveOutcome(PveError.None), new CacheDig(state, company, fighters));
    }

    /// <summary>
    /// Opens a run at a map's cache. In a fight of two (<paramref name="coopFight"/>) each player's own, its plan a pair's share; the
    /// helper (<paramref name="guest"/>) brings no company. The cache's level is stored on the run, for a helper who holds no map.
    /// </summary>
    internal async Task<PveRun> OpenCacheAsync(Guid gameInstanceId, string userId, string siteId, TreasureMapState state,
        List<string> fighters, PlayerParty? company, Guid? coopFight = null, bool guest = false)
    {
        // One open run per cache, and digging again keeps what it was going to drop (ReplaceOpenRunsAsync). Before, every
        // dig opened another run with its own plan, and the best of them could be claimed (epic review, 2026-12-10).
        // A dig of two carries only from digs of two, and leaves the solo run open.
        var started = DateTime.UtcNow;
        var (carried, _) = await ReplaceOpenRunsCarryingAsync(gameInstanceId, userId, siteId, started, coop: coopFight != null);

        // It has gone in: what it was sent for is done.
        if (company != null) PartyService.ClearPurpose(company);

        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LocationId = siteId,
            LocationType = (int)TreasureMapRules.SiteType,
            FighterIdsJson = MarchingArmy.WriteIds(fighters),
            StartedAt = started,
            FightLevel = coopFight == null ? null : state.Level,
            CoopFightId = coopFight,
            CoopGuest = coopFight == null ? null : guest,
        };
        // What it drops, decided now (ClickUp 32, phase 2). The cache's chest is still the claim's.
        if (carried != null) StoreDrops(run, carried);
        else
        {
            await PlanDropsAsync(run, state.Level, state.Tier, TreasureMapRules.SiteType);
            // Two players earn what one run would: each planned piece is kept on a coin, once, as the run opens.
            if (coopFight != null) StoreDrops(run, RunDropPlan.Kept(DropsOf(run) ?? new List<RunDrop>(), CoopRules.Share, Random.Shared));
        }
        _context.PveRuns.Add(run);
        await _context.SaveChangesAsync();
        return run;
    }

    /// <summary>
    /// The helper's won dig (coop-fights #8): the run's own experience, gear and materials and the cache's gold, at a pair's share. The
    /// cache is the host's to open: its chest and any next map are theirs. Kills count for both. The run is already taken.
    /// </summary>
    internal async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimCacheGuestAsync(Guid gameInstanceId, string userId,
        PveRun run, PveClaimRequest request)
    {
        TreasureMapState? state = null;
        if (_maps != null && TreasureMapRules.TryParseSiteId(run.LocationId, out var mapId))
            state = await _maps.TermsAsync(gameInstanceId, mapId);
        if (state == null) return (new PveOutcome(PveError.LocationNotFound, "That cache is gone."), null);

        int level = run.FightLevel ?? state.Level;
        var rewards = RunRewardCalculator.Calculate(level, state.Tier, _content.RunTuning, null, Random.Shared, site: TreasureMapRules.SiteType);
        var (dropped, materials) = DropsForClaim(run, request.KillCount,
            RunRewardCalculator.PlannedEnemies(state.Tier, _content.RunTuning, TreasureMapRules.SiteType), level, state.Tier, TreasureMapRules.SiteType);
        long xp = CoopRules.ExperienceFor(rewards.Experience);
        long gold = CoopRules.GoldFor(TreasureMapRules.CacheGold(rewards.Gold));

        string reason = $"coop-helper-claim run={run.Id}";
        await _wallet.GrantAsync(gameInstanceId, userId, materials, reason);
        await _items.GrantAsync(gameInstanceId, userId, dropped, reason);
        long goldBalance = await _gold.GrantAsync(gameInstanceId, userId, gold, reason);
        if (_quests != null)
        {
            await _quests.RecordAsync(gameInstanceId, userId, new QuestDeed
            {
                RegionId = state.Region.RegionId,
                Kills = new Dictionary<string, int>(_quests.ClampKills(
                    request.Kills, state.Region.Biome, state.Tier, TreasureMapRules.SiteType, FactionCatalog.PeopleHolderOf(state.Region)))
            });
        }
        _logger.LogInformation("Co-op helper {User} paid at cache {Site} (run {RunId}): {Xp} XP, {Gold} gold, {Items} item(s).",
            userId, run.LocationId, run.Id, xp, gold, dropped.Count);
        return (new PveOutcome(PveError.None), new PveClaimResponse(run.LocationId, nameof(ConquestOutcome.None), xp, dropped, 0, materials,
            gold, goldBalance, WorldRewards: false, LockedUntil: null, WorldRewardsBackAt: null));
    }

    /// <summary>
    /// Pays a won cache fight and opens the cache, once: the run's own experience, gear and materials at the cache's level
    /// and tier, twice a clear's gold in place of the run's, a Rare (one in five Legendary) chest, and now and then
    /// another map.
    /// </summary>
    private async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimCacheAsync(
        Guid gameInstanceId, string userId, PveRun run, PveClaimRequest request)
    {
        TreasureMapState? state = null;
        if (_maps != null && TreasureMapRules.TryParseSiteId(run.LocationId, out var mapId))
            state = await _maps.HeldAsync(gameInstanceId, userId, mapId);

        await TakeRunAsync(run, DateTime.UtcNow);
        if (state == null || !await _maps!.TryOpenAsync(state.Map.Id))
            return (new PveOutcome(PveError.LocationNotFound, "That cache has already been opened."), null);

        // The run's own gear and materials are its plan up to the kills made (ClickUp 32, phase 2).
        var rewards = RunRewardCalculator.Calculate(state.Level, state.Tier, _content.RunTuning,
            null, Random.Shared, site: TreasureMapRules.SiteType);
        var (dropped, materials) = DropsForClaim(run, request.KillCount,
            RunRewardCalculator.PlannedEnemies(state.Tier, _content.RunTuning, TreasureMapRules.SiteType),
            state.Level, state.Tier, TreasureMapRules.SiteType);
        rewards.Items = dropped;
        long gold = TreasureMapRules.CacheGold(rewards.Gold);
        // The host of a dig of two: as alone, at a pair's share. The chest is the cache's, and the cache is the host's.
        if (run.CoopFightId != null)
        {
            rewards.Experience = CoopRules.ExperienceFor(rewards.Experience);
            gold = CoopRules.GoldFor(gold);
        }

        var rarity = TreasureMapRules.ChestRarity(Random.Shared);
        int rosterLevel = await RealmGoalService.RosterLevelAsync(_context, _logger, gameInstanceId, userId);
        var chest = QuestRules.RollChest(_content.DroppableItems.ToList(), Random.Shared, rosterLevel, rarity);

        await _wallet.GrantAsync(gameInstanceId, userId, materials, $"cache-claim run={run.Id}");
        await _items.GrantAsync(gameInstanceId, userId, rewards.Items.Concat(chest).ToList(), $"cache-claim run={run.Id}");
        long goldBalance = await _gold.GrantAsync(gameInstanceId, userId, gold, $"cache-claim run={run.Id}");

        // Now and then the cache holds another map: a chain.
        TreasureMapView? next = null;
        if (Random.Shared.NextDouble() < TreasureMapRules.ChainChance)
            next = await _maps.GrantAsync(gameInstanceId, userId, run.LocationId, state.Map.Id);

        if (_quests != null)
        {
            await _quests.RecordAsync(gameInstanceId, userId, new QuestDeed
            {
                RegionId = state.Region.RegionId,
                Kills = new Dictionary<string, int>(_quests.ClampKills(
                    request.Kills, state.Region.Biome, state.Tier, TreasureMapRules.SiteType,
                    FactionCatalog.PeopleHolderOf(state.Region)))
            });
        }

        _logger.LogInformation("Cache opened by {User} (run {RunId}, map {Map}): {Gold} gold, {Chest} chest, {Xp} XP, chain={Chain}.",
            userId, run.Id, state.Map.Id, gold, rarity, rewards.Experience, next != null);

        var win = new CacheWinDto(state.Map.Id, state.Region.RegionId, gold, rarity, chest, next);
        return (new PveOutcome(PveError.None), new PveClaimResponse(
            run.LocationId, nameof(ConquestOutcome.RemoveLocation), rewards.Experience, rewards.Items, 0, materials,
            gold, goldBalance, WorldRewards: false, LockedUntil: null, WorldRewardsBackAt: null, Cache: win));
    }
}
