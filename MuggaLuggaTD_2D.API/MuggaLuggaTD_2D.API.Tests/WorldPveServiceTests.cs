using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// PvE conquest, through <see cref="WorldPveService.BeginAsync"/> and
/// <see cref="WorldPveService.ClaimAsync"/> — the two doors a client can actually reach.
///
/// <para>Tested through those rather than through the private target check on purpose. Both of the
/// bugs this service has had were in what the rule <i>should</i> be, not in whether the code matched
/// itself, and a test poking the private method would have agreed with the bug. A test that says
/// "a player can fight the dungeons in their own region" is a test that would have caught one.</para>
///
/// <para>The server cannot referee the fight — it does not simulate real-time combat. What it owns is
/// everything around it: eligibility, proof that a run was opened, one claim per run, re-validation
/// against the live world, and the payout. That is what is pinned here.</para>
/// </summary>
public class WorldPveServiceTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeGameContent _content = new();

    private MaterialWalletService Wallet =>
        new(_db, new FakeSessionLog(), NullLogger<MaterialWalletService>.Instance);

    private TavernService Tavern =>
        new(_db, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<TavernService>.Instance);

    private GoldService Gold =>
        new(_db, new FakeSessionLog(), NullLogger<GoldService>.Instance);

    private WorldPveService Service =>
        new(_db, _content, Wallet, Gold, Tavern, NullLogger<WorldPveService>.Instance, Items);

    private ItemLedgerService Items => new(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance);

    private static string Contract => SharedContract.Version;

    /// <summary>Who goes in: every seeded player has one hero, free of any commitment.</summary>
    private static List<string> Fighters => new() { Hero };
    private const string Hero = "hero";

    public void Dispose() => _db.Dispose();

    // -----------------------------------------------------------------
    // Beginning a run
    // -----------------------------------------------------------------

    [Fact]
    public async Task AClientRunningDifferentRulesIsTurnedAway()
    {
        // The two sides must agree about what a site is before either can talk about clearing one.
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);

        var (outcome, runId) = await Service.BeginAsync(
            instanceId, TestIds.Player, new PveBeginRequest(TestWorld.DungeonIn(region), "0.0.1"));

        Assert.Equal(PveError.ContractMismatch, outcome.Error);
        Assert.Equal(Guid.Empty, runId);
        Assert.Empty(await _db.PveRuns.ToListAsync());
    }

    [Fact]
    public async Task ARunAgainstAWorldThatDoesNotExistIsRefused()
    {
        var instance = await _db.AddInstanceAsync();

        var (outcome, _) = await Service.BeginAsync(
            instance.Id, TestIds.Player, await HereAsync(instance.Id, "r0:1"));

        Assert.Equal(PveError.WorldNotFound, outcome.Error);
    }

    [Fact]
    public async Task ASiteTheWorldDoesNotContainIsRefusedAtTheDoor()
    {
        // The client names a site; the server regenerates the region and looks rather than believing
        // it. An invented site never gets as far as opening a run.
        var instanceId = await SeedWorldAsync(TestWorld.Region());

        var (outcome, _) = await Service.BeginAsync(
            instanceId, TestIds.Player, await HereAsync(instanceId, "r0:999"));

        Assert.Equal(PveError.LocationNotFound, outcome.Error);
        Assert.Empty(await _db.PveRuns.ToListAsync());
    }

    [Fact]
    public async Task ADungeonInUnclaimedLandCanBeEntered()
    {
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var siteId = TestWorld.DungeonIn(region);

        var (outcome, runId) = await Service.BeginAsync(
            instanceId, TestIds.Player, await HereAsync(instanceId, siteId));

        Assert.True(outcome.Succeeded);
        Assert.NotEqual(Guid.Empty, runId);

        var run = await _db.PveRuns.SingleAsync();
        Assert.Equal(siteId, run.LocationId);
        Assert.Equal((int)LocationType.Dungeon, run.LocationType);
        Assert.Equal(TestIds.Player, run.UserId);
        Assert.Null(run.ClaimedAt);
    }

    [Fact]
    public async Task APlayerCanFightTheDungeonsInTheirOwnRegion()
    {
        // Holding a region does not empty it. Clearing its dungeons is how resolve is restored, so
        // refusing every site in an owned region shut off a loop the design leans on — a player who
        // took a region could never fight in it again.
        var region = TestWorld.OwnedBy(TestIds.Player);
        var instanceId = await SeedWorldAsync(region);

        var (outcome, _) = await Service.BeginAsync(
            instanceId, TestIds.Player, await HereAsync(instanceId, TestWorld.DungeonIn(region)));

        Assert.True(outcome.Succeeded, outcome.Message);
    }

    [Fact]
    public async Task APlayerCannotFightTheKeepTheyAlreadyHold()
    {
        // The keep and the settlements come with the ground. Only the hostile sites are still a fight.
        var region = TestWorld.OwnedBy(TestIds.Player);
        var instanceId = await SeedWorldAsync(region);

        var (outcome, _) = await Service.BeginAsync(
            instanceId, TestIds.Player, await HereAsync(instanceId, TestWorld.KeepIn(region)));

        Assert.Equal(PveError.NotPveTarget, outcome.Error);
    }

    [Fact]
    public async Task ARivalsRegionIsNotAPveTarget()
    {
        // Handing over another player's territory for beating some monsters would bypass the siege
        // entirely — and PvE is the one result the server cannot check.
        var region = TestWorld.OwnedBy(TestIds.Rival);
        var instanceId = await SeedWorldAsync(region);

        var (outcome, _) = await Service.BeginAsync(
            instanceId, TestIds.Player, await HereAsync(instanceId, TestWorld.DungeonIn(region)));

        Assert.Equal(PveError.NotPveTarget, outcome.Error);
        Assert.Contains("siege", outcome.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task EvenTheKeepOfARivalsRegionIsNotAPveTarget()
    {
        var region = TestWorld.OwnedBy(TestIds.Rival);
        var instanceId = await SeedWorldAsync(region);

        var (outcome, _) = await Service.BeginAsync(
            instanceId, TestIds.Player, await HereAsync(instanceId, TestWorld.KeepIn(region)));

        Assert.Equal(PveError.NotPveTarget, outcome.Error);
    }

    [Fact]
    public async Task TheKeepOfAnUnclaimedRegionCanBeTaken()
    {
        // A neutral region's keep is enemy-held, not empty: taking it is how unclaimed land is won.
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);

        var (outcome, _) = await Service.BeginAsync(
            instanceId, TestIds.Player, await HereAsync(instanceId, TestWorld.KeepIn(region)));

        Assert.True(outcome.Succeeded, outcome.Message);
    }

    [Fact]
    public async Task ASiteWithNoCombatToOfferIsRefused()
    {
        // Settlements and resource nodes are not fights, so there is nothing to claim at one.
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);

        foreach (var type in new[] { LocationType.NeutralHome, LocationType.ResourceNode })
        {
            var (outcome, _) = await Service.BeginAsync(
                instanceId, TestIds.Player, await HereAsync(instanceId, TestWorld.SiteOfType(region, type).SiteId));

            Assert.Equal(PveError.NotPveTarget, outcome.Error);
        }
    }

    [Fact]
    public async Task ADungeonYouJustClearedIsLockedToYouForTenMinutes()
    {
        // The rotation (SiteRotationRules): a clear sends its clearer elsewhere for their next fight.
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var siteId = TestWorld.DungeonIn(region);
        await ClearAsync(instanceId, siteId);

        var (outcome, _) = await Service.BeginAsync(
            instanceId, TestIds.Player, await HereAsync(instanceId, siteId));

        Assert.Equal(PveError.SiteLocked, outcome.Error);
        Assert.Contains("elsewhere", outcome.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task YourClearLocksNobodyElseOut()
    {
        // A site used to be spent for the whole realm, so one player's clear emptied the region for
        // everyone else in it.
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var siteId = TestWorld.DungeonIn(region);
        await ClearAsync(instanceId, siteId);

        var (outcome, _) = await Service.BeginAsync(
            instanceId, TestIds.Rival, await HereAsync(instanceId, siteId, TestIds.Rival));

        Assert.True(outcome.Succeeded, outcome.Message);
    }

    [Fact]
    public async Task AfterTheLockoutTheSiteIsYoursToFightAgain()
    {
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var siteId = TestWorld.DungeonIn(region);
        await ClearAsync(instanceId, siteId);
        await AgeClearAsync(siteId, SiteRotationRules.Lockout + TimeSpan.FromSeconds(5), TimeSpan.Zero);

        var (outcome, _) = await Service.BeginAsync(
            instanceId, TestIds.Player, await HereAsync(instanceId, siteId));

        Assert.True(outcome.Succeeded, outcome.Message);
    }

    [Fact]
    public async Task ARepeatClearPaysInFullButShapesTheRealmOnlyOnceAWindow()
    {
        // Experience, gold, gear and materials on every clear: the rotation is the farming loop.
        // Resolve, a recruit, refresh resets and season points once per site every eight hours, or a
        // ten-minute loop would farm the defence, the Tavern and the scoreboard.
        var region = TestWorld.OwnedBy(TestIds.Player);
        region.Resolve = 40;
        var instanceId = await SeedWorldAsync(region);
        var siteId = TestWorld.DungeonIn(region);

        var first = await ClearAsync(instanceId, siteId);
        Assert.True(first.WorldRewards);
        Assert.Equal(RegionResolveRules.RestoredPerClear, first.ResolveRestored);
        Assert.NotNull(first.LockedUntil);

        // Past the lockout, inside the window.
        await AgeClearAsync(siteId, SiteRotationRules.Lockout + TimeSpan.FromSeconds(5), SiteRotationRules.Lockout + TimeSpan.FromSeconds(5));
        var second = await ClearAsync(instanceId, siteId);
        Assert.False(second.WorldRewards);
        Assert.Equal(0, second.ResolveRestored);
        Assert.True(second.Experience > 0);
        Assert.True(second.Gold > 0);

        // Past the window: the realm is shaped again.
        await AgeClearAsync(siteId, SiteRotationRules.Lockout + TimeSpan.FromSeconds(5), SiteRotationRules.WorldRewardWindow + TimeSpan.FromMinutes(1));
        var third = await ClearAsync(instanceId, siteId);
        Assert.True(third.WorldRewards);
        Assert.Equal(RegionResolveRules.RestoredPerClear, third.ResolveRestored);

        var clears = await Service.ClearsAsync(instanceId, TestIds.Player);
        var mine = Assert.Single(clears.Clears);
        Assert.Equal(siteId, mine.SiteId);
        Assert.True(mine.LockedUntil > DateTime.UtcNow);
    }

    [Fact]
    public async Task GivingUpARunClosesIt_AndBloodiesNobody()
    {
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var (_, runId) = await Service.BeginAsync(instanceId, TestIds.Player, await HereAsync(instanceId, TestWorld.DungeonIn(region)));

        // A seasoned hero, who could be Bloodied (BloodiedRules): giving up Bloodies nobody (Mike, 2026-12-21).
        var row = await _db.PlayerGameData.SingleAsync(p => p.GameInstanceId == instanceId && p.UserId == TestIds.Player);
        row.GameData = TestSave.ToJson(TestSave.Roster(TestSave.Character(Hero, 10)));
        await _db.SaveChangesAsync();

        var (outcome, response) = await Service.AbandonAsync(instanceId, TestIds.Player, new PveAbandonRequest(runId, Contract));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Empty(response!.Bloodied);
        Assert.NotNull((await _db.PveRuns.SingleAsync()).ClaimedAt);

        // Given up is settled: it can be neither claimed nor given up again.
        await AgeRunAsync(runId, TimeSpan.FromMinutes(5));
        var (claim, _, _) = await Service.ClaimAsync(instanceId, TestIds.Player, "p", new PveClaimRequest(runId, Contract));
        Assert.Equal(PveError.RunAlreadyClaimed, claim.Error);
        var (again, _) = await Service.AbandonAsync(instanceId, TestIds.Player, new PveAbandonRequest(runId, Contract));
        Assert.Equal(PveError.RunAlreadyClaimed, again.Error);
    }

    [Fact]
    public async Task OnlyTheRunnerCanGiveUpTheirRun()
    {
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var (_, runId) = await Service.BeginAsync(instanceId, TestIds.Player, await HereAsync(instanceId, TestWorld.DungeonIn(region)));

        var (outcome, _) = await Service.AbandonAsync(instanceId, TestIds.Rival, new PveAbandonRequest(runId, Contract));
        Assert.Equal(PveError.RunNotFound, outcome.Error);
        Assert.Empty(await _db.BloodiedCharacters.ToListAsync());
    }

    [Fact]
    public async Task ReEnteringASiteReplacesTheOpenRunRatherThanStackingUp()
    {
        // Otherwise a player could walk in and out of a dungeon to bank a pile of claimable runs and
        // spend them all on one clear.
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var request = await HereAsync(instanceId, TestWorld.DungeonIn(region));

        var (_, first) = await Service.BeginAsync(instanceId, TestIds.Player, request);
        var (_, second) = await Service.BeginAsync(instanceId, TestIds.Player, request);
        var (_, third) = await Service.BeginAsync(instanceId, TestIds.Player, request);

        var open = await _db.PveRuns.Where(r => r.ClaimedAt == null).ToListAsync();
        Assert.Equal(third, Assert.Single(open).Id);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task TwoPlayersCanHaveTheirOwnRunAtTheSameSite()
    {
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var siteId = TestWorld.DungeonIn(region);

        await Service.BeginAsync(instanceId, TestIds.Player, await HereAsync(instanceId, siteId));
        await Service.BeginAsync(instanceId, TestIds.Rival, await HereAsync(instanceId, siteId, TestIds.Rival));

        Assert.Equal(2, await _db.PveRuns.CountAsync(r => r.ClaimedAt == null));
    }

    // -----------------------------------------------------------------
    // Claiming a run
    // -----------------------------------------------------------------

    [Fact]
    public async Task ClearingADungeonIsAFirstStep()
    {
        var region = TestWorld.OwnedBy(TestIds.Player);
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));
        var pve = new WorldPveService(_db, _content, Wallet, Gold, Tavern, NullLogger<WorldPveService>.Instance, Items, new FirstStepsService(_db, _content, new ItemLedgerService(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance), new FakeSessionLog()));

        var (outcome, _, _) = await pve.ClaimAsync(instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.True(outcome.Succeeded, outcome.Message);
        var progress = await new FirstStepsService(_db, _content, new ItemLedgerService(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance), new FakeSessionLog()).ReadAsync(instanceId, TestIds.Player);
        Assert.Contains(FirstStepsRules.Clear, progress!.DoneSteps);
    }

    [Fact]
    public async Task AClaimPaysGoldIntoThePurse()
    {
        // Gold is never picked up in the level, so the claim is the only place it can arrive. What
        // matters is that the figure the response reports is the figure the server actually banked.
        var region = TestWorld.OwnedBy(TestIds.Player);
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));
        await _db.CountExperienceAsync(instanceId);
        await RealmLevels.LiftAsync(_db, new FakeSessionLog(), new LevelCapSettings(true), instanceId, RealmLevels.Sovereign, DateTime.UtcNow);

        var (outcome, response, _) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(35, response!.LevelCap);
        Assert.Equal(GoldRules.GoldForClear(response!.Experience), response.Gold);
        Assert.Equal(response.Experience, (await _db.PlayerGold.AsNoTracking().SingleAsync(g => g.GameInstanceId == instanceId && g.UserId == TestIds.Player)).ExperienceEarned);
        Assert.True(response.Gold > 0, "a cleared dungeon should pay something");
        Assert.Equal(response.GoldBalance, await Gold.BalanceAsync(instanceId, TestIds.Player));
    }

    [Fact]
    public async Task OnceTheRealmReachesTodaysGoal_AClearPaysTheBoon()
    {
        // Active Content B, phase 3: a tenth more gold from clears until the UTC day turns.
        var region = TestWorld.OwnedBy(TestIds.Player);
        var instanceId = await SeedWorldAsync(region);
        var now = DateTime.UtcNow;
        _db.RealmGoals.Add(new RealmGoal
        {
            GameInstanceId = instanceId, Day = RealmGoalRules.DayOf(now), Kind = RealmGoalKind.Clear, Target = 1, Count = 1,
            ReachedAt = now.AddMinutes(-1)
        });
        await _db.SaveChangesAsync();
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        var (outcome, response, _) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.True(response!.RealmBoon);
        Assert.Equal(RealmGoalRules.WithBoon(GoldRules.GoldForClear(response.Experience)), response.Gold);
        Assert.Equal(response.GoldBalance, await Gold.BalanceAsync(instanceId, TestIds.Player));
    }

    [Fact]
    public async Task AClaimForARunThatWasNeverOpenedIsRefused()
    {
        // This is the whole point of runs: a conquest with no attempt behind it cannot be applied.
        var instanceId = await SeedWorldAsync(TestWorld.Region());

        var (outcome, response, world) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(Guid.NewGuid(), Contract));

        Assert.Equal(PveError.RunNotFound, outcome.Error);
        Assert.Null(response);
        Assert.Null(world);
    }

    [Fact]
    public async Task APlayerCannotClaimSomebodyElsesRun()
    {
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Rival, TestWorld.DungeonIn(region));

        var (outcome, _, _) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.Equal(PveError.RunNotFound, outcome.Error);
    }

    [Fact]
    public async Task ARunCannotBeSpentInADifferentWorld()
    {
        var region = TestWorld.Region();
        var here = await SeedWorldAsync(region);
        var elsewhere = await SeedWorldAsync(region, ownerId: "user-other-owner");
        var runId = await OpenRunAsync(here, TestIds.Player, TestWorld.DungeonIn(region));

        var (outcome, _, _) = await Service.ClaimAsync(
            elsewhere, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.Equal(PveError.RunNotFound, outcome.Error);
    }

    [Fact]
    public async Task AClearClaimedTooQuicklyToHaveBeenFoughtIsRefused()
    {
        // A floor against a scripted claim fired the instant the run opens, not a balance knob.
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));

        var (outcome, _, world) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.Equal(PveError.RunTooFast, outcome.Error);
        Assert.Null(world);
        Assert.Null((await _db.PveRuns.SingleAsync()).ClaimedAt);
    }

    [Fact]
    public async Task AnOrdinarySite_StillOnlyAsksTenSeconds()
    {
        // Only a rift asks for more (RiftRules.MinimumFightSeconds).
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));
        await AgeRunAsync(runId, TimeSpan.FromSeconds(11));

        var (outcome, _, _) = await Service.ClaimAsync(instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.True(outcome.Succeeded, outcome.Message);
    }

    [Fact]
    public async Task ARunLeftOpenForHoursCannotBeClaimed()
    {
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));
        await AgeRunAsync(runId, WorldPveService.RunExpiry + TimeSpan.FromMinutes(1));

        var (outcome, _, _) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.Equal(PveError.RunNotFound, outcome.Error);
    }

    [Fact]
    public async Task ClearingADungeonPaysForTheClearAndLeavesTheWorldAlone()
    {
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var site = TestWorld.SiteOfType(region, LocationType.Dungeon);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, site.SiteId);
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        var (outcome, response, world) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(nameof(ConquestOutcome.RemoveLocation), response!.ConquestOutcome);
        Assert.Equal(site.SiteId, response.SiteId);
        // The clear is this player's alone (SiteRotationRules), not written into the shared world.
        var stored = WorldRegionBlob.GetOverride(WorldRegionBlob.FindRegion(world, region.RegionId)!, site.SiteId);
        Assert.True(stored?["Cleared"] == null);
        Assert.Single(_db.PlayerSiteClears.Where(c => c.SiteId == site.SiteId && c.UserId == TestIds.Player));
        Assert.True(response.Experience > 0);
        Assert.NotNull((await _db.PveRuns.SingleAsync()).ClaimedAt);
    }

    [Fact]
    public async Task ThePayoutIsPricedFromTheSite_NotFromAnythingTheClientSays()
    {
        // The claim carries no XP and no loot — only a run id. The budget comes from the site's own
        // level and tier through the shared calculator, which is what stops a self-reported total
        // inflating the roster the server later computes PvP power from.
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var site = TestWorld.SiteOfType(region, LocationType.Dungeon);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, site.SiteId);
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        var (_, response, _) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        var expected = RunRewardCalculator.Calculate(
            site.Level, site.Tier, _content.RunTuning, _content.DroppableItems, new Random(1), site: site.Type);

        Assert.Equal(expected.Experience, response!.Experience);
    }

    [Fact]
    public async Task TheClaim_PaysAtTheLevelTheRunWasBegunAt_EvenIfTheLandChangedHandsSince()
    {
        // The Riftborn taking or losing the region mid-fight moves FightLevel; the run keeps the level its drops were
        // planned at, and the claim prices XP and gold there (epic review, 2026-12-10).
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var site = TestWorld.SiteOfType(region, LocationType.Dungeon);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, site.SiteId);
        var run = await _db.PveRuns.SingleAsync(r => r.Id == runId);
        Assert.Equal(site.Level, run.FightLevel);

        // As if it had been begun while the Riftborn held the land (a tier up), and they have lost it since.
        run.FightLevel = RiftRules.SteppedLevel(site.Level);
        await _db.SaveChangesAsync();
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        var (_, response, _) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        var expected = RunRewardCalculator.Calculate(
            RiftRules.SteppedLevel(site.Level), site.Tier, _content.RunTuning, _content.DroppableItems, new Random(1), site: site.Type);
        Assert.Equal(expected.Experience, response!.Experience);
    }

    [Fact]
    public async Task StartingAgain_CarriesThePlan_AndTheLevelItWasRolledAt()
    {
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var site = TestWorld.SiteOfType(region, LocationType.Dungeon);
        var firstId = await OpenRunAsync(instanceId, TestIds.Player, site.SiteId);
        var first = await _db.PveRuns.SingleAsync(r => r.Id == firstId);
        // As if begun while the Riftborn held the land.
        first.FightLevel = RiftRules.SteppedLevel(site.Level);
        await _db.SaveChangesAsync();

        var againId = await OpenRunAsync(instanceId, TestIds.Player, site.SiteId);
        var again = await _db.PveRuns.SingleAsync(r => r.Id == againId);
        Assert.Equal(first.DropsJson, again.DropsJson);
        Assert.Equal(RiftRules.SteppedLevel(site.Level), again.FightLevel);
    }

    [Fact]
    public async Task ARunCanOnlyBeClaimedOnce()
    {
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        var (first, _, _) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));
        var (second, response, world) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.True(first.Succeeded);
        Assert.Equal(PveError.RunAlreadyClaimed, second.Error);
        Assert.Null(response);
        Assert.Null(world);
    }

    [Fact]
    public async Task TakingTheKeepTakesTheRegion()
    {
        // Regions are what a player owns; the keep is how one changes hands.
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.KeepIn(region));
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        var (outcome, response, world) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(nameof(ConquestOutcome.CaptureForPlayer), response!.ConquestOutcome);

        var captured = TestWorld.ReadRegion(world, region.RegionId);
        Assert.Equal(LocationOwnership.Player, captured.Ownership);
        Assert.Equal(TestIds.Player, captured.OwnerUserId);
        Assert.Equal("Mike", captured.OwnerDisplayName);
    }

    [Fact]
    public async Task ARivalTakingTheRegionMidRunVoidsTheClaim()
    {
        // The claim is judged against the world as it is now, not as it was when the run opened.
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        await EditStoredWorldAsync(instanceId, world =>
            WorldRegionBlob.CaptureRegion(WorldRegionBlob.FindRegion(world, region.RegionId)!, TestIds.Rival, "Rival"));

        var (outcome, _, _) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.Equal(PveError.NotPveTarget, outcome.Error);
    }

    [Fact]
    public async Task ARunHeldOpenAcrossAWorldRegenerationIsClosedRatherThanLeftSpendable()
    {
        // If the site id ever came back — a new world, same ids — an unclosed run would be a stored
        // conquest waiting to be spent on whatever now stands there.
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        // The world is replaced by one with different regions entirely.
        await ReplaceStoredWorldAsync(instanceId, TestWorld.Blob(TestWorld.Region("r-elsewhere", q: 9)));

        var (outcome, _, _) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.Equal(PveError.LocationNotFound, outcome.Error);
        Assert.NotNull((await _db.PveRuns.SingleAsync()).ClaimedAt);
    }

    [Fact]
    public async Task AClaimUnderDifferentRulesIsTurnedAway()
    {
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        var (outcome, _, world) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, "0.0.1"));

        Assert.Equal(PveError.ContractMismatch, outcome.Error);
        Assert.Null(world);
        Assert.Null((await _db.PveRuns.SingleAsync()).ClaimedAt);
    }

    [Fact]
    public async Task ClearingADungeonInYourOwnRegionWorksEndToEnd()
    {
        // The loop the own-region fix exists for: hold the ground, still fight what is under it.
        var region = TestWorld.OwnedBy(TestIds.Player);
        var instanceId = await SeedWorldAsync(region);
        var siteId = TestWorld.DungeonIn(region);

        var (beginOutcome, runId) = await Service.BeginAsync(
            instanceId, TestIds.Player, await HereAsync(instanceId, siteId));
        Assert.True(beginOutcome.Succeeded, beginOutcome.Message);

        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        var (claimOutcome, response, world) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.True(claimOutcome.Succeeded, claimOutcome.Message);
        Assert.True(response!.Experience > 0);

        // And the region is still theirs afterwards.
        Assert.Equal(TestIds.Player, TestWorld.ReadRegion(world, region.RegionId).OwnerUserId);
    }

    // -----------------------------------------------------------------
    // Resolve — the defender's answer to being raided
    // -----------------------------------------------------------------

    [Fact]
    public async Task ClearingAHostileSiteInYourOwnRegionSteadiesIt()
    {
        // The other half of raiding. A rival wears a region's resolve down from outside; the owner
        // answers by going in and dealing with what is under it. Without this, being raided has no
        // reply at all.
        var region = TestWorld.OwnedBy(TestIds.Player);
        region.Resolve = 60;
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        var (outcome, response, world) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(RegionResolveRules.RestoredPerClear, response!.ResolveRestored);
        Assert.Equal(60 + RegionResolveRules.RestoredPerClear, TestWorld.ReadRegion(world, region.RegionId).Resolve);
    }

    [Fact]
    public async Task ResolveCannotBeRestoredPastFull()
    {
        var region = TestWorld.OwnedBy(TestIds.Player);
        region.Resolve = RegionResolveRules.Maximum - 3;
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        var (_, response, world) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.Equal(RegionResolveRules.Maximum, TestWorld.ReadRegion(world, region.RegionId).Resolve);

        // And it reports what was actually restored, not what it was worth.
        Assert.Equal(3, response!.ResolveRestored);
    }

    [Fact]
    public async Task ClearingUnclaimedLandSteadiesNothing()
    {
        // Resolve is the morale of a region you hold. Clearing a dungeon in neutral country is a
        // fight, not a show of force that steadies anyone's territory.
        var region = TestWorld.Region();
        region.Resolve = 50;
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        var (_, response, world) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.Equal(0, response!.ResolveRestored);
        Assert.Equal(50, TestWorld.ReadRegion(world, region.RegionId).Resolve);
    }

    [Fact]
    public async Task TakingAKeepDoesNotAlsoCountAsSteadyingTheRegion()
    {
        // A capture already sets resolve to full. Adding a restoration on top would be counting the
        // same act twice, and the capture is the thing that decides the number.
        var region = TestWorld.Region();
        region.Resolve = 40;
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.KeepIn(region));
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        var (_, response, world) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.Equal(0, response!.ResolveRestored);
        Assert.Equal(RegionResolveRules.Maximum, TestWorld.ReadRegion(world, region.RegionId).Resolve);
    }

    [Fact]
    public async Task AWornDownRegionCanBeBroughtBackByClearingItsSites()
    {
        // End to end: a region raided down to nothing is recoverable by its owner. That it is
        // recoverable *only while its sites last* is the known tension recorded on RegionResolveRules.
        var region = TestWorld.OwnedBy(TestIds.Player);
        region.Resolve = 20;
        var instanceId = await SeedWorldAsync(region);

        var dungeons = TestWorld.SitesIn(region)
            .Where(s => s.Type == LocationType.Dungeon).Take(3).ToList();

        int expected = 20;
        foreach (var dungeon in dungeons)
        {
            var runId = await OpenRunAsync(instanceId, TestIds.Player, dungeon.SiteId);
            await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

            var (outcome, _, world) = await Service.ClaimAsync(
                instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));
            Assert.True(outcome.Succeeded, outcome.Message);

            expected += RegionResolveRules.RestoredPerClear;

            // The claim does not persist; the controller does. Write it back so the next clear sees it.
            await ReplaceStoredWorldAsync(instanceId, world!);
            Assert.Equal(expected, TestWorld.ReadRegion(world, region.RegionId).Resolve);
        }

        Assert.Equal(50, expected);
    }

    // -----------------------------------------------------------------
    // Setup helpers
    // -----------------------------------------------------------------

    private async Task<Guid> SeedWorldAsync(params WorldRegionData[] regions)
        => await SeedWorldAsync(regions, TestIds.Owner);

    private async Task<Guid> SeedWorldAsync(WorldRegionData[] regions, string ownerId)
    {
        var instance = await _db.AddInstanceAsync(ownerId, ownerId);
        await _db.AddWorldAsync(instance.Id, TestWorld.Blob(regions));
        foreach (var user in new[] { TestIds.Player, TestIds.Rival })
            await _db.AddPlayerSaveAsync(instance.Id, user, TestSave.ToJson(TestSave.Roster(TestSave.Character(Hero))));
        return instance.Id;
    }

    private async Task<Guid> SeedWorldAsync(WorldRegionData region, string ownerId)
        => await SeedWorldAsync(new[] { region }, ownerId);

    /// <summary>
    /// A begin request from a company standing at <paramref name="siteId"/>: you fight where you stand
    /// (1.33.0), so each test stands its player's company there first.
    /// </summary>
    // -----------------------------------------------------------------
    // Run drops (ClickUp 32): what falls is what you keep
    // -----------------------------------------------------------------

    private void Droppable()
    {
        _content.DroppableItems = new[] { new ItemTemplate { ItemName = "Cinder Blade", ItemType = Enums.ItemTypes.Weapon } };
        _content.Materials = new[] { new MaterialTemplate { MaterialName = "Lesser Essence", Category = Enums.MaterialCategory.Essence, Tier = Enums.MaterialTier.Tier1 } };
    }

    /// <summary>Puts a known plan on a run, so a claim's grant can be checked drop by drop.</summary>
    private async Task<List<RunDrop>> PlanAsync(Guid runId, params RunDrop[] drops)
    {
        var run = await _db.PveRuns.SingleAsync(r => r.Id == runId);
        run.DropsJson = System.Text.Json.JsonSerializer.Serialize(drops.ToList(), new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        await _db.SaveChangesAsync();
        return drops.ToList();
    }

    private static RunDrop Gear(int kill, string id) => new()
    {
        Kill = kill, Quantity = 1,
        Item = new StateManagement.Models.ItemSaveData { Id = id, ItemName = "Cinder Blade", ItemType = Enums.ItemTypes.Weapon, ItemCount = 1, Rarity = Enums.ItemRarityTypes.Legendary }
    };

    private static RunDrop Stuff(int kill, string name = "Lesser Essence") => new() { Kill = kill, Material = name, Quantity = 1 };

    [Fact]
    public async Task OpeningARun_RollsAndStoresWhatItDrops()
    {
        Droppable();
        _content.RunTuning = new RunTuning { EnemiesRequiredPerWave = 12, EnemyLevelIncreaseInterval = 1 };
        var region = TestWorld.OwnedBy(TestIds.Player);
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));

        var plan = await Service.DropsOfAsync(runId);
        Assert.NotNull(plan);
        Assert.All(plan!, d => Assert.InRange(d.Kill, 1, 999));
        Assert.All(plan!.Where(d => d.Item != null), d => Assert.False(string.IsNullOrEmpty(d.Item.Id)));
    }

    [Fact]
    public async Task AClaim_GrantsExactlyThePlanUpToTheKillsMade()
    {
        Droppable();
        var region = TestWorld.OwnedBy(TestIds.Player);
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));
        await PlanAsync(runId, Gear(1, "first"), Stuff(2), Stuff(3), Gear(4, "fourth"));
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        var (outcome, response, _) = await Service.ClaimAsync(instanceId, TestIds.Player, "Mike",
            new PveClaimRequest(runId, Contract, KillCount: 3));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(new[] { "first" }, response!.Items.Select(i => i.Id));
        var essence = Assert.Single(response.Materials!);
        Assert.Equal(("Lesser Essence", 2), (essence.MaterialName, essence.Quantity));
        // Granted for real: the ledger knows the piece, and the wallet holds the essence.
        Assert.NotNull(await Items.FindAsync(instanceId, TestIds.Player, "first"));
        Assert.Null(await Items.FindAsync(instanceId, TestIds.Player, "fourth"));
        Assert.Equal(2, (await Wallet.ReadAsync(instanceId, TestIds.Player)).Single(m => m.MaterialName == "Lesser Essence").Quantity);
    }

    [Fact]
    public async Task AClaim_RollsNoGearOfItsOwn_WhenTheRunHasAPlan()
    {
        Droppable();
        // Every enemy would drop at these odds, if the claim still rolled.
        _content.RunTuning = new RunTuning { EnemiesRequiredPerWave = 30, EnemyLevelIncreaseInterval = 1 };
        var region = TestWorld.OwnedBy(TestIds.Player);
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));
        await PlanAsync(runId);   // a plan with nothing in it
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        var (outcome, response, _) = await Service.ClaimAsync(instanceId, TestIds.Player, "Mike",
            new PveClaimRequest(runId, Contract, KillCount: 999));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Empty(response!.Items);
        Assert.Empty(response.Materials!);
        Assert.True(response.Experience > 0, "the clear still pays its experience");
    }

    [Fact]
    public async Task AClaimedKillCount_IsHeldToThePlannedFight()
    {
        Droppable();
        var region = TestWorld.OwnedBy(TestIds.Player);
        var instanceId = await SeedWorldAsync(region);
        var site = TestWorld.DungeonIn(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, site);
        var resolved = WorldRegionBlob.ResolveSite(JsonNode.Parse((await _db.WorldViewGameData.SingleAsync(w => w.GameInstanceId == instanceId)).GameData), site)!;
        int planned = RunRewardCalculator.PlannedEnemies(resolved.Site.Tier, _content.RunTuning, resolved.Site.Type);
        await PlanAsync(runId, Gear(planned, "last"), Gear(planned + 1, "beyond"));
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        var (_, response, _) = await Service.ClaimAsync(instanceId, TestIds.Player, "Mike",
            new PveClaimRequest(runId, Contract, KillCount: 100000));

        Assert.Equal(new[] { "last" }, response!.Items.Select(i => i.Id));
    }

    [Fact]
    public async Task AClaimThatReportsNoKills_GetsNoDrops()
    {
        Droppable();
        var region = TestWorld.OwnedBy(TestIds.Player);
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));
        await PlanAsync(runId, Gear(1, "first"), Stuff(1));
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        var (_, response, _) = await Service.ClaimAsync(instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.Empty(response!.Items);
        Assert.Empty(response.Materials!);
    }

    [Fact]
    public async Task ARunOpenedBeforeDropPlans_IsStillPaidByRollingAtTheClaim()
    {
        Droppable();
        _content.RunTuning = new RunTuning { EnemiesRequiredPerWave = 30, EnemyLevelIncreaseInterval = 1 };
        var region = TestWorld.OwnedBy(TestIds.Player);
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));
        var run = await _db.PveRuns.SingleAsync(r => r.Id == runId);
        run.DropsJson = null;
        await _db.SaveChangesAsync();
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        var (outcome, response, _) = await Service.ClaimAsync(instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.NotEmpty(response!.Materials!);   // a dungeon of 30 a wave at 15%+: some material is all but certain
    }

    [Fact]
    public async Task AGivenUpRun_GrantsNothing_AndCannotBeClaimedAfter()
    {
        Droppable();
        var region = TestWorld.OwnedBy(TestIds.Player);
        var instanceId = await SeedWorldAsync(region);
        var runId = await OpenRunAsync(instanceId, TestIds.Player, TestWorld.DungeonIn(region));
        await PlanAsync(runId, Gear(1, "first"));
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));

        await Service.AbandonAsync(instanceId, TestIds.Player, new PveAbandonRequest(runId, Contract));
        var (claim, _, _) = await Service.ClaimAsync(instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract, KillCount: 5));

        Assert.False(claim.Succeeded);
        Assert.Null(await Items.FindAsync(instanceId, TestIds.Player, "first"));
    }

    /// <summary>Opens, ages and claims a run at a site for the player, persisting the world it returns.</summary>
    private async Task<PveClaimResponse> ClearAsync(Guid instanceId, string siteId)
    {
        var runId = await OpenRunAsync(instanceId, TestIds.Player, siteId);
        await AgeRunAsync(runId, TimeSpan.FromMinutes(2));
        var (outcome, response, world) = await Service.ClaimAsync(
            instanceId, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));
        Assert.True(outcome.Succeeded, outcome.Message);
        await ReplaceStoredWorldAsync(instanceId, world!);
        await _db.SaveChangesAsync();
        return response!;
    }

    /// <summary>Winds the player's clear of a site back, as time passing would.</summary>
    private async Task AgeClearAsync(string siteId, TimeSpan clearedAgo, TimeSpan worldRewardsAgo)
    {
        var clear = await _db.PlayerSiteClears.SingleAsync(c => c.SiteId == siteId && c.UserId == TestIds.Player);
        clear.LastClearedAt = DateTime.UtcNow - clearedAgo;
        if (worldRewardsAgo > TimeSpan.Zero) clear.WorldRewardsAt = DateTime.UtcNow - worldRewardsAgo;
        await _db.SaveChangesAsync();
    }

    private async Task<PveBeginRequest> HereAsync(Guid instanceId, string siteId, string userId = TestIds.Player)
    {
        var party = await _db.PlayerParties.FirstOrDefaultAsync(p => p.GameInstanceId == instanceId && p.UserId == userId);
        if (party == null)
        {
            party = new PlayerParty
            {
                GameInstanceId = instanceId, UserId = userId, Name = "The Vanguard",
                CharacterIdsJson = MarchingArmy.WriteIds(Fighters),
            };
            _db.PlayerParties.Add(party);
        }
        party.State = MuggaLuggaTD.Shared.Gameplay.CompanyState.Idle;
        party.RegionId = MuggaLuggaTD.Shared.World.SiteSpec.RegionIdOf(siteId);
        party.SiteId = siteId;
        await _db.SaveChangesAsync();
        return new PveBeginRequest(siteId, Contract, null, party.Id);
    }

    /// <summary>Opens a run the way the service does, so a claim has something legitimate to find.</summary>
    private async Task<Guid> OpenRunAsync(Guid instanceId, string userId, string siteId)
    {
        var (outcome, runId) = await Service.BeginAsync(instanceId, userId, await HereAsync(instanceId, siteId, userId));
        Assert.True(outcome.Succeeded, outcome.Message);
        return runId;
    }

    /// <summary>
    /// Backdates a run so a test can reach the claim path without waiting out
    /// <see cref="WorldPveService.MinimumRunDuration"/> in real time.
    /// </summary>
    private async Task AgeRunAsync(Guid runId, TimeSpan age)
    {
        var run = await _db.PveRuns.SingleAsync(r => r.Id == runId);
        run.StartedAt = DateTime.UtcNow - age;
        await _db.SaveChangesAsync();
    }

    /// <summary>Changes the stored world, as another player's action would.</summary>
    private async Task EditStoredWorldAsync(Guid instanceId, Action<JsonNode> edit)
    {
        var row = await _db.WorldViewGameData.SingleAsync(w => w.GameInstanceId == instanceId);
        var world = JsonNode.Parse(row.GameData)!;
        edit(world);
        row.GameData = world.ToJsonString();
        await _db.SaveChangesAsync();
    }

    private async Task ReplaceStoredWorldAsync(Guid instanceId, JsonNode world)
    {
        var row = await _db.WorldViewGameData.SingleAsync(w => w.GameInstanceId == instanceId);
        row.GameData = world.ToJsonString();
        await _db.SaveChangesAsync();
    }
    // -----------------------------------------------------------------
    // What a win would pay (testers 2026-12-07)
    // -----------------------------------------------------------------

    [Fact]
    public async Task TheWinShownAtTheStart_IsWhatTheClaimPays()
    {
        // The fight shows this as it goes (IF YOU WIN). The client's own tally ran ~60% over the grant, because a
        // wave arena pays a share of each kill: so it is priced by the server, the way the claim prices it.
        // Nobody's land: held land may have a Plague of Rats by the hour, and the clear is made to begin in the past, which is another
        // hour when one has just turned.
        var region = TestWorld.Region();
        var instanceId = await SeedWorldAsync(region);
        var siteId = TestWorld.DungeonIn(region);

        var pay = await Service.PayOfAsync(instanceId, siteId, null, null, null, null, null);
        var won = await ClearAsync(instanceId, siteId);

        Assert.NotNull(pay);
        Assert.Equal(won.Experience, pay!.Experience);
        Assert.Equal(won.Gold, pay.Gold);
        Assert.True(pay.PlannedEnemies > 0);
    }

}
