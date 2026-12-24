using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;
using Npgsql;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// Hardening 3 and 4: two writes to one purse cannot lose either, two spends cannot both pass against
/// one balance, and a trade that fails part-way leaves nothing behind.
///
/// <para>The races use two contexts on one in-memory store, which is two requests: one reads, the
/// other writes, then the first writes on what it read. The rollback needs a real transaction, so it
/// runs against a throwaway Postgres database and is skipped when none is reachable.</para>
/// </summary>
public class ConcurrencyTests
{
    private static readonly Guid Realm = Guid.NewGuid();
    private const string User = TestIds.Player;

    private static GoldService Gold(ApplicationDbContext db) => new(db, new FakeSessionLog(), NullLogger<GoldService>.Instance);
    private static MaterialWalletService Wallet(ApplicationDbContext db) => new(db, new FakeSessionLog(), NullLogger<MaterialWalletService>.Instance);

    private static async Task<string> PurseOfAsync(long gold)
    {
        string store = $"race-{Guid.NewGuid()}";
        await using var db = TestDb.Create(store);
        db.PlayerGold.Add(new PlayerGold { GameInstanceId = Realm, UserId = User, SettledGold = gold, LastSettledAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return store;
    }

    [Fact]
    public async Task TwoSpends_FromOneRead_CannotBothPass()
    {
        string store = await PurseOfAsync(100);
        await using var first = TestDb.Create(store);
        await using var second = TestDb.Create(store);

        // The second request has read the purse (100) before the first one spends.
        await second.PlayerGold.SingleAsync();

        Assert.True((await Gold(first).SpendAsync(Realm, User, 80, "first")).Succeeded);
        var late = await Gold(second).SpendAsync(Realm, User, 80, "second");

        Assert.Equal(GoldError.InsufficientGold, late.Error);
        await using var check = TestDb.Create(store);
        Assert.Equal(20, (long)(await check.PlayerGold.SingleAsync()).SettledGold);
    }

    [Fact]
    public async Task AGrantAndASpend_Racing_BothLand()
    {
        string store = await PurseOfAsync(100);
        await using var first = TestDb.Create(store);
        await using var second = TestDb.Create(store);
        await second.PlayerGold.SingleAsync();

        await Gold(first).GrantAsync(Realm, User, 50, "a clear");
        Assert.True((await Gold(second).SpendAsync(Realm, User, 30, "a hire")).Succeeded);

        await using var check = TestDb.Create(store);
        Assert.Equal(120, (long)(await check.PlayerGold.SingleAsync()).SettledGold);
    }

    [Fact]
    public async Task TwoMaterialWrites_Racing_BothLand()
    {
        string store = $"race-{Guid.NewGuid()}";
        await using (var seed = TestDb.Create(store))
        {
            seed.PlayerMaterials.Add(new PlayerMaterial { GameInstanceId = Realm, UserId = User, MaterialName = "Iron Ore", Quantity = 10 });
            await seed.SaveChangesAsync();
        }

        await using var first = TestDb.Create(store);
        await using var second = TestDb.Create(store);
        await second.PlayerMaterials.SingleAsync();

        await Wallet(first).GrantAsync(Realm, User, new[] { new MaterialGrant { MaterialName = "Iron Ore", Quantity = 5 } }, "a clear");
        Assert.True((await Wallet(second).SpendAsync(Realm, User,
            new[] { new MaterialGrant { MaterialName = "Iron Ore", Quantity = 12 } }, "a fortify")).Succeeded);

        await using var check = TestDb.Create(store);
        Assert.Equal(3, (await check.PlayerMaterials.SingleAsync()).Quantity);
    }

    [Fact]
    public async Task AWrite_RaisesTheRevision()
    {
        string store = await PurseOfAsync(10);
        await using var db = TestDb.Create(store);
        await Gold(db).GrantAsync(Realm, User, 5, "a clear");
        await Gold(db).GrantAsync(Realm, User, 5, "a clear");

        Assert.Equal(2, (await db.PlayerGold.SingleAsync()).Revision);
    }

    // -----------------------------------------------------------------
    // Hardening 3, on a real database
    // -----------------------------------------------------------------

    [PostgresFact]
    public async Task ATradeThatFailsAfterTheSpend_LeavesTheGoldWhereItWas()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        await using (var seed = scratch.Context())
        {
            var realm = await seed.AddInstanceAsync();
            seed.PlayerGold.Add(new PlayerGold { GameInstanceId = realm.Id, UserId = User, SettledGold = 100, LastSettledAt = DateTime.UtcNow });
            seed.Users.Add(new ApplicationUser { Id = User, UserName = "Player" });
            await seed.SaveChangesAsync();
        }

        await using (var db = scratch.Context())
        {
            var realmId = (await db.GameInstances.SingleAsync()).Id;
            await Assert.ThrowsAsync<InvalidOperationException>(() => Concurrency.TransactionAsync(db, async () =>
            {
                Assert.True((await Gold(db).SpendAsync(realmId, User, 60, "a trade")).Succeeded);
                throw new InvalidOperationException("the goods could not be moved");
#pragma warning disable CS0162
                return 0;
#pragma warning restore CS0162
            }));
        }

        await using var check = scratch.Context();
        Assert.Equal(100, (long)(await check.PlayerGold.SingleAsync()).SettledGold);
    }

    [PostgresFact]
    public async Task TwoSpends_OnPostgres_CannotBothPass()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realmId;
        await using (var seed = scratch.Context())
        {
            realmId = (await seed.AddInstanceAsync()).Id;
            seed.PlayerGold.Add(new PlayerGold { GameInstanceId = realmId, UserId = User, SettledGold = 100, LastSettledAt = DateTime.UtcNow });
            await seed.SaveChangesAsync();
        }

        await using var first = scratch.Context();
        await using var second = scratch.Context();
        await second.PlayerGold.SingleAsync();

        Assert.True((await Gold(first).SpendAsync(realmId, User, 80, "first")).Succeeded);
        Assert.Equal(GoldError.InsufficientGold, (await Gold(second).SpendAsync(realmId, User, 80, "second")).Error);

        await using var check = scratch.Context();
        Assert.Equal(20, (long)(await check.PlayerGold.SingleAsync()).SettledGold);
    }

