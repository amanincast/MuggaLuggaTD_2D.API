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
/// A faction's siege of a player's base in a bases realm (B11b). What is pinned: who may be besieged and how often, what stays open while the army
/// musters, the holder's one fight at their walls (won, given up, left without a word, run out), the close by the hold and the dice, and what the
/// loser is given back.
/// </summary>
public class FactionSiegeWallsTests : IDisposable
{
    private const string Player = TestIds.Player, Rival = TestIds.Rival, Hero = "hero";

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeGameContent _content = new();
    private readonly FakeSessionLog _log = new();
    private readonly Dice _dice = new();
    private DateTime _now = DateTime.UtcNow.AddHours(-2);   // behind the real clock, which a run's age is read by
    private Guid _realm;

    public void Dispose() => _db.Dispose();

    /// <summary>Always the first choice, and the d20 that is set.</summary>
    private sealed class Dice : Random
    {
        public int D20 { get; set; } = 20;
        public override double NextDouble() => 0;
        public override int Next(int minValue, int maxValue) => maxValue == 21 ? D20 : minValue;
        public override int Next() => 0;
    }

    private LetterService Letters => new(_db, new FakeHubContext(), NullLogger<LetterService>.Instance, new FakeClock(_now));
    private MaterialWalletService Wallet => new(_db, _log, NullLogger<MaterialWalletService>.Instance);
    private GoldService Gold => new(_db, _log, NullLogger<GoldService>.Instance);
    private ItemLedgerService Items => new(_db, _log, NullLogger<ItemLedgerService>.Instance);
    private HiringService Hiring => new(_db, Wallet, Gold, _log) { Clock = () => _now };
    private RegionTendingService Tending => new(_db, null, Letters) { Clock = () => _now };
    private HordeReturnService Hordes => new(_db, _content, _log, NullLogger<HordeReturnService>.Instance, null, Letters, null, new Random(3), Tending);
    private RegionBuildService Builds => new(_db, Wallet, new FakeHubContext(), _log, Hiring, Gold, tending: Tending) { Clock = () => _now };
    private FactionService Factions => new(_db, _log, _content, new WarLogService(_db, new FakeHubContext(), NullLogger<WarLogService>.Instance, new FakeClock(_now), Letters),
        null, new FakeHubContext(), _dice, tending: Tending, wallet: Wallet, letters: Letters);
    private WorldPveService Pve => new(_db, _content, Wallet, Gold, new TavernService(_db, _content, Wallet, Gold, _log, NullLogger<TavernService>.Instance),
        NullLogger<WorldPveService>.Instance, Items, tending: Tending, hordes: Hordes, factions: Factions);

    private static WorldRegionData Land(string id, int q, int r, FactionId faction = FactionId.None, string owner = Player)
    {
        var region = faction == FactionId.None ? TestWorld.OwnedBy(owner, id, tier: 2) : TestWorld.Region(id, q, r, LocationOwnership.Enemy, tier: 2);
        region.Hex = new HexCoord(q, r);
        region.RuleSet = WorldRuleSets.Bases;
        region.ClaimedAtUtcTicks = 0;
        region.Entrenchment = 1;
        if (faction != FactionId.None) region.Faction = faction;
        return region;
    }

    private static BuiltPiece Piece(int id, BuildKind kind) => new()
    {
        Id = id, Kind = kind, X = 40 + (id * 3), Y = 60, Level = 1, PlacedAtUtcTicks = DateTime.UtcNow.AddDays(-9).Ticks,
        Paid = new Dictionary<string, int>(BuildingRules.PriceOf(kind, 0))
    };

