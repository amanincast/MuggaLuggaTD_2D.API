using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// GUARD (bases B3d, docs/design/bases.md §4.3, §7, §8, Unity repo). What is pinned: one company keeps the land and one of its heroes is
/// its steward, trouble it can take is beaten for free and the rest left to the player, hunts eat, the day is paid once however it is cut,
/// a player's own fight comes first, nobody is garrisoned or taken, and a guard whose land falls walks home Bloodied.
/// </summary>
public class GuardTests : IDisposable
{
    private const string Player = TestIds.Player, Rival = TestIds.Rival;

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeGameContent _content = new();
    private DateTime _now = DateTime.UtcNow;
    private Guid _realm;
    private Guid? _fixedRealm, _fixedParty;
    private Func<double, string, long, bool> _roll = (_, _, _) => true;

    public void Dispose() => _db.Dispose();

    private MaterialWalletService Wallet => new(_db, new FakeSessionLog(), NullLogger<MaterialWalletService>.Instance);
    private GoldService Gold => new(_db, new FakeSessionLog(), NullLogger<GoldService>.Instance);
    private ItemLedgerService Items => new(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance);
    private TavernService Tavern => new(_db, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<TavernService>.Instance);
    private LetterService Letters => new(_db, new FakeHubContext(), NullLogger<LetterService>.Instance, new FakeClock(_now));
    private AutoFightService Auto => new(_db, _content, Wallet, Gold, Items, new FakeSessionLog(),
        NullLogger<AutoFightService>.Instance, letters: Letters) { Clock = () => _now, Roll = _roll, RollRoad = (_, _, _) => null, Dice = new Random(3) };
    private RegionTendingService Tending => new(_db, null, Letters, null, Auto) { Clock = () => _now };
    private GuardService Guards => new(_db, Auto, Tending, new FakeSessionLog(), NullLogger<GuardService>.Instance);
    private WorldPveService Pve => new(_db, _content, Wallet, Gold, Tavern, NullLogger<WorldPveService>.Instance, Items, tending: Tending);

    private static readonly HexCoord[] Band = { new(4, 0), new(3, 1), new(-4, 0), new(0, -4) };

    private static WorldRegionData Land(string id = "r1", string owner = Player, int at = 0, int ruleSet = WorldRuleSets.Bases)
    {
        var region = TestWorld.OwnedBy(owner, id, tier: 2);
        region.Hex = Band[at];
        region.RuleSet = ruleSet;
        region.ClaimedAtUtcTicks = 0;
        return region;
    }

    private async Task RealmAsync(long level, params WorldRegionData[] regions)
    {
        if (_fixedRealm is { } id)
        {
            _db.Users.Add(new ApplicationUser { Id = TestIds.Owner, UserName = TestIds.Owner, DisplayName = TestIds.Owner });
            _db.GameInstances.Add(new GameInstance { Id = id, Name = "Test Realm", OwnerId = TestIds.Owner });
            await _db.SaveChangesAsync();
            _realm = id;
        }
        else _realm = (await _db.AddInstanceAsync(TestIds.Owner, TestIds.Owner)).Id;
        await _db.AddWorldAsync(_realm, TestWorld.Blob(regions));
        await _db.AddPlayerSaveAsync(_realm, Player, TestSave.ToJson(TestSave.Roster(
            Enumerable.Range(1, 6).Select(i => TestSave.Character($"hero-{i}", level + i)).ToArray())));
        await FoodAsync(1000);
    }