    [PostgresFact]
    public async Task AnUnlockThatLosesTheRace_InsideATransaction_KeepsTheRestOfIt()
    {
        // The Envoy's hand-in pays, then unlocks, in one transaction. If another unlock commits the same row while this
        // one waits on it, the unique violation must not abort the hand-in: on Postgres its COMMIT would then roll the
        // chest and gold back while the request reported success (epic review, 2026-12-10). EF Core's own savepoint
        // around SaveChanges confines it; this pins that on a real database.
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realmId;
        await using (var seed = scratch.Context())
        {
            realmId = (await seed.AddInstanceAsync()).Id;
            seed.Users.Add(new ApplicationUser { Id = User, UserName = "Player" });
            seed.PlayerGold.Add(new PlayerGold { GameInstanceId = realmId, UserId = User, SettledGold = 100, LastSettledAt = DateTime.UtcNow });
            await seed.SaveChangesAsync();
        }

        // The other unlock has written its row and not yet committed.
        await using var other = scratch.Context();
        await using var otherTransaction = await other.Database.BeginTransactionAsync();
        other.PlayerOtherWorlds.Add(new PlayerOtherWorld { GameInstanceId = realmId, UserId = User, World = OtherWorldRules.Key(OtherWorld.Earth) });
        await other.SaveChangesAsync();

        await using var handIn = scratch.Context();
        var paying = Concurrency.TransactionAsync(handIn, async () =>
        {
            await Gold(handIn).GrantAsync(realmId, User, 50, "the Envoy's gold");
            // Sees no row yet (not committed), inserts, and waits on the other's key until it commits.
            bool opened = await new OtherWorldService(handIn, new FakeSessionLog()).UnlockAsync(realmId, User, OtherWorld.Earth, "test");
            await Gold(handIn).GrantAsync(realmId, User, 5, "after the unlock");
            return opened;
        });
        // Commit the other only once the hand-in's insert is waiting on its row, so the race is the one we mean.
        await scratch.WaitsForALockAsync(paying);
        await otherTransaction.CommitAsync();

        Assert.False(await paying);   // the other unlock opened it
        await using var check = scratch.Context();
        Assert.Equal(155, (long)(await check.PlayerGold.SingleAsync()).SettledGold);
        Assert.Single(await check.PlayerOtherWorlds.ToListAsync());
    }

