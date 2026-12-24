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

        var (refused, leg) = await CheckMarchesAsync(gameInstanceId, userId, request.SiteId, request.PartyId);
        if (leg == null) return (refused, Guid.Empty, null);
        var run = await OpenMarchesAsync(gameInstanceId, userId, request.SiteId, leg, leg.Fighters, request.AttemptKey);
        return (new PveOutcome(PveError.None), run.Id, MarchesEncounterOf(run, season));
    }

    /// <summary>The host's side of a Marches fight, checked: their path's row (tracked: the try is counted on it), the company and who fights.</summary>
    internal sealed record MarchesLeg(FirstStepsProgress Progress, string RegionId, PlayerParty Company, List<string> Fighters);

    /// <summary>
    /// Whether this player may face their own warlord now: the chapter open, the camp's region still theirs, the company at rest there,
    /// its fighters free. A fight together names the <paramref name="heroes"/> of the company that go in. Writes nothing.
    /// </summary>
    internal async Task<(PveOutcome Outcome, MarchesLeg? Leg)> CheckMarchesAsync(Guid gameInstanceId, string userId, string siteId, Guid? partyId,
        IReadOnlyCollection<string>? heroes = null)
    {
        var progress = await _context.FirstStepsProgress.FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
        if (progress?.MarchesRegionId == null || progress.RoadKeys.Contains(RoadRules.Marches))
            return (new PveOutcome(PveError.NotPveTarget, "No warlord is camped on your land."), null);
        const string moved = "His camp is not there any more. Look for it again on your map.";
        if (!string.Equals(siteId, MarchesRules.SiteId(progress.MarchesRegionId), StringComparison.Ordinal))
            return (new PveOutcome(PveError.NotPveTarget, moved), null);

        // As it stands now, not as the request first read it.
        var worldRow = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        if (worldRow == null)
            return (new PveOutcome(PveError.WorldNotFound, "World view data not found."), null);
        var world = JsonNode.Parse(worldRow.GameData);
        if (WorldRegionBlob.FindRegion(world, progress.MarchesRegionId) is not { } regionNode
            || !WorldRegionBlob.ReadRegion(regionNode).IsOwnedByPlayer(userId))
            return (new PveOutcome(PveError.NotPveTarget, moved), null);

        if (partyId == null)
            return (new PveOutcome(PveError.NoCompanyThere, "Send a company there first."), null);
        var company = await PartyService.CompanyInRegionAsync(_context, gameInstanceId, userId, partyId.Value, progress.MarchesRegionId);
        if (company == null)
            return (new PveOutcome(PveError.NoCompanyThere,
                "That company is not at rest in that region. Send it there, and fight when it arrives."), null);

        var fighters = MarchingArmy.ReadIds(company.CharacterIdsJson)
            .Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        if (heroes != null)
        {
            var notThese = CoopRules.WhyNotHeroes(heroes, fighters);
            if (notThese != null) return (new PveOutcome(PveError.FightersUnavailable, notThese), null);
            fighters = heroes.ToList();
        }
        var unavailable = await PartyService.WhyCannotFightAsync(_context, _logger, world, gameInstanceId, userId, fighters);
        if (unavailable != null)
            return (new PveOutcome(PveError.FightersUnavailable, unavailable), null);
        return (new PveOutcome(PveError.None), new MarchesLeg(progress, progress.MarchesRegionId, company, fighters));
    }

    /// <summary>
    /// The Marches run, after <see cref="CheckMarchesAsync"/>. The host (<paramref name="leg"/>) counts a try, alone or with a friend;
    /// the helper (<paramref name="guest"/>) counts none and brings no company. In a fight together both runs are at the host's
    /// <paramref name="level"/>, each paid its share of its plan; the host's plan is that of their last try, alone or leading, and their
    /// tries alone stay.
    /// </summary>
    internal async Task<PveRun> OpenMarchesAsync(Guid gameInstanceId, string userId, string siteId, MarchesLeg? leg, List<string> fighters,
        string? attemptKey = null, int? level = null, CoopFightOf? coopFight = null, bool guest = false)
    {
        // A helper's own plan there is kept too, or leaving would be a free reroll.
        var settled = guest ? (await ReplaceOpenRunsCarryingAsync(gameInstanceId, userId, siteId, DateTime.UtcNow, coop: true)).Plan
            : await ReplaceMarchesRunsAsync(gameInstanceId, userId, remove: coopFight == null);
        if (leg != null)
        {
            // It has gone in: what it was sent for is done.
            PartyService.ClearPurpose(leg.Company);
            leg.Progress.MarchesTries++;
            leg.Progress.UpdatedAt = DateTime.UtcNow;
        }

        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LocationId = siteId,
            LocationType = (int)MarchesRules.SiteType,
            FighterIdsJson = MarchingArmy.WriteIds(fighters),
            StartedAt = DateTime.UtcNow,
            AttemptKey = attemptKey,
            FightLevel = level ?? MarchesRules.LevelAt(leg?.Progress.MarchesTries ?? 0),
            CoopFightId = coopFight?.Id,
            CoopPlayers = coopFight?.Players,
            CoopHeroes = coopFight?.Heroes,
            CoopGuest = coopFight == null ? null : guest,
        };
        // At his full strength, whatever he has eased to.
        var plan = settled;
        if (plan != null) StoreDrops(run, plan);
        else await PlanDropsAsync(run, MarchesRules.BaseLevel, MarchesRules.Tier, MarchesRules.SiteType);
        _context.PveRuns.Add(run);
        await _context.SaveChangesAsync();

        _logger.LogInformation("Marches run {RunId} opened by {User} at {Site} (level {Level}, try {Try}, coop {Coop}).",
            run.Id, userId, siteId, run.FightLevel, leg?.Progress.MarchesTries, coopFight == null ? "-" : guest ? "guest" : "host");
        return run;
    }

    /// <summary>The fight a run was opened for: at its own level, though more tries may have been counted since.</summary>
    private static MarchesEncounterDto MarchesEncounterOf(PveRun run, int season) =>
        MarchesEncounterFor(run.GameInstanceId, season, run.UserId, SiteSpec.RegionIdOf(run.LocationId)!, run.FightLevel ?? MarchesRules.BaseLevel);

    /// <summary>
    /// A player's warlord as they would meet him at their next try (that try counted), or null with none camped: a fight together's
    /// encounter, read before the host's run counts it. Reads only.
    /// </summary>
    internal async Task<MarchesEncounterDto?> NextMarchesEncounterAsync(Guid gameInstanceId, string userId)
    {
        var progress = await _context.FirstStepsProgress.AsNoTracking()
            .FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
        if (progress?.MarchesRegionId == null || progress.RoadKeys.Contains(RoadRules.Marches)) return null;
        int season = await _context.GameInstances.Where(g => g.Id == gameInstanceId).Select(g => g.SeasonNumber).FirstOrDefaultAsync();
        return MarchesEncounterFor(gameInstanceId, season, userId, progress.MarchesRegionId, MarchesRules.LevelAt(progress.MarchesTries + 1));
    }

    /// <summary>A player's warlord at a level: his camp, his ease and his seed are theirs (a fight together: the host's, for both).</summary>
    internal static MarchesEncounterDto MarchesEncounterFor(Guid gameInstanceId, int season, string userId, string regionId, int level) =>
        new(regionId, level, MarchesRules.Tier, MarchesRules.BaseLevel - level, MarchesRules.SeedKey(gameInstanceId.ToString(), season, userId));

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
        // A fight together (coop-fights #6): the fight's pay at its share; the piece and the crystal stay whole.
        SplitPay(run, rewards);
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
                }, guest: run.CoopGuest == true);
        }
        await _context.SaveChangesAsync();

        _logger.LogInformation("The Warlord of the Marches fell to {User} at {Region} (run {RunId}, level {Level}, try {Try}): {Xp} XP, {Gold} gold, reward {Piece} and {Lure}.",
            userId, regionId, run.Id, level, progress.MarchesTries, rewards.Experience, rewards.Gold, piece?.ItemName ?? "none", lure ?? "none");

        return (new PveOutcome(PveError.None), new PveClaimResponse(
            run.LocationId, nameof(ConquestOutcome.RemoveLocation), rewards.Experience, items, 0, materials,
            rewards.Gold, goldBalance, WorldRewards: false, LockedUntil: null, WorldRewardsBackAt: null,
            Marches: new MarchesWinDto(regionId, piece?.Id, lure)));
    }

    /// <summary>
    /// The helper's side of the Warlord of the Marches felled together (coop-fights #6): the fight's pay at the host's level, split,
    /// their drops and their kills. Nothing of the host's road: no key, no piece, no crystal, no chapter. The run is already taken.
    /// </summary>
    internal async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimMarchesGuestAsync(Guid gameInstanceId, string userId,
        PveRun run, PveClaimRequest request)
    {
        int level = run.FightLevel ?? MarchesRules.BaseLevel;
        var rewards = Price(level, MarchesRules.Tier, MarchesRules.SiteType);
        SplitPay(run, rewards);
        var (items, materials) = DropsForClaim(run, request.KillCount,
            RunRewardCalculator.PlannedEnemies(MarchesRules.Tier, _content.RunTuning, MarchesRules.SiteType),
            level, MarchesRules.Tier, MarchesRules.SiteType);

        string source = $"coop-helper-claim run={run.Id}";
        await _wallet.GrantAsync(gameInstanceId, userId, materials, source);
        await _items.GrantAsync(gameInstanceId, userId, items, source);
        long goldBalance = await _gold.GrantAsync(gameInstanceId, userId, rewards.Gold, source);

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
                }, guest: run.CoopGuest == true);
        }
        await _context.SaveChangesAsync();

        _logger.LogInformation("Co-op helper {User} paid for the Warlord of the Marches at {Region} (run {RunId}, level {Level}): {Xp} XP, {Gold} gold, {Items} item(s).",
            userId, regionId, run.Id, level, rewards.Experience, rewards.Gold, items.Count);
        return (new PveOutcome(PveError.None), new PveClaimResponse(run.LocationId, nameof(ConquestOutcome.None), rewards.Experience,
            items, 0, materials, rewards.Gold, goldBalance, WorldRewards: false, LockedUntil: null, WorldRewardsBackAt: null));
    }
}
