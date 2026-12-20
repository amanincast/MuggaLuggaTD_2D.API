using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// No site is walled off (2026-12-20). A ridge or a lake once ran edge to edge through a few regions in a hundred, with
/// sites on both sides, and a player in Detriot Wallabies could not walk to the lair. The generator now cuts a pass two
/// cells wide after placing the sites, so no site moves and a region that was whole is not touched.
/// </summary>
public class RegionPassTests
{
    private const int Width = RegionGenerator.Width, Height = RegionGenerator.Height;

    private static bool Open(TerrainClass terrain) => terrain != TerrainClass.Water && terrain != TerrainClass.Mountain;

    /// <summary>The four-way body of open ground each cell belongs to; 0 for water and rock.</summary>
    private static int[] Areas(RegionLayout layout)
    {
        var area = new int[Width * Height];
        int next = 0;
        for (int start = 0; start < area.Length; start++)
        {
            if (area[start] != 0 || !Open(layout.TerrainAt(start % Width, start / Width))) continue;
            area[start] = ++next;
            var stack = new Stack<int>();
            stack.Push(start);
            while (stack.Count > 0)
            {
                int cell = stack.Pop();
                int x = cell % Width, y = cell / Width;
                foreach (var (nx, ny) in new[] { (x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1) })
                {
                    if (nx < 0 || ny < 0 || nx >= Width || ny >= Height) continue;
                    int at = (ny * Width) + nx;
                    if (area[at] != 0 || !Open(layout.TerrainAt(nx, ny))) continue;
                    area[at] = next;
                    stack.Push(at);
                }
            }
        }
        return area;
    }

    private static int AreasHoldingSites(RegionLayout layout)
    {
        var area = Areas(layout);
        return layout.Sites.Select(s => area[(s.Cell.Y * Width) + s.Cell.X]).Distinct().Count();
    }

    [Fact]
    public void EveryRegionsSites_StandOnOneBodyOfGround()
    {
        foreach (BiomeType biome in Enum.GetValues(typeof(BiomeType)))
            foreach (var ruleSet in new[] { WorldRuleSets.Today, WorldRuleSets.Bases })
                for (int seed = 1; seed <= 400; seed++)
                {
                    var layout = RegionGenerator.Generate("r" + (seed % 127), seed * 7919, biome, 1 + seed % 4, ruleSet);
                    Assert.True(AreasHoldingSites(layout) == 1, $"{biome} seed {seed * 7919} rules {ruleSet}: a site is walled off");
                }
    }

    /// <summary>Detriot Wallabies r44 before it was reseeded: a ridge from the top edge to the bottom, the lair beyond it.</summary>
    [Fact]
    public void TheWalledRegion_GetsAPass_AndKeepsEverySite()
    {
        var layout = RegionGenerator.Generate("r44", -1582454236, BiomeType.Volcanic, 1, WorldRuleSets.Bases);

        Assert.Equal(1, AreasHoldingSites(layout));
        var expected = new[]
        {
            ("r44:0", LocationType.Castle, 25, 15), ("r44:1", LocationType.Portal, 24, 9), ("r44:2", LocationType.Dungeon, 3, 4),
            ("r44:3", LocationType.Dungeon, 28, 9), ("r44:4", LocationType.NeutralHome, 24, 0), ("r44:5", LocationType.Camp, 18, 1),
            ("r44:6", LocationType.Camp, 19, 10)
        };
        Assert.Equal(expected, layout.Sites.Select(s => (s.SiteId, s.Type, s.Cell.X, s.Cell.Y)).ToArray());

        // The keep can walk to the lair, so the server's floor has a distance and the horde its road and its guard.
        var roads = RegionRoadNetwork.Build(layout, -1582454236);
        Assert.NotNull(WalkRules.CellsBetween(roads, new GridCell(25, 15), new GridCell(3, 4)));
        Assert.Equal("r44:2", HordeRules.LairOf(layout, wild: true)?.SiteId);
        Assert.Contains(HordeRules.Packs(layout, -1582454236, 1, wild: true), p => p.Id == "r44:guard");
    }

    [Fact]
    public void APass_IsTheSameEveryTime_AndUnderEitherRuleSet()
    {
        var once = RegionGenerator.Generate("r44", -1582454236, BiomeType.Volcanic, 1, WorldRuleSets.Bases);
        var again = RegionGenerator.Generate("r44", -1582454236, BiomeType.Volcanic, 1, WorldRuleSets.Bases);
        var today = RegionGenerator.Generate("r44", -1582454236, BiomeType.Volcanic, 1, WorldRuleSets.Today);
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                Assert.Equal(once.TerrainAt(x, y), again.TerrainAt(x, y));
                Assert.Equal(once.TerrainAt(x, y), today.TerrainAt(x, y));
            }
        Assert.Equal(once.Sites.Select(s => (s.SiteId, s.Cell.X, s.Cell.Y)), again.Sites.Select(s => (s.SiteId, s.Cell.X, s.Cell.Y)));
    }

    [Fact]
    public void ThePass_IsTwoCellsWide()
    {
        // A one-cell neck can close on foot once the client rounds the land's edges, so the way from the keep to the lair
        // must run over open 2x2 squares, each sharing a side with the next.
        var layout = RegionGenerator.Generate("r44", -1582454236, BiomeType.Volcanic, 1, WorldRuleSets.Bases);
        var lair = new GridCell(3, 4);
        var keep = new GridCell(25, 15);

        var open = new bool[(Width - 1) * (Height - 1)];
        for (int y = 0; y < Height - 1; y++)
            for (int x = 0; x < Width - 1; x++)
                open[(y * (Width - 1)) + x] = Open(layout.TerrainAt(x, y)) && Open(layout.TerrainAt(x + 1, y))
                    && Open(layout.TerrainAt(x, y + 1)) && Open(layout.TerrainAt(x + 1, y + 1));

        Assert.True(SquaresJoin(open, keep, lair), "no two-wide way from the keep to the lair");
    }

    /// <summary>Whether a chain of open 2x2 squares, each sharing a side with the next, runs from a square at one cell to one at the other.</summary>
    private static bool SquaresJoin(bool[] open, GridCell from, GridCell to)
    {
        int span = Width - 1, rows = Height - 1;
        IEnumerable<int> SquaresAt(GridCell cell)
        {
            for (int y = cell.Y - 1; y <= cell.Y; y++)
                for (int x = cell.X - 1; x <= cell.X; x++)
                    if (x >= 0 && y >= 0 && x < span && y < rows) yield return (y * span) + x;
        }

        var goal = SquaresAt(to).Where(s => open[s]).ToHashSet();
        var seen = new HashSet<int>(SquaresAt(from).Where(s => open[s]));
        var stack = new Stack<int>(seen);
        while (stack.Count > 0)
        {
            int square = stack.Pop();
            if (goal.Contains(square)) return true;
            int x = square % span, y = square / span;
            foreach (var (nx, ny) in new[] { (x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1) })
            {
                if (nx < 0 || ny < 0 || nx >= span || ny >= rows) continue;
                int next = (ny * span) + nx;
                if (open[next] && seen.Add(next)) stack.Push(next);
            }
        }
        return false;
    }
}
