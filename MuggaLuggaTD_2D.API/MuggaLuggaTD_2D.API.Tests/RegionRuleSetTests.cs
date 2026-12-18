using System.Text;
using System.Text.Json.Nodes;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// The rule set a region is played by (bases, docs/design/bases.md §8). Set 1 is every world made before bases, and its
/// layouts may never move: overrides are keyed by site id.
/// </summary>
public class RegionRuleSetTests
{
    /// <summary>FNV-1a over everything a layout says: its ground, then each site's id, kind, cell, tier and level.</summary>
    private static string Fingerprint(IEnumerable<RegionLayout> layouts)
    {
        ulong hash = 14695981039346656037UL;
        void Add(string text) { foreach (byte b in Encoding.UTF8.GetBytes(text)) { hash ^= b; hash *= 1099511628211UL; } }
        foreach (var layout in layouts)
        {
            for (int y = 0; y < layout.Height; y++)
            for (int x = 0; x < layout.Width; x++) Add(((int)layout.TerrainAt(x, y)).ToString());
            foreach (var s in layout.Sites) Add($"|{s.SiteId},{(int)s.Type},{s.Cell.X},{s.Cell.Y},{s.Tier},{s.Level}");
        }
        return hash.ToString("x16");
    }

    private static IEnumerable<(BiomeType Biome, int Tier, int Seed)> Samples() =>
        from biome in Enum.GetValues<BiomeType>()
        from tier in Enumerable.Range(1, 4)
        from i in Enumerable.Range(0, 40)
        select (biome, tier, unchecked(i * 7919 * 104729 + tier));

    private static RegionLayout Layout((BiomeType Biome, int Tier, int Seed) s, int ruleSet = WorldRuleSets.Today) =>
        RegionGenerator.Generate("r1", s.Seed, s.Biome, s.Tier, ruleSet);

    /// <summary>Taken from the generator as it stood before rule sets (main 68e4126). If this fails, every live realm's sites moved.</summary>
    [Fact]
    public void Todays_layouts_never_move()
    {
        Assert.Equal("5484b79db8ec95c0", Fingerprint(Samples().Select(s => RegionGenerator.Generate("r1", s.Seed, s.Biome, s.Tier))));
    }

    [Fact]
    public void A_bases_region_has_one_village_and_no_resource_sites()
    {
        foreach (var s in Samples())
        {
            var sites = Layout(s, WorldRuleSets.Bases).Sites;
            Assert.Equal(1, sites.Count(x => x.Type == LocationType.Castle));
            Assert.Equal(1, sites.Count(x => x.Type == LocationType.NeutralHome));
            Assert.DoesNotContain(sites, x => x.Type == LocationType.ResourceNode);
            Assert.Equal(sites.Count, sites.Select(x => x.SiteId).Distinct().Count());
        }
    }

    [Fact]
    public void Both_sets_share_the_ground_and_the_places_to_fight()
    {
        foreach (var s in Samples())
        {
            RegionLayout today = Layout(s), bases = Layout(s, WorldRuleSets.Bases);
            for (int y = 0; y < today.Height; y++)
            for (int x = 0; x < today.Width; x++) Assert.Equal(today.TerrainAt(x, y), bases.TerrainAt(x, y));
            foreach (var type in new[] { LocationType.Dungeon, LocationType.Portal, LocationType.Ruin, LocationType.Camp })
                Assert.True(bases.Sites.Count(x => x.Type == type) >= today.Sites.Count(x => x.Type == type), $"{s}: fewer of {type}");
        }
    }

    [Fact]
    public void A_region_is_generated_by_the_rules_it_carries()
    {
        var region = TestWorld.Region("r3", tier: 3);
        Assert.Contains(RegionGenerator.Generate(region).Sites, x => x.Type == LocationType.ResourceNode);
        region.RuleSet = WorldRuleSets.Bases;
        Assert.DoesNotContain(RegionGenerator.Generate(region).Sites, x => x.Type == LocationType.ResourceNode);
    }

