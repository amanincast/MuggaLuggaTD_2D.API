using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// Halls in a bases realm (B9a, docs/design/bases.md §5.2-5.3, Unity repo): the storehouse, the barracks and the study. What is
/// pinned: one of each per region, gated and capped by the Keep, worth nothing until up, carried on the map as stamps; the study
/// teaches a subject that does something (workers' output, building cost) and re-teaches for half; the storehouse cheapens
/// mending; the barracks make room for heroes, and stay up while those heroes need it.
/// </summary>
public class HallsTests : IDisposable
{
    private const string Player = TestIds.Player;

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeHubContext _hub = new();
    private readonly FakeSessionLog _log = new();
    private readonly FakeGameContent _content = new();
    private DateTime _now = DateTime.UtcNow;
    private Guid _realm;
    private List<GridCell> _open = new();

    public void Dispose() => _db.Dispose();

    private MaterialWalletService Wallet => new(_db, _log, NullLogger<MaterialWalletService>.Instance);
    private GoldService Gold => new(_db, _log, NullLogger<GoldService>.Instance);
    private HiringService Hiring => new(_db, Wallet, Gold, _log) { Clock = () => _now };
    private TavernService Tavern => new(_db, _content, Wallet, Gold, _log, NullLogger<TavernService>.Instance) { Clock = () => _now };
    private RegionBuildService Builds => new(_db, Wallet, _hub, _log, Hiring, Gold, tavern: Tavern) { Clock = () => _now };

    private static WorldRegionData Land(int keep = 3)
    {
        var region = TestWorld.OwnedBy(Player, "r1", tier: 1);
        region.RuleSet = WorldRuleSets.Bases;
        region.Entrenchment = keep;
        return region;
    }

    private async Task RealmAsync(WorldRegionData region)
    {
        _realm = (await _db.AddInstanceAsync("owner-" + Guid.NewGuid().ToString("N"), "Owner")).Id;
        await _db.AddWorldAsync(_realm, TestWorld.Blob(region));
        var grid = BuildGrid.For(region, hex => hex.Equals(region.Hex));
        _open = (from y in Enumerable.Range(0, BuildGrid.Height / 4)
                 from x in Enumerable.Range(0, BuildGrid.Width / 4)
                 where grid.GroundAt(x * 4, y * 4) == BuildGround.Open
                 select new GridCell(x * 4, y * 4)).ToList();
        await Wallet.GrantAsync(_realm, Player, new[] { ResourceNodeRules.Timber, ResourceNodeRules.Stone, ResourceNodeRules.Ore, ResourceNodeRules.Hides }
            .Select(g => new MaterialGrant { MaterialName = g, Quantity = 5000 }).ToList(), "test");
    }

    private PlacePiece At(BuildKind kind, int spot, StudySubject subject = StudySubject.None) => new(kind, _open[spot].X, _open[spot].Y, Subject: subject);

    private async Task<RegionBaseResponse> PlaceAsync(params PlacePiece[] pieces)
    {
        var outcome = await Builds.PlaceAsync(_realm, Player, "r1", pieces);
        Assert.True(outcome.Succeeded, outcome.Message);
        return outcome.Response!;
    }

    private async Task<WorldRegionData> RegionAsync() => TestWorld.ReadRegion(await _db.ReadWorldAsync(_realm), "r1");
    private async Task<int> StockAsync(string good) =>
        (await Wallet.ReadAsync(_realm, Player)).Where(m => m.MaterialName == good).Sum(m => m.Quantity);

    // ------------------------------------------------ the rules