    private async Task FoodAsync(int quantity)
    {
        foreach (var good in new[] { ResourceNodeRules.Grain, ResourceNodeRules.Hides })
        {
            var row = await _db.PlayerMaterials.FirstOrDefaultAsync(m => m.GameInstanceId == _realm && m.MaterialName == good);
            if (row == null) _db.PlayerMaterials.Add(row = new PlayerMaterial { GameInstanceId = _realm, UserId = Player, MaterialName = good });
            row.Quantity = quantity;
        }
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private async Task<int> GrainAsync() => (await _db.PlayerMaterials.AsNoTracking()
        .SingleAsync(m => m.GameInstanceId == _realm && m.MaterialName == ResourceNodeRules.Grain)).Quantity;

    private async Task<PlayerParty> CompanyAsync(string at = "r1", string name = "The Vanguard", params int[] heroes)
    {
        var world = await _db.ReadWorldAsync(_realm);
        var keep = TestWorld.KeepIn(TestWorld.ReadRegion(world, at));
        var party = new PlayerParty
        {
            Id = _fixedParty ?? Guid.NewGuid(),
            GameInstanceId = _realm, UserId = Player, Name = name, RegionId = at, SiteId = keep, State = CompanyState.Idle,
            CharacterIdsJson = MarchingArmy.WriteIds((heroes.Length == 0 ? new[] { 1, 2, 3 } : heroes).Select(h => $"hero-{h}").ToList())
        };
        _db.PlayerParties.Add(party);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return party;
    }

    private async Task<AutoOutcome> GuardAsync(PlayerParty party, string region = "r1", string? steward = null)
    {
        var mode = await Guards.SetModeAsync(_realm, Player, party.Id, new AutoModeRequest(true, SharedContract.Version));
        Assert.True(mode.Succeeded, mode.Message);
        _db.ChangeTracker.Clear();
        var outcome = await Guards.OrderAsync(_realm, Player, party.Id, new AutoOrderRequest(AutoOrder.Guard, region, SharedContract.Version, steward));
        _db.ChangeTracker.Clear();
        return outcome;
    }

    private async Task SettleAsync()
    {
        await Tending.SettleIfDueAsync(_realm, Player);
        _db.ChangeTracker.Clear();
    }

    private async Task ForceAsync(string what, string regionId = "r1")
    {
        await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            var world = await realm.LoadMapAsync();
            await Tending.ForceAsync(_realm, Player, world!, regionId, what, _now);
            await realm.SaveMapAsync(null);
            return 0;
        });
        _db.ChangeTracker.Clear();
    }

    private async Task<WorldRegionData> RegionAsync(string id = "r1") => TestWorld.ReadRegion(await _db.ReadWorldAsync(_realm), id);
    private async Task<PlayerParty> ReloadAsync(PlayerParty party) => await _db.PlayerParties.AsNoTracking().SingleAsync(p => p.Id == party.Id);
    private async Task<List<AutoFightReport>> ReportsAsync() => await _db.AutoFightReports.AsNoTracking().OrderBy(r => r.At).ToListAsync();

    // ------------------------------------------------ the rules

    [Fact]
    public void TheNextTroubleIsTheOneStillOnTheRoad_ThenTheNearestSettled()
    {
        var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        TroubleStanding At(int id, int level, double settlesIn) => new() { Id = id, Level = level, SiteId = $"s{id}", ArrivesAtUtcTicks = now.AddMinutes(settlesIn).Ticks };
        TimeSpan? Road(string site) => site == "s4" ? null : TimeSpan.FromMinutes(site == "s1" ? 3 : 1);

        double march = TroubleRules.MarchTime.TotalMinutes;
        var settledFar = At(1, 5, -30);
        var settledNear = At(2, 5, -10);
        var onTheRoad = At(3, 5, march - 1);
        var noWay = At(4, 1, -5);
        var above = At(5, 50, -5);

        Assert.Same(onTheRoad, GuardRules.NextTrouble(new[] { settledFar, settledNear, onTheRoad, noWay, above }, 10, now, Road));
        Assert.Same(settledNear, GuardRules.NextTrouble(new[] { settledFar, settledNear, noWay, above }, 10, now, Road));
        Assert.Null(GuardRules.NextTrouble(new[] { noWay, above }, 10, now, Road));
    }

    [Fact]
    public void AStewardIsTheHeroChosen_ElseTheStrongestHighEnough_ElseNobody()
    {
        var land = Land();
        int needed = StewardRules.LevelFor(land.Tier);
        var levels = new Dictionary<string, int> { ["low"] = needed - 1, ["fit"] = needed, ["best"] = needed + 5 };
        int Level(string id) => levels[id];

        Assert.Equal("fit", GuardRules.StewardOf(land, levels.Keys, "fit", Level));
        Assert.Equal("best", GuardRules.StewardOf(land, levels.Keys, null, Level));
        Assert.Equal("best", GuardRules.StewardOf(land, levels.Keys, "gone", Level));
        Assert.Equal("best", GuardRules.StewardOf(land, levels.Keys, "low", Level));
        Assert.Null(GuardRules.StewardOf(land, new[] { "low" }, "low", Level));
    }

    [Fact]
    public void AHuntAboveTheCompanyIsTakenEasy_OrNotAtAll()
    {
        Assert.Equal(10, GuardRules.HuntLevel(10, 10));
        int above = Enumerable.Range(1, 60).First(l => !AutoFightRules.CanFight(10, l));
        Assert.Equal(HuntRules.LevelOf(above, HuntDifficulty.Easy), GuardRules.HuntLevel(10, above));
        Assert.Null(GuardRules.HuntLevel(10, above + HuntRules.EasyLevelsBelow));
    }

    // ------------------------------------------------ keeping the land

    [Fact]
    public async Task ACompanyAtItsLandGuardsItAtOnce_AndItsHeroIsSteward()
    {
        await RealmAsync(40, Land());
        var party = await CompanyAsync();
        var outcome = await GuardAsync(party);
        Assert.True(outcome.Succeeded, outcome.Message);

        var region = await RegionAsync();
        Assert.True(GuardRules.IsGuardedBy(region, party.Id.ToString()));
        Assert.Equal("hero-3", region.StewardId);
        Assert.True(StewardRules.HasSteward(region));

        // Another hero of it, without losing its place.
        var since = (await ReloadAsync(party)).AutoGuardSince;
        Assert.NotNull(since);
        Assert.True((await GuardAsync(party, steward: "hero-1")).Succeeded);
        Assert.Equal("hero-1", (await RegionAsync()).StewardId);
        Assert.Equal(since, (await ReloadAsync(party)).AutoGuardSince);

        Assert.Equal(AutoError.BadSteward, (await GuardAsync(party, steward: "hero-6")).Error);
    }

    [Fact]
    public async Task AGuardOnItsWayDoesNotKeepTheLandUntilItArrives()
    {
        await RealmAsync(40, Land(), Land("r2", at: 1));
        var party = await CompanyAsync("r2");
        Assert.True((await GuardAsync(party)).Succeeded);

        Assert.False(GuardRules.IsGuarded(await RegionAsync()));
        var arrives = (await ReloadAsync(party)).AutoStepEndsAt!.Value;
        Assert.True((await _db.RegionTendings.AsNoTracking().SingleAsync(t => t.RegionId == "r1")).NextAt <= arrives);

        _now = arrives.AddSeconds(1);
        await Tending.SettleAllDueAsync();
        Assert.True(GuardRules.IsGuardedBy(await RegionAsync(), party.Id.ToString()));
    }

    [Fact]
    public async Task TheFirstToArriveGuards_AndTheNextTakesOverWhenItLeaves()
    {
        await RealmAsync(40, Land());
        var first = await CompanyAsync();
        var second = await CompanyAsync("r1", "The Second", 4, 5);
        await GuardAsync(first);
        _now = _now.AddMinutes(1);
        await GuardAsync(second);
        Assert.True(GuardRules.IsGuardedBy(await RegionAsync(), first.Id.ToString()));

        Assert.True((await Guards.SetModeAsync(_realm, Player, first.Id, new AutoModeRequest(false, SharedContract.Version))).Succeeded);
        _db.ChangeTracker.Clear();
        var region = await RegionAsync();
        Assert.True(GuardRules.IsGuardedBy(region, second.Id.ToString()));
        Assert.Equal("hero-5", region.StewardId);

        Assert.True((await Guards.SetModeAsync(_realm, Player, second.Id, new AutoModeRequest(false, SharedContract.Version))).Succeeded);
        _db.ChangeTracker.Clear();
        region = await RegionAsync();
        Assert.False(GuardRules.IsGuarded(region));
        Assert.Null(region.StewardId);
        Assert.Null((await ReloadAsync(second)).AutoGuardSince);
    }

    [Fact]
    public async Task OrdersAreRefusedByTheRealmsRules()
    {
        await RealmAsync(40, Land(), Land("r2", Rival, 1));
        var party = await CompanyAsync();
        Assert.Equal(AutoError.RegionNotHeld, (await GuardAsync(party, "r2")).Error);
        foreach (var old in new[] { AutoOrder.Roam, AutoOrder.Patrol })
            Assert.Equal(AutoError.WrongOrder, (await Guards.OrderAsync(_realm, Player, party.Id, new AutoOrderRequest(old, "r1", SharedContract.Version))).Error);
    }

    [Fact]
    public async Task ARealmOnTodaysRulesHasNoGuard()
    {
        await RealmAsync(40, Land(ruleSet: WorldRuleSets.Today));
        var party = await CompanyAsync();
        var refused = await GuardAsync(party);
        Assert.Equal(AutoError.WrongOrder, refused.Error);
        Assert.Contains("ROAM or PATROL", refused.Message);
        Assert.True((await Guards.OrderAsync(_realm, Player, party.Id, new AutoOrderRequest(AutoOrder.Patrol, "r1", SharedContract.Version))).Succeeded);
    }

    [Fact]
    public async Task ACompanyStillRoamingInABasesRealmIsHandedBack()
    {
        await RealmAsync(40, Land());
        var party = await CompanyAsync();
        var row = await _db.PlayerParties.SingleAsync();
        (row.AutoMode, row.AutoOrder, row.AutoRegionId, row.AutoSettledAt) = (true, AutoOrder.Roam, "r1", _now);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        _now = _now.AddHours(1);
        await SettleAsync();
        Assert.False((await ReloadAsync(party)).AutoMode);
        Assert.Empty(await ReportsAsync());
    }

    [Fact]
    public async Task NobodyIsGarrisonedInABasesRealm()
    {
        await RealmAsync(40, Land());
        var garrisons = new WorldGarrisonService(_db, _content, Gold, new FakeSessionLog(), NullLogger<WorldGarrisonService>.Instance,
            new WarLogService(_db, new FakeHubContext(), NullLogger<WarLogService>.Instance, new FakeClock()));
        var (outcome, _, _) = await garrisons.SetAsync(_realm, Player,
            new GarrisonRequest(TestWorld.KeepIn(Land()), new List<string> { "hero-1" }, SharedContract.Version));
        Assert.Equal(GarrisonError.NotGarrisonable, outcome.Error);
        Assert.Equal(GuardRules.NoGarrisons, outcome.Message);
    }

    // ------------------------------------------------ its day

    [Fact]
    public async Task TroubleItCanTakeIsBeatenForNothing_AndDrainsFromThen()
    {
        await RealmAsync(60, Land());
        await FoodAsync(0);
        var party = await CompanyAsync();
        await GuardAsync(party);
        await ForceAsync("arrive");
        Assert.Single((await RegionAsync()).Troubles!);

        _now = _now.AddMinutes(45);
        await SettleAsync();
        var report = (await ReportsAsync()).First();
        Assert.NotNull(report.Trouble);
        Assert.True(report.Won);
        Assert.Equal("[]", report.ProvisionsJson);
        Assert.True(report.Gold > 0);
        Assert.Null((await RegionAsync()).Troubles);
    }

    [Fact]
    public async Task AFactionsRaidItsGuardBeats_ChargesTheFactionOnce()
    {
        await RealmAsync(60, Land());
        await FoodAsync(0);
        await GuardAsync(await CompanyAsync());
        _db.FactionStates.Add(new FactionState { GameInstanceId = _realm, Faction = FactionId.Grimjaw, Strength = 1000, SettledAtUtc = _now });
        await _db.SaveChangesAsync();
        await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            var world = await realm.LoadMapAsync();
            Assert.True(await Tending.SendRaidAsync(_realm, Player, world!, "r1", new RaidOrder { Faction = FactionId.Grimjaw, From = -1, Share = 1, March = 400 }));
            await realm.SaveMapAsync(null);
            return 0;
        });
        _db.ChangeTracker.Clear();
        _now = _now.AddMinutes(15);
        await SettleAsync();
        Assert.Null((await RegionAsync()).Troubles);
        var after = await _db.FactionStates.AsNoTracking().SingleAsync();
        Assert.NotNull(after.BloodiedUntilUtc);
        _now = _now.AddMinutes(15);
        await SettleAsync();
        Assert.Equal((after.Strength, after.BloodiedUntilUtc), ((await _db.FactionStates.AsNoTracking().SingleAsync()).Strength, (await _db.FactionStates.AsNoTracking().SingleAsync()).BloodiedUntilUtc));
    }

    [Fact]
    public async Task LosingToTroubleBloodiesIt_AndItTriesAgainOnceRested()
    {
        await RealmAsync(60, Land());
        await FoodAsync(0);
        var party = await CompanyAsync();
        await GuardAsync(party);
        await ForceAsync("arrive");
        _roll = (_, _, _) => false;
        _now = _now.AddMinutes(25);
        await SettleAsync();
        Assert.Contains(await ReportsAsync(), r => r.Trouble != null && !r.Won);
        Assert.NotEmpty((await RegionAsync()).Troubles!);
        Assert.Equal(AutoStatus.Resting, (await ReloadAsync(party)).AutoStatus);
        // Bloodied, it is still the guard and its hero still steward.
        Assert.True(StewardRules.HasSteward(await RegionAsync()));

        _roll = (_, _, _) => true;
        _now = _now.AddHours(1);
        await SettleAsync();
        Assert.Contains(await ReportsAsync(), r => r.Trouble != null && r.Won);
    }

    [Fact]
    public async Task TroubleAboveItIsLeftToThePlayer_AndToldOnce()
    {
        await RealmAsync(0, Land());
        await FoodAsync(0);
        await GuardAsync(await CompanyAsync());
        // They are there as it comes: one that comes while they are away is in the one report (B8a).
        await RegionTendingService.SeenAsync(_db, _realm, Player, _now);
        _db.ChangeTracker.Clear();
        await ForceAsync("arrive");
        _now = _now.AddHours(1);
        await SettleAsync();
        await SettleAsync();

        Assert.NotEmpty((await RegionAsync()).Troubles!);
        Assert.DoesNotContain(await ReportsAsync(), r => r.Trouble != null);
        var letters = await _db.Letters.Where(l => l.Kind == nameof(LetterKind.TroubleAbove)).ToListAsync();
        Assert.Equal(letters.Count, letters.Select(l => l.SubjectId).Distinct().Count());
        Assert.NotEmpty(letters);
    }

    [Fact]
    public async Task TroubleItsGuardHasBeatenIsNoLongerThePlayersToFight()
    {
        await RealmAsync(60, Land());
        await FoodAsync(0);
        await GuardAsync(await CompanyAsync());
        await ForceAsync("arrive");
        var trouble = (await RegionAsync()).Troubles!.Single();
        var mine = await CompanyAsync("r1", "The Second", 4, 5);
        await _db.PlayerParties.Where(p => p.Id == mine.Id).ForEachAsync(p => p.SiteId = trouble.SiteId);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        // Nothing has been read since: beginning the fight is what finds the guard has been.
        _now = _now.AddMinutes(45);
        await Pve.SettleLandAsync(_realm, Player);
        _db.ChangeTracker.Clear();
        var (outcome, _) = await Pve.BeginAsync(_realm, Player, new PveBeginRequest(trouble.SiteId, SharedContract.Version, null, mine.Id));
        Assert.False(outcome.Succeeded);
        Assert.Contains(await ReportsAsync(), r => r.Trouble == trouble.Kind && r.Won);
    }

    [Fact]
    public async Task ClaimingWildLandAsksForAHeroOfACompanyThatGuardsNothing()
    {
        var seat = Land();
        seat.IsCapital = true;
        var wild = TestWorld.Region("r9", 2, 2, tier: 2);
        wild.RuleSet = WorldRuleSets.Bases;
        wild.Horde = HordeRules.NewWildHorde(2);
        wild.Horde.ReclaimedAtUtcTicks = _now.Ticks;
        // Only hero-6 is high enough.
        await RealmAsync(StewardRules.LevelFor(2) - 6, seat, Land("r2", at: 1), wild);
        var strong = await CompanyAsync("r2", "The Strong", 6);
        var weak = await CompanyAsync("r9", "The Weak", 1, 2);
        var claim = new PveBeginRequest(TestWorld.KeepIn(wild), SharedContract.Version, null, weak.Id);

        Assert.True((await GuardAsync(strong, "r2")).Succeeded);
        var (refused, _) = await Pve.BeginAsync(_realm, Player, claim);
        Assert.Contains("a company that guards nothing", refused.Message);
        _db.ChangeTracker.Clear();

        Assert.True((await Guards.SetModeAsync(_realm, Player, strong.Id, new AutoModeRequest(false, SharedContract.Version))).Succeeded);
        _db.ChangeTracker.Clear();
        var (begun, _) = await Pve.BeginAsync(_realm, Player, claim);
        Assert.True(begun.Succeeded, begun.Message);
    }

    [Fact]
    public async Task HuntsEat_LosingOneBloodiesNobody_AndWithNoGrainItStillGuards()
    {
        await RealmAsync(60, Land());
        var party = await CompanyAsync();
        _roll = (_, _, _) => false;
        await GuardAsync(party);
        _now = _now.AddMinutes(50);
        await SettleAsync();
        var hunts = (await ReportsAsync()).Where(r => r.Trouble == null).ToList();
        Assert.NotEmpty(hunts);
        Assert.True(await GrainAsync() <= 1000 - hunts.Count * ProvisionRules.GrainPerFight);
        Assert.Empty(await _db.BloodiedCharacters.ToListAsync());
        Assert.Empty(await _db.RegionHunts.ToListAsync());
        Assert.Empty(await _db.PlayerSiteClears.ToListAsync());

        await FoodAsync(0);
        _now = _now.AddHours(1);
        await SettleAsync();
        Assert.Contains((await ReloadAsync(party)).AutoStatus, new[] { AutoStatus.Patrolling, AutoStatus.Walking, AutoStatus.Fighting, AutoStatus.Resting });
        Assert.True(GuardRules.IsGuarded(await RegionAsync()));
    }

    [Fact]
    public async Task APlayersOwnFightHoldsItsTrouble()
    {
        await RealmAsync(60, Land());
        await FoodAsync(0);
        await GuardAsync(await CompanyAsync());
        await ForceAsync("arrive");
        var trouble = (await RegionAsync()).Troubles!.Single();
        _db.PveRuns.Add(new PveRun { GameInstanceId = _realm, UserId = Player, LocationId = trouble.SiteId, StartedAt = new DateTime(Math.Max(trouble.ArrivesAtUtcTicks, _now.Ticks), DateTimeKind.Utc) });
        await _db.SaveChangesAsync();
        // Nobody could have beaten it before it settled: every fight on the road is lost.
        _roll = (_, _, _) => false;
        _now = new DateTime(trouble.ArrivesAtUtcTicks, DateTimeKind.Utc).AddMinutes(10);
        await SettleAsync();
        Assert.DoesNotContain(await ReportsAsync(), r => r.Trouble != null && r.At >= new DateTime(trouble.ArrivesAtUtcTicks, DateTimeKind.Utc) && r.SiteId == trouble.SiteId);
        Assert.Contains((await RegionAsync()).Troubles!, t => t.Id == trouble.Id);
    }

    public static IEnumerable<object[]> Realms() =>
        from companies in new[] { 1, 2 } from realm in Enumerable.Range(1, 3) select new object[] { companies, realm };

    /// <summary>Three fixed realms: where trouble lands against where a guard is bound for differs in each.</summary>
    [Theory]
    [MemberData(nameof(Realms))]
    public async Task ADayCutIntoManySettlesIsTheSameDay_AndIsPaidOnce(int companies, int number)
    {
        var realm = new Guid(number, 1, 1, new byte[8]);
        var company = new Guid(number, 2, 2, new byte[8]);
        var second = new Guid(number, 3, 3, new byte[8]);
        async Task<(List<string> Reports, int Grain, string Land)> Day(int cuts)
        {
            // The same realm and company each time, so every roll is the same: only the cuts differ.
            using var day = new GuardTests { _fixedRealm = realm, _fixedParty = company, _roll = AutoFightRules.RollWin };
            var begun = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
            day._now = begun;
            await day.RealmAsync(12, Land());
            await day.GuardAsync(await day.CompanyAsync());
            if (companies > 1)
            {
                day._fixedParty = second;
                await day.GuardAsync(await day.CompanyAsync(name: "The Rearguard", heroes: new[] { 4, 5, 6 }));
            }
            for (int i = 1; i <= cuts; i++)
            {
                day._now = begun.AddHours(24.0 * i / cuts);
                await day.SettleAsync();
                await day.SettleAsync();
            }
            var land = await day.RegionAsync();
            return ((await day.ReportsAsync()).Select(r => $"{(r.At - begun).TotalSeconds:F0} {r.SiteId} {r.Trouble} {r.Won}").ToList(),
                await day.GrainAsync(), string.Join(";", land.Troubles?.Select(x => $"{x.Id}@{x.SiteId}") ?? Array.Empty<string>()));
        }

        var once = await Day(1);
        Assert.NotEmpty(once.Reports);
        foreach (int cuts in new[] { 5, 48 })
        {
            var often = await Day(cuts);
            Assert.Equal(once.Reports, often.Reports);
            Assert.Equal(once.Grain, often.Grain);
            Assert.Equal(once.Land, often.Land);
        }
    }

    /// <summary>A company on its way to land in trouble: what its steward gives counts from its arrival, however often anyone looks.</summary>
    [Fact]
    public async Task AStewardOnTheWay_CountsFromItsArrival_HoweverOftenItIsSettled()
    {
        var realm = new Guid(7, 1, 1, new byte[8]);
        var company = new Guid(7, 2, 2, new byte[8]);
        async Task<double> UnrestAsync(int cuts, string? cls)
        {
            using var day = new GuardTests { _fixedRealm = realm, _fixedParty = company };
            var begun = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
            day._now = begun;
            if (cls != null) day._content.RecruitSheets = new[] { new RecruitSheet { Sheet = "TestHero", Class = cls } };
            var land = Land();
            land.StewardNeeded = true;
            await day.RealmAsync(60, land, Land("r2", at: 1));
            await day.ForceAsync("arrive");
            await day.ForceAsync("settle");
            await day.ForceAsync("fill");
            var party = await day.CompanyAsync(at: "r2");
            Assert.True((await day.GuardAsync(party)).Succeeded);
            for (int i = 1; i <= cuts; i++)
            {
                day._now = begun.AddMinutes(90.0 * i / cuts);
                await day.SettleAsync();
            }
            Assert.Contains(await day.ReportsAsync(), r => r.Trouble != null && r.Won);
            return TroubleRules.UnrestAt(await day.RegionAsync(), day._now);
        }

        double calm = await UnrestAsync(1, "cleric");
        Assert.Equal(await UnrestAsync(45, "cleric"), calm, 3);
        Assert.True(calm < await UnrestAsync(1, null));
    }

    [Fact]
    public async Task UnseenForTwoDays_ItGuardsButHuntsNoMoreAndIsPaidNothing()
    {
        await RealmAsync(60, Land());
        await RegionTendingService.SeenAsync(_db, _realm, Player, _now);
        _db.ChangeTracker.Clear();
        await GuardAsync(await CompanyAsync());
        var unpaidFrom = _now + GuardRules.PaidWhileAway;
        for (int i = 0; i < 4; i++)
        {
            _now = _now.AddHours(24);
            await SettleAsync();
        }
        var late = (await ReportsAsync()).Where(r => r.At > unpaidFrom.AddHours(1)).ToList();
        Assert.NotEmpty(late);
        Assert.All(late, r => { Assert.NotNull(r.Trouble); Assert.Equal(0, r.Gold); Assert.Equal(0, r.Experience); Assert.Equal("[]", r.ItemsJson); });
        Assert.True(GuardRules.IsGuarded(await RegionAsync()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ComingBackPaysNothingForTheDaysUnseen(bool settledMeanwhile)
    {
        await RealmAsync(60, Land());
        await RegionTendingService.SeenAsync(_db, _realm, Player, _now);
        _db.ChangeTracker.Clear();
        await GuardAsync(await CompanyAsync());
        var unpaidFrom = _now + GuardRules.PaidWhileAway;
        if (settledMeanwhile)
        {
            _now = _now.AddHours(40);
            await SettleAsync();
            _now = _now.AddHours(30);
        }
        else _now = _now.AddHours(70);
        var back = _now;
        // The requests that bring them back are stamped before the land is read, and they may leave and come again first.
        foreach (int minutes in new[] { 0, 60 })
        {
            _now = back.AddMinutes(minutes);
            await RegionTendingService.SeenAsync(_db, _realm, Player, _now);
            _db.ChangeTracker.Clear();
        }
        await SettleAsync();

        var unseen = (await ReportsAsync()).Where(r => r.At >= unpaidFrom && r.At < back).ToList();
        Assert.NotEmpty(unseen);
        Assert.All(unseen, r => { Assert.Equal(0, r.Gold); Assert.Equal(0, r.Experience); });
        Assert.Contains(await ReportsAsync(), r => r.At < unpaidFrom && r.Gold > 0);

        _now = _now.AddHours(3);
        await SettleAsync();
        Assert.Contains(await ReportsAsync(), r => r.At > back && r.Gold > 0);
    }

    [Fact]
    public async Task WithNoHidesItHuntsWhereNoneAreEaten()
    {
        // A land with both a dungeon and another place to hunt.
        var land = Enumerable.Range(1, 200).Select(seed => { var r = Land(); r.Seed = seed; return r; })
            .First(r => HuntRules.Places(r, RegionGenerator.Generate(r)) is var p && p.Any(s => s.Type == LocationType.Dungeon) && p.Count(s => s.Type != LocationType.Dungeon) > 0);
        await RealmAsync(60, land);
        var hides = await _db.PlayerMaterials.SingleAsync(m => m.GameInstanceId == _realm && m.MaterialName == ResourceNodeRules.Hides);
        hides.Quantity = 0;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        await GuardAsync(await CompanyAsync());
        for (int i = 0; i < 6; i++) { _now = _now.AddHours(1); await SettleAsync(); }

        var layout = RegionGenerator.Generate(await RegionAsync());
        var hunts = (await ReportsAsync()).Where(r => r.Trouble == null && !r.Skirmish).ToList();
        Assert.NotEmpty(hunts);
        Assert.All(hunts, h => Assert.NotEqual(LocationType.Dungeon, layout.FindSite(h.SiteId!)!.Type));
        Assert.Equal(0, (await _db.PlayerMaterials.AsNoTracking().SingleAsync(m => m.Id == hides.Id)).Quantity);
    }

    [Fact]
    public async Task AnotherOrderOnTheWayToAHuntIsNoFreeHunt()
    {
        await RealmAsync(60, Land(), Land("r2", at: 1));
        var party = await CompanyAsync();
        await GuardAsync(party);
        Assert.Equal(AutoStatus.Walking, (await ReloadAsync(party)).AutoStatus);
        Assert.True((await Guards.OrderAsync(_realm, Player, party.Id, new AutoOrderRequest(AutoOrder.Guard, "r2", SharedContract.Version))).Succeeded);
        _db.ChangeTracker.Clear();
        _now = _now.AddHours(8);
        await SettleAsync();

        Assert.DoesNotContain(await ReportsAsync(), r => !r.Skirmish && SiteSpec.RegionIdOf(r.SiteId) == "r1");
        Assert.True(GuardRules.IsGuardedBy(await RegionAsync("r2"), party.Id.ToString()));
        Assert.False(GuardRules.IsGuarded(await RegionAsync()));
    }

    [Fact]
    public async Task AHuntThePlayerOpensLaterDoesNotUndoAFightAlreadyWon()
    {
        async Task<string?> First(Func<GuardTests, Task>? between)
        {
            using var day = new GuardTests { _fixedRealm = Fixed, _fixedParty = Fixed };
            day._now = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
            await day.RealmAsync(60, Land());
            await day.GuardAsync(await day.CompanyAsync());
            day._now = day._now.AddHours(2);
            if (between != null) await between(day);
            await day.SettleAsync();
            return (await day.ReportsAsync()).FirstOrDefault(r => r.Trouble == null)?.SiteId;
        }

        var place = await First(null);
        Assert.NotNull(place);
        Assert.Equal(place, await First(async day =>
        {
            day._db.RegionHunts.Add(new RegionHunt
            {
                GameInstanceId = day._realm, UserId = Player, RegionId = "r1", SiteId = place, State = HuntState.Open, OpenedAt = day._now.AddMinutes(-1)
            });
            await day._db.SaveChangesAsync();
            day._db.ChangeTracker.Clear();
        }));
    }

    private static readonly Guid Fixed = Guid.Parse("7b0c3c86-0c1d-4d3e-9a44-2f6f0d6a1f10");

    [Fact]
    public async Task AnOrderThatChangesNothingLeavesTheMapUnwritten()
    {
        await RealmAsync(60, Land(), Land("r2", Rival, 1));
        var party = await CompanyAsync();
        await GuardAsync(party);
        async Task<DateTime> WrittenAsync() => (await _db.WorldViewGameData.AsNoTracking().SingleAsync(w => w.GameInstanceId == _realm)).UpdatedAt;
        var written = await WrittenAsync();

        var same = new AutoOrderRequest(AutoOrder.Guard, "r1", SharedContract.Version);
        Assert.True((await Guards.OrderAsync(_realm, Player, party.Id, same)).Succeeded);
        Assert.Equal(AutoError.PartyNotFound, (await Guards.OrderAsync(_realm, Player, Guid.NewGuid(), same)).Error);
        Assert.Equal(AutoError.RegionNotHeld, (await Guards.OrderAsync(_realm, Player, party.Id, same with { RegionId = "r2" })).Error);
        Assert.Equal(written, await WrittenAsync());
    }

    [Fact]
    public async Task ANewStewardTakesOfficeAndTheGuardStaysWhereItIs()
    {
        await RealmAsync(60, Land());
        var party = await CompanyAsync();
        await GuardAsync(party);
        var since = (await ReloadAsync(party)).AutoGuardSince;
        _now = _now.AddMinutes(1);
        var outcome = await Guards.OrderAsync(_realm, Player, party.Id, new AutoOrderRequest(AutoOrder.Guard, "r1", SharedContract.Version, "hero-1"));
        _db.ChangeTracker.Clear();
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal("hero-1", (await RegionAsync()).StewardId);
        Assert.Equal(since, (await ReloadAsync(party)).AutoGuardSince);
        // One who is not in the company can't be.
        Assert.Equal(AutoError.BadSteward, (await Guards.OrderAsync(_realm, Player, party.Id,
            new AutoOrderRequest(AutoOrder.Guard, "r1", SharedContract.Version, "hero-6"))).Error);
    }

    [Fact]
    public async Task AGuardWithNothingToDoIsNotDueAtEveryRead()
    {
        await RealmAsync(60, Land());
        var party = await CompanyAsync();
        await GuardAsync(party);
        var row = await _db.PlayerParties.SingleAsync(p => p.Id == party.Id);
        row.AutoStatus = AutoStatus.NobodyFree;
        row.AutoStepEndsAt = null;
        row.AutoSettledAt = _now;
        await _db.SaveChangesAsync();
        Assert.False(await AutoFightService.GuardsDueAsync(_db, _realm, Player, _now.AddSeconds(30)));
        Assert.True(await AutoFightService.GuardsDueAsync(_db, _realm, Player, _now.AddMinutes(1)));
    }

    [Theory]
    [InlineData("{\"RuleSet\":2}", true)]
    [InlineData("{\"RuleSet\": 2, \"Tier\": 1}", true)]
    [InlineData("{\"RuleSet\": 1}", false)]
    [InlineData("{\"RuleSet\": 21}", false)]
    public void ABasesMapIsKnownByItsText_HoweverTheDatabaseSpacesIt(string map, bool bases) =>
        Assert.Equal(bases, WorldRegionBlob.IsBasesText(map));

    [Fact]
    public async Task OnReturnThereIsOneLetterACompany()
    {
        await RealmAsync(60, Land());
        await GuardAsync(await CompanyAsync());
        for (int i = 0; i < 6; i++)
        {
            _now = _now.AddHours(1);
            await SettleAsync();
        }
        Assert.Empty(await _db.Letters.Where(l => l.Kind == nameof(LetterKind.AutoReport)).ToListAsync());

        await RegionTendingService.SeenAsync(_db, _realm, Player, _now);
        _db.ChangeTracker.Clear();
        _now = _now.AddMinutes(21);
        await RegionTendingService.SeenAsync(_db, _realm, Player, _now);
        _db.ChangeTracker.Clear();
        await SettleAsync();
        _now = _now.AddMinutes(21);
        await SettleAsync();
        Assert.Single(await _db.Letters.Where(l => l.Kind == nameof(LetterKind.AutoReport)).ToListAsync());
    }

    // ------------------------------------------------ where it ends

    [Fact]
    public async Task WhenItsLandIsTaken_ItWalksToTheNearestLeftBloodied_AndNobodyIsTaken()
    {
        await RealmAsync(40, Land(), Land("r2", at: 1), Land("r3", at: 2));
        var party = await CompanyAsync();
        await GuardAsync(party);
        await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            var world = await realm.LoadMapAsync();
            WorldRegionBlob.CaptureWrecked(WorldRegionBlob.FindRegion(world, "r1")!, Rival, "Rival", _now);
            await realm.SaveMapAsync(null);
            return 0;
        });
        _db.ChangeTracker.Clear();

        var after = await ReloadAsync(party);
        Assert.False(after.AutoMode);
        Assert.Equal(CompanyState.Travelling, after.State);
        Assert.Equal("r2", SiteSpec.RegionIdOf(after.ToSiteId));
        Assert.Equal(3, await _db.BloodiedCharacters.CountAsync());
        Assert.False(GuardRules.IsGuarded(await RegionAsync()));
        Assert.Contains(await _db.Letters.ToListAsync(), l => l.Kind == nameof(LetterKind.GuardDriven));
    }

    [Fact]
    public async Task WhenAHordeOverrunsIt_TheGuardIsDrivenOffToo()
    {
        await RealmAsync(40, Land());
        var party = await CompanyAsync();
        await GuardAsync(party);
        await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            var world = await realm.LoadMapAsync();
            WorldRegionBlob.Fall(WorldRegionBlob.FindRegion(world, "r1")!, 2, _now);
            await realm.SaveMapAsync(null);
            return 0;
        });
        _db.ChangeTracker.Clear();

        // Its only land: it stays where it stands, and its order is over.
        var after = await ReloadAsync(party);
        Assert.False(after.AutoMode);
        Assert.Equal(CompanyState.Idle, after.State);
        Assert.Null((await RegionAsync()).GuardId);
        Assert.NotNull(GuardRules.WhyNotGuard(await RegionAsync(), Player));
        Assert.False((await Guards.SetModeAsync(_realm, Player, party.Id, new AutoModeRequest(true, SharedContract.Version))).Succeeded);
    }

    [Fact]
    public async Task NoNewTroubleComesToAPlaceAGuardIsBoundFor()
    {
        await RealmAsync(60, Land());
        var party = await CompanyAsync();
        await GuardAsync(party);
        var moves = new List<AutoStatus>();
        // From the keep out to a hunt and back to another: the place it has set out for is held, begun in this settle or before it.
        for (int minute = 0; minute < 40; minute++)
        {
            _now = _now.AddMinutes(1);
            await RealmLock.RunAsync(_db, _realm, async realm =>
            {
                var world = (await realm.LoadMapAsync())!;
                var regions = WorldRegionBlob.ReadAllRegions(world).ToList();
                var land = new TendedRegion
                {
                    Region = regions[0], Layout = RegionGenerator.Generate(regions[0]), InUse = new List<string>(),
                    State = new TendingState { SettledToUtcTicks = _now.Ticks, Unrest = new UnrestAnchor { AtUtcTicks = _now.Ticks } }
                };
                var timeline = new TroubleTimeline(_realm.ToString(), new List<TendedRegion> { land }, new List<long>(), _now, _now, _now, 3, 2);
                var day = await Auto.PlayGuardsAsync(_realm, Player, world, regions, new[] { land }, timeline, _now, new KingdomTending { LastSeenAt = _now });
                var guard = day.Guards.Single();
                moves.Add(guard.AutoStatus);
                if (guard.AutoStatus is AutoStatus.Walking or AutoStatus.Fighting) Assert.Equal(new[] { guard.AutoTargetSiteId }, land.InUse);
                else Assert.Empty(land.InUse);
                return 0;
            });
            _db.ChangeTracker.Clear();
        }
        Assert.Contains(AutoStatus.Walking, moves);
        Assert.Contains(AutoStatus.Fighting, moves);
    }

    /// <summary>Timed, so it runs with nothing beside it.</summary>
    [Collection(Alone)]
    public class Pace
    {
        [Fact]
        public async Task TwelveCompaniesAwayTwoDaysSettleInTime()
        {
            using var day = new GuardTests();
            var lands = Enumerable.Range(0, 4).Select(i => Land($"r{i + 1}", at: i)).ToArray();
            await day.RealmAsync(60, lands);
            var save = TestSave.Roster(Enumerable.Range(1, 36).Select(i => TestSave.Character($"hero-{i}", 60)).ToArray());
            var row = await day._db.PlayerGameData.FirstAsync(d => d.UserId == Player);
            row.GameData = TestSave.ToJson(save);
            await day._db.SaveChangesAsync();
            for (int c = 0; c < 12; c++)
                Assert.True((await day.GuardAsync(await day.CompanyAsync($"r{c % 4 + 1}", $"Company {c}", c * 3 + 1, c * 3 + 2, c * 3 + 3), $"r{c % 4 + 1}")).Succeeded);
            await day.FoodAsync(100000);
            day._now = day._now.AddHours(48);
            var clock = Stopwatch.StartNew();
            await day.SettleAsync();
            clock.Stop();
            Assert.True((await day.ReportsAsync()).Count > 500);
            // Others wait 10 s for the realm at most.
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(6), $"took {clock.Elapsed}");
        }
    }

    public const string Alone = "Timed alone";

    [CollectionDefinition(Alone, DisableParallelization = true)]
    public class AloneCollection { }
}
