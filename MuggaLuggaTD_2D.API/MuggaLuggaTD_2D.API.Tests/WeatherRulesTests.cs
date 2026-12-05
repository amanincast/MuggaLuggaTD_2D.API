using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// Dynamic weather (docs/design/dynamic-weather.md). What a player should be able to rely on: everyone in a realm sees
/// the same sky; a storm they are told about is one they see; the desert never snows and green land snows only in
/// winter; clear weather is the commonest; and weather does not flicker hour to hour more than its keep chance allows.
/// </summary>
public class WeatherRulesTests
{
    private static readonly BiomeType[] Biomes = Enum.GetValues<BiomeType>();
    private static readonly WeatherSeason[] Seasons = Enum.GetValues<WeatherSeason>();
    private const long Start = 490_000;

    [Fact]
    public void EveryTable_SumsToAHundred_WithNoNegativeWeight()
    {
        foreach (var biome in Biomes)
        foreach (var season in Seasons)
        {
            var w = WeatherRules.Weights(biome, season);
            Assert.Equal(WeatherRules.Rolled.Length, w.Length);
            Assert.Equal(100, w.Sum());
            Assert.All(w, x => Assert.True(x >= 0));
        }
    }

    [Fact]
    public void HeavyFog_IsRarerThanLightFog_AndNeverInTheDesertOrByTheVolcano()
    {
        int light = Array.IndexOf(WeatherRules.Rolled, WeatherKind.Fog), heavy = Array.IndexOf(WeatherRules.Rolled, WeatherKind.HeavyFog);
        foreach (var biome in Biomes)
        foreach (var season in Seasons)
        {
            var w = WeatherRules.Weights(biome, season);
            Assert.True(w[heavy] <= w[light], $"{biome} {season}");
            if (biome == BiomeType.Desert || biome == BiomeType.Volcanic) Assert.Equal(0, w[heavy]);
        }
        Assert.True(WeatherRules.Weights(BiomeType.Swamp, WeatherSeason.Summer)[heavy] > 0, "the swamp has its thick days");
    }

    [Fact]
    public void TheSameRealmRegionAndHour_GiveTheSameWeather_WhateverTheRealmsCase()
    {
        for (long hour = Start; hour < Start + 200; hour++)
            Assert.Equal(
                WeatherRules.Of("Realm-1", "r7", BiomeType.Forest, WeatherSeason.Spring, hour, null),
                WeatherRules.Of("realm-1", "r7", BiomeType.Forest, WeatherSeason.Spring, hour, null));
    }

    [Fact]
    public void AStormCondition_IsAlwaysAStorm_ABlizzardWhereItSnows()
    {
        RegionCondition Storm(long _) => RegionCondition.Storm;
        Assert.Equal(WeatherKind.Storm, WeatherRules.Of("realm", "r1", BiomeType.Grassland, WeatherSeason.Summer, Start, Storm));
        Assert.Equal(WeatherKind.Blizzard, WeatherRules.Of("realm", "r1", BiomeType.Grassland, WeatherSeason.Winter, Start, Storm));
        Assert.Equal(WeatherKind.Blizzard, WeatherRules.Of("realm", "r1", BiomeType.Highland, WeatherSeason.Summer, Start, Storm));
        Assert.Equal(WeatherKind.Storm, WeatherRules.Of("realm", "r1", BiomeType.Desert, WeatherSeason.Winter, Start, Storm));
    }

    [Fact]
    public void WithoutAStormCondition_NoStormEverStarts()
    {
        foreach (var biome in Biomes)
            for (long hour = Start; hour < Start + 2000; hour++)
                Assert.False(WeatherRules.IsStorm(WeatherRules.Of("realm", "r3", biome, WeatherSeason.Summer, hour, null)));
    }

