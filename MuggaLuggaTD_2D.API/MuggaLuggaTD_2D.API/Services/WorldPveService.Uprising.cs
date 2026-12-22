using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The horde fought at the walls (bases B8b, <see cref="UprisingRules"/>): the land's holder fights it on their own base, once, at any time before it
/// strikes. The fight holds the gathering, so begin, claim and giving up change the map, under the realm's lock. Nothing the client says of the
/// land is read: what a lost fight breaks is the server's to choose (<see cref="HordeReturnService.LostAtTheWallsAsync"/>).
/// </summary>
public partial class WorldPveService
{
    private static (JsonNode Node, WorldRegionData Region)? UprisingAt(JsonNode? world, string siteId) =>
        UprisingRules.RegionIdOf(siteId) is { } regionId && WorldRegionBlob.FindRegion(world, regionId) is { } node
            ? (node, WorldRegionBlob.ReadRegion(node)) : null;

    /// <summary>Goes to fight it, with a company at rest in the region that is led by hand.</summary>
    public Task<(PveOutcome Outcome, Guid RunId)> BeginUprisingAsync(Guid gameInstanceId, string userId, PveBeginRequest request) =>
        RealmLock.RunAsync(_context, gameInstanceId, async realm =>
        {
            if (!ContractMatches(request.SharedContractVersion, out var mismatch)) return (mismatch, Guid.Empty);
            var world = await realm.LoadMapAsync();
            if (world == null || _tending == null) return (new PveOutcome(PveError.WorldNotFound, "World view data not found."), Guid.Empty);

            var now = _tending.Clock();
            var at = UprisingAt(world, request.SiteId);
            bool besieged = at != null && await FactionService.IsBesiegedAsync(_context, gameInstanceId, at.Value.Region.RegionId);
            if (UprisingRules.WhyNot(at?.Region!, userId, now, besieged) is { } why) return (new PveOutcome(PveError.SiteClosed, why), Guid.Empty);
            var (node, region) = at!.Value;

            var (refused, company, fighters) = await CompanyForTheWallsAsync(gameInstanceId, userId, world, region, request.PartyId);
            if (refused != null) return (refused, Guid.Empty);

            var gathering = region.Gathering!;
            // A begin sent again keeps its hold, and is fought for all it is worth, whatever was said of the first.
            bool meets = gathering.MetUntilUtcTicks == 0 || gathering.FoughtOut;
            if (meets)
            {
                if (gathering.MetUntilUtcTicks == 0) UprisingRules.Meet(gathering, now);
                gathering.FoughtOut = false;
                WorldRegionBlob.StartGathering(node, gathering);
            }

            var run = await OpenAtTheWallsAsync(gameInstanceId, userId, request.SiteId, region, company!, fighters, now,
                new DateTime(gathering.StartedAtUtcTicks, DateTimeKind.Utc));

            if (meets) await realm.SaveMapAsync(_hub);
            else await _context.SaveChangesAsync();
            _logger.LogInformation("Uprising run {RunId} opened by {User} at {Region} (level {Level}).", run.Id, userId, region.RegionId, run.FightLevel);
            return (new PveOutcome(PveError.None), run.Id);
        });

    /// <summary>The company that goes to a fight at the walls of a land, a horde's or an army's: one the player leads, at rest in it, whose heroes can fight.</summary>
    private async Task<(PveOutcome? Refused, PlayerParty? Company, List<string> Fighters)> CompanyForTheWallsAsync(
        Guid gameInstanceId, string userId, JsonNode world, WorldRegionData region, Guid? partyId)
    {
        var company = partyId == null ? null : await PartyService.CompanyInRegionAsync(_context, gameInstanceId, userId, partyId.Value, region.RegionId);
        if (company == null) return (new PveOutcome(PveError.NoCompanyThere, "A company you lead has to be at rest in that land to fight for it."), null, new());
        var fighters = MarchingArmy.ReadIds(company.CharacterIdsJson).Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        return await PartyService.WhyCannotFightAsync(_context, _logger, world, gameInstanceId, userId, fighters) is { } unavailable
            ? (new PveOutcome(PveError.FightersUnavailable, unavailable), null, fighters) : (null, company, fighters);
    }

    /// <summary>Opens the run of a fight at the walls; one begun again keeps the drops planned since <paramref name="since"/>. Saves nothing.</summary>
    private async Task<PveRun> OpenAtTheWallsAsync(Guid gameInstanceId, string userId, string siteId, WorldRegionData region, PlayerParty company,
        List<string> fighters, DateTime now, DateTime since)
    {
        int level = UprisingRules.LevelOf(region);
        var carried = (await ReplaceOpenRunsCarryingAsync(gameInstanceId, userId, siteId, now, since)).Plan;
        PartyService.ClearPurpose(company);
        var run = new PveRun
        {
            GameInstanceId = gameInstanceId, UserId = userId, LocationId = siteId, LocationType = (int)HordeRules.SiteType,
            FighterIdsJson = MarchingArmy.WriteIds(fighters), StartedAt = now, FightLevel = level
        };
        if (carried != null) StoreDrops(run, carried);
        else await PlanDropsAsync(run, level, Math.Max(1, region.Tier), HordeRules.SiteType);
        _context.PveRuns.Add(run);
        return run;
    }

