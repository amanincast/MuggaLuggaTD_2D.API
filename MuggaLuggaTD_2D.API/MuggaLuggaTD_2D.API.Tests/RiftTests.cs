using Enums;
using Items.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// Rifts from other realms, phase 1 (Invasions spec R1–R7). What a player should be able to rely on:
/// rifts come at random but fixed times, always with their full warning; a Great Rift opens away from
/// capitals and erupts if nobody seals it; a Lesser Rift only opens on an online player's land, never a
/// capital, and invades it if they do not close it, until they do; sealing pays once. A Great Rift opens only in tier III
/// land or higher, once a hero in the realm is level 15, and one player's Heart win seals it (long-road §4.4).
/// </summary>
public class RiftTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeSessionLog _log = new();
    private readonly FakeHubContext _hub = new();
    private DateTime _now = new(2026, 10, 10, 12, 0, 0, DateTimeKind.Utc);
    private readonly RealmPresence _presence = new();
    private Guid _realm;

    private readonly FakeGameContent _content = new()
    {
        DroppableItems = new[] { new ItemTemplate { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon } }
    };

    public RiftTests() => _presence.Clock = () => _now;

    public void Dispose() => _db.Dispose();

    private RiftService Rifts()
    {
        var clock = new FakeClock(_now);
        var letters = new LetterService(_db, _hub, NullLogger<LetterService>.Instance, clock);
        var warLog = new WarLogService(_db, _hub, NullLogger<WarLogService>.Instance, clock, letters);
        var items = new ItemLedgerService(_db, _log, NullLogger<ItemLedgerService>.Instance);
        var provisioning = new WorldProvisioningService(_db, NullLogger<WorldProvisioningService>.Instance);
        var scores = new SeasonScoreService(_db, new GoldService(_db, _log, NullLogger<GoldService>.Instance), provisioning, _hub, _log,
            NullLogger<SeasonScoreService>.Instance);
        return new RiftService(_db, _content, items, _log, NullLogger<RiftService>.Instance, _hub, _presence, warLog, letters, scores)
        {
            Clock = () => _now
        };
    }

    private const int Heart = RiftRules.HeartIndex;

    private async Task<double> PointsAsync(string user) =>
        (await _db.SeasonScores.AsNoTracking().FirstOrDefaultAsync(s => s.GameInstanceId == _realm && s.UserId == user))?.ClearingPoints ?? 0;

    /// <summary>
    /// A small map: a capital at the centre held by the player, their land in ring 2, the rival's in ring 3,
    /// and wild land in rings 1–4, tier III but for the ring 1. The season began a day ago, both players played today, and
    /// the player's best hero is <paramref name="heroLevel"/>.
    /// </summary>
    private async Task RealmAsync(long heroLevel = RiftRules.GreatHeroLevel)
    {
        var instance = await _db.AddInstanceAsync();
        instance.SeasonStartedAt = _now.AddDays(-1);
        instance.SeasonLengthDays = 30;
        _realm = instance.Id;

        var capital = TestWorld.OwnedBy(TestIds.Player, "r0");
        capital.IsCapital = true;
        await _db.AddWorldAsync(_realm, TestWorld.Blob(
            capital,
            TestWorld.Region("r1", 1, 0),
            TestWorld.Region("r2", 2, 0, LocationOwnership.Player, TestIds.Player),
            TestWorld.Region("r3", -2, 0, tier: 3),
            TestWorld.Region("r4", 0, -3, LocationOwnership.Player, TestIds.Rival, tier: 3),
            TestWorld.Region("r5", 0, 4, tier: 4)));

        foreach (var user in new[] { TestIds.Player, TestIds.Rival })
        {
            _db.Users.Add(new ApplicationUser { Id = user, UserName = user, DisplayName = user });
            _db.PlayerGameData.Add(new PlayerGameData
            {
                GameInstanceId = _realm, UserId = user, UpdatedAt = _now.AddHours(-1),
                GameData = SaveWith(user == TestIds.Player ? heroLevel : 1),
            });
        }
        await _db.SaveChangesAsync();
    }

    /// <summary>A save with a beginner and one hero of this level: the mark is the best hero's, not the roster's average.</summary>
    private static string SaveWith(long heroLevel) =>
        TestSave.ToJson(TestSave.Roster(TestSave.Character("beginner"), TestSave.Character("best", heroLevel)));

    private async Task<List<Rift>> RiftsAsync(RiftKind kind) =>
        await _db.Rifts.AsNoTracking().Where(r => r.GameInstanceId == _realm && r.Kind == kind).ToListAsync();

    private async Task<List<string>> WarLogKindsAsync() =>
        await _db.WarLog.AsNoTracking().Where(w => w.GameInstanceId == _realm).OrderBy(w => w.RecordedTicks).Select(w => w.Kind).ToListAsync();

    private async Task<List<Letter>> LettersToAsync(string user) =>
        await _db.Letters.AsNoTracking().Where(l => l.GameInstanceId == _realm && l.UserId == user).ToListAsync();

    // -----------------------------------------------------------------
    // The rules
    // -----------------------------------------------------------------

    [Fact]
    public void ARiftsTime_IsRandomButFixed_AndInItsKindsRange()
    {
        var start = _now.AddDays(-3);
        var times = Enumerable.Range(1, 40)
            .Select(n => RiftRules.DueToOpen(RiftKind.Lesser, "realm-a", n, start, _now, null) - _now)
            .ToList();

        Assert.All(times, gap => Assert.InRange(gap.TotalMinutes, RiftRules.LesserGapMinMinutes, RiftRules.LesserGapMaxMinutes - 1));
        Assert.True(times.Distinct().Count() > 10, "the gaps should vary");
        Assert.Equal(RiftRules.DueToOpen(RiftKind.Lesser, "realm-a", 7, start, _now, null),
            RiftRules.DueToOpen(RiftKind.Lesser, "REALM-A", 7, start, _now, null));
        Assert.NotEqual(RiftRules.DueToOpen(RiftKind.Great, "realm-a", 1, start, null, null),
            RiftRules.DueToOpen(RiftKind.Great, "realm-b", 1, start, null, null));
    }

    [Fact]
    public void GreatRifts_AverageFourADay_AndLesserRiftsSixToEight()
    {
        double Average(RiftKind kind) => Enumerable.Range(1, 2000)
            .Average(n => (RiftRules.DueToOpen(kind, "realm", n, _now, _now, null) - _now).TotalHours);

        Assert.InRange(24 / Average(RiftKind.Great), 3.5, 4.5);
        Assert.InRange(24 / Average(RiftKind.Lesser), 6, 8.5);
    }

    [Fact]
    public void AGreatRift_NeverOpensWhileTheLastCouldStillBeOpen()
    {
        for (int n = 1; n < 50; n++)
        {
            var closes = _now + RiftRules.GreatOpenFor;
            Assert.True(RiftRules.DueToOpen(RiftKind.Great, "realm", n, _now.AddDays(-1), _now, closes) >= closes);
        }
    }

    [Fact]
    public void AnOverdueRift_StillGetsItsWholeOmen()
    {
        var due = _now.AddHours(-5);
        Assert.Equal(_now + RiftRules.GreatOmenLead, RiftRules.OpensAt(RiftKind.Great, due, _now));
        Assert.Equal(_now + RiftRules.LesserOmenLead, RiftRules.OpensAt(RiftKind.Lesser, due, _now));

        var onTime = _now.AddHours(1);
        Assert.Equal(onTime, RiftRules.OpensAt(RiftKind.Great, onTime, _now));
    }

    [Fact]
    public void NoRift_InASeasonsFirstTwoHours_OrLastSix()
    {
        var start = _now;
        var end = _now.AddDays(7);
        Assert.False(RiftRules.InSeason(start.AddHours(1), start, end));
        Assert.True(RiftRules.InSeason(start.AddHours(3), start, end));
        Assert.False(RiftRules.InSeason(end.AddHours(-5), start, end));
        Assert.True(RiftRules.InSeason(end.AddHours(-7), start, end));
    }

    [Fact]
    public void AGreatRift_OpensOnlyInTierThreeLandAndUp_NeverInOrBesideACapital_WhateverItsRing()
    {
        var capital = TestWorld.OwnedBy("p", "r0");
        capital.IsCapital = true;
        var regions = new List<WorldRegionData>
        {
            capital,
            TestWorld.Region("beside", 1, 0, tier: 4),
            TestWorld.Region("soft", 2, 0, tier: 2),
            TestWorld.Region("ring3", -3, 0, tier: 3),
            TestWorld.Region("ring6", 6, 0, tier: 4),
        };

        var ids = RiftRules.GreatCandidates(regions).Select(c => c.Region.RegionId).ToList();
        Assert.Equal(new[] { "ring3", "ring6" }, ids.OrderBy(i => i));
        for (int n = 1; n < 30; n++)
            Assert.Contains(RiftRules.PickGreat(regions, "realm", n)!.RegionId, ids);

        // No hard land free: no Great Rift, rather than one in softer land.
        Assert.Null(RiftRules.PickGreat(regions.Take(3).ToList(), "realm", 1));
    }

    [Fact]
    public void AGreatRift_LeansTowardLandBesideAPlayer()
    {
        var regions = new List<WorldRegionData>
        {
            TestWorld.Region("near", 2, 0, tier: 3),
            TestWorld.OwnedBy("p", "held"),
            TestWorld.Region("far", -3, 0, tier: 3),
        };
        regions[1].Hex = new HexCoord(3, 0);

        var weights = RiftRules.GreatCandidates(regions).ToDictionary(c => c.Region.RegionId, c => c.Weight);
        Assert.Equal(RiftRules.BordersPlayerWeight, weights["near"]);
        Assert.Equal(1, weights["far"]);
    }

    [Fact]
    public void ALesserRift_OnlyOpensOnAnOnlinePlayersLand_NeverACapital_OneAtATime()
    {
        var capital = TestWorld.OwnedBy("online", "cap");
        capital.IsCapital = true;
        var regions = new List<WorldRegionData>
        {
            capital,
            TestWorld.OwnedBy("online", "a"),
            TestWorld.OwnedBy("asleep", "b"),
            TestWorld.OwnedBy("busy", "c"),
            TestWorld.Region("wild"),
        };

        var ids = RiftRules.LesserCandidates(regions, new[] { "online", "busy" }, new[] { "busy" })
            .Select(r => r.RegionId).ToList();
        Assert.Equal(new[] { "a" }, ids);
    }

    [Fact]
    public void ALesserRift_PicksThePlayerFirst_SoMoreLandDoesNotBringMoreRifts()
    {
        var regions = Enumerable.Range(0, 9).Select(i => TestWorld.OwnedBy("big", "b" + i))
            .Append(TestWorld.OwnedBy("small", "s0"))
            .ToList();

        int small = Enumerable.Range(1, 400).Count(n => RiftRules.PickLesser(regions, "realm", n)!.OwnerUserId == "small");
        Assert.InRange(small, 140, 260);
    }

    [Theory]
    [InlineData(0, ItemRarityTypes.Rare)]
    [InlineData(4, ItemRarityTypes.Rare)]
    [InlineData(5, ItemRarityTypes.Legendary)]
    [InlineData(10, ItemRarityTypes.Legendary)]
    public void AHeartsChest_IsRare_OrLegendaryFromEmpowerFive(int empower, ItemRarityTypes chest) =>
        Assert.Equal(chest, RiftRules.GreatChest(empower));

    [Fact]
    public void AGreatRiftsPlaces_OpenInOrder_AndALessersOneIsAlwaysOpen()
    {
        bool May(int index, params int[] won) => RiftRules.MayEnter(RiftKind.Great, index, won);
        Assert.True(May(0));
        Assert.False(May(1));
        Assert.False(May(2));
        Assert.True(May(1, 0));
        Assert.False(May(2, 0));
        Assert.False(May(2, 1));   // a Hollow won before 2.25.0 without its Breach
        Assert.True(May(2, 0, 1));
        Assert.True(May(0, 0, 1, 2));
        Assert.True(RiftRules.MayEnter(RiftKind.Lesser, 0, Array.Empty<int>()));
        Assert.Equal(new[] { 1, 2, 3, 3 }, new[] { Array.Empty<int>(), new[] { 0 }, new[] { 0, 1 }, new[] { 0, 1, 2 } }
            .Select(won => RiftRules.PlacesOpen(RiftKind.Great, won)));
    }

    // -----------------------------------------------------------------
    // A Great Rift's life
    // -----------------------------------------------------------------

    [Fact]
    public async Task AGreatRift_IsAnnounced_Opens_AndErupts_WithTheWarLogAndItsNeighboursTold()
    {
        await RealmAsync();

        await Rifts().AdvanceAsync(_realm);
        var rift = Assert.Single(await RiftsAsync(RiftKind.Great));
        Assert.Equal(RiftStage.Omen, rift.Stage);
        Assert.Equal(_now + RiftRules.GreatOmenLead, rift.OpensAt);
        Assert.NotEqual("r0", rift.RegionId);
        Assert.NotEqual("r1", rift.RegionId);

        // A second sweep in the same minute announces nothing more.
        await Rifts().AdvanceAsync(_realm);
        Assert.Single(await RiftsAsync(RiftKind.Great));

        _now = rift.OpensAt;
        await Rifts().AdvanceAsync(_realm);
        Assert.Equal(RiftStage.Open, (await RiftsAsync(RiftKind.Great)).Single().Stage);

        _now = rift.ClosesAt;
        await Rifts().AdvanceAsync(_realm);
        Assert.Equal(RiftStage.Erupted, (await RiftsAsync(RiftKind.Great)).Single(r => r.Id == rift.Id).Stage);

        // The first rift's own lines. The next Great Rift may be announced the moment this one ends (its gap is
        // rolled from the realm's random id), which is right, so only the first three are this rift's.
        var log = await WarLogKindsAsync();
        Assert.Equal(new[] { "RiftOmen", "RiftOpened", "RiftErupted" }, log.Where(k => k.StartsWith("Rift")).Take(3));
        Assert.Contains(_hub.Sent, s => s.Method == "RiftUpdated");
    }

    [Fact]
    public async Task AGreatRift_TellsThePlayersWhoseLandBordersIt()
    {
        await RealmAsync();
        await Rifts().AdvanceAsync(_realm);
        var rift = (await RiftsAsync(RiftKind.Great)).Single();

        var world = WorldRegionBlob.ReadAllRegions((await _db.ReadWorldAsync(_realm))!);
        var at = world.Single(r => r.RegionId == rift.RegionId).Hex;
        foreach (var user in new[] { TestIds.Player, TestIds.Rival })
        {
            bool borders = world.Any(r => r.OwnerUserId == user && HexCoord.Distance(r.Hex, at) <= 1);
            Assert.Equal(borders, (await LettersToAsync(user)).Any(l => l.Kind == nameof(LetterKind.RiftNear)));
        }
    }

    [Fact]
    public async Task OnlyOneGreatRift_IsLiveAtATime()
    {
        await RealmAsync();
        await Rifts().AdvanceAsync(_realm);

        // Long after the first was due to be followed, it is still open: no second.
        _now = _now.AddHours(1).AddMinutes(1);
        await Rifts().AdvanceAsync(_realm);
        Assert.Single(await RiftsAsync(RiftKind.Great));
    }

    [Fact]
    public async Task ARealmNobodyHasPlayedForADay_GetsNoRifts()
    {
        await RealmAsync();
        foreach (var save in _db.PlayerGameData) save.UpdatedAt = _now.AddDays(-2);
        await _db.SaveChangesAsync();

        await Rifts().AdvanceAsync(_realm);
        Assert.Empty(_db.Rifts);
    }

    [Fact]
    public async Task TheSeasonsFirstGreatRift_WaitsForAHeroOfFifteen_AndTheNextAsksNothing()
    {
        await RealmAsync(heroLevel: RiftRules.GreatHeroLevel - 1);
        await Rifts().AdvanceAsync(_realm);
        Assert.Empty(await RiftsAsync(RiftKind.Great));

        // Their next save has the hero there.
        _now = _now.AddMinutes(30);
        var save = await _db.PlayerGameData.SingleAsync(p => p.UserId == TestIds.Player);
        (save.GameData, save.UpdatedAt) = (SaveWith(RiftRules.GreatHeroLevel), _now);
        await _db.SaveChangesAsync();
        await Rifts().AdvanceAsync(_realm);
        var first = Assert.Single(await RiftsAsync(RiftKind.Great));
        Assert.Contains(_log.Lines, l => l.Message.Contains("Great Rifts may open") && l.Message.Contains(TestIds.Player));

        // Once one has opened this season the mark is not asked again, though that hero is gone.
        (save.GameData, save.UpdatedAt) = (SaveWith(1), _now);
        await _db.SaveChangesAsync();
        _now = first.ClosesAt.AddHours(12);
        foreach (var row in _db.PlayerGameData) row.UpdatedAt = _now;
        await _db.SaveChangesAsync();
        await Rifts().AdvanceAsync(_realm);
        Assert.Equal(2, (await RiftsAsync(RiftKind.Great)).Count);
    }

    [Fact]
    public async Task OneHeartWin_SealsTheRiftForTheRealm_WhichStaysOpenToFight_UntilItsTimeIsUp()
    {
        _now = DateTime.UtcNow;   // season points are paid by the real clock
        await RealmAsync();
        var (rift, _) = await Rifts().DebugOpenAsync(_realm, TestIds.Player, RiftKind.Great, "r3");

        // The Breach and the Hollow seal nothing and give no chest.
        Assert.Equal(new RiftWinResult(), await Rifts().RecordWinAsync(rift!.Id, TestIds.Player, 0));
        Assert.Equal(new RiftWinResult(), await Rifts().RecordWinAsync(rift.Id, TestIds.Player, 1, 10));

        Assert.Equal(new RiftWinResult(true, ItemRarityTypes.Rare), await Rifts().RecordWinAsync(rift.Id, TestIds.Player, Heart));
        var after = (await RiftsAsync(RiftKind.Great)).Single();
        Assert.Equal((RiftStage.Open, (DateTime?)_now, TestIds.Player), (after.Stage, after.SealedAt, after.SealedByUserId));

        // The rival still wins a chest of their own at it, and it stays the player's seal.
        _now = _now.AddHours(1);
        Assert.Equal(new RiftWinResult(false, ItemRarityTypes.Legendary), await Rifts().RecordWinAsync(rift.Id, TestIds.Rival, Heart, 5));
        Assert.Equal(TestIds.Player, (await RiftsAsync(RiftKind.Great)).Single().SealedByUserId);

        // 50 points for a Heart won, 50 more for the seal; a second win of either kind brings none.
        Assert.Equal(new RiftWinResult(), await Rifts().RecordWinAsync(rift.Id, TestIds.Player, Heart));
        Assert.Equal((100.0, 50.0), (await PointsAsync(TestIds.Player), await PointsAsync(TestIds.Rival)));
        Assert.Equal("Great:Rare:sealed", Assert.Single(await LettersToAsync(TestIds.Player), l => l.Kind == nameof(LetterKind.RiftSealed)).Detail);
        Assert.Equal("Great:Legendary:won", Assert.Single(await LettersToAsync(TestIds.Rival), l => l.Kind == nameof(LetterKind.RiftSealed)).Detail);

        // Its time runs out: it closes, told to the map, with no eruption and no second line in the war log.
        _hub.Sent.Clear();
        _now = after.ClosesAt;
        await Rifts().AdvanceAsync(_realm);
        var closed = (await RiftsAsync(RiftKind.Great)).Single(r => r.Id == rift.Id);
        Assert.Equal((RiftStage.Sealed, RiftEruption.None), (closed.Stage, closed.Eruption));
        Assert.Contains(_hub.Sent, s => s.Method == "RiftUpdated");
        var log = await WarLogKindsAsync();
        Assert.Single(log, k => k == "RiftSealed");
        Assert.DoesNotContain("RiftErupted", log);
    }

    [Fact]
    public async Task ALaterHarderHeartWin_RaisesAChestStillShut_ButNotAnOpenedOne()
    {
        _now = DateTime.UtcNow;   // season points are paid by the real clock
        await RealmAsync();
        var (rift, _) = await Rifts().DebugOpenAsync(_realm, TestIds.Player, RiftKind.Great, "r3");
        await Rifts().RecordWinAsync(rift!.Id, TestIds.Player, Heart);
        await Rifts().RecordWinAsync(rift.Id, TestIds.Rival, Heart);

        // The rival opens theirs while the rift still stands; the player wins again at 5 first.
        Assert.Equal(ItemRarityTypes.Rare, (await Rifts().OpenChestAsync(_realm, TestIds.Rival, rift.Id)).Chest!.Rarity);
        Assert.Equal(new RiftWinResult(), await Rifts().RecordWinAsync(rift.Id, TestIds.Rival, Heart, 5));
        Assert.Equal(new RiftWinResult(false, ItemRarityTypes.Legendary), await Rifts().RecordWinAsync(rift.Id, TestIds.Player, Heart, 5));
        Assert.Equal(100.0, await PointsAsync(TestIds.Player));
        Assert.Equal("Great:Legendary:sealed", Assert.Single(await LettersToAsync(TestIds.Player), l => l.Kind == nameof(LetterKind.RiftSealed)).Detail);

        // A plain win after it takes nothing back.
        await Rifts().RecordWinAsync(rift.Id, TestIds.Player, Heart);
        Assert.Equal(ItemRarityTypes.Legendary, (await Rifts().OpenChestAsync(_realm, TestIds.Player, rift.Id)).Chest!.Rarity);
    }

    [Fact]
    public async Task AHeartWonJustAfterClosing_StillGivesItsChest_ButSealsNothing()
    {
        _now = DateTime.UtcNow;   // season points are paid by the real clock
        await RealmAsync();
        var (rift, _) = await Rifts().DebugOpenAsync(_realm, TestIds.Player, RiftKind.Great, "r3");
        _now = rift!.ClosesAt;   // the sweep has not come by yet: the stage still says Open

        Assert.Equal(new RiftWinResult(false, ItemRarityTypes.Rare), await Rifts().RecordWinAsync(rift.Id, TestIds.Player, Heart));
        Assert.Null((await RiftsAsync(RiftKind.Great)).Single().SealedAt);
        Assert.Equal(50.0, await PointsAsync(TestIds.Player));
        Assert.Equal("Great:Rare:won", Assert.Single(await LettersToAsync(TestIds.Player), l => l.Kind == nameof(LetterKind.RiftSealed)).Detail);

        await Rifts().AdvanceAsync(_realm);
        Assert.Equal(RiftStage.Erupted, (await RiftsAsync(RiftKind.Great)).Single(r => r.Id == rift.Id).Stage);
    }

    /// <summary>On a real database: the losing save has to be rolled back whole, which the in-memory store does not do.</summary>
    [PostgresFact]
    public async Task TwoHeartsWonAtOnce_BothPay_AndOnlyOneSeals()
    {
        // Two requests: the rival's lands between the player's read of the rift and their write.
        await using var scratch = await ScratchPostgres.CreateAsync();
        var items = new ItemLedgerService(_db, _log, NullLogger<ItemLedgerService>.Instance);
        RiftService On(ApplicationDbContext db) => new(db, _content, items, _log, NullLogger<RiftService>.Instance, _hub, _presence,
            letters: new LetterService(db, _hub, NullLogger<LetterService>.Instance, new FakeClock(_now))) { Clock = () => _now };

        await using var first = scratch.Context();
        await using var second = scratch.Context();
        var realm = await first.AddInstanceAsync();
        foreach (var user in new[] { TestIds.Player, TestIds.Rival }) first.Users.Add(new ApplicationUser { Id = user, UserName = user });
        var rift = new Rift
        {
            GameInstanceId = realm.Id, SeasonNumber = 1, Kind = RiftKind.Great, EventNumber = 1, RegionId = "r3", Stage = RiftStage.Open,
            OmenAt = _now, OpensAt = _now, ClosesAt = _now.AddHours(4), BreachMax = 1, Breach = 1,
        };
        first.Rifts.Add(rift);
        await first.SaveChangesAsync();

        var slow = On(first);
        RiftWinResult? rivals = null;
        slow.Clock = () =>
        {
            rivals ??= On(second).RecordWinAsync(rift.Id, TestIds.Rival, Heart).GetAwaiter().GetResult();
            return _now;
        };
        var mine = await slow.RecordWinAsync(rift.Id, TestIds.Player, Heart);

        Assert.Equal(new RiftWinResult(true, ItemRarityTypes.Rare), rivals);
        Assert.Equal(new RiftWinResult(false, ItemRarityTypes.Rare), mine);
        await using var check = scratch.Context();
        Assert.Equal(TestIds.Rival, (await check.Rifts.SingleAsync()).SealedByUserId);
        var shares = await check.RiftContributions.ToListAsync();
        Assert.Equal(2, shares.Count);
        Assert.All(shares, s => Assert.Equal((1, (ItemRarityTypes?)ItemRarityTypes.Rare), (s.Wins, s.ChestRarity)));
        Assert.Equal(new[] { "Great:Rare:sealed", "Great:Rare:won" }, (await check.Letters.Where(l => l.Kind != nameof(LetterKind.RiftbornGate)).ToListAsync()).Select(l => l.Detail).OrderBy(d => d));
    }

    // -----------------------------------------------------------------
    // A Lesser Rift's life
    // -----------------------------------------------------------------

    [Fact]
    public async Task NoLesserRift_WhenNobodyIsOnline()
    {
        await RealmAsync();
        await Rifts().AdvanceAsync(_realm);
        Assert.Empty(await RiftsAsync(RiftKind.Lesser));
    }

    [Fact]
    public async Task ALesserRift_OpensOnTheOnlinePlayersOwnLand_AndTellsThem()
    {
        await RealmAsync();
        _presence.Joined("c1", _realm, TestIds.Player);

        await Rifts().AdvanceAsync(_realm);
        var rift = Assert.Single(await RiftsAsync(RiftKind.Lesser));
        Assert.Equal("r2", rift.RegionId);
        Assert.Equal(TestIds.Player, rift.TargetUserId);
        Assert.Equal(_now + RiftRules.LesserOmenLead, rift.OpensAt);
        Assert.Contains(await LettersToAsync(TestIds.Player), l => l.Kind == nameof(LetterKind.RiftOmen));

        // A Lesser Rift's omen is the player's news, not the realm's.
        Assert.DoesNotContain(await _db.WarLog.AsNoTracking().ToListAsync(), w => w.Kind == "RiftOmen" && w.Detail == "Lesser");
    }

    /// <summary>The player as a newcomer of the long road: a row of their own, arrived <paramref name="arrivedAgo"/> ago.</summary>
    private async Task NewcomerAsync(TimeSpan arrivedAgo, bool keepsAll = false, int chaptersBefore = 0, string road = "")
    {
        _db.FirstStepsProgress.Add(new FirstStepsProgress
        {
            GameInstanceId = _realm, UserId = TestIds.Player, KeepsAll = keepsAll, ChaptersBefore = chaptersBefore, Road = road,
        });
        _db.SeasonScores.Add(new SeasonScore { GameInstanceId = _realm, UserId = TestIds.Player, SeasonNumber = 1, JoinedAt = _now - arrivedAgo });
        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task ANewcomer_IsSparedLesserRifts_ForTheirFirstWeek()
    {
        await RealmAsync();
        await NewcomerAsync(TimeSpan.FromDays(2));
        _presence.Joined("c1", _realm, TestIds.Player);

        await Rifts().AdvanceAsync(_realm);
        Assert.Empty(await RiftsAsync(RiftKind.Lesser));
    }

    [Theory]
    [InlineData(8, false, 0, "")]                // a week has gone by
    [InlineData(2, true, 0, "")]                 // played before the road: nothing they had is taken away
    [InlineData(2, false, 5, "")]                // chapter V finished in an earlier season
    [InlineData(2, false, 0, RoadRules.Marches)] // chapter V done this season
    public async Task ANewcomer_IsNoLongerSpared_OnceAnyWayOutHolds(int arrivedDaysAgo, bool keepsAll, int chaptersBefore, string road)
    {
        await RealmAsync();
        await NewcomerAsync(TimeSpan.FromDays(arrivedDaysAgo), keepsAll, chaptersBefore, road);
        _presence.Joined("c1", _realm, TestIds.Player);

        await Rifts().AdvanceAsync(_realm);
        Assert.Equal(TestIds.Player, Assert.Single(await RiftsAsync(RiftKind.Lesser)).TargetUserId);
    }

    [Fact]
    public async Task ANewSeason_DoesNotSpareAnyoneAgain_TheWeekCountsFromTheirFirstArrival()
    {
        await RealmAsync();
        await NewcomerAsync(TimeSpan.FromDays(2));
        // A score from an earlier season: they first came long ago.
        _db.SeasonScores.Add(new SeasonScore { GameInstanceId = _realm, UserId = TestIds.Player, SeasonNumber = 0, JoinedAt = _now.AddDays(-40) });
        await _db.SaveChangesAsync();
        _presence.Joined("c1", _realm, TestIds.Player);

        await Rifts().AdvanceAsync(_realm);
        Assert.Single(await RiftsAsync(RiftKind.Lesser));
    }

    [Fact]
    public void SparingANewcomer_EndsAtFourRegions_AndNeedsAKnownArrival()
    {
        var now = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
        Assert.True(RiftRules.SparesNewcomer(false, 0, false, 3, now.AddDays(-6.9), now));
        Assert.False(RiftRules.SparesNewcomer(false, 0, false, RiftRules.SparedBelowRegions, now.AddDays(-1), now));
        Assert.False(RiftRules.SparesNewcomer(false, 0, false, 1, null, now));
        Assert.False(RiftRules.SparesNewcomer(false, 0, false, 1, now - RiftRules.SparedFor, now));
    }

    [Fact]
    public void ASparedPlayer_IsNeverACandidate()
    {
        var regions = new List<WorldRegionData> { TestWorld.OwnedBy("new", "a"), TestWorld.OwnedBy("old", "b") };
        var ids = RiftRules.LesserCandidates(regions, new[] { "new", "old" }, Array.Empty<string>(), new HashSet<string> { "new" })
            .Select(r => r.RegionId).ToList();
        Assert.Equal(new[] { "b" }, ids);
    }

    [Fact]
    public async Task APlayerWhoLeftHalfAnHourAgo_IsNoLongerOnline()
    {
        await RealmAsync();
        _presence.Joined("c1", _realm, TestIds.Player);
        _presence.Left("c1");
        _now = _now.AddMinutes(31);

        await Rifts().AdvanceAsync(_realm);
        Assert.Empty(await RiftsAsync(RiftKind.Lesser));
    }

    [Fact]
    public async Task AnUnclosedLesserRift_InvadesTheRegion_UntilItIsSealed()
    {
        await RealmAsync();
        _presence.Joined("c1", _realm, TestIds.Player);
        await Rifts().AdvanceAsync(_realm);
        var rift = (await RiftsAsync(RiftKind.Lesser)).Single();

        _now = rift.ClosesAt;
        await Rifts().AdvanceAsync(_realm);
        var invaded = (await RiftsAsync(RiftKind.Lesser)).Single(r => r.Id == rift.Id);
        Assert.Equal(RiftStage.Invaded, invaded.Stage);
        Assert.Equal(rift.ClosesAt, invaded.InvadedAt);
        Assert.Contains(await LettersToAsync(TestIds.Player), l => l.Kind == nameof(LetterKind.RegionInvaded));
        Assert.Contains("RegionInvaded", await WarLogKindsAsync());

        // Days later it is still invaded (Q6: only closing it ends it), and no second rift opens for them.
        _now = _now.AddDays(2);
        await Rifts().AdvanceAsync(_realm);
        Assert.Equal(RiftStage.Invaded, (await RiftsAsync(RiftKind.Lesser)).Single(r => r.Id == rift.Id).Stage);
        Assert.Single(await RiftsAsync(RiftKind.Lesser), r => r.TargetUserId == TestIds.Player);

        // And closing it, even now, pays the full chest (Mike 2026-10-10).
        Assert.Equal(new RiftWinResult(true, RiftRules.LesserChest), await Rifts().RecordWinAsync(rift.Id, TestIds.Player, 0));
        var mine = await _db.RiftContributions.AsNoTracking().SingleAsync(c => c.RiftId == rift.Id);
        Assert.Equal(RiftRules.LesserChest, mine.ChestRarity);
        Assert.Equal(RiftStage.Sealed, (await RiftsAsync(RiftKind.Lesser)).Single(r => r.Id == rift.Id).Stage);
    }

    [Fact]
    public async Task ARiftChest_OpensOnce_AndItsLetterStopsWaving()
    {
        await RealmAsync();
        var (rift, _) = await Rifts().DebugOpenAsync(_realm, TestIds.Player, RiftKind.Lesser, null);
        await Rifts().RecordWinAsync(rift!.Id, TestIds.Player, 0);

        var letters = new LetterService(_db, _hub, NullLogger<LetterService>.Instance, new FakeClock(_now));
        var sealedLetter = (await LettersToAsync(TestIds.Player)).Single(l => l.Kind == nameof(LetterKind.RiftSealed));
        Assert.Contains(sealedLetter.Id, await letters.FlagsAsync(_realm, TestIds.Player, new[] { sealedLetter }));

        var (error, chest) = await Rifts().OpenChestAsync(_realm, TestIds.Player, rift.Id);
        Assert.Equal(RiftChestError.None, error);
        Assert.Equal(ItemRarityTypes.Magic, chest!.Rarity);
        Assert.NotEmpty(chest.Items);

        // The letter now names the pieces, so the inbox can open them in full.
        var after = (await LettersToAsync(TestIds.Player)).Single(l => l.Kind == nameof(LetterKind.RiftSealed));
        Assert.Equal(chest.Items.Select(i => i.Id), LetterService.SplitIds(after.ItemIds));

        Assert.Equal(RiftChestError.AlreadyOpened, (await Rifts().OpenChestAsync(_realm, TestIds.Player, rift.Id)).Error);
        Assert.Equal(RiftChestError.NoChest, (await Rifts().OpenChestAsync(_realm, TestIds.Rival, rift.Id)).Error);
        Assert.Empty(await letters.FlagsAsync(_realm, TestIds.Player, new[] { sealedLetter }));
    }

    [Fact]
    public async Task TheView_ShowsLiveRifts_AndMyPart()
    {
        await RealmAsync();
        var (great, _) = await Rifts().DebugOpenAsync(_realm, TestIds.Player, RiftKind.Great, null);
        await Rifts().DebugSetPlacesWonAsync(great!, TestIds.Rival, 2);
        await Rifts().RecordWinAsync(great!.Id, TestIds.Rival, Heart);

        var shown = Assert.Single((await Rifts().ViewAsync(_realm, TestIds.Rival)).Live, v => v.Id == great.Id);
        Assert.Equal((3, (ItemRarityTypes?)ItemRarityTypes.Rare, TestIds.Rival), (shown.Places, shown.MyChest, shown.SealedByName));

        // To the player it is sealed too, with no chest of theirs, and only its Breach open to them.
        var theirs = Assert.Single((await Rifts().ViewAsync(_realm, TestIds.Player)).Live, v => v.Id == great.Id);
        Assert.Equal((1, (ItemRarityTypes?)null, TestIds.Rival), (theirs.Places, theirs.MyChest, theirs.SealedByName));
    }

    [Fact]
    public async Task ThePlacesWon_AreThisSeasonsGreatRifts_InTierThreeLandAndUp()
    {
        await RealmAsync();
        Rift Add(string region, int number, int season = 1, RiftKind kind = RiftKind.Great)
        {
            var rift = new Rift
            {
                GameInstanceId = _realm, SeasonNumber = season, Kind = kind, EventNumber = number, RegionId = region,
                Stage = RiftStage.Erupted, OmenAt = _now, OpensAt = _now, ClosesAt = _now,
            };
            _db.Rifts.Add(rift);
            return rift;
        }
        var (hard, soft, old, lesser) = (Add("r3", 1), Add("r2", 2), Add("r5", 1, season: 0), Add("r4", 1, kind: RiftKind.Lesser));
        foreach (var (rift, index) in new[] { (hard, 0), (soft, 1), (old, 2), (lesser, 2) })
            _db.PlayerSiteClears.Add(new PlayerSiteClear
            {
                GameInstanceId = _realm, UserId = TestIds.Player, SiteId = RiftRules.SiteId(rift.Id.ToString(), index), LastClearedAt = _now,
            });
        await _db.SaveChangesAsync();
        var regions = WorldRegionBlob.ReadAllRegions((await _db.ReadWorldAsync(_realm))!);

        Task<HashSet<int>> Won(string user, Guid? at = null) => RiftService.GreatPlacesWonAsync(_db, _realm, 1, user, regions, at);
        Assert.Equal(new[] { 0 }, (await Won(TestIds.Player)).OrderBy(i => i));
        Assert.Equal(new[] { 0, 1 }, (await Won(TestIds.Player, soft.Id)).OrderBy(i => i));   // going on at the soft rift itself
        Assert.Empty(await Won(TestIds.Rival));
    }

    [Fact]
    public async Task ANewSeason_TakesTheRiftsWithTheOldMap()
    {
        await RealmAsync();
        var (rift, _) = await Rifts().DebugOpenAsync(_realm, TestIds.Player, RiftKind.Great, null);
        await Rifts().RecordWinAsync(rift!.Id, TestIds.Player, Heart);

        await RiftService.ResetRealmAsync(_db, _realm);
        await _db.SaveChangesAsync();
        Assert.Empty(_db.Rifts);
        Assert.Empty(_db.RiftContributions);
    }
}
