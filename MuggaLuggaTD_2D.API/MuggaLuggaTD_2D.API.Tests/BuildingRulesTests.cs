using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// What may be built where, what it costs and what it is worth (bases B4, docs/design/bases.md §5 and §8, Unity repo).
/// What is pinned: roads can be closed by a gate, the squares are the same on both sides of the wire, a raise counts from its
/// moment, and a realm on today's rules is as it was.
/// </summary>
public class BuildingRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);

    private static WorldRegionData Land(string id = "r0", int tier = 1)
    {
        var region = TestWorld.OwnedBy(TestIds.Player, id, tier);
        region.RuleSet = WorldRuleSets.Bases;
        return region;
    }

    private static BuildGrid Grid(WorldRegionData region) => BuildGrid.For(region, _ => true);

    private static BuiltPiece Piece(BuildKind kind, int level = 1, int x = 0, int y = 0) =>
        new() { Id = 1, Kind = kind, X = x, Y = y, Level = level, Paid = BuildingRules.PriceOf(kind) };

    // ------------------------------------------------ the squares

    [Fact]
    public void TheKeepAndTheSites_AreKeptClear_AndRoadsRunBetween()
    {
        for (int i = 0; i < 40; i++)
        {
            var region = Land("r" + i, 1 + (i % 4));
            var grid = Grid(region);
            Assert.All(BuildGrid.KeepSquares(grid.KeepDoor), s => Assert.Equal(BuildGround.Blocked, grid.GroundAt(s.X, s.Y)));
            foreach (var site in RegionGenerator.Generate(region).Sites)
            {
                var middle = BuildGrid.MiddleOf(site.Cell);
                Assert.Equal(BuildGround.Blocked, grid.GroundAt(middle.X, middle.Y));
            }
            Assert.Equal(BuildGround.Blocked, grid.GroundAt(0, 20));
            Assert.Equal(BuildGround.Blocked, grid.GroundAt(-1, 20));

            int open = 0, road = 0;
            for (int y = 0; y < BuildGrid.Height; y++)
                for (int x = 0; x < BuildGrid.Width; x++)
                {
                    if (grid.GroundAt(x, y) == BuildGround.Open) open++;
                    if (grid.GroundAt(x, y) == BuildGround.Road) road++;
                }
            Assert.True(open > 800, $"r{i}: only {open} open squares");
            Assert.True(road > 40, $"r{i}: only {road} road squares");
        }
    }

    [Fact]
    public void Dressing_MayStandOnARoad_AndAGateTakesItsPlace()
    {
        var grid = Grid(Land());
        var road = (from y in Enumerable.Range(0, BuildGrid.Height) from x in Enumerable.Range(0, BuildGrid.Width - 1)
                    where grid.GroundAt(x, y) == BuildGround.Road && grid.GroundAt(x + 1, y) == BuildGround.Road select (X: x, Y: y)).First();
        var none = BuildingRules.Standing(new List<BuiltPiece>());
        foreach (var info in BuildingRules.All.Where(i => i.IsDressing))
        {
            Assert.Null(BuildingRules.Refuses(grid, none, info.Kind, road.X, road.Y, false, out _));
            Assert.False(info.CanRise || info.Fights);
            Assert.Equal(1, info.Length);
        }
        Assert.NotNull(BuildingRules.Refuses(grid, none, BuildKind.Palisade, road.X, road.Y, false, out _));
        var path = Piece(BuildKind.Path, 1, road.X, road.Y);
        Assert.Null(BuildingRules.Refuses(grid, BuildingRules.Standing(new[] { path }), BuildKind.Gate, road.X, road.Y, false, out var gone));
        Assert.Equal(new[] { path }, gone);
    }

    /// <summary>The client works the same squares out by itself. Its EditMode test pins this very number.</summary>
    [Fact]
    public void TheSquares_AreTheSameOnBothSidesOfTheWire()
    {
        Assert.Equal(GridPrint, PrintOf(40));
    }

    internal const uint GridPrint = 355705022;

    internal static uint PrintOf(int regions)
    {
        uint hash = 2166136261;
        for (int i = 0; i < regions; i++)
        {
            var region = new WorldRegionData { RegionId = "r" + i, Seed = 1000 + (i * 7919), Tier = 1 + (i % 4), Biome = (BiomeType)(i % 5), RuleSet = WorldRuleSets.Bases };
            var grid = BuildGrid.For(region, hex => (hex.Q + (2 * hex.R) + i) % 3 != 0);
            for (int y = 0; y < BuildGrid.Height; y++)
                for (int x = 0; x < BuildGrid.Width; x++) hash = (hash ^ (uint)grid.GroundAt(x, y)) * 16777619;
        }
        return hash;
    }

    // ------------------------------------------------ where it may stand

    private static (BuildGrid Grid, GridCell Open, GridCell Road) Squares()
    {
        var grid = Grid(Land());
        GridCell? open = null, road = null;
        for (int y = 0; y < BuildGrid.Height; y++)
            for (int x = 0; x < BuildGrid.Width - 3; x++)
            {
                bool Is(int dx, BuildGround ground) => grid.GroundAt(x + dx, y) == ground;
                if (open == null && Is(0, BuildGround.Open) && Is(1, BuildGround.Open) && Is(2, BuildGround.Open)) open = new GridCell(x, y);
                if (road == null && Is(0, BuildGround.Road) && Is(1, BuildGround.Open)) road = new GridCell(x, y);
            }
        return (grid, open!.Value, road!.Value);
    }

    [Fact]
    public void OnlyGatesAndTraps_StandOnTheRoad()
    {
        var (grid, open, road) = Squares();
        var none = new Dictionary<GridCell, BuiltPiece>();
        string? At(BuildKind kind, GridCell at) => BuildingRules.Refuses(grid, none, kind, at.X, at.Y, false, out _);

        Assert.All(BuildingRules.All, info => Assert.Null(At(info.Kind, open)));
        Assert.Null(At(BuildKind.Gate, road));
        Assert.Null(At(BuildKind.Spikes, road));
        Assert.NotNull(At(BuildKind.Palisade, road));
        Assert.NotNull(At(BuildKind.ArcherTower, road));
        Assert.NotNull(At(BuildKind.Palisade, grid.KeepDoor));
        Assert.NotNull(At((BuildKind)99, open));
    }

    [Fact]
    public void AWallGivesWayToAnotherWall_AndAGateOnlyWhole()
    {
        var (grid, at, _) = Squares();
        IReadOnlyDictionary<GridCell, BuiltPiece> On(params BuiltPiece[] pieces) => BuildingRules.Standing(pieces);
        bool Goes(IReadOnlyDictionary<GridCell, BuiltPiece> standing, BuildKind kind, int dx = 0, BuiltPiece? moving = null) =>
            BuildingRules.Refuses(grid, standing, kind, at.X + dx, at.Y, false, out _, moving) == null;

        var wall = Piece(BuildKind.Palisade, 1, at.X, at.Y);
        Assert.True(Goes(On(wall), BuildKind.StoneWall));
        Assert.True(Goes(On(wall), BuildKind.Gate));
        Assert.False(Goes(On(wall), BuildKind.Palisade));
        Assert.False(Goes(On(wall), BuildKind.ArcherTower));
        // A move takes nobody's place, but may overlap the piece itself.
        Assert.False(Goes(On(wall), BuildKind.StoneWall, moving: Piece(BuildKind.StoneWall)));

        var gate = Piece(BuildKind.Gate, 1, at.X, at.Y);
        Assert.True(Goes(On(gate), BuildKind.StoneGate));
        Assert.False(Goes(On(gate), BuildKind.StoneGate, dx: 1));
        Assert.False(Goes(On(gate), BuildKind.StoneWall));
        Assert.True(Goes(On(gate), BuildKind.Gate, dx: 1, moving: gate));
    }

    // ------------------------------------------------ what it comes to

    [Fact]
    public void RaisingMendingAndTakingDown_ArePricedByTheList_AndGiveBackWhatWasPaid()
    {
        Assert.Equal(new Dictionary<string, int> { ["Timber"] = 40, ["Stone"] = 20 }, BuildingRules.CostToRaise(BuildKind.ArcherTower, 2));
        Assert.Equal(new Dictionary<string, int> { ["Timber"] = 80, ["Stone"] = 40 }, BuildingRules.CostToRaise(BuildKind.ArcherTower, 3));

        var tower = Piece(BuildKind.ArcherTower, level: 3);
        Assert.Equal(new Dictionary<string, int> { ["Timber"] = 40, ["Stone"] = 20 }, BuildingRules.CostToMend(tower, Now));
        Assert.Equal(new Dictionary<string, int> { ["Timber"] = 20, ["Stone"] = 10 }, BuildingRules.Returned(tower));

        // Mended by its worth, not by what was paid.
        tower.Paid = new Dictionary<string, int>();
        Assert.Empty(BuildingRules.Returned(tower));
        Assert.Equal(40, BuildingRules.CostToMend(tower, Now)["Timber"]);
    }

    [Fact]
    public void ARaise_CountsFromItsMoment()
    {
        var tower = Piece(BuildKind.ArcherTower, level: 2);
        tower.LevelFromUtcTicks = Now.AddMinutes(10).Ticks;

        Assert.Equal(1, BuildingRules.LevelAt(tower, Now));
        Assert.Equal(Now.AddMinutes(10), BuildingRules.NextDone(new[] { tower }, Now));
        Assert.Equal(2, BuildingRules.LevelAt(tower, Now.AddMinutes(10)));
        // What stood earlier can still be told once it is done.
        Assert.Equal(1, BuildingRules.LevelAt(tower, Now.AddMinutes(9)));
    }

    // ------------------------------------------------ the rating

    [Fact]
    public void TheRating_LeavesOutWhatIsBroken_AndWallsCountNoMoreThanWhatStandsBehindThem()
    {
        var walls = Enumerable.Range(0, 100).Select(_ => Piece(BuildKind.Palisade)).ToList();
        var tower = Piece(BuildKind.ArcherTower);
        Assert.Equal(0, DefenceRules.Built(walls, 1, Now));
        Assert.Equal(75, DefenceRules.Built(new[] { tower }, 1, Now));
        Assert.Equal(150, DefenceRules.Built(walls.Append(tower), 1, Now));
        Assert.Equal(300, DefenceRules.Built(new[] { tower }, 4, Now));
        Assert.Equal(135, DefenceRules.Built(new[] { Piece(BuildKind.ArcherTower, 2) }, 1, Now));
        tower.BrokenAtUtcTicks = Now.Ticks;
        Assert.Equal(0, DefenceRules.Built(new[] { tower }, 1, Now));
    }

    [Fact]
    public void WhatIsBuilt_CountsInEveryHold_AndIsNotCalledGarrison()
    {
        var region = Land();
        var all = new[] { region };
        var bare = RegionHoldCalculator.AssessRegion(region, all, 0, DateTime.UtcNow);
        long bareHorde = HordeReturnRules.Hold(region, all, 0, DateTime.UtcNow);
        region.Built = 400;
        var built = RegionHoldCalculator.AssessRegion(region, all, 0, DateTime.UtcNow);

        Assert.True(built.Hold > bare.Hold);
        Assert.True(HordeReturnRules.Hold(region, all, 0, DateTime.UtcNow) > bareHorde);
        Assert.Equal(bare.GarrisonPower, built.GarrisonPower);
        Assert.Equal(400, built.Built);
    }

    // ------------------------------------------------ the Keep

    [Fact]
    public void TheKeepRisesInMinutes_OnlyInABasesRealm()
    {
        var land = Land();
        Assert.Equal(new[] { 10, 30, 60, 120 }, Enumerable.Range(2, 4).Select(l => (int)FortifyRules.DurationFor(land, l).TotalMinutes));
        land.RuleSet = WorldRuleSets.Today;
        Assert.All(Enumerable.Range(1, 5), l => Assert.Equal(FortifyRules.Duration, FortifyRules.DurationFor(land, l)));
    }

    [Fact]
    public void EachKind_WaitsForItsKeep()
    {
        var land = Land();
        land.Entrenchment = 1;
        Assert.Null(BuildingRules.Locked(BuildKind.ArcherTower, land));
        Assert.Contains("Keep to level II", BuildingRules.Locked(BuildKind.StoneWall, land));
        land.Entrenchment = 3;
        Assert.All(BuildingRules.All, info => Assert.Null(BuildingRules.Locked(info.Kind, land)));
    }

    [Fact]
    public void OverrunLand_IsNotFortified_InABasesRealmOnly()
    {
        var land = Land();
        land.Entrenchment = 1;
        land.Horde = HordeRules.NewHorde(1);
        Assert.Equal(FortifyRefusal.Overrun, FortifyRules.Check(land, TestIds.Player, false));
        land.RuleSet = WorldRuleSets.Today;
        Assert.Equal(FortifyRefusal.None, FortifyRules.Check(land, TestIds.Player, false));
    }
}
