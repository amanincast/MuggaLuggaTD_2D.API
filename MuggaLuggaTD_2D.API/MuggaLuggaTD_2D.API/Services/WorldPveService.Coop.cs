using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using StateManagement.Models;
using System.Text.Json.Nodes;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>The fight a run is opened for: its id, and by how many players and heroes it is split.</summary>
public sealed record CoopFightOf(Guid Id, int Players, int Heroes);

public partial class WorldPveService
{
    // -----------------------------------------------------------------
    // The helper in a fight together (design coop-fights §2, Unity repo)
    // -----------------------------------------------------------------

    /// <summary>
    /// The helper's two heroes: from any one of their companies, wherever it stands (the host's march is enough), if both may fight
    /// (not held, guarding, stationed or in a siege). The company stays where it is; only the two go in. Reads only.
    /// </summary>
    /// <param name="world">A world whose least level the heroes must have, though their company is not there.</param>
    internal async Task<(PveOutcome Outcome, PlayerParty? Company, List<string>? Fighters)> CheckHelperAsync(Guid gameInstanceId,
        string userId, Guid companyId, IReadOnlyCollection<string> heroes, OtherWorld? world = null)
    {
        var company = await _context.PlayerParties.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == companyId && p.GameInstanceId == gameInstanceId && p.UserId == userId);
        if (company == null) return (new PveOutcome(PveError.NoCompanyThere, "Choose one of your companies."), null, null);
        var members = MarchingArmy.ReadIds(company.CharacterIdsJson).Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        var notThese = CoopRules.WhyNotHeroes(heroes, members);
        if (notThese != null) return (new PveOutcome(PveError.FightersUnavailable, notThese), null, null);
        var fighters = heroes.ToList();
        // The world says who is garrisoned or held.
        var worldRow = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        var map = worldRow == null ? null : JsonNode.Parse(worldRow.GameData);
        var cannot = await PartyService.WhyCannotFightAsync(_context, _logger, map, gameInstanceId, userId, fighters, abroadMayFight: true)
                     ?? (world is { } to ? await PartyService.WhyTooLowAsync(_context, _logger, gameInstanceId, userId, OtherWorldRules.Info(to), fighters) : null);
        return cannot != null ? (new PveOutcome(PveError.FightersUnavailable, cannot), null, null) : (new PveOutcome(PveError.None), company, fighters);
    }

    /// <summary>The map a player holds, unopened, to a cache (<see cref="TreasureMapService.HeldAsync"/>); null without one.</summary>
    internal async Task<TreasureMapState?> HeldMapAsync(Guid gameInstanceId, string userId, Guid mapId) =>
        _maps == null ? null : await _maps.HeldAsync(gameInstanceId, userId, mapId);

    /// <summary>What the cache a site id names is, whoever holds its map (<see cref="TreasureMapService.TermsAsync"/>).</summary>
    internal async Task<TreasureMapState?> CacheTermsAsync(Guid gameInstanceId, string siteId) =>
        _maps != null && TreasureMapRules.TryParseSiteId(siteId, out var mapId) ? await _maps.TermsAsync(gameInstanceId, mapId) : null;

    /// <summary>The site a fight together is at, as the world stands now; null when it is gone.</summary>
    internal async Task<SiteResolution?> ResolveSiteAsync(Guid gameInstanceId, string siteId)
    {
        var worldRow = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        return worldRow == null ? null : WorldRegionBlob.ResolveSite(JsonNode.Parse(worldRow.GameData), siteId);
    }

    /// <summary>
    /// The helper's won run at a site of the world (coop-fights #8): their own pay at its share, priced as the host's claim prices
    /// it, and nothing of the site's. No clear, rotation, resolve, recruit, hunt or treasure map: those are the host's. Their kills
    /// count for quests and the Slayers board. The run is already taken (<see cref="Coop.ICoopKind.ClaimGuestAsync"/>).
    /// </summary>
    internal async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimSiteGuestAsync(Guid gameInstanceId, string userId,
        PveRun run, PveClaimRequest request)
    {
        var worldRow = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        var world = worldRow == null ? null : JsonNode.Parse(worldRow.GameData);
        var resolved = WorldRegionBlob.ResolveSite(world, run.LocationId);
        if (resolved == null) return (new PveOutcome(PveError.LocationNotFound, "That site no longer exists."), null);

        int fightLevel = run.FightLevel ?? FightLevel(resolved);
        var site = resolved.Site;
        var rewards = RunRewardCalculator.Calculate(fightLevel, site.Tier, _content.RunTuning, null, Random.Shared, site: site.Type);
        var (dropped, materials) = DropsForClaim(run, request.KillCount,
            RunRewardCalculator.PlannedEnemies(site.Tier, _content.RunTuning, site.Type), fightLevel, site.Tier, site.Type);
        rewards.Items = dropped;

        // The same factors as the host's claim: a Plague of Rats in the hour the fight began, and the realm's boon.
        double rats = RegionConditionRules.ClearPayFactor(RegionConditionRules.At(gameInstanceId.ToString(),
            resolved.Region.RegionId, run.StartedAt, WorldRegionBlob.ReadAllRegions(world!)), site.Type);
        if (rats != 1.0)
            foreach (var grant in materials) grant.Quantity = (int)Math.Round(grant.Quantity * rats);
        bool realmBoon = await RealmGoalService.BoonOnAsync(_context, gameInstanceId, DateTime.UtcNow);
        ApplySiteFactors(rewards, rats, realmBoon);
        SplitPay(run, rewards);

        string reason = $"coop-helper-claim run={run.Id}";
        await _wallet.GrantAsync(gameInstanceId, userId, materials, reason);
        await _items.GrantAsync(gameInstanceId, userId, rewards.Items, reason);
        long goldBalance = await _gold.GrantAsync(gameInstanceId, userId, rewards.Gold, reason);

        // Kills count for both (Mike, 2026-12-21): quests and the Slayers board. The clear itself is the host's.
        if (_quests != null)
        {
            await _quests.RecordAsync(gameInstanceId, userId, new QuestDeed
            {
                RegionId = resolved.Region.RegionId,
                Kills = new Dictionary<string, int>(_quests.ClampKills(
                    request.Kills, resolved.Region.Biome, site.Tier, site.Type, FactionCatalog.PeopleHolderOf(resolved.Region)))
            }, guest: run.CoopGuest == true);
        }

        _logger.LogInformation("Co-op helper {User} paid at {Site} (run {RunId}): {Xp} XP, {Gold} gold, {Items} item(s).",
            userId, run.LocationId, run.Id, rewards.Experience, rewards.Gold, rewards.Items.Count);
        return (new PveOutcome(PveError.None), new PveClaimResponse(run.LocationId, ConquestOutcome.None.ToString(), rewards.Experience,
            rewards.Items, 0, materials, rewards.Gold, goldBalance, false, null, null, RealmBoon: realmBoon));
    }

    /// <summary>
    /// This player's runs of fights together at <paramref name="target"/> stored as won this season, as its host or as its helper
    /// (Gate B, #6): what pays once alone pays a pair once too, though a win left unclaimed outlives the claim's own window.
    /// </summary>
    internal async Task<List<PveRun>> WonTogetherThisSeasonAsync(Guid gameInstanceId, string userId, string target, bool asHost)
    {
        bool guest = !asHost;
        var since = await _context.GameInstances.AsNoTracking().Where(g => g.Id == gameInstanceId).Select(g => g.SeasonStartedAt).FirstOrDefaultAsync();
        return await _context.PveRuns.AsNoTracking()
            .Where(r => r.GameInstanceId == gameInstanceId && r.UserId == userId && r.LocationId == target
                        && r.CoopGuest == guest && r.CoopOutcome == CoopOutcome.Won && r.StartedAt >= since)
            .ToListAsync();
    }

    /// <summary>
    /// A run of a fight together is paid its part of the fight's own experience and gold (its plan is read at its share); alone, all of it.
    /// What the world gives for the win (a chest, reclaim gold, a worker) stays whole: it is the host's credit.
    /// </summary>
    internal static void SplitPay(PveRun run, RunRewards rewards)
    {
        rewards.Experience = ExperienceOf(run, rewards.Experience);
        rewards.Gold = GoldOf(run, rewards.Gold);
    }

    /// <summary>The players in this run's fight as it began: 1 alone, 2 for a run from before party sizes were kept.</summary>
    internal static int PlayersOf(PveRun run) => run.CoopFightId == null ? 1 : run.CoopPlayers ?? 2;

    /// <summary>This run's part of the fight's gold, by player.</summary>
    internal static long GoldOf(PveRun run, long gold) => run.CoopFightId == null ? gold : CoopRules.GoldFor(gold, PlayersOf(run));

    /// <summary>This run's part of the fight's experience, by the heroes it brought.</summary>
    internal static long ExperienceOf(PveRun run, long experience) => run.CoopFightId == null ? experience
        : CoopRules.ExperienceFor(experience, MarchingArmy.ReadIds(run.FighterIdsJson).Count(id => !string.IsNullOrEmpty(id)), run.CoopHeroes ?? CoopRules.HeroesInFight);

    /// <summary>
    /// The helper's side of a horde fight won together (coop-fights #5): the fight's pay at the host's level, split, and their kills.
    /// Nothing of the land: no site freed, no lair try, no stake, no chest, no reclaim, no worker, no road note.
    /// </summary>
    internal async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimHordeGuestAsync(Guid gameInstanceId, string userId,
        PveRun run, PveClaimRequest request)
    {
        var worldRow = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        var world = worldRow == null ? null : JsonNode.Parse(worldRow.GameData);
        var resolved = WorldRegionBlob.ResolveSite(world, HordeRules.TargetOf(run.LocationId));
        if (resolved == null) return (new PveOutcome(PveError.LocationNotFound, "That site no longer exists."), null);

        int level = Math.Max(1, run.FightLevel ?? 1);
        int tier = Math.Max(1, resolved.Region.Tier);
        var rewards = RunRewardCalculator.Calculate(level, tier, _content.RunTuning, null, Random.Shared, site: HordeRules.SiteType);
        var (dropped, materials) = DropsForClaim(run, request.KillCount,
            RunRewardCalculator.PlannedEnemies(tier, _content.RunTuning, HordeRules.SiteType), level, tier, HordeRules.SiteType);
        rewards.Items = dropped;
        SplitPay(run, rewards);

        string reason = $"coop-helper-claim run={run.Id}";
        await _wallet.GrantAsync(gameInstanceId, userId, materials, reason);
        await _items.GrantAsync(gameInstanceId, userId, rewards.Items, reason);
        long goldBalance = await _gold.GrantAsync(gameInstanceId, userId, rewards.Gold, reason);

        // Kills count for both (Mike, 2026-12-21). Freeing the site is the host's.
        if (_quests != null)
        {
            await _quests.RecordAsync(gameInstanceId, userId, new QuestDeed
            {
                RegionId = resolved.Region.RegionId,
                Kills = new Dictionary<string, int>(_quests.ClampKills(request.Kills, resolved.Region.Biome, tier, HordeRules.SiteType))
            }, guest: run.CoopGuest == true);
        }

        _logger.LogInformation("Co-op helper {User} paid at {Site} (run {RunId}): {Xp} XP, {Gold} gold, {Items} item(s).",
            userId, run.LocationId, run.Id, rewards.Experience, rewards.Gold, rewards.Items.Count);
        return (new PveOutcome(PveError.None), new PveClaimResponse(run.LocationId, ConquestOutcome.None.ToString(), rewards.Experience,
            rewards.Items, 0, materials, rewards.Gold, goldBalance, false, null, null));
    }

    /// <summary>The realm's map as it stands, read without tracking: for a check, never to change it.</summary>
    internal async Task<JsonNode?> ReadMapAsync(Guid gameInstanceId)
    {
        var row = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        return row == null ? null : JsonNode.Parse(row.GameData);
    }

}
