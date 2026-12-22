using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The trial at the Riftborn's gate (design riftborn-world §4.3, Unity repo; next-direction #18): a Great Rift's three
/// fights, at the weakest Great Rift's strength, fought from the player's capital. Each is won once a season, here or at a
/// Great Rift, and pays once. It seals nothing and gives no chest. Both halves run under the realm's lock.
/// </summary>
public partial class WorldPveService
{
    /// <summary>Opens the trial's next fight with the company the request names. The encounter is a rift fight's.</summary>
    public async Task<(PveOutcome Outcome, Guid RunId, RiftEncounterDto? Encounter)> BeginGateAsync(
        Guid gameInstanceId, string userId, PveBeginRequest request)
    {
        if (!ContractMatches(request.SharedContractVersion, out var mismatch))
            return (mismatch, Guid.Empty, null);
        if (!RiftbornWorldRules.TryParseGateSiteId(request.SiteId, out int place))
            return (new PveOutcome(PveError.LocationNotFound, "There is no such fight at the gate."), Guid.Empty, null);
        if (request.Empower != 0)
            return (new PveOutcome(PveError.NotPveTarget, "The fights at the gate can't be empowered."), Guid.Empty, null);

        int season = await RiftbornWorldService.SeasonAsync(_context, gameInstanceId);
        var encounter = EncounterOfGate(gameInstanceId, season, place);

        var resent = await SameAttemptAsync(gameInstanceId, userId, request);
        if (resent != null) return (new PveOutcome(PveError.None), resent.Id, encounter);

        var worldRow = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        var world = worldRow == null ? null : JsonNode.Parse(worldRow.GameData);
        if (world == null) return (new PveOutcome(PveError.WorldNotFound, "World view data not found."), Guid.Empty, null);

        bool open = await RiftbornWorldService.OpenedByAsync(_context, gameInstanceId, season) != null;
        int won = await RiftbornWorldService.WonAsync(_context, gameInstanceId, season, userId, WorldRegionBlob.ReadAllRegions(world));
        var why = RiftbornWorldRules.WhyNotGate(open, won, place);
        if (why != null) return (new PveOutcome(PveError.NotPveTarget, why), Guid.Empty, null);

        var (company, notThere) = await PartyService.CompanyAtTheGateAsync(_context, world, gameInstanceId, userId, request.PartyId);
        if (company == null) return (new PveOutcome(PveError.NoCompanyThere, notThere!), Guid.Empty, null);

        var fighters = MarchingArmy.ReadIds(company.CharacterIdsJson)
            .Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        var cannot = await PartyService.WhyCannotFightAsync(_context, _logger, world, gameInstanceId, userId, fighters);
        if (cannot != null) return (new PveOutcome(PveError.FightersUnavailable, cannot), Guid.Empty, null);

        // One fight open at the gate at a time. Only the gate's: another world's leg or attempt is settled by its own rules.
        var gateSites = RiftbornWorldRules.GateSiteIds.ToList();
        _context.PveRuns.RemoveRange(await _context.PveRuns
            .Where(r => r.GameInstanceId == gameInstanceId && r.UserId == userId && r.ClaimedAt == null && gateSites.Contains(r.LocationId)
                        && r.CoopFightId == null)   // a fight of two's are settled with its other player
            .ToListAsync());
        PartyService.ClearPurpose(company);

        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LocationId = request.SiteId,
            LocationType = (int)RiftRules.SiteType,
            FighterIdsJson = MarchingArmy.WriteIds(fighters),
            StartedAt = DateTime.UtcNow,
            AttemptKey = request.AttemptKey,
            FightLevel = encounter.Level,
        };

        // What the place drops is settled at the first try and kept until it is won.
        var traveller = await RiftbornWorldService.TravellerAsync(_context, gameInstanceId, season, userId);
        var plans = GatePlansOf(traveller);
        if (!plans.TryGetValue(place, out var plan) || plan == null)
        {
            plan = PlanRiftDrops(run, RiftKind.Great, place, encounter);
            plans[place] = plan;
            traveller.GateDropsJson = JsonSerializer.Serialize(plans, DropJson);
        }
        StoreDrops(run, plan);
        _context.PveRuns.Add(run);
        await _context.SaveChangesAsync();

