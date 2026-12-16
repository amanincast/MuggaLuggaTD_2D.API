using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// A season closes whole or not at all, once, and nothing read before the bell is written after it
/// (season-reset.md §5, Unity repo). What a close decides is in <see cref="SeasonScoreServiceTests"/>; this is how it is done.
/// </summary>
public class SeasonCloseTests
{
    private const string Player = TestIds.Player;

    private readonly FakeHubContext _hub = new();
    private readonly FakeSessionLog _log = new();
    private readonly CoopRooms _rooms = new();

    private GoldService Gold(ApplicationDbContext db) => new(db, _log, NullLogger<GoldService>.Instance);

    private SeasonScoreService Seasons(ApplicationDbContext db) => new(
        db, Gold(db), new WorldProvisioningService(db, NullLogger<WorldProvisioningService>.Instance), _hub, _log,
        NullLogger<SeasonScoreService>.Instance,
        letters: new LetterService(db, _hub, NullLogger<LetterService>.Instance, TimeProvider.System), coop: _rooms);

    /// <summary>A realm whose bell has rung and been noticed by nobody, with something of everything the close touches.</summary>
    private async Task<Guid> OverdueAsync(ApplicationDbContext db)
    {
        var instance = await db.AddInstanceAsync();
        instance.SeasonLengthDays = 7;
        instance.SeasonStartedAt = DateTime.UtcNow.AddDays(-8);
        db.Users.Add(new ApplicationUser { Id = Player, UserName = "Player" });
        db.PlayerGold.Add(new PlayerGold { GameInstanceId = instance.Id, UserId = Player, SettledGold = 100, LastSettledAt = DateTime.UtcNow });
        db.MarketOrders.Add(new MarketOrder { GameInstanceId = instance.Id, BuyerId = Player, MaterialName = "Iron Ore", Quantity = 5, UnitPrice = 6, HeldGold = 30 });
        db.RiftContracts.Add(new RiftContract
        {
            GameInstanceId = instance.Id, RiftId = Guid.NewGuid(), RegionId = "r1", Kind = RiftContractKind.Hire, Status = RiftContractStatus.Posted,
            OwnerUserId = Player, Price = 20, Escrow = 20, PostedAt = DateTime.UtcNow,
        });
        db.PlayerParties.AddRange(
            new PlayerParty
            {
                GameInstanceId = instance.Id, UserId = Player, Name = "The Road", State = CompanyState.Travelling, CharacterIdsJson = "[\"a\"]",
                RegionId = "r1", FromSiteId = "r1:1", ToSiteId = "r1:2", DepartedAt = DateTime.UtcNow, ArrivesAt = DateTime.UtcNow.AddHours(1),
                RouteJson = "{}", AmbushAt = 0.5, SecondAmbushAt = 0.8, CaravanQuestId = Guid.NewGuid(), CaravanWagons = 2, CaravanPerfect = true,
                PurposeSiteId = "r1:2", PurposeAt = DateTime.UtcNow, PledgedIdsJson = "[\"b\"]",
            },
            new PlayerParty { GameInstanceId = instance.Id, UserId = Player, Name = "Abroad", WorldId = "earth" },
            new PlayerParty
            {
                GameInstanceId = instance.Id, UserId = Player, Name = "Ambushed", State = CompanyState.Ambushed, RegionId = "r1", ToSiteId = "r1:2",
                HaltedAt = DateTime.UtcNow, AmbushRunId = Guid.NewGuid(), AmbushRunStartedAt = DateTime.UtcNow,
            });
        await db.SaveChangesAsync();
        await db.AddWorldAsync(instance.Id, OldMap());
        await db.AddPlayerSaveAsync(instance.Id, Player, """{"Characters":[{"Id":"a","Level":3}]}""");
        return instance.Id;
    }

    private static JsonObject OldMap() => TestWorld.Blob(TestWorld.OwnedBy(Player, "r1"), TestWorld.OwnedBy(TestIds.Owner, "r2"));

    private static int? SeedOf(string map) => JsonNode.Parse(map)?["WorldSeed"]?.GetValue<int>();

    // -----------------------------------------------------------------
    // Whole, or not at all
    // -----------------------------------------------------------------

    /// <summary>Counts saves, and makes one of them fail: the server stopping there.</summary>
    private sealed class FailsAt(int save, Func<Exception>? with = null) : SaveChangesInterceptor
    {
        public int Saves { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result, CancellationToken token = default) =>
            ++Saves == save ? throw (with?.Invoke() ?? new InvalidOperationException("the server stopped")) : new(result);
    }

