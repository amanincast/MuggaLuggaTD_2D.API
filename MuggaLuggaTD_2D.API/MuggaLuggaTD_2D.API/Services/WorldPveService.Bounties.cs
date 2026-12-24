using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using System.Text.Json.Nodes;

namespace MuggaLuggaTD_2D.API.Services;

public partial class WorldPveService
{
    // -----------------------------------------------------------------
    // Wanted champions (Active Content A)
    // -----------------------------------------------------------------

    /// <summary>
    /// Opens a run against a wanted champion (<c>bounty:{slot}</c>). It must be roaming and unclaimed; the
    /// player may go after it once an hour; and a company must be at rest in the region it stands
    /// in now. Returns the encounter, so the client builds the fight the server will pay for.
    /// </summary>
    public async Task<(PveOutcome Outcome, Guid RunId, BountyEncounterDto? Encounter)> BeginBountyAsync(
        Guid gameInstanceId, string userId, PveBeginRequest request)
    {
        if (!ContractMatches(request.SharedContractVersion, out var mismatch))
            return (mismatch, Guid.Empty, null);
        if (_bounties == null || !BountyRules.TryParseSiteId(request.SiteId, out long slot))
            return (new PveOutcome(PveError.LocationNotFound, "No such champion."), Guid.Empty, null);

        var (refused, leg) = await CheckBountyAsync(gameInstanceId, userId, request.SiteId, request.PartyId);
        if (leg == null) return (refused, Guid.Empty, null);
        var run = await OpenBountyAsync(gameInstanceId, userId, request.SiteId, leg.State, leg.Fighters, leg.Company);
        return (new PveOutcome(PveError.None), run.Id, EncounterOf(leg.State));
    }

    /// <summary>The host's side of a champion's hunt, checked: the champion as it stands, the company and who fights.</summary>
    internal sealed record BountyLeg(BountyState State, PlayerParty Company, List<string> Fighters);

    /// <summary>
    /// Whether this player may go after a champion now: roaming, unclaimed, their hour past, a company at rest where it stands, its
    /// fighters free. A fight together names the <paramref name="heroes"/> of the company that go in. Writes nothing.
    /// </summary>
    internal async Task<(PveOutcome Outcome, BountyLeg? Leg)> CheckBountyAsync(Guid gameInstanceId, string userId, string siteId, Guid? partyId,
        IReadOnlyCollection<string>? heroes = null)
    {
        var (state, gone) = await LiveBountyAsync(gameInstanceId, siteId);
        if (state == null) return (gone!, null);
        var champion = state.Champion;
        var now = DateTime.UtcNow;

        // One attempt an hour: lose, and wait.
        var last = await _bounties!.LastAttemptAsync(gameInstanceId, userId, siteId, now);
        if (last != null)
        {
            var minutes = Math.Max(1, (int)Math.Ceiling((last.Value + BountyRules.AttemptEvery - now).TotalMinutes));
            return (new PveOutcome(PveError.SiteLocked,
                $"You went after {champion.Name} lately. You may try again in {minutes} min."), null);
        }

        if (partyId == null)
            return (new PveOutcome(PveError.NoCompanyThere, "Send a company there first."), null);
        var company = await PartyService.CompanyInRegionAsync(_context, gameInstanceId, userId, partyId.Value, state.RegionId);
        if (company == null)
            return (new PveOutcome(PveError.NoCompanyThere,
                $"That company is not at rest where {champion.Name} stands. Send it there, and fight when it arrives."), null);

        var worldRow = await _context.WorldViewGameData.AsNoTracking().FirstAsync(w => w.GameInstanceId == gameInstanceId);
        var fighters = MarchingArmy.ReadIds(company.CharacterIdsJson)
            .Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        if (heroes != null)
        {
            var notThese = CoopRules.WhyNotHeroes(heroes, fighters);
            if (notThese != null) return (new PveOutcome(PveError.FightersUnavailable, notThese), null);
            fighters = heroes.ToList();
        }
        var why = await PartyService.WhyCannotFightAsync(_context, _logger, JsonNode.Parse(worldRow.GameData), gameInstanceId, userId, fighters);
        if (why != null)
            return (new PveOutcome(PveError.FightersUnavailable, why), null);
        return (new PveOutcome(PveError.None), new BountyLeg(state, company, fighters));
    }