    [Fact]
    public void AHall_IsNothingUntilItIsUp_ThenRisesSlowerThanAWall()
    {
        var from = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var hall = new HallStamp { Kind = BuildKind.Study, Level = 1, LevelFromUtcTicks = (from + HallRules.PutUp).Ticks };
        Assert.Equal(0, HallRules.LevelAt(hall, from));
        Assert.Equal(1, HallRules.LevelAt(hall, from + HallRules.PutUp));
        Assert.Equal(TimeSpan.FromMinutes(30), BuildingRules.TimeToRaise(BuildKind.Study, 2));
        Assert.Equal(TimeSpan.FromHours(8), BuildingRules.TimeToRaise(BuildKind.Barracks, 5));
        Assert.Equal(TimeSpan.FromHours(1), BuildingRules.TimeToRaise(BuildKind.Palisade, 3));
        Assert.All(BuildingRules.All.Where(i => i.IsHall), i => Assert.False(i.Fights));
    }

    [Fact]
    public void AStudyTeaches_WhatDoesSomethingYet()
    {
        // All but strength, which comes with B9c.
        Assert.Equal(Enum.GetValues<StudySubject>().Except(new[] { StudySubject.None, StudySubject.Strength }), HallRules.Taught.OrderBy(s => s));
        Assert.Equal(15, HallRules.Percent(StudySubject.WorkersOutput, 5));
        Assert.Equal(10, HallRules.Percent(StudySubject.BuildingCost, 5));
        Assert.Equal(0, HallRules.FocusOf(StudySubject.WorkersOutput, 3));
        Assert.Equal(3, HallRules.FocusOf(StudySubject.ClassDamage, 3));
    }

    [Fact]
    public void OnlyTheBestStudyCounts_OnLandHeldAndNotOverrun()
    {
        var at = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        WorldRegionData With(string id, int level, bool held = true)
        {
            var r = held ? TestWorld.OwnedBy(Player, id) : TestWorld.OwnedBy("someone-else", id);
            r.Halls = new List<HallStamp> { new() { Kind = BuildKind.Study, Subject = StudySubject.WorkersOutput, Level = level, LevelFromUtcTicks = at.AddDays(-1).Ticks } };
            return r;
        }
        var regions = new[] { With("a", 2), With("b", 4), With("c", 5, held: false) };
        Assert.Equal(4, HallRules.StudyLevel(Player, regions, StudySubject.WorkersOutput, at));
        Assert.Equal(1.12, HallRules.OutputFactor(Player, regions, at), 6);
        Assert.Equal(0, HallRules.CostDiscount(Player, regions, at));
        // A broken study teaches nothing until mended.
        regions[1].Halls![0].BrokenAtUtcTicks = at.AddHours(-1).Ticks;
        Assert.Equal(2, HallRules.StudyLevel(Player, regions, StudySubject.WorkersOutput, at));
    }

    [Fact]
    public void TheBarracks_MakeRoom_TheBestFiveCounting_AndAboveTheOldCap()
    {
        var at = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var regions = Enumerable.Range(0, 7).Select(i =>
        {
            var r = TestWorld.OwnedBy(Player, "b" + i);
            r.Halls = new List<HallStamp> { new() { Kind = BuildKind.Barracks, Level = 5, LevelFromUtcTicks = at.AddDays(-1).Ticks, BrokenAtUtcTicks = i == 0 ? at.Ticks : 0 } };
            return r;
        }).ToList();
        // Five count, at most IV each, broken or not.
        Assert.Equal(20, HallRules.BarracksRoom(Player, regions, at));
        Assert.Equal(RosterCapRules.AbsoluteCap + 20, RosterCapRules.CapFor(99, RosterCapRules.MaximumPurchasedSlots, 20));
        Assert.Equal(RosterCapRules.CapFor(1, 0) + 3, RosterCapRules.CapFor(1, 0, 3));
    }

