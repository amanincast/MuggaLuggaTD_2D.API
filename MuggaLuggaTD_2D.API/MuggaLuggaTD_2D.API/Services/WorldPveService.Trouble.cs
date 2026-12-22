using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// Trouble met on the road (bases B8a, <see cref="TroubleRoad"/>): the land's owner fights it before it gets to what they built. The fight
/// holds it, so begin, claim and giving up all change the map, under the realm's lock. Nothing the client says of the land is read.
/// </summary>
public partial class WorldPveService
{
    /// <summary>
    /// Brings the player's land up to date before they fight in it: a guard may have seen to the trouble there already (bases B3d). Before
    /// the player's turn to begin (<see cref="OneBeginAtATimeAsync"/>), never inside it: it takes the realm's lock, which comes first.
    /// </summary>
    public Task SettleLandAsync(Guid gameInstanceId, string userId) =>
        _tending == null ? Task.CompletedTask : _tending.SettleIfDueAsync(gameInstanceId, userId);

    /// <summary>The trouble a road fight's site names, on a map, with its region and the place whose clear prices it.</summary>
    private sealed record RoadTrouble(JsonNode Node, WorldRegionData Region, TroubleStanding Trouble, SiteSpec Place);

    private static (RoadTrouble? Found, WorldRegionData? Region) RoadTroubleAt(JsonNode? world, string siteId)
    {
        if (!TroubleRoad.TryRead(siteId, out var regionId, out int id) || WorldRegionBlob.FindRegion(world, regionId) is not { } node) return (null, null);
        var region = WorldRegionBlob.ReadRegion(node);
        if (TroubleRoad.Find(region, id) is not { } trouble) return (null, region);
        var place = RegionGenerator.Generate(region).FindSite(trouble.SiteId);
        return (place == null ? null : new RoadTrouble(node, region, trouble, place), region);
    }

    /// <summary>Goes out to meet it, with a company at rest in the region that is led by hand.</summary>
    public Task<(PveOutcome Outcome, Guid RunId)> BeginTroubleAsync(Guid gameInstanceId, string userId, PveBeginRequest request) =>
        // An id that names no trouble is refused before the realm's lock: the controller doesn't take it for one.
        !TroubleRoad.TryRead(request.SiteId, out _, out _) ? Task.FromResult((new PveOutcome(PveError.SiteClosed, "It is gone."), Guid.Empty)) :
        RealmLock.RunAsync(_context, gameInstanceId, async realm =>
        {
            if (!ContractMatches(request.SharedContractVersion, out var mismatch)) return (mismatch, Guid.Empty);
            var world = await realm.LoadMapAsync();
            if (world == null || _tending == null) return (new PveOutcome(PveError.WorldNotFound, "World view data not found."), Guid.Empty);

            var now = _tending.Clock();
            var (road, region) = RoadTroubleAt(world, request.SiteId);
            if (TroubleRoad.WhyNot(region, road?.Trouble, userId, now) is { } why) return (new PveOutcome(PveError.SiteClosed, why), Guid.Empty);

            var company = request.PartyId == null ? null
                : await PartyService.CompanyInRegionAsync(_context, gameInstanceId, userId, request.PartyId.Value, region!.RegionId);
            if (company == null) return (new PveOutcome(PveError.NoCompanyThere, "A company you lead has to be at rest in that land to meet it."), Guid.Empty);
            var fighters = MarchingArmy.ReadIds(company.CharacterIdsJson)
                .Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
            if (await PartyService.WhyCannotFightAsync(_context, _logger, world, gameInstanceId, userId, fighters) is { } unavailable)
                return (new PveOutcome(PveError.FightersUnavailable, unavailable), Guid.Empty);

            // Begun again inside its hold, nothing on the map changes, so nobody is sent it.
            bool meets = road!.Trouble.MetUntilUtcTicks == 0;
            if (meets && !await _tending.ChangeTroubleAsync(gameInstanceId, userId, world, region!.RegionId, road.Trouble.Id, now, (_, t) => TroubleRoad.Meet(t, now)))
                return (new PveOutcome(PveError.SiteClosed, "It is gone."), Guid.Empty);

            // A game restarted inside the hold goes on with the same drops; one from an older trouble of this number does not.
            var (carried, _) = await ReplaceOpenRunsCarryingAsync(gameInstanceId, userId, request.SiteId, now, road.Trouble.CameAt);
            PartyService.ClearPurpose(company);
            var run = new PveRun
            {
                GameInstanceId = gameInstanceId, UserId = userId, LocationId = request.SiteId, LocationType = (int)road.Place.Type,
                FighterIdsJson = MarchingArmy.WriteIds(fighters), StartedAt = now, FightLevel = road.Trouble.Level
            };
            if (carried != null) StoreDrops(run, carried);
            else await PlanSiteDropsAsync(run, road.Trouble.Level, road.Place);
            _context.PveRuns.Add(run);

            if (meets) await realm.SaveMapAsync(_hub);
            else await _context.SaveChangesAsync();
            _logger.LogInformation("Road run {RunId} opened by {User} against {Trouble} (level {Level}).", run.Id, userId, request.SiteId, run.FightLevel);
            return (new PveOutcome(PveError.None), run.Id);
        });

