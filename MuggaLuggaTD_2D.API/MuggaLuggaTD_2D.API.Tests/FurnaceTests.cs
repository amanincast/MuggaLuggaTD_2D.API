using Enums;
using Items.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Controllers;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>The Furnace on the server (design furnace §5, §6, §8, Unity repo): the switch, a run and what it is paid, the best, the board and the Workshop.</summary>
public class FurnaceTests : IDisposable
{
    private const string Hero = "hero";
    private static readonly string Contract = SharedContract.Version;

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeSessionLog _log = new();
    private readonly FakeGameContent _content = new();
    private FurnaceSettings _settings = new(true);
    private DateTime _now = new(2026, 12, 26, 9, 0, 0, DateTimeKind.Utc);
    private Guid _realm, _company;

    public void Dispose() => _db.Dispose();

    private GoldService Gold(ApplicationDbContext db) => new(db, _log, NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet(ApplicationDbContext db) => new(db, _log, NullLogger<MaterialWalletService>.Instance);
    private ItemLedgerService Items(ApplicationDbContext db) => new(db, _log, NullLogger<ItemLedgerService>.Instance);
    private FurnaceService Furnace(ApplicationDbContext db)
    {
        var letters = new LetterService(db, null, NullLogger<LetterService>.Instance, new FakeClock(_now));
        return new(db, _content, Wallet(db), Gold(db), Items(db), _log, NullLogger<FurnaceService>.Instance, _settings, letters,
            new WarLogService(db, new FakeHubContext(), NullLogger<WarLogService>.Instance, new FakeClock(_now), letters)) { Clock = () => _now };
    }
    private PartyService Parties(ApplicationDbContext db) => new(db, new TavernService(db, _content, Wallet(db), Gold(db), _log, NullLogger<TavernService>.Instance),
        _content, Wallet(db), Gold(db), _log, NullLogger<PartyService>.Instance, new ItemLedgerService(db, _log, NullLogger<ItemLedgerService>.Instance), furnace: _settings);
    private OtherWorldService Worlds => new(_db, _log, null, _settings);

    /// <summary>A realm, and the player's company of one at rest in the capital or in the Furnace, which is open to them.</summary>
    private async Task RealmAsync(bool abroad = true, ApplicationDbContext? into = null)
    {
        var db = into ?? _db;
        var instance = await db.AddInstanceAsync();
        _realm = instance.Id;
        var capital = TestWorld.OwnedBy(TestIds.Player, "r1");
        capital.IsCapital = true;
        await db.AddWorldAsync(_realm, TestWorld.Blob(capital));
        db.Users.Add(new ApplicationUser { Id = TestIds.Player, UserName = TestIds.Player, DisplayName = "Mara" });
        await db.AddPlayerSaveAsync(_realm, TestIds.Player, TestSave.ToJson(TestSave.Roster(TestSave.Character(Hero, 20))));
        db.PlayerOtherWorlds.Add(new PlayerOtherWorld { GameInstanceId = _realm, UserId = TestIds.Player, World = "furnace" });
        db.PlayerGold.Add(new PlayerGold { GameInstanceId = _realm, UserId = TestIds.Player, SettledGold = 5, ExperienceEarned = 0, LastSettledAt = DateTime.UtcNow });
        var company = new PlayerParty
        {
            GameInstanceId = _realm, UserId = TestIds.Player, Name = "The Vanguard", State = abroad ? CompanyState.Abroad : CompanyState.Idle,
            WorldId = abroad ? "furnace" : null, RegionId = abroad ? null : "r1", SiteId = abroad ? null : TestWorld.KeepIn(capital),
            CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { Hero }),
        };
        db.PlayerParties.Add(company);
        await db.SaveChangesAsync();
        _company = company.Id;
    }

    private Task<FurnaceOutcome<FurnaceRunDto>> AskAsync(int from = 0) => Furnace(_db).BeginAsync(_realm, TestIds.Player, new(_company, Contract, from));

    private async Task<Guid> BeginAsync(int from = 0)
    {
        var begun = await AskAsync(from);
        Assert.True(begun.Error == FurnaceError.None, begun.Message);
        return begun.Answer!.RunId;
    }

    private static int Foes(int first, int last) => Enumerable.Range(first, last - first + 1).Sum(FurnaceRules.FoesIn);

    /// <summary>Reports <paramref name="wave"/> held, five minutes on.</summary>
    private Task<FurnaceOutcome<FurnaceHeldDto>> HeldAsync(Guid run, int wave, bool finish = false, int from = 0, double after = 300, int? kills = null)
    {
        _now = _now.AddSeconds(after);
        return Furnace(_db).HeldAsync(_realm, TestIds.Player, run, new(wave, kills ?? Foes(from + 1, wave), Contract), finish);
    }

    private async Task<FurnaceHeldDto> TakenAsync(Guid run, int wave, bool finish = false, int from = 0)
    {
        var held = await HeldAsync(run, wave, finish, from);
        Assert.True(held.Error == FurnaceError.None, held.Message);
        return held.Answer!;
    }