    [PostgresFact]
    public async Task TwoBeginsAtOnce_ByOnePlayer_RunOneAfterTheOther_WhileAnotherPlayersDoNotWait()
    {
        // Begins sent at once each missed the other's open run and opened one apiece (epic review, 2026-12-10).
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realmId;
        await using (var seed = scratch.Context()) realmId = (await seed.AddInstanceAsync()).Id;
        WorldPveService PveOn(ApplicationDbContext db) =>
            new(db, new FakeGameContent(), Wallet(db), Gold(db), null!, NullLogger<WorldPveService>.Instance,
                new ItemLedgerService(db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance));

        await using var first = scratch.Context();
        await using var second = scratch.Context();
        await using var rival = scratch.Context();
        var firstHolds = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var order = new System.Collections.Concurrent.ConcurrentQueue<string>();

        var firstBegin = PveOn(first).OneBeginAtATimeAsync(realmId, User, async () =>
        {
            order.Enqueue("first in");
            firstHolds.SetResult();
            await release.Task;
            order.Enqueue("first out");
            return 1;
        });
        await firstHolds.Task;
        var secondBegin = PveOn(second).OneBeginAtATimeAsync(realmId, User, async () => { order.Enqueue("second in"); await Task.Yield(); return 2; });
        // Another player's begin does not wait on this one's.
        Assert.Equal(3, await PveOn(rival).OneBeginAtATimeAsync(realmId, TestIds.Rival, () => Task.FromResult(3)));

        await Task.Delay(300);
        Assert.DoesNotContain("second in", order);   // still waiting on the first
        release.SetResult();
        await Task.WhenAll(firstBegin, secondBegin);
        Assert.Equal(new[] { "first in", "first out", "second in" }, order.ToArray());
    }

    [PostgresFact]
    public async Task SovereignReports_SentAtOnce_LoseNoDamage_AndFellItOnce()
    {
        // Four players report together, again and again: the realm's pool takes every one, and only one is its fall.
        const int players = 4;
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realmId;
        var runs = new Dictionary<string, Guid>();
        await using (var seed = scratch.Context())
        {
            realmId = (await seed.AddInstanceAsync()).Id;
            var waking = new RiftbornWaking { GameInstanceId = realmId, SeasonNumber = 1, Number = 1, PlayersCounted = 1, Pool = 4000, Left = 4000, WokeAt = DateTime.UtcNow };
            seed.RiftbornWakings.Add(waking);
            for (int i = 0; i < players; i++)
            {
                string user = $"player-{i}";
                seed.Users.Add(new ApplicationUser { Id = user, UserName = user });
                seed.PlayerParties.Add(new PlayerParty { GameInstanceId = realmId, UserId = user, Name = "Vanguard" });
                await seed.AddPlayerSaveAsync(realmId, user, TestSave.ToJson(TestSave.Roster(TestSave.Character("hero"))));
                seed.RiftbornAttempts.Add(new RiftbornAttempt
                {
                    WakingId = waking.Id, GameInstanceId = realmId, UserId = user, RunId = runs[user] = Guid.NewGuid(), BeganAt = DateTime.UtcNow.AddMinutes(-2),
                });
            }
            await seed.SaveChangesAsync();
        }

        async Task<SovereignReportResponse> ReportAsync(string user, long total)
        {
            await using var db = scratch.Context();
            var service = new SovereignService(db, new FakeGameContent(), new ItemLedgerService(db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance),
                Wallet(db), new FakeSessionLog(), letters: new LetterService(db, new FakeHubContext(), NullLogger<LetterService>.Instance, new FakeClock(DateTime.UtcNow)),
                scores: new SeasonScoreService(db, Gold(db), new WorldProvisioningService(db, NullLogger<WorldProvisioningService>.Instance),
                    new FakeHubContext(), new FakeSessionLog(), NullLogger<SeasonScoreService>.Instance), hub: new FakeHubContext());
            var (error, response) = await service.ReportAsync(realmId, user, runs[user], total, final: false);
            Assert.Equal(SovereignError.None, error);
            return response!;
        }

        await Task.WhenAll(runs.Keys.Select(user => ReportAsync(user, 600)));
        await using (var check = scratch.Context())
            Assert.Equal(4000 - players * 600, (await check.RiftbornWakings.SingleAsync()).Left);

        await Task.WhenAll(runs.Keys.Select(user => ReportAsync(user, 5000)));
        await using var after = scratch.Context();
        var fallen = await after.RiftbornWakings.SingleAsync();
        Assert.Equal(0, fallen.Left);
        Assert.NotNull(fallen.FellAt);
        Assert.Equal(4000, await after.RiftbornShares.SumAsync(s => s.Amount));
        Assert.Equal(4000, await after.RiftbornAttempts.SumAsync(a => a.Total));
        Assert.Equal(players, await after.SeasonScores.CountAsync(s => s.ClearingPoints > 0));
        Assert.Equal(players, await after.Letters.CountAsync(l => l.Kind == nameof(LetterKind.SovereignFell)));
    }