    /// <summary>A champion still roaming and unclaimed now, or why not. Anyone's: the hunt is the realm's.</summary>
    internal async Task<(BountyState? State, PveOutcome? Gone)> LiveBountyAsync(Guid gameInstanceId, string siteId)
    {
        if (_bounties == null || !BountyRules.TryParseSiteId(siteId, out long slot))
            return (null, new PveOutcome(PveError.LocationNotFound, "No such champion."));
        var now = DateTime.UtcNow;
        var state = await _bounties.StateAsync(gameInstanceId, slot, now);
        if (state == null)
            return (null, new PveOutcome(PveError.LocationNotFound, "No such champion."));
        var champion = state.Champion;
        if (state.Row?.ClaimedByUserId != null)
            return (null, new PveOutcome(PveError.NotPveTarget, $"{champion.Name} has already been brought down."));
        if (!BountyRules.IsLive(slot, now, state.SeasonStart))
            return (null, new PveOutcome(PveError.NotPveTarget, now < BountyRules.SlotStart(slot)
                ? "No such champion has been seen yet."
                : $"{champion.Name} has escaped."));
        return (state, null);
    }

    /// <summary>The fight with a champion as it stands now: the same for whoever goes after it.</summary>
    internal BountyEncounterDto BountyEncounterOf(BountyState state) => EncounterOf(state);

    /// <summary>
    /// The champion's run, after <see cref="CheckBountyAsync"/>. In a fight together (<paramref name="coopFight"/>) each player's own,
    /// paid its share; the helper's (<paramref name="guest"/>) uses no hour of theirs (<c>BountyService.LastAttemptsAsync</c>).
    /// </summary>
    internal async Task<PveRun> OpenBountyAsync(Guid gameInstanceId, string userId, string siteId, BountyState state, List<string> fighters,
        PlayerParty? company, CoopFightOf? coopFight = null, bool guest = false)
    {
        // It has gone in: what it was sent for is done.
        if (company != null) PartyService.ClearPurpose(company);

        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LocationId = siteId,
            LocationType = (int)BountyRules.SiteType,
            FighterIdsJson = MarchingArmy.WriteIds(fighters),
            StartedAt = DateTime.UtcNow,
            CoopFightId = coopFight?.Id,
            CoopPlayers = coopFight?.Players,
            CoopHeroes = coopFight?.Heroes,
            CoopGuest = coopFight == null ? null : guest,
        };
        var encounter = EncounterOf(state);
        // What it drops, decided now (ClickUp 32, phase 2). The champion's chest is still the claim's.
        // A try together keeps what the last one there was going to drop: a helper goes in as often as they like, and would reroll it.
        var carried = coopFight == null ? null
            : (await ReplaceOpenRunsCarryingAsync(gameInstanceId, userId, siteId, run.StartedAt, state.SeasonStart, coop: true)).Plan;
        if (carried != null) StoreDrops(run, carried);
        else await PlanDropsAsync(run, encounter.Level, encounter.Tier, BountyRules.SiteType);
        _context.PveRuns.Add(run);
        await _context.SaveChangesAsync();

