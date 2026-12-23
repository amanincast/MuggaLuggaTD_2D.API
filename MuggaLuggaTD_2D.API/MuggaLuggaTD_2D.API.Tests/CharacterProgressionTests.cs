using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// What a level costs.
///
/// <para>The old curve grew at 1.5x a level while a run's payout grows at roughly 1.2x, so the two
/// pulled apart in both directions: the first levels fell in a handful of runs and then it walled.
/// Matching the curve's growth to the reward's is what makes runs-per-level roughly flat, which is
/// the property these tests actually pin - the constants themselves are meant to be retuned after
/// playtests.</para>
/// </summary>
public class CharacterProgressionTests
{
    [Fact]
    public void TheFirstLevelCostsTheBase()
    {
        Assert.Equal(CharacterProgression.BaseExperienceToLevel, CharacterProgression.RequiredExperienceFor(1));
    }

    [Fact]
    public void EachLevelCostsMoreThanTheOneBefore()
    {
        // Past 30 a level is priced in wins at it, from a lower start (§5.2): climbing again from there.
        for (long level = 1; level < CharacterProgression.MaxLevel - 1; level++)
        {
            if (level == CharacterProgression.FirstCap - 1) continue;
            Assert.True(CharacterProgression.RequiredExperienceFor(level + 1)
                        > CharacterProgression.RequiredExperienceFor(level),
                "a later level should cost more, at level " + level);
        }
    }

    [Fact]
    public void TheCapCostsNothing_WhichIsWhatStopsTheLevelUpLoop()
    {
        Assert.Equal(0, CharacterProgression.RequiredExperienceFor(CharacterProgression.MaxLevel));
        Assert.Equal(0, CharacterProgression.RequiredExperienceFor(CharacterProgression.MaxLevel + 10));
        Assert.True(CharacterProgression.IsAtCap(CharacterProgression.MaxLevel, CharacterProgression.MaxLevel));
        Assert.False(CharacterProgression.IsAtCap(CharacterProgression.MaxLevel - 1, CharacterProgression.MaxLevel));
        Assert.True(CharacterProgression.IsAtCap(30, 30));
        Assert.False(CharacterProgression.IsAtCap(30, 35));
    }

    [Fact]
    public void ALevelBelowOneIsTreatedAsLevelOne()
    {
        Assert.Equal(CharacterProgression.RequiredExperienceFor(1), CharacterProgression.RequiredExperienceFor(0));
        Assert.Equal(CharacterProgression.RequiredExperienceFor(1), CharacterProgression.RequiredExperienceFor(-3));
    }

    [Fact]
    public void CumulativeExperienceIsTheSumOfTheLevelsBelowIt()
    {
        Assert.Equal(0, CharacterProgression.CumulativeExperienceFor(1));
        Assert.Equal(CharacterProgression.RequiredExperienceFor(1), CharacterProgression.CumulativeExperienceFor(2));
        Assert.Equal(
            CharacterProgression.RequiredExperienceFor(1)
            + CharacterProgression.RequiredExperienceFor(2)
            + CharacterProgression.RequiredExperienceFor(3),
            CharacterProgression.CumulativeExperienceFor(4));
    }

    [Fact]
    public void PastTheCapCostsNoMore()
    {
        Assert.Equal(
            CharacterProgression.CumulativeExperienceFor(CharacterProgression.MaxLevel),
            CharacterProgression.CumulativeExperienceFor(CharacterProgression.MaxLevel + 25));
    }

    [Fact]
    public void RunsPerLevelStayRoughlyFlatAcrossTheWholeCurve()
    {
        // The point of the whole change. A run's payout grows with the levels it is fought at, so if
        // the curve grows at the same rate, the number of runs a level takes barely moves. Compare
        // how much the cost of a level grows against how much a run's value grows.
        const double rewardGrowthPerLevel = 1.2;

        for (long level = 1; level < CharacterProgression.FirstCap - 1; level++)
        {
            double costGrowth = (double)CharacterProgression.RequiredExperienceFor(level + 1)
                                / CharacterProgression.RequiredExperienceFor(level);

            // Within 1%: the curve tracks the payout rather than outrunning it.
            Assert.InRange(costGrowth / rewardGrowthPerLevel, 0.99, 1.01);
        }
    }

