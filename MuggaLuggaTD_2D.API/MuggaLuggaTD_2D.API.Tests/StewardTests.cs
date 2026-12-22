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
/// Reclaiming phase 2a-ii (Mike 2026-11-12): a cleansed wild keep is claimed only from your border (row P2-9), and wild
/// land claimed beyond your seat's ring needs a steward, a hero of the warlord's level less two at its keep (row P2-10).
/// Without one it is unruly: it earns nothing, and no more wild land may be claimed (except in a bases realm, shared 2.72.0).
/// </summary>
public class StewardTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeGameContent _content = new();

    private GoldService Gold => new(_db, new FakeSessionLog(), NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet => new(_db, new FakeSessionLog(), NullLogger<MaterialWalletService>.Instance);
    private TavernService Tavern => new(_db, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<TavernService>.Instance);
    private ItemLedgerService Items => new(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance);
    private WorldPveService Pve => new(_db, _content, Wallet, Gold, Tavern, NullLogger<WorldPveService>.Instance, Items);
    private WorldGarrisonService Garrisons => new(_db, _content, Gold, new FakeSessionLog(), NullLogger<WorldGarrisonService>.Instance,
        new WarLogService(_db, new FakeHubContext(), NullLogger<WarLogService>.Instance, new FakeClock()));

    private static string Contract => SharedContract.Version;
    private const string Low = "hero-low", High = "hero-high";

    public void Dispose() => _db.Dispose();

    // The seat at (0,0); a held region beside it at (1,0); wild land at (2,0) and (3,0), and (0,1) by the seat.
    private static WorldRegionData Seat()
    {
        var seat = TestWorld.OwnedBy(TestIds.Player, "r0", tier: 1);
        seat.IsCapital = true;
        return seat;
    }

    private static WorldRegionData Held(string id, int q, int r)
    {
        var held = TestWorld.Region(id, q, r, LocationOwnership.Player, TestIds.Player, tier: 1);
        return held;
    }

    private static WorldRegionData Cleansed(string id, int q, int r, int tier = 2)
    {
        var wild = TestWorld.Region(id, q, r, tier: tier);
        wild.Horde = HordeRules.NewWildHorde(tier);
        wild.Horde.ReclaimedAtUtcTicks = DateTime.UtcNow.Ticks;
        return wild;
    }

    private async Task<Guid> SeedAsync(long highLevel, params WorldRegionData[] regions)
    {
        var instance = await _db.AddInstanceAsync(TestIds.Owner, TestIds.Owner);
        await _db.AddWorldAsync(instance.Id, TestWorld.Blob(regions));
        await _db.AddPlayerSaveAsync(instance.Id, TestIds.Player,
            TestSave.ToJson(TestSave.Roster(TestSave.Character(Low, 2), TestSave.Character(High, highLevel))));
        return instance.Id;
    }

    private async Task<WorldRegionData> StoredAsync(Guid instance, string regionId)
    {
        var row = await _db.WorldViewGameData.AsNoTracking().SingleAsync(w => w.GameInstanceId == instance);
        return WorldRegionBlob.ReadAllRegions(JsonNode.Parse(row.GameData)).Single(r => r.RegionId == regionId);
    }

    private async Task<List<WorldRegionData>> AllAsync(Guid instance)
    {
        var row = await _db.WorldViewGameData.AsNoTracking().SingleAsync(w => w.GameInstanceId == instance);
        return WorldRegionBlob.ReadAllRegions(JsonNode.Parse(row.GameData));
    }

    private async Task<PveBeginRequest> AtKeepAsync(Guid instance, WorldRegionData region)
    {
        var keep = TestWorld.KeepIn(region);
        var party = await _db.PlayerParties.FirstOrDefaultAsync(p => p.GameInstanceId == instance && p.UserId == TestIds.Player);
        if (party == null)
        {
            party = new PlayerParty
            {
                GameInstanceId = instance, UserId = TestIds.Player, Name = "The Vanguard",
                CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { Low }),
            };
            _db.PlayerParties.Add(party);
        }
        party.State = CompanyState.Idle;
        party.RegionId = region.RegionId;
        party.SiteId = keep;
        await _db.SaveChangesAsync();
        return new PveBeginRequest(keep, Contract, null, party.Id);
    }

    private async Task<PveOutcome> BeginKeepAsync(Guid instance, WorldRegionData region) =>
        (await Pve.BeginAsync(instance, TestIds.Player, await AtKeepAsync(instance, region))).Outcome;

    private async Task ClaimKeepAsync(Guid instance, WorldRegionData region)
    {
        var (begun, runId) = await Pve.BeginAsync(instance, TestIds.Player, await AtKeepAsync(instance, region));
        Assert.True(begun.Succeeded, begun.Message);
        var run = await _db.PveRuns.SingleAsync(r => r.Id == runId);
        run.StartedAt = DateTime.UtcNow - TimeSpan.FromMinutes(2);
        await _db.SaveChangesAsync();
        var (claimed, _, world) = await Pve.ClaimAsync(instance, TestIds.Player, "Mike", new PveClaimRequest(runId, Contract));
        Assert.True(claimed.Succeeded, claimed.Message);
        var row = await _db.WorldViewGameData.SingleAsync(w => w.GameInstanceId == instance);
        row.GameData = world!.ToJsonString();
        await _db.SaveChangesAsync();
    }

    // -----------------------------------------------------------------
    // The rules
    // -----------------------------------------------------------------

    [Theory]
    [InlineData(1, 4)]
    [InlineData(2, 9)]
    [InlineData(3, 14)]
    [InlineData(4, 19)]
    public void AStewardStandsTwoLevelsUnderTheWarlord(int tier, int level) => Assert.Equal(level, StewardRules.LevelFor(tier));

    [Fact]
    public void TheSeatOverseesTheRegionsTouchingIt()
    {
        var regions = new List<WorldRegionData> { Seat(), Cleansed("r1", 0, 1), Cleansed("r2", 2, 0) };
        Assert.False(StewardRules.WouldNeedSteward(regions[1], TestIds.Player, regions));
        Assert.True(StewardRules.WouldNeedSteward(regions[2], TestIds.Player, regions));
    }

    [Fact]
    public void UnrulyLand_EarnsNothing_UntilItsStewardStandsThere()
    {
        var region = Held("r1", 2, 0);
        region.StewardNeeded = true;
        Assert.True(StewardRules.IsUnruly(region));
        Assert.Equal(0, GoldRules.RateFor(region));
        Assert.Equal(0, SeasonScoreRules.RateFor(region));

        region.StewardId = High;
        Assert.True(StewardRules.IsUnruly(region), "appointed, but not standing there");
        region.SiteOverrides[TestWorld.KeepIn(region)] = new SiteOverride { GarrisonCharacterIds = new List<string> { High } };
        Assert.False(StewardRules.IsUnruly(region));
        Assert.True(GoldRules.RateFor(region) > 0);
    }

    [Fact]
    public void TheStrongestHeroOfTheLevel_IsChosen()
    {
        var region = Cleansed("r2", 2, 0, tier: 2);
        var levels = new Dictionary<string, int> { [Low] = 2, [High] = 12, ["mid"] = 9 };
        Assert.Equal(High, StewardRules.ChooseSteward(region, levels.Keys, id => levels[id]));
        Assert.Null(StewardRules.ChooseSteward(region, new[] { Low }, id => levels[id]));
    }

    // -----------------------------------------------------------------
    // Claiming
    // -----------------------------------------------------------------

    [Fact]
    public async Task WildLand_IsClaimedOnlyFromYourBorder()
    {
        var far = Cleansed("r3", 3, 0);
        var instance = await SeedAsync(20, Seat(), far);
        var begun = await BeginKeepAsync(instance, far);
        Assert.Equal(PveError.NotPveTarget, begun.Error);
        Assert.Equal(StewardRules.NotBordering, begun.Message);
    }

    [Fact]
    public async Task LandTouchingTheSeat_NeedsNoSteward()
    {
        var near = Cleansed("r1", 0, 1);
        var instance = await SeedAsync(1, Seat(), near);
        await ClaimKeepAsync(instance, near);

        var stored = await StoredAsync(instance, "r1");
        Assert.True(stored.IsOwnedByPlayer(TestIds.Player));
        Assert.False(stored.StewardNeeded);
        Assert.False(StewardRules.IsUnruly(stored));
    }

    [Fact]
    public async Task LandBeyondTheRing_NeedsAHeroStrongEnough_FreeToStewardIt()
    {
        var beyond = Cleansed("r2", 2, 0, tier: 2);
        var instance = await SeedAsync(8, Seat(), Held("r1", 1, 0), beyond);
        var begun = await BeginKeepAsync(instance, beyond);
        Assert.Equal(PveError.NotPveTarget, begun.Error);
        Assert.Contains("level 9", begun.Message);
    }

    [Fact]
    public async Task AClaimBeyondTheRing_IsUnruly_UntilItsStewardIsStationed_AndBlocksTheNext()
    {
        var beyond = Cleansed("r2", 2, 0, tier: 2);
        var next = Cleansed("r4", 1, -1, tier: 1);   // beside the seat: no steward of its own needed
        var instance = await SeedAsync(12, Seat(), Held("r1", 1, 0), beyond, next);
        await ClaimKeepAsync(instance, beyond);

        var stored = await StoredAsync(instance, "r2");
        Assert.True(stored.StewardNeeded);
        Assert.True(StewardRules.IsUnruly(stored));
        var blocked = await BeginKeepAsync(instance, next);
        Assert.Equal(PveError.NotPveTarget, blocked.Error);
        Assert.Contains("has no steward", blocked.Message);

        // Stationing a hero under the level appoints nobody; the strong one is the steward.
        var keep = TestWorld.KeepIn(beyond);
        var (weak, weakResponse, weakWorld) = await Garrisons.SetAsync(instance, TestIds.Player, new GarrisonRequest(keep, new List<string> { Low }, Contract));
        Assert.True(weak.Succeeded, weak.Message);
        Assert.Null(weakResponse!.StewardId);
        var (set, response, world) = await Garrisons.SetAsync(instance, TestIds.Player, new GarrisonRequest(keep, new List<string> { Low, High }, Contract));
        Assert.True(set.Succeeded, set.Message);
        Assert.Equal(High, response!.StewardId);
        var row = await _db.WorldViewGameData.SingleAsync(w => w.GameInstanceId == instance);
        row.GameData = world!.ToJsonString();
        await _db.SaveChangesAsync();

        Assert.False(StewardRules.IsUnruly(await StoredAsync(instance, "r2")));
        Assert.Null(StewardRules.FirstUnruly(TestIds.Player, await AllAsync(instance)));
        Assert.Null(StewardRules.WhyNotClaim(next, TestIds.Player, await AllAsync(instance)));   // with its steward home, the next may be claimed
    }

    // -----------------------------------------------------------------
    [Fact]
    public async Task InABasesRealm_TheServerBeginsTheKeepFight_WhileOtherLandIsUnruly()
    {
        // Off the map's middle, which nobody holds in a bases realm.
        var seat = TestWorld.Region("r0", 4, 0, LocationOwnership.Player, TestIds.Player, tier: 1);
        seat.IsCapital = true;
        var left = TestWorld.Region("r2", 6, 0, LocationOwnership.Player, TestIds.Player, tier: 2);
        left.StewardNeeded = true;                 // its guard went off to claim
        var next = Cleansed("r3", 6, -1, tier: 2);
        var regions = new[] { seat, TestWorld.Region("r1", 5, 0, LocationOwnership.Player, TestIds.Player, tier: 1), left, next };
        foreach (var region in regions) region.RuleSet = WorldRuleSets.Bases;
        var instance = await SeedAsync(12, regions);
        _db.PlayerParties.Add(new PlayerParty
        {
            GameInstanceId = instance, UserId = TestIds.Player, Name = "The Second",
            CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { Low, High }),
        });
        await _db.SaveChangesAsync();

        Assert.True(StewardRules.IsUnruly(await StoredAsync(instance, "r2")));
        var begun = await BeginKeepAsync(instance, next);
        Assert.True(begun.Succeeded, begun.Message);
    }

    // ClickUp 18: the cleanser claims first, and the claim ends on a boss
    // -----------------------------------------------------------------

    private static WorldRegionData CleansedBy(string id, int q, int r, string by, TimeSpan ago, int tier = 1)
    {
        var wild = Cleansed(id, q, r, tier);
        wild.Horde!.CleansedBy = by;
        wild.Horde.ReclaimedAtUtcTicks = (DateTime.UtcNow - ago).Ticks;
        return wild;
    }

    [Fact]
    public void InABasesRealm_UnrulyLand_DoesNotBlockTheNextClaim_ButAFreeHeroIsStillNeeded()
    {
        // Testers, Mike 2026-12-21: the company sent to claim is the one that stopped guarding, so the block left them stuck.
        var left = Held("r2", 2, 0);
        left.Tier = 2;
        left.StewardNeeded = true;                 // beyond the ring, and nobody guards it now
        var next = Cleansed("r3", 2, -1, tier: 2); // borders r2, beyond the ring: it would need a steward too
        var regions = new List<WorldRegionData> { Seat(), Held("r1", 1, 0), left, next };
        Assert.True(StewardRules.IsUnruly(left));

        // Old rules: still refused.
        Assert.Contains("has no steward", StewardRules.WhyNotClaim(next, TestIds.Player, regions, 20));

        foreach (var region in regions) region.RuleSet = WorldRuleSets.Bases;
        Assert.Null(StewardRules.WhyNotClaim(next, TestIds.Player, regions, 20));
        Assert.Null(StewardRules.WhyNotClaim(next, TestIds.Player, regions));
        // The free-company check stands: nobody strong enough who guards nothing, no claim.
        Assert.Contains("You have none", StewardRules.WhyNotClaim(next, TestIds.Player, regions, 3));
        // And the land left behind still earns nothing.
        Assert.Equal(0, SeasonScoreRules.RateFor(left));
    }

    [Fact]
    public void TheCleanser_HasTheKeepFirst_ForSixHours()
    {
        var fresh = CleansedBy("r1", 0, 1, "rival", TimeSpan.FromHours(1));
        var now = new DateTime(fresh.Horde!.ReclaimedAtUtcTicks, DateTimeKind.Utc).AddHours(1);
        Assert.Equal("rival", StewardRules.FirstClaimer(fresh, now));
        Assert.Null(StewardRules.FirstClaimer(fresh, now.AddHours(StewardRules.FirstClaimHours)));
        Assert.Null(StewardRules.FirstClaimer(Cleansed("r2", 0, 1), now));   // cleansed before 1.95.0: nobody first

        var regions = new List<WorldRegionData> { Seat(), fresh };
        string? refusal = StewardRules.WhyNotClaim(fresh, TestIds.Player, regions, nowUtc: now);
        Assert.NotNull(refusal);
        Assert.Contains("5 hours left", refusal);
        Assert.DoesNotContain("cleansed this land", StewardRules.WhyNotClaim(fresh, "rival", regions, nowUtc: now) ?? "");   // not theirs to be refused for
        Assert.Null(StewardRules.WhyNotClaim(fresh, TestIds.Player, regions, nowUtc: now.AddHours(5)));
        Assert.Null(StewardRules.WhyNotClaim(fresh, TestIds.Player, regions));   // a reader without a clock skips it
    }

    [Fact]
    public async Task SomeoneElsesCleansing_HoldsTheKeep_ForSixHours()
    {
        var theirs = CleansedBy("r1", 0, 1, "rival", TimeSpan.FromHours(2));
        var instance = await SeedAsync(1, Seat(), theirs);
        var begun = await BeginKeepAsync(instance, theirs);
        Assert.Equal(PveError.NotPveTarget, begun.Error);
        Assert.Contains("cleansed this land", begun.Message);
    }

    [Fact]
    public async Task SomeoneElsesCleansing_LapsesAfterSixHours()
    {
        var lapsed = CleansedBy("r4", 1, -1, "rival", TimeSpan.FromHours(7));
        var later = await SeedAsync(1, Seat(), lapsed);
        await ClaimKeepAsync(later, lapsed);
        Assert.True((await StoredAsync(later, "r4")).IsOwnedByPlayer(TestIds.Player));
    }

    [Fact]
    public async Task MyOwnCleansing_IsMineToClaim_AndTheBlobKeepsWhoCleansedIt()
    {
        var mine = CleansedBy("r1", 0, 1, TestIds.Player, TimeSpan.FromHours(1));
        var instance = await SeedAsync(1, Seat(), mine);
        Assert.Equal(TestIds.Player, (await StoredAsync(instance, "r1")).Horde!.CleansedBy);
        await ClaimKeepAsync(instance, mine);
        Assert.True((await StoredAsync(instance, "r1")).IsOwnedByPlayer(TestIds.Player));
    }

    [Fact]
    public void AWildClaim_EndsOnABoss_WhateverTheTier_AndIsPricedAsOne()
    {
        var tuning = new RunTuning();
        Assert.False(BossRules.HasBoss(tuning, 1));
        Assert.True(BossRules.HasBoss(tuning, 1, forced: true));
        Assert.True(StewardRules.ClaimEndsOnBoss(Cleansed("r1", 0, 1, tier: 1)));
        Assert.False(StewardRules.ClaimEndsOnBoss(Held("r2", 1, 0)));

        var plain = RunRewardCalculator.Calculate(3, 1, tuning, null, new Random(1), site: LocationType.Castle);
        var claim = RunRewardCalculator.Calculate(3, 1, tuning, null, new Random(1), site: LocationType.Castle, forceBoss: true);
        Assert.True(claim.Experience > plain.Experience);
        Assert.Equal(RunRewardCalculator.PlannedEnemies(1, tuning, LocationType.Castle) + 1,
            RunRewardCalculator.PlannedEnemies(1, tuning, LocationType.Castle, forceBoss: true));
    }
}