    /// <summary>It was beaten on the road: gone, and paid a little more than a clear of its place (§4.1). What only the place gives, it doesn't.</summary>
    private async Task<(PveOutcome Outcome, PveClaimResponse? Response, JsonNode? World)> ClaimTroubleAsync(
        RealmLock realm, Guid gameInstanceId, string userId, PveRun run, PveClaimRequest request)
    {
        var world = await realm.LoadMapAsync();
        if (world == null || _tending == null) return (new PveOutcome(PveError.WorldNotFound, "World view data not found."), null, null);
        // The land first, and kept whatever becomes of the claim: a hold that ran out has been judged by now.
        var now = _tending.Clock();
        if (await _tending.SettleOwnerAsync(gameInstanceId, userId, world, now)) await realm.SaveMapAsync(_hub);

        if ((now - run.StartedAt) < TroubleRoad.LeastFight)
            return (new PveOutcome(PveError.RunTooFast, "That fight was over sooner than they can come up the road."), null, null);

        var (road, region) = RoadTroubleAt(world, run.LocationId);
        string? why = region?.IsOwnedByPlayer(userId) != true ? "That land is no longer yours."
            : road == null || road.Trouble.CameAt > run.StartedAt ? "It is gone."
            : !road.Trouble.IsHeldByPlayer(now) ? "It got past you before the fight was over."
            : null;
        await TakeRunAsync(run, now);
        if (why != null) return (new PveOutcome(PveError.SiteClosed, why), null, null);

        // The row's own: the map's copy doesn't say what a faction marched with.
        TroubleStanding? beaten = null;
        await _tending.ChangeTroubleAsync(gameInstanceId, userId, world, region!.RegionId, road!.Trouble.Id, now,
            (state, t) => { TroubleRules.Clear(state, t.Id, now); beaten = t; });
        if (beaten != null) await FactionService.RaidBeatenAsync(_context, gameInstanceId, beaten, world, now);
        await _context.SaveChangesAsync();

        var rewards = await PriceRoadAsync(gameInstanceId, world, road, run.StartedAt);
        // Beaten is all of it beaten: the whole plan, as many as the place would have held.
        int planned = RunRewardCalculator.PlannedEnemies(road.Trouble.Tier, _content.RunTuning, road.Place.Type);
        var (items, materials) = DropsForClaim(run, planned, planned, road.Trouble.Level, road.Trouble.Tier, road.Place.Type);
        rewards.Items = items;
        double rats = RatsAt(gameInstanceId, world, road, run.StartedAt);
        foreach (var grant in materials) grant.Quantity = (int)Math.Round(grant.Quantity * rats * TroubleRoad.Pay, MidpointRounding.AwayFromZero);

        string source = $"trouble-claim run={run.Id}";
        await _wallet.GrantAsync(gameInstanceId, userId, materials, source);
        await _items.GrantAsync(gameInstanceId, userId, rewards.Items, source);
        long goldBalance = await _gold.GrantAsync(gameInstanceId, userId, rewards.Gold, source);
        if (_quests != null)
            await _quests.RecordAsync(gameInstanceId, userId, new QuestDeed
            {
                RegionId = region.RegionId,
                Kills = new Dictionary<string, int>(_quests.ClampKills(request.Kills, region.Biome, road.Trouble.Tier, road.Place.Type))
            });

        _logger.LogInformation("Trouble {Trouble} met and beaten by {User} (run {RunId}): {Xp} XP, {Gold} gold.", run.LocationId, userId, run.Id,
            rewards.Experience, rewards.Gold);
        return (new PveOutcome(PveError.None), new PveClaimResponse(run.LocationId, nameof(ConquestOutcome.RemoveLocation), rewards.Experience,
            rewards.Items, 0, materials, rewards.Gold, goldBalance, WorldRewards: false, LockedUntil: null, WorldRewardsBackAt: null), world);
    }

