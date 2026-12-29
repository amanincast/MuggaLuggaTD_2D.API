using System.Collections.Generic;
using System.IO;
using System.Linq;
using Abilities.Models;
using Enums;
using Items.Models;
using MuggaLuggaTD.Shared.Gameplay;
using Newtonsoft.Json.Linq;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>Healing grows with level and with gear's % damage (design cleric-healing, Mike 2026-12-12).</summary>
public class HealingRulesTests
{
    private static List<GameAbility> Abilities()
    {
        var dir = new DirectoryInfo(System.AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "MuggaLuggaTD_2D.API", "GameContent", "AbilityData.json")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var text = File.ReadAllText(Path.Combine(dir!.FullName, "MuggaLuggaTD_2D.API", "GameContent", "AbilityData.json"));
        return JObject.Parse(text, new JsonLoadSettings { CommentHandling = CommentHandling.Ignore })["Abilities"]!.ToObject<List<GameAbility>>()!;
    }

    private static long HealOf(string link, long level) =>
        AbilityResolver.Resolve(new AbilitySaveData { AbilityLinkName = link }, Abilities(), level)!.Healing.GetCurrentValue() ?? 0;

    [Theory]
    [InlineData("Smite_1", 6, 9, 13, 16)]
    [InlineData("Mend_1", 15, 23, 32, 41)]
    [InlineData("Sanctuary_1", 8, 12, 17, 22)]
    public void TheShippedHealsGrowWithLevel_AndLevelOneIsAsItWas(string link, long at1, long at10, long at20, long at30)
    {
        Assert.Equal(at1, HealOf(link, 1));
        Assert.Equal(at10, HealOf(link, 10));
        Assert.Equal(at20, HealOf(link, 20));
        Assert.Equal(at30, HealOf(link, 30));
    }

    [Fact]
    public void HealingGrowsAtTheRateEnemyDamageDoes() =>
        Assert.Equal(EnemyStatScaling.DamagePerLevel, HealingRules.GrowthPerLevel);

    [Fact]
    public void TheTemplateIsNeverGrown()
    {
        var abilities = Abilities();
        var save = new AbilitySaveData { AbilityLinkName = "Mend_1" };
        AbilityResolver.Resolve(save, abilities, 30);

        Assert.Equal(15, AbilityResolver.Resolve(save, abilities, 1)!.Healing.GetCurrentValue());
    }

    [Fact]
    public void AnAbilityThatHealsNobodyStaysThatWay() => Assert.Equal(0, HealOf("Magic_Missile_1", 30));

    [Theory]
    [InlineData(20, 0, 0)]
    [InlineData(20, 10, 0)]   // half a point rounds to even
    [InlineData(20, 20, 1)]
    [InlineData(20, 70, 4)]
    [InlineData(41, 1014, 104)]   // three average godlike lines: no cap
    public void GearGivesAQuarterOfItsDamagePercent(long grownBase, double percent, long expected) =>
        Assert.Equal(expected, HealingRules.FromGear(grownBase, percent));

    [Fact]
    public void TheServerPricesABasicsGrowthToo()
    {
        // Smite is a basic: it has no awakening context, so its level has to come from the character.
        CharacterSaveData Cleric(long level) => new()
        {
            Id = "c", Level = level,
            MaxHealth = new ModifiablePropertySaveData<long?> { BaseValue = 100, AdjustedBaseValue = 100 },
            Abilities = new List<AbilitySaveData> { new() { AbilityLinkName = "Smite_1" } }
        };
        var abilities = Abilities();
        var gain = PartyPowerCalculator.CalculateCharacterPower(Cleric(30), null, abilities)
                   - PartyPowerCalculator.CalculateCharacterPower(Cleric(1), null, abilities);

        Assert.Equal(29 * PartyPowerCalculator.POWER_PER_LEVEL + (16 - 6) * PartyPowerCalculator.POWER_PER_DAMAGE, gain);
    }
}
