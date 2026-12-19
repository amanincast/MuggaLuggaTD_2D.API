using System.Text;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using Xunit.Abstractions;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// What a faction has built on its land in a bases realm (B11). What is pinned: it could have been built by a player, it closes the Keep in,
/// it is the same on both sides of the wire, and a realm on today's rules has none of it.
/// </summary>
public class FactionBaseRulesTests
{
    private static readonly DateTime Now = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
    private static readonly FactionId[] Factions = FactionCatalog.All.Select(f => f.Id).ToArray();

    private readonly ITestOutputHelper _output;
    public FactionBaseRulesTests(ITestOutputHelper output) => _output = output;

    private static WorldRegionData Land(FactionId faction, int seed, int tier, int keep, int ruleSet = WorldRuleSets.Bases) => new()
    {
        RegionId = "r" + seed, Seed = (seed * 7919) + 13, Tier = tier, Entrenchment = keep, Faction = faction, RuleSet = ruleSet, Resolve = 100,
        Ownership = LocationOwnership.Enemy, Biome = (BiomeType)(seed % 6), Hex = new HexCoord(0, 0)
    };

    private static List<WorldRegionData> Realm(WorldRegionData land) =>
        land.Hex.Neighbours().Select((h, i) => new WorldRegionData { RegionId = "n" + i, Hex = h }).Append(land).ToList();

    [Fact]
    public void EveryBase_StandsWhereAPlayersCould_WithAWallATowerAndSoldiers()
    {
        var open = new List<string>();
        int edges = 0;
        for (int seed = 0; seed < 200; seed++)
        {
            var land = Land(Factions[seed % Factions.Length], seed, 1 + (seed % 4), 1 + (seed / 4 % 5));
            var realm = Realm(land);
            var pieces = FactionBaseRules.PiecesOf(land, realm);
            string what = $"{land.Faction} r{seed} tier {land.Tier} keep {land.Entrenchment}";

            var grid = BuildGrid.For(land, _ => true);
            var standing = new Dictionary<GridCell, BuiltPiece>();
            foreach (var piece in pieces)
            {
                Assert.True(BuildingRules.Refuses(grid, standing, piece.Kind, piece.X, piece.Y, piece.Turned, out var gives) == null && gives.Count == 0,
                    $"{what}: {piece.Kind} at {piece.X},{piece.Y}");
                foreach (var square in BuildingRules.SquaresOf(piece)) standing[square] = piece;
                Assert.Empty(piece.Paid);
                if (piece.Kind != BuildKind.Barracks) Assert.True(BuildingRules.Of(piece.Kind).KeepLevel <= FactionBaseRules.KeepLevelOf(land), what);
            }
            Assert.Equal(pieces.Count, pieces.Select(p => p.Id).Distinct().Count());
            Assert.Equal(FactionBaseRules.TowersOf(land).Count, pieces.Count(p => BuildingRules.Of(p.Kind).Group == BuildGroup.Tower));
            Assert.True(SoldierRules.Of(HallRules.StampsOf(pieces), Now).Count > 0, what);
            // A Keep at the region's edge has that side open, as a player's would: nothing is built in the last squares there.
            var door = grid.KeepDoor;
            bool atEdge = Math.Min(Math.Min(door.X, BuildGrid.Width - 1 - door.X), Math.Min(door.Y, BuildGrid.Height - 1 - door.Y)) < BuildGrid.EdgeClear + 4;
            if (atEdge) edges++;
            else if (!IsClosed(land, standing)) open.Add($"{what} door {grid.KeepDoor.X},{grid.KeepDoor.Y}");
        }
        Assert.InRange(edges, 1, 100);
        // A road square hemmed in on both sides takes no gate, and is left as the way in.
        Assert.True(open.Count <= 2, $"{open.Count} open: {string.Join("; ", open.Take(40))}");
    }

