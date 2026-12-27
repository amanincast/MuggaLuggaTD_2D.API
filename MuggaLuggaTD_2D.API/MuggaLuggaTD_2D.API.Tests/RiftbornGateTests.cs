using System.Security.Claims;
using System.Text.Json.Nodes;
using Enums;
using Items.Models;
using Microsoft.AspNetCore.Http;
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

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// The Riftborn's gate and its trial (design riftborn-world §4.2, §4.3, Unity repo; next-direction #18): the realm opens the
/// gate by sealing a Great Rift, each player passes three fights, won there or at a Great Rift, and each pays once.
/// </summary>
public class RiftbornGateTests : IDisposable
{
    private const string Hero = "hero";
    private const int Breach = 0, Hollow = 1, Heart = 2;

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeSessionLog _log = new();
    private readonly FakeHubContext _hub = new();
    private readonly FakeGameContent _content = new()
    {
        DroppableItems = new[] { new ItemTemplate { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon } }
    };
    private Guid _realm;
    private Guid _company;

    public void Dispose() => _db.Dispose();

    private static string Contract => SharedContract.Version;

    private ItemLedgerService Items(ApplicationDbContext db) => new(db, _log, NullLogger<ItemLedgerService>.Instance);
    private GoldService Gold(ApplicationDbContext db) => new(db, _log, NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet(ApplicationDbContext db) => new(db, _log, NullLogger<MaterialWalletService>.Instance);
    private TavernService Tavern(ApplicationDbContext db) => new(db, _content, Wallet(db), Gold(db), _log, NullLogger<TavernService>.Instance);

    private RiftService Rifts(ApplicationDbContext db)
    {
        var clock = new FakeClock(DateTime.UtcNow);
        var letters = new LetterService(db, _hub, NullLogger<LetterService>.Instance, clock);
        return new RiftService(db, _content, Items(db), _log, NullLogger<RiftService>.Instance, _hub, new RealmPresence(),
            new WarLogService(db, _hub, NullLogger<WarLogService>.Instance, clock, letters), letters);
    }

    private WorldPveService PveOn(ApplicationDbContext db, RiftSettings? settings = null) => new(db, _content, Wallet(db), Gold(db), Tavern(db),
        NullLogger<WorldPveService>.Instance, Items(db), rifts: Rifts(db), riftSettings: settings);

    private WorldPveService Pve => PveOn(_db);

    private PartyService Parties =>
        new(_db, Tavern(_db), _content, Wallet(_db), Gold(_db), _log, NullLogger<PartyService>.Instance, Items(_db));

    private OtherWorldService Worlds => new(_db, _log);
    private RiftbornWorldService Riftborn => new(_db, _log);

    private static string Site(int place) => RiftbornWorldRules.GateSiteId(place);

    /// <summary>The player's capital is r1 with their company in it; r2 is wild land of tier III, r3 of tier II, r4 the rival's.</summary>
    private async Task RealmAsync(ApplicationDbContext? on = null)
    {
        var db = on ?? _db;
        var instance = await db.AddInstanceAsync();
        _realm = instance.Id;
        var capital = TestWorld.OwnedBy(TestIds.Player, "r1");
        capital.IsCapital = true;
        await db.AddWorldAsync(_realm, TestWorld.Blob(capital, TestWorld.Region("r2", 1, 0, tier: 3), TestWorld.Region("r3", 2, 0, tier: 2),
            TestWorld.OwnedBy(TestIds.Rival, "r4")));
        foreach (var user in new[] { TestIds.Player, TestIds.Rival })
        {
            db.Users.Add(new ApplicationUser { Id = user, UserName = user, DisplayName = user });
            await db.AddPlayerSaveAsync(_realm, user, TestSave.ToJson(TestSave.Roster(TestSave.Character(Hero))));
        }
        var company = new PlayerParty
        {
            GameInstanceId = _realm, UserId = TestIds.Player, Name = "The Vanguard", State = CompanyState.Idle, RegionId = "r1",
            SiteId = TestWorld.KeepIn(capital), CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { Hero }),
        };
        db.PlayerParties.Add(company);
        await db.SaveChangesAsync();
        _company = company.Id;
    }

