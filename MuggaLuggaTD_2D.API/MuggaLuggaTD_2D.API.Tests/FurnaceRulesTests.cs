using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>What a run of the Furnace is believed and paid (design furnace §6, Unity repo), and the Workshop's prices.</summary>
public class FurnaceRulesTests
{
    private const int Seed = 977;
    private static readonly RunTuning Tuning = new();

    private static int Foes(int first, int last) => Enumerable.Range(first, last - first + 1).Sum(FurnaceRules.FoesIn);
    private static double Least(int first, int last) => Enumerable.Range(first, last - first + 1).Sum(w => FurnaceRules.LeastSecondsOf(Seed, w));
    private static int Believed(int start, int paid, int held, int kills, double seconds) => FurnaceRules.Believed(Seed, start, paid, held, kills, seconds, out _);

    [Fact]
    public void EveryTenthWaveIsACheckpoint()
    {
        Assert.Equal(new[] { 10, 10, 20, 20, 30 }, new[] { 0, 9, 10, 19, 20 }.Select(FurnaceRules.NextCheckpoint));
        Assert.Equal(new[] { 0, 0, 10, 10, 20 }, new[] { 0, 9, 10, 19, 20 }.Select(FurnaceRules.CheckpointIn));
        Assert.Equal(21, FurnaceRules.FirstWaveFrom(20));
    }

    [Fact]
    public void AReportIsHeldToTheNextStretch_TheClock_AndTheKills()
    {
        Assert.Equal(10, Believed(0, 0, 10, Foes(1, 10), 3600));
        Assert.Equal(10, Believed(0, 0, 57, Foes(1, 57), 36000));                  // an idle hour is not saved up
        Assert.Equal(17, Believed(10, 10, 17, Foes(11, 17), 3600));                // a run from a checkpoint owes no kills before it
        Assert.Equal(16, Believed(10, 10, 17, Foes(11, 17) - 1, 3600));
        Assert.Equal(20, Believed(10, 10, 5, 0, 3600) + 10);                       // never less than was taken already
        Assert.Equal(10, Believed(0, 0, 10, Foes(1, 10), Least(1, 10)));
        Assert.True(Believed(0, 0, 10, Foes(1, 10), 1) < 10);

        double seconds = Least(1, 10) - FurnaceRules.ClockSlackSeconds - 5;
        Assert.True(FurnaceRules.Believed(Seed, 0, 0, 10, Foes(1, 10), seconds, out double wait) < 10);
        Assert.Equal(10, FurnaceRules.Believed(Seed, 0, 0, 10, Foes(1, 10), seconds + wait + 0.001, out double none));
        Assert.Equal(0, none);
    }

    [Fact]
    public void NoWaveIsAskedForLongerThanItsClock()
    {
        for (int seed = 1; seed <= 200; seed++)
            for (int wave = 1; wave <= 90; wave++)
                Assert.True(FurnaceRules.LeastSecondsOf(seed, wave) < FurnaceRules.MostWaveSeconds, $"seed {seed} wave {wave}");
    }

    [Fact]
    public void EveryWavePaysCinders_AndTheEmbersRiseWithTheWaves()
    {
        Assert.Equal(Enumerable.Range(1, 10).Sum(w => 10 + w), Quantity(Pay(1, 10), FireTemperRules.Cinder));
        Assert.Equal(1, Pay(1, 19).Materials.Count);                                // Cinders alone
        Assert.Equal(2 + 1 + 2 + 1, Quantity(Pay(20, 39), FireTemperRules.LivingEmber));
        Assert.Equal(6, Quantity(Pay(40, 59), FireTemperRules.BrightEmber));
        Assert.Equal(6, Quantity(Pay(60, 79), FireTemperRules.WhiteEmber));
        Assert.Equal(0, Quantity(Pay(40, 59), FireTemperRules.LivingEmber));
        Assert.Equal(0, Quantity(Pay(1, 29, new Always()), FireTemperRules.PhoenixAsh));
        Assert.Equal(2, Quantity(Pay(30, 49, new Always()), FireTemperRules.PhoenixAsh));
    }

    [Fact]
    public void AWavesExperience_IsAThirdOfAnOpenFields_AndGrows()
    {
        long before = 0;
        foreach (int wave in new[] { 1, 5, 9, 19, 29, 45 })
        {
            long now = FurnaceRules.ExperienceOf(Tuning, wave);
            Assert.True(now > before);
            before = now;
        }
        Assert.Equal(FurnaceRules.ExperienceOf(Tuning, 45), FurnaceRules.ExperienceOf(Tuning, 99));   // stronger, and worth no more
        // Ten waves against a whole open field of tier IV at the level they reach.
        long field = RunRewardCalculator.Calculate(FurnaceRules.LevelOf(40), 4, Tuning, null, new Random(1), site: MuggaLuggaTD.Shared.World.LocationType.Portal).Experience;
        double share = Pay(31, 40).Experience / (double)field;
        Assert.InRange(share, 0.2, 0.6);
    }

    [Fact]
    public void TheWorkshopNamesTheRankItSells_AndWardsCostHalfAsMuchAgain()
    {
        Assert.Equal(300, FurnaceRules.RankCost(FurnacePiece.Archer, 1));
        Assert.Equal(3000, FurnaceRules.RankCost(FurnacePiece.Spikes, 10));
        Assert.Equal(450, FurnaceRules.RankCost(FurnacePiece.WardStone, 1));
        Assert.Equal(4500, FurnaceRules.RankCost(FurnacePiece.GreatWard, 10));
        int all = FurnaceRules.Workshop.Sum(p => Enumerable.Range(1, FurnaceRules.HighestRank).Sum(r => FurnaceRules.RankCost(p, r)));
        Assert.InRange(all, 130_000, 150_000);

        Assert.Null(FurnaceRules.WhyNotRaise(FurnacePiece.Mage, 6, 7));
        Assert.NotNull(FurnaceRules.WhyNotRaise(FurnacePiece.Mage, 7, 7));
        Assert.NotNull(FurnaceRules.WhyNotRaise(FurnacePiece.Mage, 6, 8));
        Assert.NotNull(FurnaceRules.WhyNotRaise(FurnacePiece.Mage, 10, 11));
        Assert.NotNull(FurnaceRules.WhyNotRaise(FurnacePiece.TarPit, 0, 1));
        Assert.NotNull(FurnaceRules.WhyNotRaise((FurnacePiece)99, 0, 1));
    }

    private static FurnacePay Pay(int first, int last, Random? dice = null) => FurnaceRules.PayFor(Tuning, first, last, dice ?? new Random(1));
    private static int Quantity(FurnacePay pay, string name) => pay.Materials.Where(m => m.MaterialName == name).Sum(m => m.Quantity);

    private sealed class Always : Random { public override int Next(int maxValue) => 0; }
}