    [PostgresFact]
    public async Task AServerThatStops_AtAnyStep_LeavesTheOldSeasonWhole()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await OverdueAsync(seed);

        int step = 1;
        for (; ; step++)
        {
            Assert.True(step < 60, "the close never got through");
            await using var db = scratch.Context(new FailsAt(step));
            try
            {
                Assert.True(await Seasons(db).EnsureSeasonCurrentAsync(realm));
                break;
            }
            catch (InvalidOperationException) { }

            await using var check = scratch.Context();
            Assert.Equal(1, (await check.GameInstances.SingleAsync()).SeasonNumber);
            Assert.Equal(TestWorld.RegionSeed, SeedOf((await check.WorldViewGameData.SingleAsync()).GameData));
            Assert.Equal(0, (await check.PlayerGameData.SingleAsync()).Season);
            Assert.Empty(await check.SeasonResults.ToListAsync());
            Assert.Empty(await check.Letters.ToListAsync());
            Assert.Equal(100, (long)(await check.PlayerGold.SingleAsync(g => g.UserId == Player)).SettledGold);
            Assert.Equal(30, (await check.MarketOrders.SingleAsync()).HeldGold);
            Assert.Single(await check.RiftContracts.ToListAsync());
            Assert.Equal(3, await check.PlayerParties.CountAsync(p => p.State != CompanyState.Idle || p.WorldId != null));
            Assert.Empty(_hub.Sent);   // and nobody was told of a season that did not end
        }
        Assert.True(step > 5, $"only {step - 1} steps were tried");

