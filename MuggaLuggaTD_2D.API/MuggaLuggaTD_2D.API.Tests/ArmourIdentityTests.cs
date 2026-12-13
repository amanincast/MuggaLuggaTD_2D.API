using Enums;
using Items.Models;
using Items.Utilities;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Migrations;
using Newtonsoft.Json.Linq;
using StateManagement.Models;
using static Enums.ItemExplicitTypes;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// Each armour weight has its own defense (shared 2.22.0, Mike 2026-12-12): plate Defense, leather evasion, mail both at half,
/// cloth an aura shield.
/// </summary>
public class ArmourIdentityTests
{
    private static readonly string[] ArmourSlots = { "Helmets", "BodyArmor", "LegArmor", "Boots", "Gloves" };
    private static readonly Dictionary<string, string> WeightOf = new() { ["Warrior"] = "plate", ["Cleric"] = "mail", ["Archer"] = "leather", ["Mage"] = "cloth" };
    private static readonly ItemExplicitTypes[] Body = { IncreasedDefensePercent, EvasionFlat, EvasionPercent, AuraShield };

    private static JObject Content()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "MuggaLuggaTD_2D.API", "GameContent", "ItemData.json")))
            dir = dir.Parent;
        return JObject.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "MuggaLuggaTD_2D.API", "GameContent", "ItemData.json")),
            new JsonLoadSettings { CommentHandling = CommentHandling.Ignore });
    }

    private static IEnumerable<(int Type, string Name, string Class, List<ItemExplicitTypes> Pool)> Armour() =>
        ArmourSlots.SelectMany(s => (JArray)Content()[s]!).Select(i => ((int)i["ItemType"]!, (string)i["ItemName"]!,
            (string)((JArray)i["Classes"]!).Single()!, i["ExplicitPool"]!.Select(p => Enum.Parse<ItemExplicitTypes>((string)p!)).ToList()));

    private static List<ItemExplicitTypes> PoolOf(string @class) => Armour().First(a => a.Class == @class).Pool;

    [Theory]
    [InlineData("Warrior", new[] { IncreasedDefensePercent })]
    [InlineData("Cleric", new[] { IncreasedDefensePercent, EvasionFlat, EvasionPercent })]
    [InlineData("Archer", new[] { EvasionFlat, EvasionPercent })]
    [InlineData("Mage", new[] { AuraShield })]
    public void EachWeight_RollsItsOwnDefense_AndAllTakeHealthAndResistance(string @class, ItemExplicitTypes[] own)
    {
        var pieces = Armour().Where(a => a.Class == @class).ToList();
        Assert.Equal(5, pieces.Select(p => p.Type).Distinct().Count());
        foreach (var piece in pieces)
        {
            Assert.Equal(own, piece.Pool.Where(Body.Contains));
            Assert.Superset(new HashSet<ItemExplicitTypes> { Health, AffinityDefenseFlat, AffinityDefensePercent }, piece.Pool.ToHashSet());
        }
    }

    [Fact]
    public void OnlyMail_RollsHalfLines_AndOnlyOfDefenseAndEvasion()
    {
        for (int i = 0; i < 400; i++)
        {
            foreach (var @class in WeightOf.Keys)
                foreach (var line in Rolled(PoolOf(@class)))
                {
                    bool half = @class == "Cleric" && Body.Contains(line.Type);
                    Assert.Equal(half, line.IsHalf);
                    float max = ItemAttributeRoller.MaxExplicitValue(line.Type, ItemPowerTier.Tier6, ItemRarityTypes.Legendary, false) * (half ? 0.5f : 1f);
                    Assert.InRange(line.Value, max * 0.499f, max * 1.001f);
                }
            // A ring or cape gives Defense and evasion too, whole: it has no pool to be mixed.
            Assert.DoesNotContain(Rolled(null).Concat(Rolled(new())), l => l.IsHalf || l.Type == AuraShield);
        }

        static List<ItemExplicitAttribute> Rolled(List<ItemExplicitTypes>? pool)
        {
            var lines = ItemAttributeRoller.RollExplicitAttributes(ItemPowerTier.Tier6, ItemRarityTypes.Legendary, null, pool);
            lines.Add(ItemAttributeRoller.RollAdditionalExplicit(ItemPowerTier.Tier6, ItemRarityTypes.Legendary, Array.Empty<ItemExplicitTypes>(), pool));
            return lines;
        }
    }

    [Fact]
    public void TheForge_KeepsAHalfLineHalf_AtItsOwnQuality()
    {
        float max = ItemAttributeRoller.MaxExplicitValue(EvasionFlat, ItemPowerTier.Tier3, ItemRarityTypes.Magic, false) * 0.5f;
        var mail = new ItemSaveData
        {
            Id = "mail", ItemName = "Hauberk", ItemType = ItemTypes.BodyArmor, PowerTier = ItemPowerTier.Tier3, Rarity = ItemRarityTypes.Magic,
            ExplicitAttributes = new() { new() { Type = EvasionFlat, Value = 0.8f * max, IsHalf = true } },
        };
        ForgeRules.Raise(mail, ItemPowerTier.Tier4, ItemRarityTypes.Rare, null, PoolOf("Cleric"));
        var line = mail.ExplicitAttributes.Single();
        Assert.True(line.IsHalf);
        Assert.Equal(0.8f, line.Value / ForgeRules.MaxValueOf(line, ItemPowerTier.Tier4, ItemRarityTypes.Rare), 3);
        Assert.Equal(0.4f, line.Value / ItemAttributeRoller.MaxExplicitValue(EvasionFlat, ItemPowerTier.Tier4, ItemRarityTypes.Rare, false), 3);
    }

    /// <summary>The player's side of it: about a third of a mage's health in a usual cloth set (Mike agreed 30-40%).</summary>
    [Theory]
    [InlineData(10, 120, ItemPowerTier.Tier4, ItemRarityTypes.Uncommon)]
    [InlineData(23, 188, ItemPowerTier.Tier5, ItemRarityTypes.Magic)]
    public void AUsualClothSet_ShieldsAboutAThirdOfAMagesHealth(int level, int ownHealth, ItemPowerTier tier, ItemRarityTypes rarity)
    {
        const int sets = 4000;
        double shield = 0, health = 0;
        var pool = PoolOf("Mage");
        for (int s = 0; s < sets; s++)
        {
            for (int piece = 0; piece < 5; piece++)
                foreach (var line in ItemAttributeRoller.RollExplicitAttributes(tier, rarity, null, pool))
                    if (line.Type == AuraShield) shield += line.Value;
                    else if (line.Type == Health) health += line.Value;
            for (int relic = 0; relic < 6; relic++)
                health += ItemAttributeRoller.RollExplicitAttributes(tier, rarity).Where(l => l.Type == Health).Sum(l => l.Value);
        }
        double share = shield / sets / (ownHealth + health / sets);
        Assert.True(share is > 0.28 and < 0.40, $"level {level}: shield {shield / sets:0} on {ownHealth + health / sets:0} health, {share:P0}");
    }

    [Fact]
    public void TheMigration_KnowsEveryPieceByItsClass()
    {
        Assert.Equal(Armour().Select(a => (a.Type, a.Name, WeightOf[a.Class])).OrderBy(a => a),
            ArmourIdentity.Weights.Select(w => (w.ItemType, w.Name, w.Weight)).OrderBy(w => w));
    }
}