    /// <summary>Players fell the Sovereign itself at the same moment: each has their win, one is the realm's first, and the cap lifts once.</summary>
    [PostgresFact]
    public async Task TheSovereignFelledBySeveralAtOnce_IsTheRealmsFirstOnce()
    {
        const int players = 4;
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realmId;
        await using (var seed = scratch.Context())
        {
            realmId = (await seed.AddInstanceAsync()).Id;
            for (int i = 0; i < players; i++)
            {
                seed.Users.Add(new ApplicationUser { Id = $"player-{i}", UserName = $"player-{i}" });
                await seed.AddPlayerSaveAsync(realmId, $"player-{i}", "{}");
            }
            await seed.SaveChangesAsync();
        }
        async Task<bool> FellAsync(string user)
        {
            await using var db = scratch.Context();
            var service = new SovereignService(db, new FakeGameContent(), new ItemLedgerService(db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance),
                Wallet(db), new FakeSessionLog(), letters: new LetterService(db, new FakeHubContext(), NullLogger<LetterService>.Instance, new FakeClock(DateTime.UtcNow)),
                hub: new FakeHubContext(), levelCap: new LevelCapSettings(true));
            return (await RealmLock.QueueAsync(db, realmId, () => service.FellAsync(realmId, user)))!.Value.First;
        }

        var firsts = await Task.WhenAll(Enumerable.Range(0, players).Select(i => FellAsync($"player-{i}")));
        Assert.Single(firsts, first => first);
        await using var after = scratch.Context();
        Assert.Equal(players, await after.LordFalls.CountAsync());
        Assert.Equal(1, (await after.GameInstances.SingleAsync()).LevelLifts);
        Assert.Equal(players, await after.Letters.CountAsync());
    }

    /// <summary>A gate fight claimed by several requests at once pays once, and the Lord of Death's first fall lifts the realm's cap once.</summary>
    [PostgresFact]
    public async Task TheLordOfDeath_ClaimedSeveralTimesAtOnce_FallsAndPaysOnce()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realmId, run = Guid.NewGuid();
        const string player = "player-1";
        await using (var seed = scratch.Context())
        {
            realmId = (await seed.AddInstanceAsync()).Id;
            seed.Users.Add(new ApplicationUser { Id = player, UserName = player });
            await seed.AddPlayerSaveAsync(realmId, player, "{}");
            for (int region = 1; region <= UnderworldRules.Regions; region++)
                seed.UnderworldRegions.Add(new UnderworldRegion
                {
                    GameInstanceId = realmId, SeasonNumber = 1, UserId = player, Region = region, Freed = region == 6 ? 0b1110 : 0,
                    FirstFreedAt = region == 6 ? null : DateTime.UtcNow,
                });
            // The Sovereign's fall is what opened it.
            seed.LordFalls.Add(new LordFall { GameInstanceId = realmId, SeasonNumber = 1, World = "riftborn", UserId = "player-2", FellAt = DateTime.UtcNow.AddDays(-1) });
            seed.PveRuns.Add(new PveRun
            {
                Id = run, GameInstanceId = realmId, UserId = player, LocationId = UnderworldRules.PlaceId(6, 0), StartedAt = DateTime.UtcNow.AddMinutes(-20),
                UnderworldJson = new WorldPveService.UnderworldRunData(WorldPveService.UnderworldRunData.Version, 1, 6, 0, 0, 0, 0).Write(),
            });
            await seed.SaveChangesAsync();
        }
        async Task<PveError> ClaimAsync()
        {
            await using var db = scratch.Context();
            var log = new FakeSessionLog();
            var content = new FakeGameContent();
            var items = new ItemLedgerService(db, log, NullLogger<ItemLedgerService>.Instance);
            var gold = new GoldService(db, log, NullLogger<GoldService>.Instance);
            var pve = new WorldPveService(db, content, Wallet(db), gold, new TavernService(db, content, Wallet(db), gold, log, NullLogger<TavernService>.Instance),
                NullLogger<WorldPveService>.Instance, items, underworld: new UnderworldService(db, log, new UnderworldSettings(true), new LevelCapSettings(true)));
            return await RealmLock.RunAsync(db, realmId, async _ => (await pve.ClaimAsync(realmId, player, player,
                new PveClaimRequest(run, MuggaLuggaTD.Shared.SharedContract.Version))).Outcome.Error);
        }

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ClaimAsync()));
        Assert.Single(outcomes, o => o == PveError.None);
        await using var after = scratch.Context();
        Assert.Single(await after.LordFalls.Where(f => f.World == "underworld").ToListAsync());
        Assert.Equal(RealmLevels.LordOfDeath, (await after.GameInstances.SingleAsync()).LevelLifts);
        Assert.Equal(0b1111, (await after.UnderworldRegions.SingleAsync(r => r.Region == 6)).Freed);
    }
}