        _logger.LogInformation("Bounty run {RunId} opened by {User} against {Champion} in {Region} (tier {Tier}, {Mutators}, coop {Coop}).",
            run.Id, userId, state.Champion.Name, state.RegionId, encounter.Tier, string.Join("+", encounter.Mutators),
            coopFight == null ? "-" : guest ? "guest" : "host");
        return run;
    }

    private BountyEncounterDto EncounterOf(BountyState state)
    {
        var (tier, level, gold) = _bounties!.Terms(state);
        var c = state.Champion;
        return new BountyEncounterDto(c.Slot, c.Name, c.Title, c.People, c.Biome, state.RegionId, level, tier, c.Mutators, gold);
    }

    /// <summary>
    /// Pays a won fight with a champion. The first win claims it: the bounty in gold, a Rare (one in five
    /// Legendary) chest and season points (the controller awards those, and tells the realm). A player who
    /// went in before it was claimed, and won after, gets half the gold and no chest. The run's own
    /// experience, gear and materials are paid either way, at the level and tier it was fought at.
    /// </summary>
    private async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimBountyAsync(
        Guid gameInstanceId, string userId, string? displayName, PveRun run, PveClaimRequest request)
    {
        BountyState? state = null;
        if (_bounties != null && BountyRules.TryParseSiteId(run.LocationId, out long slot))
            state = await _bounties.StateAsync(gameInstanceId, slot, run.StartedAt);

        var now = DateTime.UtcNow;
        await TakeRunAsync(run, now);
        if (state == null)
            return (new PveOutcome(PveError.LocationNotFound, "That champion is gone."), null);

        var encounter = EncounterOf(state);
        bool first = await _bounties!.TryClaimAsync(gameInstanceId, state.Season, encounter.Slot, userId, state.RegionId);
        string? claimedBy = null;
        if (!first)
        {
            var after = await _bounties.StateAsync(gameInstanceId, encounter.Slot, now);
            var winner = after?.Row?.ClaimedByUserId;
            if (winner != null)
            {
                var user = await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == winner);
                claimedBy = user == null ? "A herald" : PlayerNames.Of(user.DisplayName, user.UserName);
            }
        }
        else claimedBy = displayName;

        // The run's own gear and materials are its plan up to the kills made (ClickUp 32, phase 2).
        var rewards = RunRewardCalculator.Calculate(encounter.Level, encounter.Tier, _content.RunTuning,
            null, Random.Shared, site: BountyRules.SiteType);
        var (dropped, materials) = DropsForClaim(run, request.KillCount,
            RunRewardCalculator.PlannedEnemies(encounter.Tier, _content.RunTuning, BountyRules.SiteType),
            encounter.Level, encounter.Tier, BountyRules.SiteType);
        rewards.Items = dropped;
        // A fight together (coop-fights #6): the fight's experience and the bounty split evenly (Mike, 2026-12-22 and 12-23). The chest, the
        // points and the claim stay the host's.
        SplitPay(run, rewards);
        long gold = first ? encounter.Gold : BountyRules.Consolation(encounter.Gold);
        gold = GoldOf(run, gold);

        Enums.ItemRarityTypes? chestRarity = null;
        var chest = new List<StateManagement.Models.ItemSaveData>();
        if (first)
        {
            chestRarity = BountyRules.ChestRarity(Random.Shared);
            int level = await RealmGoalService.RosterLevelAsync(_context, _logger, gameInstanceId, userId);
            chest = QuestRules.RollChest(_content.DroppableItems.ToList(), Random.Shared, level, chestRarity.Value);
        }

        await _wallet.GrantAsync(gameInstanceId, userId, materials, $"bounty-claim run={run.Id}");
        await _items.GrantAsync(gameInstanceId, userId, rewards.Items.Concat(chest).ToList(), $"bounty-claim run={run.Id}");
        long goldBalance = await _gold.GrantAsync(gameInstanceId, userId, gold, $"bounty-claim run={run.Id}");

        if (_quests != null)
        {
            await _quests.RecordAsync(gameInstanceId, userId, new QuestDeed
            {
                RegionId = state.RegionId,
                Kills = new Dictionary<string, int>(_quests.ClampKills(
                    request.Kills, encounter.Biome, encounter.Tier, BountyRules.SiteType))
            }, guest: run.CoopGuest == true);
        }

        _logger.LogInformation(
            "Bounty win over {Champion} by {User} (run {RunId}): first={First}, {Gold} gold, chest {Chest}, {Xp} XP.",
            encounter.Name, userId, run.Id, first, gold, chestRarity?.ToString() ?? "none", rewards.Experience);

        var win = new BountyWinDto(encounter.Slot, encounter.Name, encounter.Title, first, gold, chestRarity, chest, claimedBy, state.RegionId);
        return (new PveOutcome(PveError.None), new PveClaimResponse(
            run.LocationId, nameof(ConquestOutcome.RemoveLocation), rewards.Experience, rewards.Items, 0, materials,
            gold, goldBalance, WorldRewards: first, LockedUntil: null, WorldRewardsBackAt: null, Bounty: win));
    }

    /// <summary>
    /// The helper's side of a champion brought down together (coop-fights #6): their share of the fight's experience, their drops,
    /// their share of the bounty, and their kills. No claim, chest, season points or announcement:
    /// those are the host's. The run is already taken.
    /// </summary>
    internal async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimBountyGuestAsync(Guid gameInstanceId, string userId,
        PveRun run, PveClaimRequest request)
    {
        BountyState? state = null;
        if (_bounties != null && BountyRules.TryParseSiteId(run.LocationId, out long slot))
            state = await _bounties.StateAsync(gameInstanceId, slot, run.StartedAt);
        if (state == null)
        {
            run.ClaimedAt = null;   // given back: the caller took it
            await _context.SaveChangesAsync();
            return (new PveOutcome(PveError.LocationNotFound, "That champion is gone."), null);
        }

        var encounter = EncounterOf(state);
        var rewards = RunRewardCalculator.Calculate(encounter.Level, encounter.Tier, _content.RunTuning,
            null, Random.Shared, site: BountyRules.SiteType);
        SplitPay(run, rewards);
        var (dropped, materials) = DropsForClaim(run, request.KillCount,
            RunRewardCalculator.PlannedEnemies(encounter.Tier, _content.RunTuning, BountyRules.SiteType),
            encounter.Level, encounter.Tier, BountyRules.SiteType);
        // Another hunter had it first: the consolation is what there is to split, as it is for the host.
        string? winner = (await _bounties!.StateAsync(gameInstanceId, encounter.Slot, DateTime.UtcNow))?.Row?.ClaimedByUserId;
        bool lost = winner != null && !await _context.PveRuns.AnyAsync(r => r.CoopFightId == run.CoopFightId && r.UserId == winner);
        long gold = GoldOf(run, lost ? BountyRules.Consolation(encounter.Gold) : encounter.Gold);

        string source = $"coop-helper-claim run={run.Id}";
        await _wallet.GrantAsync(gameInstanceId, userId, materials, source);
        await _items.GrantAsync(gameInstanceId, userId, dropped, source);
        long goldBalance = await _gold.GrantAsync(gameInstanceId, userId, gold, source);

        if (_quests != null)
        {
            await _quests.RecordAsync(gameInstanceId, userId, new QuestDeed
            {
                RegionId = state.RegionId,
                Kills = new Dictionary<string, int>(_quests.ClampKills(
                    request.Kills, encounter.Biome, encounter.Tier, BountyRules.SiteType))
            }, guest: run.CoopGuest == true);
        }

        _logger.LogInformation("Co-op helper {User} paid for {Champion} (run {RunId}): {Gold} gold, {Xp} XP, {Items} item(s).",
            userId, encounter.Name, run.Id, gold, rewards.Experience, dropped.Count);
        return (new PveOutcome(PveError.None), new PveClaimResponse(run.LocationId, nameof(ConquestOutcome.None), rewards.Experience,
            dropped, 0, materials, gold, goldBalance, WorldRewards: false, LockedUntil: null, WorldRewardsBackAt: null));
    }
}
