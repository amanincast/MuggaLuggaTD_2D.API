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
/// Trouble in held land (bases B3c, docs/design/bases.md §4.1, §8, Unity repo). What is pinned: the pace online and away, the
/// region's and the kingdom's limits, the replay rolling the same each time, unrest rising and draining, the place opening to the
/// owner alone once settled, a win clearing it, the land's endings, hunts keeping off it, and the letter on return.
/// </summary>
public class TroubleTests : IDisposable
{
    private const string Player = TestIds.Player, Rival = TestIds.Rival, Hero = "hero";

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeGameContent _content = new();
    private DateTime _now = DateTime.UtcNow;
    private Guid _realm;

    public void Dispose() => _db.Dispose();

    private LetterService Letters => new(_db, new FakeHubContext(), NullLogger<LetterService>.Instance, new FakeClock(_now));
    private RegionTendingService Tending => new(_db, null, Letters) { Clock = () => _now };

    private MaterialWalletService Wallet => new(_db, new FakeSessionLog(), NullLogger<MaterialWalletService>.Instance);
    private GoldService Gold => new(_db, new FakeSessionLog(), NullLogger<GoldService>.Instance);
    private TavernService Tavern => new(_db, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<TavernService>.Instance);
    private ItemLedgerService Items => new(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance);
    private WorldPveService Pve => new(_db, _content, Wallet, Gold, Tavern, NullLogger<WorldPveService>.Instance, Items, tending: Tending);

    /// <summary>Four steps from the centre: the seats' band, not the wild middle.</summary>
    private static readonly HexCoord[] Band = { new(4, 0), new(0, 4), new(-4, 0), new(0, -4), new(4, -4), new(-4, 4) };

    private static WorldRegionData Cleansed(string id = "r1", string owner = Player, int at = 0)
    {
        var region = TestWorld.OwnedBy(owner, id, tier: 2);
        region.Hex = Band[at];
        region.RuleSet = WorldRuleSets.Bases;
        region.ClaimedAtUtcTicks = 0;   // held from before any test's clock
        return region;
    }

    private static TendedRegion Tended(WorldRegionData region, TendingState? state = null, DateTime? from = null) => new()
    {
        Region = region,
        Layout = RegionGenerator.Generate(region),
        State = state ?? new TendingState { SettledToUtcTicks = (from ?? T0).Ticks },
        InUse = new List<string>()
    };

    private static readonly DateTime T0 = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private static List<(TendedRegion Region, TroubleStanding Trouble)> Settle(IList<TendedRegion> regions, List<long> arrivals,
        DateTime now, bool online, DateTime? onlineFrom = null) =>
        TroubleRules.Settle("realm", regions, arrivals, onlineFrom ?? (online ? T0 : DateTime.MinValue), online ? now.AddMinutes(10) : DateTime.MinValue, now);

    private async Task RealmAsync(params WorldRegionData[] regions)
    {
        _realm = (await _db.AddInstanceAsync(TestIds.Owner, TestIds.Owner)).Id;
        await _db.AddWorldAsync(_realm, TestWorld.Blob(regions));
        foreach (var user in new[] { Player, Rival })
            await _db.AddPlayerSaveAsync(_realm, user, TestSave.ToJson(TestSave.Roster(TestSave.Character(Hero))));
    }

    private async Task SettleAsync()
    {
        await Tending.SettleIfDueAsync(_realm, Player);
        _db.ChangeTracker.Clear();
    }

