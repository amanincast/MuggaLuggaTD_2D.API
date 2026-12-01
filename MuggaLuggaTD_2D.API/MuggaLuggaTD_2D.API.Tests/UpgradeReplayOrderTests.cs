using Abilities.Handlers;
using Abilities.Models;
using Enums;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// One replay order for every upgrade (shared 1.92.0, ClickUp 16).
///
/// <para>The upgrades were replayed one at a time, each sorting only its own modifiers. The base-type strategies end
/// by setting AdjustedValue to AdjustedBaseValue, so a % pick taken after a flat pick wiped it: Heavier Bolt (+8)
/// then Focused Bolt (+10%) read DAMAGE 28 -> 22 on the card and fought with 22. Now the modifiers of all the
/// upgrades are applied in one priority order, so the order a player picks them in no longer matters.</para>
/// </summary>
public class UpgradeReplayOrderTests
{
    private static GameAbility Bolt(long damage = 20) => new()
    {
        AbilityName = "Test Bolt",
        AbilityLinkName = "Test_Bolt_1",
        Range = new AbilityModifiableProperty<float?> { BaseValue = 10f },
        ActivationCooldown = new AbilityModifiableProperty<double?> { BaseValue = 5.0 },
        AffinityStats = new List<AbilityAffinityStat>
        {
            new() { AffinityType = AffinityTypes.Fire, Damage = new AbilityModifiableProperty<long?> { BaseValue = damage } }
        }
    };

    private static AbilityUpgrade Upgrade(string name, AbilityUpgradeModifierTypes type, double value, string property = "Damage")
        => new()
        {
            Name = name,
            Description = name,
            Modifiers = new List<AbilityModifier> { new() { UpgradeModifierType = type, Value = value, Property = property } }
        };

    private static AbilityUpgrade Heavier => Upgrade("Heavier Bolt", AbilityUpgradeModifierTypes.FlatIncrease, 8);
    private static AbilityUpgrade Focused => Upgrade("Focused Bolt", AbilityUpgradeModifierTypes.BaseMultiplierIncrease, 0.10);

    private static long Damage(GameAbility ability) => ability.AffinityStats[0].GetDamageValue();

    [Fact]
    public void AFlatPick_SurvivesALaterPercentPick()
    {
        var bolt = Bolt();
        bolt.ApplyAbilityUpgrade(Heavier);
        Assert.Equal(28, Damage(bolt));

        bolt.ApplyAbilityUpgrade(Focused);

        // 20 x 1.1 + 8, not 22 (the +8 wiped).
        Assert.Equal(30, Damage(bolt));
    }

    [Fact]
    public void TheOrderOfPicks_DoesNotMatter()
    {
        var flatFirst = Bolt();
        flatFirst.ApplyAbilityUpgrade(Heavier);
        flatFirst.ApplyAbilityUpgrade(Focused);

        var percentFirst = Bolt();
        percentFirst.ApplyAbilityUpgrade(Focused);
        percentFirst.ApplyAbilityUpgrade(Heavier);

        Assert.Equal(Damage(percentFirst), Damage(flatFirst));
    }

    [Fact]
    public void ADerivedPercent_DoesNotWipeAPickedFlat()
    {
        // A talent or awakening (derived, replayed first) that is a base %, with a flat pick on top.
        var bolt = Bolt();
        bolt.DerivedUpgrades = new List<AbilityUpgrade> { Focused };
        bolt.ApplyAbilityUpgrade(Heavier);

        Assert.Equal(30, Damage(bolt));
    }

    [Fact]
    public void AFlatTalent_SurvivesAPercentTalent_OnOneStat()
    {
        // Talents mixing More (flat) with Percent on one stat, in either order.
        var a = Bolt();
        UpgradeModifierHandler.ApplyUpgrades(a, new List<AbilityUpgrade>
        {
            Upgrade("flat range", AbilityUpgradeModifierTypes.FlatIncrease, 2, "Range"),
            Upgrade("% range", AbilityUpgradeModifierTypes.BaseMultiplierIncrease, 0.5, "Range"),
        });

        var b = Bolt();
        UpgradeModifierHandler.ApplyUpgrades(b, new List<AbilityUpgrade>
        {
            Upgrade("% range", AbilityUpgradeModifierTypes.BaseMultiplierIncrease, 0.5, "Range"),
            Upgrade("flat range", AbilityUpgradeModifierTypes.FlatIncrease, 2, "Range"),
        });

        Assert.Equal(17f, a.Range.GetCurrentValue());
        Assert.Equal(17f, b.Range.GetCurrentValue());
    }

    [Fact]
    public void Reset_PutsEveryNumberBackToItsBase()
    {
        var bolt = Bolt();
        bolt.ApplyAbilityUpgrade(Heavier);
        bolt.ApplyAbilityUpgrade(Upgrade("Longer", AbilityUpgradeModifierTypes.FlatIncrease, 3, "Range"));

        UpgradeModifierHandler.Reset(bolt);

        Assert.Equal(20, Damage(bolt));
        Assert.Equal(10f, bolt.Range.GetCurrentValue());
    }

    [Fact]
    public void ALaterSpriteOverride_StillWins()
    {
        var bolt = Bolt();
        var first = Heavier;
        first.SpriteLibraryAssetLocation = "first";
        var second = Focused;
        second.SpriteLibraryAssetLocation = "second";

        UpgradeModifierHandler.ApplyUpgrades(bolt, new List<AbilityUpgrade> { first, second });

        Assert.Equal("second", bolt.SpriteLibraryAssetLocation);
    }
}
