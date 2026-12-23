using Enums;
using Items.Models;
using StateManagement.Models;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>The Underworld's rules (design underworld §4, §6, §7, §9, Unity repo), and that adding it moved nothing else.</summary>
public class UnderworldRulesTests
{
    /// <summary>Every land there was before the Underworld, as one number. It was taken on the code before it: if it moves, stored worlds break.</summary>
    [Fact]
    public void NoOtherLandMoved()
    {
        ulong hash = 14695981039346656037UL;
        void Add(long value) { unchecked { hash = (hash ^ (ulong)value) * 1099511628211UL; } }
        void Land(RegionLayout layout)
        {
            for (int y = 0; y < RegionGenerator.Height; y++)
                for (int x = 0; x < RegionGenerator.Width; x++) Add((long)layout.TerrainAt(x, y));
            foreach (var site in layout.Sites) { Add(site.Cell.X); Add(site.Cell.Y); Add((long)site.Type); Add(site.Tier); Add(site.Level); }
        }
        foreach (var biome in Enum.GetValues<BiomeType>())
            foreach (var rules in new[] { WorldRuleSets.Today, WorldRuleSets.Bases })
                for (int seed = 1; seed <= 3; seed++) Land(RegionGenerator.Generate("r" + seed, seed * 7919, biome, 1 + seed % 4, rules));
        for (int road = 1; road <= RiftbornWorldRules.Roads; road++)
            for (int region = 1; region <= RiftbornWorldRules.RegionsPerRoad; region++)
                Land(RegionGenerator.Generate(RiftbornWorldRules.RoadRegion("a-realm", 3, road, region)));
        Assert.Equal(16422038198008399402UL, hash);
    }

    private static readonly RunTuning Tuning =
        new GameContentProvider(new PlaytestSeederTests.ShippedContent(), NullLogger<GameContentProvider>.Instance).RunTuning;


    /// <summary>
    /// A gate fight pays what a level past 30 is priced in (worlds-story §5.2): level 31 is about six wins at its own level, half a win more
    /// each level after, however far down.
    /// </summary>
    [Fact]
    public void ALevel_TakesTheWinsItIsPricedIn()
    {
        foreach (int level in new[] { 31, 34, 38, 42 })
        {
            double open = RunRewardCalculator.Calculate(level, UnderworldRules.WaveTier, Tuning, null, new Random(1), site: UnderworldRules.TypeOf(1)).Experience;
            double wins = CharacterProgression.RequiredExperienceFor(level) / (UnderworldRules.Paid((long)open, 0) / 4.0);
            Assert.InRange(wins / CharacterProgression.WinsFor(level), 0.95, 1.05);
        }
        Assert.Equal(UnderworldRules.Paid(1000, 0) * 2, UnderworldRules.Paid(1000, 10), 1.0);
        Assert.Equal(20, UnderworldRules.PaidMaterials(10, 99));
        Assert.Equal(UnderworldRules.MostKills(Tuning, 0), UnderworldRules.MostKills(Tuning, 1));
    }

    [Theory]
    [InlineData(1, 25, 0, 5, 20, ItemRarityTypes.Legendary)]
    [InlineData(2, 28, 1, 5, 30, ItemRarityTypes.Legendary)]
    [InlineData(3, 31, 3, 6, 40, ItemRarityTypes.Legendary)]
    [InlineData(4, 34, 6, 7, 50, ItemRarityTypes.Legendary)]
    [InlineData(5, 38, 9, 8, 60, ItemRarityTypes.Riftforged)]
    [InlineData(6, 42, 12, 9, 100, ItemRarityTypes.Deathless)]
    public void ARegion_IsAsStrong_AndPays_AsTheDesignSays(int region, int level, int empower, int tier, double points, ItemRarityTypes chest)
    {
        var plain = UnderworldRules.StrengthOf(region);
        Assert.Equal((level, empower), (plain.Level, plain.Empower));
        Assert.Equal(empower + 4, UnderworldRules.StrengthOf(region, 4).Empower);
        Assert.Equal(empower + 10, UnderworldRules.StrengthOf(region, 99).Empower);
        Assert.Equal(1 + 0.20 * empower, plain.HealthFactor, 6);
        Assert.Equal(1 + 0.12 * empower, plain.DamageFactor, 6);
        Assert.Equal(tier, UnderworldRules.LowestGearTier(region, 4));
        Assert.Equal(Math.Min(9, tier + 1), UnderworldRules.LowestGearTier(region, 5));
        Assert.Equal(Math.Min(9, tier + 2), UnderworldRules.LowestGearTier(region, 10));
        Assert.Equal((points, chest), (UnderworldRules.FirstFreedPoints(region), UnderworldRules.ChestRarity(region)));
    }

