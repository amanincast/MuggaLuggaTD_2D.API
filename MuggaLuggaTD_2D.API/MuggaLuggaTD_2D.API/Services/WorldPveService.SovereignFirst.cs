using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The Sovereign Beyond itself (design worlds-story §4.4, Unity repo): one boss alone, for a player who has finished their road, won once
/// a season, alone or with a party. Unlike an attempt at its Echo it is a run like any other: begun, won or lost, claimed. A loss costs
/// nothing. Both halves are in the realm's turn, in the season.
/// </summary>
public partial class WorldPveService
{
    /// <summary>What waits there: the same for everyone in the realm all season.</summary>
    public static RiftEncounterDto SovereignFirstEncounter(Guid gameInstanceId, int season)
    {
        string key = SovereignRules.FirstKey(gameInstanceId.ToString(), season);
        return new RiftEncounterDto(Guid.Empty, RiftKind.Great, RiftRules.HeartIndex, OtherWorldRules.Id(OtherWorld.Riftborn),
            SovereignRules.FirstStrength.Level, RiftbornWorldRules.WaveTier, SovereignRules.Donor(key), SovereignRules.Modifiers(key),
            SiteId: SovereignRules.FirstSiteId, Key: key, Land: SovereignRules.Land(key));
    }

    public async Task<(PveOutcome Outcome, Guid RunId, RiftEncounterDto? Encounter)> BeginSovereignFirstAsync(
        Guid gameInstanceId, string userId, PveBeginRequest request)
    {
        if (!ContractMatches(request.SharedContractVersion, out var mismatch))
            return (mismatch, Guid.Empty, null);
        if (request.Empower != 0)
            return (new PveOutcome(PveError.NotPveTarget, "The Sovereign can't be empowered: it is as strong as it is."), Guid.Empty, null);

        var encounter = SovereignFirstEncounter(gameInstanceId, await RiftbornWorldService.SeasonAsync(_context, gameInstanceId));
        if (await SameAttemptAsync(gameInstanceId, userId, request) is { } resent)
            return (new PveOutcome(PveError.None), resent.Id, encounter);

        var (refused, leg) = await CheckSovereignFirstAsync(gameInstanceId, userId, request.PartyId);
        if (leg == null) return (refused, Guid.Empty, null);
        var run = await OpenSovereignFirstAsync(gameInstanceId, userId, encounter, leg.Fighters, leg.Company, request.AttemptKey);
        return (new PveOutcome(PveError.None), run.Id, encounter);
    }

    /// <summary>The host's side of the fight, checked: the company beyond the gate and who fights.</summary>
    internal sealed record SovereignLeg(PlayerParty Company, List<string> Fighters);

    /// <summary>Whether this player may fight the Sovereign now, with the <paramref name="heroes"/> of a fight together if named. Writes nothing.</summary>
    internal async Task<(PveOutcome Outcome, SovereignLeg? Leg)> CheckSovereignFirstAsync(Guid gameInstanceId, string userId, Guid? partyId,
        IReadOnlyCollection<string>? heroes = null)
    {
        if (_sovereign == null) return (new PveOutcome(PveError.LocationNotFound, "There is no such place."), null);
        if (await _sovereign.WhyNotFirstAsync(gameInstanceId, userId) is { } why) return (new PveOutcome(PveError.NotPveTarget, why), null);
        var (company, fighters, unready) = await BeyondTheGateAsync(gameInstanceId, userId, partyId, heroes);
        return company == null ? (unready!, null) : (new PveOutcome(PveError.None), new SovereignLeg(company, fighters));
    }

    /// <summary>
    /// The run, after <see cref="CheckSovereignFirstAsync"/>. Alone, it closes the player's other open fight there. It plans no drops: a win
    /// pays a chest, rolled at the claim, which comes once a season.
    /// </summary>
    internal async Task<PveRun> OpenSovereignFirstAsync(Guid gameInstanceId, string userId, RiftEncounterDto encounter, List<string> fighters,
        PlayerParty? company, string? attemptKey = null, CoopFightOf? coopFight = null, bool guest = false)
    {
        if (coopFight == null)
            _context.PveRuns.RemoveRange(await _context.PveRuns.Where(r => r.GameInstanceId == gameInstanceId && r.UserId == userId
                && r.ClaimedAt == null && r.LocationId == SovereignRules.FirstSiteId && r.CoopFightId == null).ToListAsync());
        if (company != null) PartyService.ClearPurpose(company);

        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LocationId = SovereignRules.FirstSiteId,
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
        StoreDrops(run, new List<RunDrop>());
        _context.PveRuns.Add(run);
        // Chapter X: stood against it. A begin leaves nothing the road could read later, as the next one takes this run away.
        if (!guest) await RoadRecord.NoteAsync(_context, gameInstanceId, userId, RoadRules.Stand);
        await _context.SaveChangesAsync();

        _logger.LogInformation("The Sovereign's first pass opened by {User} (run {RunId}, level {Level}, {Mutators}, coop {Coop}).",
            userId, run.Id, encounter.Level, string.Join("+", encounter.Mutators), coopFight == null ? "-" : guest ? "guest" : "host");
        return run;
    }

