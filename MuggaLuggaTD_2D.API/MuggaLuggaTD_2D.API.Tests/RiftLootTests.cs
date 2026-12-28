using Enums;
using Items.Models;
using Items.Utilities;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// Rift loot (design rift-fights §7, major-items #2): a rift drop one rarity up, Rift Shards, and the Forge's rift-touch
/// they buy. The rules alone; the service tests are in <see cref="ForgeTests"/> and <see cref="RiftFightTests"/>.
/// </summary>
public class RiftLootTests
{
    private static readonly ItemTemplate[] Templates =
    {
        new() { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon },
    };

    [Theory]
    [InlineData(ItemRarityTypes.Common, ItemRarityTypes.Magic)]
    [InlineData(ItemRarityTypes.Uncommon, ItemRarityTypes.Magic)]
    [InlineData(ItemRarityTypes.Magic, ItemRarityTypes.Rare)]
    [InlineData(ItemRarityTypes.Rare, ItemRarityTypes.Legendary)]
    [InlineData(ItemRarityTypes.Legendary, ItemRarityTypes.Legendary)]   // no higher at home (2.73.0)
    public void ARiftDrop_IsOneRarityUp_AtLeastMagic(ItemRarityTypes rolled, ItemRarityTypes expected) =>
        Assert.Equal(expected, RiftLoot.RiftRarity(rolled));

    [Fact]
    public void ARiftDrop_InASeasonFromBefore_StillClimbsToGodLike()
    {
        Assert.Equal(ItemRarityTypes.Riftforged, RiftLoot.RiftRarity(ItemRarityTypes.Legendary, RarityOdds.BeforeWorlds));
        Assert.Equal(ItemRarityTypes.GodLike, RiftLoot.RiftRarity(ItemRarityTypes.Riftforged, RarityOdds.BeforeWorlds));
    }

    [Fact]
    public void Shards_GrowWithTheSite()
    {
        Assert.Equal((1, 3), RiftLoot.ShardsForWin(RiftKind.Lesser, 0));
        Assert.Equal((1, 3), RiftLoot.ShardsForWin(RiftKind.Great, 0));
        Assert.Equal((2, 4), RiftLoot.ShardsForWin(RiftKind.Great, 1));
        Assert.Equal((3, 5), RiftLoot.ShardsForWin(RiftKind.Great, RiftRules.HeartIndex));
    }

    [Fact]
    public void EveryRiftRun_DropsARiftPieceAndItsShards_WithinTheFight()
    {
        for (int seed = 0; seed < 200; seed++)
        {
            var random = new Random(seed);
            var drops = RiftLoot.Roll(RiftKind.Great, 1, 20, planned: 60, waves: 5, Templates, random);
            Assert.Contains(drops, d => d.Item != null && d.Item.Rarity >= ItemRarityTypes.Magic && d.Kill == 30);
            int shards = drops.Where(d => d.Material == RiftLoot.ShardName).Sum(d => d.Quantity);
            Assert.InRange(shards, 2, 4 + 5);   // the Hollow's 2-4, and at most one a wave's elite
            Assert.All(drops, d => Assert.InRange(d.Kill, 1, 60));
        }
    }

    [Fact]
    public void TheLord_IsWorthAChanceAtAnotherPiece()
    {
        int extra = 0;
        for (int seed = 0; seed < 400; seed++)
        {
            var drops = RiftLoot.Roll(RiftKind.Great, RiftRules.HeartIndex, 30, 60, 5, Templates, new Random(seed));
            if (drops.Any(d => d.Item != null && d.Kill == 54)) extra++;
        }
        Assert.InRange(extra, 140, 260);   // ~50%
    }

    [Fact]
    public void AnOrdinaryFight_NeverDropsARiftShard()
    {
        // An ordinary drop picks its category by weight first, and Rift Shards have none.
        var random = new Random(7);
        for (int i = 0; i < 5000; i++)
            Assert.NotEqual(MaterialCategory.RiftShard, MaterialRewardCalculator.SelectCategory(25, random));
    }

    // -----------------------------------------------------------------
    // Rift-touch
    // -----------------------------------------------------------------

    private static ItemSaveData Piece(ItemTypes type = ItemTypes.Weapon, ItemRarityTypes rarity = ItemRarityTypes.Magic, int tier = 3)
    {
        var t = (ItemPowerTier)tier;
        return new ItemSaveData
        {
            Id = "piece", ItemName = "Cinder Blade", ItemType = type, ItemCount = 1, Rarity = rarity, PowerTier = t,
            ExplicitAttributes = new List<ItemExplicitAttribute>
            {
                new() { Type = ItemExplicitTypes.Health, Value = 0.8f * ItemAttributeRoller.MaxExplicitValue(ItemExplicitTypes.Health, t, rarity, false) },
            },
        };
    }

    private static readonly List<ItemExplicitTypes> WeaponPool = new() { ItemExplicitTypes.AffinityDamageFlat, ItemExplicitTypes.AffinityDamagePercent };
    private static readonly List<ItemExplicitTypes> ArmourPool = new() { ItemExplicitTypes.AffinityDefenseFlat, ItemExplicitTypes.Health };

