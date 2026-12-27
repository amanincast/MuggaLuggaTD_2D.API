using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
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
        // A second realm in one database has the same two players.
        bool known = await db.Users.AnyAsync(u => u.Id == Player);
        var realm = known ? db.GameInstances.Add(new GameInstance { Name = "Another", OwnerId = Player, SeasonNumber = 1, SeasonStartedAt = DateTime.UtcNow.AddDays(-1) }).Entity
            : await db.AddInstanceAsync();
        if (!known) db.Users.AddRange(new ApplicationUser { Id = Player, UserName = "Player" }, new ApplicationUser { Id = Rival, UserName = "Rival" });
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
        await scratch.WaitsForALockAsync(ours);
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
        await scratch.WaitsForALockAsync(late);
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

    [PostgresFact]
    public async Task AClaimThatWaitedOutTheSeason_IsRefused_ButASettleIsNot()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await RealmAsync(seed);

        await using var other = scratch.Context();
        await using var close = await other.Database.BeginTransactionAsync();
        await other.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"GameInstances\" SET \"SeasonNumber\" = \"SeasonNumber\" + 1 WHERE \"Id\" = {realm}");

        await using var claims = scratch.Context();
        var claim = RealmLock.QueueAsync(claims, realm, () => Task.FromResult(true), ofThisSeason: true);
        await scratch.WaitsForALockAsync(claim);
        await using var settles = scratch.Context();
        var settle = RealmLock.QueueAsync(settles, realm, () => Task.FromResult(true));
        await close.CommitAsync();

        await Assert.ThrowsAsync<SeasonTurnedException>(() => claim);
        Assert.True(await settle);
    }

    /// <summary>It came in through the bell in season 1; somebody else's request closed that before it got its turn.</summary>
    [PostgresFact]
    public async Task AnOrderAskedInTheSeasonBefore_IsRefused_WhoeverClosedIt()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context())
        {
            realm = await RealmAsync(seed);
            (await seed.GameInstances.SingleAsync()).SeasonNumber = 2;
            await seed.SaveChangesAsync();
        }

        await using var db = scratch.Context();
        db.AskedIn = (realm, 1);
        await Assert.ThrowsAsync<SeasonTurnedException>(() => Seasons(db).RefuseAfterTheBellAsync(realm));
        await Assert.ThrowsAsync<SeasonTurnedException>(() => RealmLock.RunAsync(db, realm, _ => Task.CompletedTask));
        await Assert.ThrowsAsync<SeasonTurnedException>(() => RealmLock.QueueAsync(db, realm, () => Task.FromResult(true), ofThisSeason: true));

        db.AskedIn = (realm, 2);
        await Seasons(db).RefuseAfterTheBellAsync(realm);
        await RealmLock.RunAsync(db, realm, _ => Task.CompletedTask);
    }

    [PostgresFact]
    public async Task WhatOnlyWaitsItsTurn_CannotChangeTheMap()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await RealmAsync(seed);

        await using var db = scratch.Context();
        await Assert.ThrowsAsync<InvalidOperationException>(() => RealmLock.QueueAsync(db, realm, async () =>
        {
            (await db.WorldViewGameData.SingleAsync()).GameData = "{}";
            await db.SaveChangesAsync();
            return true;
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => RealmLock.QueueAsync(db, realm, async () =>
        {
            await RealmLock.RunAsync(db, realm, _ => Task.CompletedTask);
            return true;
        }));
    }

    [PostgresFact]
    public async Task OpeningTheMap_WhileLandIsTaken_ShowsItTaken()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await RealmAsync(seed);

        var holds = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        await using var taking = scratch.Context();
        var capture = RealmLock.RunAsync(taking, realm, async held =>
        {
            WorldRegionBlob.CaptureRegion(WorldRegionBlob.FindRegion(await held.LoadMapAsync(), "r1")!, Rival, "Rival");
            await held.SaveMapAsync(null);
            holds.SetResult();
            await finish.Task;
        });
        await holds.Task;

        await using var db = scratch.Context();
        // Both are seated, so that nothing but the settling has to wait.
        var open = new WorldViewGameDataController(db, _hub, new WorldProvisioningService(db, NullLogger<WorldProvisioningService>.Instance),
            Seasons(db), new ShippedFactionDataTests.ContentRoot(), _log) { ControllerContext = AsPlayer() }.GetWorldViewGameData(realm);
        await Task.Delay(400);
        Assert.False(open.IsCompleted);
        finish.SetResult();
        await capture;

        var map = Assert.IsType<WorldViewGameDataResponse>(Assert.IsType<OkObjectResult>((await open).Result).Value);
        var shown = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(map.GameData));
        Assert.Equal(Rival, TestWorld.ReadRegion(shown, "r1").OwnerUserId);
    }

    [Fact]
    public async Task AMapThatIsLate_IsNotShownOverANewerOne()
    {
        var realm = Guid.NewGuid();
        WorldViewGameData Map(int minute) => new() { GameInstanceId = realm, GameData = "{}", UpdatedAt = new DateTime(2026, 12, 16, 12, minute, 0, DateTimeKind.Utc) };

        await RealmMap.ShowAsync(_hub, Map(2));
        await RealmMap.ShowAsync(_hub, Map(1));
        await RealmMap.ShowAsync(_hub, Map(3));

        Assert.Equal(2, _hub.MethodsSentTo(realm).Count());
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

    private static ControllerContext AsPlayer() => new()
    {
        HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, Player) }, "test")) },
    };

    private PveController Pve(ApplicationDbContext db)
    {
        var content = new FakeGameContent();
        var items = new ItemLedgerService(db, _log, NullLogger<ItemLedgerService>.Instance);
        var tavern = new TavernService(db, content, Wallet(db), Gold(db), _log, NullLogger<TavernService>.Instance);
        return new PveController(db, _hub, new WorldPveService(db, content, Wallet(db), Gold(db), tavern, NullLogger<WorldPveService>.Instance, items,
                tending: new RegionTendingService(db)),
            Seasons(db), _log, null!, null!, null!)
        {
            ControllerContext = AsPlayer(),
        };
    }

    /// <summary>
    /// A fight begun while the player's land is due to be settled (trouble, a guard's step): the settle takes the realm's lock, which can't be
    /// taken inside the player's turn to begin. It failed on every such begin from B3d (#39) to B8a (#41).
    /// </summary>
    [PostgresFact]
    public async Task AFightIsBegun_ThoughTheLandIsDueToBeSettled()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context())
        {
            realm = await RealmAsync(seed);
            var mine = TestWorld.OwnedBy(Player, "r0", tier: 2);
            mine.Hex = new HexCoord(4, 0);
            mine.RuleSet = WorldRuleSets.Bases;
            mine.ClaimedAtUtcTicks = 0;
            await RealmLock.RunAsync(seed, realm, async held =>
            {
                var regions = WorldRegionBlob.GetRegions(await held.LoadMapAsync())!;
                regions.Clear();
                regions.Add(WorldRegionBlob.GetRegions(TestWorld.Blob(mine))![0]!.DeepClone());
                await held.SaveMapAsync(null);
            });
        }
        await using (var db = scratch.Context())
        {
            // No row yet for land they hold: it is due.
            var answer = await Pve(db).Begin(realm, new PveBeginRequest("r0:1", SharedContract.Version));
            Assert.IsNotType<OkObjectResult>(answer.Result);   // no company named: refused in words, not thrown
        }
        await using var check = scratch.Context();
        Assert.Equal("r0", (await check.RegionTendings.SingleAsync()).RegionId);
    }

    [PostgresFact]
    public async Task AWinThatFails_AtAnyStep_IsUnpaid_TakesNothing_AndCanBeClaimedAgain()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var (realm, run) = await WonKeepAsync(scratch);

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
            Assert.Equal(0, (await after.PlayerGold.SingleAsync(g => g.UserId == Player)).ExperienceEarned);
            Assert.Equal(LocationOwnership.Neutral, TestWorld.ReadRegion(await after.ReadWorldAsync(realm), "r5").Ownership);
            Assert.Empty(_hub.Sent);
        }

        Assert.True(step > 3, $"only {step} steps: this no longer covers the pay and the land");
        await using var check = scratch.Context();
        Assert.NotNull((await check.PveRuns.SingleAsync()).ClaimedAt);
        Assert.Equal(Player, TestWorld.ReadRegion(await check.ReadWorldAsync(realm), "r5").OwnerUserId);
        Assert.Single(_hub.MethodsSentTo(realm), "WorldViewGameDataUpdated");
        Assert.True((await check.PlayerGold.SingleAsync(g => g.UserId == Player)).ExperienceEarned > 0);
    }

    [PostgresFact]
    public async Task AWinThatLosesARace_AtAnyStep_CountsItsExperienceOnce()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        for (int step = 1; ; step++)
        {
            Assert.True(step < 40, "the claim never got through");
            var (realm, run) = await WonKeepAsync(scratch);
            var fails = new FailsAt(step, Deadlock);
            await using var db = scratch.Context(fails);
            var answer = await Pve(db).Claim(realm, new PveClaimRequest(run.Id, SharedContract.Version));
            var paid = Assert.IsType<PveClaimResponse>(Assert.IsType<OkObjectResult>(answer.Result).Value);

            await using var check = scratch.Context();
            Assert.True(paid.Experience > 0);
            Assert.Equal(paid.Experience, (await check.PlayerGold.SingleAsync(g => g.GameInstanceId == realm && g.UserId == Player)).ExperienceEarned);
            if (fails.Saves < step) return;
        }
    }

    private async Task<(Guid Realm, PveRun Run)> WonKeepAsync(ScratchPostgres scratch)
    {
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

        // Its purse counts the heroes' experience, as after a full reset.
        await using (var seed = scratch.Context())
            await seed.PlayerGold.Where(g => g.UserId == Player).ExecuteUpdateAsync(g => g.SetProperty(p => p.ExperienceEarned, 0L));
        return (realm, run);
    }

    /// <summary>What the database says to the one it picks to undo a knot.</summary>
    private static Exception Deadlock() => new DbUpdateException("a save failed",
        new Npgsql.PostgresException("deadlock detected", "ERROR", "ERROR", Npgsql.PostgresErrorCodes.DeadlockDetected));

    private static readonly FakeGameContent Chests = new()
        { DroppableItems = new[] { new ItemTemplate { ItemName = "Cinder Blade", ItemType = Enums.ItemTypes.Weapon } } };

    private RealmGoalService Goals(ApplicationDbContext db, DateTime now)
    {
        var letters = new LetterService(db, _hub, NullLogger<LetterService>.Instance, new FakeClock(now));
        return new RealmGoalService(db, Chests, new ItemLedgerService(db, _log, NullLogger<ItemLedgerService>.Instance), _log,
            NullLogger<RealmGoalService>.Instance, letters: letters, scores: Seasons(db)) { Clock = () => now };
    }

    private static QuestDeed Slew(int goblins) => new() { Kills = new() { ["Goblin"] = goblins } };

    private static async Task<Guid> RealmWithGoalAsync(ApplicationDbContext db, DateTime now, int count, int target = 100)
    {
        var instance = new GameInstance { Name = "Realm", OwnerId = Player, SeasonNumber = 1, SeasonStartedAt = now.AddDays(-1), SeasonLengthDays = 30 };
        db.GameInstances.Add(instance);
        await db.SaveChangesAsync();
        await db.AddPlayerSaveAsync(instance.Id, Player, "{}");
        await db.AddPlayerSaveAsync(instance.Id, Rival, "{}");
        await db.AddWorldAsync(instance.Id, TestWorld.Blob(TestWorld.OwnedBy(Player, "r0"), TestWorld.OwnedBy(Rival, "r2")));
        var goal = new RealmGoal { GameInstanceId = instance.Id, Day = RealmGoalRules.DayOf(now), Kind = RealmGoalKind.Slay, Subject = "Goblin", Target = target, Count = count };
        db.RealmGoals.Add(goal);
        if (count > 0) db.RealmGoalShares.Add(new RealmGoalShare { GoalId = goal.Id, UserId = Rival, Count = count });
        await db.SaveChangesAsync();
        return instance.Id;
    }

    private static async Task UsersAsync(ScratchPostgres scratch)
    {
        await using var seed = scratch.Context();
        seed.Users.AddRange(new ApplicationUser { Id = Player, UserName = "Player" }, new ApplicationUser { Id = Rival, UserName = "Rival" });
        await seed.SaveChangesAsync();
    }

    [PostgresFact]
    public async Task DeedsCountedAtTheSameMoment_EachCountOnce()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var now = DateTime.UtcNow;
        await UsersAsync(scratch);
        Guid realm;
        await using (var seed = scratch.Context()) realm = await RealmWithGoalAsync(seed, now, 0, target: 100_000);

        await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Task.Run(async () =>
        {
            await using var db = scratch.Context();
            for (int n = 0; n < 5; n++) await Goals(db, now).RecordAsync(realm, i % 2 == 0 ? Player : Rival, Slew(1));
        })));

        await using var check = scratch.Context();
        Assert.Equal(50, (await check.RealmGoals.SingleAsync()).Count);
        Assert.All(await check.RealmGoalShares.ToListAsync(), s => Assert.Equal(25, s.Count));
    }

    [PostgresFact]
    public async Task AutoModesDeed_ThatFailsToPayTheGoal_LeavesItToTheNext()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var now = DateTime.UtcNow;
        await UsersAsync(scratch);

        bool failed = true;
        int step = 1;
        for (; failed; step++)
        {
            Assert.True(step < 60, "it never got through");
            Guid realm;
            await using (var seed = scratch.Context()) realm = await RealmWithGoalAsync(seed, now, 50);

            var fails = new FailsAt(step);
            await using var db = scratch.Context(fails);
            await Goals(db, now).RecordAsync(realm, Player, Slew(50));
            failed = fails.Saves >= step;

            await using (var check = scratch.Context())
            {
                bool reached = (await check.RealmGoals.SingleAsync(g => g.GameInstanceId == realm)).ReachedAt != null;
                var shares = await check.RealmGoalShares.Where(s => check.RealmGoals.Any(g => g.Id == s.GoalId && g.GameInstanceId == realm)).ToListAsync();
                Assert.All(shares, s => Assert.Equal(reached, s.ChestRarity != null));
                if (!failed) Assert.True(reached);
            }
            if (!failed) break;

            // The same request's next deed.
            await Goals(db, now).RecordAsync(realm, Player, Slew(50));
            await using var after = scratch.Context();
            Assert.Equal(2, await after.RealmGoalShares.CountAsync(s => s.ChestRarity != null && after.RealmGoals.Any(g => g.Id == s.GoalId && g.GameInstanceId == realm)));
        }
        Assert.True(step > 4, $"only {step} steps: this no longer covers the pay");
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]   // a hand-in or an ambush, which waits its turn but doesn't change the map
    public async Task ADeedThatReachesTheRealmsGoal_AndLosesARace_AtAnyStep_PaysAndTellsEveryShareOnce(bool changesTheMap)
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var now = DateTime.UtcNow;
        await UsersAsync(scratch);

        bool failed = true;
        int step = 1;
        for (; failed; step++)
        {
            Assert.True(step < 60, "it never got through");
            Guid realm;
            await using (var seed = scratch.Context()) realm = await RealmWithGoalAsync(seed, now, 50);

            var fails = new FailsAt(step, Deadlock);
            await using var db = scratch.Context(fails);
            var quests = new QuestService(db, Chests, new ItemLedgerService(db, _log, NullLogger<ItemLedgerService>.Instance), Gold(db), Wallet(db), _log,
                goals: Goals(db, now));
            _hub.Sent.Clear();
            if (changesTheMap) await RealmLock.RunAsync(db, realm, _ => quests.RecordAsync(realm, Player, Slew(50)));
            else await RealmLock.QueueAsync(db, realm, async () => { await quests.RecordAsync(realm, Player, Slew(50)); return true; });
            failed = fails.Saves >= step;

            await using var check = scratch.Context();
            var after = await check.RealmGoals.SingleAsync(g => g.GameInstanceId == realm);
            Assert.True(after.ReachedAt != null && after.Count == 100, $"step {step}: {after.Count}, reached {after.ReachedAt}");
            Assert.Equal(2, _hub.Sent.Count(m => m.Method == "LetterAdded"));
            Assert.Equal(2, await check.Letters.CountAsync(l => l.GameInstanceId == realm));
            Assert.All(await check.RealmGoalShares.Where(s => s.GoalId == after.Id).ToListAsync(), s => Assert.NotNull(s.ChestRarity));
            foreach (var who in new[] { Player, Rival })
                Assert.Equal(RealmGoalRules.RareSharePoints, (await check.SeasonScores.SingleAsync(s => s.GameInstanceId == realm && s.UserId == who)).ClearingPoints, 3);
        }
        Assert.True(step > 6, $"only {step} steps: this no longer covers the pay");
    }

    [PostgresFact]
    public async Task ASettleThatLosesARace_RunsAgain_AndLeavesTheCallersRowsToUse()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await RealmAsync(seed);

        await using var db = scratch.Context();
        var purse = await db.PlayerGold.SingleAsync();
        int tries = 0, told = 0;
        await RealmLock.QueueAsync(db, realm, async () =>
        {
            purse.SettledGold += 50;
            await db.SaveChangesAsync();
            await db.TellAsync(() => { told++; return Task.CompletedTask; });
            Assert.Equal(0, told);
            if (++tries == 1) throw Deadlock();
            return true;
        });
        Assert.Equal(1, told);
        purse.SettledGold += 1;
        await db.SaveChangesAsync();

        Assert.Equal(2, tries);
        await using var check = scratch.Context();
        Assert.Equal(151, (long)(await check.PlayerGold.SingleAsync()).SettledGold);
    }

    [PostgresFact]
    public async Task AnEruptionThatFails_AtAnyStep_LeavesTheRiftToTheNextSweep()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        var now = DateTime.UtcNow;
        await using (var seed = scratch.Context())
        {
            realm = (await seed.AddInstanceAsync()).Id;
            await seed.AddWorldAsync(realm, TestWorld.Blob(TestWorld.Region("r3")));
            seed.Rifts.Add(new Rift
            {
                GameInstanceId = realm, SeasonNumber = 1, Kind = RiftKind.Great, Stage = RiftStage.Open, RegionId = "r3",
                OmenAt = now.AddDays(-2), OpensAt = now.AddDays(-1), ClosesAt = now.AddMinutes(-1),
            });
            await seed.SaveChangesAsync();
        }

        for (int step = 1; ; step++)
        {
            Assert.True(step < 30, "it never erupted");
            await using (var db = scratch.Context(new FailsAt(step)))
            {
                var factions = new FactionService(db, _log, new FakeGameContent(), hub: _hub);
                await new RiftService(db, new FakeGameContent(), new ItemLedgerService(db, _log, NullLogger<ItemLedgerService>.Instance), _log,
                    NullLogger<RiftService>.Instance, _hub, new RealmPresence(), factions: factions) { Clock = () => now }.AdvanceAsync(realm);
            }

            await using var check = scratch.Context();
            var rift = await check.Rifts.SingleAsync(r => r.RegionId == "r3" && r.ClosesAt < now);
            bool seized = TestWorld.ReadRegion(await check.ReadWorldAsync(realm), "r3").Faction == FactionId.Riftborn;
            Assert.Equal(rift.Stage == RiftStage.Erupted, rift.Eruption != RiftEruption.None);
            Assert.Equal(rift.Eruption == RiftEruption.Seized, seized);
            if (rift.Stage != RiftStage.Erupted) continue;
            Assert.True(seized && step > 1);
            break;
        }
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
                new ShippedFactionDataTests.ContentRoot { ContentRootPath = home }, NullLogger<SessionLog>.Instance);
            await RealmLock.RunAsync(db, realm, _ => { log.Log("KEPT", "gold"); return Task.CompletedTask; });
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RealmLock.RunAsync(db, realm, _ => { log.Log("UNDONE", "gold"); log.Log("RAID-DENY", "why"); throw new InvalidOperationException(); }));
            log.Log("AFTER", "free again");

            string text = File.ReadAllText(Directory.GetFiles(Path.Combine(home, "logs")).Single());
            Assert.Contains("KEPT", text);
            Assert.DoesNotContain("UNDONE", text);
            Assert.Contains("AFTER", text);
            Assert.Contains("RAID-DENY", text);
        }
        finally { Directory.Delete(home, recursive: true); }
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