    [Fact]
    public void AHallNotUpYet_IsGoingUp_AsNoWallEverIs()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);
        var going = new BuiltPiece { Kind = BuildKind.Storehouse, Level = 1, LevelFromUtcTicks = now.AddMinutes(5).Ticks };
        var up = new BuiltPiece { Kind = BuildKind.Storehouse, Level = 1, LevelFromUtcTicks = now.AddMinutes(-5).Ticks };
        var wall = new BuiltPiece { Kind = BuildKind.Palisade, Level = 1, LevelFromUtcTicks = now.AddMinutes(5).Ticks };
        Assert.True(BuildingRules.IsGoingUp(going, now));
        Assert.False(BuildingRules.IsGoingUp(up, now));
        Assert.False(BuildingRules.IsGoingUp(wall, now));
    }

    [Fact]
    public void AStudy_NeverRaisesGlimmer_HoweverSmallEachPayIs()
    {
        // The same hours with and without a study of +15%, paid a good at a time.
        const double lifted = 1.15;
        int plain = Enumerable.Range(0, 40000).Sum(i => GlimmerRules.Mined(i, i + 1));
        int studied = Enumerable.Range(0, (int)(40000 * lifted)).Sum(i => GlimmerRules.Mined(i, i + 1, lifted));
        Assert.Equal(1000, plain);
        Assert.InRange(studied, plain - 1, plain + 1);
    }

    [Fact]
    public async Task TheWorkersStudy_RaisesWhatTheyArePaid_FromWhenItIsUp()
    {
        var plainLand = Land();
        await RealmAsync(plainLand);
        var from = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);
        var id = Guid.NewGuid();
        string siteId = TestWorld.SitesIn(plainLand).First().SiteId;
        // One realm, one worker, the same 48 hours each time: every hour's luck and raid is the same, only the study differs.
        async Task<int> PaidAsync(DateTime? up)
        {
            _db.HiredWorkers.RemoveRange(_db.HiredWorkers);
            await _db.SaveChangesAsync();
            _db.ChangeTracker.Clear();
            _db.HiredWorkers.Add(new HiredWorker
            {
                Id = id, GameInstanceId = _realm, UserId = Player, Name = "Digger", Trade = ResourceTrade.Miner, Tier = WorkerTier.Skilled,
                SiteId = siteId, AssignedAt = from, RatePerHour = 100, LastSettledAt = from,
            });
            await _db.SaveChangesAsync();
            var land = Land();
            if (up is { } at) land.Halls = new List<HallStamp>
            {
                new() { Kind = BuildKind.Study, Subject = StudySubject.WorkersOutput, Level = 5, LevelFromUtcTicks = at.Ticks }
            };
            await Hiring.SettleAllAsync(_realm, new[] { land }, from.AddHours(48), Player);
            return _db.HiredWorkers.Single().LifetimeOutput;
        }
        int plain = await PaidAsync(null), studied = await PaidAsync(from.AddDays(-1)), late = await PaidAsync(from.AddHours(24));
        Assert.True(plain > 0);
        Assert.InRange(studied, (int)(plain * 1.15) - 1, (int)(plain * 1.15) + 1);
        // Up half way: level IV's +12% stood before it, as a study being raised works on at the level it had.
        Assert.InRange(late, (int)(plain * 1.12), studied - 1);
    }

    // ------------------------------------------------ building them

    [Fact]
    public async Task AHall_GoesUp_AndTheMapCarriesItsStamp()
    {
        await RealmAsync(Land());
        var response = await PlaceAsync(At(BuildKind.Storehouse, 0));
        var stamp = Assert.Single(response.Halls!);
        Assert.Equal(BuildKind.Storehouse, stamp.Kind);
        Assert.Equal((_now + HallRules.PutUp).Ticks, stamp.LevelFromUtcTicks);

        var region = await RegionAsync();
        Assert.Equal(BuildKind.Storehouse, Assert.Single(region.Halls!).Kind);
        Assert.Equal(0, HallRules.StorehouseSaving(region, _now));
        Assert.Equal(0.10, HallRules.StorehouseSaving(region, _now + HallRules.PutUp), 6);
    }

    [Fact]
    public async Task OneOfEachHall_ARegion_AndTheKeepGatesThem()
    {
        await RealmAsync(Land(keep: 2));
        await PlaceAsync(At(BuildKind.Storehouse, 0));
        var second = await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Storehouse, 3) });
        Assert.False(second.Succeeded);
        Assert.Contains("one storehouse", second.Message);

        var study = await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Study, 6, StudySubject.WorkersOutput) });
        Assert.False(study.Succeeded, "a study wants a Keep of III");
    }

    [Fact]
    public async Task AHall_RisesNoHigherThanTheKeep()
    {
        await RealmAsync(Land(keep: 2));
        var response = await PlaceAsync(At(BuildKind.Barracks, 0));
        int id = response.Pieces.Single().Id;
        _now += HallRules.PutUp - TimeSpan.FromSeconds(1);
        Assert.False((await Builds.RaiseAsync(_realm, Player, "r1", id)).Succeeded, "it is not up yet");
        _now += TimeSpan.FromSeconds(1);
        var raised = await Builds.RaiseAsync(_realm, Player, "r1", id);
        Assert.True(raised.Succeeded, raised.Message);
        _now += HallRules.TimeToRaise(2);
        Assert.False((await Builds.RaiseAsync(_realm, Player, "r1", id)).Succeeded, "a hall stands no higher than the Keep");
    }

    [Fact]
    public async Task AStudy_MustBeGivenASubject_AndReteachesForHalf()
    {
        await RealmAsync(Land());
        var none = await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Study, 0) });
        Assert.False(none.Succeeded);
        var later = await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Study, 0, StudySubject.Strength) });
        Assert.False(later.Succeeded, "strength comes with B9c");
        var ofNothing = await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Study, 0, StudySubject.ClassDamage) });
        Assert.False(ofNothing.Succeeded, "a class has to be chosen");

        var placed = await PlaceAsync(At(BuildKind.Study, 0, StudySubject.WorkersOutput));
        int id = placed.Pieces.Single().Id;
        Assert.False((await Builds.TeachAsync(_realm, Player, "r1", id, StudySubject.BuildingCost, 0)).Succeeded, "it is still going up");

        _now += HallRules.PutUp + TimeSpan.FromSeconds(1);
        int stone = await StockAsync(ResourceNodeRules.Stone);
        var taught = await Builds.TeachAsync(_realm, Player, "r1", id, StudySubject.BuildingCost, 0);
        Assert.True(taught.Succeeded, taught.Message);
        Assert.Equal(30, stone - await StockAsync(ResourceNodeRules.Stone));
        Assert.Equal(StudySubject.BuildingCost, Assert.Single((await RegionAsync()).Halls!).Subject);
        Assert.False((await Builds.TeachAsync(_realm, Player, "r1", id, StudySubject.BuildingCost, 0)).Succeeded);
    }

    [Fact]
    public async Task TheCostStudy_CheapensBuilding_AndTheStorehouseMending()
    {
        await RealmAsync(Land());
        await PlaceAsync(At(BuildKind.Study, 0, StudySubject.BuildingCost), At(BuildKind.Storehouse, 3));
        _now += HallRules.PutUp + TimeSpan.FromSeconds(1);

        var land = await RegionAsync();
        Assert.Equal(0.02, HallRules.CostDiscount(Player, new[] { land }, _now), 6);
        Assert.Equal(0.12, HallRules.MendDiscount(Player, new[] { land }, land, _now), 6);

        // A palisade's 100 timber... less 2%, rounded up.
        var price = BuildingRules.PriceOf(BuildKind.Palisade);
        int timber = await StockAsync(ResourceNodeRules.Timber);
        await PlaceAsync(At(BuildKind.Palisade, 6));
        Assert.Equal((int)Math.Ceiling(price[ResourceNodeRules.Timber] * 0.98), timber - await StockAsync(ResourceNodeRules.Timber));
    }

    [Fact]
    public async Task TheKeep_CountsAsBuilding_ForTheCostStudy()
    {
        await RealmAsync(Land());
        await PlaceAsync(At(BuildKind.Study, 0, StudySubject.BuildingCost));
        _now += HallRules.PutUp + TimeSpan.FromSeconds(1);
        var seasons = new SeasonScoreService(_db, Gold, new WorldProvisioningService(_db, NullLogger<WorldProvisioningService>.Instance), _hub, _log,
            NullLogger<SeasonScoreService>.Instance);
        var fortify = new FortifyService(_db, Wallet, seasons,
            new WarLogService(_db, _hub, NullLogger<WarLogService>.Instance, new FakeClock()), _hub, _log, Hiring) { Clock = () => _now };
        int stone = await StockAsync(ResourceNodeRules.Stone);
        var begun = await fortify.BeginAsync(_realm, Player, "r1");
        Assert.True(begun.Succeeded, begun.Message);
        int full = FortifyRules.CostFor(4, 1).Single(b => b.Good == ResourceNodeRules.Stone).Quantity;
        Assert.Equal((int)Math.Ceiling(full * 0.98), stone - await StockAsync(ResourceNodeRules.Stone));
    }

    [Fact]
    public async Task TheBarracks_RaiseTheRosterCap_AndStayWhileTheirHeroesNeedThem()
    {
        await RealmAsync(Land());
        var placed = await PlaceAsync(At(BuildKind.Barracks, 0));
        int id = placed.Pieces.Single().Id;
        var before = await Tavern.RosterStandingAsync(_realm, Player);
        Assert.Equal(0, before.FromBarracks);

        _now += HallRules.PutUp + TimeSpan.FromSeconds(1);
        var after = await Tavern.RosterStandingAsync(_realm, Player);
        Assert.Equal(1, after.FromBarracks);
        Assert.Equal(before.Cap + 1, after.Cap);

        // A full roster needs the barracks' room: it can't come down.
        var heroes = new JsonArray(Enumerable.Range(0, after.Cap).Select(i => (JsonNode)new JsonObject { ["Id"] = "h" + i }).ToArray());
        await _db.AddPlayerSaveAsync(_realm, Player, new JsonObject { ["Characters"] = heroes }.ToJsonString());
        var refused = await Builds.TakeDownAsync(_realm, Player, "r1", new[] { id });
        Assert.False(refused.Succeeded);
        Assert.Contains("need its room", refused.Message);
    }

    [Fact]
    public async Task AHireNotSavedYet_StillNeedsTheBarracks_AndOneGivingNoRoomComesDown()
    {
        await RealmAsync(Land());
        var placed = await PlaceAsync(At(BuildKind.Barracks, 0));
        int id = placed.Pieces.Single().Id;
        int cap = (await Tavern.RosterStandingAsync(_realm, Player)).Cap + 1;
        // The records say the roster is full; the save the client wrote says it is nearly empty.
        _db.HiredCharacters.AddRange(Enumerable.Range(0, cap).Select(i => new HiredCharacter { GameInstanceId = _realm, UserId = Player, CharacterId = "h" + i, Name = "H" + i }));
        await _db.AddPlayerSaveAsync(_realm, Player, "{\"Characters\":[{\"Id\":\"h0\"}]}");

        var up = _now;
        _now += HallRules.PutUp + TimeSpan.FromSeconds(1);
        Assert.Contains("need its room", (await Builds.TakeDownAsync(_realm, Player, "r1", new[] { id })).Message);

        // Still going up, it makes no room: over the limit or not, it may come down again.
        _now = up;
        var down = await Builds.TakeDownAsync(_realm, Player, "r1", new[] { id });
        Assert.True(down.Succeeded, down.Message);
    }

    [Fact]
    public void ABaseBuiltBeforeHalls_IsWrittenAsTheNewVersion()
    {
        var old = RegionBuildDocument.Read("{\"Version\":2,\"NextId\":4,\"Pieces\":[]}");
        Assert.Equal(2, old.Version);
        Assert.Equal(3, RegionBuildDocument.Read(old.Write()).Version);
    }

    [Fact]
    public async Task LandLost_PaysTheHoursBefore_ByItsStudy_WhichNobodyInherits()
    {
        // The study stands in r1; the worker digs in r2, which is the player's throughout.
        const string rival = "rival";
        var from = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc);
        var seat = TestWorld.OwnedBy(Player, "r1", tier: 1);
        seat.RuleSet = WorldRuleSets.Bases;
        seat.Halls = new List<HallStamp> { new() { Kind = BuildKind.Study, Subject = StudySubject.WorkersOutput, Level = 5, LevelFromUtcTicks = from.AddDays(-1).Ticks } };
        var mine = TestWorld.OwnedBy(Player, "r2", tier: 1);
        mine.RuleSet = WorldRuleSets.Bases;
        _realm = (await _db.AddInstanceAsync("owner-hands", "Owner")).Id;
        var blob = TestWorld.Blob(seat, mine);
        WorldRegionBlob.SetHalls(WorldRegionBlob.FindRegion(blob, "r1")!, seat.Halls);   // as an order writes them
        await _db.AddWorldAsync(_realm, blob);
        var land = new[] { seat, mine };

        async Task<int> PaidAsync(Func<Task> before, IReadOnlyList<WorldRegionData> map)
        {
            _db.ChangeTracker.Clear();
            _db.HiredWorkers.RemoveRange(_db.HiredWorkers);
            await _db.SaveChangesAsync();
            await before();
            _db.ChangeTracker.Clear();
            _db.HiredWorkers.Add(new HiredWorker
            {
                Id = Guid.Parse("11111111-1111-1111-1111-111111111111"), GameInstanceId = _realm, UserId = Player, Name = "Digger", Trade = ResourceTrade.Miner,
                Tier = WorkerTier.Skilled, SiteId = TestWorld.SitesIn(mine).First().SiteId, AssignedAt = from, RatePerHour = 100, LastSettledAt = from,
            });
            await _db.SaveChangesAsync();
            await Hiring.SettleAllAsync(_realm, map, from.AddHours(24));
            return _db.HiredWorkers.Single().LifetimeOutput;
        }
        int asItWas = await PaidAsync(() => Task.CompletedTask, land);
        var taken = TestWorld.OwnedBy(rival, "r1", tier: 1);
        taken.RuleSet = WorldRuleSets.Bases;
        int afterwards = await PaidAsync(() => RealmLock.RunAsync(_db, _realm, async realm =>
        {
            var world = await realm.LoadMapAsync();
            WorldRegionBlob.FindRegion(world!, "r1")!["OwnerUserId"] = rival;
            await realm.SaveMapAsync(hub: null);
        }), new[] { taken, mine });
        Assert.Equal(asItWas, afterwards);
        Assert.Null(TestWorld.ReadRegion(await _db.ReadWorldAsync(_realm), "r1").Halls);
        // From then on the study is gone, for the loser and for whoever took the land.
        Assert.NotEqual(asItWas, await PaidAsync(() => Task.CompletedTask, new[] { taken, mine }));
    }

    [Fact]
    public async Task OthersAreToldOfNoHallGoingUp()
    {
        await RealmAsync(Land());
        await PlaceAsync(At(BuildKind.Storehouse, 0));
        var region = await RegionAsync();
        // Somebody with land next door sees it.
        var next = TestWorld.OwnedBy("neighbour", "r2", tier: 1);
        next.RuleSet = WorldRuleSets.Bases;
        next.Hex = region.Hex.Neighbour(0);
        _db.ChangeTracker.Clear();
        _db.WorldViewGameData.Single(w => w.GameInstanceId == _realm).GameData = TestWorld.Blob(region, next).ToJsonString();
        await _db.SaveChangesAsync();
        var seen = (await Builds.ReadAsync(_realm, "neighbour", "r1")).Response!;
        Assert.Empty(seen.Pieces);
        Assert.Empty(seen.Halls!);
        _now += HallRules.PutUp + TimeSpan.FromSeconds(1);
        seen = (await Builds.ReadAsync(_realm, "neighbour", "r1")).Response!;
        Assert.Equal(1, Assert.Single(seen.Halls!).Level);
        Assert.Equal(0, seen.Halls![0].LevelFromUtcTicks);
    }
}
