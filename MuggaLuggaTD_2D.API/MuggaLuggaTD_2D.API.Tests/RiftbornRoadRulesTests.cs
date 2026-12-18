using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using Xunit;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>A player's road in the Riftborn's world (design riftborn-world §5, §6; next-direction #19): the shared rules.</summary>
public class RiftbornRoadRulesTests
{
    [Theory]
    [InlineData(new int[0], 1)]
    [InlineData(new[] { 1, 0, 0, 0, 0, 0 }, 2)]
    [InlineData(new[] { 1, 1, 1, 1, 1, 1 }, 1)]
    [InlineData(new[] { 2, 2, 1, 1, 2, 2 }, 3)]
    [InlineData(new[] { 3, 3, 3, 3, 3, 2 }, 6)]
    [InlineData(new[] { 1, 1 }, 3)]
    public void TheRoadGiven_IsTheOneFewestHave_TheLowestOnATie(int[] players, int road) =>
        Assert.Equal(road, RiftbornWorldRules.GiveRoad(players));

    [Fact]
    public void TheFirstRegionIsOpen_AndEachNextOnceTheOneBeforeWasFreed()
    {
        Assert.True(RiftbornWorldRules.IsRegionOpen(1, 0));
        Assert.False(RiftbornWorldRules.IsRegionOpen(2, 0));
        Assert.True(RiftbornWorldRules.IsRegionOpen(2, 0b1));
        Assert.False(RiftbornWorldRules.IsRegionOpen(3, 0b1));
        Assert.True(RiftbornWorldRules.IsRegionOpen(6, 0b10000));
        Assert.False(RiftbornWorldRules.IsRegionOpen(0, 0b111111));
        Assert.False(RiftbornWorldRules.IsRegionOpen(7, 0b111111));
    }

    [Theory]
    [InlineData(30, 3, 0)]
    [InlineData(20, 3, 0)]
    [InlineData(19, 2, 0b1000)]
    [InlineData(10, 2, 0b1000)]
    [InlineData(9, 1, 0b1100)]
    [InlineData(1, 1, 0b1100)]
    public void AShortSeason_HasFewerHeldPlaces_TheRestStandFree(int days, int held, int startFreed)
    {
        Assert.Equal(held, RiftbornWorldRules.HeldPlacesIn(days));
        Assert.Equal(startFreed, RiftbornWorldRules.StartFreed(days));
        Assert.Equal(held, RiftbornWorldRules.LeftBeforeSeat(startFreed));
    }

    [Fact]
    public void ARegionFillsAgain_TwentyHoursAfterItsLordFell_NotASecondSooner()
    {
        var fell = new DateTime(2026, 12, 17, 10, 0, 0, DateTimeKind.Utc);
        Assert.False(RiftbornWorldRules.RefillDue(fell, fell.AddHours(1).AddSeconds(-1)));
        Assert.True(RiftbornWorldRules.RefillDue(fell, fell.AddHours(1)));
        Assert.False(RiftbornWorldRules.RefillDue(null, fell.AddDays(5)));
        Assert.Equal(fell.AddHours(1), RiftbornWorldRules.RefillsAt(fell));
    }

    [Fact]
    public void Steps_RiseWithARefill_ToTen_AndFallWithALoss_ToZero()
    {
        Assert.Equal(1, RiftbornWorldRules.StepAfterRefill(0));
        Assert.Equal(RiftbornWorldRules.MaxStep, RiftbornWorldRules.StepAfterRefill(RiftbornWorldRules.MaxStep));
        Assert.Equal(0, RiftbornWorldRules.StepAfterLoss(0));
        Assert.Equal(4, RiftbornWorldRules.StepAfterLoss(5));
    }

    [Fact]
    public void LossesAreCountedPerPlace_AndEaseFromTheThird_ThreeLevelsAtMost()
    {
        int losses = 0;
        for (int i = 0; i < 20; i++) losses = RiftbornWorldRules.WithLoss(losses, 2);
        losses = RiftbornWorldRules.WithLoss(losses, 0);
        Assert.Equal(15, RiftbornWorldRules.LossesAt(losses, 2));
        Assert.Equal(1, RiftbornWorldRules.LossesAt(losses, 0));
        Assert.Equal(0, RiftbornWorldRules.LossesAt(losses, 1));
        Assert.Equal(0, RiftbornWorldRules.LossesAt(losses, 3));

        Assert.Equal(new[] { 0, 0, 0, 1, 2, 3, 3 }, Enumerable.Range(0, 7).Select(RiftbornWorldRules.EasedLevels));
        Assert.Equal(27, RiftbornWorldRules.RoadLevel(5, 0, 3));
    }

    [Theory]
    [InlineData(5, 0, 1.1)]
    [InlineData(7, 0, 1.3)]
    [InlineData(6, 4, 1.6)]
    [InlineData(7, 10, 2.3)]
    public void PayGrows_TenPercentATierAboveFour_AndTenPercentAStep(int tier, int step, double factor) =>
        Assert.Equal(factor, RiftbornWorldRules.PayFactor(tier, step), 6);

    [Fact]
    public void APlaceIdNamesItsRegion_AndOnlyTheExactFormParses()
    {
        string seat = RiftbornWorldRules.PlaceId(2, 5, 0);
        Assert.Equal("world:riftborn:r2-5:0", seat);
        Assert.Equal(RiftbornWorldRules.RegionId(2, 5), SiteSpec.RegionIdOf(seat));
        Assert.True(RiftbornWorldRules.TryParseRoadPlace(seat, out int road, out int region, out int place));
        Assert.Equal((2, 5, 0), (road, region, place));
        Assert.True(RiftbornWorldRules.IsSeat(seat));

        foreach (var bad in new[] { "world:riftborn:r2-5:4", "world:riftborn:r2-5:-1", "world:riftborn:r2-5:01", "world:riftborn:r7-1:0",
                     "world:riftborn:1", "world:earth:5", "world:riftborn:r2-5", "r2-5:0", null })
            Assert.False(RiftbornWorldRules.TryParseRoadPlace(bad!, out _, out _, out _));
    }

    [Fact]
    public void WhyNot_SaysWhatStandsInTheWay()
    {
        Assert.NotNull(RiftbornWorldRules.WhyNotRoadPlace(false, 0, 1));
        Assert.Null(RiftbornWorldRules.WhyNotRoadPlace(true, 0, 1));
        Assert.Contains("already", RiftbornWorldRules.WhyNotRoadPlace(true, 0b10, 1));
        Assert.Contains("3 more", RiftbornWorldRules.WhyNotRoadPlace(true, 0, RiftbornWorldRules.SeatIndex));
        Assert.Null(RiftbornWorldRules.WhyNotRoadPlace(true, 0b1110, RiftbornWorldRules.SeatIndex));
    }

    [Fact]
    public void TheStar_Is37Hexes_SixStraightRoadsToOneCentre()
    {
        var centre = new HexCoord(0, 0);
        Assert.Equal(centre, RiftbornWorldRules.StarHex(3, 0));
        var all = new HashSet<HexCoord> { centre };
        for (int road = 1; road <= RiftbornWorldRules.Roads; road++)
        {
            Assert.Equal(1, HexCoord.Distance(centre, RiftbornWorldRules.StarHex(road, RiftbornWorldRules.RegionsPerRoad)));
            Assert.Equal(RiftbornWorldRules.RegionsPerRoad, HexCoord.Distance(centre, RiftbornWorldRules.StarHex(road, 1)));
            for (int region = 1; region <= RiftbornWorldRules.RegionsPerRoad; region++)
            {
                Assert.True(all.Add(RiftbornWorldRules.StarHex(road, region)));
                if (region > 1)
                    Assert.Equal(1, HexCoord.Distance(RiftbornWorldRules.StarHex(road, region - 1), RiftbornWorldRules.StarHex(road, region)));
            }
        }
        Assert.Equal(37, all.Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => RiftbornWorldRules.StarHex(7, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => RiftbornWorldRules.StarHex(1, 7));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0b1, 2)]
    [InlineData(0b11, 3)]
    [InlineData(0b101, 2)]   // a gap stops the banner where the road is open
    [InlineData(0b111111, 6)]
    public void ABanner_StandsOnTheFurthestRegionOpen(int firstFreed, int reached) =>
        Assert.Equal(reached, RiftbornWorldRules.ReachedRegion(firstFreed));
}