    /// <summary>The horde was beaten at the walls: it is gone, the land is safe for a while, and the fight pays a camp's clear, as much of it as still stood.</summary>
    private async Task<(PveOutcome Outcome, PveClaimResponse? Response, JsonNode? World)> ClaimUprisingAsync(
        RealmLock realm, Guid gameInstanceId, string userId, PveRun run, PveClaimRequest request)
    {
        var world = await realm.LoadMapAsync();
        if (world == null || _tending == null) return (new PveOutcome(PveError.WorldNotFound, "World view data not found."), null, null);
        // The land first, and kept whatever becomes of the claim.
        var now = _tending.Clock();
        if (await _tending.SettleOwnerAsync(gameInstanceId, userId, world, now)) await realm.SaveMapAsync(_hub);

        if ((now - run.StartedAt) < TroubleRoad.LeastFight)
            return (new PveOutcome(PveError.RunTooFast, "That fight was over sooner than a horde can come to the walls."), null, null);

        var at = UprisingAt(world, run.LocationId);
        string? why = at?.Region.IsOwnedByPlayer(userId) != true ? "That land is no longer yours."
            : at.Value.Region.Gathering == null || at.Value.Region.Gathering.StartedAtUtcTicks > run.StartedAt.Ticks ? "That horde is gone."
            : !UprisingRules.IsHeld(at.Value.Region, now) ? "The fight went on too long: the horde got past you."
            : null;
        await TakeRunAsync(run, now);
        if (why != null)
        {
            // Beaten too late is fought to the end, not left.
            if (HordeReturnService.FoughtOut(world, run.LocationId, userId, run.StartedAt, now)) await realm.SaveMapAsync(_hub);
            return (new PveOutcome(PveError.SiteClosed, why), null, null);
        }

        var (node, region) = at!.Value;
        WorldRegionBlob.EndGathering(node, now + HordeReturnRules.SafeAfterBeating(region));
        var response = await PayAtTheWallsAsync(gameInstanceId, userId, run, request, region, UprisingRules.ShareStanding(region), "uprising-claim");
        _logger.LogInformation("The horde at {Region} was beaten at the walls by {User} (run {RunId}): {Xp} XP, {Gold} gold.", region.RegionId, userId, run.Id,
            response.Experience, response.Gold);
        return (new PveOutcome(PveError.None), response, world);
    }

    /// <summary>Pays for a fight won at the walls: a camp's clear at its level, and its drops, as much of it as <paramref name="share"/> says still stood.</summary>
    private async Task<PveClaimResponse> PayAtTheWallsAsync(Guid gameInstanceId, string userId, PveRun run, PveClaimRequest request, WorldRegionData region,
        double share, string ledger)
    {
        var rewards = PriceAtTheWalls(region, share);
        int planned = RunRewardCalculator.PlannedEnemies(Math.Max(1, region.Tier), _content.RunTuning, HordeRules.SiteType);
        var (items, materials) = DropsForClaim(run, (int)Math.Ceiling(planned * share), planned, UprisingRules.LevelOf(region), Math.Max(1, region.Tier), HordeRules.SiteType);
        rewards.Items = items;
        await _context.SaveChangesAsync();

        string source = $"{ledger} run={run.Id}";
        await _wallet.GrantAsync(gameInstanceId, userId, materials, source);
        await _items.GrantAsync(gameInstanceId, userId, rewards.Items, source);
        long goldBalance = await _gold.GrantAsync(gameInstanceId, userId, rewards.Gold, source);
        if (_quests != null)
            await _quests.RecordAsync(gameInstanceId, userId, new QuestDeed
            {
                RegionId = region.RegionId,
                Kills = new Dictionary<string, int>(_quests.ClampKills(request.Kills, region.Biome, Math.Max(1, region.Tier), HordeRules.SiteType))
            });

        return new PveClaimResponse(run.LocationId, nameof(ConquestOutcome.RemoveLocation), rewards.Experience,
            rewards.Items, 0, materials, rewards.Gold, goldBalance, WorldRewards: false, LockedUntil: null, WorldRewardsBackAt: null);
    }

    private async Task<PvePayDto?> UprisingPayPreviewAsync(Guid gameInstanceId, string siteId)
    {
        var map = await _context.WorldViewGameData.AsNoTracking().Where(w => w.GameInstanceId == gameInstanceId).Select(w => w.GameData).FirstOrDefaultAsync();
        if (map == null || UprisingAt(JsonNode.Parse(map), siteId) is not { Region: { Gathering: not null } region }) return null;
        var pay = PriceAtTheWalls(region, UprisingRules.ShareStanding(region));
        return new PvePayDto(pay.Experience, pay.Gold, UprisingRules.Bands(region).Sum(b => b.Size));
    }

    /// <summary>Its experience and gold: a camp's clear at its leader's level, less the share of it broken on foot, which has been paid for.</summary>
    private RunRewards PriceAtTheWalls(WorldRegionData region, double share)
    {
        var rewards = Price(UprisingRules.LevelOf(region), Math.Max(1, region.Tier), HordeRules.SiteType);
        rewards.Experience = Math.Max(1, (long)Math.Round(rewards.Experience * share, MidpointRounding.AwayFromZero));
        rewards.Gold = GoldRules.GoldForClear(rewards.Experience);
        return rewards;
    }
}
