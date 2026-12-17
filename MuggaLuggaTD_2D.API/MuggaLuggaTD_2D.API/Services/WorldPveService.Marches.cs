using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

public partial class WorldPveService
{
    // -----------------------------------------------------------------
    // The Warlord of the Marches, the long road's first boss (long-road §5.2)
    // -----------------------------------------------------------------

    /// <summary>
    /// Opens a fight with the Warlord of the Marches (<see cref="MarchesRules.SiteId"/>): at the player's own camp, on land still
    /// theirs, with a company at rest in that region. Every begin counts a try, since a loss is never reported; the same
    /// attempt sent again does not. What he drops is settled at the first try. Losing or giving up costs nothing.
    /// </summary>
    /// <remarks>It counts a try on the row that a path read writes too, so the caller holds the realm (<c>RealmLock.QueueAsync</c>).</remarks>
    public async Task<(PveOutcome Outcome, Guid RunId, MarchesEncounterDto? Encounter)> BeginMarchesAsync(
        Guid gameInstanceId, string userId, PveBeginRequest request)
    {
        if (!ContractMatches(request.SharedContractVersion, out var mismatch))
            return (mismatch, Guid.Empty, null);

        int season = await _context.GameInstances.Where(g => g.Id == gameInstanceId).Select(g => g.SeasonNumber).FirstOrDefaultAsync();
        // Before any other check: it was opened, whatever has changed since.
        if (await SameAttemptAsync(gameInstanceId, userId, request) is { } resent)
            return (new PveOutcome(PveError.None), resent.Id, MarchesEncounterOf(resent, season));

        var progress = await _context.FirstStepsProgress.FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
        if (progress?.MarchesRegionId == null || progress.RoadKeys.Contains(RoadRules.Marches))
            return (new PveOutcome(PveError.NotPveTarget, "No warlord is camped on your land."), Guid.Empty, null);
        const string moved = "His camp is not there any more. Look for it again on your map.";
        if (!string.Equals(request.SiteId, MarchesRules.SiteId(progress.MarchesRegionId), StringComparison.Ordinal))
            return (new PveOutcome(PveError.NotPveTarget, moved), Guid.Empty, null);

        // As it stands now, not as the request first read it.
        var worldRow = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        if (worldRow == null)
            return (new PveOutcome(PveError.WorldNotFound, "World view data not found."), Guid.Empty, null);
        var world = JsonNode.Parse(worldRow.GameData);
        if (WorldRegionBlob.FindRegion(world, progress.MarchesRegionId) is not { } regionNode
            || !WorldRegionBlob.ReadRegion(regionNode).IsOwnedByPlayer(userId))
            return (new PveOutcome(PveError.NotPveTarget, moved), Guid.Empty, null);

        if (request.PartyId == null)
            return (new PveOutcome(PveError.NoCompanyThere, "Send a company there first."), Guid.Empty, null);
        var company = await PartyService.CompanyInRegionAsync(_context, gameInstanceId, userId, request.PartyId.Value, progress.MarchesRegionId);
        if (company == null)
            return (new PveOutcome(PveError.NoCompanyThere,
                "That company is not at rest in that region. Send it there, and fight when it arrives."), Guid.Empty, null);

        var fighters = MarchingArmy.ReadIds(company.CharacterIdsJson)
            .Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        var unavailable = await PartyService.WhyCannotFightAsync(_context, _logger, world, gameInstanceId, userId, fighters);
        if (unavailable != null)
            return (new PveOutcome(PveError.FightersUnavailable, unavailable), Guid.Empty, null);

        var settled = await ReplaceMarchesRunsAsync(gameInstanceId, userId);
        // It has gone in: what it was sent for is done.
        PartyService.ClearPurpose(company);
        progress.MarchesTries++;
        progress.UpdatedAt = DateTime.UtcNow;

        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LocationId = request.SiteId,
            LocationType = (int)MarchesRules.SiteType,
            FighterIdsJson = MarchingArmy.WriteIds(fighters),
            StartedAt = DateTime.UtcNow,
            AttemptKey = request.AttemptKey,
            FightLevel = MarchesRules.LevelAt(progress.MarchesTries),
        };
        // At his full strength, whatever he has eased to.
        if (settled != null) StoreDrops(run, settled);
        else PlanDrops(run, MarchesRules.BaseLevel, MarchesRules.Tier, MarchesRules.SiteType);
        _context.PveRuns.Add(run);
        await _context.SaveChangesAsync();