    [Fact]
    public void ARiftTouch_AddsOneLargerDarkOrArcaneLine_OutsideTheCount()
    {
        var piece = Piece();
        ForgeRules.RiftTouch(piece, AffinityTypes.Dark, new Random(1), WeaponPool);

        var line = Assert.Single(piece.ExplicitAttributes, a => a.IsRiftTouched);
        Assert.Equal(ItemExplicitTypes.AffinityDamagePercent, line.Type);
        Assert.Equal(AffinityTypes.Dark, line.AffinityType);
        float ordinaryMax = ItemAttributeRoller.MaxExplicitValue(line.Type, piece.PowerTier, piece.Rarity, false);
        Assert.InRange(line.Value, 0.5f * ordinaryMax * ForgeRules.RiftTouchFactor, ordinaryMax * ForgeRules.RiftTouchFactor);
        Assert.False(ForgeRules.IsOrdinary(line));
        Assert.Equal(1, piece.ExplicitAttributes.Count(ForgeRules.IsOrdinary));
        Assert.True(ForgeRules.IsRiftTouched(piece));
    }

    [Fact]
    public void Armour_IsTouchedWithDefense()
    {
        var piece = Piece(ItemTypes.BodyArmor);
        ForgeRules.RiftTouch(piece, AffinityTypes.Arcane, new Random(1), ArmourPool);
        Assert.Equal(ItemExplicitTypes.AffinityDefensePercent, piece.ExplicitAttributes.Single(a => a.IsRiftTouched).Type);
    }

    [Fact]
    public void APieceTakesOneTouch_OfTheRiftsOwnAffinities()
    {
        var piece = Piece();
        Assert.Null(ForgeRules.CantRiftTouch(piece, AffinityTypes.Arcane));
        Assert.NotNull(ForgeRules.CantRiftTouch(piece, AffinityTypes.Fire));
        ForgeRules.RiftTouch(piece, AffinityTypes.Arcane, new Random(1), WeaponPool);
        Assert.Contains("already", ForgeRules.CantRiftTouch(piece, AffinityTypes.Dark));
    }

    [Fact]
    public void AReforge_KeepsTheTouch_AndAnUpgradeRaisesItInItsOwnRange()
    {
        var piece = Piece();
        ForgeRules.RiftTouch(piece, AffinityTypes.Dark, new Random(3), WeaponPool);
        var touched = piece.ExplicitAttributes.Single(a => a.IsRiftTouched);
        double quality = touched.Value / ForgeRules.RiftTouchMax(touched.Type, piece.PowerTier, piece.Rarity);

        ForgeRules.Reforge(piece, WeaponPool);
        Assert.Same(touched, piece.ExplicitAttributes.Single(a => a.IsRiftTouched));

        int ordinary = piece.ExplicitAttributes.Count(ForgeRules.IsOrdinary);
        Assert.Equal(Math.Max(0, ItemAttributeRoller.GetTotalExplicitCount(ItemPowerTier.Tier4, piece.Rarity) - ordinary),
            ForgeRules.SlotsOpened(piece, ItemPowerTier.Tier4, piece.Rarity));

        ForgeRules.Raise(piece, ItemPowerTier.Tier4, piece.Rarity, null);
        Assert.Equal(quality, touched.Value / ForgeRules.RiftTouchMax(touched.Type, ItemPowerTier.Tier4, piece.Rarity), 3);
    }

    [Fact]
    public void ATouch_CostsShardsAndTheWorthItAdds_AndBreakingDownGivesSomeBack()
    {
        var piece = Piece();
        var cost = ForgeRules.RiftTouchCost(piece, AffinityTypes.Dark, WeaponPool);
        var shards = Assert.Single(cost.Materials);
        Assert.Equal((RiftLoot.ShardName, ForgeRules.RiftTouchShards), (shards.MaterialName, shards.Quantity));
        long added = BazaarAssay.PriceOf(ForgeRules.PreviewRiftTouch(piece, AffinityTypes.Dark, WeaponPool)) - BazaarAssay.PriceOf(piece);
        Assert.Equal(ForgeRules.RiftTouchGoldPerTier * 3 + Math.Max(0, added), cost.Gold);

        Assert.DoesNotContain(ForgeRules.SalvageTable(piece, _ => null), l => l.MaterialName == RiftLoot.ShardName);
        ForgeRules.RiftTouch(piece, AffinityTypes.Dark, new Random(1), WeaponPool);
        Assert.Contains(ForgeRules.SalvageTable(piece, _ => null),
            l => l.MaterialName == RiftLoot.ShardName && l.Quantity == ForgeRules.RiftTouchSalvage && l.Chance == 1.0);
        Assert.Contains("Rift-touches", ForgeRules.ForgeUse(MaterialCategory.RiftShard, MaterialTier.Tier2, null));
    }
}
