using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using Xunit;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// Glimmer, the delve's fuel (design earth-kingdom §6, queue #4): what a leg burns, what diggers turn up, what caves and
/// boss chambers drop, and where in a fight it falls.
/// </summary>
public class GlimmerRulesTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(10, 1)]
    [InlineData(11, 2)]
    [InlineData(20, 2)]
    [InlineData(21, 3)]
    [InlineData(90, 3)]
    public void ALeg_Burns_OneTwoOrThree_ByDepth(int depth, int cost) => Assert.Equal(cost, GlimmerRules.Cost(depth));

    [Fact]
    public void WhyShort_NamesTheCost_AndWhatIsHeld()
    {
        Assert.Null(GlimmerRules.WhyShort(12, 2));
        Assert.StartsWith("Leg 12 burns 2 Glimmer and you hold 1.", GlimmerRules.WhyShort(12, 1));
    }

    [Fact]
    public void OnlyMinersAndQuarriers_Dig()
    {
        Assert.True(GlimmerRules.MinedBy(ResourceTrade.Miner));
        Assert.True(GlimmerRules.MinedBy(ResourceTrade.Quarrier));
        Assert.False(GlimmerRules.MinedBy(ResourceTrade.Forester));
        Assert.False(GlimmerRules.MinedBy(ResourceTrade.Farmer));
        Assert.False(GlimmerRules.MinedBy(ResourceTrade.Trapper));
    }

    [Theory]
    [InlineData(0, 39, 0)]
    [InlineData(0, 40, 1)]
    [InlineData(39, 41, 1)]
    [InlineData(41, 79, 0)]
    [InlineData(10, 130, 3)]
    [InlineData(50, 50, 0)]
    public void Mined_CountsEachFortiethGood_AcrossSettles(long before, long after, int glimmer) =>
        Assert.Equal(glimmer, GlimmerRules.Mined(before, after));

    [Fact]
    public void SettlingInPieces_TurnsUpWhatOneSettleWould()
    {
        int pieces = 0;
        long lifetime = 0;
        foreach (int whole in new[] { 7, 13, 21, 0, 39, 1, 40, 19 })
        {
            pieces += GlimmerRules.Mined(lifetime, lifetime + whole);
            lifetime += whole;
        }
        Assert.Equal(GlimmerRules.Mined(0, lifetime), pieces);
    }

    [Fact]
    public void Caves_DropMoreByTier()
    {
        Assert.Equal((1, 1), GlimmerRules.CaveRange(1));
        Assert.Equal((1, 1), GlimmerRules.CaveRange(2));
        Assert.Equal((1, 2), GlimmerRules.CaveRange(3));
        Assert.Equal((2, 3), GlimmerRules.CaveRange(4));
        for (int seed = 0; seed < 50; seed++)
        {
            int count = GlimmerRules.ForCave(4, 30, new Random(seed)).Sum(d => d.Quantity);
            Assert.InRange(count, 2, 3);
        }
    }

    [Theory]
    [InlineData(4, 0)]
    [InlineData(5, 1)]
    [InlineData(10, 2)]
    [InlineData(15, 1)]
    [InlineData(20, 2)]
    public void OnlyBossChambers_GiveSomeBack(int depth, int glimmer) => Assert.Equal(glimmer, GlimmerRules.ForLeg(depth));

    [Fact]
    public void Drops_FallEarlyInTheFight_SoAnyClearReachesThem()
    {
        var drops = GlimmerRules.Drops(3, 20);
        Assert.Equal(3, drops.Count);
        Assert.All(drops, d =>
        {
            Assert.Equal(GlimmerRules.Name, d.Material);
            Assert.InRange(d.Kill, 3, 9);
        });
        Assert.Single(GlimmerRules.Drops(1, 1));
        Assert.Equal(1, GlimmerRules.Drops(1, 1)[0].Kill);
        Assert.Empty(GlimmerRules.Drops(0, 20));
    }
}