    private async Task<int> OwnedAsync(string material) =>
        await _db.PlayerMaterials.AsNoTracking().Where(m => m.MaterialName == material).SumAsync(m => m.Quantity);

    // The switch and the way in ----------------------------------------

    [Fact]
    public async Task UntilTheSwitchIsOn_NobodyIsShownItOrLetIn()
    {
        _settings = new FurnaceSettings();
        await RealmAsync(abroad: false);
        Assert.DoesNotContain((await Worlds.ListAsync(_realm, TestIds.Player)).Worlds, w => w.World == "furnace");
        Assert.Null(await Furnace(_db).StateAsync(_realm, TestIds.Player));
        var (sent, _) = await Parties(_db).PortalAsync(_realm, TestIds.Player, _company, new("furnace", Contract));
        Assert.Equal(PartyError.Sealed, sent.Error);

        var company = await _db.PlayerParties.SingleAsync();
        (company.State, company.WorldId) = (CompanyState.Abroad, "furnace");
        await _db.SaveChangesAsync();
        Assert.Equal(FurnaceError.Shut, (await AskAsync()).Error);
        Assert.Equal(FurnaceError.Shut, (await Furnace(_db).RaiseAsync(_realm, TestIds.Player, new(FurnacePiece.Archer, 1, Contract))).Error);
    }

    [Fact]
    public async Task OnceOpen_ItIsListed_ACompanyIsSent_AndOnlyFromThereARunBegins()
    {
        await RealmAsync(abroad: false);
        Assert.True((await Worlds.ListAsync(_realm, TestIds.Player)).Worlds.Single(w => w.World == "furnace").Unlocked);
        Assert.Equal(FurnaceError.NoCompany, (await AskAsync()).Error);

        var (sent, _) = await Parties(_db).PortalAsync(_realm, TestIds.Player, _company, new("furnace", Contract));
        Assert.True(sent.Succeeded, sent.Message);
        var begun = (await AskAsync()).Answer!;
        Assert.True(begun.Pays);
        Assert.Equal(FurnaceRules.FieldSeed(_realm.ToString(), 1), begun.Seed);
        Assert.Equal(FurnaceError.ContractMismatch, (await Furnace(_db).BeginAsync(_realm, TestIds.Player, new(_company, "0.0.1"))).Error);
        Assert.Equal(FurnaceError.Shut, (await Furnace(_db).BeginAsync(_realm, TestIds.Rival, new(_company, Contract))).Error);
    }

    // What a run is paid -----------------------------------------------

    /// <summary>A realm whose player's Furnace is still sealed, their delve <paramref name="deepest"/> deep.</summary>
    private async Task SealedAsync(int deepest, ApplicationDbContext? into = null)
    {
        var db = into ?? _db;
        await RealmAsync(abroad: false, into: db);
        db.PlayerOtherWorlds.RemoveRange(db.PlayerOtherWorlds);
        db.PlayerDelves.Add(new PlayerDelve { GameInstanceId = _realm, UserId = TestIds.Player, Deepest = deepest });
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(false, 20)]   // the switch off
    [InlineData(true, 19)]    // the Matriarch still standing
    public async Task UntilTheMatriarchFalls_NobodyIsCalled(bool open, int deepest)
    {
        _settings = new FurnaceSettings(open);
        await SealedAsync(deepest);
        await Furnace(_db).CallAsync(_realm, TestIds.Player);
        Assert.Equal((0, 0, 0), (await _db.Letters.CountAsync(), await _db.PlayerOtherWorlds.CountAsync(), await _db.WarLog.CountAsync()));
    }

    [Fact]
    public async Task TheMatriarchsFall_BringsTheHeraldsLetterAndTheWayIn_OnceASeason()
    {
        await SealedAsync(23);
        for (int i = 0; i < 2; i++) await Furnace(_db).CallAsync(_realm, TestIds.Player);
        var letter = await _db.Letters.SingleAsync();
        Assert.Equal((nameof(LetterKind.FurnaceCalls), TestIds.Player, FurnaceRules.Herald, "20"), (letter.Kind, letter.UserId, letter.ActorName, letter.Detail));
        Assert.True((await Worlds.ListAsync(_realm, TestIds.Player)).Worlds.Single(w => w.World == "furnace").Unlocked);
        Assert.Equal((nameof(WarLogKind.FurnaceOpened), "Mara"), (await _db.WarLog.SingleAsync()) is var line ? (line.Kind, line.ActorName) : default);

        // Another player's way in is their own, and the news tells only of the realm's first.
        _db.PlayerDelves.Add(new PlayerDelve { GameInstanceId = _realm, UserId = TestIds.Rival, Deepest = 40 });
        await _db.SaveChangesAsync();
        await Furnace(_db).CallAsync(_realm, TestIds.Rival);
        Assert.Equal((2, 1), (await _db.Letters.CountAsync(), await _db.WarLog.CountAsync()));

        // The next season it is shut again until they are that deep once more, and then he writes again.
        await OtherWorldService.ResetRealmAsync(_db, _realm);
        await DelveService.ResetRealmAsync(_db, _realm);
        (await _db.GameInstances.SingleAsync()).SeasonNumber++;
        await _db.SaveChangesAsync();
        await Furnace(_db).CallAsync(_realm, TestIds.Player);
        Assert.Equal(2, await _db.Letters.CountAsync());
        _db.PlayerDelves.Add(new PlayerDelve { GameInstanceId = _realm, UserId = TestIds.Player, Deepest = 20 });
        await _db.SaveChangesAsync();
        await Furnace(_db).CallAsync(_realm, TestIds.Player);
        Assert.Equal((3, 2), (await _db.Letters.CountAsync(), await _db.WarLog.CountAsync()));
    }