    private async Task<string> ForceAsync(string what, string regionId = "r1")
    {
        var said = await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            var world = await realm.LoadMapAsync();
            var answer = await Tending.ForceAsync(_realm, Player, world!, regionId, what, _now);
            await realm.SaveMapAsync(null);
            return answer;
        });
        _db.ChangeTracker.Clear();
        return said;
    }

    private async Task<WorldRegionData> RegionAsync(string id = "r1") => TestWorld.ReadRegion(await _db.ReadWorldAsync(_realm), id);

    private async Task<PveBeginRequest> HereAsync(string siteId)
    {
        var party = await _db.PlayerParties.FirstOrDefaultAsync(p => p.GameInstanceId == _realm && p.UserId == Player);
        if (party == null)
        {
            party = new PlayerParty { GameInstanceId = _realm, UserId = Player, Name = "The Vanguard", CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { Hero }) };
            _db.PlayerParties.Add(party);
        }
        party.State = CompanyState.Idle;
        party.RegionId = SiteSpec.RegionIdOf(siteId);
        party.SiteId = siteId;
        await _db.SaveChangesAsync();
        return new PveBeginRequest(siteId, SharedContract.Version, null, party.Id);
    }

    // ------------------------------------------------ the rules

    [Fact]
    public void TroubleComesAnHourApartOnline_AndTwoHoursApartAway()
    {
        var online = new[] { Tended(Cleansed()) };
        var came = Settle(online, new List<long>(), T0.AddHours(2.5), online: true);
        Assert.Equal(2, came.Count);
        Assert.Equal(T0.AddHours(1), came[0].Trouble.CameAt);
        Assert.Equal(T0.AddHours(2), came[1].Trouble.CameAt);

        var away = new[] { Tended(Cleansed()) };
        Assert.Single(Settle(away, new List<long>(), T0.AddHours(3.9), online: false));
    }

    [Fact]
    public void HoursAwayBeforeComingBackAreNotCountedOnline()
    {
        // Away from T0, back at T0+4h: four hours away bring two, not four.
        var regions = new[] { Tended(Cleansed()) };
        var came = Settle(regions, new List<long>(), T0.AddHours(4.1), online: true, onlineFrom: T0.AddHours(4));
        Assert.Equal(2, came.Count);
    }

    [Fact]
    public void ARegionHoldsAtMostThree_AndTheNextWaitsDue()
    {
        var regions = new[] { Tended(Cleansed()) };
        var came = Settle(regions, new List<long>(), T0.AddHours(10), online: true);
        Assert.Equal(TroubleRules.MostInRegion, came.Count);
        Assert.Equal(TroubleRules.MostInRegion, regions[0].State.Troubles.Count);
        Assert.Equal(3, regions[0].State.Troubles.Select(t => t.SiteId).Distinct().Count());
        Assert.NotEqual(0, regions[0].State.DueSinceUtcTicks);
    }

    [Fact]
    public void TheKingdomTakesAtMostThreeAnHour_OldestDueFirst()
    {
        var regions = Enumerable.Range(1, 5).Select(i =>
        {
            var t = Tended(Cleansed("r" + i, at: i - 1));
            t.State.Progress = 0.99;
            return t;
        }).ToList();
        var arrivals = new List<long>();
        var came = Settle(regions, arrivals, T0.AddMinutes(30), online: true);
        Assert.Equal(TroubleRules.KingdomPerHour, came.Count);
        Assert.Equal(new[] { "r1", "r2", "r3" }, came.Select(c => c.Region.Region.RegionId));
        Assert.Equal(2, regions.Count(r => r.State.DueSinceUtcTicks != 0));

        // An hour on, the two waiting come first.
        var later = Settle(regions, arrivals, T0.AddMinutes(30).AddHours(1), online: true);
        Assert.Equal(new[] { "r4", "r5" }, later.Take(2).Select(c => c.Region.Region.RegionId));
    }

    /// <summary>No hour ever holds more than the kingdom's limit, even with land waiting on it from different times (#39: four could come).</summary>
    [Fact]
    public void TheKingdomsHourIsNeverOverfull()
    {
        var waiting = Tended(Cleansed("r1", at: 0), new TendingState { SettledToUtcTicks = T0.AddMinutes(20).Ticks, Progress = 1 });
        var later = Tended(Cleansed("r2", at: 1), new TendingState { SettledToUtcTicks = T0.AddMinutes(30).Ticks, Progress = 1 });
        var arrivals = new List<long> { T0.Ticks, T0.AddMinutes(5).Ticks, T0.AddMinutes(10).Ticks };

        var came = Settle(new[] { waiting, later }, arrivals, T0.AddMinutes(62), online: true);

        var only = Assert.Single(came);
        Assert.Equal("r1", only.Region.Region.RegionId);
        Assert.Equal(T0.AddHours(1), only.Trouble.CameAt);
    }

    /// <summary>Settled a piece at a time (a read here, the sweep there, a company's step between) or all at once: the same troubles come.</summary>
    [Fact]
    public void ManySettlesGiveWhatOneGives()
    {
        for (int seed = 0; seed < 60; seed++)
        {
            var random = new Random(seed);
            int count = random.Next(1, 7), hours = random.Next(2, 30);
            var progress = Enumerable.Range(0, count).Select(_ => random.NextDouble()).ToList();
            DateTime from = T0.AddMinutes(random.Next(0, 300)), until = from.AddMinutes(random.Next(0, 900));
            List<TendedRegion> Kingdom() => Enumerable.Range(0, count).Select(n =>
                Tended(Cleansed("r" + n, at: n), new TendingState { SettledToUtcTicks = T0.Ticks, Progress = progress[n] })).ToList();

            var end = T0.AddHours(hours);
            var once = Kingdom();
            var atOnce = TroubleRules.Settle("realm", once, new List<long>(), from, until, end);

            var pieces = Kingdom();
            var arrivals = new List<long>();
            var inPieces = new List<(TendedRegion Region, TroubleStanding Trouble)>();
            foreach (var cut in Enumerable.Range(0, random.Next(1, 40)).Select(_ => T0.AddSeconds(random.Next(1, hours * 3600))).OrderBy(t => t).Append(end))
                inPieces.AddRange(TroubleRules.Settle("realm", pieces, arrivals, from, until, cut));

            Assert.Equal(atOnce.Select(c => c.Region.Region.RegionId + c.Trouble.Id + c.Trouble.SiteId + c.Trouble.Kind),
                inPieces.Select(c => c.Region.Region.RegionId + c.Trouble.Id + c.Trouble.SiteId + c.Trouble.Kind));
            foreach (var (a, b) in atOnce.Zip(inPieces))
                Assert.InRange((a.Trouble.CameAt - b.Trouble.CameAt).Duration(), TimeSpan.Zero, TimeSpan.FromMilliseconds(5));
            Assert.All(once.Zip(pieces), x => Assert.Equal(x.First.State.Progress, x.Second.State.Progress, 6));
            Assert.All(atOnce, c => Assert.InRange(atOnce.Count(o => o.Trouble.CameAt <= c.Trouble.CameAt && o.Trouble.CameAt > c.Trouble.CameAt.AddHours(-1)), 1, TroubleRules.KingdomPerHour));
        }
    }

    [Fact]
    public void TheReplayRollsTheSameEachTime()
    {
        var a = new[] { Tended(Cleansed()) };
        var b = new[] { Tended(Cleansed()) };
        var first = Settle(a, new List<long>(), T0.AddHours(3), online: true);
        var second = Settle(b, new List<long>(), T0.AddHours(3), online: true);
        Assert.Equal(first.Select(c => (c.Trouble.SiteId, c.Trouble.Kind, c.Trouble.ArrivesAtUtcTicks)),
            second.Select(c => (c.Trouble.SiteId, c.Trouble.Kind, c.Trouble.ArrivesAtUtcTicks)));

        // In two settles or one, the same.
        var c = new[] { Tended(Cleansed()) };
        var arrivals = new List<long>();
        Settle(c, arrivals, T0.AddHours(1.5), online: true);
        Settle(c, arrivals, T0.AddHours(3), online: true);
        Assert.Equal(a[0].State.Troubles.Select(t => t.SiteId), c[0].State.Troubles.Select(t => t.SiteId));
    }

    [Fact]
    public void LandNotTendedIsReset_AndLandClaimedSinceStartsAgain()
    {
        var region = Cleansed();
        var tended = Tended(region);
        Settle(new[] { tended }, new List<long>(), T0.AddHours(2.5), online: true);
        Assert.NotEmpty(tended.State.Troubles);

        region.Horde = HordeRules.NewHorde(5);
        Settle(new[] { tended }, new List<long>(), T0.AddHours(3), online: true);
        Assert.Empty(tended.State.Troubles);
        Assert.Equal(0, tended.State.Progress);

        region.Horde = null;
        region.ClaimedAtUtcTicks = T0.AddHours(5).Ticks;
        var other = Tended(region, from: T0);
        other.State.Progress = 0.9;
        Settle(new[] { other }, new List<long>(), T0.AddHours(5.5), online: true);
        Assert.Empty(other.State.Troubles);
        Assert.Equal(0.5, other.State.Progress, 3);
    }

    [Fact]
    public void UnrestRisesWhileTroubleStands_AndDrainsWhenItIsGone()
    {
        var state = new TendingState { Unrest = new UnrestAnchor { AtUtcTicks = T0.Ticks } };
        state.Troubles.Add(new TroubleStanding { Id = 1, SiteId = "r1:1", ArrivesAtUtcTicks = T0.AddHours(1).Ticks });
        // On the road it adds nothing; settled, 0.75 an hour.
        Assert.Equal(0, TroubleRules.UnrestAt(state.Unrest, state.Troubles, T0.AddHours(1)), 6);
        Assert.Equal(3, TroubleRules.UnrestAt(state.Unrest, state.Troubles, T0.AddHours(5)), 6);

        Assert.True(TroubleRules.Clear(state, 1, T0.AddHours(5)));
        Assert.Equal(3, state.Unrest.Value, 6);
        Assert.Equal(1, TroubleRules.UnrestAt(state.Unrest, state.Troubles, T0.AddHours(6)), 6);
        Assert.Equal(0, TroubleRules.UnrestAt(state.Unrest, state.Troubles, T0.AddHours(9)), 6);
    }

    [Fact]
    public void ASettledTroubleOpensItsPlaceToTheOwnerAlone()
    {
        var region = Cleansed();
        var place = HuntRules.Places(region, RegionGenerator.Generate(region)).First();
        region.Troubles = new List<TroubleStanding> { new() { Id = 1, SiteId = place.SiteId, ArrivesAtUtcTicks = T0.AddMinutes(20).Ticks } };

        Assert.False(UnrestRules.IsOpen(region, place, Player, null, T0));
        Assert.True(UnrestRules.IsOpen(region, place, Player, null, T0.AddMinutes(20)));
        Assert.False(UnrestRules.IsOpen(region, place, Rival, null, T0.AddMinutes(20)));
        // The auto mode's form leaves trouble out.
        Assert.False(UnrestRules.IsOpen(region, place, null));
    }

    // ------------------------------------------------ the service

    [Fact]
    public async Task HeldLandIsTendedFromNow_ThenTroubleComesAndIsStampedOnTheMap()
    {
        await RealmAsync(Cleansed());
        await SettleAsync();
        var row = await _db.RegionTendings.SingleAsync();
        Assert.Equal(Player, row.OwnerUserId);
        Assert.Null((await RegionAsync()).Troubles);

        _now = _now.AddHours(2.5);
        await SettleAsync();
        var region = await RegionAsync();
        Assert.NotNull(region.Troubles);
        Assert.Single(region.Troubles!);   // away: one in two and a half hours
        Assert.NotNull(region.Unrest);
        Assert.Contains("\"v\":2", (await _db.RegionTendings.SingleAsync()).State);
    }

    [Fact]
    public async Task ARowWrittenByANewerServerIsLeftAlone()
    {
        await RealmAsync(Cleansed());
        await SettleAsync();
        var row = await _db.RegionTendings.SingleAsync();
        row.State = "{\"v\":9,\"s\":{}}";
        row.NextAt = _now.AddHours(-1);
        await _db.SaveChangesAsync();

        _now = _now.AddHours(5);
        await SettleAsync();
        Assert.Equal("{\"v\":9,\"s\":{}}", (await _db.RegionTendings.SingleAsync()).State);

        // Its kingdom too: a newer document, even one this server can't read, is never written back.
        var kingdom = await _db.KingdomTendings.SingleAsync();
        kingdom.Arrivals = "{\"v\":3,\"Recent\":\"a new shape\"}";
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        _now = _now.AddHours(5);
        await SettleAsync();
        Assert.Equal("{\"v\":3,\"Recent\":\"a new shape\"}", (await _db.KingdomTendings.SingleAsync()).Arrivals);
    }

    [Fact]
    public async Task AKingdomLimitSetToNothingStillSettles()
    {
        await RealmAsync(Cleansed(), Cleansed("r2", at: 1));
        var tending = new RegionTendingService(_db, null, Letters,
            Microsoft.Extensions.Options.Options.Create(new TroubleOptions { KingdomPerHour = 0, KingdomPerHourAway = 0 })) { Clock = () => _now };
        await tending.SettleIfDueAsync(_realm, Player);
        _db.ChangeTracker.Clear();
        _now = _now.AddHours(6);
        await tending.SettleIfDueAsync(_realm, Player);
        _db.ChangeTracker.Clear();
        Assert.NotNull((await RegionAsync()).Troubles);
    }

    [Fact]
    public async Task TheOwnerFightsSettledTrouble_ARivalCannot_AndTheWinClearsIt()
    {
        await RealmAsync(Cleansed());
        // Forced ten minutes back, as a fight takes a while.
        _now = DateTime.UtcNow.AddMinutes(-10);
        Assert.Contains("1 standing", await ForceAsync("arrive"));
        var trouble = (await RegionAsync()).Troubles!.Single();

        // On the road it is not open yet.
        var (marching, _) = await Pve.BeginAsync(_realm, Player, await HereAsync(trouble.SiteId));
        Assert.Equal(PveError.SiteClosed, marching.Error);

        await ForceAsync("settle");
        var (rival, _) = await Pve.BeginAsync(_realm, Rival, await HereAsync(trouble.SiteId));
        Assert.False(rival.Succeeded);   // (another's land is closed to them before trouble is asked)

        var (begun, runId) = await Pve.BeginAsync(_realm, Player, await HereAsync(trouble.SiteId));
        Assert.True(begun.Succeeded, begun.Message);
        Assert.Equal(trouble.Level, (await _db.PveRuns.SingleAsync()).FightLevel);
        Assert.Equal(trouble.Level, await Pve.HuntLevelOfAsync(runId));

        (await _db.PveRuns.SingleAsync()).StartedAt = DateTime.UtcNow.AddMinutes(-5);
        await _db.SaveChangesAsync();
        var (claimed, _, world) = await Pve.ClaimAsync(_realm, Player, "p", new PveClaimRequest(runId, SharedContract.Version));
        Assert.True(claimed.Succeeded, claimed.Message);
        _db.ChangeTracker.Clear();

        // The map the claim hands back for saving (the controller saves it) has it gone.
        Assert.Null(TestWorld.ReadRegion(world, "r1").Troubles);
        Assert.Empty(RegionTendingService.ReadState((await _db.RegionTendings.SingleAsync()).State)!.Troubles);
    }

    [Fact]
    public async Task TroubleGoesWhenTheLandChangesHands_OrTheMapStartsOver_OrItsHolderLeaves()
    {
        await RealmAsync(Cleansed());
        await ForceAsync("arrive");

        await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            var world = await realm.LoadMapAsync();
            await RegionTendingService.ChangeHandsAsync(_db, _realm, world, new[] { "r1" });
            await realm.SaveMapAsync(null);
            return 0;
        });
        _db.ChangeTracker.Clear();
        Assert.Empty(await _db.RegionTendings.ToListAsync());
        Assert.Null((await RegionAsync()).Troubles);

        await ForceAsync("arrive");
        await RegionTendingService.ResetRealmAsync(_db, _realm);
        await _db.SaveChangesAsync();
        Assert.Empty(await _db.RegionTendings.ToListAsync());
        Assert.Empty(await _db.KingdomTendings.ToListAsync());

        await ForceAsync("arrive");
        await RegionTendingService.DepartAsync(_db, _realm, Player);
        await _db.SaveChangesAsync();
        Assert.Empty(await _db.RegionTendings.ToListAsync());
    }

    [Fact]
    public async Task HuntsKeepOffTroublesPlaces()
    {
        await RealmAsync(Cleansed());
        await ForceAsync("arrive");
        var trouble = (await RegionAsync()).Troubles!.Single();
        var board = await new HuntService(_db) { Clock = () => _now }.BoardAsync(_realm, Player, "r1");
        Assert.True(board.Succeeded, board.Message);
        Assert.DoesNotContain(board.Board!.Hunts, h => h.SiteId == trouble.SiteId);
    }

    [Fact]
    public async Task TroubleThatCameWhileAwayIsToldOnReturn_Once()
    {
        await RealmAsync(Cleansed());
        await SettleAsync();
        _now = _now.AddHours(2.5);
        await SettleAsync();
        Assert.Empty(await _db.Letters.ToListAsync());

        // Back: seen again, and the next settle tells it.
        await RegionTendingService.SeenAsync(_db, _realm, Player, _now);
        _db.ChangeTracker.Clear();
        await SettleAsync();
        var letter = await _db.Letters.SingleAsync();
        Assert.Equal(nameof(LetterKind.TroubleReport), letter.Kind);
        var report = TroubleReport.Read(letter.Detail)!;
        Assert.Equal((1, 1, 0), (report.Came, report.Standing, report.AtTheWalls));

        await SettleAsync();
        Assert.Single(await _db.Letters.ToListAsync());
    }

    [Fact]
    public async Task PresenceIsStampedOnlyForAMember_AndBeginsAStretchAfterBeingAway()
    {
        await RealmAsync(Cleansed());
        await RegionTendingService.SeenAsync(_db, _realm, "stranger", _now);
        Assert.Empty(await _db.KingdomTendings.ToListAsync());

        await RegionTendingService.SeenAsync(_db, _realm, Player, _now);
        var row = await _db.KingdomTendings.SingleAsync();
        Assert.Equal(_now, row.OnlineSince);

        await RegionTendingService.SeenAsync(_db, _realm, Player, _now.AddMinutes(2));
        Assert.Equal(_now, (await _db.KingdomTendings.SingleAsync()).OnlineSince);
        await RegionTendingService.SeenAsync(_db, _realm, Player, _now.AddMinutes(30));
        Assert.Equal(_now.AddMinutes(30), (await _db.KingdomTendings.SingleAsync()).OnlineSince);
    }
}