    private async Task<Rift> RiftAsync(ApplicationDbContext? on = null, string region = "r2", RiftKind kind = RiftKind.Great, int season = 1,
        bool isSealed = true, int number = 1, DateTime? sealedAt = null)
    {
        var db = on ?? _db;
        var now = DateTime.UtcNow;
        var rift = new Rift
        {
            GameInstanceId = _realm, SeasonNumber = season, Kind = kind, EventNumber = number, RegionId = region, Stage = RiftStage.Open,
            OmenAt = now.AddHours(-2), OpensAt = now.AddHours(-1), ClosesAt = now.AddHours(1), BreachMax = 1, Breach = 1,
            SealedAt = isSealed ? sealedAt ?? now.AddMinutes(-20) : null, SealedByUserId = isSealed ? TestIds.Rival : null,
        };
        db.Rifts.Add(rift);
        await db.SaveChangesAsync();
        return rift;
    }

    private async Task WonAtRiftAsync(Rift rift, params int[] places)
    {
        foreach (int place in places)
            _db.PlayerSiteClears.Add(new PlayerSiteClear
            {
                GameInstanceId = _realm, UserId = TestIds.Player, SiteId = RiftRules.SiteId(rift.Id.ToString(), place),
                LastClearedAt = DateTime.UtcNow.AddHours(-1),
            });
        await _db.SaveChangesAsync();
    }

    private PveBeginRequest Ask(int place, string? key = null) => new(Site(place), Contract, null, _company, AttemptKey: key);

    private async Task<Guid> BeginAsync(int place, string? key = null)
    {
        var (outcome, run, encounter) = await Pve.BeginGateAsync(_realm, TestIds.Player, Ask(place, key));
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.NotNull(encounter);
        return run;
    }

    private static async Task AgeAsync(ApplicationDbContext db, Guid runId, double minutes = 5)
    {
        var run = await db.PveRuns.SingleAsync(r => r.Id == runId);
        run.StartedAt = DateTime.UtcNow.AddMinutes(-minutes);
        await db.SaveChangesAsync();
    }

    private async Task<PveClaimResponse> WinAsync(int place, int kills = 10000)
    {
        var run = await BeginAsync(place);
        await AgeAsync(_db, run);
        var (outcome, response, world) = await Pve.ClaimAsync(_realm, TestIds.Player, TestIds.Player, new PveClaimRequest(run, Contract, KillCount: kills));
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Null(world);   // the gate changes no land
        return response!;
    }

    private async Task<string> RefusedAsync(int place)
    {
        var (outcome, run, encounter) = await Pve.BeginGateAsync(_realm, TestIds.Player, Ask(place));
        Assert.False(outcome.Succeeded);
        Assert.Equal(Guid.Empty, run);
        Assert.Null(encounter);
        return outcome.Message;
    }

    private async Task<OtherWorldDto> LandAsync(string user = TestIds.Player) =>
        (await Worlds.ListAsync(_realm, user)).Worlds.Single(w => w.World == "riftborn");

    private Task<(PartyOutcome Outcome, PartiesResponse? Response)> StepThroughAsync() =>
        Parties.PortalAsync(_realm, TestIds.Player, _company, new PartyPortalRequest("riftborn", Contract));

    // -----------------------------------------------------------------
    // The rules both sides read
    // -----------------------------------------------------------------

    [Fact]
    public void TheGatesIds_AreItsOwn()
    {
        Assert.Equal(new[] { "world:riftborn:1", "world:riftborn:2", "world:riftborn:3" }, RiftbornWorldRules.GateSiteIds);
        for (int place = 0; place < RiftbornWorldRules.GatePlaces; place++)
        {
            Assert.True(RiftbornWorldRules.TryParseGateSiteId(Site(place), out int back));
            Assert.Equal(place, back);
            Assert.Equal("world:riftborn", SiteSpec.RegionIdOf(Site(place)));
            Assert.False(RiftRules.IsSiteId(Site(place)));
            Assert.False(DelveRules.IsSiteId(Site(place)));
        }
        foreach (var other in new[] { "world:riftborn:0", "world:riftborn:4", "world:riftborn:01", "world:riftborn:+1", "world:riftborn",
                     "world:riftborn:sovereign", "world:riftborn:r1-1:1", "world:earth:1", "rift:x:1", "", null })
            Assert.False(RiftbornWorldRules.IsGateSite(other!), other);
    }