    /// <summary>The player's r1 and r2 side by side, the faction's f1 touching both, with strength to besiege either.</summary>
    private async Task RealmAsync(FactionId faction = FactionId.Grimjaw, double strength = 100000, params BuiltPiece[] pieces)
    {
        _realm = (await _db.AddInstanceAsync(TestIds.Owner, TestIds.Owner)).Id;
        await _db.AddWorldAsync(_realm, TestWorld.Blob(new[] { Land("r1", 4, 0), Land("r2", 4, -1), Land("f1", 3, 0, faction) }));
        foreach (var user in new[] { Player, Rival })
            await _db.AddPlayerSaveAsync(_realm, user, TestSave.ToJson(TestSave.Roster(TestSave.Character(Hero, 20))));
        _db.FactionStates.Add(new FactionState { GameInstanceId = _realm, Faction = faction, Strength = strength, SettledAtUtc = _now });
        if (pieces.Length > 0)
            _db.RegionBuilds.Add(new RegionBuild
            {
                GameInstanceId = _realm, RegionId = "r1", OwnerUserId = Player, RegionSeed = (await RegionAsync()).Seed, CreatedAt = _now, UpdatedAt = _now,
                Document = new RegionBuildDocument { NextId = 100, Pieces = pieces.ToList() }.Write()
            });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        await Tending.SettleIfDueAsync(_realm, Player);
        _db.ChangeTracker.Clear();
    }

    private async Task<WorldRegionData> RegionAsync(string id = "r1") => TestWorld.ReadRegion(await _db.ReadWorldAsync(_realm), id);
    private async Task<FactionSiege> SiegeAsync() => await _db.FactionSieges.AsNoTracking().OrderByDescending(s => s.DeclaredAt).FirstAsync();
    private async Task<FactionState> StateAsync(FactionId faction = FactionId.Grimjaw) => await _db.FactionStates.AsNoTracking().SingleAsync(f => f.Faction == faction);
    private Task<List<Letter>> LettersAsync(LetterKind kind) => _db.Letters.AsNoTracking().Where(l => l.Kind == kind.ToString()).ToListAsync();