        _logger.LogInformation("Marches run {RunId} opened by {User} at {Site} (level {Level}, try {Try}).",
            run.Id, userId, request.SiteId, run.FightLevel, progress.MarchesTries);
        return (new PveOutcome(PveError.None), run.Id, MarchesEncounterOf(run, season));
    }

    /// <summary>The fight a run was opened for: at its own level, though more tries may have been counted since.</summary>
    private static MarchesEncounterDto MarchesEncounterOf(PveRun run, int season)
    {
        int level = run.FightLevel ?? MarchesRules.BaseLevel;
        return new MarchesEncounterDto(SiteSpec.RegionIdOf(run.LocationId)!, level, MarchesRules.Tier, MarchesRules.BaseLevel - level,
            MarchesRules.SeedKey(run.GameInstanceId.ToString(), season, run.UserId));
    }

    /// <summary>
    /// Pays the Warlord of the Marches' fall, once: a tier II warlord's fight at the level it was fought at, and chapter V's
    /// reward. Nothing is asked of the land, which may have been lost while he was fought. It changes no land and scores no
    /// season points.
    /// </summary>
    private async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimMarchesAsync(
        Guid gameInstanceId, string userId, PveRun run, PveClaimRequest request)
    {
        await TakeRunAsync(run, DateTime.UtcNow);

        var progress = await RoadRecord.RowAsync(_context, gameInstanceId, userId);
        if (progress.RoadKeys.Contains(RoadRules.Marches))
            return (new PveOutcome(PveError.NotPveTarget, "That warlord has fallen already."), null);

        // Kept from before someone left this realm and came back: he falls again, but the chapter has paid.
        bool rewarded = !progress.RoadKeys.Contains(RoadRules.RewardKey(RoadRules.FirstChapter));
        progress.MarchesRegionId = null;
        // Saved before anything is granted: a grant that ran again would lose it.
        await RoadRecord.NoteAsync(_context, gameInstanceId, userId, RoadRules.Marches, RoadRules.RewardKey(RoadRules.FirstChapter));
        await _context.SaveChangesAsync();

        int level = run.FightLevel ?? MarchesRules.BaseLevel;
        var rewards = Price(level, MarchesRules.Tier, MarchesRules.SiteType);
        var (items, materials) = DropsForClaim(run, request.KillCount,
            RunRewardCalculator.PlannedEnemies(MarchesRules.Tier, _content.RunTuning, MarchesRules.SiteType),
            level, MarchesRules.Tier, MarchesRules.SiteType);

        StateManagement.Models.ItemSaveData? piece = null;
        string? lure = null;
        if (rewarded)
        {
            piece = FirstStepsRules.RollPiece(_content.DroppableItems.ToList(), Random.Shared, MarchesRules.BaseLevel, MarchesRules.ChestRarity);
            if (piece != null) items.Add(piece);
            lure = TavernRules.CrystalName(GuidedPathRules.LureAffinity(userId, gameInstanceId.ToString()), MarchesRules.Lure);
            materials.Add(new MaterialGrant { MaterialName = lure, Quantity = 1 });
        }

        await _wallet.GrantAsync(gameInstanceId, userId, materials, $"marches-claim run={run.Id}");
        await _items.GrantAsync(gameInstanceId, userId, items, $"marches-claim run={run.Id}");
        long goldBalance = await _gold.GrantAsync(gameInstanceId, userId, rewards.Gold, $"marches-claim run={run.Id}");

        string regionId = SiteSpec.RegionIdOf(run.LocationId)!;
        if (_quests != null)
        {
            var worldRow = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
            if (worldRow != null && WorldRegionBlob.FindRegion(JsonNode.Parse(worldRow.GameData), regionId) is { } node)
                await _quests.RecordAsync(gameInstanceId, userId, new QuestDeed
                {
                    RegionId = regionId,
                    Kills = new Dictionary<string, int>(_quests.ClampKills(
                        request.Kills, WorldRegionBlob.ReadRegion(node).Biome, MarchesRules.Tier, MarchesRules.SiteType))
                });
        }
        await _context.SaveChangesAsync();

        _logger.LogInformation("The Warlord of the Marches fell to {User} at {Region} (run {RunId}, level {Level}, try {Try}): {Xp} XP, {Gold} gold, reward {Piece} and {Lure}.",
            userId, regionId, run.Id, level, progress.MarchesTries, rewards.Experience, rewards.Gold, piece?.ItemName ?? "none", lure ?? "none");

        return (new PveOutcome(PveError.None), new PveClaimResponse(
            run.LocationId, nameof(ConquestOutcome.RemoveLocation), rewards.Experience, items, 0, materials,
            rewards.Gold, goldBalance, WorldRewards: false, LockedUntil: null, WorldRewardsBackAt: null,
            Marches: new MarchesWinDto(regionId, piece?.Id, lure)));
    }
}