    [Fact]
    public void TheTrial_IsTheSameForTheRealm_AndAnotherForTheNextSeasonOrRealm()
    {
        string realm = Guid.NewGuid().ToString();
        string key = RiftbornWorldRules.GateKey(realm, 3);
        Assert.Equal(key, RiftbornWorldRules.GateKey(realm.ToUpperInvariant(), 3));
        Assert.NotEqual(RiftbornWorldRules.GateLand(key), RiftbornWorldRules.GateDonor(key));

        var keys = Enumerable.Range(1, 40).Select(s => RiftbornWorldRules.GateKey(realm, s))
            .Concat(Enumerable.Range(1, 40).Select(_ => RiftbornWorldRules.GateKey(Guid.NewGuid().ToString(), 1))).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.True(keys.Select(RiftbornWorldRules.GateLand).Distinct().Count() >= 5, "the land hardly changes");
        Assert.True(keys.Select(k => string.Join("+", RiftbornWorldRules.GateMutators(k, Heart))).Distinct().Count() > 5);
    }

    [Fact]
    public void TheTrial_IsTheWeakestGreatRifts()
    {
        Assert.Equal(new[] { 20, 25, 25 }, Enumerable.Range(0, 3).Select(RiftbornWorldRules.GateLevel));
        Assert.Equal(new[] { 2, 3, 3 }, Enumerable.Range(0, 3).Select(p => RiftbornWorldRules.GateMutators("k", p).Count));
        Assert.All(Enumerable.Range(0, 3), p => Assert.Equal(RiftRules.SiteTier(RiftKind.Great, 3, p), RiftbornWorldRules.GateTier(p)));
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(1, 1, false)]
    [InlineData(2, 0, false)]   // a Hollow without its Breach: the Breach is still asked for
    [InlineData(3, 2, false)]
    [InlineData(5, 1, false)]
    [InlineData(7, -1, true)]
    public void TheNextFight_IsTheFirstNotWon(int won, int next, bool passed)
    {
        Assert.Equal(next, RiftbornWorldRules.GateNext(won));
        Assert.Equal(passed, RiftbornWorldRules.GatePassed(won));
        for (int place = 0; place < 3; place++)
        {
            Assert.Equal(place == next, RiftbornWorldRules.WhyNotGate(true, won, place) == null);
            Assert.NotNull(RiftbornWorldRules.WhyNotGate(false, won, place));
        }
    }

    // -----------------------------------------------------------------
    // The realm's gate
    // -----------------------------------------------------------------

    [Fact]
    public async Task TheGateIsShut_UntilAGreatRiftIsSealedThisSeason()
    {
        await RealmAsync();
        await RiftAsync(isSealed: false);
        await RiftAsync(kind: RiftKind.Lesser);
        await RiftAsync(season: 0);

        var shut = (await LandAsync()).Gate!;
        Assert.False(shut.Open);
        Assert.Null(shut.OpenedBy);
        Assert.Contains("Great Rift", await RefusedAsync(Breach));

        await RiftAsync(number: 2);
        foreach (var user in new[] { TestIds.Player, TestIds.Rival })
        {
            var land = await LandAsync(user);
            Assert.True(land.Gate!.Open);
            Assert.Equal(TestIds.Rival, land.Gate.OpenedBy);
            Assert.Equal("r2", land.Gate.RegionId);
            Assert.False(land.Unlocked);   // the trial is still to pass
        }
        Assert.Empty(_db.RiftbornTravellers);   // looking makes no row
    }

