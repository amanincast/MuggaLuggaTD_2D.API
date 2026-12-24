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

        var (refused, leg) = await CheckGateAsync(gameInstanceId, userId, request.SiteId, request.PartyId);
        if (leg == null) return (refused, Guid.Empty, null);
        var run = await OpenGateAsync(gameInstanceId, userId, request.SiteId, encounter, leg.Fighters, leg.Company, request.AttemptKey);
        return (new PveOutcome(PveError.None), run.Id, encounter);
    }

    /// <summary>The host's side of a fight at the gate, checked: the company at the gate and who fights.</summary>
    internal sealed record GateLeg(PlayerParty Company, List<string> Fighters);

    /// <summary>
    /// Whether this player may fight at a place of the gate now: open, its places in order, the company at the gate, its fighters free.
    /// A fight together names the <paramref name="heroes"/> of the company that go in. Writes nothing.
    /// </summary>
    internal async Task<(PveOutcome Outcome, GateLeg? Leg)> CheckGateAsync(Guid gameInstanceId, string userId, string siteId, Guid? partyId,
        IReadOnlyCollection<string>? heroes = null)
    {
        if (!RiftbornWorldRules.TryParseGateSiteId(siteId, out int place))
            return (new PveOutcome(PveError.LocationNotFound, "There is no such fight at the gate."), null);
        int season = await RiftbornWorldService.SeasonAsync(_context, gameInstanceId);
        var worldRow = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        var world = worldRow == null ? null : JsonNode.Parse(worldRow.GameData);
        if (world == null) return (new PveOutcome(PveError.WorldNotFound, "World view data not found."), null);

        bool open = await RiftbornWorldService.OpenedByAsync(_context, gameInstanceId, season) != null;
        int won = await RiftbornWorldService.WonAsync(_context, gameInstanceId, season, userId, WorldRegionBlob.ReadAllRegions(world));
        var why = RiftbornWorldRules.WhyNotGate(open, won, place);
        if (why != null) return (new PveOutcome(PveError.NotPveTarget, why), null);

        var (company, notThere) = await PartyService.CompanyAtTheGateAsync(_context, world, gameInstanceId, userId, partyId);
        if (company == null) return (new PveOutcome(PveError.NoCompanyThere, notThere!), null);

        var fighters = MarchingArmy.ReadIds(company.CharacterIdsJson)
            .Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        if (heroes != null)
        {
            var notThese = CoopRules.WhyNotHeroes(heroes, fighters);
            if (notThese != null) return (new PveOutcome(PveError.FightersUnavailable, notThese), null);
            fighters = heroes.ToList();
        }
        var cannot = await PartyService.WhyCannotFightAsync(_context, _logger, world, gameInstanceId, userId, fighters);
        if (cannot != null) return (new PveOutcome(PveError.FightersUnavailable, cannot), null);
        return (new PveOutcome(PveError.None), new GateLeg(company, fighters));
    }

    /// <summary>
    /// A gate fight's run, after <see cref="CheckGateAsync"/>. Alone, it closes the player's other open gate fight. The host's plan
    /// for the place is settled at their first try and kept on their record whole until they win it; a fight together
    /// (<paramref name="coopFight"/>) is paid each player's share of it. The helper (<paramref name="guest"/>) has a plan of their own, kept
    /// from their last try there together and never on their record.
    /// </summary>
    internal async Task<PveRun> OpenGateAsync(Guid gameInstanceId, string userId, string siteId, RiftEncounterDto encounter,
        List<string> fighters, PlayerParty? company, string? attemptKey = null, CoopFightOf? coopFight = null, bool guest = false)
    {
        RiftbornWorldRules.TryParseGateSiteId(siteId, out int place);
        int season = await RiftbornWorldService.SeasonAsync(_context, gameInstanceId);
        if (coopFight == null)
        {
            // One fight open at the gate at a time. Only the gate's: another world's leg or attempt is settled by its own rules.
            var gateSites = RiftbornWorldRules.GateSiteIds.ToList();
            _context.PveRuns.RemoveRange(await _context.PveRuns
                .Where(r => r.GameInstanceId == gameInstanceId && r.UserId == userId && r.ClaimedAt == null && gateSites.Contains(r.LocationId)
                            && r.CoopFightId == null)   // a fight together's are settled with its other player
                .ToListAsync());
        }
        if (company != null) PartyService.ClearPurpose(company);

        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LocationId = siteId,
            LocationType = (int)RiftRules.SiteType,
            FighterIdsJson = MarchingArmy.WriteIds(fighters),
            StartedAt = DateTime.UtcNow,
            AttemptKey = attemptKey,
            FightLevel = encounter.Level,
            CoopFightId = coopFight?.Id,
            CoopPlayers = coopFight?.Players,
            CoopHeroes = coopFight?.Heroes,
            CoopGuest = coopFight == null ? null : guest,
        };

        List<RunDrop>? plan = null;
        if (!guest)
        {
            // What the place drops is settled at the first try and kept until it is won.
            var traveller = await RiftbornWorldService.TravellerAsync(_context, gameInstanceId, season, userId);
            var plans = GatePlansOf(traveller);
            bool settled = plans.TryGetValue(place, out plan) && plan != null;
            if (!settled) plan = await PlanRiftDropsAsync(run, RiftKind.Great, place, encounter);
            if (!settled || Undrawn(plan!)) traveller.GateDropsJson = Keep(plans, place, plan!);
        }
        else plan = (await ReplaceOpenRunsCarryingAsync(gameInstanceId, userId, siteId, run.StartedAt, coop: true)).Plan;
        plan ??= await PlanRiftDropsAsync(run, RiftKind.Great, place, encounter);
        StoreDrops(run, plan);
        _context.PveRuns.Add(run);
        await _context.SaveChangesAsync();

        _logger.LogInformation("Gate fight {Place} opened by {User} (run {RunId}, level {Level}, tier {Tier}, {Donor}, {Mutators}, coop {Coop}).",
            place + 1, userId, run.Id, encounter.Level, encounter.Tier, encounter.DonorBiome, string.Join("+", encounter.Mutators),
            coopFight == null ? "-" : guest ? "guest" : "host");
        return run;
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
        await WinGatePlaceAsync(traveller, place);

        var (rewards, materials, goldBalance) = await PayRiftWinAsync(gameInstanceId, userId, run, request, encounter, 0, null, "gate-claim");

        int won = await RiftbornWorldService.WonAsync(_context, gameInstanceId, season, userId);
        _logger.LogInformation("Gate fight {Place} won by {User} (run {RunId}): {Xp} XP, {Items} item(s), won {Won}.",
            place + 1, userId, run.Id, rewards.Experience, rewards.Items.Count, won);
        return (new PveOutcome(PveError.None), new PveClaimResponse(
            run.LocationId, nameof(ConquestOutcome.RemoveLocation), rewards.Experience, rewards.Items, 0, materials,
            rewards.Gold, goldBalance, WorldRewards: true, LockedUntil: null, WorldRewardsBackAt: null,
            Gate: new RiftbornGateWinDto(place, won, RiftbornWorldRules.GatePassed(won))));
    }

    /// <summary>
    /// The helper's side of a gate fight won together: the rift fight's pay at its share, their drops and kills, and the place won for them too,
    /// in any order (Mike, 2026-12-23: a fight counts for each player as if they had fought it alone). Written here, not as the win is stored: the
    /// trial's row is written under the realm's lock, which a claim holds. The run is already taken.
    /// </summary>
    internal async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimGateGuestAsync(Guid gameInstanceId, string userId,
        PveRun run, PveClaimRequest request)
    {
        RiftbornWorldRules.TryParseGateSiteId(run.LocationId, out int place);
        int season = await RiftbornWorldService.SeasonAsync(_context, gameInstanceId);
        var encounter = EncounterOfGate(gameInstanceId, season, place);
        var traveller = await RiftbornWorldService.TravellerAsync(_context, gameInstanceId, season, userId);
        if (!RiftbornWorldRules.GateIsWon(traveller.GateWon, place)) await WinGatePlaceAsync(traveller, place);

        var (rewards, materials, goldBalance) = await PayRiftWinAsync(gameInstanceId, userId, run, request, encounter, 0, null, "coop-helper-claim");
        int won = await RiftbornWorldService.WonAsync(_context, gameInstanceId, season, userId);
        _logger.LogInformation("Co-op helper {User} paid at gate fight {Place} (run {RunId}): {Xp} XP, {Gold} gold, {Items} item(s).",
            userId, place + 1, run.Id, rewards.Experience, rewards.Gold, rewards.Items.Count);
        return (new PveOutcome(PveError.None), new PveClaimResponse(run.LocationId, nameof(ConquestOutcome.None), rewards.Experience,
            rewards.Items, 0, materials, rewards.Gold, goldBalance, WorldRewards: false, LockedUntil: null, WorldRewardsBackAt: null,
            Gate: new RiftbornGateWinDto(place, won, RiftbornWorldRules.GatePassed(won))));
    }

    /// <summary>A place of the trial won: what it was to drop is settled no more.</summary>
    private async Task WinGatePlaceAsync(RiftbornTraveller traveller, int place)
    {
        traveller.GateWon |= 1 << place;
        var plans = GatePlansOf(traveller);
        plans.Remove(place);
        traveller.GateDropsJson = plans.Count == 0 ? null : JsonSerializer.Serialize(plans, DropJson);
        await _context.SaveChangesAsync();
    }
}
