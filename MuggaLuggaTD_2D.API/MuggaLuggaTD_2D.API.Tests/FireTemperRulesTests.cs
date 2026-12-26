using System.Text.Json;
using Enums;
using Items.Models;
using MuggaLuggaTD.Shared.Gameplay;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// Overtemper and Rekindle (docs/design/furnace.md §7). The steps are a number applied when a piece is read: every reader sees
/// 6% more a step, and the saved lines never move.
/// </summary>
public class FireTemperRulesTests
{
    private static ItemSaveData Top(int steps = 0, ItemImplicitTypes implicitType = ItemImplicitTypes.IncreasedRange) => new()
    {
        Id = "top", ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon, ItemCount = 1, Rarity = ItemRarityTypes.Legendary,
        PowerTier = ItemPowerTier.Tier10, FireTemper = steps,
        ImplicitAttribute = new ItemImplicitAttribute { Type = implicitType, Value = 20 },
        ExplicitAttributes = new List<ItemExplicitAttribute>
        {
            new() { Type = ItemExplicitTypes.Health, Value = 100 },
            new() { Type = ItemExplicitTypes.AffinityDamagePercent, AffinityType = AffinityTypes.Fire, Value = 50, IsInfluenceBonus = true },
            new() { Type = ItemExplicitTypes.AffinityDamagePercent, AffinityType = AffinityTypes.Dark, Value = 30, IsRiftTouched = true },
            new() { Type = ItemExplicitTypes.CooldownPercent, Value = 5, Gem = "Jade" },
        },
    };

    [Fact]
    public void ThreeSteps_ReadEighteenPercentHigher_AndTheSavedLinesStay()
    {
        var item = Top(3);
        var lines = FireTemperRules.LinesOf(item);
        Assert.Equal(118, lines[0].Value, 3);
        Assert.Equal(59, lines[1].Value, 3);
        Assert.Equal(35.4, lines[2].Value, 3);
        Assert.Equal(5, lines[3].Value);   // a gem gives what it gives
        Assert.True(lines[1].IsInfluenceBonus && lines[2].IsRiftTouched);
        Assert.Equal(23.6, FireTemperRules.ImplicitOf(item)!.Value, 3);
        Assert.Equal(118, WeaponRules.Damage(100, ItemPowerTier.Tier1, ItemRarityTypes.Rare, 3));

        Assert.Equal(100, item.ExplicitAttributes[0].Value);
        Assert.Equal(20, item.ImplicitAttribute!.Value);
    }

    /// <summary>The stat code cuts to whole numbers, so a raised value must never land a hair under one.</summary>
    [Fact]
    public void ARaisedLine_NeverLandsAHairUnderAWholeNumber()
    {
        for (int steps = 1; steps <= 40; steps++)
        {
            var item = Top(steps);
            for (int value = 50; value <= 2000; value += 50)   // 6% of 50 is 3, so every one of these is whole
            {
                item.ExplicitAttributes[0].Value = value;
                Assert.Equal(value + value / 50 * 3 * steps, (long)FireTemperRules.LinesOf(item)[0].Value);
            }
        }
    }

    [Theory]
    [InlineData(ItemImplicitTypes.ProjectileCount)]
    [InlineData(ItemImplicitTypes.ProjectilePierceCount)]
    [InlineData(ItemImplicitTypes.ChainingCount)]
    public void AnImplicitThatCountsWholeThings_IsNotRaised(ItemImplicitTypes type) =>
        Assert.Equal(20, FireTemperRules.ImplicitOf(Top(5, type))!.Value);

    [Fact]
    public void AStepIsWorthATierOfPower_AndTheBazaarStillAsksForTierTen()
    {
        float plain = PartyPowerCalculator.CalculateItemPower(Top());
        Assert.Equal(plain + 3 * PartyPowerCalculator.POWER_PER_ITEM_TIER, PartyPowerCalculator.CalculateItemPower(Top(3)));
        Assert.Equal(27, BazaarAssay.HeroLevelFor(Top(6)));
        Assert.True(BazaarAssay.PriceOf(Top(3)) > BazaarAssay.PriceOf(Top()));
    }