    /// <summary>The fight was lost or given up: the trouble goes on, and is judged at once if it would have been there by now.</summary>
    private async Task LetTroubleGoAsync(Guid gameInstanceId, string userId, PveRun run)
    {
        if (_tending == null) return;
        await RealmLock.RunAsync(_context, gameInstanceId, async realm =>
        {
            var world = await realm.LoadMapAsync();
            var now = _tending.Clock();
            var (road, region) = RoadTroubleAt(world, run.LocationId);
            // A run of an older trouble by this number, or land that is no longer theirs: nothing of theirs is held.
            if (world == null || road == null || region?.IsOwnedByPlayer(userId) != true || road.Trouble.CameAt > run.StartedAt) return;
            await _tending.ChangeTroubleAsync(gameInstanceId, userId, world, region.RegionId, road.Trouble.Id, now, (_, t) => TroubleRoad.LetGo(t, now));
            await _context.SaveChangesAsync();
            await _tending.SettleOwnerAsync(gameInstanceId, userId, world, now);
            await realm.SaveMapAsync(_hub);
        });
    }

    private async Task<PvePayDto?> RoadPayPreviewAsync(Guid gameInstanceId, string siteId)
    {
        var map = await _context.WorldViewGameData.AsNoTracking().Where(w => w.GameInstanceId == gameInstanceId).Select(w => w.GameData).FirstOrDefaultAsync();
        var world = map == null ? null : JsonNode.Parse(map);
        if (world == null || RoadTroubleAt(world, siteId).Found is not { } road) return null;
        var pay = await PriceRoadAsync(gameInstanceId, world, road, DateTime.UtcNow);
        return new PvePayDto(pay.Experience, pay.Gold, RunRewardCalculator.PlannedEnemies(road.Trouble.Tier, _content.RunTuning, road.Place.Type));
    }

    private static double RatsAt(Guid gameInstanceId, JsonNode world, RoadTrouble road, DateTime at) =>
        RegionConditionRules.ClearPayFactor(RegionConditionRules.At(gameInstanceId.ToString(), road.Region.RegionId, at,
            WorldRegionBlob.ReadAllRegions(world)), road.Place.Type);

    /// <summary>Its experience and gold: the place's clear at its level, times <see cref="TroubleRoad.Pay"/>. The begin shows what the claim pays.</summary>
    private async Task<RunRewards> PriceRoadAsync(Guid gameInstanceId, JsonNode world, RoadTrouble road, DateTime at)
    {
        var rewards = Price(road.Trouble.Level, road.Trouble.Tier, road.Place.Type);
        ApplySiteFactors(rewards, RatsAt(gameInstanceId, world, road, at), await RealmGoalService.BoonOnAsync(_context, gameInstanceId, DateTime.UtcNow));
        rewards.Experience = (long)Math.Round(rewards.Experience * TroubleRoad.Pay, MidpointRounding.AwayFromZero);
        rewards.Gold = (long)Math.Round(rewards.Gold * TroubleRoad.Pay, MidpointRounding.AwayFromZero);
        return rewards;
    }

    /// <summary>What a fight at a place drops, decided as it begins (ClickUp 32): the fight shows these and the claim grants them.</summary>
    private async Task PlanSiteDropsAsync(PveRun run, int level, SiteSpec site)
    {
        var plan = await PlanDropsAsync(run, level, site.Tier, site.Type);
        // A cave turns up Glimmer, the delve's fuel (earth-kingdom #4, Mike's Q4).
        if (site.Type != LocationType.Dungeon) return;
        plan.AddRange(GlimmerRules.ForCave(site.Tier, RunRewardCalculator.PlannedEnemies(site.Tier, _content.RunTuning, site.Type), Random.Shared));
        StoreDrops(run, plan);
    }
}