    /// <summary>A siege of r1 by its own gate, or by hand when the test is of what follows.</summary>
    private async Task<FactionSiege> BesiegedAsync(double march = 60000, string region = "r1", FactionId faction = FactionId.Grimjaw)
    {
        _db.FactionSieges.Add(new FactionSiege
        {
            GameInstanceId = _realm, SeasonNumber = 1, Faction = faction, RegionId = region, DefenderUserId = Player, March = march,
            State = SiegeState.Mustering, DeclaredAt = _now, MusterEndsAt = _now + FactionSiegeRules.Muster
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return await SiegeAsync();
    }

    private async Task<List<string>> TurnAsync(FactionId faction = FactionId.Grimjaw)
    {
        // Not forced: the gate is asked. With dice that always take the first choice a ready faction acts, and what it does is told by its row.
        var done = new List<string>();
        await RealmLock.RunAsync(_db, _realm, async _ => { done = await Factions.ActAsync(_realm, _now, faction, FactionAction.Siege); return 0; });
        _db.ChangeTracker.Clear();
        return done;
    }

    private async Task<List<string>> SettleAsync()
    {
        var done = await Factions.SettleDueSiegesAsync(_realm, _now);
        _db.ChangeTracker.Clear();
        return done;
    }

    private async Task<Guid> CompanyAsync(string userId = Player)
    {
        var party = new PlayerParty
        {
            GameInstanceId = _realm, UserId = userId, Name = "The Vanguard", CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { Hero }),
            State = CompanyState.Idle, RegionId = "r1", SiteId = TestWorld.KeepIn(await RegionAsync())
        };
        _db.PlayerParties.Add(party);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return party.Id;
    }

    private async Task<(PveOutcome Outcome, Guid RunId)> FaceAsync(Guid company, string user = Player)
    {
        var begun = await Pve.BeginFactionSiegeAsync(_realm, user, new PveBeginRequest(FactionSiegeRules.SiteIdOf("r1"), SharedContract.Version, null, company));
        _db.ChangeTracker.Clear();
        return begun;
    }

    private async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimAsync(Guid run)
    {
        var (outcome, response, _) = await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            var claimed = await Pve.ClaimAsync(_realm, Player, "p", new PveClaimRequest(run, SharedContract.Version));
            if (claimed.Outcome.Succeeded) await realm.SaveMapAsync(null);   // as the controller does
            return claimed;
        });
        _db.ChangeTracker.Clear();
        return (outcome, response);
    }

    private async Task GiveUpAsync(Guid run, bool ranOut = false)
    {
        Assert.True((await Pve.AbandonAsync(_realm, Player, new PveAbandonRequest(run, SharedContract.Version, ranOut))).Outcome.Succeeded);
        _db.ChangeTracker.Clear();
    }

    private static async Task<bool> MayAsync(FactionSiegeWallsTests t, string region, Action<WorldRegionData>? change = null)
    {
        var land = await t.RegionAsync(region);
        change?.Invoke(land);
        return FactionSiegeRules.IsBesiegeable(FactionId.Grimjaw, land, t._now);
    }

    // ------------------------------------------------ who may be besieged

    [Fact]
    public async Task LandNeedsNoWearing_ButASeat_ATruce_AndAHordeKeepArmiesOff()
    {
        await RealmAsync();
        Assert.True(await MayAsync(this, "r1"));
        Assert.Equal(100, (await RegionAsync()).Resolve);
        Assert.False(await MayAsync(this, "r1", r => r.IsCapital = true));
        Assert.False(await MayAsync(this, "r1", r => r.ClaimedAtUtcTicks = _now.AddMinutes(-5).Ticks));
        Assert.False(await MayAsync(this, "r1", r => r.Gathering = HordeReturnRules.NewGathering(Player, HordeCause.Uprising, _now)));
    }

    [Fact]
    public async Task APlayerIsBesiegedOnceADay_AndByOneArmyAtATime()
    {
        await RealmAsync();
        Assert.True(await MayBesiegeAsync("r1"));
        await BesiegedAsync();
        Assert.False(await MayBesiegeAsync("r2"));

        _now += FactionSiegeRules.Muster;
        _dice.D20 = 1;
        await SettleAsync();
        Assert.False((await SiegeAsync()).IsLive);
        Assert.False(await MayBesiegeAsync("r2"));
        _now = (await SiegeAsync()).DeclaredAt + FactionSiegeRules.OncePerPlayerIn + TimeSpan.FromMinutes(1);
        Assert.True(await MayBesiegeAsync("r2"));
    }

    [Fact]
    public async Task APlayerWhoIsAway_LosesNoSecondRegion_AndAnArmyAlreadyOnItsWayTurnsBack()
    {
        await RealmAsync();
        await BesiegedAsync();
        // Other land of theirs fell to another player's siege an hour before this one closes.
        _now += FactionSiegeRules.Muster;
        _db.BaseSieges.Add(new BaseSiege
        {
            GameInstanceId = _realm, SeasonNumber = 1, AttackerUserId = Rival, DefenderUserId = Player, RegionId = "r3", State = BaseSiegeState.Won,
            BeganAt = _now.AddHours(-2), HoldEndsAt = _now.AddHours(-1), ResolvedAt = _now.AddHours(-1)
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        await SettleAsync();
        Assert.Equal(SiegeState.Cancelled, (await SiegeAsync()).State);
        Assert.True((await RegionAsync()).IsOwnedByPlayer(Player));
        Assert.False(FactionStrengthRules.IsBloodied((await StateAsync()).BloodiedUntilUtc, _now));

        // Here, they may lose it.
        (await _db.KingdomTendings.SingleAsync(k => k.UserId == Player)).LastSeenAt = _now;
        _db.FactionSieges.Remove(await _db.FactionSieges.SingleAsync());
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        Assert.True(await MayBesiegeAsync("r2"));
    }

    private async Task<bool> MayBesiegeAsync(string region)
    {
        var world = await _db.ReadWorldAsync(_realm);
        var regions = WorldRegionBlob.ReadAllRegions(world);
        var instance = await _db.GameInstances.AsNoTracking().SingleAsync(g => g.Id == _realm);
        return await Factions.MayBesiegeAsync(instance, FactionId.Grimjaw, regions.Single(r => r.RegionId == region), regions, _now, forced: false);
    }

    [Fact]
    public async Task AFactionsTurn_LaysASiege_ToLandNobodyWore()
    {
        await RealmAsync();
        await TurnAsync();
        var siege = await SiegeAsync();
        Assert.Equal((Player, SiegeState.Mustering, _now + FactionSiegeRules.Muster), (siege.DefenderUserId, siege.State, siege.MusterEndsAt));
        Assert.Single(await LettersAsync(LetterKind.SiegeDeclaredOnYou));
    }

    // ------------------------------------------------ while it musters

    [Fact]
    public async Task WhileItMusters_BuildingGoesOn_NothingIsTakenDown_AndNoHordeGathers()
    {
        await RealmAsync(pieces: new[] { Piece(1, BuildKind.ArcherTower), Piece(2, BuildKind.Palisade) });
        await BesiegedAsync();
        var down = await Builds.TakeDownAsync(_realm, Player, "r1", new[] { 1 });
        Assert.Equal(BuildingRules.NothingComesDown, down.Message);
        _db.ChangeTracker.Clear();
        Assert.True((await Builds.MendAsync(_realm, Player, "r1", null)).Message is null or not "Nobody builds with an army at the gate.");
        _db.ChangeTracker.Clear();

        await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            await Tending.ForceAsync(_realm, Player, (await realm.LoadMapAsync())!, "r1", "fill", _now);
            await realm.SaveMapAsync(null);
            return 0;
        });
        _db.ChangeTracker.Clear();
        await Hordes.SweepAsync(_realm, _now);
        _db.ChangeTracker.Clear();
        Assert.Null((await RegionAsync()).Gathering);

        // Only while it is fought over is it closed.
        Assert.True((await FaceAsync(await CompanyAsync())).Outcome.Succeeded);
        Assert.Equal("Nobody builds with an army at the gate.", (await Builds.MendAsync(_realm, Player, "r1", null)).Message);
    }

    // ------------------------------------------------ the fight at the walls

    [Fact]
    public async Task BeatenAtTheWalls_TheArmyIsGone_AndItPaysWhatItShowed_Once()
    {
        await RealmAsync();
        var siege = await BesiegedAsync();
        _now = _now.AddHours(1);
        var (begun, run) = await FaceAsync(await CompanyAsync());
        Assert.True(begun.Succeeded, begun.Message);
        var quoted = await Pve.PayOfAsync(_realm, FactionSiegeRules.SiteIdOf("r1"), null, null, null, null, null);
        Assert.Equal(FactionSiegeRules.Bands(await RegionAsync(), siege.March).Sum(b => b.Size), quoted!.PlannedEnemies);
        Assert.Equal(PveError.RunTooFast, (await ClaimAsync(run)).Outcome.Error);

        _now = _now.AddMinutes(5);
        var (won, paid) = await ClaimAsync(run);
        Assert.True(won.Succeeded, won.Message);
        Assert.Equal((quoted.Experience, quoted.Gold), (paid!.Experience, paid.Gold));
        siege = await SiegeAsync();
        Assert.True(siege.Broken);
        Assert.Equal((SiegeState.Repelled, _now), (siege.State, siege.ResolvedAt));
        var state = await StateAsync();
        Assert.Equal(0, state.Strength);   // the whole march, and it had no more
        Assert.True(FactionStrengthRules.IsBloodied(state.BloodiedUntilUtc, _now));
        Assert.Equal(PveError.RunAlreadyClaimed, (await ClaimAsync(run)).Outcome.Error);
        Assert.Equal(PveError.SiteClosed, (await FaceAsync((await _db.PlayerParties.AsNoTracking().SingleAsync()).Id)).Outcome.Error);
    }

    [Fact]
    public async Task GivenUp_TheLandFallsAtOnce_AndItsLoserIsGivenBackAShare()
    {
        await RealmAsync(pieces: new[] { Piece(1, BuildKind.ArcherTower), Piece(2, BuildKind.ArcherTower) });
        await BesiegedAsync();
        var (_, run) = await FaceAsync(await CompanyAsync());
        _now = _now.AddMinutes(5);
        await GiveUpAsync(run);

        var siege = await SiegeAsync();
        Assert.Equal((SiegeState.Won, _now), (siege.State, siege.ResolvedAt));
        var land = await RegionAsync();
        Assert.Equal((FactionId.Grimjaw, 1, 100), (land.Faction, land.Entrenchment, land.Resolve));
        Assert.True(string.IsNullOrEmpty(land.OwnerUserId));
        Assert.True(SiegeRules.IsUnderTruce(land, _now));
        Assert.Empty(await _db.RegionBuilds.AsNoTracking().Where(b => b.RegionId == "r1").ToListAsync());

        var letter = Assert.Single(await LettersAsync(LetterKind.SiegeResultOnYou));
        var told = SiegeLetter.Read(letter.Detail);
        Assert.Equal((SiegeLetter.Lost, true), (told.Outcome, told.Returned.Count > 0));
        Assert.Contains("The Vanguard", told.Walked);
        var first = told.Returned[0];
        Assert.Equal(first.Quantity, (await _db.PlayerMaterials.AsNoTracking().SingleAsync(m => m.UserId == Player && m.MaterialName == first.Good)).Quantity);
        Assert.Equal(PveError.RunAlreadyClaimed, (await ClaimAsync(run)).Outcome.Error);
    }

    [Fact]
    public async Task LeftWithoutAWord_IsLost_OnceItsTimeToSaySoIsUp_HoweverLongTheMusterHasToGo()
    {
        await RealmAsync();
        await BesiegedAsync();
        var (_, run) = await FaceAsync(await CompanyAsync());
        _now += WallsFight.Hold + TimeSpan.FromMinutes(1);
        Assert.Empty(await SettleAsync());
        _now += WallsFight.WordWithin;
        Assert.Equal(1, await Factions.SettleAllDueSiegesAsync(_now));
        _db.ChangeTracker.Clear();
        Assert.Equal(SiegeState.Won, (await SiegeAsync()).State);
        Assert.NotNull((await _db.PveRuns.AsNoTracking().SingleAsync(r => r.Id == run)).ClaimedAt);
        Assert.Empty(await _db.BloodiedCharacters.AsNoTracking().ToListAsync());   // leaving Bloodies nobody (Mike, 2026-12-21)
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RunOutOfTime_ItIsNeitherWonNorLost_AndTheCloseDecides(bool claimedLate)
    {
        await RealmAsync();
        await BesiegedAsync(march: 1);
        var company = await CompanyAsync();
        var (_, run) = await FaceAsync(company);
        if (claimedLate)
        {
            _now += WallsFight.Hold + TimeSpan.FromMinutes(1);
            Assert.Equal(PveError.SiteClosed, (await ClaimAsync(run)).Outcome.Error);
        }
        else
        {
            _now += WallsFight.Hold - TimeSpan.FromMinutes(1);
            await GiveUpAsync(run, ranOut: true);
        }
        _now += TimeSpan.FromMinutes(30);
        Assert.Empty(await SettleAsync());
        Assert.True((await SiegeAsync()).IsLive);
        // One try only.
        Assert.Equal(PveError.SiteClosed, (await FaceAsync(company)).Outcome.Error);

        _now = (await SiegeAsync()).MusterEndsAt;
        await SettleAsync();
        Assert.Equal(SiegeState.Repelled, (await SiegeAsync()).State);
        Assert.Single(await LettersAsync(LetterKind.SiegeResultOnYou));
    }

    [Fact]
    public async Task BegunAgainAfterItNeverLoaded_LeavingItIsStillLosing()
    {
        await RealmAsync();
        await BesiegedAsync();
        var company = await CompanyAsync();
        var (_, run) = await FaceAsync(company);
        _now = _now.AddSeconds(10);
        await GiveUpAsync(run, ranOut: true);
        Assert.True((await SiegeAsync()).WallsFoughtOut);
        _now = _now.AddSeconds(20);
        var (again, _) = await FaceAsync(company);
        Assert.True(again.Succeeded, again.Message);
        _now += WallsFight.Hold + WallsFight.WordWithin;
        await SettleAsync();
        Assert.Equal(SiegeState.Won, (await SiegeAsync()).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheOldSortiesClaim_IsNoWayToEndAFightAtTheWalls(bool won)
    {
        await RealmAsync();
        var siege = await BesiegedAsync();
        var (_, run) = await FaceAsync(await CompanyAsync());
        _now = _now.AddMinutes(5);
        var (outcome, _) = await Factions.ClaimSortieAsync(_realm, Player, siege.Id, new SiegeAssaultClaimRequest(run, won, SharedContract.Version), _now);
        Assert.Equal(SiegeError.WrongState, outcome.Error);
        _db.ChangeTracker.Clear();
        var after = await SiegeAsync();
        Assert.True(after is { IsLive: true, SortieWon: null });
    }

    [Fact]
    public async Task SaidToHaveRunOut_InTheMiddleOfIt_ItWasLeft()
    {
        await RealmAsync();
        await BesiegedAsync();
        var (_, run) = await FaceAsync(await CompanyAsync());
        _now = _now.AddMinutes(6);
        await GiveUpAsync(run, ranOut: true);
        Assert.Equal(SiegeState.Won, (await SiegeAsync()).State);
    }

    [Fact]
    public async Task AFightBegunJustBeforeTheClose_IsWaitedFor_AndABeginSentAgainIsTheSameOne()
    {
        _now -= FactionSiegeRules.Muster;
        await RealmAsync();
        await BesiegedAsync();
        _now += FactionSiegeRules.Muster - TimeSpan.FromMinutes(1);
        var company = await CompanyAsync();
        Assert.Equal(PveError.SiteClosed, (await FaceAsync(await CompanyAsync(Rival), Rival)).Outcome.Error);
        var (_, first) = await FaceAsync(company);
        _now = _now.AddSeconds(30);
        var (again, run) = await FaceAsync(company);
        Assert.True(again.Succeeded, again.Message);
        _now = _now.AddMinutes(5);
        Assert.Empty(await SettleAsync());
        Assert.False((await ClaimAsync(first)).Outcome.Succeeded);
        Assert.True((await ClaimAsync(run)).Outcome.Succeeded);
        Assert.Equal(SiegeState.Repelled, (await SiegeAsync()).State);
    }

    // ------------------------------------------------ never fought

    [Theory]
    [InlineData(20, SiegeState.Won)]
    [InlineData(1, SiegeState.Repelled)]
    public async Task NeverFought_TheDiceDecideAtTheClose(int d20, SiegeState ends)
    {
        await RealmAsync();
        long hold = HordeReturnRules.Hold(await RegionAsync(), WorldRegionBlob.ReadAllRegions(await _db.ReadWorldAsync(_realm)), 0, _now);
        var siege = await BesiegedAsync(march: Math.Max(RegionHoldCalculator.SiegeGate(hold), hold));
        _now = siege.MusterEndsAt.AddMinutes(1);
        _dice.D20 = d20;
        await SettleAsync();
        siege = await SiegeAsync();
        Assert.Equal((ends, siege.MusterEndsAt, hold, d20), (siege.State, siege.ResolvedAt, siege.FrozenHold!.Value, siege.D20Roll));
        Assert.Equal(ends == SiegeState.Repelled, (await RegionAsync()).IsOwnedByPlayer(Player));
    }

    [Fact]
    public async Task TheCompanyThatGuardsTheLand_CountsInItsHold()
    {
        await RealmAsync();
        await SettleAsync();
        long bare = await HoldAtCloseAsync(guarded: false), guarded = await HoldAtCloseAsync(guarded: true);
        Assert.True(guarded > bare, $"{guarded} > {bare}");
    }

    private async Task<long> HoldAtCloseAsync(bool guarded)
    {
        if (guarded)
        {
            var company = await CompanyAsync();
            await RealmLock.RunAsync(_db, _realm, async realm =>
            {
                WorldRegionBlob.FindRegion(await realm.LoadMapAsync(), "r1")!["GuardId"] = company.ToString();
                await realm.SaveMapAsync(null);
                return 0;
            });
            _db.ChangeTracker.Clear();
        }
        var siege = await BesiegedAsync(march: 1);
        _now = siege.MusterEndsAt;
        await SettleAsync();
        return (await SiegeAsync()).FrozenHold!.Value;
    }

    [Fact]
    public async Task TheDrownedCourtsTide_SendsARaidOnIntoTheNextLand()
    {
        await RealmAsync(FactionId.DrownedCourt);
        await BesiegedAsync(faction: FactionId.DrownedCourt);
        // At once: in eight hours trouble of its own would fill the land beside it.
        await Factions.SettleDueSiegesAsync(_realm, _now, FactionId.DrownedCourt);
        _db.ChangeTracker.Clear();
        Assert.Equal(FactionId.DrownedCourt, (await RegionAsync()).Faction);
        Assert.Contains((await RegionAsync("r2")).Troubles ?? new(), t => t.Faction == FactionId.DrownedCourt);
        Assert.Equal(100, (await RegionAsync("r2")).Resolve);
    }
}