    [Theory]
    [InlineData(1, "Living Ember", 10, 0.50, 30, 1.00)]
    [InlineData(2, "Bright Ember", 20, 0.50, 45, 0.85)]
    [InlineData(3, "White Ember", 40, 0.50, 70, 0.70)]
    [InlineData(4, "White Ember", 80, 0.40, 160, 0.60)]
    [InlineData(5, "White Ember", 160, 0.40, 320, 0.60)]
    public void EachStepTakesWhatTheTableSays(int step, string ember, int least, double leastChance, int most, double mostChance)
    {
        var takes = FireTemperRules.StepTo(step);
        Assert.Equal((ember, least, most), (takes.Ember, takes.Least, takes.Most));
        Assert.Equal(leastChance, takes.ChanceOf(least), 6);
        Assert.Equal(mostChance, takes.ChanceOf(most), 6);
        Assert.Equal(mostChance, takes.ChanceOf(most * 10), 6);
        var choices = takes.Choices();
        Assert.Equal((least, most), (choices.First(), choices.Last()));
        Assert.True(choices.Zip(choices.Skip(1)).All(p => p.First < p.Second));
    }

    /// <summary>The spec's own sums, falls counted: about 20, 76, 200, 550 and 1,300 Embers to stand at +1 to +5.</summary>
    [Fact]
    public void PlayedTheCheapestWay_TheStepsCostWhatTheSpecSays()
    {
        double[] expected = { 20, 76, 200, 550, 1300 };
        double before = 0, total = 0;
        for (int step = 1; step <= expected.Length; step++)
        {
            var takes = FireTemperRules.StepTo(step);
            // A failure at step 1 loses nothing; a later one drops a step, which has to be bought again.
            double cheapest = takes.Choices().Min(n => (n + (1 - takes.ChanceOf(n)) * before) / takes.ChanceOf(n));
            total += cheapest;
            before = cheapest;
            Assert.InRange(total, expected[step - 1] * 0.95, expected[step - 1] * 1.05);
        }
    }

    [Fact]
    public void AVeryHighStep_StillHasAWholePrice()
    {
        var takes = FireTemperRules.StepTo(500);
        Assert.True(takes.Least > 0 && takes.Most > takes.Least && takes.Choices().Count < 10);
    }

    [Fact]
    public void AFailure_CostsAStep_ExceptAtTheFirst()
    {
        Assert.Equal(new[] { 0, 0, 1, 2, 3 }, Enumerable.Range(0, 5).Select(FireTemperRules.AfterFailing));
        var item = Top(3);
        Assert.False(FireTemperRules.Overtemper(item, 80, new Fixed(0.99)));
        Assert.Equal(2, item.FireTemper);
        Assert.True(FireTemperRules.Overtemper(item, 70, new Fixed(0.0)));
        Assert.Equal(3, item.FireTemper);
        Assert.Equal(100, item.ExplicitAttributes[0].Value);   // up and down again, and nothing drifted
    }

    [Fact]
    public void OnlyTierTen_OnlyTheNextStep_OnlyItsEmbers()
    {
        var nine = Top();
        nine.PowerTier = ItemPowerTier.Tier9;
        Assert.NotNull(FireTemperRules.CantOvertemper(nine));
        Assert.Null(FireTemperRules.CantOvertemper(Top(1), 2, 20));
        Assert.NotNull(FireTemperRules.CantOvertemper(Top(1), 1, 20));
        Assert.NotNull(FireTemperRules.CantOvertemper(Top(1), 3, 40));
        Assert.NotNull(FireTemperRules.CantOvertemper(Top(1), 2, 19));
        Assert.NotNull(FireTemperRules.CantOvertemper(Top(1), 2, 46));
        Assert.NotNull(FireTemperRules.CantOvertemper(Top(), 1, -5));
    }

    [Fact]
    public void ATryCostsAtLeastTheWorthItCouldAdd()
    {
        var item = Top(1);
        var cost = FireTemperRules.OvertemperCost(item, 45);
        Assert.Equal(("Bright Ember", 45), (cost.Materials.Single().MaterialName, cost.Materials.Single().Quantity));
        Assert.Equal(2 * FireTemperRules.GoldPerStep + BazaarAssay.PriceOf(Top(2)) - BazaarAssay.PriceOf(item), cost.Gold);
    }

    /// <summary>The other actions work on the plain piece and carry the steps: nothing they do reads or grows them.</summary>
    [Fact]
    public void TheOtherActions_KeepTheSteps_AndDoWhatTheyDoToAPlainPiece()
    {
        foreach (var act in new Action<ItemSaveData>[]
        {
            i => ForgeRules.Ascend(i, new Fixed(0.5)),
            i => ForgeRules.Imbue(i, AffinityTypes.Fire),
            i => ForgeRules.Reforge(i),
            i => ForgeRules.RiftTouch(i, AffinityTypes.Dark, new Fixed(0.5)),
            i => GemRules.Set(i, "Garnet"),
        })
        {
            var tempered = Top(4);
            tempered.Rarity = ItemRarityTypes.Rare;
            act(tempered);
            Assert.Equal(4, tempered.FireTemper);
        }

        ItemSaveData plain = Top(), fired = Top(4);
        plain.Rarity = fired.Rarity = ItemRarityTypes.Rare;
        ForgeRules.Ascend(plain, new Fixed(0.5));
        ForgeRules.Ascend(fired, new Fixed(0.5));
        Assert.Equal(plain.ExplicitAttributes[0].Value, fired.ExplicitAttributes[0].Value);
        Assert.Equal(4, ForgeRules.Copy(Top(4)).FireTemper);
    }

