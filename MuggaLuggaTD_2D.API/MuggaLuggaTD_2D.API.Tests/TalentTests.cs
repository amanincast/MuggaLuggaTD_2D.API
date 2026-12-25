using System.Text.Json.Nodes;
using Abilities.Models;
using Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// The Trainer (design 19): a point a level plus one at 10, 20, 30 and 40, spent in the hero's class tree with an
/// oath (pick one of two) at 10, 20, 30 and, from level 40, 40 spent; only the server writes what a character has learnt, and the
/// old one-tree talents are given back.
/// </summary>
public class TalentTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private static readonly Guid Realm = Guid.NewGuid();
    private const string Player = "player-1";

    public void Dispose() => _db.Dispose();

    private static readonly FakeGameContent Content = new()
    {
        Signatures = new[]
        {
            new SignatureDefinition { SignatureId = "archer_snipe", Class = "Archer", BaseAbilityLinkName = "Snipe_Shot_1" },
            new SignatureDefinition { SignatureId = "mage_bolt", Class = "Mage", BaseAbilityLinkName = "Lightning_Strike_1" },
        }
    };

    private GoldService Gold => new(_db, new FakeSessionLog(), NullLogger<GoldService>.Instance);
    private TalentService Service => new(_db, Gold, new FakeSessionLog(), Content);

    private static Dictionary<string, int> Ranks(params (string id, int rank)[] ranks)
        => ranks.ToDictionary(r => r.id, r => r.rank);

    /// <summary>Ten points in an Archer's Tier I.</summary>
    private static (string, int)[] TierIFull => new[] { ("iron-hide", 3), ("keen-edge", 3), ("long-draw", 3), ("steady-hands", 1) };

    // -----------------------------------------------------------------
    // The trees
    // -----------------------------------------------------------------

    [Theory]
    [InlineData(1, 1)]
    [InlineData(9, 9)]
    [InlineData(10, 11)]
    [InlineData(28, 30)]
    [InlineData(30, 33)]
    [InlineData(38, 41)]
    [InlineData(39, 42)]
    [InlineData(40, 44)]
    [InlineData(45, 49)]
    [InlineData(99, 49)]
    public void PointsAreALevelPlusTheBonuses(long level, int points)
        => Assert.Equal(points, TalentRules.PointsFor(level));

    /// <summary>The rows open below level 40 hold 41: a level 39 hero has a point they have no room for, and nobody is asked to spend it.</summary>
    [Fact]
    public void PointsAFullTreeHasNoRoomFor_AreNotToSpend()
    {
        foreach (var tree in TalentRules.Trees)
        {
            Assert.Equal(54, TalentRules.Holds(tree.Class));
            Assert.Equal(41, TalentRules.Spendable(null!, 38, tree.Class));
            Assert.Equal(41, TalentRules.Spendable(null!, 39, tree.Class));
            Assert.Equal(44, TalentRules.Spendable(null!, 40, tree.Class));
            Assert.Equal(49, TalentRules.Spendable(null!, 45, tree.Class));
            Assert.Equal(TalentRules.Unspent(null!, 12), TalentRules.Spendable(null!, 12, tree.Class));

            var full = tree.Nodes.Where(n => !n.IsOath && n.Row < TalentRules.TierIV).ToDictionary(n => n.Id, n => n.MaxRank);
            Assert.Equal(3, TalentRules.Spendable(full, 39, tree.Class));   // the oaths
            foreach (int row in new[] { TalentRules.OathI, TalentRules.OathII, TalentRules.OathIII }) full[tree.Row(row).First().Id] = 1;
            Assert.Equal(1, TalentRules.Unspent(full, 39));
            Assert.Equal(0, TalentRules.Spendable(full, 39, tree.Class));
            Assert.Equal(3, TalentRules.Spendable(full, 40, tree.Class));
            Assert.Equal(TalentRules.OathIV, TalentRules.OathWaiting(full, 40, tree.Class));
            Assert.Null(TalentRules.OathWaiting(full, 39, tree.Class));
        }
        Assert.Equal(0, TalentRules.Spendable(null!, 20, "Baker"));
    }

    [Fact]
    public void EveryClassHasATree_ShapedAsTheDesignSays()
    {
        foreach (var tree in TalentRules.Trees)
        {
            Assert.Equal(5, tree.Row(TalentRules.TierI).Count());
            Assert.Equal(5, tree.Row(TalentRules.TierII).Count());
            Assert.Equal(4, tree.Row(TalentRules.TierIII).Count());
            Assert.Equal(new[] { 3, 3, 3, 3 }, tree.Row(TalentRules.TierIV).Select(n => n.MaxRank));
            foreach (var oath in TalentRules.OathRows)
            {
                Assert.Equal(2, tree.Row(oath).Count());
                Assert.All(tree.Row(oath), n => Assert.True(n.IsOath && n.MaxRank == 1));
            }
            Assert.All(tree.Row(TalentRules.OathIV), n => Assert.NotEqual(OathDeed.None, TalentRules.DeedOf(Ranks((n.Id, 1)))));
            Assert.Equal(54, tree.Nodes.Sum(n => n.IsOath ? 0 : n.MaxRank) + 4);
            Assert.Contains(tree.Nodes, n => n.Id == "iron-hide");
            Assert.Contains(tree.Nodes, n => n.Id == "hold-the-line");
        }
    }

    [Fact]
    public void NodeIdsAreUniqueAcrossTrees_ExceptTheSharedOnes_WhichAreTheSame()
    {
        var byId = TalentRules.Trees.SelectMany(t => t.Nodes).GroupBy(n => n.Id);
        foreach (var group in byId.Where(g => g.Count() > 1))
            Assert.All(group, n => Assert.Equal(group.First().Effect, n.Effect));
    }

    [Fact]
    public void TierTwoOpensAtTenSpent()
    {
        var nine = Ranks(("iron-hide", 3), ("keen-edge", 3), ("long-draw", 3));
        Assert.NotNull(TalentRules.WhyNot(nine, 20, "heavy-draw", "Archer"));
        Assert.Null(TalentRules.WhyNot(Ranks(TierIFull), 20, "heavy-draw", "Archer"));
    }

    /// <summary>The fourth tier and oath ask for the level itself: 41 points are earned by 38.</summary>
    [Fact]
    public void TheFourthRows_OpenAtFortyAndNotBefore()
    {
        foreach (var tree in TalentRules.Trees)
        {
            var full = tree.Nodes.Where(n => !n.IsOath && n.Row < TalentRules.TierIV).ToDictionary(n => n.Id, n => n.MaxRank);
            foreach (int row in new[] { TalentRules.OathI, TalentRules.OathII, TalentRules.OathIII }) full[tree.Row(row).First().Id] = 1;
            foreach (var node in tree.Row(TalentRules.TierIV).Concat(tree.Row(TalentRules.OathIV)))
            {
                Assert.Contains("level 40", TalentRules.WhyNot(full, 39, node.Id, tree.Class));
                Assert.Null(TalentRules.WhyNot(full, 40, node.Id, tree.Class));
                Assert.False(TalentRules.IsLegal(new Dictionary<string, int>(full) { [node.Id] = 1 }, 39, tree.Class));
                Assert.True(TalentRules.IsLegal(new Dictionary<string, int>(full) { [node.Id] = 1 }, 40, tree.Class));
            }
            // Every tree that was full before the fourth rows came is still legal.
            Assert.True(TalentRules.IsLegal(full, 38, tree.Class));
        }
    }

    [Fact]
    public void TheFourthOath_AsksForFortySpentAbove()
    {
        var ranks = Ranks(TalentDirectionRules.NextRanks(null, 30, "Archer", "archer-volley").GroupBy(id => id).Select(g => (g.Key, g.Count())).ToArray());
        Assert.Equal(33, TalentRules.Spent(ranks));
        Assert.Contains("40 points", TalentRules.WhyNot(ranks, 45, "heartseeker", "Archer"));
        Assert.Null(TalentRules.WhyNot(ranks, 45, "broadheads", "Archer"));
    }

    [Fact]
    public void AnOathIsOneOfTwo_AndOnlyARespecUnswearsIt()
    {
        var sworn = Ranks(TierIFull.Append(("split-arrow", 1)).ToArray());
        Assert.True(TalentRules.IsLegal(sworn, 20, "Archer"));
        Assert.Contains("already sworn", TalentRules.WhyNot(sworn, 20, "piercing-shot", "Archer"));
        Assert.False(TalentRules.IsLegal(Ranks(TierIFull.Append(("split-arrow", 1)).Append(("piercing-shot", 1)).ToArray()), 20, "Archer"));
    }

    [Fact]
    public void AnotherClassesNode_CannotBeLearnt()
    {
        Assert.NotNull(TalentRules.WhyNot(null, 30, "long-reach", "Archer"));
        Assert.False(TalentRules.IsLegal(Ranks(("long-reach", 1)), 30, "Archer"));
        Assert.True(TalentRules.IsLegal(Ranks(("iron-hide", 1)), 30, "Mage"));
    }

    [Fact]
    public void TheOldTreesIds_AreNotLegal()
        => Assert.False(TalentRules.IsLegal(Ranks(("iron_hide", 5)), 30, "Archer"));

    [Fact]
    public void TheWaitingOath_ShowsOnceItsGateIsMet_AndAPointIsFree()
    {
        Assert.Null(TalentRules.OathWaiting(Ranks(("iron-hide", 3)), 20, "Archer"));
        Assert.Equal(TalentRules.OathI, TalentRules.OathWaiting(Ranks(TierIFull), 20, "Archer"));
        Assert.Null(TalentRules.OathWaiting(Ranks(TierIFull.Append(("quick-feet", 1)).ToArray()), 10, "Archer"));   // 11 points, all spent
        Assert.Null(TalentRules.OathWaiting(Ranks(TierIFull.Append(("ricochet", 0)).Append(("split-arrow", 1)).ToArray()), 20, "Archer"));
    }

    [Fact]
    public void RanksTurnIntoStatFactors()
    {
        var ranks = Ranks(("iron-hide", 3), ("keen-edge", 2), ("thick-skin", 2), ("juggernaut", 1), ("footwork", 2), ("deep-wounds", 1));
        Assert.Equal(1.22f, TalentRules.HealthFactor(ranks), 3);       // 3 x 4% + 2 x 5%
        Assert.Equal(1.06f, TalentRules.DamageFactor(ranks), 3);
        Assert.Equal(0.90f, TalentRules.DamageTakenFactor(ranks), 3);  // Juggernaut
        Assert.Equal(0.13f, TalentRules.DodgeChance(ranks), 3);        // 5% + 2 x 4%
        Assert.Equal(1.10f, TalentRules.StatusPotencyFactor(ranks), 3);
    }

    // -----------------------------------------------------------------
    // What they do to abilities
    // -----------------------------------------------------------------

    private static GameAbility Bow(long damage = 60) => new()
    {
        AbilityName = "Bow Attack",
        AffinityStats = new List<AbilityAffinityStat>
        {
            new() { AffinityType = AffinityTypes.Physical, Damage = new AbilityModifiableProperty<long?> { BaseValue = damage } }
        },
        ProjectileCount = new AbilityModifiableProperty<long?> { BaseValue = 1 },
        PierceCount = new AbilityModifiableProperty<long?> { BaseValue = 0 },
        Range = new AbilityModifiableProperty<float?> { BaseValue = 10 },
    };

    private static void Apply(GameAbility ability, Dictionary<string, int> ranks, bool signature, AffinityTypes affinity)
    {
        TalentRules.CarryElements(ability, ranks, signature, affinity);
        Abilities.Handlers.UpgradeModifierHandler.ApplyUpgrades(ability, TalentRules.UpgradesFor(ranks, signature, affinity));
    }

    [Fact]
    public void SplitArrow_LoosesThreeArrows_EachWeaker()
    {
        var bow = Bow();
        Apply(bow, Ranks(("split-arrow", 1)), signature: false, AffinityTypes.Fire);
        Assert.Equal(3, bow.ProjectileCount.GetCurrentValue());
        Assert.Equal(51, bow.AffinityStats.Sum(s => s.GetDamageValue()));
    }

    [Fact]
    public void ShapeTalents_TouchTheBasicOnly()
    {
        var basic = Bow();
        var signature = Bow();
        var ranks = Ranks(("long-draw", 3), ("piercing-shot", 1));
        Apply(basic, ranks, signature: false, AffinityTypes.Water);
        Apply(signature, ranks, signature: true, AffinityTypes.Water);

        Assert.Equal(12.4f, basic.Range.GetCurrentValue()!.Value, 2);
        Assert.Equal(2, basic.PierceCount.GetCurrentValue());
        Assert.Equal(10f, signature.Range.GetCurrentValue()!.Value, 2);
        Assert.Equal(0, signature.PierceCount.GetCurrentValue());
    }

    [Fact]
    public void ElementalQuiver_TurnsHalfTheHitIntoYourElement_KeepingTheTotal()
    {
        var bow = Bow(60);
        Apply(bow, Ranks(("elemental-quiver", 1)), signature: false, AffinityTypes.Fire);

        Assert.Equal(30, bow.AffinityStats.Single(s => s.AffinityType == AffinityTypes.Fire).GetDamageValue());
        Assert.Equal(30, bow.AffinityStats.Single(s => s.AffinityType == AffinityTypes.Physical).GetDamageValue());
    }

    public static TheoryData<AffinityTypes, bool> EveryMage()
    {
        var mages = new TheoryData<AffinityTypes, bool>();
        foreach (var own in Enum.GetValues<AffinityTypes>().Where(a => a != AffinityTypes.Physical))
            foreach (bool secondNature in new[] { false, true })
                mages.Add(own, secondNature);
        return mages;
    }

    /// <summary>Half of every Mage's missile becomes an element it did not have (level-40-talents §13.2), and the hit is as big as before.</summary>
    [Theory]
    [MemberData(nameof(EveryMage))]
    public void DualCasting_ChangesEveryMagesMissile_KeepingTheTotal(AffinityTypes own, bool secondNature)
    {
        var second = own == AffinityTypes.Fire ? AffinityTypes.Water : AffinityTypes.Fire;
        var missile = Bow(48);
        missile.AffinityStats[0].AffinityType = AffinityTypes.Arcane;
        Apply(missile, secondNature ? Ranks(("second-nature", 1), ("dual-casting", 1)) : Ranks(("dual-casting", 1)), signature: false, own);

        var expected = new Dictionary<AffinityTypes, long> { [second] = 24 };
        if (secondNature && own != AffinityTypes.Arcane) (expected[AffinityTypes.Arcane], expected[own]) = (12, 12);
        else expected[AffinityTypes.Arcane] = 24;
        Assert.Equal(expected.OrderBy(e => e.Key),
            missile.AffinityStats.Where(s => s.GetDamageValue() > 0).ToDictionary(s => s.AffinityType, s => s.GetDamageValue()).OrderBy(e => e.Key));
    }

    /// <summary>The same two oaths give the same missile, whichever was sworn first: an oath row can be left for later.</summary>
    [Theory]
    [InlineData(AffinityTypes.Fire, AffinityTypes.Water)]
    [InlineData(AffinityTypes.Earth, AffinityTypes.Fire)]
    [InlineData(AffinityTypes.Arcane, AffinityTypes.Fire)]
    public void DualCasting_SwornBeforeSecondNature_GivesTheSameMissile(AffinityTypes own, AffinityTypes second)
    {
        Dictionary<AffinityTypes, long> Missile(params (string, int)[] oaths)
        {
            var missile = Bow(48);
            missile.AffinityStats[0].AffinityType = AffinityTypes.Arcane;
            Apply(missile, Ranks(oaths), signature: false, own);
            return missile.AffinityStats.Where(s => s.GetDamageValue() > 0).ToDictionary(s => s.AffinityType, s => s.GetDamageValue());
        }

        var dualFirst = Missile(("dual-casting", 1), ("second-nature", 1));
        Assert.Equal(24, dualFirst[second]);
        Assert.Equal(Missile(("second-nature", 1), ("dual-casting", 1)).OrderBy(e => e.Key), dualFirst.OrderBy(e => e.Key));
    }

    [Fact]
    public void Halo_WidensAWard_InsteadOfAHealTarget()
    {
        var ranks = Ranks(("halo", 1));
        var mend = TalentRules.UpgradesFor(ranks, isSignature: true, AffinityTypes.Light).SelectMany(u => u.Modifiers).ToList();
        var ward = TalentRules.UpgradesFor(ranks, isSignature: true, AffinityTypes.Light, isWard: true).SelectMany(u => u.Modifiers).ToList();

        Assert.Contains(mend, m => m.Property == "HealTargetCount");
        Assert.DoesNotContain(ward, m => m.Property == "HealTargetCount");
        Assert.Equal(TalentRules.HaloWardRadius, ward.Single(m => m.Property == "SupportRadius").Value);
    }

    // -----------------------------------------------------------------
    // Power
    // -----------------------------------------------------------------

    [Fact]
    public void EachPointIsWorthTwentyFivePower_OathsIncluded()
    {
        var bare = TestSave.Character("hero-1");
        bare.Level = 12;
        var built = TestSave.Character("hero-2");
        built.Level = 12;
        built.Talents = Ranks(TierIFull.Append(("split-arrow", 1)).ToArray());

        float difference = PartyPowerCalculator.CalculateCharacterPower(built, null, null)
                           - PartyPowerCalculator.CalculateCharacterPower(bare, null, null);

        Assert.Equal(11 * TalentRules.PowerPerPoint, difference, 3);
    }

    [Fact]
    public void HoldTheLineCountsOnlyOnAGarrison()
    {
        var hero = TestSave.Character("hero-1");
        hero.Level = 25;
        hero.Talents = Ranks(TierIFull.Append(("hold-the-line", 3)).ToArray());
        var save = TestSave.Roster(hero);

        float marching = PartyPowerCalculator.CalculatePartyPower(save, new[] { "hero-1" }, null);
        float walls = PartyPowerCalculator.CalculatePartyPower(save, new[] { "hero-1" }, null, onAGarrison: true);

        Assert.Equal(marching * 1.15f, walls, 1);
    }

    // -----------------------------------------------------------------
    // Learning and unlearning
    // -----------------------------------------------------------------

    private async Task SeedAsync(long level, Dictionary<string, int>? talents = null, string signature = "archer_snipe")
    {
        var hero = TestSave.Character("hero-1");
        hero.Level = level;
        hero.SignatureId = signature;
        hero.SignatureAffinity = AffinityTypes.Fire;
        hero.Talents = talents ?? new Dictionary<string, int>();
        _db.PlayerGameData.Add(new PlayerGameData
        {
            GameInstanceId = Realm,
            UserId = Player,
            GameData = Newtonsoft.Json.JsonConvert.SerializeObject(TestSave.Roster(hero)),
        });
        await _db.SaveChangesAsync();
    }

    private async Task<Dictionary<string, int>> StoredTalentsAsync()
    {
        _db.ChangeTracker.Clear();
        var row = await _db.PlayerGameData.SingleAsync();
        var character = (JsonObject)JsonNode.Parse(row.GameData)!["Characters"]![0]!;
        return TalentService.ReadTalents(character);
    }

    [Fact]
    public async Task LearningWritesTheRankIntoTheSave()
    {
        await SeedAsync(level: 3);

        var outcome = await Service.LearnAsync(Realm, Player, "hero-1", "keen-edge");

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(1, outcome.Talents!["keen-edge"]);
        Assert.Equal(2, outcome.Unspent);
        Assert.Equal(1, (await StoredTalentsAsync())["keen-edge"]);
    }

    [Fact]
    public async Task ReadingGivesTheStoredRanksAndWritesNothing()
    {
        await SeedAsync(level: 3, Ranks(("keen-edge", 2)));
        var before = (await _db.PlayerGameData.SingleAsync()).GameData;

        var outcome = await Service.ReadAsync(Realm, Player, "hero-1");

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(2, outcome.Talents!["keen-edge"]);
        Assert.Equal(1, outcome.Unspent);
        _db.ChangeTracker.Clear();
        Assert.Equal(before, (await _db.PlayerGameData.SingleAsync()).GameData);
    }

    [Fact]
    public async Task ReadingSomeoneNotInTheRoster_IsNotFound()
    {
        await SeedAsync(level: 3);

        var outcome = await Service.ReadAsync(Realm, Player, "nobody");

        Assert.Equal(TalentError.NoSuchCharacter, outcome.Error);
    }

    [Fact]
    public async Task SwearingAnOath_ThenTheOtherSide_IsRefused()
    {
        await SeedAsync(level: 20, Ranks(TierIFull));

        Assert.True((await Service.LearnAsync(Realm, Player, "hero-1", "piercing-shot")).Succeeded);
        var other = await Service.LearnAsync(Realm, Player, "hero-1", "split-arrow");

        Assert.Equal(TalentError.Refused, other.Error);
        Assert.Contains("already sworn", other.Message);
    }

    [Fact]
    public async Task AMageCannotLearnAnArchersNode()
    {
        await SeedAsync(level: 5, signature: "mage_bolt");
        var outcome = await Service.LearnAsync(Realm, Player, "hero-1", "long-draw");
        Assert.Equal(TalentError.Refused, outcome.Error);
    }

    [Fact]
    public async Task ARefusalSaysWhy_AndChangesNothing()
    {
        await SeedAsync(level: 1, Ranks(("iron-hide", 1)));

        var outcome = await Service.LearnAsync(Realm, Player, "hero-1", "iron-hide");

        Assert.Equal(TalentError.Refused, outcome.Error);
        Assert.Contains("No points", outcome.Message);
        Assert.Equal(1, (await StoredTalentsAsync())["iron-hide"]);
    }

    // -----------------------------------------------------------------
    // A plan, learnt at once (Trainer 2: plan, then confirm)
    // -----------------------------------------------------------------

    /// <summary>Tier I filled a rank at a time, in the order a player might plan it.</summary>
    private static List<string> TierIPlan() =>
        TierIFull.SelectMany(r => Enumerable.Repeat(r.Item1, r.Item2)).ToList();

    [Fact]
    public async Task APlanIsLearntInOrder_SoItCanReachTheNextTier()
    {
        await SeedAsync(level: 12);
        var plan = TierIPlan();
        plan.Add("heavy-draw"); // Tier II: open only because the ten before it are in the same plan

        var outcome = await Service.LearnManyAsync(Realm, Player, "hero-1", plan);

        Assert.True(outcome.Succeeded, outcome.Message);
        var stored = await StoredTalentsAsync();
        Assert.Equal(3, stored["keen-edge"]);
        Assert.Equal(1, stored["heavy-draw"]);
        Assert.Equal(TalentRules.PointsFor(12) - 11, outcome.Unspent);
    }

    [Fact]
    public async Task APlanWithOneIllegalRank_LearnsNothing()
    {
        await SeedAsync(level: 12, Ranks(("iron-hide", 1)));

        // The Tier II rank comes before Tier I is full: refused, and the keen-edge before it is not kept either.
        var outcome = await Service.LearnManyAsync(Realm, Player, "hero-1", new List<string> { "keen-edge", "heavy-draw", "keen-edge" });

        Assert.Equal(TalentError.Refused, outcome.Error);
        Assert.False(string.IsNullOrEmpty(outcome.Message));
        var stored = await StoredTalentsAsync();
        Assert.Equal(1, stored["iron-hide"]);
        Assert.False(stored.ContainsKey("keen-edge"), "all or none");
    }

    [Fact]
    public async Task APlanLongerThanThePointsIsRefused()
    {
        await SeedAsync(level: 2);
        var outcome = await Service.LearnManyAsync(Realm, Player, "hero-1", new List<string> { "keen-edge", "keen-edge", "keen-edge" });
        Assert.Equal(TalentError.Refused, outcome.Error);
        Assert.Contains("No points", outcome.Message);
        Assert.Empty(await StoredTalentsAsync());
    }

    [Fact]
    public async Task AnEmptyPlanIsRefused()
    {
        await SeedAsync(level: 5);
        Assert.Equal(TalentError.Refused, (await Service.LearnManyAsync(Realm, Player, "hero-1", new List<string>())).Error);
    }

    [Fact]
    public async Task ConfirmingAPlan_RecordsTheGuidedPathsTalentStep()
    {
        await SeedAsync(level: 3);
        var log = new FakeSessionLog();
        var steps = new FirstStepsService(_db, Content, new ItemLedgerService(_db, log, NullLogger<ItemLedgerService>.Instance), log);
        var service = new TalentService(_db, Gold, log, Content, firstSteps: steps);

        Assert.True((await service.LearnManyAsync(Realm, Player, "hero-1", new List<string> { "keen-edge", "iron-hide" })).Succeeded);

        var progress = await steps.ReadAsync(Realm, Player);
        Assert.Contains(GuidedPathRules.Talent, progress!.DoneSteps);
    }

    [Fact]
    public async Task ACharacterNotInTheRosterLearnsNothing()
    {
        await SeedAsync(level: 5);
        Assert.Equal(TalentError.NoSuchCharacter, (await Service.LearnAsync(Realm, Player, "stranger", "keen-edge")).Error);
    }

    [Fact]
    public async Task ARespecCostsGold_AndRefundsEveryPoint()
    {
        await SeedAsync(level: 12, Ranks(TierIFull));
        await Gold.GrantAsync(Realm, Player, 1000, "test");

        var outcome = await Service.RespecAsync(Realm, Player, "hero-1");

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(1000 - 12 * TalentRules.RespecGoldPerLevel, outcome.GoldBalance);
        Assert.Empty(await StoredTalentsAsync());
    }

    [Fact]
    public async Task ARespecThePlayerCannotAfford_KeepsTheTalents()
    {
        await SeedAsync(level: 12, Ranks(("iron-hide", 3)));

        var outcome = await Service.RespecAsync(Realm, Player, "hero-1");

        Assert.Equal(TalentError.InsufficientGold, outcome.Error);
        Assert.Equal(3, (await StoredTalentsAsync())["iron-hide"]);
    }

    [Fact]
    public async Task NothingToUnlearn_CostsNothing()
    {
        await SeedAsync(level: 12);
        await Gold.GrantAsync(Realm, Player, 1000, "test");

        Assert.Equal(TalentError.NothingToUnlearn, (await Service.RespecAsync(Realm, Player, "hero-1")).Error);
        Assert.Equal(1000, await Gold.BalanceAsync(Realm, Player));
    }

    // -----------------------------------------------------------------
    // One free respec a season, from level 40
    // -----------------------------------------------------------------

    [Fact]
    public async Task TheFirstRespecAtForty_IsFree_AndTheNextIsPaid()
    {
        await SeedAsync(level: 40, Ranks(TierIFull));

        Assert.Equal(0, (await Service.ReadAsync(Realm, Player, "hero-1")).RespecCost);
        var free = await Service.RespecAsync(Realm, Player, "hero-1");

        Assert.True(free.Succeeded, free.Message);
        Assert.True(free.FreeRespecUsed);
        Assert.Equal(40 * TalentRules.RespecGoldPerLevel, free.RespecCost);
        Assert.Empty(await StoredTalentsAsync());

        Assert.True((await Service.LearnAsync(Realm, Player, "hero-1", "keen-edge")).Succeeded);
        Assert.Equal(TalentError.InsufficientGold, (await Service.RespecAsync(Realm, Player, "hero-1")).Error);
        Assert.Equal(1, (await StoredTalentsAsync())["keen-edge"]);

        await Gold.GrantAsync(Realm, Player, 5000, "test");
        Assert.Equal(5000 - 40 * TalentRules.RespecGoldPerLevel, (await Service.RespecAsync(Realm, Player, "hero-1")).GoldBalance);
    }

    [Fact]
    public async Task NothingToUnlearn_KeepsTheFreeRespec()
    {
        await SeedAsync(level: 40);
        Assert.Equal(TalentError.NothingToUnlearn, (await Service.RespecAsync(Realm, Player, "hero-1")).Error);
        Assert.False((await Service.ReadAsync(Realm, Player, "hero-1")).FreeRespecUsed);
    }

    /// <summary>A save can neither bring the free respec back nor lose it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ASaveCannotWriteTheFreeRespecsMark(bool used)
    {
        var stored = TestSave.Character("hero-1", 40);
        stored.FreeRespecUsed = used;
        var claimed = TestSave.Character("hero-1", 40);
        claimed.FreeRespecUsed = !used;
        var incoming = TestSave.AsNode(TestSave.Roster(claimed));

        Assert.Equal(1, TalentService.ReconcileTalents(incoming, Newtonsoft.Json.JsonConvert.SerializeObject(TestSave.Roster(stored))));
        Assert.Equal(used, TalentService.ReadFreeRespecUsed((JsonObject)incoming["Characters"]![0]!));
    }

    /// <summary>A save whose roster is null leaves everyone out, and its own word for who is kept is not taken.</summary>
    [Fact]
    public void ASaveWithNoRoster_KeepsWhatTheStoredOneHeld()
    {
        var hero = TestSave.Character("hero-1", 40);
        hero.FreeRespecUsed = true;
        var empty = new JsonObject { ["Characters"] = null, [TalentService.Kept] = new JsonObject { ["hero-9"] = new JsonObject { ["Level"] = 45 } } };
        TalentService.ReconcileTalents(empty, Newtonsoft.Json.JsonConvert.SerializeObject(TestSave.Roster(hero)));
        Assert.Equal(new[] { "hero-1" }, ((JsonObject)empty[TalentService.Kept]!).Select(k => k.Key));

        var back = TestSave.AsNode(TestSave.Roster(TestSave.Character("hero-1", 40)));
        TalentService.ReconcileTalents(back, empty.ToJsonString());
        Assert.True(TalentService.ReadFreeRespecUsed((JsonObject)back["Characters"]![0]!));
    }

    /// <summary>Left out of one save and back in the next, a hero has what they had: no free respec, and no second free one.</summary>
    [Fact]
    public void AHeroLeftOutOfASave_ComesBackAsTheyWere()
    {
        var hero = TestSave.Character("hero-1", 40);
        hero.FreeRespecUsed = true;
        hero.Talents = new Dictionary<string, int> { ["keen-edge"] = 3 };
        var other = TestSave.Character("hero-2", 5);

        var without = TestSave.AsNode(TestSave.Roster(other));
        TalentService.ReconcileTalents(without, Newtonsoft.Json.JsonConvert.SerializeObject(TestSave.Roster(hero, other)));
        var stillWithout = TestSave.AsNode(TestSave.Roster(other));
        stillWithout[TalentService.Kept] = new System.Text.Json.Nodes.JsonObject();   // a save's own word for it counts for nothing
        TalentService.ReconcileTalents(stillWithout, without.ToJsonString());

        var claimed = TestSave.AsNode(TestSave.Roster(TestSave.Character("hero-1", 1), other));
        Assert.Equal(1, HeroLevels.KeepLevels(claimed, stillWithout.ToJsonString(), null));
        TalentService.ReconcileTalents(claimed, stillWithout.ToJsonString());

        var back = (JsonObject)claimed["Characters"]![0]!;
        Assert.Equal(40, (long)back["Level"]!);
        Assert.True(TalentService.ReadFreeRespecUsed(back));
        Assert.Equal(3, TalentService.ReadTalents(back)["keen-edge"]);
        Assert.Null(claimed[TalentService.Kept]);
    }

    /// <summary>
    /// At 39 a hero still has the points, so counting them is not enough: the fourth tier is shut, and without this the
    /// letter about redesigned trees would go out.
    /// </summary>
    [Fact]
    public void AHeroPutFromFortyToThirtyNine_LosesTheTalents_WithoutTheLetter()
    {
        var hero = TestSave.Character("hero-1", 39);
        hero.SignatureId = "archer_snipe";
        hero.Talents = TalentDirectionRules.NextRanks(null, 40, "Archer", "archer-volley").Take(42).GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());
        Assert.True(TalentRules.IsLegal(hero.Talents, 40, "Archer"));
        Assert.True(TalentRules.Spent(hero.Talents) <= TalentRules.PointsFor(39));
        var save = TestSave.AsNode(TestSave.Roster(hero));

        HeroLevels.DropUnpaidTalents(save, new[] { new LoweredHero("hero-1", 40, 0, 39, 0) }, Content.Signatures);

        Assert.Empty(TalentService.ReadTalents((JsonObject)save["Characters"]![0]!));
        Assert.Empty(TalentService.ResetIllegal(save, Content.Signatures));
    }

    // -----------------------------------------------------------------
    // The old trees are given back
    // -----------------------------------------------------------------

    [Fact]
    public async Task OldTalents_AreUnlearntForFree_WhenTheHeroNextTrains()
    {
        await SeedAsync(level: 12, Ranks(("iron_hide", 5), ("keen_edge", 5)));

        var outcome = await Service.LearnAsync(Realm, Player, "hero-1", "keen-edge");

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(Ranks(("keen-edge", 1)), outcome.Talents);
        Assert.Equal(TalentRules.PointsFor(12) - 1, outcome.Unspent);
    }

    [Fact]
    public async Task ARespecOfOldTalents_CostsNothing()
    {
        await SeedAsync(level: 12, Ranks(("iron_hide", 5)));
        await Gold.GrantAsync(Realm, Player, 1000, "test");

        Assert.Equal(TalentError.NothingToUnlearn, (await Service.RespecAsync(Realm, Player, "hero-1")).Error);
        Assert.Equal(1000, await Gold.BalanceAsync(Realm, Player));
        Assert.Empty(await StoredTalentsAsync());
    }

    [Fact]
    public void ResetIllegal_ClearsOnlyHeroesHoldingAnOldTree()
    {
        var old = TestSave.Character("old", 12);
        old.SignatureId = "archer_snipe";
        old.Talents = Ranks(("iron_hide", 5), ("keen_edge", 2));
        var fresh = TestSave.Character("fresh", 12);
        fresh.SignatureId = "archer_snipe";
        fresh.Talents = Ranks(("iron-hide", 2));
        var save = TestSave.AsNode(TestSave.Roster(old, fresh));

        var reset = TalentService.ResetIllegal(save, Content.Signatures);

        Assert.Equal(new[] { ("old", 7) }, reset);
        Assert.Empty(TalentService.ReadTalents((JsonObject)save["Characters"]![0]!));
        Assert.Equal(2, TalentService.ReadTalents((JsonObject)save["Characters"]![1]!)["iron-hide"]);
    }

    // -----------------------------------------------------------------
    // A save cannot teach itself
    // -----------------------------------------------------------------

    private static string StoredWith(Dictionary<string, int> talents)
    {
        var hero = TestSave.Character("hero-1");
        hero.Talents = talents;
        return Newtonsoft.Json.JsonConvert.SerializeObject(TestSave.Roster(hero));
    }

    [Fact]
    public void ASaveThatWritesItsOwnRanks_IsPutBack()
    {
        var incoming = TestSave.AsNode(TestSave.Roster(TestSave.Character("hero-1")));
        incoming["Characters"]![0]!["Talents"] = new JsonObject { ["keen-edge"] = 3, ["unbreakable"] = 1 };

        int corrected = TalentService.ReconcileTalents(incoming, StoredWith(Ranks(("keen-edge", 2))));

        Assert.Equal(1, corrected);
        Assert.Equal(Ranks(("keen-edge", 2)), TalentService.ReadTalents((JsonObject)incoming["Characters"]![0]!));
    }

    [Fact]
    public void ASaveThatForgetsItsRanks_KeepsThemAnyway()
    {
        var incoming = TestSave.AsNode(TestSave.Roster(TestSave.Character("hero-1")));
        ((JsonObject)incoming["Characters"]![0]!).Remove("Talents");

        TalentService.ReconcileTalents(incoming, StoredWith(Ranks(("iron-hide", 3))));

        Assert.Equal(3, TalentService.ReadTalents((JsonObject)incoming["Characters"]![0]!)["iron-hide"]);
    }

    [Fact]
    public void ANewCharacterStartsWithNone()
    {
        var incoming = TestSave.AsNode(TestSave.Roster(TestSave.Character("newcomer")));
        incoming["Characters"]![0]!["Talents"] = new JsonObject { ["keen-edge"] = 3 };

        TalentService.ReconcileTalents(incoming, StoredWith(Ranks(("keen-edge", 2))));

        Assert.Empty(TalentService.ReadTalents((JsonObject)incoming["Characters"]![0]!));
    }
}