    [Fact]
    public async Task TheFirstSeal_TellsEverybody_AndTheSecondNobody()
    {
        await RealmAsync();
        var first = await RiftAsync(isSealed: false);
        await Rifts(_db).RecordWinAsync(first.Id, TestIds.Player, Heart);
        await Rifts(_db).RecordWinAsync(first.Id, TestIds.Rival, Heart);

        var letters = await _db.Letters.Where(l => l.Kind == nameof(LetterKind.RiftbornGate)).ToListAsync();
        Assert.Equal(letters.Count, letters.Select(l => l.UserId).Distinct().Count());
        Assert.Contains(letters, l => l.UserId == TestIds.Player);
        Assert.Contains(letters, l => l.UserId == TestIds.Rival);
        Assert.All(letters, l => Assert.Equal((TestIds.Player, "r2"), (l.ActorName, l.RegionId)));
        Assert.Single(_db.WarLog.Where(w => w.Kind == nameof(WarLogKind.RiftbornGateOpened)));

        var second = await RiftAsync(isSealed: false, number: 2);
        await Rifts(_db).RecordWinAsync(second.Id, TestIds.Rival, Heart);
        Assert.Equal(letters.Count, await _db.Letters.CountAsync(l => l.Kind == nameof(LetterKind.RiftbornGate)));
        Assert.Single(_db.WarLog.Where(w => w.Kind == nameof(WarLogKind.RiftbornGateOpened)));
    }

    // -----------------------------------------------------------------
    // The trial
    // -----------------------------------------------------------------

    [Fact]
    public async Task ThreeWinsInOrder_OpenTheWay_AndACompanyStepsThrough_WithNoUnlockWritten()
    {
        await RealmAsync();
        await RiftAsync();
        Assert.Contains("in order", await RefusedAsync(Hollow));
        Assert.Equal(PartyError.Sealed, (await StepThroughAsync()).Outcome.Error);

        Assert.Equal((Breach, 0b001, false), Of(await WinAsync(Breach)));
        Assert.Equal((Hollow, 0b011, false), Of(await WinAsync(Hollow)));
        Assert.Equal(PartyError.Sealed, (await StepThroughAsync()).Outcome.Error);
        Assert.Equal((Heart, 0b111, true), Of(await WinAsync(Heart)));

        Assert.True((await LandAsync()).Unlocked);
        Assert.False((await LandAsync(TestIds.Rival)).Unlocked);
        var (outcome, response) = await StepThroughAsync();
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal("riftborn", response!.Parties.Single().WorldId);
        Assert.Empty(_db.PlayerOtherWorlds);

        static (int, int, bool) Of(PveClaimResponse r) => (r.Gate!.Place, r.Gate.Won, r.Gate.Passed);
    }

    [Fact]
    public async Task AWin_PaysAsARiftFightDoes_AndSealsNothing()
    {
        await RealmAsync();
        await RiftAsync();
        var run = await BeginAsync(Breach);
        var encounter = WorldPveService.EncounterOfGate(_realm, 1, Breach);
        var pay = await Pve.PayOfAsync(_realm, Site(Breach), encounter, null, null, null, null);
        var plan = await Pve.DropsOfAsync(run);
        await AgeAsync(_db, run);

        var (outcome, won, _) = await Pve.ClaimAsync(_realm, TestIds.Player, TestIds.Player, new PveClaimRequest(run, Contract, KillCount: 10000));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal((pay!.Experience, pay.Gold), (won!.Experience, won.Gold));
        Assert.Equal(plan!.Count(d => d.Item != null), won.Items.Count);
        Assert.Contains(won.Materials!, m => m.MaterialName == RiftLoot.ShardName);
        Assert.Null(won.Rift);
        Assert.Empty(_db.RiftContributions);
        Assert.Empty(_db.PlayerSiteClears);
        Assert.Empty(_db.SeasonScores);
    }