    [Fact]
    public async Task ACheckpointPaysItsTenWavesOnce_AndTheEndPaysTheRest()
    {
        await RealmAsync();
        var run = await BeginAsync();
        var first = await TakenAsync(run, 10);
        Assert.Equal((10, true, true, 10, 10), (first.Wave, first.Paid, first.IsBest, first.Deepest, first.Checkpoint));
        Assert.Equal(155, await OwnedAsync(FireTemperRules.Cinder));
        var purse = await _db.PlayerGold.AsNoTracking().SingleAsync();
        Assert.Equal(first.Experience, purse.ExperienceEarned);
        Assert.True(first.Experience > 0);
        Assert.Equal(5, purse.SettledGold);                                         // no gold comes with it

        // The answer was lost and asked for again: the same one, and nothing twice.
        var again = await TakenAsync(run, 10);
        Assert.Equal(first.Experience, again.Experience);
        Assert.Equal(155, await OwnedAsync(FireTemperRules.Cinder));

        var last = await TakenAsync(run, 14, finish: true);
        Assert.Equal((14, true), (last.Wave, last.Finished));
        Assert.Equal(155 + 21 + 22 + 23 + 24, await OwnedAsync(FireTemperRules.Cinder));
        Assert.Equal((14, 10), (last.Deepest, last.Checkpoint));
        Assert.Equal(last.Experience, (await TakenAsync(run, 14, finish: true)).Experience);
        Assert.Equal(FurnaceError.Over, (await HeldAsync(run, 20)).Error);
        Assert.Equal(first.Experience + last.Experience, (await _db.PlayerGold.AsNoTracking().SingleAsync()).ExperienceEarned);
    }

    // Its uniques -------------------------------------------------------

    private static readonly List<ItemTemplate> Gear = new()
    {
        new() { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon },
        new() { ItemName = "Grips", ItemType = ItemTypes.Gloves },
        new() { ItemName = "Hauberk", ItemType = ItemTypes.BodyArmor },
        new() { ItemName = "Hood", ItemType = ItemTypes.Helmet },
    };

    [Fact]
    public void TheSeasonsFirstUniqueIsCertain_AndThenOneBossWaveInFour()
    {
        Assert.Empty(FurnaceRules.UniquesFor(1, 39, false, Gear, new Random(1)));
        Assert.Empty(FurnaceRules.UniquesFor(41, 49, false, Gear, new Random(1)));     // no boss came
        Assert.Empty(FurnaceRules.UniquesFor(101, 200, false, Gear, new Random(1)));   // past what pays
        for (int seed = 0; seed < 50; seed++) Assert.Single(FurnaceRules.UniquesFor(31, 40, false, Gear, new Random(seed)));

        var dice = new Random(5);
        Assert.InRange(Enumerable.Range(0, 2000).Sum(_ => FurnaceRules.UniquesFor(41, 50, true, Gear, dice).Count), 420, 580);
    }

    [Theory]
    [InlineData(40, ItemRarityTypes.Rare, 6), InlineData(50, ItemRarityTypes.Rare, 6), InlineData(60, ItemRarityTypes.Legendary, 8), InlineData(100, ItemRarityTypes.Legendary, 8)]
    public void AUniqueIsOneOfTheThree_OnItsSlot_NeverAWorldsOwnRarity(int wave, ItemRarityTypes least, int tier)
    {
        var dice = new Random(wave);
        var made = Enumerable.Range(0, 300).Select(_ => FurnaceRules.MakeUnique(wave, Gear, dice)).ToList();
        Assert.Equal(3, made.Select(p => p.BossInfluence).Distinct().Count());
        Assert.All(made, p =>
        {
            Assert.Equal(BossInfluenceRules.Find(p.BossInfluence).Slot, p.ItemType);
            Assert.InRange(ItemRarityRules.Rank(p.Rarity), ItemRarityRules.Rank(least), ItemRarityRules.Rank(ItemRarityTypes.Legendary));
            Assert.True((int)p.PowerTier >= tier);
        });
    }

    [Theory]
    [InlineData(10, 0f, 10), InlineData(10, 5.9f, 10), InlineData(10, 6f, 9), InlineData(10, 9.5f, 6), InlineData(3, 60f, 0), InlineData(10, 9999f, 0)]
    public void KindlingKeepsAWhile_ThenFadesOneAtATime(int kindled, float idle, int left) =>
        Assert.Equal(left, BossInfluenceRules.KindledAfter(kindled, idle));