/// <summary>Runs only where the local Postgres (Docker) answers; skipped elsewhere.</summary>
public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (!ScratchPostgres.Available) Skip = "No local Postgres to run against.";
    }
}

/// <summary>As <see cref="PostgresFactAttribute"/>, for a test run over several cases.</summary>
public sealed class PostgresTheoryAttribute : TheoryAttribute
{
    public PostgresTheoryAttribute()
    {
        if (!ScratchPostgres.Available) Skip = "No local Postgres to run against.";
    }
}

/// <summary>A throwaway database on the local Postgres, made from the model and dropped afterwards.</summary>
public sealed class ScratchPostgres : IAsyncDisposable
{
    private static readonly Lazy<string?> Server = new(FindServer);
    public static bool Available => Server.Value != null;

    private readonly string _connection;
    private readonly string _name;

    private ScratchPostgres(string connection, string name)
    {
        _connection = connection;
        _name = name;
    }

    public static async Task<ScratchPostgres> CreateAsync()
    {
        string template = await Template.Value;
        // A throwaway database need not survive a power cut: its commits don't wait for the disk.
        var builder = new NpgsqlConnectionStringBuilder(Server.Value!) { Database = $"mltest_{Guid.NewGuid():N}", Options = "-c synchronous_commit=off" };
        await AdminAsync($"CREATE DATABASE \"{builder.Database}\" TEMPLATE \"{template}\"");
        return new ScratchPostgres(builder.ConnectionString, builder.Database);
    }

    /// <summary>The model's tables, made once for this test run and copied for each test: making them takes over a second, a copy a fraction.</summary>
    private static readonly Lazy<Task<string>> Template = new(async () =>
    {
        // Pooling off: a connection left open to it would refuse every copy.
        var builder = new NpgsqlConnectionStringBuilder(Server.Value!) { Database = $"mltest_{Guid.NewGuid():N}", Pooling = false };
        var made = new ScratchPostgres(builder.ConnectionString, builder.Database);
        await using (var db = made.Context()) await db.Database.EnsureCreatedAsync();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => AdminAsync($"DROP DATABASE IF EXISTS \"{builder.Database}\" WITH (FORCE)").Wait(TimeSpan.FromSeconds(2));
        return builder.Database;
    });

    private static async Task AdminAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Server.Value!) { Database = "postgres" }.ConnectionString);
        await conn.OpenAsync();
        await using var command = new NpgsqlCommand(sql, conn) { CommandTimeout = 120 };
        await command.ExecuteNonQueryAsync();
    }

    public ApplicationDbContext Context() =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(_connection).Options);

    /// <summary>A context something can be made to happen to, a save that fails say.</summary>
    public ApplicationDbContext Context(Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor interceptor) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(_connection).AddInterceptors(interceptor).Options);

    /// <summary>A context among others that share only this many connections, as a busy server's requests do.</summary>
    public ApplicationDbContext Context(int connections) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(new NpgsqlConnectionStringBuilder(_connection) { MaxPoolSize = connections, Timeout = 4 }.ConnectionString).Options);

    /// <summary>Waits until <paramref name="waiter"/> is held up by a row somebody else has.</summary>
    public async Task WaitsForALockAsync(Task waiter)
    {
        await using var watch = Context();
        var since = DateTime.UtcNow;
        while (await watch.Database.SqlQuery<int>(
                   $"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'").SingleAsync() == 0)
        {
            Assert.True(DateTime.UtcNow - since < TimeSpan.FromSeconds(15), "it never waited");
            Assert.False(waiter.IsCompleted, "it went ahead without waiting");
            await Task.Delay(25);
        }
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await AdminAsync($"DROP DATABASE IF EXISTS \"{_name}\" WITH (FORCE)");
    }

    /// <summary>The API's own connection string (its appsettings.json), if that server answers.</summary>
    private static string? FindServer()
    {
        try
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            string? file = null;
            while (dir != null && file == null)
            {
                var candidate = Path.Combine(dir.FullName, "MuggaLuggaTD_2D.API", "appsettings.json");
                if (File.Exists(candidate)) file = candidate;
                dir = dir.Parent;
            }
            if (file == null) return null;

            string? connection = JsonNode.Parse(File.ReadAllText(file))?["ConnectionStrings"]?["DefaultConnection"]?.GetValue<string>();
            if (connection == null) return null;

            var admin = new NpgsqlConnectionStringBuilder(connection) { Database = "postgres", Timeout = 2 };
            using var conn = new NpgsqlConnection(admin.ConnectionString);
            conn.Open();
            return admin.ConnectionString;
        }
        catch
        {
            return null;
        }
    }
}
