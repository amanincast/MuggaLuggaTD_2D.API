using System.Text;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// The Riftborn's roads (design riftborn-world §5, §6.1): their ids, and the land both sides make from a seed. A region whose
/// seat can't be walked to can't be freed, so the ground is checked over many seeds.
/// </summary>
public class RiftbornRoadTests
{
    private const string Realm = "7F1C2A52-8D0B-4C54-9C39-0D3A4C1E55AA";

    private static IEnumerable<WorldRegionData> Many(int seasons = 40) =>
        from season in Enumerable.Range(1, seasons)
        from road in Enumerable.Range(1, RiftbornWorldRules.Roads)
        from region in Enumerable.Range(1, RiftbornWorldRules.RegionsPerRoad)
        select RiftbornWorldRules.RoadRegion(Realm, season, road, region);

    [Fact]
    public void ARegionsIdHoldsItsRoad_AndItsPlacesBelongToIt()
    {
        string id = RiftbornWorldRules.RegionId(2, 5);
        Assert.Equal("world:riftborn:r2-5", id);
        Assert.True(RiftbornWorldRules.TryParseRegion(id, out int road, out int region));
        Assert.Equal((2, 5), (road, region));

        Assert.Equal(id, SiteSpec.RegionIdOf(id + ":3"));
        Assert.True(RiftbornWorldRules.IsRoadPlace(id + ":3"));
        Assert.True(OtherWorldRules.TryParse(id + ":3", out var world));
        Assert.Equal(OtherWorld.Riftborn, world);
        Assert.Equal(3, OtherWorldRules.PlaceOf(id + ":3"));
        Assert.Null(OtherWorldRules.PlaceOf(id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("r2-5")]
    [InlineData("world:earth:3")]
    [InlineData("world:riftborn")]
    [InlineData("world:riftborn:1")]          // the gate's first place
    [InlineData("world:riftborn:sovereign")]
    [InlineData("world:riftborn:r0-1")]
    [InlineData("world:riftborn:r7-1")]
    [InlineData("world:riftborn:r1-0")]
    [InlineData("world:riftborn:r1-7")]
    [InlineData("world:riftborn:r1-3:0")]
    [InlineData("world:riftborn:r01-3")]
    [InlineData("world:riftborn:r1-3 ")]
    [InlineData("world:riftborn:r1_3")]
    [InlineData("WORLD:riftborn:r1-3")]
    public void NothingElseIsARoadRegion(string? id) => Assert.False(RiftbornWorldRules.IsRoadRegion(id));

    [Fact]
    public void TheRoadsGrowHarderInward() =>
        Assert.Equal(new[] { 5, 5, 6, 6, 7, 7 }, Enumerable.Range(1, 6).Select(RiftbornWorldRules.TierOf));

    [Fact]
    public void EveryPlayerOfARealm_WalksTheSameLand_AndASeasonBringsAnother()
    {
        var one = RiftbornWorldRules.RoadRegion(Realm, 4, 1, 3);
        var same = RiftbornWorldRules.RoadRegion(Realm.ToLowerInvariant(), 4, 1, 3);
        Assert.Equal((one.Seed, one.Biome, one.Tier), (same.Seed, same.Biome, same.Tier));

        Assert.NotEqual(one.Seed, RiftbornWorldRules.RoadRegion(Realm, 5, 1, 3).Seed);
        Assert.NotEqual(one.Seed, RiftbornWorldRules.RoadRegion("another", 4, 1, 3).Seed);
        Assert.Equal(36, Many(1).Select(r => r.Seed).Distinct().Count());
        Assert.Null(one.OwnerUserId);
        Assert.Equal(Enum.GetValues<BiomeType>().Length, Many().Select(r => r.Biome).Distinct().Count());
    }

    [Fact]
    public void EveryRegionHasItsSeatAndThreeHeldPlaces()
    {
        var kinds = new HashSet<LocationType>();
        foreach (var region in Many())
        {
            var layout = RegionGenerator.Generate(region);
            Assert.Equal(Enumerable.Range(0, 4).Select(i => $"{region.RegionId}:{i}"), layout.Sites.Select(s => s.SiteId));
            Assert.Equal(LocationType.Portal, layout.Sites[RiftbornWorldRules.SeatIndex].Type);
            var held = layout.Sites.Skip(1).Select(s => s.Type).ToList();
            Assert.Equal(3, held.Distinct().Count());
            kinds.UnionWith(held);
            foreach (var site in layout.Sites)
            {
                Assert.Equal(TerrainClass.Land, layout.TerrainAt(site.Cell));
                Assert.Equal(RiftbornWorldRules.WaveTier, site.Tier);
                Assert.Equal(RiftbornWorldRules.StrengthOf(region.Tier).Level, site.Level);
            }
        }
        Assert.Equal(new[] { LocationType.Outpost, LocationType.Dungeon, LocationType.Ruin, LocationType.Camp }.ToHashSet(), kinds);
    }

    /// <summary>Every place is reached from the way in over ground two cells wide, the places stand apart, and the seat is far off.</summary>
    [Fact]
    public void EveryPlaceCanBeWalkedTo()
    {
        foreach (var region in Many())
        {
            var layout = RegionGenerator.Generate(region);
            string at = $"{region.Biome} seed {region.Seed}";
            var entrance = Assert.NotNull(layout.Entrance);
            Assert.Equal(TerrainClass.Land, layout.TerrainAt(entrance));

            var reached = WideGroundFrom(layout, entrance);
            foreach (var site in layout.Sites)
            {
                Assert.True(reached.Contains(site.Cell), $"{at}: {site.SiteId} is cut off");
                foreach (var other in layout.Sites)
                    Assert.True(site == other || Distance(site.Cell, other.Cell) >= 4, $"{at}: {site.SiteId} and {other.SiteId} crowd each other");
                Assert.True(Distance(site.Cell, entrance) >= 2.8, $"{at}: {site.SiteId} stands at the way in");
            }
            Assert.True(layout.Sites[0].Cell.X - entrance.X >= 8, $"{at}: the seat stands by the way in");
        }
    }

    /// <summary>Generated ground is rarely this bad, but a region that can't be finished is a road that can't be.</summary>
    [Fact]
    public void AnySeedAndAnyGround_HasItsFourPlaces()
    {
        foreach (var biome in Enum.GetValues<BiomeType>())
            for (int seed = 0; seed < 3000; seed++)
                Assert.Equal(4, RegionGenerator.Generate("world:riftborn:r1-1", unchecked(seed * 7919 * 104729), biome, 5).Sites.Count);
    }

    /// <summary>Both sides make this land from the seed alone, so it may not move while a season runs on it.</summary>
    [Fact]
    public void ARoadsLandNeverMoves()
    {
        ulong hash = 14695981039346656037UL;
        void Add(string text) { foreach (byte b in Encoding.UTF8.GetBytes(text)) { hash ^= b; hash *= 1099511628211UL; } }
        foreach (var region in Many(3))
        {
            var layout = RegionGenerator.Generate(region);
            Add($"{region.Seed},{(int)region.Biome},{region.Tier},{layout.Entrance}");
            for (int y = 0; y < layout.Height; y++)
            for (int x = 0; x < layout.Width; x++) Add(((int)layout.TerrainAt(x, y)).ToString());
            foreach (var s in layout.Sites) Add($"|{s.SiteId},{(int)s.Type},{s.Cell.X},{s.Cell.Y},{s.Tier},{s.Level}");
        }
        Assert.Equal("a979dc7f125f5a41", hash.ToString("x16"));
    }

    [Fact]
    public void AHomeRegionHasNoWayIn() => Assert.Null(RegionGenerator.Generate("r1", 7, BiomeType.Forest, 3).Entrance);

    [Fact]
    public void TheSeatOpensOnceTheOtherThreeAreFree()
    {
        Assert.Equal(3, RiftbornWorldRules.LeftBeforeSeat(0));
        Assert.False(RiftbornWorldRules.SeatOpen(0b0110));
        Assert.False(RiftbornWorldRules.SeatOpen(0b0111));   // the seat's own bit is not one of the three
        Assert.True(RiftbornWorldRules.SeatOpen(0b1110));

        Assert.True(RiftbornWorldRules.IsHeld(0b1110, RiftbornWorldRules.SeatIndex));
        Assert.False(RiftbornWorldRules.IsHeld(0b1110, 1));
        Assert.False(RiftbornWorldRules.IsHeld(0, 4));
        Assert.False(RiftbornWorldRules.IsHeld(0, -1));
    }

    private static double Distance(GridCell a, GridCell b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));

    /// <summary>The cells a 2x2 walker covers from <paramref name="from"/>, over land and forest.</summary>
    private static HashSet<GridCell> WideGroundFrom(RegionLayout layout, GridCell from)
    {
        bool Dry(int x, int y) => layout.TerrainAt(x, y) is TerrainClass.Land or TerrainClass.Forest;
        bool Fits(int x, int y) => Dry(x, y) && Dry(x + 1, y) && Dry(x, y + 1) && Dry(x + 1, y + 1);
        var seen = new HashSet<(int X, int Y)>();
        var open = new Queue<(int X, int Y)>();
        void Try(int x, int y) { if (Fits(x, y) && seen.Add((x, y))) open.Enqueue((x, y)); }
        for (int dx = -1; dx <= 0; dx++) for (int dy = -1; dy <= 0; dy++) Try(from.X + dx, from.Y + dy);
        while (open.Count > 0)
        {
            var (x, y) = open.Dequeue();
            Try(x - 1, y); Try(x + 1, y); Try(x, y - 1); Try(x, y + 1);
        }
        return seen.SelectMany(s => new[] { new GridCell(s.X, s.Y), new GridCell(s.X + 1, s.Y), new GridCell(s.X, s.Y + 1), new GridCell(s.X + 1, s.Y + 1) }).ToHashSet();
    }
}
