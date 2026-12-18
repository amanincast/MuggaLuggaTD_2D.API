using Enums;
using Items.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// The Deep Envoy (design earth-kingdom §4, queue earth-kingdom #2): she writes once the long road's chapter V is
/// done (Mike, 2026-12-15), waits at least 5 hexes from the capital, and her hand-in, with a company at rest there, opens
/// the Earth Kingdom.
/// </summary>
public class EnvoyTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeGameContent _content = new()
    {
        DroppableItems = new[] { new ItemTemplate { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon } }
    };

    public void Dispose() => _db.Dispose();

    private GoldService Gold => new(_db, new FakeSessionLog(), NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet => new(_db, new FakeSessionLog(), NullLogger<MaterialWalletService>.Instance);
    private ItemLedgerService Items => new(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance);
    private TavernService Tavern => new(_db, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<TavernService>.Instance);
    private PartyService Parties => new(_db, Tavern, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<PartyService>.Instance, Items);
    private OtherWorldService Worlds => new(_db, new FakeSessionLog());
    private LetterService Letters => new(_db, new FakeHubContext(), NullLogger<LetterService>.Instance, new FakeClock());
    private EnvoyService Envoy => new(_db, _content, Worlds, new FakeSessionLog(), NullLogger<EnvoyService>.Instance, Letters);
    private QuestService Quests => new(_db, _content, Items, Gold, Wallet, new FakeSessionLog(), letters: Letters, worlds: Worlds, envoy: Envoy);

    /// <summary>
    /// The capital r0 at the middle; r4 four hexes out, r5a and r5b five out, r7 seven out; r6c, six out, is a rival's
    /// capital. The player's company stands in the capital.
    /// </summary>
    private async Task<(Guid Instance, Guid Company)> SeedAsync(bool marchesWon = true, int level = 10)
    {
        var instance = await _db.AddInstanceAsync();
        var capital = TestWorld.OwnedBy(TestIds.Player, "r0");
        capital.IsCapital = true;
        var rival = TestWorld.Region("r6c", q: 6, r: 0, ownership: LocationOwnership.Player, ownerUserId: TestIds.Rival);
        rival.IsCapital = true;
        await _db.AddWorldAsync(instance.Id, TestWorld.Blob(capital,
            TestWorld.Region("r4", q: 4, r: 0), TestWorld.Region("r5a", q: 5, r: 0), TestWorld.Region("r5b", q: 0, r: 5),
            TestWorld.Region("r7", q: 7, r: 0), rival));

        var save = TestSave.Roster(TestSave.Character("hero-1", level), TestSave.Character("hero-2"));
        save.ActiveCharacterIds = new List<string> { "hero-1", "hero-2" };
        await _db.AddPlayerSaveAsync(instance.Id, TestIds.Player, TestSave.ToJson(save));

        _db.FirstStepsProgress.Add(new FirstStepsProgress
        {
            GameInstanceId = instance.Id, UserId = TestIds.Player,
            Done = string.Join(',', GuidedPathRules.Steps.Select(s => s.Key)),
            Road = string.Join(',', RoadRules.StepsOf(5, bases: false).Where(s => marchesWon || s != RoadRules.Marches))
        });
        await _db.SaveChangesAsync();
        var (_, list) = await Parties.ListAsync(instance.Id, TestIds.Player);
        return (instance.Id, list!.Parties.Single().Id);
    }

    private Task<PlayerQuest?> EnvoyQuestAsync(Guid instance) =>
        _db.PlayerQuests.AsNoTracking().FirstOrDefaultAsync(q => q.GameInstanceId == instance && q.OfferId == EnvoyRules.QuestId(OtherWorld.Earth));

    // -----------------------------------------------------------------
    // The rules
    // -----------------------------------------------------------------

    [Fact]
    public void SheWaitsOnTheNearestRingAtLeastFiveHexesOut_NeverOnACapital_AndAlwaysInTheSamePlace()
    {
        var capital = TestWorld.OwnedBy(TestIds.Player, "r0");
        capital.IsCapital = true;
        var rival = TestWorld.Region("r5c", q: -5, r: 0);
        rival.IsCapital = true;
        var world = new[] { capital, TestWorld.Region("r4", q: 4, r: 0), TestWorld.Region("r5a", q: 5, r: 0), TestWorld.Region("r5b", q: 0, r: 5),
            TestWorld.Region("r7", q: 7, r: 0), rival };

        var picks = Enumerable.Range(0, 40).Select(seed => EnvoyRules.PickRegion(world, TestIds.Player, "realm", seed)!.RegionId).ToList();

        Assert.All(picks, id => Assert.Contains(id, new[] { "r5a", "r5b" }));
        Assert.Contains("r5a", picks);
        Assert.Contains("r5b", picks);
        Assert.Equal(EnvoyRules.PickRegion(world, TestIds.Player, "realm", 3)!.RegionId, EnvoyRules.PickRegion(world, TestIds.Player, "realm", 3)!.RegionId);
    }

    [Fact]
    public void WithNothingFiveOut_SheWaitsFarther_AndWithNoCapitalNowhere()
    {
        var capital = TestWorld.OwnedBy(TestIds.Player, "r0");
        capital.IsCapital = true;
        Assert.Equal("r7", EnvoyRules.PickRegion(new[] { capital, TestWorld.Region("r4", q: 4, r: 0), TestWorld.Region("r7", q: 7, r: 0) }, TestIds.Player, "realm", 1)!.RegionId);
        Assert.Null(EnvoyRules.PickRegion(new[] { TestWorld.OwnedBy(TestIds.Player, "r0"), TestWorld.Region("r7", q: 7, r: 0) }, TestIds.Player, "realm", 1));
    }

    [Fact]
    public void SheIsAWanderingGiver_AndHerQuestIsNeverDoneByDeeds()
    {
        var offer = EnvoyRules.Offer(OtherWorld.Earth, "r5a", 10, 100);
        Assert.True(QuestRules.IsNpcGiver(offer.GiverId));
        Assert.True(EnvoyRules.IsEnvoy(offer.GiverId));
        Assert.Equal("r5a", SiteSpec.RegionIdOf(offer.GiverId));
        Assert.Equal(QuestKind.Seek, offer.Kind);
        Assert.Equal("earth", offer.Target);
        Assert.False(QuestRules.IsDone(offer, 1));
        Assert.Equal(0, QuestRules.Advance(offer, 0, new QuestDeed { RegionId = "r5a", ClearedSiteId = "r5a:1", AmbushWon = true }));
        Assert.True(EnvoyRules.Due(RoadRules.StepsOf(5, bases: false).ToList()));
        Assert.False(EnvoyRules.Due(RoadRules.StepsOf(5, bases: false).Where(s => s != RoadRules.Land).ToList()));
        Assert.False(EnvoyRules.Due(null));
    }

    // -----------------------------------------------------------------
    // The letter
    // -----------------------------------------------------------------

    [Fact]
    public async Task SheWritesOnceChapterFiveIsDone_PuttingHerQuestInTheLog()
    {
        var (instance, _) = await SeedAsync();

        string? region = await Envoy.CheckAsync(instance, TestIds.Player);

        Assert.Contains(region, new[] { "r5a", "r5b" });
        var quest = await EnvoyQuestAsync(instance);
        Assert.NotNull(quest);
        Assert.Equal(region, quest!.Offer.RegionId);
        Assert.Equal(10, quest.Offer.Level); // her chest is rolled at it
        var letters = await Letters.PageAsync(instance, TestIds.Player);
        var letter = Assert.Single(letters.Letters, l => l.Kind == nameof(LetterKind.EnvoyCalls));
        Assert.Equal(region, letter.RegionId);
        Assert.Equal(quest.Id.ToString(), letter.SubjectId);
        Assert.True(letter.Flagged, "it needs the player until she is found");

        // Asked again: the same quest, no second letter.
        Assert.Equal(region, await Envoy.CheckAsync(instance, TestIds.Player));
        Assert.Single((await Letters.PageAsync(instance, TestIds.Player)).Letters, l => l.Kind == nameof(LetterKind.EnvoyCalls));
    }

    [Fact]
    public async Task SheDoesNotWriteBeforeTheWarlordOfTheMarchesFalls_WhateverTheHeroesLevels()
    {
        var (instance, _) = await SeedAsync(marchesWon: false, level: 30);
        Assert.Null(await Envoy.CheckAsync(instance, TestIds.Player));
        Assert.Null(await EnvoyQuestAsync(instance));
    }

    [Fact]
    public async Task SheDoesNotWriteToAPlayerWhoseWorldIsAlreadyOpen()
    {
        var (instance, _) = await SeedAsync();
        await Worlds.UnlockAsync(instance, TestIds.Player, OtherWorld.Earth, "test");
        Assert.Null(await Envoy.CheckAsync(instance, TestIds.Player));
        Assert.Null(await EnvoyQuestAsync(instance));
    }

    [Fact]
    public async Task TheMapsReadNamesHerRegion_AndTheBoardCarriesHerQuest_OutsideTheThreeQuestLimit()
    {
        var (instance, _) = await SeedAsync();
        string? region = await Envoy.CheckAsync(instance, TestIds.Player);

        var worlds = await Worlds.ListAsync(instance, TestIds.Player, region);
        Assert.Equal(region, worlds.Worlds.Single(w => w.World == "earth").EnvoyRegionId);

        var (_, board) = await Quests.BoardAsync(instance, TestIds.Player);
        Assert.Single(board!.Active, q => q.Offer.Kind == QuestKind.Seek);
        // Three board quests still fit beside her.
        foreach (var offer in board.Offers.Take(QuestRules.MaxActive))
        {
            var (outcome, _) = await Quests.AcceptAsync(instance, TestIds.Player, offer.Id);
            Assert.True(outcome.Succeeded, outcome.Message);
        }
    }

    // -----------------------------------------------------------------
    // Finding her
    // -----------------------------------------------------------------

    [Fact]
    public async Task HandedInWithNoCompanyThere_SheIsNotFound()
    {
        var (instance, _) = await SeedAsync();
        await Envoy.CheckAsync(instance, TestIds.Player);
        var quest = await EnvoyQuestAsync(instance);

        var (outcome, _) = await Quests.HandInAsync(instance, TestIds.Player, quest!.Id);

        Assert.Equal(QuestError.NotThere, outcome.Error);
        Assert.False(await Worlds.IsUnlockedAsync(instance, TestIds.Player, OtherWorld.Earth));
    }

    [Fact]
    public async Task HandedInWithACompanyAtRestInHerRegion_TheEarthKingdomOpens_AndHerLetterNoLongerNeedsYou()
    {
        var (instance, company) = await SeedAsync();
        string region = (await Envoy.CheckAsync(instance, TestIds.Player))!;
        var quest = await EnvoyQuestAsync(instance);
        var party = await _db.PlayerParties.FirstAsync(p => p.Id == company);
        party.RegionId = region;
        party.SiteId = null;
        party.State = CompanyState.Idle;
        await _db.SaveChangesAsync();

        var (outcome, paid) = await Quests.HandInAsync(instance, TestIds.Player, quest!.Id);

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.NotEmpty(paid!.Items);
        Assert.True(await Worlds.IsUnlockedAsync(instance, TestIds.Player, OtherWorld.Earth));
        Assert.False((await Letters.PageAsync(instance, TestIds.Player)).Letters.Single(l => l.Kind == nameof(LetterKind.EnvoyCalls)).Flagged);
        Assert.Null(await Envoy.CheckAsync(instance, TestIds.Player));
    }

    [Fact]
    public async Task HerQuestHandedIn_ButTheWorldStillSealed_IsOpenedAtTheNextCheck()
    {
        // An unlock lost after the hand-in was kept (before the epic review's fix) left a player shut out for good: the
        // quest paid and gone, so she could never be found again. The next check opens the world.
        var (instance, _) = await SeedAsync();
        await Envoy.CheckAsync(instance, TestIds.Player);
        var quest = (await _db.PlayerQuests.SingleAsync(q => q.UserId == TestIds.Player && q.OfferId == EnvoyRules.QuestId(OtherWorld.Earth)));
        quest.DoneAt = quest.HandedInAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        Assert.False(await Worlds.IsUnlockedAsync(instance, TestIds.Player, OtherWorld.Earth));

        Assert.Null(await Envoy.CheckAsync(instance, TestIds.Player));

        Assert.True(await Worlds.IsUnlockedAsync(instance, TestIds.Player, OtherWorld.Earth));
    }

    [Fact]
    public async Task ACompanyOnTheRoadThere_DoesNotCount()
    {
        var (instance, company) = await SeedAsync();
        string region = (await Envoy.CheckAsync(instance, TestIds.Player))!;
        var party = await _db.PlayerParties.FirstAsync(p => p.Id == company);
        party.RegionId = region;
        party.State = CompanyState.Travelling;
        await _db.SaveChangesAsync();

        var (outcome, _) = await Quests.HandInAsync(instance, TestIds.Player, (await EnvoyQuestAsync(instance))!.Id);
        Assert.Equal(QuestError.NotThere, outcome.Error);
    }

    [Fact]
    public async Task HerQuestCannotBeAbandoned()
    {
        var (instance, _) = await SeedAsync();
        await Envoy.CheckAsync(instance, TestIds.Player);
        var (outcome, _) = await Quests.AbandonAsync(instance, TestIds.Player, (await EnvoyQuestAsync(instance))!.Id);
        Assert.Equal(QuestError.MayNotAbandon, outcome.Error);
        Assert.NotNull(await EnvoyQuestAsync(instance));
    }

    [Fact]
    public async Task ASeasonsEndWipesHerQuest_SoTheNextMapPicksAgain()
    {
        var (instance, _) = await SeedAsync();
        await Envoy.CheckAsync(instance, TestIds.Player);
        await QuestService.ResetRealmAsync(_db, instance);
        await _db.SaveChangesAsync();
        Assert.Null(await EnvoyQuestAsync(instance));
        Assert.NotNull(await Envoy.CheckAsync(instance, TestIds.Player));
    }

    [Fact]
    public async Task TheDebugCallWritesWhateverThePath()
    {
        var (instance, _) = await SeedAsync(marchesWon: false, level: 1);
        Assert.NotNull(await Envoy.CheckAsync(instance, TestIds.Player, force: true));
        Assert.True(await Envoy.DebugForgetAsync(instance, TestIds.Player));
        Assert.Null(await EnvoyQuestAsync(instance));
    }
}
