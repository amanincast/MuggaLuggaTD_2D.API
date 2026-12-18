using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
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
/// The new map (bases B2, docs/design/bases.md §3): in a bases world the middle 19 regions are uninhabitable, hard and open,
/// and the seats' band gentle. Every world of today's rules must come out exactly as it always has.
/// </summary>
public class BasesMapTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeGameContent _content = new();

    private GoldService Gold => new(_db, new FakeSessionLog(), NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet => new(_db, new FakeSessionLog(), NullLogger<MaterialWalletService>.Instance);
    private TavernService Tavern => new(_db, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<TavernService>.Instance);
    private ItemLedgerService Items => new(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance);
    private WorldPveService Pve => new(_db, _content, Wallet, Gold, Tavern, NullLogger<WorldPveService>.Instance, Items);

    public void Dispose() => _db.Dispose();

    private static readonly WorldMapGenerator.PlayerSeat[] Three =
    {
        new("u1", "One"), new("u2", "Two"), new("u3", "Three"),
    };

    private static List<WorldRegionData> Bases(int seed = 4242) =>
        WorldMapGenerator.Generate(seed, Three, ruleSet: WorldRuleSets.Bases);

    private static int Ring(WorldRegionData r) => WorldRuleSets.Ring(r.Hex);

    private static bool Touches(WorldRegionData r, List<WorldRegionData> regions) =>
        regions.Any(c => c.IsCapital && HexCoord.Distance(c.Hex, r.Hex) == 1);

    // -----------------------------------------------------------------
    // Today's worlds never move
    // -----------------------------------------------------------------

    /// <summary>FNV-1a over everything the generator decides for a world of today's rules, for twenty seeds.</summary>
    [Fact]
    public void Todays_worlds_come_out_exactly_as_before()
    {
        ulong hash = 14695981039346656037UL;
        void Add(string text) { foreach (byte b in Encoding.UTF8.GetBytes(text)) { hash ^= b; hash *= 1099511628211UL; } }
        for (int seed = 1; seed <= 20; seed++)
        {
            foreach (var r in WorldMapGenerator.Generate(seed * 7919, Three))
                Add($"|{r.RegionId},{r.Hex.Q},{r.Hex.R},{r.Seed},{(int)r.Biome},{r.Tier},{(int)r.Ownership},{r.OwnerUserId},{(int)r.Faction},{r.IsCapital},{r.Entrenchment},{r.RuleSet}");
            Add(string.Join(",", WorldMapGenerator.CastFor(seed * 7919, WorldMapGenerator.Generate(seed * 7919, Three))));
        }
        Assert.Equal("9e36b1a8204a565c", hash.ToString("x16"));
    }

    [Fact]
    public void In_todays_rules_every_region_may_be_held()
    {
        Assert.All(WorldMapGenerator.Generate(4242, Three), r => Assert.True(WorldRuleSets.IsInhabitable(r)));
        Assert.True(WorldRuleSets.IsInhabitable(null!));
    }

    // -----------------------------------------------------------------
    // The map
    // -----------------------------------------------------------------

    [Fact]
    public void The_middle_nineteen_are_uninhabitable_and_hard()
    {
        var regions = Bases();

        Assert.Equal(19, regions.Count(r => !WorldRuleSets.IsInhabitable(r)));
        Assert.All(regions, r => Assert.Equal(WorldRuleSets.Bases, r.RuleSet));
        Assert.All(regions.Where(r => Ring(r) <= 1), r => Assert.Equal(4, r.Tier));
        Assert.All(regions.Where(r => Ring(r) == 2), r => Assert.Equal(3, r.Tier));
        // The rim is 3, but a seat on the band's outer edge softens its neighbours there, as it always has.
        Assert.All(regions.Where(r => Ring(r) == 6), r => Assert.Equal(Touches(r, regions) ? 2 : 3, r.Tier));
        Assert.All(regions.Where(r => Ring(r) is >= 3 and <= 5), r => Assert.InRange(r.Tier, 1, 2));
        Assert.All(regions.Where(r => Ring(r) == 4 && !r.IsCapital), r => Assert.Equal(1, r.Tier));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4242)]
    [InlineData(900001)]
    public void Nobody_is_seated_in_the_middle_and_factions_keep_to_the_rim(int seed)
    {
        var regions = Bases(seed);

        Assert.All(regions.Where(r => !WorldRuleSets.IsInhabitable(r)), r =>
        {
            Assert.False(r.IsCapital);
            Assert.Equal(FactionId.None, r.Faction);
            Assert.Equal(LocationOwnership.Neutral, r.Ownership);
        });
        Assert.All(regions.Where(r => FactionStrengthRules.IsFaction(r.Faction)), r => Assert.Equal(6, Ring(r)));
        Assert.All(regions.Where(r => r.IsCapital), r => Assert.InRange(Ring(r), 3, 5));
        Assert.Equal(3, regions.Count(r => r.IsCapital));
    }

    [Fact]
    public void The_middle_is_never_wild_land_for_a_horde()
    {
        var middle = Bases().Where(r => !WorldRuleSets.IsInhabitable(r)).ToList();
        Assert.All(middle, r => Assert.False(HordeRules.IsWildLand(r)));
        Assert.Contains(Bases(), r => WorldRuleSets.IsInhabitable(r) && HordeRules.IsWildLand(r));
    }

    [Fact]
    public async Task A_new_bases_world_starts_with_its_middle_open()
    {
        var instance = await _db.AddInstanceAsync(TestIds.Owner, "Owner");
        var row = await new WorldProvisioningService(_db, NullLogger<WorldProvisioningService>.Instance)
            .EnsureWorldAsync(instance.Id, WorldRuleSets.Bases);

        var regions = WorldRegionBlob.ReadAllRegions(JsonNode.Parse(row.GameData));
        Assert.All(regions.Where(r => !WorldRuleSets.IsInhabitable(r)), r => Assert.Null(r.Horde));
        Assert.All(regions.Where(r => WorldRuleSets.IsInhabitable(r) && HordeRules.IsWildLand(r)), r => Assert.True(HordeRules.IsWild(r)));
    }

    [Fact]
    public async Task A_late_joiner_is_never_seated_in_the_middle_even_with_the_band_full()
    {
        var instance = await _db.AddInstanceAsync(TestIds.Owner, "Owner");
        var regions = Bases();
        // Fill the band: every seat a faction's, so only the rim and the middle are left.
        foreach (var r in regions.Where(r => WorldMapGenerator.InSettlementBand(r.Hex) && !r.IsCapital))
        { r.Faction = FactionId.Riftborn; r.OwnerDisplayName = "Riftborn"; }
        await _db.AddWorldAsync(instance.Id, WorldRegionBlob.BuildWorld(4242, regions));

        await new WorldProvisioningService(_db, NullLogger<WorldProvisioningService>.Instance).EnsureSeatAsync(instance.Id, "late", "Late");

        var stored = await _db.WorldViewGameData.AsNoTracking().SingleAsync(w => w.GameInstanceId == instance.Id);
        var seat = WorldRegionBlob.ReadAllRegions(JsonNode.Parse(stored.GameData)).SingleOrDefault(r => r.IsCapital && r.OwnerUserId == "late");
        Assert.NotNull(seat);
        Assert.True(WorldRuleSets.IsInhabitable(seat!));
    }

    // -----------------------------------------------------------------
    // Nobody holds it
    // -----------------------------------------------------------------

    private static WorldRegionData Middle(string regionId = "r0")
    {
        var region = TestWorld.Region(regionId, tier: 4);
        region.RuleSet = WorldRuleSets.Bases;
        return region;
    }

    [Fact]
    public void The_middle_has_no_keep_and_no_village_but_its_fights_stand()
    {
        var region = Middle();
        var layout = RegionGenerator.Generate(region);

        Assert.DoesNotContain(HordeRules.StandingSites(region, layout), s => s.Type is LocationType.Castle or LocationType.NeutralHome);
        Assert.Contains(HordeRules.StandingSites(region, layout), s => s.Type == LocationType.Dungeon);

        var held = TestWorld.Region("r9", q: 4, r: 0, tier: 1);
        held.RuleSet = WorldRuleSets.Bases;
        Assert.Contains(HordeRules.StandingSites(held, RegionGenerator.Generate(held)), s => s.Type == LocationType.Castle);
    }

    [Fact]
    public async Task Its_keep_can_be_neither_fought_nor_claimed()
    {
        var region = Middle();
        var instance = await _db.AddInstanceAsync(TestIds.Owner, TestIds.Owner);
        await _db.AddWorldAsync(instance.Id, TestWorld.Blob(region));
        await _db.AddPlayerSaveAsync(instance.Id, TestIds.Player, TestSave.ToJson(TestSave.Roster(TestSave.Character("hero"))));
        var keep = RegionGenerator.Generate(region).Sites.Single(s => s.Type == LocationType.Castle);
        var party = new PlayerParty
        {
            GameInstanceId = instance.Id, UserId = TestIds.Player, Name = "The Vanguard", State = CompanyState.Idle,
            CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { "hero" }), RegionId = region.RegionId, SiteId = keep.SiteId,
        };
        _db.PlayerParties.Add(party);
        await _db.SaveChangesAsync();

        var (begun, _) = await Pve.BeginAsync(instance.Id, TestIds.Player,
            new PveBeginRequest(keep.SiteId, SharedContract.Version, null, party.Id));

        Assert.False(begun.Succeeded);
        var stored = await _db.WorldViewGameData.AsNoTracking().SingleAsync(w => w.GameInstanceId == instance.Id);
        Assert.Equal(LocationOwnership.Neutral, WorldRegionBlob.ReadAllRegions(JsonNode.Parse(stored.GameData)).Single().Ownership);
    }

    [Fact]
    public void No_faction_grows_into_it_the_Riftborn_neither()
    {
        var regions = Bases();
        Assert.All(regions.Where(r => !WorldRuleSets.IsInhabitable(r)), r =>
        {
            Assert.False(FactionGrowthRules.IsExpandable(r, regions, minimumTier: 1));
        });
    }

    [Fact]
    public void An_eruption_there_only_surges()
    {
        var region = Middle();
        Assert.Equal(RiftEruption.Surged, RiftRules.EruptionFor(region, 0, besiegeable: true));

        region.RuleSet = WorldRuleSets.Today;
        Assert.Equal(RiftEruption.Seized, RiftRules.EruptionFor(region, 0, besiegeable: true));
    }

    [Fact]
    public void Its_places_stay_open_without_a_hunt()
    {
        // Cleansed bases land is clear but to your own hunts (B3b); the middle is never cleansed land.
        var middle = Middle();
        var cave = RegionGenerator.Generate(middle).Sites.First(s => s.Type == LocationType.Dungeon);
        Assert.True(UnrestRules.IsOpen(middle, cave, new List<string>()));

        var held = TestWorld.Region("r9", q: 4, r: 0, tier: 1, ownership: LocationOwnership.Player, ownerUserId: TestIds.Player);
        held.RuleSet = WorldRuleSets.Bases;
        var heldCave = RegionGenerator.Generate(held).Sites.First(s => s.Type == LocationType.Dungeon);
        Assert.False(UnrestRules.IsOpen(held, heldCave, new List<string>()));
    }

    [Fact]
    public void Its_refusal_is_in_words()
    {
        Assert.Equal(WorldRuleSets.UninhabitableWords, WorldRuleSets.WhyUninhabitable(Middle()));
        Assert.Null(WorldRuleSets.WhyUninhabitable(TestWorld.Region()));
    }

    // -----------------------------------------------------------------
    // Rates, rifts and champions
    // -----------------------------------------------------------------

    [Fact]
    public void No_heartland_premium_in_a_bases_world()
    {
        var centre = TestWorld.OwnedBy(TestIds.Player, tier: 1);
        Assert.True(SeasonScoreRules.IsHeartland(centre));
        centre.RuleSet = WorldRuleSets.Bases;
        Assert.False(SeasonScoreRules.IsHeartland(centre));
    }

    [Fact]
    public void Great_rifts_lean_to_the_middle()
    {
        var candidates = RiftRules.GreatCandidates(Bases());

        Assert.Contains(candidates, c => !WorldRuleSets.IsInhabitable(c.Region));
        Assert.All(candidates.Where(c => !WorldRuleSets.IsInhabitable(c.Region)), c => Assert.True(c.Weight >= RiftRules.UninhabitableWeight));
        Assert.All(RiftRules.GreatCandidates(WorldMapGenerator.Generate(4242, Three)), c => Assert.True(c.Weight is 1 or RiftRules.BordersPlayerWeight));
    }

    [Fact]
    public void Champions_walk_the_middle()
    {
        var regions = Bases();
        var middle = regions.Where(r => !WorldRuleSets.IsInhabitable(r)).Select(r => r.RegionId).ToHashSet();

        for (long slot = 0; slot < 10; slot++)
            Assert.All(BountyRules.Path("realm", slot, regions), id => Assert.Contains(id, middle));
    }
}
