using Enums;
using Items.Models;
using Items.Utilities;
using MuggaLuggaTD.Shared.Gameplay;
using StateManagement.Models;
using Xunit;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// What the Riftborn's world pays (design riftborn-world §8, next-direction #21): the lowest gear tier through every roller, the
/// road's and the deep delve's, the first freeing's points and chest, and the lords' influences.
/// </summary>
public class RiftbornPayTests
{
    private static readonly ItemTemplate[] Templates =
    {
        new() { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon },
        new() { ItemName = "Grips", ItemType = ItemTypes.Gloves },
        new() { ItemName = "Charm", ItemType = ItemTypes.Amulet },
        new() { ItemName = "Mantle", ItemType = ItemTypes.Cape },
    };

    [Fact]
    public void ALowestTierOfOne_RollsExactlyAsBefore()
    {
        for (int level = 1; level <= 60; level += 7)
        {
            var a = new Random(level);
            var b = new Random(level);
            for (int i = 0; i < 50; i++)
                Assert.Equal(ItemDropCalculator.CalculatePowerTier(level, a), ItemDropCalculator.CalculatePowerTier(level, b, 1));
        }
    }

    [Fact]
    public void APiece_IsNeverBelowItsLowestTier_AtAnyLevel_AndALowLevelStillRolls()
    {
        var random = new Random(7);
        for (int lowest = 1; lowest <= 10; lowest++)
            for (int level = 1; level <= 60; level++)
                for (int i = 0; i < 5; i++)
                    Assert.InRange((int)ItemDropCalculator.CalculatePowerTier(level, random, lowest), lowest, 10);
    }

    [Fact]
    public void ALowestTierOfFive_GivesTierTenAboutOneTimeInNine()
    {
        // §8: 11.8% at a lowest tier of 5 (weights 100/t over 5..10), about 3% with none.
        var random = new Random(11);
        int tens = 0, rolls = 40000;
        for (int i = 0; i < rolls; i++)
            if (ItemDropCalculator.CalculatePowerTier(30, random, 5) == ItemPowerTier.Tier10) tens++;
        Assert.InRange(tens / (double)rolls, 0.105, 0.13);
    }

    [Theory]
    [InlineData(5, 1, 5)]
    [InlineData(5, 4, 5)]
    [InlineData(5, 5, 6)]
    [InlineData(5, 10, 7)]
    [InlineData(6, 1, 6)]
    [InlineData(6, 5, 7)]
    [InlineData(6, 10, 8)]
    [InlineData(7, 1, 7)]
    [InlineData(7, 5, 8)]
    [InlineData(7, 10, 9)]
    [InlineData(8, 10, 9)]   // never above 9
    public void TheRoadsLowestGearTier_IsItsTier_AndOneMoreAtSteps5And10(int tier, int step, int lowest) =>
        Assert.Equal(lowest, RiftbornWorldRules.LowestGearTier(tier, step));

    [Theory]
    [InlineData(1, 1)]
    [InlineData(34, 1)]
    [InlineData(40, 2)]
    [InlineData(45, 3)]
    [InlineData(50, 4)]
    [InlineData(55, 5)]
    [InlineData(105, 6)]
    [InlineData(165, 7)]
    [InlineData(240, 8)]
    [InlineData(320, 9)]
    [InlineData(500, 10)]
    [InlineData(900, 10)]
    public void TheDelvesLowestGearTier_AtItsDepths(int depth, int tier) =>
        Assert.Equal(tier, DelveRules.LowestGearTier(depth, new Random(1)));

    [Fact]
    public void BetweenTwoDepths_ThePiecesClimbByShare()
    {
        var random = new Random(3);
        int sixes = 0, rolls = 20000;
        for (int i = 0; i < rolls; i++)
        {
            int tier = DelveRules.LowestGearTier(80, random);   // half way from 55 to 105
            Assert.InRange(tier, 5, 6);
            if (tier == 6) sixes++;
        }
        Assert.InRange(sixes / (double)rolls, 0.47, 0.53);
    }

    [Fact]
    public void TheRollers_PassTheLowestTierOn()
    {
        var random = new Random(5);
        for (int i = 0; i < 40; i++)
        {
            Assert.True((int)FirstStepsRules.RollPiece(Templates, random, 30, ItemRarityTypes.Rare, 7).PowerTier >= 7);
            Assert.All(QuestRules.RollChest(Templates, random, 30, ItemRarityTypes.Rare, 6), p => Assert.True((int)p.PowerTier >= 6));
            Assert.True((int)RiftLoot.RiftItem(30, Templates, random, 8).PowerTier >= 8);
        }
        var tuning = new RunTuning { EnemiesRequiredPerWave = 30 };
        var plan = RunDropPlan.Roll(30, 4, tuning, Templates, null, random, lowestTier: _ => 9);
        Assert.All(RunDropPlan.Items(plan), p => Assert.True((int)p.PowerTier >= 9));
        Assert.All(RunRewardCalculator.Calculate(30, 4, tuning, Templates, random, lowestTier: 9).Items, p => Assert.True((int)p.PowerTier >= 9));
    }

