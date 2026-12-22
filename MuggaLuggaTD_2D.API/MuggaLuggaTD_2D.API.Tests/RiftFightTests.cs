using Enums;
using Items.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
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
/// Rifts, phase 3: fighting one (Invasions spec §4, §5.3, R3). A rift site is entered by a company at
/// rest in the rift's region, while the rift is open; a Lesser Rift by its region's owner alone. A win
/// pays a run ×1.25; one win seals a Lesser Rift, and a Great Rift's places are won in order, its Heart sealing it. Each site locks its winner
/// out for 10 minutes (<see cref="RiftRules.SiteLockout"/>; 20 before 2.19.0).
/// </summary>
public class RiftFightTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeSessionLog _log = new();
    private readonly FakeHubContext _hub = new();
    private readonly FakeGameContent _content = new()
    {
        DroppableItems = new[] { new ItemTemplate { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon } }
    };
    private Guid _realm;
    private const string Hero = "hero";

    public void Dispose() => _db.Dispose();

    private ItemLedgerService Items => new(_db, _log, NullLogger<ItemLedgerService>.Instance);
    private GoldService Gold => new(_db, _log, NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet => new(_db, _log, NullLogger<MaterialWalletService>.Instance);

    private RiftService Rifts()
    {
        var clock = new FakeClock(DateTime.UtcNow);
        var letters = new LetterService(_db, _hub, NullLogger<LetterService>.Instance, clock);
        var warLog = new WarLogService(_db, _hub, NullLogger<WarLogService>.Instance, clock, letters);
        return new RiftService(_db, _content, Items, _log, NullLogger<RiftService>.Instance, _hub, new RealmPresence(), warLog, letters);
    }

    private WorldPveService Pve => PveWith();

    private WorldPveService PveWith(RiftSettings? settings = null) => new(_db, _content, Wallet, Gold,
        new TavernService(_db, _content, Wallet, Gold, _log, NullLogger<TavernService>.Instance),
        NullLogger<WorldPveService>.Instance, Items, rifts: Rifts(), riftSettings: settings);

    /// <summary>The player holds r1 (tier 2, Forest); r2 is wild; the rival holds r3.</summary>
    private async Task RealmAsync()
    {
        var instance = await _db.AddInstanceAsync();
        _realm = instance.Id;
        await _db.AddWorldAsync(_realm, TestWorld.Blob(
            TestWorld.Region("r1", 0, 0, LocationOwnership.Player, TestIds.Player, tier: 2, biome: BiomeType.Forest),
            TestWorld.Region("r2", 1, 0, tier: 4),
            TestWorld.Region("r3", 2, 0, LocationOwnership.Player, TestIds.Rival)));
        foreach (var user in new[] { TestIds.Player, TestIds.Rival })
        {
            _db.Users.Add(new ApplicationUser { Id = user, UserName = user, DisplayName = user });
            await _db.AddPlayerSaveAsync(_realm, user, TestSave.ToJson(TestSave.Roster(TestSave.Character(Hero))));
        }
        await _db.SaveChangesAsync();
    }

    private async Task<Rift> RiftAsync(RiftKind kind, string regionId, RiftStage stage = RiftStage.Open)
    {
        var now = DateTime.UtcNow;
        var rift = new Rift
        {
            GameInstanceId = _realm, SeasonNumber = 1, Kind = kind, EventNumber = 1, RegionId = regionId,
            TargetUserId = kind == RiftKind.Lesser ? TestIds.Player : null, Stage = stage,
            OmenAt = now.AddMinutes(-30), OpensAt = now.AddMinutes(-10), ClosesAt = now.AddHours(1),
            BreachMax = 1, Breach = 1,
        };
        _db.Rifts.Add(rift);
        await _db.SaveChangesAsync();
        return rift;
    }

    /// <summary>A Great Rift in r2 whose places are all open to both players: they won its Breach and Hollow a while ago.</summary>
    private async Task<Rift> GreatRiftAsync()
    {
        var rift = await RiftAsync(RiftKind.Great, "r2");
        foreach (var user in new[] { TestIds.Player, TestIds.Rival }) await Rifts().DebugSetPlacesWonAsync(rift, user, 2);
        return rift;
    }

    /// <summary>Stands the user's company at rest at a site, and asks to fight <paramref name="siteId"/> with it.</summary>
    private async Task<PveBeginRequest> CompanyAtAsync(string standsAt, string siteId, string userId = TestIds.Player)
    {
        var party = await _db.PlayerParties.FirstOrDefaultAsync(p => p.GameInstanceId == _realm && p.UserId == userId);
        if (party == null)
        {
            party = new PlayerParty
            {
                GameInstanceId = _realm, UserId = userId, Name = "The Vanguard",
                CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { Hero }),
            };
            _db.PlayerParties.Add(party);
        }
        party.State = CompanyState.Idle;
        party.RegionId = SiteSpec.RegionIdOf(standsAt);
        party.SiteId = standsAt;
        await _db.SaveChangesAsync();
        return new PveBeginRequest(siteId, SharedContract.Version, null, party.Id);
    }

    private async Task<PveClaimResponse> WinAsync(string siteId, string standsAt, string userId = TestIds.Player)
    {
        var (began, runId, _) = await Pve.BeginRiftAsync(_realm, userId, await CompanyAtAsync(standsAt, siteId, userId));
        Assert.True(began.Succeeded, began.Message);
        var run = await _db.PveRuns.SingleAsync(r => r.Id == runId);
        run.StartedAt = DateTime.UtcNow.AddMinutes(-3);
        await _db.SaveChangesAsync();

        var (claimed, response, world) = await Pve.ClaimAsync(_realm, userId, userId, new PveClaimRequest(runId, SharedContract.Version));
        Assert.True(claimed.Succeeded, claimed.Message);
        Assert.Null(world);   // a rift win changes no land
        return response!;
    }

    // -----------------------------------------------------------------
    // The rules
    // -----------------------------------------------------------------

    [Fact]
    public void ARiftSitesId_RoundTrips_AndARegionsSiteIsNotOne()
    {
        string id = RiftRules.SiteId("abc-123", 2);
        Assert.Equal("rift:abc-123:2", id);
        Assert.True(RiftRules.TryParseSiteId(id, out var rift, out var index));
        Assert.Equal(("abc-123", 2), (rift, index));

        Assert.False(RiftRules.TryParseSiteId("r4:3", out _, out _));
        Assert.False(RiftRules.TryParseSiteId("rift:abc", out _, out _));
        Assert.False(RiftRules.TryParseSiteId("rift::1", out _, out _));
    }

    [Fact]
    public void ARift_FightsATierAboveItsLand_TheHollowAndHeartTwo_WavesCappedAtIV()
    {
        Assert.Equal(3, RiftRules.SiteTier(RiftKind.Great, 2, 0));
        Assert.Equal(4, RiftRules.SiteTier(RiftKind.Great, 2, 1));
        Assert.Equal(4, RiftRules.SiteTier(RiftKind.Great, 2, 2));
        Assert.Equal(4, RiftRules.SiteTier(RiftKind.Great, 4, 2));
        Assert.Equal(3, RiftRules.SiteTier(RiftKind.Lesser, 2, 0));
        Assert.Equal(6, RiftRules.EffectiveTier(RiftKind.Great, 4, 2));
    }

    [Theory]
    // land tier, kind, site, level: a portal's at the effective tier (rift-fights §3)
    [InlineData(1, RiftKind.Lesser, 0, 10)]
    [InlineData(1, RiftKind.Great, 0, 10)]
    [InlineData(1, RiftKind.Great, 1, 15)]
    [InlineData(3, RiftKind.Great, 0, 20)]
    [InlineData(3, RiftKind.Great, 2, 25)]
    [InlineData(4, RiftKind.Lesser, 0, 25)]
    [InlineData(4, RiftKind.Great, 2, 30)]
    public void ARiftsLevel_IsThePortalsOneTierUp(int landTier, RiftKind kind, int index, int level)
    {
        Assert.Equal(level, RiftRules.SiteLevel(kind, landTier, index));
        // never under the land's own portal (RegionGenerator: 5 x tier), as it was before 2.0.0
        Assert.True(RiftRules.SiteLevel(kind, landTier, index) > landTier * 5);
    }

    [Fact]
    public void ARiftbornFightOutsideARift_IsATierUp()
    {
        Assert.Equal(16, RiftRules.SteppedLevel(11));
        Assert.Equal(6, RiftRules.SteppedLevel(0));
    }

    [Fact]
    public void TheRiftborn_ComeFromAnotherBiome_TheSameEveryTime()
    {
        foreach (var biome in (BiomeType[])Enum.GetValues(typeof(BiomeType)))
            for (int i = 0; i < 20; i++)
            {
                string rift = $"rift-{i}";
                var donor = RiftRules.DonorBiome(rift, biome);
                Assert.NotEqual(biome, donor);
                Assert.Equal(donor, RiftRules.DonorBiome(rift, biome));
            }
    }

    [Fact]
    public void TheBreachTakesTwoMutators_TheHollowAndHeartThree_NeverStarless()
    {
        var seen = new HashSet<RiftMutator>();
        for (int i = 0; i < 60; i++)
        {
            string rift = Guid.NewGuid().ToString();
            var breach = RiftRules.Mutators(rift, RiftKind.Great, 0);
            var hollow = RiftRules.Mutators(rift, RiftKind.Great, 1);
            Assert.Equal(2, breach.Count);
            Assert.Equal(3, hollow.Count);
            Assert.Equal(breach, hollow.Take(2));
            Assert.Equal(3, hollow.Distinct().Count());
            Assert.Equal(hollow, RiftRules.Mutators(rift, RiftKind.Great, 2));
            Assert.Equal(breach, RiftRules.Mutators(rift, RiftKind.Lesser, 0));
            Assert.DoesNotContain(RiftMutator.Starless, hollow);
            Assert.Single(RiftRules.AmbushMutators(rift));
            Assert.Equal(breach[0], RiftRules.AmbushMutators(rift)[0]);
            Assert.Single(RiftRules.LandMutators(rift));
            seen.UnionWith(hollow);
        }
        Assert.Equal(RiftRules.RiftRolledMutators.Length, seen.Count);
        Assert.Equal(RiftRules.RolledMutators.Length - 1, RiftRules.RiftRolledMutators.Length);
    }

    [Fact]
    public void AnInvasion_HarriesEveryHourItTouches_PatrolOrNot()
    {
        var from = new DateTime(2026, 10, 11, 12, 30, 0, DateTimeKind.Utc);
        var invasion = new Invasion { RiftId = "r", RegionId = "r1", From = from, Until = from.AddHours(2) };
        long hour = HarassmentRules.HourOf(from);
        Assert.False(invasion.CoversHour(hour - 1));
        Assert.True(invasion.CoversHour(hour));
        Assert.True(invasion.CoversHour(hour + 2));   // 14:00-14:30 is still invaded
        Assert.False(invasion.CoversHour(hour + 3));

        var all = new[] { invasion };
        Assert.True(RiftRules.IsHarried("realm", "r1", hour + 1, patrolled: true, all));
        Assert.False(RiftRules.IsHarried("realm", "r2", hour + 1, patrolled: true, all));
        Assert.Equal(RiftRules.InvadedAmbushFactor, RiftRules.AmbushChanceFactor(all, "r1", from.AddMinutes(5)));
        Assert.Equal(1.0, RiftRules.AmbushChanceFactor(all, "r1", from.AddHours(3)));
    }

    // -----------------------------------------------------------------
    // Going in
    // -----------------------------------------------------------------

    [Fact]
    public async Task ACompanyAnywhereInTheRegion_CanEnterAGreatRiftsSite_AndIsToldTheFight()
    {
        await RealmAsync();
        var rift = await GreatRiftAsync();

        var (outcome, runId, encounter) = await Pve.BeginRiftAsync(_realm, TestIds.Player,
            await CompanyAtAsync("r2:4", RiftRules.SiteId(rift.Id.ToString(), 1)));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.NotEqual(Guid.Empty, runId);
        Assert.NotNull(encounter);
        Assert.Equal(4, encounter!.Tier);   // the Hollow on tier-4 land: waves at IV
        Assert.Equal(RiftRules.SiteLevel(RiftKind.Great, 4, 1), encounter.Level);   // level 30, tier VI's
        Assert.NotEqual(BiomeType.Grassland, encounter.DonorBiome);
        Assert.Equal(3, encounter.Mutators.Count);
    }

    [Fact]
    public async Task NobodyGoesIn_BeforeItOpens_FromAnotherRegion_OrToAnotherLordsLesserRift()
    {
        await RealmAsync();
        var omen = await RiftAsync(RiftKind.Great, "r2", RiftStage.Omen);
        var (early, _, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player,
            await CompanyAtAsync("r2:0", RiftRules.SiteId(omen.Id.ToString(), 0)));
        Assert.Equal(PveError.NotPveTarget, early.Error);

        omen.Stage = RiftStage.Open;
        await _db.SaveChangesAsync();
        var (elsewhere, _, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player,
            await CompanyAtAsync("r1:0", RiftRules.SiteId(omen.Id.ToString(), 0)));
        Assert.Equal(PveError.NoCompanyThere, elsewhere.Error);

        var (noSuchSite, _, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player,
            await CompanyAtAsync("r2:0", RiftRules.SiteId(omen.Id.ToString(), 3)));
        Assert.Equal(PveError.LocationNotFound, noSuchSite.Error);

        var lesser = await RiftAsync(RiftKind.Lesser, "r1");
        var (notTheirs, _, _) = await Pve.BeginRiftAsync(_realm, TestIds.Rival,
            await CompanyAtAsync("r1:0", RiftRules.SiteId(lesser.Id.ToString(), 0), TestIds.Rival));
        Assert.Equal(PveError.NotPveTarget, notTheirs.Error);
    }

    // -----------------------------------------------------------------
    // Winning
    // -----------------------------------------------------------------

    [Fact]
    public async Task AHeartWin_PaysARunAndAQuarter_SealsTheRift_AndLocksThatSiteForTenMinutes()
    {
        await RealmAsync();
        var rift = await GreatRiftAsync();
        string heart = RiftRules.SiteId(rift.Id.ToString(), 2);

        var won = await WinAsync(heart, "r2:1");

        int tier = RiftRules.SiteTier(RiftKind.Great, 4, 2);
        var plain = RunRewardCalculator.Calculate(RiftRules.SiteLevel(RiftKind.Great, 4, 2), tier, _content.RunTuning,
            Array.Empty<ItemTemplate>(), new Random(1), site: RiftRules.SiteType);
        Assert.Equal(RiftRules.Boosted(plain.Experience), won.Experience);
        Assert.Equal(RiftRules.Boosted(plain.Gold), won.Gold);

        Assert.NotNull(won.Rift);
        Assert.Equal((true, ItemRarityTypes.Rare, false, RiftStage.Open), (won.Rift!.SealedByMe, won.Rift.Chest, won.Rift.Late, won.Rift.Stage));
        var mine = await _db.RiftContributions.AsNoTracking().SingleAsync(c => c.RiftId == rift.Id);
        Assert.Equal((TestIds.Player, 1), (mine.UserId, mine.Wins));
        Assert.True(won.LockedUntil > DateTime.UtcNow.AddMinutes(9));
        Assert.Single(_hub.Sent, s => s.Method == "RiftUpdated");

        // The win itself tells nobody: the claim does, once it is committed, or the realm would read the rift as it was.
        _hub.Sent.Clear();
        await Rifts().RecordWinAsync(rift.Id, TestIds.Rival, 2);
        Assert.DoesNotContain(_hub.Sent, s => s.Method == "RiftUpdated");

        // The same site is locked to them; the rift's other sites are not, and nor is it to anyone else.
        var (again, _, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player, await CompanyAtAsync("r2:1", heart));
        Assert.Equal(PveError.SiteLocked, again.Error);
        var (breach, _, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player,
            await CompanyAtAsync("r2:1", RiftRules.SiteId(rift.Id.ToString(), 0)));
        Assert.True(breach.Succeeded, breach.Message);
        var (rival, _, _) = await Pve.BeginRiftAsync(_realm, TestIds.Rival, await CompanyAtAsync("r2:2", heart, TestIds.Rival));
        Assert.True(rival.Succeeded, rival.Message);

        // The region view's lockout list carries it, at 10 minutes.
        var clears = await Pve.ClearsAsync(_realm, TestIds.Player);
        var locked = Assert.Single(clears.Clears, c => c.SiteId == heart);
        Assert.InRange((locked.LockedUntil - DateTime.UtcNow).TotalMinutes, 9, 10.1);
    }

    [Fact]
    public async Task AGreatRiftsPlaces_AreEnteredInOrder_AndAWinCountsAtTheNextRift()
    {
        await RealmAsync();
        var rift = await RiftAsync(RiftKind.Great, "r2");
        async Task<PveError?> Begin(Rift at, int index)
        {
            var (outcome, _, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player,
                await CompanyAtAsync("r2:0", RiftRules.SiteId(at.Id.ToString(), index)));
            return outcome.Succeeded ? null : outcome.Error;
        }

        Assert.Equal(PveError.NotPveTarget, await Begin(rift, 1));
        Assert.Equal(PveError.NotPveTarget, await Begin(rift, 2));
        var won = await WinAsync(RiftRules.SiteId(rift.Id.ToString(), 0), "r2:0");
        Assert.Equal((false, null, false), (won.Rift!.SealedByMe, won.Rift.Chest, won.Rift.Late));
        Assert.Null(await Begin(rift, 1));
        Assert.Equal(PveError.NotPveTarget, await Begin(rift, 2));

        // Out of time. At the next rift they go on from the Hollow.
        (await _db.Rifts.SingleAsync(r => r.Id == rift.Id)).Stage = RiftStage.Erupted;
        var next = await RiftAsync(RiftKind.Great, "r2");
        next.EventNumber = 2;
        await _db.SaveChangesAsync();
        Assert.Null(await Begin(next, 1));
        Assert.Equal(PveError.NotPveTarget, await Begin(next, 2));
    }

    [Fact]
    public async Task NobodyGoesInto_AGreatRift_WhoseTimeIsUp_ThoughTheSweepHasNotClosedIt()
    {
        await RealmAsync();
        var rift = await GreatRiftAsync();
        rift.ClosesAt = DateTime.UtcNow.AddSeconds(-5);
        await _db.SaveChangesAsync();

        var (late, _, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player, await CompanyAtAsync("r2:0", RiftRules.SiteId(rift.Id.ToString(), 2)));
        Assert.Equal(PveError.NotPveTarget, late.Error);
    }

    [Fact]
    public async Task OneWin_SealsALesserRift_AndItsLordGetsTheChest()
    {
        await RealmAsync();
        var rift = await RiftAsync(RiftKind.Lesser, "r1", RiftStage.Invaded);

        var won = await WinAsync(RiftRules.SiteId(rift.Id.ToString(), 0), "r1:0");

        Assert.Equal(RiftStage.Sealed, won.Rift!.Stage);
        Assert.True(won.Rift.SealedByMe);
        var mine = await _db.RiftContributions.AsNoTracking().SingleAsync(c => c.RiftId == rift.Id);
        Assert.Equal(RiftRules.LesserChest, mine.ChestRarity);
        Assert.Contains(_hub.Sent, s => s.Method == "RiftUpdated");
    }

    [Fact]
    public async Task ALesserRift_GoesWithTheLand()
    {
        await RealmAsync();
        var rift = await RiftAsync(RiftKind.Lesser, "r1", RiftStage.Invaded);

        // The rival takes r1: the rift (and its invasion) is now theirs to close, not the player's.
        var row = await _db.WorldViewGameData.SingleAsync(w => w.GameInstanceId == _realm);
        var world = System.Text.Json.Nodes.JsonNode.Parse(row.GameData);
        WorldRegionBlob.CaptureRegion(WorldRegionBlob.FindRegion(world, "r1")!, TestIds.Rival, TestIds.Rival);
        row.GameData = world!.ToJsonString();
        await _db.SaveChangesAsync();

        string site = RiftRules.SiteId(rift.Id.ToString(), 0);
        var (player, _, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player, await CompanyAtAsync("r1:0", site));
        Assert.Equal(PveError.NotPveTarget, player.Error);
        var (rival, _, _) = await Pve.BeginRiftAsync(_realm, TestIds.Rival, await CompanyAtAsync("r1:1", site, TestIds.Rival));
        Assert.True(rival.Succeeded, rival.Message);

        await Rifts().AdvanceAsync(_realm);
        Assert.Equal(TestIds.Rival, (await _db.Rifts.AsNoTracking().SingleAsync(r => r.Id == rift.Id)).TargetUserId);
    }

    // -----------------------------------------------------------------
    // The least a fight can take (next-direction #56)
    // -----------------------------------------------------------------

    [Theory]
    [InlineData(1, 5 * 14 / 3.0)]
    [InlineData(2, 6 * 14 / 3.0)]
    [InlineData(3, 8 * 14 / 3.0)]
    [InlineData(4, 10 * 14 / 3.0)]
    public void TheLeastARiftFightTakes_IsAThirdOfItsWavesTime(int siteTier, double seconds) =>
        Assert.Equal(seconds, RiftRules.MinimumFightSeconds(new RunTuning(), siteTier), 6);

    /// <summary>Begins at a place, and claims the win as if the fight had lasted the least it can and <paramref name="spare"/> more.</summary>
    private async Task<(PveOutcome Outcome, PveClaimResponse? Response, Guid RunId)> ClaimAfterAsync(
        RiftKind kind, int index, int siteTier, double spare, RiftSettings? settings = null)
    {
        await RealmAsync();
        var rift = kind == RiftKind.Great ? await GreatRiftAsync() : await RiftAsync(kind, "r1");
        var request = await CompanyAtAsync(kind == RiftKind.Great ? "r2:0" : "r1:0", RiftRules.SiteId(rift.Id.ToString(), index));
        var (began, runId, encounter) = await Pve.BeginRiftAsync(_realm, TestIds.Player, request);
        Assert.True(began.Succeeded, began.Message);
        Assert.Equal(siteTier, encounter!.Tier);

        (await _db.PveRuns.SingleAsync(r => r.Id == runId)).StartedAt =
            DateTime.UtcNow.AddSeconds(-RiftRules.MinimumFightSeconds(_content.RunTuning, siteTier) - spare);
        await _db.SaveChangesAsync();
        var (outcome, response, _) = await PveWith(settings).ClaimAsync(_realm, TestIds.Player, "p", new PveClaimRequest(runId, SharedContract.Version));
        return (outcome, response, runId);
    }

    [Theory]
    [InlineData(RiftKind.Great, 0, 4)]
    [InlineData(RiftKind.Great, 1, 4)]
    [InlineData(RiftKind.Great, 2, 4)]
    [InlineData(RiftKind.Lesser, 0, 3)]
    public async Task AWinFasterThanItsWaves_IsRefused_PaysNothing_AndSealsNothing(RiftKind kind, int index, int siteTier)
    {
        var (outcome, response, runId) = await ClaimAfterAsync(kind, index, siteTier, spare: -2);

        Assert.Equal(PveError.RunTooFast, outcome.Error);
        Assert.Null(response);
        Assert.Null((await _db.PveRuns.AsNoTracking().SingleAsync(r => r.Id == runId)).ClaimedAt);
        Assert.Null((await _db.Rifts.AsNoTracking().SingleAsync()).SealedAt);
        Assert.Empty(await _db.PlayerMaterials.AsNoTracking().ToListAsync());
    }

    [Theory]
    [InlineData(RiftKind.Great, 0, 4)]
    [InlineData(RiftKind.Great, 1, 4)]
    [InlineData(RiftKind.Great, 2, 4)]
    [InlineData(RiftKind.Lesser, 0, 3)]
    public async Task AWinJustSlowEnough_Counts(RiftKind kind, int index, int siteTier)
    {
        var (outcome, response, _) = await ClaimAfterAsync(kind, index, siteTier, spare: 0.5);

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(kind == RiftKind.Lesser || index == RiftRules.HeartIndex, response!.Rift!.SealedByMe);
    }

    [Fact]
    public async Task WhereTheMinimumIsOff_ADebugWinCounts_ButStillNotInsideTenSeconds()
    {
        var off = new RiftSettings(EnforceMinimumFight: false);
        var (outcome, _, runId) = await ClaimAfterAsync(RiftKind.Great, 2, 4, spare: -30, off);
        Assert.True(outcome.Succeeded, outcome.Message);

        var run = await _db.PveRuns.SingleAsync(r => r.Id == runId);
        (run.ClaimedAt, run.StartedAt) = (null, DateTime.UtcNow.AddSeconds(-5));
        await _db.SaveChangesAsync();
        var (again, _, _) = await PveWith(off).ClaimAsync(_realm, TestIds.Player, "p", new PveClaimRequest(runId, SharedContract.Version));
        Assert.Equal(PveError.RunTooFast, again.Error);
    }

    [Fact]
    public void TheMinimumIsOn_UnlessASettingTurnsItOff()
    {
        Assert.True(RiftSettings.From(new ConfigurationBuilder().Build()).EnforceMinimumFight);
        Assert.False(RiftSettings.From(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Rifts:EnforceMinimumFight"] = "false" }).Build()).EnforceMinimumFight);
    }

    [Fact]
    public async Task ARiftThatEruptedMidFight_StillPaysTheRunAndTheHeartsChest_ButIsNotSealed()
    {
        await RealmAsync();
        var rift = await GreatRiftAsync();
        string site = RiftRules.SiteId(rift.Id.ToString(), 2);
        var (began, runId, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player, await CompanyAtAsync("r2:0", site));
        Assert.True(began.Succeeded, began.Message);

        var stored = await _db.Rifts.SingleAsync(r => r.Id == rift.Id);
        stored.Stage = RiftStage.Erupted;
        var run = await _db.PveRuns.SingleAsync(r => r.Id == runId);
        run.StartedAt = DateTime.UtcNow.AddMinutes(-3);
        await _db.SaveChangesAsync();

        var (claimed, response, _) = await Pve.ClaimAsync(_realm, TestIds.Player, "p", new PveClaimRequest(runId, SharedContract.Version));
        Assert.True(claimed.Succeeded, claimed.Message);
        Assert.True(response!.Experience > 0);
        Assert.Equal((false, ItemRarityTypes.Rare, true, RiftStage.Erupted),
            (response.Rift!.SealedByMe, response.Rift.Chest, response.Rift.Late, response.Rift.Stage));
        Assert.Null((await _db.Rifts.AsNoTracking().SingleAsync(r => r.Id == rift.Id)).SealedAt);
    }

    // -----------------------------------------------------------------
    // Run drops, phase 2 (ClickUp 32): what falls is what you keep
    // -----------------------------------------------------------------

    [Fact]
    public async Task ARiftRun_PlansItsDrops_AndTheClaimGrantsThemUpToTheKills()
    {
        await RealmAsync();
        TestDrops.Droppable(_content);
        var rift = await GreatRiftAsync();
        string heart = RiftRules.SiteId(rift.Id.ToString(), 2);

        var (began, runId, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player, await CompanyAtAsync("r2:1", heart));
        Assert.True(began.Succeeded, began.Message);
        Assert.NotNull(await TestDrops.StoredAsync(_db, runId));
        Assert.NotNull(await Pve.DropsOfAsync(runId));   // what pve/begin sends

        await TestDrops.PlanAsync(_db, runId, TestDrops.Gear(1, "first"), TestDrops.Stuff(2), TestDrops.Gear(4, "fourth"));
        var run = await _db.PveRuns.SingleAsync(r => r.Id == runId);
        run.StartedAt = DateTime.UtcNow.AddMinutes(-3);
        await _db.SaveChangesAsync();

        var (claimed, response, _) = await Pve.ClaimAsync(_realm, TestIds.Player, TestIds.Player,
            new PveClaimRequest(runId, SharedContract.Version, KillCount: 3));

        Assert.True(claimed.Succeeded, claimed.Message);
        Assert.Equal(new[] { "first" }, response!.Items.Select(i => i.Id));
        var essence = Assert.Single(response.Materials!);
        Assert.Equal((int)RiftRules.Boosted(1), essence.Quantity);   // the rift's quarter still scales materials
    }

    [Fact]
    public async Task ARiftRunsPlan_HoldsItsRiftDropAndShards_AndAWinGrantsThem()
    {
        await RealmAsync();
        TestDrops.Droppable(_content);
        var rift = await GreatRiftAsync();
        string hollow = RiftRules.SiteId(rift.Id.ToString(), 1);

        var (began, runId, encounter) = await Pve.BeginRiftAsync(_realm, TestIds.Player, await CompanyAtAsync("r2:1", hollow));
        Assert.True(began.Succeeded, began.Message);
        var plan = (await Pve.DropsOfAsync(runId))!;
        int planned = RunRewardCalculator.PlannedEnemies(encounter!.Tier, _content.RunTuning, RiftRules.SiteType);
        Assert.Contains(plan, d => d.Item != null && d.Item.Rarity >= ItemRarityTypes.Magic && d.Kill == (int)Math.Round(planned * 0.5));
        int shards = plan.Where(d => d.Material == RiftLoot.ShardName).Sum(d => d.Quantity);
        Assert.True(shards >= RiftLoot.ShardsForWin(RiftKind.Great, 1).Least, $"{shards} shards");

        var run = await _db.PveRuns.SingleAsync(r => r.Id == runId);
        run.StartedAt = DateTime.UtcNow.AddMinutes(-3);
        await _db.SaveChangesAsync();
        var (claimed, response, _) = await Pve.ClaimAsync(_realm, TestIds.Player, TestIds.Player,
            new PveClaimRequest(runId, SharedContract.Version, KillCount: planned));
        Assert.True(claimed.Succeeded, claimed.Message);
        // The shards come as rolled: the rift's boost is on its loot, not its own rule (Mike, 2026-12-10).
        Assert.Equal(shards, response!.Materials!.Where(m => m.MaterialName == RiftLoot.ShardName).Sum(m => m.Quantity));
        Assert.Contains(response.Items, i => i.Rarity >= ItemRarityTypes.Magic);
    }

    [Fact]
    public async Task StartingARiftAgain_KeepsWhatItWasGoingToDrop()
    {
        await RealmAsync();
        TestDrops.Droppable(_content);
        var rift = await GreatRiftAsync();
        string hollow = RiftRules.SiteId(rift.Id.ToString(), 1);

        var (began, first, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player, await CompanyAtAsync("r2:1", hollow));
        Assert.True(began.Succeeded, began.Message);
        string plan = (await _db.PveRuns.AsNoTracking().SingleAsync(r => r.Id == first)).DropsJson!;

        // Starting over, again and again, shows the same drops: no re-rolling the boosted piece for free (epic review).
        for (int again = 0; again < 3; again++)
        {
            var (rebegan, next, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player, await CompanyAtAsync("r2:1", hollow));
            Assert.True(rebegan.Succeeded, rebegan.Message);
            Assert.NotEqual(first, next);
            Assert.Equal(plan, (await _db.PveRuns.AsNoTracking().SingleAsync(r => r.Id == next)).DropsJson);
        }
        Assert.Single(await _db.PveRuns.Where(r => r.LocationId == hollow && r.ClaimedAt == null).ToListAsync());
    }

    [Fact]
    public async Task GivingARiftUp_StillKeepsWhatItWasGoingToDrop_UntilItIsWon()
    {
        await RealmAsync();
        TestDrops.Droppable(_content);
        var rift = await GreatRiftAsync();
        string hollow = RiftRules.SiteId(rift.Id.ToString(), 1);

        // Giving up costs nothing since no-capture, so it must not be a free reroll (Gate B, 2026-12-21).
        var (_, first, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player, await CompanyAtAsync("r2:1", hollow));
        await TestDrops.PlanAsync(_db, first, TestDrops.Gear(1, "kept"));
        for (int again = 0; again < 2; again++)
        {
            var open = (await _db.PveRuns.AsNoTracking().SingleAsync(r => r.LocationId == hollow && r.ClaimedAt == null)).Id;
            Assert.True((await Pve.AbandonAsync(_realm, TestIds.Player, new PveAbandonRequest(open, SharedContract.Version))).Outcome.Succeeded);
            var (_, next, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player, await CompanyAtAsync("r2:1", hollow));
            Assert.Contains((await Pve.DropsOfAsync(next))!, d => d.Item?.Id == "kept");
        }

        // Won: that plan is spent, though the tries given up before it are still there.
        var won = (await _db.PveRuns.SingleAsync(r => r.LocationId == hollow && r.ClaimedAt == null));
        won.ClaimedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        var (_, afterWin, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player, await CompanyAtAsync("r2:1", hollow));
        Assert.DoesNotContain((await Pve.DropsOfAsync(afterWin))!, d => d.Item?.Id == "kept");
    }

    [Fact]
    public async Task ARiftRunSettled_OrExpired_LetsTheNextOneRollItsOwn()
    {
        await RealmAsync();
        TestDrops.Droppable(_content);
        var rift = await GreatRiftAsync();
        string hollow = RiftRules.SiteId(rift.Id.ToString(), 1);

        // Won: the next attempt is a new fight with its own drops.
        var (_, settled, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player, await CompanyAtAsync("r2:1", hollow));
        await TestDrops.PlanAsync(_db, settled, TestDrops.Gear(1, "settled"));
        (await _db.PveRuns.SingleAsync(r => r.Id == settled)).ClaimedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        var (_, afterSettled, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player, await CompanyAtAsync("r2:1", hollow));
        Assert.DoesNotContain((await Pve.DropsOfAsync(afterSettled))!, d => d.Item?.Id == "settled");

        // Left open past its expiry: no plan is carried from a run that could no longer be claimed.
        await TestDrops.PlanAsync(_db, afterSettled, TestDrops.Gear(1, "expired"));
        (await _db.PveRuns.SingleAsync(r => r.Id == afterSettled)).StartedAt = DateTime.UtcNow - WorldPveService.RunExpiry - TimeSpan.FromMinutes(1);
        await _db.SaveChangesAsync();
        var (_, afterExpired, _) = await Pve.BeginRiftAsync(_realm, TestIds.Player, await CompanyAtAsync("r2:1", hollow));
        Assert.DoesNotContain((await Pve.DropsOfAsync(afterExpired))!, d => d.Item?.Id == "expired");
    }

}