    /// <summary>A realm whose player has held <paramref name="deepest"/> this season, with gear to be found.</summary>
    private async Task DeepAsync(int deepest)
    {
        _content.DroppableItems = Gear;
        await RealmAsync();
        _db.FurnaceBests.Add(new FurnaceBest { GameInstanceId = _realm, UserId = TestIds.Player, SeasonNumber = 1, Deepest = deepest, Checkpoint = deepest });
        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task TheFirstPaidBossFromForty_LeavesAPiece_InTheLedger_Once()
    {
        await DeepAsync(30);
        var run = await BeginAsync(30);
        var held = await TakenAsync(run, 40, from: 30);
        var piece = Assert.Single(held.Uniques);
        var grant = await _db.ItemGrants.AsNoTracking().SingleAsync();
        Assert.Equal((piece.Id, TestIds.Player, "furnace wave=40"), (grant.ItemId, grant.UserId, grant.Source));
        Assert.Contains(piece.BossInfluence, grant.ItemJson);
        Assert.Equal(_now, (await _db.FurnaceBests.AsNoTracking().SingleAsync()).FirstUniqueAt);

        // The answer was lost: the same piece, whole, and no second one.
        var again = Assert.Single((await TakenAsync(run, 40, from: 30)).Uniques);
        Assert.Equal((piece.Id, piece.BossInfluence, piece.Rarity, piece.ExplicitAttributes?.Count), (again.Id, again.BossInfluence, again.Rarity, again.ExplicitAttributes?.Count));
        Assert.Equal(1, await _db.ItemGrants.CountAsync());

        // An end short of the next boss leaves none.
        Assert.Empty((await TakenAsync(run, 45, finish: true, from: 30)).Uniques);
    }

    [Theory]
    [InlineData(4, false), InlineData(5, true)]
    public async Task ManyUniquesInADay_AreLogged_AndStillGiven(int before, bool logged)
    {
        await DeepAsync(30);
        void Had(DateTime at, string detail, string user = TestIds.Player) => _db.ItemHistories.Add(new ItemHistory
            { GameInstanceId = _realm, UserId = user, ItemId = Guid.NewGuid().ToString(), At = at, Kind = ItemHistoryKinds.Reward, Detail = detail });
        // Their stories only, with no ledger rows: salvaged since, and they count all the same.
        for (int i = 0; i < before; i++) Had(_now, "furnace wave=50");
        Had(_now.Date.AddSeconds(-1), "furnace wave=50");   // yesterday's
        Had(_now, "debug furnace unique wave=50");
        Had(_now, "furnace wave=50", "another");
        await _db.SaveChangesAsync();

        Assert.Single((await TakenAsync(await BeginAsync(30), 40, from: 30)).Uniques);
        var lines = _log.Of("FURNACE-SUSPECT").ToList();
        Assert.Equal(logged ? 1 : 0, lines.Count);
        if (logged) Assert.Contains("uniques today=6", lines[0]);
    }

    [Theory]
    [InlineData(40, 249, true), InlineData(40, 250, false), InlineData(30, 249, false)]
    public async Task ADeepRunHeldTooFast_IsLogged_AndStillPaid(int from, double after, bool logged)
    {
        await DeepAsync(from);
        var held = await HeldAsync(await BeginAsync(from), from + 10, from: from, after: after);
        Assert.Equal((FurnaceError.None, from + 10, true), (held.Error, held.Answer?.Wave, held.Answer?.Paid));
        var lines = _log.Of("FURNACE-SUSPECT").ToList();
        Assert.Equal(logged ? 1 : 0, lines.Count);
        if (logged) Assert.Contains("waves=41-50 in=249s", lines[0]);
    }

    [Fact]
    public async Task ACheckpointToldLate_DoesNotMakeTheNextOneSuspect()
    {
        await DeepAsync(40);
        var run = await BeginAsync(40);
        foreach (var (wave, after) in new[] { (50, 480.0), (60, 160.0) })
            Assert.Equal(FurnaceError.None, (await HeldAsync(run, wave, from: 40, after: after)).Error);
        Assert.Empty(_log.Of("FURNACE-SUSPECT"));
    }

    [Fact]
    public async Task ARunThatIsNotPaid_LeavesNoUnique_AndTheFirstIsStillToCome()
    {
        await DeepAsync(30);
        for (int i = 0; i < FurnaceRules.PaidRunsADay; i++) await TakenAsync(await BeginAsync(30), 31, finish: true, from: 30);
        var unpaid = await TakenAsync(await BeginAsync(30), 40, from: 30);
        Assert.Equal((false, 0), (unpaid.Paid, unpaid.Uniques.Count));
        Assert.Null((await _db.FurnaceBests.AsNoTracking().SingleAsync()).FirstUniqueAt);

        _now = _now.AddDays(1);
        Assert.Single((await TakenAsync(await BeginAsync(30), 40, from: 30)).Uniques);
    }

    [Fact]
    public async Task AUniqueForTheAsking_IsOnlyForDevelopment_AndOnlyTheFurnaces()
    {
        await DeepAsync(0);
        Assert.IsType<NotFoundResult>((await Asked().DebugUnique(_realm, new(40))).Result);
        Assert.Equal(0, await _db.ItemGrants.CountAsync());
        var asked = Asked(where: "Development");
        Assert.IsType<NotFoundResult>((await asked.DebugUnique(_realm, new(40, BossInfluenceRules.StoneWard))).Result);
        var given = Assert.IsType<ItemSaveData>(Assert.IsType<OkObjectResult>((await asked.DebugUnique(_realm, new(60, BossInfluenceRules.Kindling))).Result).Value);
        Assert.Equal((BossInfluenceRules.Kindling, ItemTypes.Gloves), (given.BossInfluence, given.ItemType));
        Assert.Equal(1, await _db.ItemGrants.CountAsync());
    }

    [Fact]
    public async Task OnlyTheNextStretchIsTaken_NoFasterThanItComes()
    {
        await RealmAsync();
        var run = await BeginAsync();
        Assert.Equal(FurnaceError.NotBelieved, (await HeldAsync(run, 20)).Error);
        Assert.Equal(FurnaceError.NotBelieved, (await HeldAsync(run, 10, kills: Foes(1, 10) - 1)).Error);
        var second = await BeginAsync();
        var soon = await HeldAsync(second, 10, after: 1);
        Assert.Equal(FurnaceError.TooSoon, soon.Error);
        Assert.Equal(0, await OwnedAsync(FireTemperRules.Cinder));
        // The wait it was given is enough, on any field (each realm has its own).
        Assert.Equal(FurnaceError.None, (await HeldAsync(second, 10, after: soon.RetryAfterSeconds!.Value)).Error);

        // An end takes what it can believe, and no more than the next stretch.
        var end = await HeldAsync(second, 40, finish: true, after: 3600);
        Assert.Equal((20, 20), (end.Answer!.Wave, end.Answer.Checkpoint));
    }

    [Fact]
    public async Task OnlyWavesFoughtInTheRunPay_FromACheckpointReached()
    {
        await RealmAsync();
        Assert.Equal(FurnaceError.NotReached, (await AskAsync(from: 10)).Error);
        await TakenAsync(await BeginAsync(), 10);
        int had = await OwnedAsync(FireTemperRules.Cinder);

        Assert.Equal(FurnaceError.NotReached, (await AskAsync(from: 20)).Error);
        Assert.Equal(FurnaceError.NotReached, (await AskAsync(from: 5)).Error);
        Assert.Equal(FurnaceError.NotReached, (await AskAsync(from: -10)).Error);
        var left = await TakenAsync(await BeginAsync(from: 10), 10, finish: true, from: 10);
        Assert.Equal((false, 0L, 0), (left.Paid, left.Experience, left.Materials.Count));
        Assert.Equal(had, await OwnedAsync(FireTemperRules.Cinder));
        Assert.Equal(2, left.PaidRunsLeft);                                         // nothing paid, none used

        var on = await TakenAsync(await BeginAsync(from: 10), 12, finish: true, from: 10);
        Assert.Equal(21 + 22, on.Materials.Single().Quantity);
    }

    [Fact]
    public async Task TheDaysFirstThreeRunsPay_AndLaterOnesStillCount()
    {
        await RealmAsync();
        for (int i = 1; i <= 3; i++)
            Assert.Equal((true, 3 - i), (await TakenAsync(await BeginAsync(), 2, finish: true)) is var paid ? (paid.Paid, paid.PaidRunsLeft) : default);
        int had = await OwnedAsync(FireTemperRules.Cinder);

        Assert.False((await AskAsync()).Answer!.Pays);
        var fourth = await TakenAsync(await BeginAsync(), 10);
        Assert.Equal((false, 0L, true, 10), (fourth.Paid, fourth.Experience, fourth.IsBest, fourth.Checkpoint));
        Assert.Equal(had, await OwnedAsync(FireTemperRules.Cinder));

        _now = _now.Date.AddDays(1).AddHours(1);
        Assert.True((await AskAsync()).Answer!.Pays);
    }

    [Fact]
    public async Task ARunEnds_WhenAnotherBegins_WhenLeftAlone_AndAtRecall()
    {
        await RealmAsync();
        var first = await BeginAsync();
        var second = await BeginAsync();
        Assert.Equal(FurnaceError.NoSuchRun, (await HeldAsync(first, 10)).Error);   // it held nothing, so it is not kept
        Assert.Equal(FurnaceError.Over, (await HeldAsync(second, 10, after: 91 * 60)).Error);
        Assert.Equal(0, await _db.FurnaceRuns.CountAsync(r => r.EndedAt == null));

        var third = await BeginAsync();
        Assert.True((await Parties(_db).RecallAsync(_realm, TestIds.Player, _company, new(Contract))).Outcome.Succeeded);
        Assert.Equal(FurnaceError.Over, (await HeldAsync(third, 10)).Error);
        Assert.Equal(0, await OwnedAsync(FireTemperRules.Cinder));
    }

    [Fact]
    public async Task ARunHasAnEnd_PayStopsFirst_AndThenNothingIsCounted()
    {
        await RealmAsync();
        _db.FurnaceBests.Add(new FurnaceBest { GameInstanceId = _realm, UserId = TestIds.Player, SeasonNumber = 1, Deepest = 190, Checkpoint = 190 });
        await _db.SaveChangesAsync();

        var past = await TakenAsync(await BeginAsync(100), 110, from: 100);
        Assert.Equal((110, false, 0L, 0, 3), (past.Wave, past.Paid, past.Experience, past.Materials.Count, past.PaidRunsLeft));

        var run = await BeginAsync(190);
        Assert.Equal(200, (await TakenAsync(run, 200, from: 190)).Wave);
        Assert.Equal(FurnaceError.NotBelieved, (await HeldAsync(run, 210, from: 190)).Error);
        Assert.Equal((200, 200), ((await TakenAsync(run, 230, finish: true, from: 190)).Wave, (await _db.FurnaceBests.AsNoTracking().SingleAsync()).Deepest));
    }

    private FurnaceController Asked(string by = TestIds.Player, string where = "Production") =>
        new(Furnace(_db), new RealmMembershipService(_db), new RealmMembershipTests.Env(where), _settings) { ControllerContext = RealmMembershipTests.As(by) };

    [Fact]
    public async Task WhileItIsShut_EveryRequestIsNotFound()
    {
        await RealmAsync();
        _settings = new(false);
        var shut = Asked(where: "Development");
        Assert.IsType<NotFoundResult>((await shut.State(_realm)).Result);
        Assert.IsType<NotFoundResult>((await shut.Begin(_realm, new(_company, Contract, 0))).Result);
        Assert.IsType<NotFoundResult>((await shut.Checkpoint(_realm, Guid.NewGuid(), new(10, 90, Contract))).Result);
        Assert.IsType<NotFoundResult>((await shut.Finish(_realm, Guid.NewGuid(), new(10, 90, Contract))).Result);
        Assert.IsType<NotFoundResult>((await shut.Raise(_realm, null!)).Result);
        Assert.IsType<NotFoundResult>((await shut.DebugBest(_realm, new(20))).Result);
        Assert.Equal(0, await _db.FurnaceRuns.CountAsync());
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public async Task ItsBoardIsFound_OnlyOnceItIsOpen(bool open)
    {
        var controller = new LeaderboardController(new LeaderboardService(_db, _content, NullLogger<LeaderboardService>.Instance),
            new RealmMembershipTests.Env("Production"), new FurnaceSettings(open)) { ControllerContext = RealmMembershipTests.As(TestIds.Player) };
        Assert.Equal(open, (await controller.AshLine()).Result is OkObjectResult);
    }

    [Fact]
    public async Task OnlyAMemberIsAnswered_AndTheBestIsSetOnlyInDevelopment()
    {
        await RealmAsync();
        Assert.IsType<ForbidResult>((await Asked(by: "a-stranger").State(_realm)).Result);
        Assert.IsType<OkObjectResult>((await Asked().State(_realm)).Result);
        Assert.IsType<NotFoundResult>((await Asked().DebugBest(_realm, new(20))).Result);
        Assert.Equal(0, await _db.FurnaceBests.CountAsync());
        Assert.IsType<OkObjectResult>((await Asked(where: "Development").DebugBest(_realm, new(20))).Result);
    }

    [Fact]
    public async Task RunsThatHeldNothing_AreNotKept()
    {
        await RealmAsync();
        for (int i = 0; i < 5; i++) await BeginAsync();
        await TakenAsync(await BeginAsync(), 0, finish: true);
        await BeginAsync();
        Assert.Equal(1, await _db.FurnaceRuns.CountAsync());
    }

    [Fact]
    public async Task AnothersRunIsNoneOfYours()
    {
        await RealmAsync();
        var run = await BeginAsync();
        var theirs = await Furnace(_db).HeldAsync(_realm, TestIds.Rival, run, new(10, 9999, Contract), finish: false);
        Assert.Equal(FurnaceError.NoSuchRun, theirs.Error);
    }

    // The best and the board -------------------------------------------

    [Fact]
    public async Task HoldingWaveFifty_IsWrittenOnce()
    {
        await RealmAsync();
        await Furnace(_db).DebugSetAsync(_realm, TestIds.Player, 40);
        Assert.Null((await Furnace(_db).StateAsync(_realm, TestIds.Player))!.SecondLookAt);
        await TakenAsync(await BeginAsync(from: 40), 50, from: 40);
        var held = (await Furnace(_db).StateAsync(_realm, TestIds.Player))!;
        Assert.Equal((50, 50, _now), (held.Deepest, held.Checkpoint, held.SecondLookAt));
        var when = _now;
        await TakenAsync(await BeginAsync(from: 50), 60, from: 50);
        Assert.Equal(when, (await Furnace(_db).StateAsync(_realm, TestIds.Player))!.SecondLookAt);
    }

    [Fact]
    public async Task TheAshLine_ShowsThisSeasons_AndEverySeasonsWithADeletedRealms()
    {
        await RealmAsync();
        _db.Users.Add(new ApplicationUser { Id = TestIds.Rival, UserName = TestIds.Rival, DisplayName = "Odo" });
        FurnaceBest Best(string user, int season, int deepest, Guid? realm) => new()
            { GameInstanceId = realm, RealmName = "Old Vale", UserId = user, SeasonNumber = season, Deepest = deepest, DeepestAt = _now };
        _db.FurnaceBests.AddRange(Best(TestIds.Player, 1, 20, _realm), Best(TestIds.Rival, 1, 12, _realm), Best(TestIds.Rival, 0, 31, _realm), Best(TestIds.Player, 3, 24, null));
        await _db.SaveChangesAsync();
        var boards = new LeaderboardService(_db, _content, NullLogger<LeaderboardService>.Instance);

        var season = await boards.AshLineAsync(TestIds.Player);
        Assert.Equal(new[] { ("Mara", 20.0), ("Odo", 12.0) }, season.Rows.Select(r => (r.Name, r.Value)));
        var ever = await boards.AshLineAsync(TestIds.Player, allTime: true);
        Assert.Equal(new[] { ("Odo", 31.0), ("Mara", 24.0) }, ever.Rows.Select(r => (r.Name, r.Value)));
        Assert.Equal("Old Vale", ever.Me!.RealmName);
    }

    // The Workshop -----------------------------------------------------

    [Fact]
    public async Task ARankIsBoughtByName_ForCinders_AndLastSeasonsCountForNothing()
    {
        await RealmAsync();
        await Wallet(_db).GrantAsync(_realm, TestIds.Player, new[] { new MaterialGrant { MaterialName = FireTemperRules.Cinder, Quantity = 1000 } }, "test");
        Task<FurnaceOutcome<FurnaceDto>> Raise(int rank) => Furnace(_db).RaiseAsync(_realm, TestIds.Player, new(FurnacePiece.Archer, rank, Contract));

        Assert.Equal(1, Assert.Single((await Raise(1)).Answer!.Ranks).Rank);
        Assert.Equal(FurnaceError.Refused, (await Raise(1)).Error);                 // pressed twice, bought once
        Assert.Equal(700, await OwnedAsync(FireTemperRules.Cinder));
        Assert.Equal(FurnaceError.Refused, (await Raise(3)).Error);
        Assert.Equal(FurnaceError.None, (await Raise(2)).Error);
        Assert.Equal(FurnaceError.NotEnough, (await Raise(3)).Error);

        (await _db.WorkshopRanks.SingleAsync()).SeasonNumber = 0;
        await _db.SaveChangesAsync();
        await Wallet(_db).GrantAsync(_realm, TestIds.Player, new[] { new MaterialGrant { MaterialName = FireTemperRules.Cinder, Quantity = 300 } }, "test");
        Assert.Empty((await Furnace(_db).StateAsync(_realm, TestIds.Player))!.Ranks);
        Assert.Equal(1, Assert.Single((await Raise(1)).Answer!.Ranks).Rank);
    }

    // The season's end, and leaving ------------------------------------

    [Fact]
    public async Task TheSeasonsEnd_TakesRunsRanksAndCinders_AndLeavesTheBest()
    {
        await RealmAsync();
        await TakenAsync(await BeginAsync(), 10);
        _db.WorkshopRanks.Add(new WorkshopRank { GameInstanceId = _realm, UserId = TestIds.Player, Piece = FurnacePiece.Mage, Rank = 2, SeasonNumber = 1 });
        await Wallet(_db).GrantAsync(_realm, TestIds.Player, new[] { new MaterialGrant { MaterialName = FireTemperRules.LivingEmber, Quantity = 4 } }, "test");

        FurnaceService.ResetRealm(_db, _realm);
        (await _db.GameInstances.SingleAsync()).SeasonNumber = 2;
        await _db.SaveChangesAsync();
        Assert.Empty(_db.FurnaceRuns);
        Assert.Empty(_db.WorkshopRanks);
        Assert.Equal((0, 4), (await OwnedAsync(FireTemperRules.Cinder), await OwnedAsync(FireTemperRules.LivingEmber)));
        Assert.Equal(10, (await _db.FurnaceBests.SingleAsync()).Deepest);
        Assert.Equal((0, 0), (await Furnace(_db).StateAsync(_realm, TestIds.Player)) is { } state ? (state.Deepest, state.Checkpoint) : default);
        Assert.Equal(FurnaceError.NotReached, (await AskAsync(from: 10)).Error);
    }

    [Fact]
    public async Task LeavingTheRealm_TakesThisSeasonsBestAndNoOther()
    {
        await RealmAsync();
        await TakenAsync(await BeginAsync(), 10);
        _db.FurnaceBests.Add(new FurnaceBest { GameInstanceId = _realm, UserId = TestIds.Player, SeasonNumber = 0, Deepest = 30 });
        await _db.SaveChangesAsync();
        await FurnaceService.LeaveAsync(_db, _realm, TestIds.Player);
        await _db.SaveChangesAsync();
        Assert.Empty(_db.FurnaceRuns);
        Assert.Equal(30, (await _db.FurnaceBests.SingleAsync()).Deepest);
    }

    [Fact]
    public async Task LeavingAndJoiningAgain_StartsOver_ButTheSeasonsFirstUniqueWasHad()
    {
        await RealmAsync();
        var had = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        _db.FurnaceBests.Add(new FurnaceBest { GameInstanceId = _realm, UserId = TestIds.Player, SeasonNumber = 1, Deepest = 60, Checkpoint = 60, DeepestAt = had, SecondLookAt = had, FirstUniqueAt = had });
        await _db.SaveChangesAsync();
        await FurnaceService.LeaveAsync(_db, _realm, TestIds.Player);
        await _db.SaveChangesAsync();
        var kept = await _db.FurnaceBests.SingleAsync();
        Assert.Equal(had, kept.FirstUniqueAt);
        Assert.Equal((0, 0), (kept.Deepest, kept.Checkpoint));
        Assert.Null(kept.DeepestAt);
        Assert.Null(kept.SecondLookAt);
    }

    // Two at once, on the real database --------------------------------

    [PostgresFact]
    public async Task TwoCheckpointsAtOnce_PayOnce_AndGiveTheSameAnswer()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        await using (var seed = scratch.Context()) await RealmAsync(into: seed);
        Guid run;
        await using (var db = scratch.Context()) run = (await Furnace(db).BeginAsync(_realm, TestIds.Player, new(_company, Contract))).Answer!.RunId;
        _now = _now.AddMinutes(5);

        var answers = await AtOnceAsync(scratch, 4, db => Furnace(db).HeldAsync(_realm, TestIds.Player, run, new(10, Foes(1, 10), Contract), finish: false));
        Assert.All(answers, a => Assert.Equal((FurnaceError.None, answers[0].Answer!.Experience), (a.Error, a.Answer!.Experience)));
        await using var check = scratch.Context();
        Assert.Equal(155, (await check.PlayerMaterials.SingleAsync(m => m.MaterialName == FireTemperRules.Cinder)).Quantity);
        Assert.Equal(answers[0].Answer!.Experience, (await check.PlayerGold.SingleAsync()).ExperienceEarned);
    }

    [PostgresFact]
    public async Task TheMapAndTheHallReadAtOnce_BringOneLetterAndOneWayIn()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        await using (var seed = scratch.Context()) await SealedAsync(20, into: seed);
        await AtOnceAsync(scratch, 4, async db => { await Furnace(db).CallAsync(_realm, TestIds.Player); return true; });
        await using var check = scratch.Context();
        Assert.Equal((1, 1, 1), (await check.Letters.CountAsync(), await check.PlayerOtherWorlds.CountAsync(), await check.WarLog.CountAsync()));
    }

