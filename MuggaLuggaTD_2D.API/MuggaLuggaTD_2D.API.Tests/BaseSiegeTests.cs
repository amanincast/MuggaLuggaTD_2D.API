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
/// Sieges between players (bases B10a). What is pinned: a siege is paid for once and frozen as it began, its price and its numbers are the server's,
/// every way it can end leaves the row, the land, the wallet and the heroes as they should be, and nobody is besieged twice or asleep.
/// </summary>
public class BaseSiegeTests : IDisposable
{
    private const string Attacker = TestIds.Player, Holder = TestIds.Rival;
    private const int Rich = 100_000;

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeHubContext _hub = new();
    private DateTime _now = DateTime.UtcNow.AddHours(-6);
    private Guid _realm, _company;

    public void Dispose() => _db.Dispose();

    private static BaseSiegeService Sieges(ApplicationDbContext db, FakeHubContext hub, Func<DateTime> now)
    {
        var log = new FakeSessionLog();
        var wallet = new MaterialWalletService(db, log, NullLogger<MaterialWalletService>.Instance);
        var gold = new GoldService(db, log, NullLogger<GoldService>.Instance);
        var letters = new LetterService(db, hub, NullLogger<LetterService>.Instance, new FakeClock(now()));
        return new BaseSiegeService(db, new FakeGameContent(), wallet, gold, new HiringService(db, wallet, gold, log) { Clock = now },
            new RegionTendingService(db, null, letters) { Clock = now }, letters, hub, log, NullLogger<BaseSiegeService>.Instance) { Clock = now };
    }

    private BaseSiegeService Service => Sieges(_db, _hub, () => _now);

    private static WorldRegionData Land(string owner, string id, int q, int r, bool seat = false)
    {
        var region = TestWorld.OwnedBy(owner, id, tier: 1);
        region.Hex = new HexCoord(q, r);
        region.RuleSet = WorldRuleSets.Bases;
        region.ClaimedAtUtcTicks = 0;
        region.IsCapital = seat;
        return region;
    }

    private static BuiltPiece Piece(int id, BuildKind kind) => new()
    {
        Id = id, Kind = kind, X = 40 + (id * 3), Y = 60, Level = 1, PlacedAtUtcTicks = DateTime.UtcNow.AddDays(-9).Ticks,
        Paid = new Dictionary<string, int> { [ResourceNodeRules.Timber] = 40 }
    };

    private static BuiltPiece[] Base() => new[] { Piece(1, BuildKind.ArcherTower), Piece(2, BuildKind.Palisade), Piece(3, BuildKind.Farm), Piece(4, BuildKind.Palisade) };

    /// <summary>The attacker's seat r0, the holder's r1 (guarded) and r2 beside it, and the holder's seat r9 far off.</summary>
    private static async Task<(Guid Realm, Guid Company)> SeedAsync(ApplicationDbContext db, DateTime now)
    {
        var regions = new[] { Land(Attacker, "r0", 0, 0, seat: true), Land(Holder, "r1", 1, 0), Land(Holder, "r2", 0, 1), Land(Holder, "r9", 7, 0, seat: true) };
        var pieces = Base();
        TroubleStrikes.Restamp(regions[1], pieces, now);
        var guard = new PlayerParty { UserId = Holder, Name = "The Wardens", CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { "g1", "g2" }), State = CompanyState.Idle, RegionId = "r1", SiteId = TestWorld.KeepIn(regions[1]) };
        regions[1].GuardId = guard.Id.ToString();

