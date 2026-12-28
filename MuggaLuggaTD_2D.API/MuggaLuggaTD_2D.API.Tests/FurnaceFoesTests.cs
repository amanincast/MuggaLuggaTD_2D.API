using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>Who comes in the Furnace's waves, and whose turn a boss wave is (furnace F8).</summary>
public class FurnaceFoesTests
{
    [Fact]
    public void ABossFromWaveForty_IsHastedOrWarded_AndBothComeUp()
    {
        var seen = new HashSet<RiftMutator>();
        for (int seed = 1; seed <= 40; seed++)
            for (int wave = 1; wave <= 120; wave++)
            {
                var modifier = FurnaceRules.ModifierOf(seed, wave);
                Assert.Equal(wave >= 40 && wave % 10 == 0, modifier.HasValue);
                if (modifier is RiftMutator one) seen.Add(one);
            }
        Assert.Equal(new[] { RiftMutator.Hasted, RiftMutator.Warded }, seen.OrderBy(m => m));
    }

    private static FurnaceFoe[] Foes(int seed, int wave) => FurnaceRules.FoesOf(seed, FurnaceRules.Wave(seed, wave));

    [Fact]
    public void TheFourBossesTakeTurns()
    {
        Assert.Equal(new[] { FurnaceBoss.KilnLord, FurnaceBoss.AshMother, FurnaceBoss.PaleFlame, FurnaceBoss.CinderOracle, FurnaceBoss.KilnLord },
            new[] { 10, 20, 30, 40, 50 }.Select(FurnaceRules.BossOf));
        Assert.Equal(Enum.GetValues<FurnaceBoss>().Length, Enumerable.Range(1, 4).Select(i => FurnaceRules.BossOf(i * 10)).Distinct().Count());
    }

    [Fact]
    public void EveryPlaceOfAWaveIsFilled_AndAlwaysTheSame()
    {
        for (int seed = 1; seed <= 60; seed++)
            for (int wave = 1; wave <= 60; wave++)
            {
                var foes = Foes(seed, wave);
                Assert.Equal(FurnaceRules.HusksIn(wave), foes.Length);
                Assert.Equal(foes, Foes(seed, wave));
                Assert.True(foes.Count(f => f == FurnaceFoe.Husk) * 2 > foes.Length, $"most are husks still: seed {seed} wave {wave}");
            }
    }

    [Fact]
    public void EachKindBeginsWithItsWave()
    {
        for (int seed = 1; seed <= 60; seed++)
        {
            Assert.All(Foes(seed, FurnaceRules.FirstSparklingWave - 1), f => Assert.Equal(FurnaceFoe.Husk, f));
            Assert.DoesNotContain(FurnaceFoe.AshCaller, Foes(seed, FurnaceRules.FirstCallerWave - 1));
            Assert.DoesNotContain(FurnaceFoe.SlagBrute, Foes(seed, FurnaceRules.FirstBruteWave - 1));
            for (int wave = FurnaceRules.FirstBruteWave; wave <= 60; wave++)
                Assert.Equal(4, Foes(seed, wave).Distinct().Count());
        }
    }

    [Fact]
    public void SparklingsComeInPacks_EachInOneLane()
    {
        for (int seed = 1; seed <= 60; seed++)
            for (int number = FurnaceRules.FirstSparklingWave; number <= 60; number++)
            {
                var wave = FurnaceRules.Wave(seed, number);
                var foes = FurnaceRules.FoesOf(seed, wave);
                int at = 0;
                foreach (var lane in wave.Lanes)
                {
                    int run = 0;
                    for (int i = 0; i <= lane.All; i++)
                    {
                        if (i < lane.All && foes[at + i] == FurnaceFoe.Sparkling) { run++; continue; }
                        Assert.True(run == 0 || run >= FurnaceRules.FewestInPack, $"seed {seed} wave {number}: a pack of {run}");
                        run = 0;
                    }
                    at += lane.All;
                }
            }
    }

    /// <summary>A people part in a name would put them among Grassland's peoples, which quests, bounties and factions draw from.</summary>
    [Fact]
    public void NoneOfThemIsAPeople()
    {
        var content = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "GameContent", "CharacterData.json"));
        var names = System.Text.RegularExpressions.Regex.Matches(content, "\"LinkName\": \"(Enemy_Furnace_[^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(Enum.GetNames<FurnaceBoss>().Concat(new[] { "AshCaller", "SlagBrute", "Sparkling" }).OrderBy(n => n), names.Select(n => n["Enemy_Furnace_".Length..]).OrderBy(n => n));
        Assert.All(names, n => Assert.True(string.IsNullOrEmpty(Naming.Race(n)), n));
    }

    /// <summary>The server holds a report to the lanes' least time: who walks in them must not move it (as in 2.90.0).</summary>
    [Fact]
    public void TheLanesAreAsTheyWere()
    {
        Assert.Equal(LanesBefore, string.Join(" ", new[] { 1, 9, 24, 45, 80 }.SelectMany(w => FurnaceRules.Wave(977, w).Lanes.Select(l => $"{w}:{l.Side}:{l.Husks}+{l.Aflame}"))));
    }

    private const string LanesBefore = "1:North:8+0 9:West:24+0 24:North:12+2 24:East:12+2 24:South:11+2 24:West:12+1 45:North:17+7 45:East:17+7 45:South:17+7 45:West:17+7 80:North:22+10 80:East:23+9 80:South:23+9";
}