    [Fact]
    public async Task EachWinAtAGreatRift_Counts_FightByFight_InHardEnoughLand()
    {
        await RealmAsync();
        var soft = await RiftAsync(region: "r3", number: 1);
        var hard = await RiftAsync(number: 2);
        await WonAtRiftAsync(soft, Breach, Hollow, Heart);
        Assert.Equal(0, (await LandAsync()).Gate!.Won);

        await WonAtRiftAsync(hard, Breach);
        Assert.Equal(0b001, (await LandAsync()).Gate!.Won);
        Assert.Contains("already", await RefusedAsync(Breach));
        Assert.Equal(0b011, (await WinAsync(Hollow)).Gate!.Won);

        await WonAtRiftAsync(hard, Heart);
        Assert.True((await LandAsync()).Unlocked);
        Assert.True((await StepThroughAsync()).Outcome.Succeeded);
    }

    [Fact]
    public async Task APlaceWonAtARift_WhileItsFightAtTheGateIsOpen_StillPaysOnce()
    {
        await RealmAsync();
        var rift = await RiftAsync();
        var run = await BeginAsync(Breach);
        await AgeAsync(_db, run);
        await WonAtRiftAsync(rift, Breach);

        var (outcome, won, _) = await Pve.ClaimAsync(_realm, TestIds.Player, null, new PveClaimRequest(run, Contract));
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.True(won!.Experience > 0);
        Assert.Contains("already", await RefusedAsync(Breach));
    }

    [Fact]
    public async Task AWonPlace_NeverPaysAgain_WhateverRunIsLeft()
    {
        await RealmAsync();
        await RiftAsync();
        var run = await BeginAsync(Breach);
        await AgeAsync(_db, run);
        await Riftborn.DebugSetWonAsync(_realm, TestIds.Player, 1);

        var (outcome, response, _) = await Pve.ClaimAsync(_realm, TestIds.Player, null, new PveClaimRequest(run, Contract, KillCount: 10000));

        Assert.Equal(PveError.RunAlreadyClaimed, outcome.Error);
        Assert.Null(response);
        Assert.Empty(_db.PlayerGold.Where(g => g.SettledGold > 0));
        Assert.Empty(_db.ItemGrants);
    }

    [Fact]
    public async Task GivingUp_BloodiesNobody_AndTheSameDropsWait_AfterOtherFightsToo()
    {
        await RealmAsync();
        await RiftAsync();
        var first = await BeginAsync(Breach);
        var drops = Ids(await Pve.DropsOfAsync(first));
        var (gaveUp, after) = await Pve.AbandonAsync(_realm, TestIds.Player, new PveAbandonRequest(first, Contract));
        Assert.True(gaveUp.Succeeded, gaveUp.Message);
        Assert.Empty(after!.Bloodied);
        Assert.Empty(_db.BloodiedCharacters);

        var second = await BeginAsync(Breach);
        Assert.NotEqual(first, second);
        Assert.Equal(drops, Ids(await Pve.DropsOfAsync(second)));

        // A plan that can't be read is rolled afresh rather than leaving the fight without drops.
        (await _db.RiftbornTravellers.SingleAsync()).GateDropsJson = "{not json";
        await _db.SaveChangesAsync();
        Assert.NotEmpty((await Pve.DropsOfAsync(await BeginAsync(Breach)))!);

        static List<string?> Ids(List<RunDrop>? plan) => plan!.Select(d => d.Item?.Id ?? d.Material).ToList();
    }

    [Fact]
    public async Task TheSameAttemptAskedAgain_IsTheSameRun_AndAnotherReplacesIt_LeavingALegOfTheDelveAlone()
    {
        await RealmAsync();
        await RiftAsync();
        var leg = new PveRun { GameInstanceId = _realm, UserId = TestIds.Player, LocationId = DelveRules.SiteId(1), StartedAt = DateTime.UtcNow };
        _db.PveRuns.Add(leg);
        await _db.SaveChangesAsync();

        var run = await BeginAsync(Breach, "key");
        Assert.Equal(run, await BeginAsync(Breach, "key"));
        var other = await BeginAsync(Breach, "another");
        Assert.NotEqual(run, other);
        Assert.Equal(new[] { leg.Id, other }.OrderBy(i => i), _db.PveRuns.Select(r => r.Id).ToList().OrderBy(i => i));
    }

