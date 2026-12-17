using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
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

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// One change to a realm's map at a time (bases B3a, docs/design/bases.md §8 in the Unity repo): two that overlap both land,
/// one that fails leaves nothing, and nobody is told of a change before it is kept. The races need real rows to wait on,
/// so they run on a throwaway Postgres and are skipped when none is reachable.
/// </summary>
public class RealmLockTests
{
    private const string Player = TestIds.Player, Rival = TestIds.Rival;

    private readonly FakeHubContext _hub = new();
    private readonly FakeSessionLog _log = new();

    private GoldService Gold(ApplicationDbContext db) => new(db, _log, NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet(ApplicationDbContext db) => new(db, _log, NullLogger<MaterialWalletService>.Instance);
    private HiringService Hiring(ApplicationDbContext db) => new(db, Wallet(db), Gold(db), _log);

    private SeasonScoreService Seasons(ApplicationDbContext db, HiringService? hiring = null) => new(
        db, Gold(db), new WorldProvisioningService(db, NullLogger<WorldProvisioningService>.Instance), _hub, _log,
        NullLogger<SeasonScoreService>.Instance, hiring);

    /// <summary>A realm of three regions: the player's r0 and r1, and the rival's r2.</summary>
    private static async Task<Guid> RealmAsync(ApplicationDbContext db)
    {
        var realm = await db.AddInstanceAsync();
        db.Users.AddRange(new ApplicationUser { Id = Player, UserName = "Player" }, new ApplicationUser { Id = Rival, UserName = "Rival" });
        db.PlayerGold.Add(new PlayerGold { GameInstanceId = realm.Id, UserId = Player, SettledGold = 100, LastSettledAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        await db.AddPlayerSaveAsync(realm.Id, Player, "{}");
        await db.AddPlayerSaveAsync(realm.Id, Rival, "{}");
        await db.AddWorldAsync(realm.Id, TestWorld.Blob(TestWorld.OwnedBy(Player, "r0"), TestWorld.OwnedBy(Player, "r1"), TestWorld.OwnedBy(Rival, "r2")));
        return realm.Id;
    }

    private static async Task SetResolveAsync(RealmLock realm, string regionId, int resolve, IHubContext<Hubs.GameHub>? hub = null)
    {
        WorldRegionBlob.SetResolve(WorldRegionBlob.FindRegion(await realm.LoadMapAsync(), regionId)!, resolve);
        await realm.SaveMapAsync(hub);
    }

    private static async Task<int> ResolveAsync(ApplicationDbContext db, Guid realm, string regionId) =>
        TestWorld.ReadRegion(await db.ReadWorldAsync(realm), regionId).Resolve;

    /// <summary>Waits until a request on this database is waiting for a row.</summary>
    private static async Task SomebodyWaitsAsync(ScratchPostgres scratch, Task waiter)
    {
        await using var watch = scratch.Context();
        var since = DateTime.UtcNow;
        while (await watch.Database.SqlQuery<int>(
                   $"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'").SingleAsync() == 0)
        {
            Assert.True(DateTime.UtcNow - since < TimeSpan.FromSeconds(15), "nobody ever waited");
            Assert.False(waiter.IsCompleted, "it went ahead without waiting");
            await Task.Delay(25);
        }
    }

    // -----------------------------------------------------------------
    // Two at once
    // -----------------------------------------------------------------

    [PostgresFact]
    public async Task ManyChangesAtOnce_AllLand()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await RealmAsync(seed);

        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
        {
            await using var db = scratch.Context();
            await RealmLock.RunAsync(db, realm, async held =>
            {
                var node = WorldRegionBlob.FindRegion(await held.LoadMapAsync(), "r0")!;
                await Task.Delay(10);
                WorldRegionBlob.SetResolve(node, WorldRegionBlob.ReadRegion(node).Resolve - 1);
                await held.SaveMapAsync(null);
            });
        })));

