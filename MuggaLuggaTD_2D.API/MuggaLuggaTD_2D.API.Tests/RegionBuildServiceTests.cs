using Microsoft.EntityFrameworkCore;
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
/// Building on land you hold (bases B4, docs/design/bases.md §5 and §8, Unity repo). What is pinned: an order is paid and done
/// whole or not at all, the map carries what it adds to the defence, rivals never see a trap, and what stood on land that is
/// lost goes where it should.
/// </summary>
public class RegionBuildServiceTests : IDisposable
{
    private const string Player = TestIds.Player, Rival = TestIds.Rival;

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeHubContext _hub = new();
    private readonly FakeSessionLog _log = new();
    private DateTime _now = DateTime.UtcNow;
    private Guid _realm;
    private List<GridCell> _open = new();

    public void Dispose() => _db.Dispose();

    private MaterialWalletService WalletOf(ApplicationDbContext db) => new(db, _log, NullLogger<MaterialWalletService>.Instance);
    private RegionBuildService ServiceOf(ApplicationDbContext db) => new(db, WalletOf(db), _hub, _log) { Clock = () => _now };
    private RegionBuildService Builds => ServiceOf(_db);

    private static WorldRegionData Land(string owner = Player, int keep = 3)
    {
        var region = TestWorld.OwnedBy(owner, "r1", tier: 1);
        region.RuleSet = WorldRuleSets.Bases;
        region.Entrenchment = keep;
        return region;
    }

    private async Task RealmAsync(WorldRegionData? region = null, int goods = 1000, WorldRegionData? also = null)
    {
        region ??= Land();
        _realm = (await _db.AddInstanceAsync("owner-" + Guid.NewGuid().ToString("N"), "Owner")).Id;
        await _db.AddWorldAsync(_realm, also == null ? TestWorld.Blob(region) : TestWorld.Blob(region, also));
        _open = OpenSquares(region);
        if (goods > 0) await GiveAsync(_db, goods);
    }

    /// <summary>Squares with open ground to their right too, far enough apart to hold a gate each.</summary>
    private static List<GridCell> OpenSquares(WorldRegionData region)
    {
        var grid = BuildGrid.For(region, hex => hex.Equals(region.Hex));
        return (from y in Enumerable.Range(0, BuildGrid.Height / 2)
                from x in Enumerable.Range(0, BuildGrid.Width / 2)
                where grid.GroundAt(x * 2, y * 2) == BuildGround.Open && grid.GroundAt((x * 2) + 1, y * 2) == BuildGround.Open
                select new GridCell(x * 2, y * 2)).ToList();
    }

    private Task GiveAsync(ApplicationDbContext db, int each) => WalletOf(db).GrantAsync(_realm, Player,
        new[] { ResourceNodeRules.Timber, ResourceNodeRules.Stone, ResourceNodeRules.Ore, ResourceNodeRules.Hides }
            .Select(g => new MaterialGrant { MaterialName = g, Quantity = each }).ToList(), "test");

    private async Task<int> HeldAsync(string good) =>
        (await WalletOf(_db).ReadAsync(_realm, Player)).Where(m => m.MaterialName == good).Sum(m => m.Quantity);

    private PlacePiece At(BuildKind kind, int spot, bool turned = false) => new(kind, _open[spot].X, _open[spot].Y, turned);

    private async Task<RegionBaseResponse> PlaceAsync(params PlacePiece[] pieces)
    {
        var outcome = await Builds.PlaceAsync(_realm, Player, "r1", pieces);
        Assert.True(outcome.Succeeded, outcome.Message);
        return outcome.Response!;
    }

    private async Task<WorldRegionData> RegionAsync() => TestWorld.ReadRegion(await _db.ReadWorldAsync(_realm), "r1");