    [Fact]
    public void AFirstFreeing_Scores20_40_60_AndTheChestIsRare_UntilVII()
    {
        Assert.Equal(20, RiftbornWorldRules.FirstFreedPoints(5));
        Assert.Equal(40, RiftbornWorldRules.FirstFreedPoints(6));
        Assert.Equal(60, RiftbornWorldRules.FirstFreedPoints(7));
        Assert.Equal(ItemRarityTypes.Rare, RiftbornWorldRules.ChestRarity(5));
        Assert.Equal(ItemRarityTypes.Rare, RiftbornWorldRules.ChestRarity(6));
        Assert.Equal(ItemRarityTypes.Legendary, RiftbornWorldRules.ChestRarity(7));
    }

    [Theory]
    [InlineData(5, BossInfluenceRules.RiftTear, ItemTypes.Gloves, ItemRarityTypes.Magic)]
    [InlineData(6, BossInfluenceRules.StepAside, ItemTypes.Amulet, ItemRarityTypes.Rare)]
    [InlineData(7, BossInfluenceRules.DodgeEcho, ItemTypes.Cape, ItemRarityTypes.Legendary)]
    public void EachTiersLords_LeaveTheirInfluence_OnItsSlot_AtItsLeastRarity(int tier, string id, ItemTypes slot, ItemRarityTypes least)
    {
        var influence = BossInfluenceRules.OfRiftbornTier(tier);
        Assert.Equal(id, influence!.Id);
        Assert.Equal(slot, influence.Slot);
        Assert.Equal(OtherWorld.Riftborn, influence.World);
        Assert.Equal(least, RiftbornWorldRules.LordInfluenceRarity(tier));
        var random = new Random(tier);
        for (int i = 0; i < 20; i++)
        {
            var piece = BossInfluenceRules.MakeWith(influence, RiftbornWorldRules.PrizeLevel, Templates,
                BossInfluenceRules.RollFrom(least, random), random, RiftbornWorldRules.LowestGearTier(tier, 1));
            Assert.Equal(id, piece!.BossInfluence);
            Assert.Equal(slot, piece.ItemType);
            Assert.True(piece.Rarity >= least);
            Assert.True((int)piece.PowerTier >= tier);
        }
    }

    [Fact]
    public void TheLordsInfluences_NeverJoinADelveBossesPool()
    {
        for (int look = 0; look < 4; look++)
            Assert.DoesNotContain(BossInfluenceRules.PoolOf(look), i => i.World == OtherWorld.Riftborn);
        Assert.Null(BossInfluenceRules.OfRiftbornTier(8));   // the Sovereign's is step 5's
    }

    [Theory]
    [InlineData(1, true, true)]
    [InlineData(2, true, false)]
    [InlineData(3, true, true)]
    [InlineData(5, true, true)]
    [InlineData(1, false, false)]
    public void TheFirstLordOfATier_IsTheFirstFreeingOfItsFirstRegion(int region, bool firstFreed, bool first) =>
        Assert.Equal(first, RiftbornWorldRules.FirstLordOfTier(region, firstFreed));

    [Fact]
    public void AfterTheFirstLordOfATier_APieceFallsOneTimeInFour()
    {
        Assert.True(RiftbornWorldRules.LordLeavesInfluence(1, true, 0.99));    // certain
        Assert.False(RiftbornWorldRules.LordLeavesInfluence(2, true, 0.25));   // region 2's first freeing is not the tier's first lord
        Assert.True(RiftbornWorldRules.LordLeavesInfluence(2, true, 0.24));
        Assert.False(RiftbornWorldRules.LordLeavesInfluence(1, false, 0.5));   // a refill
        var random = new Random(9);
        int left = 0, falls = 20000;
        for (int i = 0; i < falls; i++) if (RiftbornWorldRules.LordLeavesInfluence(3, false, random.NextDouble())) left++;
        Assert.InRange(left / (double)falls, 0.23, 0.27);
        var piece = RiftbornWorldRules.LordPiece(7, 10, Templates, random);
        Assert.Equal(BossInfluenceRules.DodgeEcho, piece!.BossInfluence);
        Assert.True((int)piece.PowerTier >= 9);
    }
}