    [Fact]
    public void AStorm_CanRunOnAfterItsCondition_AndAlwaysEnds()
    {
        // One storm hour; the hours after it carry it on only by the keep roll, never past the longest run.
        const long stormHour = Start + 10;
        RegionCondition Once(long h) => h == stormHour ? RegionCondition.Storm : RegionCondition.None;
        int ranOn = 0;
        for (int r = 0; r < 200; r++)
        {
            string id = "r" + r;
            int run = 0;
            for (long h = stormHour + 1; h <= stormHour + WeatherRules.LongestRunOn + 1; h++)
            {
                if (!WeatherRules.IsStorm(WeatherRules.Of("realm", id, BiomeType.Forest, WeatherSeason.Summer, h, Once))) break;
                run++;
            }
            Assert.True(run <= WeatherRules.LongestRunOn);
            if (run > 0) ranOn++;
        }
        // About 40% of storms run into a second hour.
        Assert.InRange(ranOn, 50, 110);
    }

    [Fact]
    public void TheDesertNeverSnows_AndGreenLandSnowsOnlyInWinter()
    {
        for (long hour = Start; hour < Start + 3000; hour++)
        {
            foreach (var season in Seasons)
                Assert.NotEqual(WeatherKind.Snow, WeatherRules.Of("realm", "d", BiomeType.Desert, season, hour, null));
            foreach (var season in new[] { WeatherSeason.Spring, WeatherSeason.Summer, WeatherSeason.Harvest })
                Assert.NotEqual(WeatherKind.Snow, WeatherRules.Of("realm", "g", BiomeType.Grassland, season, hour, null));
            Assert.NotEqual(WeatherKind.Rain, WeatherRules.Of("realm", "g", BiomeType.Grassland, WeatherSeason.Winter, hour, null));
            Assert.NotEqual(WeatherKind.Rain, WeatherRules.Of("realm", "h", BiomeType.Highland, WeatherSeason.Summer, hour, null));
        }
    }

    [Fact]
    public void OverManyHours_EachKindComesUpAboutAsOftenAsItsTableSays()
    {
        foreach (var biome in Biomes)
        {
            var w = WeatherRules.Weights(biome, WeatherSeason.Summer);
            var counts = new int[w.Length];
            const int hours = 20_000;
            for (long hour = Start; hour < Start + hours; hour++)
            {
                var kind = WeatherRules.Table("realm", "r1", biome, WeatherSeason.Summer, hour);
                counts[Array.IndexOf(WeatherRules.Rolled, kind)]++;
            }
            for (int i = 0; i < w.Length; i++)
                Assert.InRange(counts[i] * 100.0 / hours, w[i] - 2.0, w[i] + 2.0);
        }
    }

    [Fact]
    public void ClearIsTheCommonestWeather_Everywhere_InEverySeason()
    {
        foreach (var biome in Biomes)
        foreach (var season in Seasons)
        {
            var w = WeatherRules.Weights(biome, season);
            Assert.True(w[0] >= 45, $"{biome} {season}: clear {w[0]}");
            Assert.Equal(w[0], w.Max());
        }
    }

    [Fact]
    public void WeatherChangesHourToHour_ButNotEveryHour()
    {
        int same = 0;
        const int hours = 5000;
        var last = WeatherRules.Of("realm", "r1", BiomeType.Forest, WeatherSeason.Summer, Start, null);
        for (long hour = Start + 1; hour <= Start + hours; hour++)
        {
            var now = WeatherRules.Of("realm", "r1", BiomeType.Forest, WeatherSeason.Summer, hour, null);
            if (now == last) same++;
            last = now;
        }
        // Kept ~40% of hours, plus a fresh roll that happens to match (clear is common): well above chance, well below always.
        double share = same * 1.0 / hours;
        Assert.InRange(share, 0.55, 0.85);
    }

    [Fact]
    public void RegionsChangeAtDifferentTimes()
    {
        var a = Enumerable.Range(0, 48).Select(h => WeatherRules.Of("realm", "a", BiomeType.Forest, WeatherSeason.Summer, Start + h, null));
        var b = Enumerable.Range(0, 48).Select(h => WeatherRules.Of("realm", "b", BiomeType.Forest, WeatherSeason.Summer, Start + h, null));
        Assert.NotEqual(a.ToList(), b.ToList());
    }
}