        await using var check = scratch.Context();
        Assert.Equal(88, await ResolveAsync(check, realm, "r0"));
    }

    [PostgresFact]
    public async Task ThoseWaiting_HoldNoConnection()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await RealmAsync(seed);

        var holds = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        async Task Change(Func<Task> work)
        {
            await using var db = scratch.Context(connections: 3);
            await RealmLock.RunAsync(db, realm, _ => work());
        }
        var first = Change(() => { holds.SetResult(); return release.Task; });
        await holds.Task;
        var waiting = Enumerable.Range(0, 6).Select(_ => Change(() => Task.CompletedTask)).ToList();
        await Task.Delay(500);

        // Three connections for the whole server: one is the holder's, and the rest are still free for everybody else.
        await using (var reader = scratch.Context(connections: 3)) Assert.Equal(1, await reader.GameInstances.CountAsync());
        release.SetResult();
        await Task.WhenAll(waiting.Append(first));
    }

    [PostgresFact]
    public async Task AChangeOnAnotherServer_IsWaitedFor_AndKept()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await RealmAsync(seed);

        // Another server shares no gate with this one, only the realm's row.
        await using var other = scratch.Context();
        await using var theirs = await other.Database.BeginTransactionAsync();
        await other.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"GameInstances\" WHERE \"Id\" = {realm} FOR NO KEY UPDATE");
        var map = TestWorld.Blob(TestWorld.OwnedBy(Player, "r0"), TestWorld.OwnedBy(Rival, "r1"), TestWorld.OwnedBy(Rival, "r2")).ToJsonString();
        await other.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"WorldViewGameData\" SET \"GameData\" = {map}::jsonb WHERE \"GameInstanceId\" = {realm}");

        await using var db = scratch.Context();
        // Read before the wait, as a controller does: what the lock then works on must not be this.
        await db.WorldViewGameData.SingleAsync();
        var ours = RealmLock.RunAsync(db, realm, held => SetResolveAsync(held, "r0", 40));
        await SomebodyWaitsAsync(scratch, ours);
        await theirs.CommitAsync();
        await ours;

        await using var check = scratch.Context();
        Assert.Equal(40, await ResolveAsync(check, realm, "r0"));
        Assert.Equal(Rival, TestWorld.ReadRegion(await check.ReadWorldAsync(realm), "r1").OwnerUserId);
    }

    [PostgresFact]
    public async Task AChangeThatWaitedOutTheSeason_IsRefused_NotDoneToTheNewMap()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await RealmAsync(seed);

        await using var other = scratch.Context();
        await using var close = await other.Database.BeginTransactionAsync();
        await other.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"GameInstances\" SET \"SeasonNumber\" = \"SeasonNumber\" + 1 WHERE \"Id\" = {realm}");

        await using var db = scratch.Context();
        int ran = 0;
        var late = RealmLock.RunAsync(db, realm, async held => { ran++; await SetResolveAsync(held, "r0", 1); });
        await SomebodyWaitsAsync(scratch, late);
        await close.CommitAsync();

        await Assert.ThrowsAsync<SeasonTurnedException>(() => late);
        Assert.Equal(0, ran);
    }

    [PostgresFact]
    public async Task ASettleThatMeetsACapture_DoesNotPutTheOldRatesBack()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context())
        {
            realm = await RealmAsync(seed);
            await Seasons(seed).SettleAllAsync(realm);
        }
        await using (var before = scratch.Context())
            Assert.True((await before.PlayerGold.SingleAsync(g => g.UserId == Player)).GoldPerHour > 0);

        var written = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        await using var taking = scratch.Context();
        var capture = RealmLock.RunAsync(taking, realm, async held =>
        {
            var map = await held.LoadMapAsync();
            foreach (var lost in new[] { "r0", "r1" })
                WorldRegionBlob.CaptureRegion(WorldRegionBlob.FindRegion(map, lost)!, Rival, "Rival");
            await held.SaveMapAsync(null);
            await Seasons(taking).SettleAllAsync(realm, map);
            written.SetResult();
            await finish.Task;
        });
        await written.Task;

        // Somebody opens the map meanwhile. It can still only read the old one.
        await using var reading = scratch.Context();
        var settle = Seasons(reading).SettleAllAsync(realm);
        await Task.Delay(200);
        Assert.False(settle.IsCompleted);
        finish.SetResult();
        await Task.WhenAll(capture, settle);

        await using var check = scratch.Context();
        Assert.Equal(0, (await check.PlayerGold.SingleAsync(g => g.UserId == Player)).GoldPerHour);
        Assert.Equal(0, (await check.SeasonScores.SingleAsync(s => s.UserId == Player)).PointsPerHour);
    }

    [PostgresFact]
    public async Task WorkersSettledByManyAtOnce_ArePaidOnce()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        SiteSpec site;
        WorldRegionData land;
        var from = DateTime.UtcNow.AddHours(-20);
        await using (var seed = scratch.Context())
        {
            land = Enumerable.Range(0, 200).Select(i => TestWorld.OwnedBy(Player, $"r{i}"))
                .First(r => TestWorld.SitesIn(r).Any(s => s.Type == LocationType.ResourceNode));
            site = TestWorld.SiteOfType(land, LocationType.ResourceNode);
            realm = (await seed.AddInstanceAsync()).Id;
            seed.Users.Add(new ApplicationUser { Id = Player, UserName = "Player" });
            seed.HiredWorkers.Add(new HiredWorker
            {
                GameInstanceId = realm, UserId = Player, Name = "Tam", Trade = ResourceNodeRules.TradeOf(site.SiteId, land.Biome), Tier = WorkerTier.Local,
                Traits = "", HomeBiome = BiomeType.Volcanic, HiredAt = from, AssignedAt = from, LastSettledAt = from, SiteId = site.SiteId, RatePerHour = 30,
            });
            await seed.SaveChangesAsync();
            await seed.AddWorldAsync(realm, TestWorld.Blob(land));
        }

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            await using var db = scratch.Context();
            if (i % 2 == 0) await Hiring(db).SettlePlayerAsync(realm, Player);
            else await Seasons(db, Hiring(db)).SettleAllAsync(realm);
        })));

        await using var check = scratch.Context();
        var worker = await check.HiredWorkers.SingleAsync();
        string good = ResourceNodeRules.GoodOf(ResourceNodeRules.TradeOf(site.SiteId, land.Biome));
        Assert.True(worker.LifetimeOutput > 0);
        Assert.Equal(worker.LifetimeOutput, (await check.PlayerMaterials.SingleAsync(m => m.MaterialName == good)).Quantity);
    }

    // -----------------------------------------------------------------
    // Whole, or not at all
    // -----------------------------------------------------------------

    [PostgresFact]
    public async Task AChangeThatFailsPartWay_LeavesNothing_AndNobodyIsTold()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await RealmAsync(seed);

        await using var db = scratch.Context();
        await Assert.ThrowsAsync<InvalidOperationException>(() => RealmLock.RunAsync(db, realm, async held =>
        {
            await Gold(db).GrantAsync(realm, Player, 500, "a win");
            await SetResolveAsync(held, "r0", 5, _hub);
            throw new InvalidOperationException("the server stopped");
        }));

        // Nor does the next save of the same request write what was undone.
        await db.SaveChangesAsync();
        Assert.Empty(_hub.Sent);
        await using var check = scratch.Context();
        Assert.Equal(100, await ResolveAsync(check, realm, "r0"));
        Assert.Equal(100, (long)(await check.PlayerGold.SingleAsync()).SettledGold);
    }

    /// <summary>Makes one save fail: the server stopping there.</summary>
    private sealed class FailsAt(int save) : SaveChangesInterceptor
    {
        private int _saves;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result, CancellationToken token = default) =>
            ++_saves == save ? throw new InvalidOperationException("the server stopped") : new(result);
    }

    private PveController Pve(ApplicationDbContext db)
    {
        var content = new FakeGameContent();
        var items = new ItemLedgerService(db, _log, NullLogger<ItemLedgerService>.Instance);
        var tavern = new TavernService(db, content, Wallet(db), Gold(db), _log, NullLogger<TavernService>.Instance);
        var user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, Player) }, "test"));
        return new PveController(db, _hub, new WorldPveService(db, content, Wallet(db), Gold(db), tavern, NullLogger<WorldPveService>.Instance, items),
            Seasons(db), _log, null!, null!)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } },
        };
    }

    [PostgresFact]
    public async Task AWinThatFails_AtAnyStep_IsUnpaid_TakesNothing_AndCanBeClaimedAgain()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        var run = new PveRun { UserId = Player, LocationType = (int)LocationType.Castle, StartedAt = DateTime.UtcNow.AddMinutes(-3) };
        await using (var seed = scratch.Context())
        {
            realm = await RealmAsync(seed);
            // The keep of a wild region beside theirs.
            var wild = TestWorld.Region("r5", q: 1);
            await RealmLock.RunAsync(seed, realm, async held =>
            {
                WorldRegionBlob.GetRegions(await held.LoadMapAsync())!.Add(WorldRegionBlob.GetRegions(TestWorld.Blob(wild))![0]!.DeepClone());
                await held.SaveMapAsync(null);
            });
            run.GameInstanceId = realm;
            run.LocationId = TestWorld.KeepIn(wild);
            seed.PveRuns.Add(run);
            await seed.SaveChangesAsync();
        }

        int step = 1;
        for (; ; step++)
        {
            Assert.True(step < 40, "the claim never got through");
            await using var db = scratch.Context(new FailsAt(step));
            try
            {
                var answer = await Pve(db).Claim(realm, new PveClaimRequest(run.Id, SharedContract.Version));
                Assert.True(answer.Result is OkObjectResult, (answer.Result as ObjectResult)?.Value?.ToString());
                break;
            }
            catch (InvalidOperationException) { }

            await using var after = scratch.Context();
            Assert.Null((await after.PveRuns.SingleAsync()).ClaimedAt);
            Assert.Equal(100, (long)(await after.PlayerGold.SingleAsync()).SettledGold);
            Assert.Equal(LocationOwnership.Neutral, TestWorld.ReadRegion(await after.ReadWorldAsync(realm), "r5").Ownership);
            Assert.Empty(_hub.Sent);
        }

        Assert.True(step > 3, $"only {step} steps: this no longer covers the pay and the land");
        await using var check = scratch.Context();
        Assert.NotNull((await check.PveRuns.SingleAsync()).ClaimedAt);
        Assert.Equal(Player, TestWorld.ReadRegion(await check.ReadWorldAsync(realm), "r5").OwnerUserId);
        Assert.Single(_hub.MethodsSentTo(realm), "WorldViewGameDataUpdated");
    }

    [PostgresFact]
    public async Task AChangeThatLosesARace_RunsAgain_PaidAndToldOnce()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await RealmAsync(seed);

        await using var db = scratch.Context();
        int tries = 0;
        await RealmLock.RunAsync(db, realm, async held =>
        {
            await Gold(db).GrantAsync(realm, Player, 50, "a win");
            await SetResolveAsync(held, "r0", 70, _hub);
            await SetResolveAsync(held, "r1", 60, _hub);
            if (++tries == 1) throw new DbUpdateConcurrencyException("lost a race");
        });

        Assert.Equal(2, tries);
        var told = Assert.Single(_hub.Sent);
        Assert.Contains("\"Resolve\":60", System.Text.Json.JsonSerializer.Serialize(told.Args[0]).Replace(" ", ""));
        await using var check = scratch.Context();
        Assert.Equal(150, (long)(await check.PlayerGold.SingleAsync()).SettledGold);
        Assert.Equal(70, await ResolveAsync(check, realm, "r0"));
    }

    [Fact]
    public async Task TheLogKeepsOnlyWhatWasKept()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db);
        string home = Directory.CreateTempSubdirectory("realm-lock-").FullName;
        try
        {
            var log = new SessionLog(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Diagnostics:SessionLog"] = "true" }).Build(),
                new Home(home), NullLogger<SessionLog>.Instance);
            await RealmLock.RunAsync(db, realm, _ => { log.Log("KEPT", "gold"); return Task.CompletedTask; });
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RealmLock.RunAsync(db, realm, _ => { log.Log("UNDONE", "gold"); throw new InvalidOperationException(); }));
            log.Log("AFTER", "free again");

            string text = File.ReadAllText(Directory.GetFiles(Path.Combine(home, "logs")).Single());
            Assert.Contains("KEPT", text);
            Assert.DoesNotContain("UNDONE", text);
            Assert.Contains("AFTER", text);
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    private sealed class Home(string path) : Microsoft.AspNetCore.Hosting.IWebHostEnvironment
    {
        public string ContentRootPath { get; set; } = path;
        public string WebRootPath { get; set; } = path;
        public string ApplicationName { get; set; } = "tests";
        public string EnvironmentName { get; set; } = "tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    // -----------------------------------------------------------------
    // Using it
    // -----------------------------------------------------------------

    [Fact]
    public async Task WhatIsHeldAlready_IsJoined_OnOneMap()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db);

        await RealmLock.RunAsync(db, realm, async outer =>
        {
            var map = await outer.LoadMapAsync();
            await RealmLock.RunAsync(db, realm, inner => SetResolveAsync(inner, "r0", 30, _hub));
            Assert.Empty(_hub.Sent);   // not while the outer one may still be undone
            WorldRegionBlob.SetResolve(WorldRegionBlob.FindRegion(map, "r1")!, 20);
            await outer.SaveMapAsync(_hub);
        });

        Assert.Single(_hub.Sent);
        Assert.Equal(30, await ResolveAsync(db, realm, "r0"));
        Assert.Equal(20, await ResolveAsync(db, realm, "r1"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            RealmLock.RunAsync(db, realm, _ => RealmLock.RunAsync(db, Guid.NewGuid(), _ => Task.CompletedTask)));
    }

    [Fact]
    public async Task ItStartsFromWhatIsSaved()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db);
        (await db.PlayerGold.SingleAsync()).SettledGold = 5;

        await Assert.ThrowsAsync<InvalidOperationException>(() => RealmLock.RunAsync(db, realm, _ => Task.CompletedTask));
    }

    [PostgresFact]
    public async Task TheMap_CannotBeChangedWithoutIt_NorTheLockTakenInsideATransaction()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await RealmAsync(seed);

        await using (var db = scratch.Context())
        {
            (await db.WorldViewGameData.SingleAsync()).GameData = "{}";
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }
        await using (var db = scratch.Context())
            await Assert.ThrowsAsync<InvalidOperationException>(() => Concurrency.TransactionAsync(db, async () =>
            {
                await RealmLock.RunAsync(db, realm, _ => Task.CompletedTask);
                return 0;
            }));
    }
}
