using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>The rules of a siege between players (bases B10a, docs/design/bases.md §6, Unity repo): what may be besieged, its price, and what is believed.</summary>
public class BaseSiegeRulesTests
{
    private const string Attacker = TestIds.Player, Holder = TestIds.Rival;
    private static readonly DateTime T0 = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc), Ends = T0.AddDays(10);

    private static WorldRegionData Land(string owner, string id, int q, int r, int tier = 2)
    {
        var region = TestWorld.OwnedBy(owner, id, tier);
        region.Hex = new HexCoord(q, r);
        region.RuleSet = WorldRuleSets.Bases;
        region.ClaimedAtUtcTicks = 0;
        return region;
    }

    private static BuiltPiece Piece(int id, BuildKind kind, int timber = 0, int level = 1) => new()
    {
        Id = id, Kind = kind, Level = level, PlacedAtUtcTicks = T0.AddDays(-9).Ticks,
        Paid = timber == 0 ? null : new Dictionary<string, int> { [ResourceNodeRules.Timber] = timber }
    };

    private static string? WhyNot(Action<WorldRegionData>? change = null, DateTime? shield = null, DateTime? now = null, WorldRegionData? from = null)
    {
        var land = Land(Holder, "r1", 1, 0);
        change?.Invoke(land);
        return BaseSiegeRules.WhyNotLand(land, Attacker, new[] { land, from ?? Land(Attacker, "r0", 0, 0) }, shield, now ?? T0, Ends);
    }

    [Fact]
    public void AnothersLandThatTouchesYours_CanBeBesieged_AndNoOther()
    {
        Assert.Null(WhyNot());
        Assert.NotNull(WhyNot(l => l.RuleSet = 0));
        Assert.NotNull(WhyNot(l => l.OwnerUserId = Attacker));
        Assert.NotNull(WhyNot(l => { l.Ownership = LocationOwnership.Neutral; l.OwnerUserId = null; }));
        Assert.NotNull(WhyNot(l => l.IsCapital = true));
        Assert.NotNull(WhyNot(l => l.Horde = HordeRules.NewWildHorde(2)));
        Assert.NotNull(WhyNot(l => l.ClaimedAtUtcTicks = T0.AddMinutes(-5).Ticks));
        Assert.NotNull(WhyNot(now: Ends.AddMinutes(-5)));
        Assert.NotNull(WhyNot(from: Land(Attacker, "r0", 5, 0)));
        var overrun = Land(Attacker, "r0", 0, 0);
        overrun.Horde = HordeRules.NewWildHorde(2);
        Assert.NotNull(WhyNot(from: overrun));
    }

    [Fact]
    public void ItsHolderAtTheWallsWithAHorde_IsLeftToIt()
    {
        Assert.NotNull(WhyNot(l =>
        {
            l.Gathering = HordeReturnRules.NewGathering(Holder, HordeCause.Uprising, T0.AddHours(-2));
            UprisingRules.Meet(l.Gathering, T0.AddMinutes(-1));
        }));
        // One that only gathers stops nobody.
        Assert.Null(WhyNot(l => l.Gathering = HordeReturnRules.NewGathering(Holder, HordeCause.Uprising, T0.AddHours(-2))));
    }

    [Fact]
    public void AShieldStandsToItsLastMinute_AndIsGivenOnceInTwelveHours()
    {
        Assert.Contains("1 min", WhyNot(shield: T0.AddSeconds(30)));
        Assert.Null(WhyNot(shield: T0));

        Assert.Equal(T0 + BaseSiegeRules.Shield, BaseSiegeRules.ShieldUntil(T0, null));
        var last = T0 + BaseSiegeRules.Shield;
        Assert.Null(BaseSiegeRules.ShieldUntil(T0.AddHours(11.9), last));
        Assert.Equal(T0.AddHours(16), BaseSiegeRules.ShieldUntil(T0.AddHours(12), last));
    }

    [Theory]
    [InlineData(0.2, "1 min")]
    [InlineData(59.5, "1 h")]
    [InlineData(200, "3 h 20 min")]
    public void TimeIsToldRoundedUp(double minutes, string words) => Assert.Equal(words, BaseSiegeRules.InWords(TimeSpan.FromMinutes(minutes)));

    [Fact]
    public void EverySideIsReached_FromOneOfTheSixNeighbours()
    {
        var land = Land(Holder, "r1", 0, 0);
        var sides = new[] { (1, 0), (0, 1), (-1, 1), (-1, 0), (0, -1), (1, -1) }
            .Select(h => BaseSiegeRules.SideOf(land, Land(Attacker, "r0", h.Item1, h.Item2))).ToList();
        Assert.Contains(RegionSide.South, sides);
        Assert.Contains(RegionSide.North, sides);
        Assert.True(sides.Distinct().Count() >= 4);
    }

    [Fact]
    public void ItCostsAnArmysSupplies_AndNeverLessThanWhatItsLoserGetsBack()
    {
        Assert.Equal(500, BaseSiegeRules.GoldFor(2));
        var land = Land(Holder, "r1", 1, 0, tier: 1);
        var plain = BaseSiegeRules.GoodsFor(land, new List<BuiltPiece>());
        // By tier and Keep, not strength: a tier-1 Keep I is 40 timber, 30 ore and 20 stone. No grain (guards eat it hunting), no hides.
        Assert.Equal(new Dictionary<string, int> { [ResourceNodeRules.Timber] = 40, [ResourceNodeRules.Ore] = 30, [ResourceNodeRules.Stone] = 20 }, plain);

        // Nine timber each is two given back for each alone, but a quarter of them all together.
        var rich = Enumerable.Range(1, 1000).Select(i => Piece(i, BuildKind.Palisade, timber: 9)).ToList();
        rich[0].BrokenAtUtcTicks = 5;
        int owed = BuildingRules.OwedForLoss(rich)[ResourceNodeRules.Timber];
        Assert.Equal(2250, owed);
        Assert.Equal(owed, BaseSiegeRules.GoodsFor(land, rich)[ResourceNodeRules.Timber]);
        Assert.Equal(plain[ResourceNodeRules.Ore], BaseSiegeRules.GoodsFor(land, rich)[ResourceNodeRules.Ore]);
        Assert.False(BaseSiegeRules.GoodsFor(land, rich).ContainsKey(ResourceNodeRules.Grain));
    }

    [Fact]
    public void ASimpleBase_CostsJustItsTiersSupplies()
    {
        // A farm, a timber stand, a gate, eight palisades and an archer tower, each paid at its price: a quarter of it is given back for
        // the loss, all under a tier-1 bill, so the first siege is met around hour six (Mike, 2026-12-21).
        var kinds = new[] { BuildKind.Farm, BuildKind.TimberStand, BuildKind.Gate, BuildKind.ArcherTower }
            .Concat(Enumerable.Repeat(BuildKind.Palisade, 8)).ToList();
        var paid = kinds.Select((kind, i) => Paid(i + 1, kind)).ToList();
        var land = Land(Holder, "r1", 1, 0, tier: 1);
        var bill = BaseSiegeRules.GoodsFor(land, new List<BuiltPiece>());
        // Standing or not, every paid piece counts toward what the holder gets back.
        foreach (var (good, owed) in BuildingRules.OwedForLoss(paid))
            Assert.True(owed <= bill[good], $"{good}: {owed} owed against a bill of {bill[good]}");
        Assert.Equal(bill, BaseSiegeRules.GoodsFor(land, paid));
    }

    /// <summary>Statues price nobody out, and nobody is paid for them when the land falls (B12): the one is the other's floor.</summary>
    [Fact]
    public void Dressing_ChangesNoSiegesPrice()
    {
        var land = Land(Holder, "r1", 1, 0, tier: 1);
        var dressed = Enumerable.Range(1, 200).Select(i => Paid(i, i % 2 == 0 ? BuildKind.Statue : BuildKind.Banner)).ToList();
        Assert.Empty(BuildingRules.OwedForLoss(dressed));
        Assert.Equal(BaseSiegeRules.GoodsFor(land, new List<BuiltPiece>()), BaseSiegeRules.GoodsFor(land, dressed));
    }

    /// <summary>A piece paid at its price.</summary>
    private static BuiltPiece Paid(int id, BuildKind kind)
    {
        var piece = Piece(id, kind);
        piece.Paid = BuildingRules.Of(kind)!.Price.ToDictionary(p => p.Good, p => p.Quantity);
        return piece;
    }

    [Fact]
    public void ASiegesSupplies_GrowWithTheTierAndTheKeep_NotTheGuard()
    {
        var land = Land(Holder, "r1", 1, 0, tier: 2);
        land.Entrenchment = 3;
        // Tier 2, Keep III: x2 x1.5 = x3.
        Assert.Equal(new Dictionary<string, int> { [ResourceNodeRules.Timber] = 120, [ResourceNodeRules.Ore] = 90, [ResourceNodeRules.Stone] = 60 },
            BaseSiegeRules.GoodsFor(land, new List<BuiltPiece>()));
        Assert.Empty(BuildingRules.OwedForLoss(new[] { Piece(1, BuildKind.Palisade) }));
    }

    [Theory]
    [InlineData(500, 2)]
    [InlineData(2000, 3)]
    [InlineData(90000, 5)]
    public void AWinIsNotBelievedAtOnce(long strength, double minutes) => Assert.Equal(TimeSpan.FromMinutes(minutes), BaseSiegeRules.LeastWin(strength, strength));

    [Theory]
    [InlineData(1000, 2000, 2)]
    [InlineData(1000, 500, 4)]
    [InlineData(9000, 5400, 8.33)]
    [InlineData(9000, 1, 10)]
    public void AWeakerCompanyTakesLongerToWin(long strength, double power, double minutes) =>
        Assert.Equal(minutes, BaseSiegeRules.LeastWin(strength, power).TotalMinutes, 2);

    [Theory]
    [InlineData(40, 0, false)]
    [InlineData(40, 1, true)]
    [InlineData(120, 0, true)]
    public void GivenUpAtOnce_WithNothingBroken_ItEarnsNoShield(int seconds, int broken, bool shield) =>
        Assert.Equal(shield, BaseSiegeRules.EarnsShield(TimeSpan.FromSeconds(seconds), broken));

    [Fact]
    public void AHordeNotSettledYet_KeepsASiegeAway()
    {
        string? At(TimeSpan after, bool foughtOut) => WhyNot(r =>
        {
            r.Gathering = new HordeGathering { StartedAtUtcTicks = T0.AddHours(-5).Ticks, StrikesAtUtcTicks = T0.AddHours(5).Ticks, MetUntilUtcTicks = (T0 - after).Ticks, FoughtOut = foughtOut };
        });
        Assert.NotNull(At(TimeSpan.FromMinutes(-1), false));   // being fought
        Assert.NotNull(At(TimeSpan.FromMinutes(1), false));    // no word yet
        Assert.NotNull(At(TimeSpan.FromMinutes(9), false));    // left: the horde has won, and is about to be given the land
        Assert.Null(At(TimeSpan.FromMinutes(9), true));
    }

    [Fact]
    public void WhatBrokeIsBelieved_ForWhatStood_OnceEach_InTheOrderItFell()
    {
        var stood = new[] { Piece(1, BuildKind.ArcherTower), Piece(2, BuildKind.Palisade), Piece(3, BuildKind.Farm), Piece(4, BuildKind.Palisade) };
        stood[3].BrokenAtUtcTicks = 5;
        List<int> Believed(TimeSpan took, double power = 5000, params int[] claimed) => BaseSiegeRules.Believed(stood, claimed, T0, took, power, 1000);

        Assert.Equal(new[] { 2, 1 }, Believed(BaseSiegeRules.Fight, 5000, 2, 1, 2, 3, 4, 99));
        Assert.Empty(Believed(TimeSpan.FromSeconds(29), 5000, 1, 2));
        Assert.Empty(Believed(BaseSiegeRules.Fight, 0, 1, 2));
        Assert.Empty(BaseSiegeRules.Believed(stood, null, T0, BaseSiegeRules.Fight, 5000, 1000));
    }

    [Fact]
    public void AWeakCompanyInAShortTime_BrokeOnlyItsShare()
    {
        var stood = Enumerable.Range(1, 10).Select(i => Piece(i, BuildKind.Palisade)).ToList();
        var all = stood.Select(p => p.Id).ToList();
        Assert.Equal(10, BaseSiegeRules.Believed(stood, all, T0, BaseSiegeRules.Fight, 1000, 1000).Count);
        Assert.Equal(5, BaseSiegeRules.Believed(stood, all, T0, BaseSiegeRules.Fight, 500, 1000).Count);
        Assert.Equal(new[] { 1, 2 }, BaseSiegeRules.Believed(stood, all, T0, BaseSiegeRules.Fight / 2, 500, 1000));

        // One too dear is passed over, and the palisades behind it still count.
        stood.Insert(0, Piece(50, BuildKind.Ballista, level: 3));
        var some = BaseSiegeRules.Believed(stood, new[] { 50 }.Concat(all), T0, BaseSiegeRules.Fight / 10, 1000, 1000);
        Assert.DoesNotContain(50, some);
        Assert.NotEmpty(some);
    }
}
