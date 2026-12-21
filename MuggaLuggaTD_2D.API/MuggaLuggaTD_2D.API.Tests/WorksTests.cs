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
/// Works in a bases realm (B6, docs/design/bases.md §5.1, Unity repo). What is pinned: a work is founded with gold, capped by
/// the Keep, stands beside the land's sites without moving one, is worked like a resource site, gives its free gifts once, and
/// sends its workers home when it comes down.
/// </summary>
public class WorksTests : IDisposable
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
    private FirstStepsService Steps => new(_db, _content, new ItemLedgerService(_db, _log, NullLogger<ItemLedgerService>.Instance), _log);
    private RegionBuildService Builds => new(_db, Wallet, _hub, _log, Hiring, Gold, Steps) { Clock = () => _now };

    private static WorldRegionData Land(int keep = 1, bool capital = false)
    {
        var region = TestWorld.OwnedBy(Player, "r1", tier: 1);
        region.RuleSet = WorldRuleSets.Bases;
        region.Entrenchment = keep;
        region.IsCapital = capital;
        return region;
    }

    private async Task RealmAsync(WorldRegionData region, long gold = 1000)
    {
        _realm = (await _db.AddInstanceAsync("owner-" + Guid.NewGuid().ToString("N"), "Owner")).Id;
        await _db.AddWorldAsync(_realm, TestWorld.Blob(region));
        var grid = BuildGrid.For(region, hex => hex.Equals(region.Hex));
        _open = (from y in Enumerable.Range(0, BuildGrid.Height / 3)
                 from x in Enumerable.Range(0, BuildGrid.Width / 3)
                 where grid.GroundAt(x * 3, y * 3) == BuildGround.Open
                 select new GridCell(x * 3, y * 3)).ToList();
        if (gold > 0) await Gold.CreditAsync(_realm, Player, gold, "test");
        await Wallet.GrantAsync(_realm, Player, new[] { ResourceNodeRules.Timber, ResourceNodeRules.Stone, ResourceNodeRules.Ore }
            .Select(g => new MaterialGrant { MaterialName = g, Quantity = 500 }).ToList(), "test");
    }

    private PlacePiece At(BuildKind kind, int spot) => new(kind, _open[spot].X, _open[spot].Y);

    private async Task<RegionBaseResponse> FoundAsync(params PlacePiece[] pieces)
    {
        var outcome = await Builds.PlaceAsync(_realm, Player, "r1", pieces);
        Assert.True(outcome.Succeeded, outcome.Message);
        return outcome.Response!;
    }

    /// <summary>A player under the gifts from before 2.64.0 (FirstStepsRules.IsLegacy): founding pays, but for the capital's first work.</summary>
    private async Task OldGiftsAsync(params string[] marks)
    {
        _db.FirstStepsProgress.Add(new FirstStepsProgress
        {
            GameInstanceId = _realm, UserId = Player,
            Done = string.Join(',', marks.Length == 0 ? new[] { FirstStepsRules.FreeWork, FirstStepsRules.FreeWorker } : marks),
        });
        await _db.SaveChangesAsync();
    }

    private async Task<List<HiredWorker>> WorkersAsync() =>
        await _db.HiredWorkers.AsNoTracking().Where(w => w.GameInstanceId == _realm && w.UserId == Player).ToListAsync();

    private async Task<WorldRegionData> RegionAsync() => TestWorld.ReadRegion(await _db.ReadWorldAsync(_realm), "r1");
    private Task<long> GoldAsync() => Gold.BalanceAsync(_realm, Player);

    // ------------------------------------------------ the rules

    [Fact]
    public void TheKeepCapsWorks_AndALevelAddsAPlace()
    {
        // One of each trade at Keep I, for chapter V (Mike, 2026-12-21), then one more a level.
        Assert.Equal(5, WorksRules.Cap(1));
        Assert.Equal(9, WorksRules.Cap(5));
        Assert.Equal(2, WorksRules.PlacesAt(1));
        Assert.Equal(4, WorksRules.PlacesAt(3));
        Assert.All(BuildingRules.All.Where(i => i.IsWork), i => Assert.True(i.Gold > 0 && i.Trade.HasValue && i.CanRise));
        Assert.Empty(BuildingRules.PriceOf(BuildKind.Farm));
    }

    [Fact]
    public void AWorksIdNamesItsRegion_AndCarriesItsTrade()
    {
        var piece = new BuiltPiece { Id = 7, Kind = BuildKind.Quarry, PlacedAtUtcTicks = new DateTime(2026, 12, 18, 0, 0, 0, DateTimeKind.Utc).Ticks };
        string id = WorksRules.SiteIdOf("r12", piece);
        Assert.Equal("r12", SiteSpec.RegionIdOf(id));
        Assert.True(WorksRules.IsWorkId(id));
        Assert.Equal(ResourceTrade.Quarrier, WorksRules.TradeIn(id));
        // Whatever the land would roll for a site of that id, the work's own trade wins.
        foreach (var biome in Enum.GetValues<BiomeType>()) Assert.Equal(ResourceTrade.Quarrier, ResourceNodeRules.TradeOf(id, biome));
        Assert.False(WorksRules.IsWorkId("r12:3"));
        Assert.False(WorksRules.IsWorkId("r12:w1"));
    }

    [Fact]
    public void FittingLand_LiftsAWork_UpToAQuarter()
    {
        var region = Land();
        var layout = RegionGenerator.Generate(region);
        int best = 0;
        for (int y = 0; y < BuildGrid.Height; y += 3)
            for (int x = 0; x < BuildGrid.Width; x += 3)
            {
                int bonus = WorksRules.FitBonus(layout, region.Biome, BuildKind.TimberStand, x, y);
                Assert.InRange(bonus, 0, WorksRules.MostFitBonus);
                best = Math.Max(best, bonus);
            }
        Assert.True(best > 0, "somewhere in a region a timber stand stands beside woods");
        Assert.Equal(0, WorksRules.FitBonus(layout, region.Biome, BuildKind.Palisade, 30, 30));
    }

    [Fact]
    public void AWorkStandsBesideTheLandsSites_AndMovesNone()
    {
        var region = Land();
        var bare = RegionGenerator.Generate(region);
        region.Works = WorksRules.WorksOf("r1", new[] { new BuiltPiece { Id = 1, Kind = BuildKind.Farm, X = 9, Y = 9, PlacedAtUtcTicks = 1 } });
        var with = RegionGenerator.Generate(region);

        Assert.Equal(bare.Sites.Select(s => (s.SiteId, s.Cell, s.Type)), with.Sites.Select(s => (s.SiteId, s.Cell, s.Type)));
        var work = Assert.Single(with.Works);
        Assert.Equal(LocationType.ResourceNode, work.Type);
        Assert.Same(work, with.FindSite(work.SiteId));
        Assert.Equal(new GridCell(3, 3), work.Cell);
    }

    // ------------------------------------------------ founding

    [Fact]
    public async Task AWorkIsFoundedWithGold_AndTheMapCarriesIt_ButNotInTheDefence()
    {
        await RealmAsync(Land());
        await OldGiftsAsync();
        var founded = await FoundAsync(At(BuildKind.TimberStand, 0));

        Assert.Equal(120, founded.Gold);
        Assert.Empty(founded.Spent);
        Assert.Equal(880, await GoldAsync());
        Assert.Equal(0, founded.Built);
        var region = await RegionAsync();
        var work = Assert.Single(region.Works!);
        Assert.Equal(BuildKind.TimberStand, work.Kind);
        Assert.Equal(work.Id, Assert.Single(founded.Works).Id);
    }

    [Fact]
    public async Task TheKeepsCapRefusesOneMore_AndTooLittleGoldBuildsNothing()
    {
        await RealmAsync(Land(keep: 1), gold: 800);
        await OldGiftsAsync();
        await FoundAsync(At(BuildKind.Farm, 0), At(BuildKind.TimberStand, 1), At(BuildKind.TrappingGround, 2), At(BuildKind.Mine, 3), At(BuildKind.Quarry, 4));
        var sixth = await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Farm, 5) });
        Assert.Equal(RegionBuildError.Refused, sixth.Error);
        Assert.Contains("Raise it", sixth.Message);
        Assert.Equal(80, await GoldAsync());
    }

    [Fact]
    public async Task WithoutTheGold_NothingOfTheOrderIsBuilt_OrPaid()
    {
        await RealmAsync(Land(keep: 3), gold: 100);
        await OldGiftsAsync();
        var poor = await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Palisade, 0), At(BuildKind.Farm, 1) });
        Assert.Equal(RegionBuildError.CannotAfford, poor.Error);
        Assert.Equal(100, await GoldAsync());
        Assert.Equal(500, (await Wallet.ReadAsync(_realm, Player)).Where(m => m.MaterialName == "Timber").Sum(m => m.Quantity));
        Assert.Null((await RegionAsync()).Works);
    }

    [Fact]
    public async Task UnderTheOldGifts_TheCapitalsFirstWorkIsFree_Once_AndTakingItDownGivesNoGold()
    {
        await RealmAsync(Land(keep: 3, capital: true));
        // Had the first farm's farmer before 2.64.0, not yet the capital's work.
        await OldGiftsAsync(FirstStepsRules.FreeWorker);
        var first = await FoundAsync(At(BuildKind.Mine, 0));
        Assert.Equal(0, first.Gold);
        var second = await FoundAsync(At(BuildKind.Quarry, 1));
        Assert.Equal(180, second.Gold);
        Assert.Equal(820, await GoldAsync());

        var down = await Builds.TakeDownAsync(_realm, Player, "r1", new[] { first.Pieces.Single(p => p.Kind == BuildKind.Mine).Id });
        Assert.True(down.Succeeded, down.Message);
        Assert.Equal(0, down.Response!.GoldReturned);
        // Taken down, it does not come free again.
        Assert.Equal(180, (await FoundAsync(At(BuildKind.Mine, 2))).Gold);

        var paid = second.Pieces.Single(p => p.Kind == BuildKind.Quarry).Id;
        var back = await Builds.TakeDownAsync(_realm, Player, "r1", new[] { paid });
        Assert.Equal(90, back.Response!.GoldReturned);
    }

    [Fact]
    public async Task ANewPlayer_FoundsTheFirstOfEachTradeFree_WithASkilledWorker_AndASecondPays()
    {
        await RealmAsync(Land(keep: 1));
        // Two farms in one order: one comes free, with one farmer.
        var first = await FoundAsync(At(BuildKind.Farm, 0), At(BuildKind.Farm, 1), At(BuildKind.Mine, 2));
        Assert.Equal(120, first.Gold);
        Assert.Equal(880, await GoldAsync());
        var workers = await WorkersAsync();
        Assert.Equal(new[] { ResourceTrade.Farmer, ResourceTrade.Miner }, workers.Select(w => w.Trade).OrderBy(t => t.ToString()));
        Assert.All(workers, w => Assert.Equal(HordeRules.ReclaimWorkerTier, w.Tier));

        // Taken down and founded again, a trade's gifts are not given twice.
        var mine = first.Pieces.Single(p => p.Kind == BuildKind.Mine).Id;
        Assert.True((await Builds.TakeDownAsync(_realm, Player, "r1", new[] { mine })).Succeeded);
        Assert.Equal(180, (await FoundAsync(At(BuildKind.Mine, 3))).Gold);
        Assert.Equal(2, (await WorkersAsync()).Count);

        var row = await _db.FirstStepsProgress.AsNoTracking().SingleAsync(p => p.GameInstanceId == _realm && p.UserId == Player);
        Assert.False(FirstStepsRules.IsLegacy(row.DoneSteps));
        Assert.Contains(FirstStepsRules.FreeWorkKey(ResourceTrade.Miner), row.DoneSteps);
        Assert.Contains(FirstStepsRules.FreeWorkerKey(ResourceTrade.Farmer), row.DoneSteps);
    }

    [Fact]
    public async Task AFreeWorker_ComesWhateverTheBeds()
    {
        await RealmAsync(Land(keep: 1));
        for (int i = 0; i < HiringRules.BedsFor(1); i++)
            _db.HiredWorkers.Add(new HiredWorker { GameInstanceId = _realm, UserId = Player, Name = "Tam", Trade = ResourceTrade.Miner, HiredAt = _now, LastSettledAt = _now });
        await _db.SaveChangesAsync();
        await FoundAsync(At(BuildKind.Quarry, 0));
        Assert.Contains(await WorkersAsync(), w => w.Trade == ResourceTrade.Quarrier);
    }

    [Fact]
    public async Task UnderTheOldGifts_OnlyTheFirstFarmBringsAWorker()
    {
        await RealmAsync(Land(keep: 1), gold: 2000);
        await OldGiftsAsync(FirstStepsRules.FreeWork);
        var founded = await FoundAsync(At(BuildKind.Mine, 0), At(BuildKind.Farm, 1));
        Assert.Equal(300, founded.Gold);
        Assert.Equal(ResourceTrade.Farmer, Assert.Single(await WorkersAsync()).Trade);
    }

    // ------------------------------------------------ chapter V's hold on BUILD

    [Fact]
    public async Task WhileFoundIsTheStep_OnlyTheMissingWorksGoUp_AndNothingIsRaised()
    {
        await RealmAsync(Land(keep: 1));
        await Steps.DebugCompleteToAsync(_realm, Player, RoadRules.Land);

        var wall = await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Palisade, 0) });
        Assert.Equal(RegionBuildError.Refused, wall.Error);
        Assert.Contains("one of each work", wall.Message);
        // Within one order too: the second farm is not missing once the first is founded.
        var two = await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Farm, 0), At(BuildKind.Farm, 1) });
        Assert.Equal(RegionBuildError.Refused, two.Error);

        var farm = await FoundAsync(At(BuildKind.Farm, 0));
        var raise = await Builds.RaiseAsync(_realm, Player, "r1", farm.Pieces.Single().Id);
        Assert.Equal(RegionBuildError.Refused, raise.Error);
        Assert.Contains("Raising waits", raise.Message);

        await FoundAsync(At(BuildKind.Mine, 1), At(BuildKind.Quarry, 2), At(BuildKind.TimberStand, 3), At(BuildKind.TrappingGround, 4));
        var road = (await _db.FirstStepsProgress.AsNoTracking().SingleAsync(p => p.GameInstanceId == _realm && p.UserId == Player)).RoadKeys;
        Assert.Contains(RoadRules.Found, road);

        // Then only a tower, until one stands; then everything again.
        Assert.Equal(RegionBuildError.Refused, (await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Palisade, 5) })).Error);
        await FoundAsync(At(BuildKind.ArcherTower, 5));
        await FoundAsync(At(BuildKind.Palisade, 6));
    }

    [Fact]
    public async Task WhileFoundIsTheStep_TheKeepWaits_AndOnTheTowerStep_AMissingWorkMayStillBeFounded()
    {
        await RealmAsync(Land(keep: 1), gold: 2000);
        await Steps.DebugCompleteToAsync(_realm, Player, RoadRules.Land);
        var seasons = new SeasonScoreService(_db, Gold, new WorldProvisioningService(_db, NullLogger<WorldProvisioningService>.Instance), _hub, _log,
            NullLogger<SeasonScoreService>.Instance);
        var fortify = new FortifyService(_db, Wallet, seasons,
            new WarLogService(_db, _hub, NullLogger<WarLogService>.Instance, new FakeClock()), _hub, _log, Hiring) { Clock = () => _now };
        var keep = await fortify.BeginAsync(_realm, Player, "r1");
        Assert.False(keep.Succeeded);
        Assert.Contains("Raising waits", keep.Message);

        // Someone who reached the tower under the old steps (a farm and a mine) may still found the works they lack: gold, not the tower's goods.
        await Steps.DebugCompleteToAsync(_realm, Player, RoadRules.Found);
        await FoundAsync(At(BuildKind.Quarry, 0));
        Assert.Equal(RegionBuildError.Refused, (await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Palisade, 1) })).Error);
    }

    [Fact]
    public async Task ATowerFromBeforeTheStep_CountsForIt_AndLeavesBuildOpen()
    {
        await RealmAsync(Land(keep: 1));
        await FoundAsync(At(BuildKind.ArcherTower, 0));
        // As if built before 2.64.0, when a tower alone noted nothing.
        await Steps.DebugCompleteToAsync(_realm, Player, RoadRules.Found);
        var row = await _db.FirstStepsProgress.SingleAsync(p => p.GameInstanceId == _realm && p.UserId == Player);
        row.Road = string.Join(',', row.RoadKeys.Where(k => k != RoadRules.Walls));
        await _db.SaveChangesAsync();

        Assert.NotEqual(RoadRules.Walls, (await Steps.PathAsync(_realm, Player)).RoadCurrent);
        await FoundAsync(At(BuildKind.Palisade, 1));
    }

    [Fact]
    public async Task GoodsShortAfterTheGold_GivesTheGoldBack()
    {
        await RealmAsync(Land(keep: 3), gold: 1000);
        // Spend the timber, so the archer tower beside the farm can't be paid for.
        await Wallet.SpendAsync(_realm, Player, new List<MaterialGrant> { new() { MaterialName = "Timber", Quantity = 500 } }, "test");
        var order = await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Farm, 0), At(BuildKind.ArcherTower, 1) });
        Assert.Equal(RegionBuildError.CannotAfford, order.Error);
        Assert.Equal(1000, await GoldAsync());
        Assert.Null((await RegionAsync()).Works);
    }

    [Fact]
    public async Task OneOrderOverTheCap_IsRefusedWhole()
    {
        await RealmAsync(Land(keep: 1));
        var order = await Builds.PlaceAsync(_realm, Player, "r1", new[] { At(BuildKind.Farm, 0), At(BuildKind.Mine, 1), At(BuildKind.Quarry, 2), At(BuildKind.TimberStand, 3), At(BuildKind.TrappingGround, 4), At(BuildKind.Farm, 5) });
        Assert.Equal(RegionBuildError.Refused, order.Error);
        Assert.Equal(1000, await GoldAsync());
    }

    [Fact]
    public async Task RaisingAWork_CostsGoods_AndAddsAPlaceOnceDone()
    {
        await RealmAsync(Land(keep: 3));
        var farm = (await FoundAsync(At(BuildKind.Farm, 0))).Pieces.Single();
        var raised = await Builds.RaiseAsync(_realm, Player, "r1", farm.Id);
        Assert.True(raised.Succeeded, raised.Message);
        Assert.Equal(new Dictionary<string, int> { ["Timber"] = 30, ["Stone"] = 10 }, raised.Response!.Spent);
        Assert.Equal(0, raised.Response.Gold);
        Assert.Equal(2, Assert.Single(await Hiring.SitesAsync(_realm, Player)).Slots);

        _now = _now.AddHours(1);
        Assert.Equal(3, Assert.Single(await Hiring.SitesAsync(_realm, Player)).Slots);
    }

    [Fact]
    public async Task MovingAWork_KeepsItsWorker_AndRatesThemForTheNewLand()
    {
        await RealmAsync(Land(keep: 3));
        var region = Land();
        var layout = RegionGenerator.Generate(region);
        // The farm's best and worst open squares for water.
        var ranked = _open.OrderBy(s => WorksRules.FitBonus(layout, region.Biome, BuildKind.Farm, s.X, s.Y)).ToList();
        var worst = ranked.First();
        var best = ranked.Last();
        Assert.True(WorksRules.FitBonus(layout, region.Biome, BuildKind.Farm, best.X, best.Y) > WorksRules.FitBonus(layout, region.Biome, BuildKind.Farm, worst.X, worst.Y));

        var farm = (await FoundAsync(new PlacePiece(BuildKind.Farm, worst.X, worst.Y))).Pieces.Single();
        _db.ChangeTracker.Clear();
        var before = Assert.Single(await Hiring.WorkersAsync(_realm, Player));
        var moved = await Builds.MoveAsync(_realm, Player, "r1", farm.Id, best.X, best.Y, false);
        Assert.True(moved.Succeeded, moved.Message);
        _db.ChangeTracker.Clear();
        var after = Assert.Single(await Hiring.WorkersAsync(_realm, Player));
        Assert.Equal(before.SiteId, after.SiteId);
        Assert.True(after.RatePerHour > before.RatePerHour, $"{after.RatePerHour} after, {before.RatePerHour} before");
    }

    // ------------------------------------------------ workers

    [Fact]
    public async Task TheFirstFarmBringsItsWorker_Once_WhoWalksToAnotherFarmWhenItComesDown()
    {
        await RealmAsync(Land(keep: 3));
        var farm = await FoundAsync(At(BuildKind.Farm, 0));
        var worker = Assert.Single(await Hiring.WorkersAsync(_realm, Player));
        string siteId = Assert.Single(farm.Works).Id;
        Assert.Equal(siteId, worker.SiteId);
        Assert.Equal(ResourceTrade.Farmer, worker.Trade);
        Assert.True(worker.RatePerHour > 0);

        var site = Assert.Single(await Hiring.SitesAsync(_realm, Player));
        Assert.Equal(siteId, site.SiteId);
        Assert.Equal(WorksRules.PlacesAt(1), site.Slots);

        await FoundAsync(At(BuildKind.Farm, 1));
        Assert.Single(await Hiring.WorkersAsync(_realm, Player));

        _now = _now.AddHours(2);
        var down = await Builds.TakeDownAsync(_realm, Player, "r1", new[] { farm.Pieces.First(p => p.Kind == BuildKind.Farm).Id });
        Assert.True(down.Succeeded, down.Message);
        _db.ChangeTracker.Clear();
        var moved = Assert.Single(await Hiring.WorkersAsync(_realm, Player));
        // Sent home from the farm that came down, then on to the farm still standing (goods flow: idle workers walk).
        Assert.NotNull(moved.SiteId);
        Assert.NotEqual(siteId, moved.SiteId);
        Assert.True(moved.LifetimeOutput > 0, "the hours worked before it came down were paid");
    }

    [Fact]
    public async Task FoundingTheFirstFarm_WithFarmersIdle_NeverOverfillsIt()
    {
        await RealmAsync(Land(keep: 3, capital: true), gold: 5000);
        for (int i = 0; i < 3; i++)
            _db.HiredWorkers.Add(new HiredWorker
            {
                GameInstanceId = _realm, UserId = Player, Name = $"Idle {i}", Trade = ResourceTrade.Farmer, Tier = WorkerTier.Local,
                HomeBiome = BiomeType.Grassland, HiredAt = _now, LastSettledAt = _now
            });
        await _db.SaveChangesAsync();

        var farm = await FoundAsync(At(BuildKind.Farm, 0));
        string siteId = Assert.Single(farm.Works).Id;
        _db.ChangeTracker.Clear();
        var site = Assert.Single(await Hiring.SitesAsync(_realm, Player));
        Assert.Equal(site.Slots, site.Used);
        Assert.Equal(site.Slots, (await Hiring.WorkersAsync(_realm, Player)).Count(w => w.SiteId == siteId));
    }

    [Fact]
    public void OnlyTheRegionsFirstMineOrQuarry_TurnsUpGlimmer()
    {
        var region = Land();
        region.Works = WorksRules.WorksOf("r1", new[]
        {
            new BuiltPiece { Id = 4, Kind = BuildKind.Quarry, PlacedAtUtcTicks = 1 },
            new BuiltPiece { Id = 2, Kind = BuildKind.Farm, PlacedAtUtcTicks = 1 },
            new BuiltPiece { Id = 9, Kind = BuildKind.Mine, PlacedAtUtcTicks = 1 },
        });
        Assert.Equal(region.Works.Single(w => w.Kind == BuildKind.Quarry).Id, WorksRules.GlimmerWork(region));
    }

    [Fact]
    public async Task LandToTheWild_TakesItsWorksOffTheMap()
    {
        await RealmAsync(Land(keep: 3));
        await FoundAsync(At(BuildKind.Mine, 0));
        await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            var world = await realm.LoadMapAsync();
            var node = WorldRegionBlob.FindRegion(world, "r1")!;
            node["Ownership"] = (int)LocationOwnership.Neutral;
            node["OwnerUserId"] = null;
            await RegionBuildService.ChangeHandsAsync(_db, _realm, world!, new[] { "r1" });
            await realm.SaveMapAsync(null);
        });
        Assert.Null((await RegionAsync()).Works);
    }
}