    [Fact]
    public void Ids_AreReadOnlyInTheFormTheyAreWritten()
    {
        for (int region = 1; region <= UnderworldRules.Regions; region++)
            for (int place = 0; place < UnderworldRules.Places; place++)
            {
                string id = UnderworldRules.PlaceId(region, place);
                Assert.True(UnderworldRules.TryParsePlace(id, out int r, out int p));
                Assert.Equal((region, place), (r, p));
                Assert.Equal(UnderworldRules.RegionId(region), SiteSpec.RegionIdOf(id));
                Assert.False(RiftbornWorldRules.IsRoadPlace(id) || RiftbornWorldRules.IsGateSite(id) || DelveRules.IsSiteId(id) || SovereignRules.IsSite(id));
                Assert.False(MuggaLuggaTD_2D.API.Services.Coop.SiteKind.IsOrdinary(id));   // a friend's help there comes with underworld #11
                Assert.Equal("underworld", BossFightRecordService.FightKindOf(id));
            }
        foreach (var bad in new[] { null, "", "r1:0", "world:underworld", "world:underworld:r1", "world:underworld:r0:0", "world:underworld:r7:0", "world:underworld:r1:4",
                     "world:underworld:r01:0", "world:underworld:r1:00", "world:underworld:r1:0:0", "world:underworld:r1: 0", "World:underworld:r1:0", "world:riftborn:r1:1:0" })
            Assert.False(UnderworldRules.IsPlace(bad!), bad);
        Assert.False(RiftbornWorldRules.IsRoadPlace("world:underworld:r1:0"));
        Assert.Throws<ArgumentOutOfRangeException>(() => UnderworldRules.PlaceId(7, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => UnderworldRules.PlaceId(1, 4));
    }

    [Fact]
    public void ItsLand_IsTheRealmsAndTheSeasons_WithThreeOpenFieldsAndAGreatGate()
    {
        var seeds = new HashSet<int>();
        for (int season = 1; season <= 8; season++)
            for (int region = 1; region <= UnderworldRules.Regions; region++)
            {
                var land = UnderworldRules.Land("A-Realm", season, region);
                Assert.Equal(land.Seed, UnderworldRules.Land("a-realm", season, region).Seed);
                Assert.True(seeds.Add(land.Seed));
                Assert.True(string.IsNullOrEmpty(land.OwnerUserId));
                var sites = RegionGenerator.Generate(land).Sites;
                Assert.Equal(Enumerable.Range(0, 4).Select(p => UnderworldRules.PlaceId(region, p)), sites.Select(s => s.SiteId));
                Assert.Equal(Enumerable.Range(0, 4).Select(UnderworldRules.TypeOf), sites.Select(s => s.Type));
                Assert.All(sites, s => Assert.Equal((UnderworldRules.WaveTier, UnderworldRules.StrengthOf(region).Level), (s.Tier, s.Level)));
                Assert.Equal(4, sites.Select(s => s.Cell).Distinct().Count());
            }
        Assert.NotEqual(UnderworldRules.Land("a", 1, 1).Seed, UnderworldRules.Land("b", 1, 1).Seed);
    }

    [Fact]
    public void GatesAndRules_AreTaughtOneByOne_AndTheSanctuaryDrawsTwoAPlace()
    {
        int Gates(int region, int place) => UnderworldRules.GatesIn(region, place, UnderworldRules.RulesOf("realm", 1, region, place));
        Assert.Equal(new[] { 3, 1, 2, 2 }, Enumerable.Range(0, 4).Select(p => Gates(1, p)));
        Assert.Equal(new[] { 3, 3, 3, 3 }, Enumerable.Range(0, 4).Select(p => Gates(3, p)));
        Assert.Equal(new[] { 3, 4, 4, 4 }, Enumerable.Range(0, 4).Select(p => Gates(5, p)));   // they mourn in pairs
        Assert.Empty(UnderworldRules.RulesOf("realm", 1, 1, 1));
        Assert.Equal(new[] { GateRule.RiseAgain }, UnderworldRules.RulesOf("realm", 1, 2, 0));
        Assert.Equal(new[] { GateRule.Mourning }, UnderworldRules.RulesOf("realm", 1, 5, 3));

        var seasons = new HashSet<string>();
        for (int season = 1; season <= 20; season++)
        {
            var drawn = Enumerable.Range(0, 4).Select(p => string.Join("+", UnderworldRules.RulesOf("realm", season, 6, p))).ToList();
            Assert.Equal(4, drawn.Distinct().Count());
            Assert.All(Enumerable.Range(0, 4), p => Assert.Equal(2, UnderworldRules.RulesOf("realm", season, 6, p).Distinct().Count()));
            Assert.Equal(4, UnderworldRules.GatesIn(6, 0, UnderworldRules.RulesOf("realm", season, 6, 0)));
            Assert.All(Enumerable.Range(1, 3), p => Assert.Equal(
                UnderworldRules.RulesOf("realm", season, 6, p).Contains(GateRule.Mourning) ? 4 : 3, UnderworldRules.GatesIn(6, p, UnderworldRules.RulesOf("realm", season, 6, p))));
            seasons.Add(string.Join("|", drawn));
        }
        Assert.True(seasons.Count > 5);
        Assert.Equal(60, UnderworldRules.LeastSeconds(3, 1, 3));
        Assert.True(UnderworldRules.LeastSeconds(6, 0, 4) > UnderworldRules.LeastSeconds(6, 1, 4));
    }

    [Fact]
    public void TheLordOfDeath_IsNeverEased_AndStandsBehindFiveGreatGates()
    {
        Assert.Equal(39, UnderworldRules.FightLevel(6, 1, 3));
        Assert.Equal(42, UnderworldRules.FightLevel(6, 0, 3));
        const int others = 0b1110;
        Assert.Null(UnderworldRules.WhyNotPlace(6, 0, others, 0b11111));
        Assert.NotNull(UnderworldRules.WhyNotPlace(6, 0, others, 0b10111));
        Assert.NotNull(UnderworldRules.WhyNotPlace(6, 0, 0b0110, 0b11111));
        Assert.NotNull(UnderworldRules.WhyNotPlace(6, 1, 0, 0b01111));
        Assert.NotNull(UnderworldRules.WhyNotPlace(2, 1, 0, 0));
        Assert.Null(UnderworldRules.WhyNotPlace(1, 1, 0, 0));
        Assert.NotNull(UnderworldRules.WhyNotPlace(1, 1, 0b10, 0));
    }

    [Fact]
    public void OneRoll_GivesDeathlessAtItsChance_AndRiftforgedTwiceAsOften()
    {
        Assert.Equal(new[] { 0.06, 0.07, 0.08, 0.09, 0.10, 0.11 }, Enumerable.Range(1, 6).Select(r => UnderworldRules.DeathlessChance(r, 0)));
        Assert.Equal(new[] { 0.07, 0.08, 0.09, 0.10, 0.11, 0.11 }, Enumerable.Range(1, 6).Select(r => Math.Round(UnderworldRules.DeathlessChance(r, 5), 6)));
        Assert.Equal(ItemRarityTypes.Deathless, UnderworldRules.TopRarity(1, 0, 0.059));
        Assert.Equal(ItemRarityTypes.Riftforged, UnderworldRules.TopRarity(1, 0, 0.061));
        Assert.Equal(ItemRarityTypes.Riftforged, UnderworldRules.TopRarity(1, 0, 0.179));
        Assert.Null(UnderworldRules.TopRarity(1, 0, 0.181));
    }

    [Fact]
    public void Keepers_LeaveTheirPiece_ForCertainOnceASeason()
    {
        Assert.True(UnderworldRules.LeavesInfluence(1, true, 0.99));
        Assert.True(UnderworldRules.LeavesInfluence(6, true, 0.99));
        Assert.False(UnderworldRules.LeavesInfluence(2, true, 0.99));
        Assert.False(UnderworldRules.LeavesInfluence(6, false, 0.25));
        Assert.True(UnderworldRules.LeavesInfluence(4, false, 0.24));

        var templates = new[] { new ItemTemplate { ItemName = "Band", ItemType = ItemTypes.Bracelet }, new ItemTemplate { ItemName = "Orb", ItemType = ItemTypes.Offhand } };
        var random = new Random(4);
        var best = new Dictionary<int, ItemRarityTypes>();
        for (int i = 0; i < 3000; i++)
        {
            int region = 1 + i % 6;
            var piece = UnderworldRules.KeeperPiece(region, 0, templates, random);
            Assert.Equal(region == 6 ? ItemTypes.Offhand : ItemTypes.Bracelet, piece.ItemType);
            Assert.Equal(region == 6 ? BossInfluenceRules.SoulRing : BossInfluenceRules.RisenServant, piece.BossInfluence);
            Assert.True((int)piece.PowerTier >= UnderworldRules.LowestGearTier(region, 0));
            Assert.True(ItemRarityRules.Rank(piece.Rarity) >= ItemRarityRules.Rank(UnderworldRules.InfluenceRarity(region)));
            if (!best.TryGetValue(region, out var was) || ItemRarityRules.Rank(piece.Rarity) > ItemRarityRules.Rank(was)) best[region] = piece.Rarity;
        }
        Assert.Equal(ItemRarityTypes.Riftforged, best[5]);
        Assert.Equal(ItemRarityTypes.Deathless, best[6]);
        Assert.All(new[] { 0, 1, 2, 3 }, look => Assert.DoesNotContain(BossInfluenceRules.PoolOf(look), i => i.World == OtherWorld.Underworld));
    }

    [Fact]
    public void APlansDrops_FallFromItsGates_EvenlyAndAllOfThem()
    {
        var plan = Enumerable.Range(1, 90).Select(kill => new RunDrop { Kill = kill, Material = "Essence", Quantity = 1 }).ToList();
        var gates = UnderworldRules.ByGate(plan, 90, 3);
        Assert.Equal(new[] { 30, 30, 30 }, gates.Select(g => g.Count));
        Assert.Equal(new[] { 1, 31, 61 }, gates.Select(g => g[0].Kill));
        Assert.Equal(2, UnderworldRules.GateOf(9999, 90, 3));
        Assert.Equal(0, UnderworldRules.GateOf(0, 90, 3));
        Assert.Equal(90, UnderworldRules.ByGate(plan, 0, 1).Single().Count);
        Assert.Equal(4, UnderworldRules.ByGate(null, 90, 4).Count);

        var top = new RunDrop { Kill = 2, Item = new ItemSaveData { Rarity = ItemRarityTypes.Deathless } };
        Assert.Same(top, UnderworldRules.ByGate(plan.Append(top), 90, 3)[2][^1]);   // the rarest piece, from the last gate
    }

    [Fact]
    public void TheDead_AreCountedByNamesTheGameKnows()
    {
        var content = new GameContentProvider(new PlaytestSeederTests.ShippedContent(), NullLogger<GameContentProvider>.Instance);
        var known = content.EnemyPeoples.Values.SelectMany(p => p).ToHashSet();
        Assert.All(UnderworldRules.Peoples, people => Assert.Contains(people, known));
    }

    [Fact]
    public void NobodyUnderItsLevel_IsTaken()
    {
        var dead = OtherWorldRules.Info(OtherWorld.Underworld);
        Assert.Equal((25, false, OtherWorldStyle.Descent, "underworld"), (dead.LeastLevel, dead.KeepsUnlock, dead.Style, dead.Key));
        Assert.Equal("MARA IS LEVEL 23 · THE DEAD TAKE NO ONE UNDER 25", OtherWorldRules.WhyTooLow(dead, new[] { ("Ana", 25L), ("Mara", 23L), ("Bo", 2L) }));
        Assert.Null(OtherWorldRules.WhyTooLow(dead, new[] { ("Ana", 25L) }));
        Assert.Null(OtherWorldRules.WhyTooLow(OtherWorldRules.Info(OtherWorld.Riftborn), new[] { ("Bo", 2L) }));
        Assert.Equal("low", OtherWorldRules.WhyNotSend("V", true, CompanyState.Idle, false, false, 2, true, dead.Name, "low"));
        Assert.NotEqual("low", OtherWorldRules.WhyNotSend("V", true, CompanyState.Idle, false, false, 2, false, dead.Name, "low"));   // where it stands is said first
    }

    /// <summary>What both paths share gives the Riftborn's road what it had: by hand, over every step, loss and season length that matters.</summary>
    [Fact]
    public void TheRiftbornsRoad_KeepsItsRules()
    {
        Assert.Equal((0, 3, 4, 10, 3, 3), (RiftbornWorldRules.SeatIndex, RiftbornWorldRules.HeldPlaces, RiftbornWorldRules.Places, RiftbornWorldRules.MaxStep,
            RiftbornWorldRules.MostEased, RiftbornWorldRules.EaseFromLoss));
        Assert.Equal(TimeSpan.FromHours(1), RiftbornWorldRules.RefillAfter);
        Assert.Equal(new[] { 0b1100, 0b1100, 0b1000, 0b1000, 0, 0 }, new[] { 1, 9, 10, 19, 20, 60 }.Select(RiftbornWorldRules.StartFreed));
        Assert.Equal(new[] { 1, 1, 6, 10, 10 }, new[] { -2, 0, 5, 9, 10 }.Select(RiftbornWorldRules.StepAfterRefill));
        Assert.Equal(new[] { 0, 0, 4, 9, 9 }, new[] { -2, 0, 5, 10, 14 }.Select(RiftbornWorldRules.StepAfterLoss));
        Assert.Equal(new[] { 0, 0, 0, 1, 2, 3, 3 }, Enumerable.Range(0, 7).Select(RiftbornWorldRules.EasedLevels));
        int losses = 0;
        for (int i = 0; i < 20; i++) losses = RiftbornWorldRules.WithLoss(losses, 2);
        Assert.Equal((0, 15, 0), (RiftbornWorldRules.LossesAt(losses, 1), RiftbornWorldRules.LossesAt(losses, 2), RiftbornWorldRules.LossesAt(losses, 3)));
        Assert.Equal(new[] { 1, 2, 3, 6, 6, 1 }, new[] { 0, 1, 3, 31, 63, 2 }.Select(RiftbornWorldRules.ReachedRegion));
        Assert.Equal((4, 1, 0), (RiftbornWorldRules.FreedCount(15), RiftbornWorldRules.LeftBeforeSeat(0b0110), RiftbornWorldRules.LeftBeforeSeat(0b1110)));
        Assert.Equal((5, 7, 9), (RiftbornWorldRules.LowestGearTier(5, 4), RiftbornWorldRules.LowestGearTier(5, 10), RiftbornWorldRules.LowestGearTier(9, 10)));
    }
}
