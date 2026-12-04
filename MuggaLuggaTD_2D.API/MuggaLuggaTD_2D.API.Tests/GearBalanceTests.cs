using Enums;
using Items.Models;
using Items.Utilities;
using MuggaLuggaTD.Shared.Gameplay;
using Newtonsoft.Json.Linq;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// Gear balance (shared 1.97.0, Mike 2026-12-04): a purple flat damage attribute added ~+48 to every hit, more than the
/// attack, so a damage set one-shot every tier-3 enemy. Flat damage is smaller, each kind of piece rolls from its own
/// pool, and a weapon's own damage counts.
/// </summary>
public class GearBalanceTests
{
    private static readonly List<ItemExplicitTypes> WeaponPool = new()
        { ItemExplicitTypes.AffinityDamageFlat, ItemExplicitTypes.AffinityDamagePercent, ItemExplicitTypes.EvasionFlat, ItemExplicitTypes.EvasionPercent };
    private static readonly List<ItemExplicitTypes> ArmourPool = new()
        { ItemExplicitTypes.Health, ItemExplicitTypes.IncreasedDefensePercent, ItemExplicitTypes.EvasionFlat, ItemExplicitTypes.EvasionPercent,
          ItemExplicitTypes.AffinityDefenseFlat, ItemExplicitTypes.AffinityDefensePercent };

    [Fact]
    public void APurpleFlatDamageAttributeIsATopUpNotASecondAttack()
    {
        // Rare (purple) at power tier 5: was 32-64, now about 10-19.
        float max = ItemAttributeRoller.MaxExplicitValue(ItemExplicitTypes.AffinityDamageFlat, ItemPowerTier.Tier5, ItemRarityTypes.Rare, false);
        Assert.InRange(max, 19f, 19.5f);
        Assert.Equal(0.3f, ItemAttributeRoller.FlatDamageRescale, 3);
    }

    [Fact]
    public void AWeaponNeverRollsDefenseAndArmourNeverRollsDamage_StarsIncluded()
    {
        var influence = new List<ItemInfluence> { new() { AffinityType = AffinityTypes.Fire, Stars = 3 } };
        for (int i = 0; i < 300; i++)
        {
            var weapon = ItemAttributeRoller.RollExplicitAttributes(ItemPowerTier.Tier6, ItemRarityTypes.Legendary, influence, WeaponPool);
            Assert.DoesNotContain(weapon, a => a.Type is ItemExplicitTypes.AffinityDefenseFlat or ItemExplicitTypes.AffinityDefensePercent
                or ItemExplicitTypes.Health or ItemExplicitTypes.IncreasedDefensePercent);

            var armour = ItemAttributeRoller.RollExplicitAttributes(ItemPowerTier.Tier6, ItemRarityTypes.Legendary, influence, ArmourPool);
            Assert.DoesNotContain(armour, a => a.Type is ItemExplicitTypes.AffinityDamageFlat or ItemExplicitTypes.AffinityDamagePercent);
        }
    }

    [Fact]
    public void ARelicWithNoPoolStillRollsAnything()
    {
        Assert.Equal(2, ItemAttributeRoller.InfluenceTypesFor(null).Length);
        Assert.Equal(new[] { ItemExplicitTypes.AffinityDamageFlat }, ItemAttributeRoller.InfluenceTypesFor(WeaponPool));
        Assert.Equal(new[] { ItemExplicitTypes.AffinityDefenseFlat }, ItemAttributeRoller.InfluenceTypesFor(ArmourPool));
    }

    [Fact]
    public void AWeaponsOwnDamageGrowsWithItsTierAndItsRarity()
    {
        Assert.Equal(10, WeaponRules.Damage(10, ItemPowerTier.Tier1, ItemRarityTypes.Rare));
        Assert.Equal(16, WeaponRules.Damage(10, ItemPowerTier.Tier5, ItemRarityTypes.Rare));
        Assert.Equal(0, WeaponRules.Damage(0, ItemPowerTier.Tier5, ItemRarityTypes.Rare));

        // A green weapon is half a purple one and a godlike twice it: greens must still be a struggle.
        Assert.Equal(8, WeaponRules.Damage(10, ItemPowerTier.Tier5, ItemRarityTypes.Uncommon));
        Assert.Equal(32, WeaponRules.Damage(10, ItemPowerTier.Tier5, ItemRarityTypes.GodLike));
        var rising = new[] { ItemRarityTypes.Common, ItemRarityTypes.Uncommon, ItemRarityTypes.Magic, ItemRarityTypes.Rare,
            ItemRarityTypes.Legendary, ItemRarityTypes.Celestial, ItemRarityTypes.GodLike };
        for (int i = 1; i < rising.Length; i++)
            Assert.True(WeaponRules.RarityFactor(rising[i]) > WeaponRules.RarityFactor(rising[i - 1]));
    }

    [Fact]
    public void TheContentGivesEveryWeaponAndArmourPieceItsPool()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "MuggaLuggaTD_2D.API", "GameContent", "ItemData.json")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var items = JObject.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "MuggaLuggaTD_2D.API", "GameContent", "ItemData.json")),
            new Newtonsoft.Json.Linq.JsonLoadSettings { CommentHandling = Newtonsoft.Json.Linq.CommentHandling.Ignore });

        foreach (var category in new[] { "Weapons", "Offhand", "Helmets", "BodyArmor", "LegArmor", "Boots", "Gloves" })
            foreach (var item in (JArray)items[category]!)
                Assert.True(item["ExplicitPool"] is JArray { Count: > 0 }, $"{category}/{item["ItemName"]} has no pool");
        foreach (var category in new[] { "Rings", "Amulets", "Bracelets", "Capes" })
            foreach (var item in (JArray)items[category]!)
                Assert.Null(item["ExplicitPool"]);
    }
}