        _logger.LogInformation("Gate fight {Place} opened by {User} with {Company} (run {RunId}, level {Level}, tier {Tier}, {Donor}, {Mutators}).",
            place + 1, userId, company.Name, run.Id, encounter.Level, encounter.Tier, encounter.DonorBiome, string.Join("+", encounter.Mutators));
        return (new PveOutcome(PveError.None), run.Id, encounter);
    }

    /// <summary>What waits at a place of the gate in this realm this season: the same for everyone in it.</summary>
    public static RiftEncounterDto EncounterOfGate(Guid gameInstanceId, int season, int place)
    {
        string key = RiftbornWorldRules.GateKey(gameInstanceId.ToString(), season);
        return new RiftEncounterDto(Guid.Empty, RiftKind.Great, place, OtherWorldRules.Id(OtherWorld.Riftborn),
            RiftbornWorldRules.GateLevel(place), RiftbornWorldRules.GateTier(place), RiftbornWorldRules.GateDonor(key),
            RiftbornWorldRules.GateMutators(key, place),
            SiteId: RiftbornWorldRules.GateSiteId(place), Key: key, Land: RiftbornWorldRules.GateLand(key));
    }

    private static Dictionary<int, List<RunDrop>> GatePlansOf(RiftbornTraveller traveller)
    {
        if (string.IsNullOrEmpty(traveller.GateDropsJson)) return new();
        try { return JsonSerializer.Deserialize<Dictionary<int, List<RunDrop>>>(traveller.GateDropsJson, DropJson) ?? new(); }
        catch (JsonException) { return new(); }
    }

    /// <summary>Pays a won fight of the trial, as a rift fight of its level pays, and writes the win down.</summary>
    private async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimGateAsync(
        Guid gameInstanceId, string userId, PveRun run, PveClaimRequest request)
    {
        RiftbornWorldRules.TryParseGateSiteId(run.LocationId, out int place);
        int season = await RiftbornWorldService.SeasonAsync(_context, gameInstanceId);
        var encounter = EncounterOfGate(gameInstanceId, season, place);
        var now = DateTime.UtcNow;

        var tooFast = WhyTooFast(run, userId, encounter.Tier, now, "The gate is as it was");
        if (tooFast != null) return (tooFast, null);

        await TakeRunAsync(run, now);

        var traveller = await RiftbornWorldService.TravellerAsync(_context, gameInstanceId, season, userId);
        if (RiftbornWorldRules.GateIsWon(traveller.GateWon, place))
            return (new PveOutcome(PveError.RunAlreadyClaimed, "You have won that fight at the gate already."), null);
        traveller.GateWon |= 1 << place;
        var plans = GatePlansOf(traveller);
        plans.Remove(place);
        traveller.GateDropsJson = plans.Count == 0 ? null : JsonSerializer.Serialize(plans, DropJson);
        await _context.SaveChangesAsync();

        var (rewards, materials, goldBalance) = await PayRiftWinAsync(gameInstanceId, userId, run, request, encounter, 0, null, "gate-claim");

        int won = await RiftbornWorldService.WonAsync(_context, gameInstanceId, season, userId);
        _logger.LogInformation("Gate fight {Place} won by {User} (run {RunId}): {Xp} XP, {Items} item(s), won {Won}.",
            place + 1, userId, run.Id, rewards.Experience, rewards.Items.Count, won);
        return (new PveOutcome(PveError.None), new PveClaimResponse(
            run.LocationId, nameof(ConquestOutcome.RemoveLocation), rewards.Experience, rewards.Items, 0, materials,
            rewards.Gold, goldBalance, WorldRewards: true, LockedUntil: null, WorldRewardsBackAt: null,
            Gate: new RiftbornGateWinDto(place, won, RiftbornWorldRules.GatePassed(won))));
    }
}