    [Fact]
    public void TheLastLevelIsNotAWall()
    {
        // The shape, not the number. On the old 1.5x curve the last level of a 30-level climb cost
        // about 127,000 times the first, against a payout that had grown a few hundredfold - which is
        // what "it walls" means arithmetically. Here it is a couple of hundred, matching the payout.
        double spread = (double)CharacterProgression.RequiredExperienceFor(CharacterProgression.FirstCap - 1)
                        / CharacterProgression.RequiredExperienceFor(1);

        Assert.InRange(spread, 50, 400);
    }

    [Theory]
    [InlineData(0, 30)]
    [InlineData(1, 35)]
    [InlineData(2, 40)]
    [InlineData(3, 45)]
    [InlineData(9, 45)]
    [InlineData(-1, 30)]
    public void EachLift_IsFiveLevels_AndThreeAreAll(int lifts, long cap) => Assert.Equal(cap, CharacterProgression.CapFor(lifts));

    /// <summary>
    /// What the constants are for: a level past 30 takes the wins §5.2 says, priced by the content's own pay. A region's usual
    /// mix, as a road region has it: a camp, a cave, a ruin and an outpost, at the strongest tier, for a party of four.
    /// </summary>
    [Fact]
    public void ALevelPast30_TakesTheWinsItSays_OfTheGamesOwnFights()
    {
        var tuning = new GameContentProvider(new PlaytestSeederTests.ShippedContent(), NullLogger<GameContentProvider>.Instance).RunTuning;
        double WinsAt(long level) => CharacterProgression.RequiredExperienceFor(level) / new[] { LocationType.Camp, LocationType.Dungeon, LocationType.Ruin, LocationType.Outpost }
            .Average(kind => RunRewardCalculator.Calculate((int)level, 4, tuning, null, new Random(1), site: kind).Experience / 4.0);

        Assert.InRange(WinsAt(29), 9.5, 11);
        Assert.InRange(WinsAt(30) / WinsAt(29), 0.95, 1.1);   // no dip at the first cap
        for (long level = CharacterProgression.FirstCap; level < CharacterProgression.MaxLevel; level++)
            Assert.InRange(WinsAt(level) / CharacterProgression.WinsFor(level), 0.95, 1.05);
        Assert.Equal(55, Enumerable.Range(30, 5).Sum(l => CharacterProgression.WinsFor(l)));
        Assert.Equal(67.5, Enumerable.Range(35, 5).Sum(l => CharacterProgression.WinsFor(l)));
        Assert.Equal(80, Enumerable.Range(40, 5).Sum(l => CharacterProgression.WinsFor(l)));
    }

    [Fact]
    public void ExperienceWonAtACap_BuysNothingPastIt()
    {
        long to30 = CharacterProgression.CumulativeExperienceFor(30), to35 = CharacterProgression.CumulativeExperienceFor(35);

        Assert.Equal(to30, CharacterProgression.MostHeld(to30 * 9, Array.Empty<long>()));
        Assert.Equal(500, CharacterProgression.MostHeld(500, Array.Empty<long>()));
        // Lifted with far more than 30 costs already won: only what came after counts.
        Assert.Equal(to30 + 700, CharacterProgression.MostHeld(to30 * 9 + 700, new[] { to30 * 9 }));
        // Short of 30 when it was lifted: nothing was lost.
        Assert.Equal(to30 + 700, CharacterProgression.MostHeld(to30 + 700, new[] { to30 - 50 }));
        Assert.Equal(to35 + 5, CharacterProgression.MostHeld(to35 * 9 + 5, new[] { to30, to35 * 9 }));
        Assert.Equal(CharacterProgression.CumulativeExperienceFor(45), CharacterProgression.MostHeld(long.MaxValue, new long[] { 0, 0, 0 }));
        // A note above the whole is a mistake, never a debt.
        Assert.Equal(to30, CharacterProgression.MostHeld(to30, new[] { to30 * 5 }));
    }
}