    [Fact]
    public void The_blob_carries_the_rules_and_old_clients_are_warned_off()
    {
        var region = TestWorld.Region("r3");
        region.RuleSet = WorldRuleSets.Bases;
        var world = TestWorld.RoundTrip(WorldRegionBlob.BuildWorld(7, new[] { region }));

        Assert.Equal(WorldRegionBlob.BasesFormatVersion, WorldRegionBlob.GetFormatVersion(world));
        Assert.True(WorldRegionBlob.IsRegionWorld(world));
        Assert.True(WorldRuleSets.IsBases(TestWorld.ReadRegion(world, "r3")));
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"RuleSet\":1")]
    [InlineData(",\"RuleSet\":9")]
    public void A_region_that_names_no_known_rules_plays_by_todays(string field)
    {
        var region = WorldRegionBlob.ReadRegion(JsonNode.Parse("{\"RegionId\":\"r1\",\"Seed\":4" + field + "}")!);
        Assert.Equal(WorldRuleSets.Today, region.RuleSet);
    }

    [Fact]
    public void A_world_of_today_is_written_as_it_always_was()
    {
        var world = WorldRegionBlob.BuildWorld(7, new[] { TestWorld.Region("r3") });
        Assert.Equal(WorldRegionBlob.CurrentFormatVersion, WorldRegionBlob.GetFormatVersion(world));
        Assert.Null(WorldRegionBlob.FindRegion(world, "r3")!["RuleSet"]);
    }

    /// <summary>D1: overrun land has only enemy places. The village is there once the land is cleansed, and it was never one to free.</summary>
    [Theory]
    [InlineData(WorldRuleSets.Today)]
    [InlineData(WorldRuleSets.Bases)]
    public void A_bases_village_returns_with_the_land(int ruleSet)
    {
        bool bases = ruleSet == WorldRuleSets.Bases;
        var region = TestWorld.Region("r3", q: 4, ownership: LocationOwnership.Player, ownerUserId: "u1");   // in the seats' band, not the wild middle
        region.RuleSet = ruleSet;
        region.Horde = HordeRules.NewHorde(1);
        var layout = RegionGenerator.Generate(region);
        var village = layout.Sites.First(s => s.Type == LocationType.NeutralHome);

        Assert.Equal(!bases, HordeRules.IsStanding(region, village));
        Assert.Equal(!bases, HordeRules.IsHeld(region, village));
        Assert.Equal(!bases, HordeRules.HeldSites(layout).Contains(village));
        Assert.Equal(!bases, HordeRules.WhyNotFree(region, layout, village.SiteId, "u1") == null);
        Assert.All(layout.Sites.Where(s => s.Type != LocationType.NeutralHome), s => Assert.True(HordeRules.IsStanding(region, s)));

        foreach (var site in HordeRules.HeldSites(layout)) region.Horde.Freed.Add(site.SiteId);
        foreach (var pack in HordeRules.PacksOf(region, layout)) region.Horde.Broken.Add(pack.Id);
        Assert.Equal(HordeRules.Total(region, layout), HordeRules.FreedCount(region, layout));
        Assert.Equal(0, HordeRules.LeftBeforeLair(region, layout));

        region.Horde.ReclaimedAtUtcTicks = 1;
        Assert.True(HordeRules.IsStanding(region, village));
        Assert.Equal(layout.Sites, HordeRules.StandingSites(region, layout));

        region.Horde = HordeRules.NewHorde(1);   // the horde comes back to neglected land, and the village goes again
        Assert.Equal(!bases, HordeRules.IsStanding(region, village));
    }

    [Fact]
    public void A_company_never_halts_at_a_village_that_is_not_there()
    {
        var region = TestWorld.Region("r3", q: 4, ownership: LocationOwnership.Player, ownerUserId: "u1");   // in the seats' band, not the wild middle
        region.RuleSet = WorldRuleSets.Bases;
        var layout = RegionGenerator.Generate(region);
        var village = layout.Sites.First(s => s.Type == LocationType.NeutralHome);

        Assert.Equal(village, TravelRules.HaltSite(layout, village.Cell, "", region));
        region.Horde = HordeRules.NewHorde(1);
        Assert.NotEqual(village, TravelRules.HaltSite(layout, village.Cell, "", region));
    }

    [Fact]
    public void Nobody_asks_for_an_escort_to_or_from_a_village_that_is_not_there()
    {
        WorldRegionData Land(string id, int q)
        {
            var r = TestWorld.Region(id, q: q, ownership: LocationOwnership.Player, ownerUserId: "u1");
            r.RuleSet = WorldRuleSets.Bases;
            return r;
        }
        // In the seats' band (ring 3 on), clear of the wild middle.
        WorldRegionData home = Land("r1", 3), far = Land("r2", 3 + QuestRules.EscortNearest);
        Assert.Single(QuestRules.EscortDestinations(home, new[] { home, far }, "u1"));
        far.Horde = HordeRules.NewHorde(1);
        Assert.Empty(QuestRules.EscortDestinations(home, new[] { home, far }, "u1"));
    }

    /// <summary>The rules over a whole world must hold where no resource site stands: lairs, packs, roads, quests.</summary>
    [Fact]
    public void Every_shared_rule_can_read_a_bases_world()
    {
        var regions = WorldMapGenerator.Generate(4242, new[] { new WorldMapGenerator.PlayerSeat("u1", "One") });
        foreach (var region in regions) { region.RuleSet = WorldRuleSets.Bases; region.Horde = HordeRules.NewWildHorde(region.Tier); }
        foreach (var region in regions)
        {
            var layout = RegionGenerator.Generate(region);
            Assert.Equal(1, layout.Sites.Count(s => HordeRules.IsLair(region, layout, s.SiteId)));
            Assert.NotEmpty(HordeRules.PacksOf(region, layout));
        }
    }
}