    [Fact]
    public async Task ALegOfTheDelve_LeavesAFightAtTheGateOpen()
    {
        await RealmAsync();
        await RiftAsync();
        var run = await BeginAsync(Breach);
        var company = await _db.PlayerParties.SingleAsync();
        await Pve.OpenDelveAsync(_realm, TestIds.Player, new WorldPveService.DelveLeg(1, 0, company, new List<string> { Hero }));
        Assert.True(await _db.PveRuns.AnyAsync(r => r.Id == run));
    }

    [Fact]
    public async Task AWinTooSoon_IsRefused_AndTheFightStaysOpen()
    {
        await RealmAsync();
        await RiftAsync();
        var run = await BeginAsync(Breach);
        await AgeAsync(_db, run, minutes: 0.25);   // past the ten seconds of any run, under the waves' own time

        var strict = PveOn(_db, new RiftSettings { EnforceMinimumFight = true });
        var (outcome, _, _) = await strict.ClaimAsync(_realm, TestIds.Player, null, new PveClaimRequest(run, Contract));

        Assert.Equal(PveError.RunTooFast, outcome.Error);
        Assert.Contains("gate", outcome.Message);
        Assert.Null((await _db.PveRuns.SingleAsync()).ClaimedAt);
        Assert.Equal(0, (await _db.RiftbornTravellers.SingleAsync()).GateWon);
    }

    [Fact]
    public async Task OnlyACompanyAtRestInItsCapital_FightsThere()
    {
        await RealmAsync();
        await RiftAsync();
        var company = await _db.PlayerParties.SingleAsync();

        async Task<PveError> With(Action<PlayerParty> change)
        {
            var (site, region) = (company.SiteId, company.RegionId);
            change(company);
            await _db.SaveChangesAsync();
            var (outcome, _, _) = await Pve.BeginGateAsync(_realm, TestIds.Player, Ask(Breach));
            (company.SiteId, company.RegionId, company.State, company.WorldId, company.AutoMode, company.CaravanQuestId) =
                (site, region, CompanyState.Idle, null, false, null);
            await _db.SaveChangesAsync();
            return outcome.Error;
        }

        Assert.Equal(PveError.NoCompanyThere, await With(c => (c.SiteId, c.RegionId) = ("r2:1", "r2")));
        Assert.Equal(PveError.NoCompanyThere, await With(c => (c.State, c.WorldId) = (CompanyState.Abroad, "earth")));
        Assert.Equal(PveError.NoCompanyThere, await With(c => c.AutoMode = true));
        Assert.Equal(PveError.NoCompanyThere, await With(c => c.CaravanQuestId = Guid.NewGuid()));
        Assert.Equal(PveError.NoCompanyThere, (await Pve.BeginGateAsync(_realm, TestIds.Rival, Ask(Breach))).Outcome.Error);   // not theirs
        Assert.Equal(PveError.None, await With(_ => { }));
    }

    [Fact]
    public async Task TheGatesFights_CannotBeEmpowered()
    {
        await RealmAsync();
        await RiftAsync();
        Assert.Equal(PveError.NotPveTarget, (await Pve.BeginGateAsync(_realm, TestIds.Player, Ask(Breach) with { Empower = 1 })).Outcome.Error);
    }

    // -----------------------------------------------------------------
    // What must never be written, and what goes with the season
    // -----------------------------------------------------------------

    [Fact]
    public async Task NoUnlockIsEverWrittenForThisWorld()
    {
        await RealmAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Worlds.UnlockAsync(_realm, TestIds.Player, OtherWorld.Riftborn, "test"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Worlds.SealAsync(_realm, TestIds.Player, OtherWorld.Riftborn));
        // Nor does one left there by hand open it.
        _db.PlayerOtherWorlds.Add(new PlayerOtherWorld { GameInstanceId = _realm, UserId = TestIds.Player, World = "riftborn" });
        await _db.SaveChangesAsync();
        Assert.False(await Worlds.IsUnlockedAsync(_realm, TestIds.Player, OtherWorld.Riftborn));
        Assert.False((await LandAsync()).Unlocked);
    }