    private async Task ChangeMapAsync(Action<System.Text.Json.Nodes.JsonNode> change) =>
        await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            change(WorldRegionBlob.FindRegion(await realm.LoadMapAsync(), "r1")!);
            await realm.SaveMapAsync(null);
        });

    // ------------------------------------------------ placing

    [Fact]
    public async Task Building_IsPaid_AndCountsOnTheMap_WithoutShowingItYet()
    {
        await RealmAsync();
        var placed = await PlaceAsync(At(BuildKind.ArcherTower, 0), At(BuildKind.Palisade, 1), At(BuildKind.Palisade, 2));

        Assert.Equal(new Dictionary<string, int> { ["Timber"] = 48, ["Stone"] = 20 }, placed.Spent);
        Assert.Equal(952, await HeldAsync("Timber"));
        Assert.Equal(85, placed.Built);
        Assert.Equal(85, (await RegionAsync()).Built);
        Assert.Equal(new[] { 1, 2, 3 }, placed.Pieces.Select(p => p.Id));
        Assert.DoesNotContain("WorldViewGameDataUpdated", _hub.MethodsSentTo(_realm));

        Assert.Equal(1, await Builds.ShowAllDueAsync());
        Assert.Contains("WorldViewGameDataUpdated", _hub.MethodsSentTo(_realm));
        Assert.Equal(0, await Builds.ShowAllDueAsync());
    }

    [Fact]
    public async Task AnOrderThatCannotBePaid_OrHasOneBadPiece_BuildsNothing()
    {
        await RealmAsync(goods: 50);
        var dear = await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.ArcherTower, 0), At(BuildKind.ArcherTower, 1) });
        Assert.Equal(RegionBuildError.CannotAfford, dear.Error);
        var twice = await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Spikes, 0), At(BuildKind.Spikes, 0) });
        Assert.Equal(RegionBuildError.Refused, twice.Error);

        Assert.Equal(50, await HeldAsync("Timber"));
        Assert.Empty((await Builds.ReadAsync(_realm, Player, "r1")).Response!.Pieces);
        Assert.Equal(0, (await RegionAsync()).Built);
    }

    [Fact]
    public async Task AWallTakenThePlaceOf_GivesHalfBack_ButNotWhileAHordeGathers()
    {
        await RealmAsync();
        await PlaceAsync(At(BuildKind.Palisade, 0), At(BuildKind.Palisade, 1));
        var stone = await PlaceAsync(At(BuildKind.StoneWall, 0));
        Assert.Equal(new Dictionary<string, int> { ["Timber"] = 2 }, stone.Returned);
        Assert.Equal(2, stone.Pieces.Count);

        await ChangeMapAsync(r => WorldRegionBlob.StartGathering(r, new HordeGathering { UserId = Player, StrikesAtUtcTicks = _now.AddHours(5).Ticks }));
        Assert.Empty((await PlaceAsync(At(BuildKind.StoneWall, 1))).Returned);
        var sold = await Builds.TakeDownAsync(_realm, Player, "r1", stone.Pieces.Select(p => p.Id).ToList());
        Assert.Equal(RegionBuildError.Refused, sold.Error);
    }

    [Fact]
    public async Task Nothing_IsBuilt_WhereItMayNotBe()
    {
        async Task RefusedAsync(WorldRegionData region, string user, string why)
        {
            await RealmAsync(region);
            var outcome = await Builds.PlaceAsync(_realm, user, "r1", new[] { At(BuildKind.Palisade, 0) });
            Assert.Equal(RegionBuildError.Refused, outcome.Error);
            Assert.Contains(why, outcome.Message);
        }

        await RefusedAsync(Land(), Rival, "you hold");
        var today = Land();
        today.RuleSet = WorldRuleSets.Today;
        await RefusedAsync(today, Player, "in this realm");
        var overrun = Land();
        overrun.Horde = HordeRules.NewHorde(1);
        await RefusedAsync(overrun, Player, "horde");
    }

    [Fact]
    public async Task NobodyBuilds_WhileTheyFightAFactionsArmyAtTheWalls_ButWhileItOnlyMustersTheyMay()
    {
        await RealmAsync();
        var siege = new FactionSiege { GameInstanceId = _realm, RegionId = "r1", DefenderUserId = Player, State = SiegeState.Mustering };
        _db.FactionSieges.Add(siege);
        await _db.SaveChangesAsync();
        await PlaceAsync(At(BuildKind.Palisade, 1));

        siege = await _db.FactionSieges.SingleAsync();
        siege.WallsHeldUntil = DateTime.UtcNow.AddHours(1);
        await _db.SaveChangesAsync();
        var outcome = await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Palisade, 0) });
        Assert.Contains("army at the gate", outcome.Message);
    }

    /// <summary>Dressing (B12): paid for, worth nothing in a fight, never raised, and in nobody's way.</summary>
    [Fact]
    public async Task Dressing_IsPaidFor_AddsNoDefence_AndGivesWayToWhatIsBuiltOnIt()
    {
        await RealmAsync();
        var placed = await PlaceAsync(At(BuildKind.Statue, 0), At(BuildKind.Path, 1), At(BuildKind.Bench, 2));
        Assert.Equal(new Dictionary<string, int> { ["Stone"] = 62, ["Timber"] = 8 }, placed.Spent);
        Assert.Equal(0, placed.Built);
        Assert.False((await Builds.RaiseAsync(_realm, Player, "r1", placed.Pieces[0].Id)).Succeeded);
        Assert.False((await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Garden, 1) })).Succeeded);

        // A tower on the path: the path goes, and half its price comes back.
        var over = await PlaceAsync(At(BuildKind.ArcherTower, 1));
        Assert.Equal(new Dictionary<string, int> { ["Stone"] = 1 }, over.Returned);
        Assert.DoesNotContain(over.Pieces, p => p.Kind == BuildKind.Path);
        Assert.Equal(3, over.Pieces.Count);
        // And no dressing where something else stands.
        Assert.False((await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Banner, 1) })).Succeeded);
    }

    [Fact]
    public async Task StoneWaitsForTheKeep()
    {
        await RealmAsync(Land(keep: 1));
        Assert.Equal(RegionBuildError.Refused, (await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.StoneWall, 0) })).Error);
        await PlaceAsync(At(BuildKind.Palisade, 0));
    }

    [Fact]
    public async Task AnOrderTooBig_IsRefused()
    {
        await RealmAsync();
        var many = Enumerable.Repeat(At(BuildKind.Palisade, 0), BuildingRules.MostInOneOrder + 1).ToList();
        Assert.Equal(RegionBuildError.Refused, (await Builds.PlaceAsync(_realm, Player, "r1", many)).Error);
        var ids = Enumerable.Range(1, BuildingRules.MostPieces + 1).ToList();
        Assert.Contains("named at once", (await Builds.TakeDownAsync(_realm, Player, "r1", ids)).Message);
        Assert.Contains("named at once", (await Builds.MendAsync(_realm, Player, "r1", ids)).Message);
    }

    // ------------------------------------------------ what stands

    [Fact]
    public async Task ARaise_CountsWhenItIsDone_AndTheSweepShowsIt()
    {
        await RealmAsync();
        await PlaceAsync(At(BuildKind.ArcherTower, 0));
        await Builds.ShowAllDueAsync();

        var raising = await Builds.RaiseAsync(_realm, Player, "r1", 1);
        Assert.True(raising.Succeeded, raising.Message);
        Assert.Equal((1, 2), (raising.Response!.Pieces[0].Level, raising.Response.Pieces[0].RaisingTo));
        Assert.Equal(920, await HeldAsync("Timber"));
        Assert.Equal(RegionBuildError.Refused, (await Builds.RaiseAsync(_realm, Player, "r1", 1)).Error);
        Assert.Equal(0, await Builds.ShowAllDueAsync());

        _now = _now.AddMinutes(11);
        Assert.Equal(2, (await Builds.ReadAsync(_realm, Player, "r1")).Response!.Pieces[0].Level);
        Assert.Equal(1, await Builds.ShowAllDueAsync());
        Assert.Equal(135, (await RegionAsync()).Built);
        Assert.Equal(0, await Builds.ShowAllDueAsync());
    }

    [Fact]
    public async Task ATowerDoneSinceTheLastSweep_CountsForWhateverIsJudgedNow()
    {
        await RealmAsync();
        _now = DateTime.UtcNow.AddHours(-1);
        await PlaceAsync(At(BuildKind.ArcherTower, 0));
        await Builds.ShowAllDueAsync();
        await Builds.RaiseAsync(_realm, Player, "r1", 1);
        Assert.Equal(75, (await RegionAsync()).Built);

        int judged = await RealmLock.RunAsync(_db, _realm, async realm => TestWorld.ReadRegion(await realm.LoadMapAsync(), "r1").Built);
        Assert.Equal(135, judged);
        _now = DateTime.UtcNow;
        Assert.Equal(1, await Builds.ShowAllDueAsync());
        Assert.Equal(135, (await RegionAsync()).Built);
    }

    [Fact]
    public async Task MovingIsFree_AndTakingDownGivesHalfBack()
    {
        await RealmAsync();
        await PlaceAsync(At(BuildKind.ArcherTower, 0), At(BuildKind.Spikes, 1));
        Assert.Equal(RegionBuildError.Refused, (await Builds.MoveAsync(_realm, Player, "r1", 1, _open[1].X, _open[1].Y, false)).Error);

        var moved = await Builds.MoveAsync(_realm, Player, "r1", 1, _open[2].X, _open[2].Y, true);
        Assert.Equal((_open[2].X, _open[2].Y, false), (moved.Response!.Pieces[0].X, moved.Response.Pieces[0].Y, moved.Response.Pieces[0].Turned));
        Assert.Empty(moved.Response.Spent);

        Assert.Equal(RegionBuildError.Refused, (await Builds.TakeDownAsync(_realm, Player, "r1", new[] { 1, 77 })).Error);
        var down = await Builds.TakeDownAsync(_realm, Player, "r1", new[] { 1 });
        Assert.Equal(new Dictionary<string, int> { ["Timber"] = 20, ["Stone"] = 10 }, down.Response!.Returned);
        Assert.Equal(990, await HeldAsync("Stone"));
        // A number is never given twice.
        Assert.Equal(3, (await PlaceAsync(At(BuildKind.Palisade, 0))).Pieces.Last().Id);
    }

    [Fact]
    public async Task MendingCosts_AQuarterOfItsWorth_AndDoesNotRaiseWhatItSellsFor()
    {
        await RealmAsync();
        await PlaceAsync(At(BuildKind.ArcherTower, 0));
        Assert.Equal(RegionBuildError.Refused, (await Builds.MendAsync(_realm, Player, "r1", null)).Error);
        await BreakEverythingAsync();

        var mended = await Builds.MendAsync(_realm, Player, "r1", null);
        Assert.Equal(new Dictionary<string, int> { ["Timber"] = 10, ["Stone"] = 5 }, mended.Response!.Spent);
        Assert.False(mended.Response.Pieces[0].Broken);
        Assert.Equal(75, mended.Response.Built);
        Assert.Equal(20, (await Builds.TakeDownAsync(_realm, Player, "r1", new[] { 1 })).Response!.Returned["Timber"]);
    }

    /// <summary>Nothing breaks a piece before B8a, so the test does.</summary>
    private async Task BreakEverythingAsync()
    {
        var row = await _db.RegionBuilds.SingleAsync();
        var document = RegionBuildDocument.Read(row.Document);
        foreach (var piece in document.Pieces) piece.BrokenAtUtcTicks = _now.Ticks;
        row.Document = document.Write();
        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task ARival_SeesTheWalls_ButNoTraps_AndNothingToCountThemBy()
    {
        await RealmAsync();
        await PlaceAsync(At(BuildKind.Spikes, 0), At(BuildKind.ArcherTower, 1));
        await Builds.RaiseAsync(_realm, Player, "r1", 2);

        Assert.Equal(2, (await Builds.ReadAsync(_realm, Player, "r1")).Response!.Pieces.Count);
        // Far off, the fog hides it; with a company there, it doesn't.
        Assert.Contains("fog", (await Builds.ReadAsync(_realm, Rival, "r1")).Message);
        _db.PlayerParties.Add(new PlayerParty { GameInstanceId = _realm, UserId = Rival, RegionId = "r1" });
        await _db.SaveChangesAsync();
        var seen = Assert.Single((await Builds.ReadAsync(_realm, Rival, "r1")).Response!.Pieces);
        Assert.Equal((BuildKind.ArcherTower, 0, 0), (seen.Kind, seen.Id, seen.RaisingTo));
        Assert.Null(seen.Paid);
        Assert.Null(seen.DoneAt);
    }

    [Fact]
    public async Task ANeighbour_SeesOverTheBorder_AndNobodyFurther()
    {
        _realm = (await _db.AddInstanceAsync()).Id;
        WorldRegionData At(string id, int q, string owner)
        {
            var region = Land(owner);
            (region.RegionId, region.Hex) = (id, new HexCoord(q, 0));
            return region;
        }
        await _db.AddWorldAsync(_realm, TestWorld.Blob(At("r1", 0, Player), At("r2", 1, Rival), At("r3", 3, "far-off")));

        Assert.True((await Builds.ReadAsync(_realm, Rival, "r1")).Succeeded);
        Assert.Equal(RegionBuildError.Refused, (await Builds.ReadAsync(_realm, "far-off", "r1")).Error);
    }

    // ------------------------------------------------ where it ends

    [Fact]
    public async Task ACapturedRegion_IsBare_AndItsNewHolderBuildsTheirOwn()
    {
        await RealmAsync();
        await PlaceAsync(At(BuildKind.ArcherTower, 0), At(BuildKind.ArcherTower, 1));

        await ChangeMapAsync(r => WorldRegionBlob.CaptureWrecked(r, Rival, "Rival", _now));

        var region = await RegionAsync();
        Assert.Equal((1, 0), (region.Entrenchment, region.Built));
        Assert.Null(region.Works);
        Assert.Null(region.Halls);
        Assert.False(await _db.RegionBuilds.AnyAsync(b => b.GameInstanceId == _realm));
        Assert.Empty((await Builds.ReadAsync(_realm, Rival, "r1")).Response!.Pieces);

        // Taken back, the first holder starts over too.
        await ChangeMapAsync(r => WorldRegionBlob.CaptureWrecked(r, Player, "Player", _now));
        Assert.Empty((await Builds.ReadAsync(_realm, Player, "r1")).Response!.Pieces);
    }

    [Fact]
    public async Task WithTheWild_OrAFaction_ItIsGone()
    {
        foreach (var lose in new Action<System.Text.Json.Nodes.JsonNode>[]
                 {
                     r => WorldRegionBlob.Lapse(r, 1),
                     r => WorldRegionBlob.CaptureWreckedForFaction(r, FactionId.None, "Nobody", _now)
                 })
        {
            await RealmAsync();
            await PlaceAsync(At(BuildKind.ArcherTower, 0));
            await ChangeMapAsync(lose);
            Assert.False(await _db.RegionBuilds.AnyAsync(b => b.GameInstanceId == _realm));
            Assert.Equal(0, (await RegionAsync()).Built);
        }
    }

    [Fact]
    public async Task ANewSeasonsMap_StartsBare_AndAnOldRowCountsForNothing()
    {
        await RealmAsync();
        await PlaceAsync(At(BuildKind.ArcherTower, 0));
        // A row an older server left behind: the region of the same name is other land now.
        var row = await _db.RegionBuilds.SingleAsync();
        row.RegionSeed++;
        await _db.SaveChangesAsync();
        Assert.Empty((await Builds.ReadAsync(_realm, Player, "r1")).Response!.Pieces);

        await new WorldProvisioningService(_db, NullLogger<WorldProvisioningService>.Instance).RegenerateWorldAsync(_realm);
        Assert.Empty(await _db.RegionBuilds.ToListAsync());
    }

    // ------------------------------------------------ the long road (R6)

    private async Task<string[]> RoadAsync() =>
        (await _db.FirstStepsProgress.AsNoTracking().SingleOrDefaultAsync(p => p.GameInstanceId == _realm && p.UserId == Player))?.RoadKeys.ToArray() ?? [];

    [Fact]
    public async Task AWallAndATower_AreRememberedOnTheRoad_WhenTakenDownAgain()
    {
        await RealmAsync();
        await PlaceAsync(At(BuildKind.Palisade, 0));
        Assert.Empty(await RoadAsync());
        var both = await PlaceAsync(At(BuildKind.ArcherTower, 1));
        // The step is the tower (2.68.0); the wall beside it changes nothing.
        Assert.Equal(new[] { RoadRules.Walls }, await RoadAsync());

        Assert.True((await Builds.TakeDownAsync(_realm, Player, "r1", both.Pieces.Select(p => p.Id).ToArray())).Succeeded);
        Assert.Equal(new[] { RoadRules.Walls }, await RoadAsync());
    }

    [Fact]
    public async Task WallsFromBeforeTheSteps_CountAtTheNextOrder_EvenOneThatTakesThemDown()
    {
        await RealmAsync();
        var placed = await PlaceAsync(At(BuildKind.Palisade, 0), At(BuildKind.ArcherTower, 1));
        _db.FirstStepsProgress.RemoveRange(_db.FirstStepsProgress);
        await _db.SaveChangesAsync();

        Assert.True((await Builds.TakeDownAsync(_realm, Player, "r1", new[] { placed.Pieces[0].Id })).Succeeded);
        Assert.Equal(new[] { RoadRules.Walls }, await RoadAsync());
    }

    [Fact]
    public async Task AWallAlone_IsNotTheStep_ATowerAnywhereIs()
    {
        var other = TestWorld.OwnedBy(Player, "r2", tier: 1);
        other.RuleSet = WorldRuleSets.Bases;
        await RealmAsync(also: other);

        await PlaceAsync(At(BuildKind.Palisade, 0));
        Assert.Empty(await RoadAsync());
        var spot = OpenSquares(other)[0];
        Assert.True((await Builds.PlaceAsync(_realm, Player, "r2", new[] { new PlacePiece(BuildKind.ArcherTower, spot.X, spot.Y, false) })).Succeeded);
        Assert.Equal(new[] { RoadRules.Walls }, await RoadAsync());
    }

    // ------------------------------------------------ at once

    [PostgresFact]
    public async Task OrdersAtTheSameTime_AllLand_AndAreAllPaid()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        await using (var seed = scratch.Context())
        {
            seed.Users.AddRange(new ApplicationUser { Id = Player, UserName = "Player" });
            _realm = (await seed.AddInstanceAsync()).Id;
            await seed.AddWorldAsync(_realm, TestWorld.Blob(Land()));
            await GiveAsync(seed, 100);
        }
        _open = OpenSquares(Land());

        var orders = Enumerable.Range(0, 8).Select(async i =>
        {
            await using var db = scratch.Context();
            return await ServiceOf(db).PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Gate, i) });
        });
        var outcomes = await Task.WhenAll(orders);

        // Sixteen timber each: a hundred pays for six.
        Assert.Equal(6, outcomes.Count(o => o.Succeeded));
        Assert.Equal(2, outcomes.Count(o => o.Error == RegionBuildError.CannotAfford));
        await using var check = scratch.Context();
        var pieces = RegionBuildDocument.Read((await check.RegionBuilds.SingleAsync()).Document).Pieces;
        Assert.Equal(6, pieces.Select(p => p.Id).Distinct().Count());
        Assert.Equal(4, (await check.PlayerMaterials.SingleAsync(m => m.MaterialName == "Timber")).Quantity);
    }
}