    [Fact]
    public void ASaveFromBeforeTheField_ReadsAsNone_AndTheStepsSurviveAStore()
    {
        var json = JsonSerializer.SerializeToNode(Top(2))!.AsObject();
        Assert.Equal(2, json.Deserialize<ItemSaveData>()!.FireTemper);
        Assert.True(json.Remove("FireTemper"));
        Assert.Equal(0, FireTemperRules.StepsOf(json.Deserialize<ItemSaveData>()));
    }

    [Fact]
    public void Rekindling_IsForAPieceOutOfReforges_AndHappensOnce()
    {
        var item = Top();
        item.Reforges = 1;
        Assert.NotNull(FireTemperRules.CantRekindle(item));
        item.Reforges = 2;
        Assert.Null(FireTemperRules.CantRekindle(item));
        Assert.Equal(2, ForgeRules.ReforgesInLife(item));
        ForgeRules.Reforge(item);
        Assert.Equal((3, 3, 0), (item.Reforges, ForgeRules.ReforgesInLife(item), ForgeRules.ReforgesLeft(item)));
        Assert.NotNull(FireTemperRules.CantRekindle(item));
        Assert.NotNull(ForgeRules.CantReforge(item));
    }

    [Fact]
    public void TheMaterialsHaveTheirPrices_AndCindersAreNotTraded()
    {
        Assert.Equal(new long[] { 1_000, 4_000, 15_000 }, new[] { MaterialTier.Tier1, MaterialTier.Tier2, MaterialTier.Tier3 }
            .Select(t => BazaarAssay.PriceOf(MaterialCategory.Ember, t)));
        Assert.Equal(25_000, BazaarAssay.PriceOf(MaterialCategory.Ash, MaterialTier.Tier3));
        Assert.NotNull(BazaarAssay.NotTraded(MaterialCategory.Cinder));
        Assert.All(Enum.GetValues<MaterialCategory>().Where(c => c != MaterialCategory.Cinder), c => Assert.Null(BazaarAssay.NotTraded(c)));
        Assert.NotNull(BazaarAssay.TooStrongFor(MaterialCategory.Ember, 26));
        Assert.Null(BazaarAssay.TooStrongFor(MaterialCategory.Ash, 27));
        Assert.Null(BazaarAssay.TooStrongFor(MaterialCategory.Essence, 1));
    }

    [Fact]
    public void NoOrdinaryFight_EverRollsThem()
    {
        var random = new Random(7);
        for (int i = 0; i < 5000; i++)
            Assert.True(MaterialRewardCalculator.SelectCategory(45, random) < MaterialCategory.Cinder);
    }

    /// <summary>The names the rules spend by are the names content knows them by.</summary>
    [Fact]
    public void ContentHasEveryMaterialTheRulesName()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "MuggaLuggaTD_2D.API", "GameContent", "MaterialData.json"))) dir = dir.Parent;
        var materials = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(
            Path.Combine(dir.FullName, "MuggaLuggaTD_2D.API", "GameContent", "MaterialData.json")))!["Materials"]!.AsArray();
        foreach (var (name, category, tier) in new[]
        {
            (FireTemperRules.Cinder, MaterialCategory.Cinder, 1), (FireTemperRules.LivingEmber, MaterialCategory.Ember, 1),
            (FireTemperRules.BrightEmber, MaterialCategory.Ember, 2), (FireTemperRules.WhiteEmber, MaterialCategory.Ember, 3),
            (FireTemperRules.PhoenixAsh, MaterialCategory.Ash, 3),
        })
        {
            var found = materials.Single(m => (string?)m!["ItemName"] == name)!;
            Assert.Equal(((int)category, tier), ((int)found["Category"]!, (int)found["Tier"]!));
        }
    }

    /// <summary>A die that always shows the same.</summary>
    private sealed class Fixed(double value) : Random
    {
        protected override double Sample() => value;
        public override double NextDouble() => value;
    }
}