        var realm = guard.GameInstanceId = (await db.AddInstanceAsync()).Id;
        db.Users.AddRange(new ApplicationUser { Id = Attacker, UserName = "att", DisplayName = "Ann" }, new ApplicationUser { Id = Holder, UserName = "hol", DisplayName = "Hob" });
        var blob = TestWorld.Blob(regions);
        var node = WorldRegionBlob.FindRegion(blob, "r1")!;
        node["GuardId"] = guard.Id.ToString();
        WorldRegionBlob.SetBuilt(node, regions[1].Built, regions[1].Toughened);
        await db.AddWorldAsync(realm, blob);
        await db.AddPlayerSaveAsync(realm, Attacker, TestSave.ToJson(TestSave.Roster(TestSave.Character("a1", 60), TestSave.Character("a2", 60), TestSave.Character("a3", 60), TestSave.Character("a4", 60))));
        await db.AddPlayerSaveAsync(realm, Holder, TestSave.ToJson(TestSave.Roster(TestSave.Character("g1", 9), TestSave.Character("g2", 7))));
        var company = new PlayerParty { GameInstanceId = realm, UserId = Attacker, Name = "The Vanguard", CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { "a1", "a2", "a3", "a4" }), State = CompanyState.Idle, RegionId = "r0", SiteId = TestWorld.KeepIn(regions[0]) };
        db.PlayerParties.AddRange(guard, company);
        db.RegionBuilds.Add(new RegionBuild
        {
            GameInstanceId = realm, RegionId = "r1", OwnerUserId = Holder, RegionSeed = regions[1].Seed, CreatedAt = now, UpdatedAt = now,
            Document = new RegionBuildDocument { NextId = 100, Pieces = pieces.ToList() }.Write()
        });
        db.PlayerGold.Add(new PlayerGold { GameInstanceId = realm, UserId = Attacker, SettledGold = Rich, LastSettledAt = DateTime.UtcNow });
        foreach (var (good, _) in SiegeSupplyRules.Rates)
            db.PlayerMaterials.Add(new PlayerMaterial { GameInstanceId = realm, UserId = Attacker, MaterialName = good, Quantity = Rich });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (realm, company.Id);
    }

    private async Task SetUpAsync() => (_realm, _company) = await SeedAsync(_db, _now);

    private async Task<SiegeAnswer<BaseSiegeRunDto>> BeginAsync(string region = "r1", string request = "one")
    {
        var begun = await Service.BeginAsync(_realm, Attacker, new BaseSiegeBeginRequest(region, _company, request, SharedContract.Version));
        _db.ChangeTracker.Clear();
        return begun;
    }

    private async Task<BaseSiegeRunDto> BegunAsync(string region = "r1", string request = "one")
    {
        var begun = await BeginAsync(region, request);
        Assert.True(begun.Ok, begun.Message);
        return begun.Value!;
    }

    private async Task<BaseSiegeResultDto> ClaimAsync(Guid siege, bool won, params int[] broken)
    {
        var told = await Service.ClaimAsync(_realm, Attacker, siege, new BaseSiegeClaimRequest(won, broken.ToList()));
        _db.ChangeTracker.Clear();
        Assert.True(told.Ok, told.Message);
        return told.Value!;
    }

    private async Task<BaseSiegeQuoteDto> QuoteAsync(string region = "r1")
    {
        var quote = await Service.QuoteAsync(_realm, Attacker, region, _company);
        _db.ChangeTracker.Clear();
        return quote.Value!;
    }

    private async Task ChangeWorldAsync(Action<System.Text.Json.Nodes.JsonNode> change)
    {
        await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            change((await realm.LoadMapAsync())!);
            await realm.SaveMapAsync(null);
            return 0;
        });
        _db.ChangeTracker.Clear();
    }

    private async Task SweepAsync()
    {
        await Service.SweepAsync();
        _db.ChangeTracker.Clear();
    }

    private async Task<WorldRegionData> RegionAsync(string id = "r1") => TestWorld.ReadRegion(await _db.ReadWorldAsync(_realm), id);
    private Task<BaseSiege> RowAsync() => _db.BaseSieges.AsNoTracking().OrderByDescending(s => s.BeganAt).FirstAsync();
    private async Task<int[]> BrokenAsync() => RegionBuildDocument.Read((await _db.RegionBuilds.AsNoTracking().SingleAsync()).Document).Pieces.Where(p => p.IsBroken).Select(p => p.Id).ToArray();
    private async Task<(double Gold, int Timber)> PurseAsync() => ((await _db.PlayerGold.AsNoTracking().SingleAsync(g => g.UserId == Attacker)).SettledGold,
        (await _db.PlayerMaterials.AsNoTracking().SingleAsync(m => m.UserId == Attacker && m.MaterialName == ResourceNodeRules.Timber)).Quantity);
    private Task<int> BloodiedAsync() => _db.BloodiedCharacters.AsNoTracking().CountAsync(b => b.UserId == Attacker);

    // ------------------------------------------------ begun

    [Fact]
    public async Task ItIsPaidForAsQuoted_FrozenWithItsGuard_AndEveryoneIsTold()
    {
        await SetUpAsync();
        var quote = await QuoteAsync();
        Assert.Null(quote.Refusal);
        Assert.True(quote.Strength > 0 && quote.Power >= quote.PowerNeeded);
        Assert.Equal(Rich, (await PurseAsync()).Gold, 0);

        var run = await BegunAsync();
        Assert.Equal((Rich - quote.Gold, Rich - quote.Goods.Single(g => g.Good == ResourceNodeRules.Timber).Quantity), ((long)(await PurseAsync()).Gold, (await PurseAsync()).Timber));
        Assert.Equal(new[] { 1, 2, 4 }, run.Pieces.Select(p => p.Id));   // a farm isn't in the fight
        Assert.Equal(("The Wardens", "Hob", quote.Side), (run.GuardName, run.OwnerName, (RegionSide?)run.Side));
        Assert.Equal(new[] { "g1", "g2" }, run.Guards.Select(g => g.Hero.Id));
        Assert.Equal(DefenceRules.FightLevel(1, 9), run.Level);

        var list = await Service.ListAsync(_realm);
        Assert.Equal(("r1", "Ann"), list.Live.Select(s => (s.RegionId, s.AttackerName)).Single());
        Assert.Contains(BaseSiegeService.ChangedEvent, _hub.MethodsSentTo(_realm));
        var letter = await _db.Letters.AsNoTracking().SingleAsync();
        Assert.Equal((Holder, nameof(LetterKind.BaseBesieged), "r1"), (letter.UserId, letter.Kind, letter.RegionId));
        Assert.Contains("a1", await MarchingArmy.SiegeLockedIdsAsync(_db, _realm, Attacker));
        Assert.True(await FactionService.IsBesiegedAsync(_db, _realm, "r1"));
    }

    [Fact]
    public async Task ABeginSentAgain_IsTheSameSiege_ForAMinute()
    {
        await SetUpAsync();
        var first = await BegunAsync();
        var purse = await PurseAsync();
        _now = _now.AddSeconds(30);
        Assert.Equal(first.SiegeId, (await BegunAsync()).SiegeId);
        Assert.Equal(purse, await PurseAsync());
        _now = _now.AddSeconds(31);
        Assert.False((await BeginAsync()).Ok);
        Assert.False((await BeginAsync(request: "two")).Ok);   // one at a time
        Assert.Equal(1, await _db.BaseSieges.CountAsync());
    }

    [Fact]
    public async Task OneThatCannotBePaidFor_CostsNothing()
    {
        await SetUpAsync();
        (await _db.PlayerMaterials.SingleAsync(m => m.MaterialName == ResourceNodeRules.Ore)).Quantity = 0;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        Assert.False((await BeginAsync()).Ok);
        Assert.Equal((Rich, Rich), ((int)(await PurseAsync()).Gold, (await PurseAsync()).Timber));
        Assert.Empty(await _db.BaseSieges.ToListAsync());
    }

    [Fact]
    public async Task OnlyOnesOwnCompany_AtRestBesideTheLand_MayGo()
    {
        await SetUpAsync();
        var mine = _company;
        _company = (await _db.PlayerParties.AsNoTracking().SingleAsync(p => p.UserId == Holder)).Id;
        Assert.NotNull((await QuoteAsync()).Refusal);
        _company = mine;
        var far = await QuoteAsync("r9");
        Assert.NotNull(far.Refusal);
        Assert.Equal((0L, 0.0), (far.Strength, far.Power));   // what can't be besieged doesn't say how strong it is
        (await _db.PlayerParties.SingleAsync(p => p.Id == mine)).AutoMode = true;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        Assert.NotNull((await QuoteAsync()).Refusal);
    }

    // ------------------------------------------------ over

    [Fact]
    public async Task Won_ChangesNoLandYet_AndAWinToldTooSoonWaits()
    {
        await SetUpAsync();
        var run = await BegunAsync();
        _now = _now.AddSeconds(40);
        var early = await ClaimAsync(run.SiegeId, true, 1);
        Assert.Equal(("Live", (DateTime?)run.WinFrom), (early.State, early.AskAgainAt));
        _now = run.WinFrom;
        var won = await ClaimAsync(run.SiegeId, true, 1);
        Assert.Equal("Won", won.State);
        Assert.True((await RegionAsync()).IsOwnedByPlayer(Holder));
        Assert.Null(won.ShieldUntil);
        Assert.Equal(0, await BloodiedAsync());
        Assert.Equal("Won", (await ClaimAsync(run.SiegeId, false)).State);   // told once
        Assert.Empty(await MarchingArmy.SiegeLockedIdsAsync(_db, _realm, Attacker));
    }

    [Fact]
    public async Task Held_BreaksWhatFell_OnTheRowAndTheMap_ShieldsTheLand_AndBloodiesTheAttackers()
    {
        await SetUpAsync();
        int built = (await RegionAsync()).Built;
        var run = await BegunAsync();
        _now = _now.AddMinutes(14);
        var held = await ClaimAsync(run.SiegeId, false, 2, 3, 1, 77);
        Assert.Equal("Held", held.State);
        Assert.Contains(2, held.BrokenPieceIds);
        Assert.DoesNotContain(3, held.BrokenPieceIds);
        Assert.Equal(held.BrokenPieceIds.OrderBy(i => i), await BrokenAsync());
        Assert.True((await RegionAsync()).Built < built);
        Assert.Equal(_now + BaseSiegeRules.Shield, held.ShieldUntil);
        Assert.Equal(4, await BloodiedAsync());
        Assert.Equal(("r1", held.ShieldUntil), (await Service.ListAsync(_realm)).Shields.Select(s => (s.RegionId, (DateTime?)s.Until)).Single());

        Assert.Contains("held against a siege", (await QuoteAsync()).Refusal);
        var next = await QuoteAsync("r2");
        Assert.Equal(4, next.Resting.Count);
        Assert.Contains("besieged lately", next.Refusal);
    }

    [Fact]
    public async Task UnheardOf_ItLapses_AsOfItsHoldsEnd_AndBreaksNothing()
    {
        await SetUpAsync();
        var run = await BegunAsync();
        await SweepAsync();
        Assert.Equal(BaseSiegeState.Live, (await RowAsync()).State);
        _now = _now.AddHours(1);
        await SweepAsync();
        var row = await RowAsync();
        Assert.Equal((BaseSiegeState.Lapsed, run.HoldEndsAt, run.HoldEndsAt + BaseSiegeRules.Shield), (row.State, row.ResolvedAt!.Value, row.ShieldUntil!.Value));
        Assert.Empty(await BrokenAsync());
        Assert.Equal("Lapsed", (await ClaimAsync(run.SiegeId, true, 1, 2)).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LandLostAnotherWay_CallsItOff_AndPaysItBackOnce(bool toAHorde)
    {
        await SetUpAsync();
        var run = await BegunAsync();
        _now = _now.AddMinutes(5);
        await ChangeWorldAsync(world =>
        {
            var node = WorldRegionBlob.FindRegion(world, "r1")!;
            if (toAHorde) WorldRegionBlob.Fall(node, 1, _now);
            else WorldRegionBlob.Abandon(node, 1);
        });
        Assert.Equal(BaseSiegeState.CalledOff, (await RowAsync()).State);
        Assert.Equal("CalledOff", (await ClaimAsync(run.SiegeId, true, 1)).State);
        await SweepAsync();
        await SweepAsync();
        Assert.Equal((Rich, Rich), ((int)(await PurseAsync()).Gold, (await PurseAsync()).Timber));
        Assert.Empty(await _db.BaseSiegeHeroes.ToListAsync());
        Assert.Equal(0, await BloodiedAsync());
    }

    [Fact]
    public async Task AnAbsentHolder_LosesOneRegionInEightHours_APresentOneMayLoseMore()
    {
        await SetUpAsync();
        var run = await BegunAsync();
        _now = _now.AddMinutes(10);
        Assert.Equal("Won", (await ClaimAsync(run.SiegeId, true)).State);
        _now = _now.AddHours(5);
        Assert.Contains("is away", (await QuoteAsync("r2")).Refusal);

        var seen = await _db.KingdomTendings.SingleOrDefaultAsync(k => k.UserId == Holder);
        if (seen == null) _db.KingdomTendings.Add(seen = new KingdomTending { GameInstanceId = _realm, UserId = Holder });
        seen.LastSeenAt = _now.AddMinutes(-1);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        Assert.Null((await QuoteAsync("r2")).Refusal);
        _now = _now.AddHours(3);
        Assert.Null((await QuoteAsync("r2")).Refusal);
    }

    [Fact]
    public async Task AnAttackerWhoLeavesTheRealm_LosesIt_ForNothingBack()
    {
        await SetUpAsync();
        await BegunAsync();
        var leaving = new RealmDepartureService(_db, new FakeSessionLog(), new GoldService(_db, new FakeSessionLog(), NullLogger<GoldService>.Instance), _hub);
        Assert.Equal(RealmLeaveOutcome.Left, await leaving.LeaveAsync(_realm, Attacker));
        _db.ChangeTracker.Clear();
        var row = await RowAsync();
        Assert.Equal((BaseSiegeState.Held, false), (row.State, row.RefundDue));
        Assert.NotNull(row.ShieldUntil);
    }

    [Fact]
    public async Task AHolderWhoLeavesTheRealm_CallsItOff()
    {
        await SetUpAsync();
        await BegunAsync();
        var leaving = new RealmDepartureService(_db, new FakeSessionLog(), new GoldService(_db, new FakeSessionLog(), NullLogger<GoldService>.Instance), _hub);
        Assert.Equal(RealmLeaveOutcome.Left, await leaving.LeaveAsync(_realm, Holder));
        _db.ChangeTracker.Clear();
        await SweepAsync();
        Assert.Equal(BaseSiegeState.CalledOff, (await RowAsync()).State);
        Assert.Equal(Rich, (int)(await PurseAsync()).Gold);
    }

    // ------------------------------------------------ two at once, on real rows

    [PostgresFact]
    public async Task BegunTwiceAtOnce_OneSiegeIsPaidFor_AndItsFrozenBaseReadsBack()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm, company;
        await using (var db = scratch.Context()) (realm, company) = await SeedAsync(db, _now);

        async Task<SiegeAnswer<BaseSiegeRunDto>> Begin(string request)
        {
            await using var db = scratch.Context();
            return await Sieges(db, new FakeHubContext(), () => _now).BeginAsync(realm, Attacker, new BaseSiegeBeginRequest("r1", company, request, SharedContract.Version));
        }
        var begun = await Task.WhenAll(new[] { "one", "one", "two", "three" }.Select(r => Task.Run(() => Begin(r))));
        Assert.Contains(begun, b => b.Ok);
        Assert.Single(begun.Where(b => b.Ok).Select(b => b.Value!.SiegeId).Distinct());

        await using var check = scratch.Context();
        var siege = await check.BaseSieges.SingleAsync();
        Assert.Equal(Rich - siege.PriceGold, (long)(await check.PlayerGold.SingleAsync(g => g.UserId == Attacker)).SettledGold);
        var frozen = FrozenBase.Read(siege.Frozen);
        Assert.Equal((3, 2), (frozen.Pieces.Count, frozen.Guards.Count));
        Assert.Equal(4, await check.BaseSiegeHeroes.CountAsync());
    }

    [PostgresFact]
    public async Task ToldTwiceAtOnce_ItEndsOnce()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm, company, siege;
        await using (var db = scratch.Context()) (realm, company) = await SeedAsync(db, _now);
        await using (var db = scratch.Context())
            siege = (await Sieges(db, _hub, () => _now).BeginAsync(realm, Attacker, new BaseSiegeBeginRequest("r1", company, "one", SharedContract.Version))).Value!.SiegeId;
        _now = _now.AddMinutes(10);

        var told = await Task.WhenAll(new[] { true, false, true, false }.Select(won => Task.Run(async () =>
        {
            await using var db = scratch.Context();
            return (await Sieges(db, new FakeHubContext(), () => _now).ClaimAsync(realm, Attacker, siege, new BaseSiegeClaimRequest(won, new List<int> { 2 }))).Value!.State;
        })));
        Assert.Single(told.Distinct());
        Assert.NotEqual("Live", told[0]);
    }
}