        await using var after = scratch.Context();
        Assert.Equal(2, (await after.GameInstances.SingleAsync()).SeasonNumber);
        var map = await after.WorldViewGameData.SingleAsync();
        Assert.NotEqual(TestWorld.RegionSeed, SeedOf(map.GameData));
        Assert.Equal(2, map.Season);
        Assert.Equal(2, (await after.PlayerGameData.SingleAsync()).Season);
        // The order's gold and the contract's came home with the purse.
        Assert.Equal(150, (long)(await after.PlayerGold.SingleAsync(g => g.UserId == Player)).SettledGold);
        Assert.Contains("SeasonEnded", _hub.MethodsSentTo(realm));
        Assert.Contains("WorldViewGameDataUpdated", _hub.MethodsSentTo(realm));
        Assert.Contains(await after.Letters.ToListAsync(), l => l.UserId == Player && l.Kind == nameof(LetterKind.SeasonEnded));
        Assert.Contains(_hub.Sent, s => s.Group == Player && s.Method == "LetterAdded");
    }

    [PostgresFact]
    public async Task ACloseThatLosesARace_StartsAgain_AndClosesOnce()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await OverdueAsync(seed);

        var once = new FailsAt(4, () => new DbUpdateConcurrencyException("another request wrote it first"));
        await using (var db = scratch.Context(once)) Assert.True(await Seasons(db).EnsureSeasonCurrentAsync(realm));

        await using var check = scratch.Context();
        Assert.Equal(2, (await check.GameInstances.SingleAsync()).SeasonNumber);
        Assert.Equal(2, await check.SeasonResults.CountAsync());   // the owner and the player, once each
        Assert.Equal(150, (long)(await check.PlayerGold.SingleAsync(g => g.UserId == Player)).SettledGold);
        Assert.Single(_hub.MethodsSentTo(realm), m => m == "SeasonEnded");
    }

    [PostgresFact]
    public async Task ManyRequestsAtTheBell_CloseItOnce()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await OverdueAsync(seed);

        var closed = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            await using var db = scratch.Context();
            return await Seasons(db).EnsureSeasonCurrentAsync(realm);
        }));

        Assert.Single(closed, c => c);
        await using var check = scratch.Context();
        Assert.Equal(2, (await check.GameInstances.SingleAsync()).SeasonNumber);
    }

    [PostgresFact]
    public async Task AnotherServerClosingIt_IsWaitedFor_AndNotRepeated()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await OverdueAsync(seed);

        // The other server: its close is written and not yet committed.
        await using var other = scratch.Context();
        await using var theirs = await other.Database.BeginTransactionAsync();
        var instance = await other.GameInstances.SingleAsync();
        instance.SeasonNumber = 2;
        instance.SeasonStartedAt = DateTime.UtcNow;
        await other.SaveChangesAsync();

        await using var db = scratch.Context();
        var ours = Seasons(db).EnsureSeasonCurrentAsync(realm);
        await WaitingForALockAsync(scratch, ours);
        await theirs.CommitAsync();

        Assert.False(await ours);
        Assert.Equal(2, (await scratch.Context().GameInstances.SingleAsync()).SeasonNumber);
        Assert.Empty(_hub.Sent);
    }

    [PostgresFact]
    public async Task ATradeUnderWayAtTheBell_IsNeitherLostNorStuck()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await OverdueAsync(seed);

        // As the Bazaar does it: the trade lock, then a transaction that holds a purse.
        await BazaarService.TradeLock.WaitAsync();
        Task<bool> close;
        await using var closing = scratch.Context();
        try
        {
            await using var trade = scratch.Context();
            await using var trading = await trade.Database.BeginTransactionAsync();
            Assert.True((await Gold(trade).SpendAsync(realm, Player, 60, "a trade")).Succeeded);
            close = Seasons(closing).EnsureSeasonCurrentAsync(realm);
            await Task.Delay(300);
            Assert.False(close.IsCompleted);
            await trading.CommitAsync();
        }
        finally { BazaarService.TradeLock.Release(); }

        Assert.True(await close.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(90, (long)(await scratch.Context().PlayerGold.SingleAsync(g => g.UserId == Player)).SettledGold);
    }

    [PostgresFact]
    public async Task ASpendOutsideTheBazaar_AtTheBell_IsNotLost()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await OverdueAsync(seed);

        // A hire holds the purse and commits while the close waits for it.
        await using var hire = scratch.Context();
        await using var hiring = await hire.Database.BeginTransactionAsync();
        Assert.True((await Gold(hire).SpendAsync(realm, Player, 60, "a hire")).Succeeded);

        await using var closing = scratch.Context();
        var close = Seasons(closing).EnsureSeasonCurrentAsync(realm);
        await WaitingForALockAsync(scratch, close);
        await hiring.CommitAsync();

        Assert.True(await close.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(90, (long)(await scratch.Context().PlayerGold.SingleAsync(g => g.UserId == Player)).SettledGold);
    }

    private static async Task WaitingForALockAsync(ScratchPostgres scratch, Task waits)
    {
        await using var watch = scratch.Context();
        var since = DateTime.UtcNow;
        while (await watch.Database.SqlQuery<int>(
                   $"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'").SingleAsync() == 0)
        {
            Assert.True(DateTime.UtcNow - since < TimeSpan.FromSeconds(15), "it never waited");
            Assert.False(waits.IsCompleted, "it finished without waiting");
            await Task.Delay(50);
        }
    }

    // -----------------------------------------------------------------
    // Companies, rooms
    // -----------------------------------------------------------------

    [Fact]
    public async Task EveryCompany_ComesHome_WhereverItWas()
    {
        await using var db = TestDb.Create();
        var realm = await OverdueAsync(db);
        Assert.True(await Seasons(db).EnsureSeasonCurrentAsync(realm));

        var parties = await db.PlayerParties.AsNoTracking().ToListAsync();
        Assert.Equal(3, parties.Count);
        foreach (var party in parties)
        {
            Assert.Equal(CompanyState.Idle, party.State);
            Assert.All(new[] { party.RegionId, party.SiteId, party.WorldId, party.FromSiteId, party.ToSiteId, party.RouteJson, party.PurposeSiteId }, Assert.Null);
            Assert.All(new[] { party.DepartedAt, party.ArrivesAt, party.HaltedAt, party.AmbushRunStartedAt, party.PurposeAt }, at => Assert.Null(at));
            Assert.Null(party.AmbushAt);
            Assert.Null(party.SecondAmbushAt);
            Assert.Null(party.AmbushRunId);
            Assert.Null(party.CaravanQuestId);
            Assert.Equal(0, party.CaravanWagons);
            Assert.False(party.CaravanPerfect);
            Assert.Equal("[]", party.PledgedIdsJson);
        }
        Assert.Equal("[\"a\"]", parties.Single(p => p.Name == "The Road").CharacterIdsJson);
    }

    [Fact]
    public async Task TheRealmsCoopRooms_Close_AndAnotherRealmsStay()
    {
        await using var db = TestDb.Create();
        var realm = await OverdueAsync(db);
        var fighting = new CoopRoom(realm, new CoopSeat(Player, "Player"), new CoopSeat(TestIds.Owner, "Owner"))
            { State = CoopRoomState.Fighting, FightId = Guid.NewGuid() };
        var elsewhere = new CoopRoom(Guid.NewGuid(), new CoopSeat("x", "X"), new CoopSeat("y", "Y"));
        Assert.True(_rooms.TryAdd(fighting));
        Assert.True(_rooms.TryAdd(elsewhere));

        await Seasons(db).EnsureSeasonCurrentAsync(realm);

        Assert.Same(elsewhere, Assert.Single(_rooms.All));
        Assert.Equal(CoopRoomState.Closed, fighting.State);
        Assert.Equal(2, _hub.Sent.Count(s => s.Method == "CoopEnded" && ((CoopEndedNotification)s.Args[0]!).Outcome == "seasonEnded"));
    }

    // -----------------------------------------------------------------
    // Nothing read before the bell is written after it
    // -----------------------------------------------------------------

    [Fact]
    public async Task ASaveReadBeforeTheBell_CannotBeWrittenAfterIt()
    {
        string store = $"close-{Guid.NewGuid()}";
        await using var db = TestDb.Create(store);
        var realm = await OverdueAsync(db);

        await using var late = TestDb.Create(store);
        var save = await late.PlayerGameData.SingleAsync();
        await using (var closing = TestDb.Create(store)) await Seasons(closing).EnsureSeasonCurrentAsync(realm);

        save.GameData = """{"Characters":[{"Id":"a","Level":25}]}""";
        var refused = await Assert.ThrowsAsync<SeasonTurnedException>(() => late.SaveChangesAsync());
        Assert.Equal(realm, refused.GameInstanceId);
        // The usual retry would reload the row and write the old heroes onto it.
        await Assert.ThrowsAsync<SeasonTurnedException>(() => Concurrency.RetryAsync(late, async () => { await late.SaveChangesAsync(); return 0; }));
        Assert.DoesNotContain("25", (await TestDb.Create(store).PlayerGameData.SingleAsync()).GameData);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // the claim that works on its own copy and reads the row again to write it: only the seed still tells
    public async Task AMapReadBeforeTheBell_CannotBeWrittenAfterIt(bool readsTheRowAgain)
    {
        string store = $"close-{Guid.NewGuid()}";
        await using var db = TestDb.Create(store);
        var realm = await OverdueAsync(db);

        await using var late = TestDb.Create(store);
        var row = readsTheRowAgain ? null : await late.WorldViewGameData.SingleAsync();
        var old = OldMap();
        await using (var closing = TestDb.Create(store)) await Seasons(closing).EnsureSeasonCurrentAsync(realm);

        row ??= await late.WorldViewGameData.SingleAsync();
        old["Regions"]!.AsArray()[0]!["OwnerUserId"] = TestIds.Rival;   // what the claim changed
        row.GameData = old.ToJsonString();
        await Assert.ThrowsAsync<SeasonTurnedException>(() => late.SaveChangesAsync());
        Assert.NotEqual(TestWorld.RegionSeed, SeedOf((await TestDb.Create(store).WorldViewGameData.SingleAsync()).GameData));
    }

    [PostgresFact]
    public async Task OnPostgres_TheMapAndTheSave_AreRefusedToo()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await OverdueAsync(seed);

        await using var mapWriter = scratch.Context();
        var map = await mapWriter.WorldViewGameData.SingleAsync();
        await using var saveWriter = scratch.Context();
        var save = await saveWriter.PlayerGameData.SingleAsync();
        await using (var closing = scratch.Context()) Assert.True(await Seasons(closing).EnsureSeasonCurrentAsync(realm));

        map.UpdatedAt = DateTime.UtcNow;
        await Assert.ThrowsAsync<SeasonTurnedException>(() => mapWriter.SaveChangesAsync());
        save.UpdatedAt = DateTime.UtcNow;
        await Assert.ThrowsAsync<SeasonTurnedException>(() => Concurrency.TransactionAsync(saveWriter, () => saveWriter.SaveChangesAsync()));

        // jsonb puts its keys in an order of its own: the seed is found wherever it is.
        await using var again = scratch.Context();
        (await again.WorldViewGameData.SingleAsync()).GameData = OldMap().ToJsonString();
        await Assert.ThrowsAsync<SeasonTurnedException>(() => again.SaveChangesAsync());
    }

    [Fact]
    public async Task TheSameSeasonsMap_AndOneInANewerFormat_AreWritten()
    {
        await using var db = TestDb.Create();
        var realm = await OverdueAsync(db);
        var row = await db.WorldViewGameData.SingleAsync();

        var changed = OldMap();
        changed["Regions"]!.AsArray()[0]!["OwnerUserId"] = TestIds.Rival;
        row.GameData = changed.ToJsonString();
        await db.SaveChangesAsync();

        row.GameData = """{"FormatVersion":1,"WorldSeed":7}""";
        await Assert.ThrowsAsync<SeasonTurnedException>(() => db.SaveChangesAsync());
        row.GameData = $$"""{"WorldSeed":7,"Regions":[{"WorldSeed":1}],"FormatVersion":{{WorldRegionBlob.CurrentFormatVersion + 1}}}""";
        await db.SaveChangesAsync();
        Assert.Equal(realm, row.GameInstanceId);
    }

    [Fact]
    public async Task ASaveWhosePlayerLeft_IsAnOrdinaryLostRace()
    {
        string store = $"close-{Guid.NewGuid()}";
        await using var db = TestDb.Create(store);
        await OverdueAsync(db);
        await using var late = TestDb.Create(store);
        var save = await late.PlayerGameData.SingleAsync();
        db.PlayerGameData.Remove(await db.PlayerGameData.SingleAsync());
        await db.SaveChangesAsync();

        save.UpdatedAt = DateTime.UtcNow;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => late.SaveChangesAsync());
    }

    // -----------------------------------------------------------------
    // The bell at the door
    // -----------------------------------------------------------------

    private async Task<(IActionResult? Refused, bool Ran)> AskAsync(ApplicationDbContext db, Guid realm, string method, string? season,
        string action = "Claim", object? controller = null)
    {
        var services = new ServiceCollection().AddSingleton(db).AddSingleton(Seasons(db)).BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Method = method;
        if (season != null) http.Request.Headers[SeasonBellFilter.Header] = season;
        var route = new RouteData(new RouteValueDictionary { ["gameInstanceId"] = realm.ToString() });
        var context = new ActionContext(http, route, new ActionDescriptor { RouteValues = { ["action"] = action } });
        var executing = new ActionExecutingContext(context, new List<IFilterMetadata>(), new Dictionary<string, object?>(), controller ?? new object());
        bool ran = false;
        await new SeasonBellFilter().OnActionExecutionAsync(executing, () =>
        {
            ran = true;
            return Task.FromResult(new ActionExecutedContext(context, new List<IFilterMetadata>(), controller ?? new object()));
        });
        return (executing.Result, ran);
    }

    [Theory]
    [InlineData("1", false)]    // the season that just ended
    [InlineData("2", true)]
    [InlineData(null, true)]    // a build from before the header
    [InlineData("?", true)]
    public async Task AClaimAfterTheBell_ClosesTheSeason_AndOneFromTheOldSeason_IsToldSo(string? season, bool runs)
    {
        await using var db = TestDb.Create();
        var realm = await OverdueAsync(db);

        var (refused, ran) = await AskAsync(db, realm, "POST", season);

        Assert.Equal(2, (await db.GameInstances.AsNoTracking().SingleAsync()).SeasonNumber);
        Assert.Equal(runs, ran);
        if (runs) return;
        var answer = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(Assert.IsType<ConflictObjectResult>(refused).Value))!;
        Assert.Equal(SeasonBellFilter.Code, answer["code"]!.GetValue<string>());
        Assert.Equal(2, answer["season"]!.GetValue<int>());
    }

    [Fact]
    public async Task Reading_IsNeverRefused_AndOnlyTheRosterRingsTheBell()
    {
        await using var db = TestDb.Create();
        var realm = await OverdueAsync(db);

        Assert.True((await AskAsync(db, realm, "GET", "1")).Ran);
        Assert.Equal(1, (await db.GameInstances.AsNoTracking().SingleAsync()).SeasonNumber);

        var players = new Controllers.PlayerGameDataController(db, null!, null!, _log, null!);
        Assert.True((await AskAsync(db, realm, "GET", "1", nameof(players.GetMyPlayerData), players)).Ran);
        Assert.Equal(2, (await db.GameInstances.AsNoTracking().SingleAsync()).SeasonNumber);
    }

    [Fact]
    public async Task ARealmThatIsNot_AndARequestOutsideOne_PassThrough()
    {
        await using var db = TestDb.Create();
        Assert.True((await AskAsync(db, Guid.NewGuid(), "POST", "1")).Ran);
    }

    [Fact]
    public void ALostWrite_IsAnsweredAsANewSeason_AndOtherFaultsAreLeftAlone()
    {
        var context = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor());
        var turned = new ExceptionContext(context, new List<IFilterMetadata>()) { Exception = new SeasonTurnedException(Guid.NewGuid()) };
        new SeasonBellFilter().OnException(turned);
        Assert.True(turned.ExceptionHandled);
        Assert.IsType<ConflictObjectResult>(turned.Result);

        var other = new ExceptionContext(context, new List<IFilterMetadata>()) { Exception = new InvalidOperationException() };
        new SeasonBellFilter().OnException(other);
        Assert.False(other.ExceptionHandled);
    }
}