    [PostgresFact]
    public async Task TwoBeginsAtOnce_LeaveOneOpen_AndTwoRaisesBuyOneRank()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        await using (var seed = scratch.Context())
        {
            await RealmAsync(into: seed);
            await Wallet(seed).GrantAsync(_realm, TestIds.Player, new[] { new MaterialGrant { MaterialName = FireTemperRules.Cinder, Quantity = 5000 } }, "test");
        }

        var begun = await AtOnceAsync(scratch, 4, db => Furnace(db).BeginAsync(_realm, TestIds.Player, new(_company, Contract)));
        Assert.All(begun, b => Assert.Equal(FurnaceError.None, b.Error));
        var raised = await AtOnceAsync(scratch, 4, db => Furnace(db).RaiseAsync(_realm, TestIds.Player, new(FurnacePiece.GreatWard, 1, Contract)));
        Assert.Equal(1, raised.Count(r => r.Error == FurnaceError.None));

        await using var check = scratch.Context();
        Assert.Equal((1, 1), (await check.FurnaceRuns.CountAsync(), await check.FurnaceRuns.CountAsync(r => r.EndedAt == null)));
        Assert.Equal(5000 - 450, (await check.PlayerMaterials.SingleAsync()).Quantity);
        // The realm deleted: its runs and ranks go, the best stays.
        check.FurnaceBests.Add(new FurnaceBest { GameInstanceId = _realm, UserId = TestIds.Player, SeasonNumber = 1, Deepest = 12 });
        await check.SaveChangesAsync();
        await check.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM \"GameInstances\" WHERE \"Id\" = {_realm}");
        check.ChangeTracker.Clear();
        Assert.Equal((0, 0), (await check.FurnaceRuns.CountAsync(), await check.WorkshopRanks.CountAsync()));
        Assert.Null((await check.FurnaceBests.SingleAsync()).GameInstanceId);
    }

    private static async Task<T[]> AtOnceAsync<T>(ScratchPostgres scratch, int count, Func<ApplicationDbContext, Task<T>> ask) =>
        await Task.WhenAll(Enumerable.Range(0, count).Select(_ => Task.Run(async () =>
        {
            await using var db = scratch.Context();
            return await ask(db);
        })));
}