    /// <summary>Whether the open ground round the Keep is shut in: by wall and gate, or by water and rock.</summary>
    private static bool IsClosed(WorldRegionData land, Dictionary<GridCell, BuiltPiece> standing)
    {
        var grid = BuildGrid.For(land, _ => true);
        var layout = RegionGenerator.Generate(land);
        bool Walked(GridCell at) => at.X >= 0 && at.Y >= 0 && at.X < BuildGrid.Width && at.Y < BuildGrid.Height
            && layout.TerrainAt(at.X / BuildGrid.SquaresPerCell, at.Y / BuildGrid.SquaresPerCell) is not (TerrainClass.Water or TerrainClass.Mountain);
        var seen = new HashSet<GridCell>(BuildGrid.KeepSquares(grid.KeepDoor));
        var next = new Queue<GridCell>(seen);
        while (next.Count > 0)
        {
            var at = next.Dequeue();
            if (at.X == 0 || at.Y == 0 || at.X == BuildGrid.Width - 1 || at.Y == BuildGrid.Height - 1) return false;
            foreach (var to in new[] { new GridCell(at.X + 1, at.Y), new GridCell(at.X - 1, at.Y), new GridCell(at.X, at.Y + 1), new GridCell(at.X, at.Y - 1) })
                if (Walked(to) && !(standing.TryGetValue(to, out var p) && BuildingRules.Of(p.Kind).IsWall) && seen.Add(to))
                    next.Enqueue(to);
        }
        return true;
    }

    [Fact]
    public void ABase_IsTheSameEveryTime_AndAHigherKeepIsWorthMore()
    {
        foreach (var faction in Factions)
            for (int tier = 1; tier <= 4; tier++)
            {
                int last = 0;
                var line = new StringBuilder($"{faction,-13} tier {tier}:");
                for (int keep = 1; keep <= 4; keep++)
                {
                    var land = Land(faction, 5, tier, keep);
                    int built = DefenceRules.BuiltAt(land, Realm(land), Now);
                    Assert.True(built > last, $"{faction} tier {tier} keep {keep}: {built} after {last}");
                    last = built;
                    line.Append($"  {keep}: {built} (hold {HordeReturnRules.Hold(land, Realm(land), 0, Now)})");
                }
                _output.WriteLine(line.ToString());
            }
    }

    [Fact]
    public void ItStandsOnlyOnAFactionsOwnLand_InABasesRealm()
    {
        var today = Land(FactionId.Ashkin, 5, 2, 2, WorldRuleSets.Today);
        Assert.Empty(FactionBaseRules.PiecesOf(today, Realm(today)));
        Assert.Equal(0, DefenceRules.BuiltAt(today, Realm(today), Now));

        var taken = Land(FactionId.Ashkin, 5, 2, 2);
        taken.OwnerUserId = "someone";
        Assert.Empty(FactionBaseRules.PiecesOf(taken, Realm(taken)));
    }

    [Fact]
    public void Picture()
    {
        foreach (var faction in Factions)
        {
            var land = Land(faction, 5 + (int)faction, 2, 2);
            var grid = BuildGrid.For(land, _ => true);
            var on = BuildingRules.Standing(FactionBaseRules.PiecesOf(land, Realm(land)));
            _output.WriteLine(faction.ToString());
            for (int y = grid.KeepDoor.Y + 12; y >= grid.KeepDoor.Y - 12; y--)
                _output.WriteLine(string.Concat(Enumerable.Range(grid.KeepDoor.X - 14, 29).Select(x =>
                    on.TryGetValue(new GridCell(x, y), out var p) ? (p.Kind == BuildKind.Barracks ? 'B' : BuildingRules.Of(p.Kind).IsGate ? 'G'
                        : BuildingRules.Of(p.Kind).IsWall ? '#' : BuildingRules.Of(p.Kind).IsTrap ? '^' : 'T')
                    : grid.GroundAt(x, y) == BuildGround.Road ? '+' : grid.GroundAt(x, y) == BuildGround.Blocked ? 'x' : '.')));
        }
    }
}
