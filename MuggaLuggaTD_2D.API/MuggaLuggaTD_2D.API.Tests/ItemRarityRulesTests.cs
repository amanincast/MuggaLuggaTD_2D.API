using Enums;
using Items.Utilities;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Services;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>One top rarity a core world (worlds-story §6, Unity repo): the order, the strengths, the odds and the one roll a fight.</summary>
public class ItemRarityRulesTests
{
    private static readonly ItemTemplate[] Templates = { new() { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon } };

    /// <summary>Gear is saved by number. A changed one turns every piece of that rarity into another.</summary>
    [Fact]
    public void TheSavedNumbers_NeverChange()
    {
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 }, new[]
        {
            ItemRarityTypes.Common, ItemRarityTypes.Uncommon, ItemRarityTypes.Magic, ItemRarityTypes.Rare, ItemRarityTypes.Legendary,
            ItemRarityTypes.Riftforged, ItemRarityTypes.GodLike, ItemRarityTypes.Deathless, ItemRarityTypes.Celestial, ItemRarityTypes.Infernal,
        }.Select(r => (int)r));
    }

    [Fact]
    public void EveryRarity_HasAPlaceInTheOrder_AndIsStrongerThanTheOneBelow()
    {
        var all = Enum.GetValues<ItemRarityTypes>();
        Assert.Equal(all.Length, ItemRarityRules.InOrder.Count);
        Assert.Equal(all.OrderBy(r => r), ItemRarityRules.InOrder.OrderBy(r => r));
        for (int i = 1; i < ItemRarityRules.InOrder.Count; i++)
        {
            var (low, high) = (ItemRarityRules.InOrder[i - 1], ItemRarityRules.InOrder[i]);
            Assert.True(ItemRarityRules.RollScale(high) > ItemRarityRules.RollScale(low), $"{high} rolls no further than {low}");
            Assert.True(ItemRarityRules.HealthRollScale(high) > ItemRarityRules.HealthRollScale(low), $"{high} health");
            Assert.True(ItemRarityRules.WeaponFactor(high) > ItemRarityRules.WeaponFactor(low), $"{high} weapon");
            Assert.True(ItemRarityRules.Power(high) > ItemRarityRules.Power(low), $"{high} power");
            Assert.True(ItemRarityRules.Lines(high) >= ItemRarityRules.Lines(low), $"{high} lines");
        }
    }

    /// <summary>What players own keeps its stats: only number 5's name changed (worlds-story D11).</summary>
    [Fact]
    public void EveryRarityFromBefore_IsAsStrongAsItWas()
    {
        for (int n = 0; n <= 6; n++) Assert.Equal(Math.Pow(2, n), ItemRarityRules.RollScale((ItemRarityTypes)n));
        Assert.Equal(new[] { 1, 1, 2, 2, 3, 3, 5 }, Enumerable.Range(0, 7).Select(n => ItemRarityRules.Lines((ItemRarityTypes)n)));
        Assert.Equal(new[] { 1f, 1.5f, 2.5f, 4f, 6f, 9f, 13f }, Enumerable.Range(0, 7).Select(n => ItemRarityRules.Power((ItemRarityTypes)n)));
        Assert.Equal(new[] { 0.25f, 0.5f, 0.75f, 1f, 1.3f, 1.6f, 2f }, Enumerable.Range(0, 7).Select(n => ItemRarityRules.WeaponFactor((ItemRarityTypes)n)));
    }

    [Theory]
    [InlineData(ItemRarityTypes.Deathless, -1, ItemRarityTypes.Riftforged)]   // by number it would be GodLike
    [InlineData(ItemRarityTypes.Legendary, 1, ItemRarityTypes.Riftforged)]
    [InlineData(ItemRarityTypes.Riftforged, 1, ItemRarityTypes.Deathless)]
    [InlineData(ItemRarityTypes.Infernal, 5, ItemRarityTypes.GodLike)]
    [InlineData(ItemRarityTypes.Magic, -9, ItemRarityTypes.Common)]
    public void AStep_GoesByTheOrder(ItemRarityTypes from, int steps, ItemRarityTypes to) =>
        Assert.Equal(to, ItemRarityRules.Step(from, steps));

    [Fact]
    public void AStep_InASeasonFromBefore_PassesOverWhatItDoesNotHave()
    {
        Assert.Equal(ItemRarityTypes.GodLike, ItemRarityRules.Step(ItemRarityTypes.Riftforged, 1, odds: RarityOdds.BeforeWorlds));
        Assert.Equal(ItemRarityTypes.Riftforged, ItemRarityRules.Step(ItemRarityTypes.GodLike, -1, odds: RarityOdds.BeforeWorlds));
    }

    /// <summary>Nothing above Legendary is an ordinary drop, at any level and by any way at home (worlds-story §6.1, §6.2).</summary>
    [Fact]
    public void AtHome_NothingIsAboveLegendary()
    {
        var random = new Random(3);
        for (int i = 0; i < 20_000; i++)
        {
            int level = 1 + random.Next(60);
            Assert.True((int)ItemDropCalculator.CalculateRarity(level, random) <= (int)ItemRarityTypes.Legendary);
        }
        foreach (var rolled in Enum.GetValues<ItemRarityTypes>())
            Assert.True((int)RiftLoot.RiftRarity(rolled) <= (int)ItemRarityTypes.Legendary);
        for (int depth = 10; depth <= 400; depth += 10)
            Assert.True((int)BossInfluenceRules.RollRarity(depth, random) <= (int)ItemRarityTypes.Legendary, $"depth {depth}");
    }

    [Fact]
    public void ALordsPiece_AndTheSovereigns_StopAtRiftforged()
    {
        var any = Enum.GetValues<ItemTypes>().Select(t => new ItemTemplate { ItemName = t.ToString(), ItemType = t }).ToList();
        var random = new Random(5);
        for (int i = 0; i < 500; i++)
        {
            Assert.True((int)RiftbornWorldRules.LordPiece(7, 5, any, random).Rarity <= (int)ItemRarityTypes.Riftforged);
            Assert.Equal(ItemRarityTypes.Riftforged, SovereignRules.Piece(any, random).Rarity);
        }
    }

    /// <summary>A season that was running when the worlds' rarities came goes on as it was: its best pieces still climb to GodLike.</summary>
    [Fact]
    public void InASeasonFromBefore_TheBossesPiecesStillClimbToGodLike()
    {
        var any = Enum.GetValues<ItemTypes>().Select(t => new ItemTemplate { ItemName = t.ToString(), ItemType = t }).ToList();
        var random = new Random(5);
        bool Reaches(Func<ItemRarityTypes> roll) => Enumerable.Range(0, 2000).Any(_ => roll() == ItemRarityTypes.GodLike);
        Assert.True(Reaches(() => RiftbornWorldRules.LordPiece(7, 5, any, random, RarityOdds.BeforeWorlds).Rarity), "a lord's");
        Assert.True(Reaches(() => SovereignRules.Piece(any, random, RarityOdds.BeforeWorlds).Rarity), "the Sovereign's");
        Assert.True(Reaches(() => BossInfluenceRules.RollRarity(400, random, RarityOdds.BeforeWorlds)), "the delve's");
    }

    /// <summary>The rest of a chest is below its best by the order: a step under Deathless is not GodLike.</summary>
    [Fact]
    public void AChest_HoldsNothingAboveItsBest()
    {
        var random = new Random(11);
        foreach (var tier in Enum.GetValues<ItemRarityTypes>())
            for (int i = 0; i < 100; i++)
            {
                var pieces = QuestRules.RollChest(Templates, random, 30, tier);
                Assert.Equal(tier, pieces[0].Rarity);
                Assert.All(pieces.Skip(1), p => Assert.True(tier == ItemRarityTypes.Common || ItemRarityRules.Rank(p.Rarity) < ItemRarityRules.Rank(tier)));
            }
    }

    [Theory]
    [InlineData(4, 0, 0)]
    [InlineData(5, 0, 0.05)]
    [InlineData(5, 10, 0.05)]
    [InlineData(6, 0, 0.065)]
    [InlineData(7, 4, 0.08)]
    [InlineData(7, 5, 0.10)]
    public void TheRiftbornsOdds_AreOneInTwentyToOneInTen(int tier, int step, double chance) =>
        Assert.Equal(chance, TopRarityRules.RiftbornChance(tier, step));

    [Fact]
    public void AHit_TakesThePlaceOfOnePiece_AndFallsWithinTheFight()
    {
        var random = new Random(2);
        var plan = new List<RunDrop>
        {
            new() { Kill = 10, Item = new ItemSaveData { Id = "a" }, Quantity = 1 },
            new() { Kill = 100, Item = new ItemSaveData { Id = "b" }, Quantity = 1 },
            new() { Kill = 50, Material = "Rift Shard", Quantity = 1 },
        };
        for (int i = 0; i < 50; i++)
        {
            var top = TopRarityRules.Roll(plan, ItemRarityTypes.Riftforged, 30, 100, Templates, random, 7)!;
            Assert.Equal(ItemRarityTypes.Riftforged, top.Item.Rarity);
            Assert.True((int)top.Item.PowerTier >= 7);
            Assert.InRange(top.Kill, 1, 90);
            var with = TopRarityRules.With(plan, top);
            Assert.Equal(3, with.Count);
            Assert.Equal(2, with.Count(d => d.Item != null));
            Assert.Contains(with, d => d.Item == top.Item && d.Kill == top.Kill);
            // Carried to another try, the hit stays with its place: the plan is as it was.
            Assert.Equal(plan.OrderBy(d => d.Kill), TopRarityRules.Without(with).OrderBy(d => d.Kill));
        }
        Assert.Equal(3, plan.Count);   // the plan itself is left alone
        Assert.Equal(3, TopRarityRules.With(plan, null).Count);
        var bare = TopRarityRules.With(new List<RunDrop>(), TopRarityRules.Roll(new List<RunDrop>(), ItemRarityTypes.Riftforged, 30, 100, Templates, random));
        Assert.Equal(50, Assert.Single(bare).Kill);   // a fight that drops nothing still pays its hit
        Assert.Empty(TopRarityRules.Without(bare));
    }

    [Theory]
    [InlineData(3, 0, RarityOdds.BeforeWorlds)]   // its season was running when they came
    [InlineData(3, 4, RarityOdds.BeforeWorlds)]
    [InlineData(4, 4, RarityOdds.Worlds)]
    [InlineData(1, 1, RarityOdds.Worlds)]         // a new realm
    public void ARealm_ChangesOverWithASeason(int season, int from, RarityOdds odds) =>
        Assert.Equal(odds, RealmRarities.Odds(season, from));
}
