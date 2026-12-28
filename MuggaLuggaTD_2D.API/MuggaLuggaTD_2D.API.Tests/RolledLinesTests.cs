using Enums;
using Items.Models;
using Items.Utilities;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>Gems' lines stay on gems (shared 2.15.0, tester 2026-12-12): up to 300% damage and 150% cooldown came on drops.</summary>
public class RolledLinesTests
{
    [Fact]
    public void APieceWithNoPool_NeverRollsALineOnlyAGemGives()
    {
        for (int i = 0; i < 2000; i++)
        {
            var lines = ItemAttributeRoller.RollExplicitAttributes(ItemPowerTier.Tier6, ItemRarityTypes.Legendary);
            lines.Add(ItemAttributeRoller.RollAdditionalExplicit(ItemPowerTier.Tier3, ItemRarityTypes.Rare, Array.Empty<ItemExplicitTypes>()));
            Assert.DoesNotContain(lines, l => l.Type is ItemExplicitTypes.DamagePercent or ItemExplicitTypes.CooldownPercent);
        }
    }

    [Fact]
    public void ACommonHealthLine_IsAtMostTwenty()
    {
        Assert.Equal(20f, ItemAttributeRoller.MaxExplicitValue(ItemExplicitTypes.Health, ItemPowerTier.Tier1, ItemRarityTypes.Common, false), 3);
    }

    [Fact]
    public void EveryLine_IsRolledAnywhere_OnlyAGems_OrOnlyAPools()
    {
        // A new line fails here until someone says which it is.
        var gemOnly = new[] { ItemExplicitTypes.DamagePercent, ItemExplicitTypes.CooldownPercent };
        var poolOnly = new[] { ItemExplicitTypes.AuraShield, ItemExplicitTypes.EvasionFlat, ItemExplicitTypes.EvasionPercent };   // cloth's; leather's, mail's and the Archer's weapons'
        Assert.Equal(Enum.GetValues<ItemExplicitTypes>().OrderBy(t => t), ItemAttributeRoller.RolledTypes.Distinct().Concat(gemOnly).Concat(poolOnly).OrderBy(t => t));
    }
}
