using System.Text.Json.Nodes;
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
/// Trainer build directions (ClickUp 12): two a class, each swearing its own oaths; a hero following one has every
/// free point spent its way by the server, when it is turned on, when a save brings a level, and after a respec.
/// </summary>
public class TalentDirectionTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private static readonly Guid Realm = Guid.NewGuid();
    private const string Player = "player-1";

    public void Dispose() => _db.Dispose();

    private static readonly FakeGameContent Content = new()
    {
        Signatures = new[]
        {
            new SignatureDefinition { SignatureId = "warrior_slam", Class = "Warrior", BaseAbilityLinkName = "Ground_Slam_1" },
            new SignatureDefinition { SignatureId = "archer_snipe", Class = "Archer", BaseAbilityLinkName = "Snipe_Shot_1" },
            new SignatureDefinition { SignatureId = "mage_bolt", Class = "Mage", BaseAbilityLinkName = "Lightning_Strike_1" },
            new SignatureDefinition { SignatureId = "cleric_mend", Class = "Cleric", BaseAbilityLinkName = "Mend_1" },
        }
    };

    private GoldService Gold => new(_db, new FakeSessionLog(), NullLogger<GoldService>.Instance);
    private TalentService Service => new(_db, Gold, new FakeSessionLog(), Content);

    private static Dictionary<string, int> Learn(IEnumerable<string> ranks)
    {
        var result = new Dictionary<string, int>();
        foreach (var id in ranks) result[id] = result.TryGetValue(id, out var r) ? r + 1 : 1;
        return result;
    }

    // -----------------------------------------------------------------
    // The directions
    // -----------------------------------------------------------------

    [Fact]
    public void EveryClassHasTwoDirections_EachSwearingOneOathARow()
    {
        foreach (var tree in TalentRules.Trees)
        {
            var directions = TalentDirectionRules.For(tree.Class).ToList();
            Assert.Equal(2, directions.Count);
            foreach (var d in directions)
            {
                Assert.Equal(TalentRules.OathRows,
                    d.Oaths.Select(o => tree.Node(o)!.Row));
                Assert.All(d.Priority, s => Assert.NotNull(tree.Node(s.Node)));
                Assert.All(d.Priority, s => Assert.InRange(s.Rank, 1, tree.Node(s.Node)!.MaxRank));
            }
            // The two take opposite sides of every oath.
            Assert.Empty(directions[0].Oaths.Intersect(directions[1].Oaths));
        }
        Assert.Equal(TalentDirectionRules.All.Count, TalentDirectionRules.All.Select(d => d.Id).Distinct().Count());
    }

    [Theory]
    [InlineData(30, 33, 3)]
    [InlineData(40, 44, 4)]
    [InlineData(45, 49, 4)]
    public void EveryDirectionSpendsAllItsPoints_Legally_WithItsOwnOaths(long level, int points, int oaths)
    {
        foreach (var d in TalentDirectionRules.All)
        {
            var ranks = Learn(TalentDirectionRules.NextRanks(null, level, d.Class, d.Id));
            Assert.Equal(points, TalentRules.Spent(ranks));
            Assert.True(TalentRules.IsLegal(ranks, level, d.Class), d.Id);
            Assert.All(d.Oaths.Take(oaths), o => Assert.Equal(1, TalentRules.RankOf(ranks, o)));
        }
    }

    [Fact]
    public void TheOathComesWithThePointThatOpensIt()
    {
        // Level 10 is 11 points: ten in Tier I, then Cleaving Arc at once.
        var ranks = TalentDirectionRules.NextRanks(null, 10, "Warrior", "warrior-tank");
        Assert.Equal(11, ranks.Count);
        Assert.Equal("cleaving-arc", ranks.Last());
        Assert.Equal(3, Learn(ranks)["shield-wall"]);
    }

    [Fact]
    public void LevellingOneAtATime_EndsWhereLevellingAtOnceDoes()
    {
        var stepwise = new Dictionary<string, int>();
        for (long level = 1; level <= 30; level++)
            foreach (var id in TalentDirectionRules.NextRanks(stepwise, level, "Mage", "mage-storm"))
                stepwise[id] = TalentRules.RankOf(stepwise, id) + 1;

        var atOnce = Learn(TalentDirectionRules.NextRanks(null, 30, "Mage", "mage-storm"));
        Assert.Equal(atOnce.OrderBy(e => e.Key), stepwise.OrderBy(e => e.Key));
    }

    [Fact]
    public void AHeroThatSworeTheOtherOathByHand_StillSpendsEveryPoint()
    {
        // The Tank swears Cleaving Arc; this one swore Elemental Edge before following it.
        var hand = new Dictionary<string, int> { ["keen-edge"] = 3, ["iron-hide"] = 3, ["long-reach"] = 3, ["quick-feet"] = 1, ["elemental-edge"] = 1 };
        var ranks = new Dictionary<string, int>(hand);
        foreach (var id in TalentDirectionRules.NextRanks(hand, 30, "Warrior", "warrior-tank"))
            ranks[id] = TalentRules.RankOf(ranks, id) + 1;

        Assert.Equal(TalentRules.PointsFor(30), TalentRules.Spent(ranks));
        Assert.True(TalentRules.IsLegal(ranks, 30, "Warrior"));
        Assert.Equal(0, TalentRules.RankOf(ranks, "cleaving-arc"));
        Assert.Equal(1, TalentRules.RankOf(ranks, "juggernaut"));
    }

    [Fact]
    public void AnotherClassesDirection_SpendsNothing_AndIsRefused()
    {
        Assert.Empty(TalentDirectionRules.NextRanks(null, 30, "Archer", "warrior-tank"));
        Assert.NotNull(TalentDirectionRules.WhyNotFollow("warrior-tank", "Archer"));
        Assert.NotNull(TalentDirectionRules.WhyNotFollow("no-such", "Archer"));
        Assert.Null(TalentDirectionRules.WhyNotFollow(null, "Archer"));
        Assert.Null(TalentDirectionRules.WhyNotFollow("archer-volley", "Archer"));
    }

    // -----------------------------------------------------------------
    // The server
    // -----------------------------------------------------------------

    private async Task SeedAsync(long level, Dictionary<string, int>? talents = null, string signature = "warrior_slam", string? direction = null)
    {
        var hero = TestSave.Character("hero-1");
        hero.Level = level;
        hero.SignatureId = signature;
        hero.SignatureAffinity = AffinityTypes.Fire;
        hero.Talents = talents ?? new Dictionary<string, int>();
        hero.TalentDirection = direction;
        _db.PlayerGameData.Add(new PlayerGameData
        {
            GameInstanceId = Realm,
            UserId = Player,
            GameData = Newtonsoft.Json.JsonConvert.SerializeObject(TestSave.Roster(hero)),
        });
        await _db.SaveChangesAsync();
    }

    private async Task<JsonObject> StoredHeroAsync()
    {
        _db.ChangeTracker.Clear();
        var row = await _db.PlayerGameData.SingleAsync();
        return (JsonObject)JsonNode.Parse(row.GameData)!["Characters"]![0]!;
    }

    [Fact]
    public async Task FollowingADirection_SpendsEveryFreePointAtOnce()
    {
        await SeedAsync(level: 12);

        var outcome = await Service.SetDirectionAsync(Realm, Player, "hero-1", "warrior-tank");

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal("warrior-tank", outcome.Direction);
        Assert.Equal(0, outcome.Unspent);
        Assert.Equal(1, outcome.Talents!["cleaving-arc"]);
        var stored = await StoredHeroAsync();
        Assert.Equal("warrior-tank", TalentService.ReadDirection(stored));
        Assert.Equal(13, TalentRules.Spent(TalentService.ReadTalents(stored)));
    }

    [Fact]
    public async Task TurningItOff_KeepsWhatWasLearnt()
    {
        await SeedAsync(level: 12, direction: "warrior-tank", talents: Learn(TalentDirectionRules.NextRanks(null, 12, "Warrior", "warrior-tank")));

        var outcome = await Service.SetDirectionAsync(Realm, Player, "hero-1", null);

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Null(outcome.Direction);
        Assert.Equal(13, TalentRules.Spent(outcome.Talents!));
        Assert.Null(TalentService.ReadDirection(await StoredHeroAsync()));
    }

    [Fact]
    public async Task AnotherClassesDirection_IsRefused_AndChangesNothing()
    {
        await SeedAsync(level: 12);

        var outcome = await Service.SetDirectionAsync(Realm, Player, "hero-1", "archer-volley");

        Assert.Equal(TalentError.Refused, outcome.Error);
        var stored = await StoredHeroAsync();
        Assert.Null(TalentService.ReadDirection(stored));
        Assert.Empty(TalentService.ReadTalents(stored));
    }

    [Fact]
    public async Task FollowingADirection_RecordsTheGuidedPathsTalentStep()
    {
        await SeedAsync(level: 3);
        var log = new FakeSessionLog();
        var steps = new FirstStepsService(_db, Content, new ItemLedgerService(_db, log, NullLogger<ItemLedgerService>.Instance), log);
        var service = new TalentService(_db, Gold, log, Content, firstSteps: steps);

        Assert.True((await service.SetDirectionAsync(Realm, Player, "hero-1", "warrior-slayer")).Succeeded);

        Assert.Contains(GuidedPathRules.Talent, (await steps.ReadAsync(Realm, Player))!.DoneSteps);
    }

    [Fact]
    public async Task ARespec_SpendsAgainTheDirectionsWay()
    {
        // Points spent by hand, then the Slayer chosen (nothing free) and a respec: the hero comes back a Slayer.
        await SeedAsync(level: 12, direction: "warrior-slayer",
            talents: new Dictionary<string, int> { ["shield-wall"] = 3, ["iron-hide"] = 3, ["long-reach"] = 3, ["quick-feet"] = 1, ["cleaving-arc"] = 1, ["thick-skin"] = 2 });
        await Gold.GrantAsync(Realm, Player, 10_000, "test");

        var outcome = await Service.RespecAsync(Realm, Player, "hero-1");

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(Learn(TalentDirectionRules.NextRanks(null, 12, "Warrior", "warrior-slayer")), outcome.Talents);
        Assert.Equal(1, outcome.Talents!["elemental-edge"]);
        Assert.Equal(outcome.Talents, TalentService.ReadTalents(await StoredHeroAsync()));
    }

    [Fact]
    public void ASaveThatRaisesTheLevel_IsSpentTheDirectionsWay()
    {
        var hero = TestSave.Character("hero-1", 13);
        hero.SignatureId = "archer_snipe";
        hero.TalentDirection = "archer-volley";
        hero.Talents = Learn(TalentDirectionRules.NextRanks(null, 12, "Archer", "archer-volley"));
        var manual = TestSave.Character("hero-2", 13);
        manual.SignatureId = "archer_snipe";
        var save = TestSave.AsNode(TestSave.Roster(hero, manual));

        var followed = TalentService.FollowDirections(save, Content.Signatures);

        Assert.Single(followed);
        Assert.Single(followed[0].Learnt);
        Assert.Equal(TalentRules.PointsFor(13), TalentRules.Spent(TalentService.ReadTalents((JsonObject)save["Characters"]![0]!)));
        Assert.Empty(TalentService.ReadTalents((JsonObject)save["Characters"]![1]!));
    }

    [Fact]
    public void ASaveCannotChooseItsOwnDirection()
    {
        var stored = TestSave.Character("hero-1");
        stored.TalentDirection = "archer-volley";
        var incoming = TestSave.AsNode(TestSave.Roster(TestSave.Character("hero-1")));
        incoming["Characters"]![0]!["TalentDirection"] = "archer-sharpshooter";

        TalentService.ReconcileTalents(incoming, Newtonsoft.Json.JsonConvert.SerializeObject(TestSave.Roster(stored)));
        Assert.Equal("archer-volley", TalentService.ReadDirection((JsonObject)incoming["Characters"]![0]!));

        var newcomer = TestSave.AsNode(TestSave.Roster(TestSave.Character("newcomer")));
        newcomer["Characters"]![0]!["TalentDirection"] = "archer-volley";
        TalentService.ReconcileTalents(newcomer, Newtonsoft.Json.JsonConvert.SerializeObject(TestSave.Roster(stored)));
        Assert.Null(TalentService.ReadDirection((JsonObject)newcomer["Characters"]![0]!));
    }
}