    /// <summary>The fight's price: a road win's of its tier, for one enemy.</summary>
    private PvePayDto SovereignFirstPay()
    {
        var r = Price(RoadPriceLevel, RiftbornWorldRules.WaveTier, RiftRules.SiteType);
        return new PvePayDto(RiftbornWorldRules.Paid(r.Experience, RiftbornWorldRules.SovereignTier, 0),
            RiftbornWorldRules.Paid(r.Gold, RiftbornWorldRules.SovereignTier, 0), 1);
    }

    private PveOutcome? WhySovereignTooFast(PveRun run, string userId) =>
        WhyTooFast(run, userId, SovereignRules.FirstLeastSeconds, DateTime.UtcNow, "first pass of the Sovereign", "The Sovereign stands",
            "The Sovereign fell sooner than any company can bring it down");

    /// <summary>A win: written down for the player and the realm, then paid, with a chest of a road's last tier.</summary>
    private async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimSovereignFirstAsync(
        Guid gameInstanceId, string userId, PveRun run, PveClaimRequest request)
    {
        if (_sovereign == null) return (new PveOutcome(PveError.LocationNotFound, "There is no such place."), null);
        var now = DateTime.UtcNow;
        if (WhySovereignTooFast(run, userId) is { } tooFast)
            return (tooFast, null);

        await TakeRunAsync(run, now);
        if (await _sovereign.FellAsync(gameInstanceId, userId) is not { } fell)
            return (new PveOutcome(PveError.RunAlreadyClaimed, "You have felled the Sovereign already this season."), null);

        var chest = QuestRules.RollChest(_content.DroppableItems.ToList(), Random.Shared, RiftbornWorldRules.PrizeLevel,
            RiftbornWorldRules.ChestRarity(RiftbornWorldRules.SovereignTier), RiftbornWorldRules.LowestGearTier(RiftbornWorldRules.SovereignTier, 0));
        var (rewards, goldBalance) = await PaySovereignFirstAsync(gameInstanceId, userId, run, request, chest, $"sovereign-first run={run.Id}");

        _logger.LogInformation("The Sovereign felled by {User} (run {RunId}, realm's first {First}): {Xp} XP, {Items} item(s).",
            userId, run.Id, fell.First, rewards.Experience, rewards.Items.Count);
        return (new PveOutcome(PveError.None), new PveClaimResponse(
            run.LocationId, nameof(ConquestOutcome.RemoveLocation), rewards.Experience, rewards.Items, 0, new List<MaterialGrant>(),
            rewards.Gold, goldBalance, WorldRewards: true, LockedUntil: null, WorldRewardsBackAt: null,
            Sovereign: new SovereignWinDto(fell.First, chest.Select(p => p.Id).ToList(), fell.EchoAt)));
    }

    /// <summary>
    /// The helper's side of a first pass won together: the fight's experience and gold at their share, and their kill. The Sovereign is
    /// felled for the host only, and so is its chest. The run is already taken; a claim too soon gives it back.
    /// </summary>
    internal async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimSovereignFirstGuestAsync(Guid gameInstanceId, string userId,
        PveRun run, PveClaimRequest request)
    {
        if (WhySovereignTooFast(run, userId) is { } tooFast)
        {
            run.ClaimedAt = null;
            await _context.SaveChangesAsync();
            return (tooFast, null);
        }
        var (rewards, goldBalance) = await PaySovereignFirstAsync(gameInstanceId, userId, run, request, new(), $"coop-helper-claim run={run.Id}");
        _logger.LogInformation("Co-op helper {User} paid at the Sovereign's first pass (run {RunId}): {Xp} XP, {Gold} gold.",
            userId, run.Id, rewards.Experience, rewards.Gold);
        return (new PveOutcome(PveError.None), new PveClaimResponse(run.LocationId, nameof(ConquestOutcome.None), rewards.Experience,
            rewards.Items, 0, new List<MaterialGrant>(), rewards.Gold, goldBalance, WorldRewards: false, LockedUntil: null, WorldRewardsBackAt: null));
    }

    private async Task<(RunRewards Rewards, long GoldBalance)> PaySovereignFirstAsync(Guid gameInstanceId, string userId, PveRun run,
        PveClaimRequest request, List<StateManagement.Models.ItemSaveData> prizes, string source)
    {
        var pay = SovereignFirstPay();
        var rewards = new RunRewards { Experience = pay.Experience, Gold = pay.Gold, Items = prizes };
        SplitPay(run, rewards);
        if (rewards.Items.Count > 0) await _items.GrantAsync(gameInstanceId, userId, rewards.Items, source);
        long goldBalance = await _gold.GrantAsync(gameInstanceId, userId, rewards.Gold, source);

        if (_quests != null)
        {
            var donor = SovereignFirstEncounter(gameInstanceId, await RiftbornWorldService.SeasonAsync(_context, gameInstanceId)).DonorBiome;
            await _quests.RecordAsync(gameInstanceId, userId, new QuestDeed
            {
                RegionId = null,
                Kills = new Dictionary<string, int>(_quests.ClampKillsOfOne(request.Kills, donor))
            }, guest: run.CoopGuest == true);
        }
        return (rewards, goldBalance);
    }
}