    [Fact]
    public async Task ANewSeason_AndLeavingTheRealm_ForgetTheTrial()
    {
        await RealmAsync();
        await RiftAsync();
        await Riftborn.DebugSetWonAsync(_realm, TestIds.Player, 3);
        await Riftborn.DebugSetWonAsync(_realm, TestIds.Rival, 3);
        Assert.True((await LandAsync()).Unlocked);

        Assert.Equal(RealmLeaveOutcome.Left, await new RealmDepartureService(_db, _log, Gold(_db), _hub).LeaveAsync(_realm, TestIds.Player));
        Assert.Equal(TestIds.Rival, (await _db.RiftbornTravellers.SingleAsync()).UserId);

        // A row of an older season, left by a server that didn't know the table, counts for nothing.
        (await _db.GameInstances.SingleAsync()).SeasonNumber = 2;
        await _db.SaveChangesAsync();
        Assert.Equal(0, (await LandAsync(TestIds.Rival)).Gate!.Won);

        RiftbornWorldService.ResetRealm(_db, _realm);
        await _db.SaveChangesAsync();
        Assert.Empty(_db.RiftbornTravellers);
    }

    // -----------------------------------------------------------------
    // Through the controller, and on a real database
    // -----------------------------------------------------------------

    private PveController Controller(ApplicationDbContext db)
    {
        var seasons = new SeasonScoreService(db, Gold(db), new WorldProvisioningService(db, NullLogger<WorldProvisioningService>.Instance), _hub, _log,
            NullLogger<SeasonScoreService>.Instance);
        return new PveController(db, _hub, PveOn(db), seasons, _log, null!, null!, null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, TestIds.Player) }, "test"))
                }
            }
        };
    }

    [Fact]
    public async Task AWonFight_AnswersTheClient_ThroughTheController()
    {
        await RealmAsync();
        await RiftAsync();
        var began = (PveBeginResponse)((OkObjectResult)(await Controller(_db).Begin(_realm, Ask(Breach))).Result!).Value!;
        Assert.Equal((Site(Breach), "world:riftborn", 20), (began.Rift!.SiteId, began.Rift.RegionId, began.Rift.Level));
        Assert.NotNull(began.Rift.Land);
        Assert.NotNull(began.Pay);
        Assert.NotEmpty(began.Drops!);
        await AgeAsync(_db, began.RunId);

        var claimed = (await Controller(_db).Claim(_realm, new PveClaimRequest(began.RunId, Contract, KillCount: 10000))).Result;

        var won = (PveClaimResponse)Assert.IsType<OkObjectResult>(claimed).Value!;
        Assert.Equal(0b001, won.Gate!.Won);
        Assert.Equal((began.Pay!.Experience, began.Pay.Gold), (won.Experience, won.Gold));
    }

    [PostgresFact]
    public async Task TwoDevicesAtOnce_OpenOneFight_AndAreTakenAtTheirWordOnce()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        await using (var seed = scratch.Context())
        {
            await RealmAsync(seed);
            await RiftAsync(seed);
        }

        async Task<ActionResult?> On(Func<PveController, Task<ActionResult?>> ask)
        {
            await using var db = scratch.Context();
            return await ask(Controller(db));
        }

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => On(async c => (await c.Begin(_realm, Ask(Breach))).Result)));

        Guid run;
        await using (var check = scratch.Context())
        {
            run = (await check.PveRuns.SingleAsync()).Id;
            Assert.Single(await check.RiftbornTravellers.ToListAsync());
            await AgeAsync(check, run);
        }

        var claims = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            On(async c => (await c.Claim(_realm, new PveClaimRequest(run, Contract, KillCount: 10000))).Result)));

        var paid = (PveClaimResponse)Assert.Single(claims.OfType<OkObjectResult>()).Value!;
        await using var after = scratch.Context();
        Assert.Equal(1, (await after.RiftbornTravellers.SingleAsync()).GateWon);
        Assert.Equal(paid.Gold, (long)(await after.PlayerGold.SingleAsync(g => g.UserId == TestIds.Player)).SettledGold);
    }
}
