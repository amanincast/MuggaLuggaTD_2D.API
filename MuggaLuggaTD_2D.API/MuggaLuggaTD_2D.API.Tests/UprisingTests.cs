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
/// Uprisings (bases B8b, docs/design/bases.md §4.4, Unity repo). What is pinned: unrest gathers the horde and calls it off, the full eight
/// hours, the seat that is struck and never falls, what a horde that wins breaks on the row and the map together, and the holder's one fight at the
/// walls: won, lost, run out, and never tried twice.
/// </summary>
public class UprisingTests : IDisposable
{
    private const string Player = TestIds.Player, Rival = TestIds.Rival, Hero = "hero";
    private static readonly DateTime T0 = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeGameContent _content = new();
    private readonly FakeSessionLog _log = new();
    private DateTime _now = DateTime.UtcNow.AddHours(-6);
    private Guid _realm;

    public void Dispose() => _db.Dispose();

    private LetterService Letters => new(_db, new FakeHubContext(), NullLogger<LetterService>.Instance, new FakeClock(_now));
    private MaterialWalletService Wallet => new(_db, _log, NullLogger<MaterialWalletService>.Instance);
    private GoldService Gold => new(_db, _log, NullLogger<GoldService>.Instance);
    private ItemLedgerService Items => new(_db, _log, NullLogger<ItemLedgerService>.Instance);
    private HiringService Hiring => new(_db, Wallet, Gold, _log) { Clock = () => _now };
    private RegionTendingService Tending => new(_db, null, Letters) { Clock = () => _now };
    private HordeReturnService Hordes => new(_db, _content, _log, NullLogger<HordeReturnService>.Instance, null, Letters, null, new Random(3), Tending);
    private RegionBuildService Builds => new(_db, Wallet, new FakeHubContext(), _log, Hiring, Gold, tending: Tending) { Clock = () => _now };
    private WorldPveService Pve => new(_db, _content, Wallet, Gold, new TavernService(_db, _content, Wallet, Gold, _log, NullLogger<TavernService>.Instance),
        NullLogger<WorldPveService>.Instance, Items, tending: Tending, hordes: Hordes);

    private static WorldRegionData Land(string id = "r1", bool seat = false, double unrest = 0, int at = 0)
    {
        var region = TestWorld.OwnedBy(Player, id, tier: 2);
        region.Hex = new[] { new HexCoord(4, 0), new HexCoord(0, 4), new HexCoord(-4, 0) }[at];
        region.RuleSet = WorldRuleSets.Bases;
        region.ClaimedAtUtcTicks = 0;
        region.IsCapital = seat;
        if (unrest > 0) region.Unrest = new UnrestAnchor { Value = unrest, AtUtcTicks = T0.Ticks };
        return region;
    }

    private static WorldRegionData Gathering(WorldRegionData region, DateTime since, HordeCause cause = HordeCause.Uprising)
    {
        region.Gathering = HordeReturnRules.NewGathering(Player, cause, since);
        return region;
    }

    private static BuiltPiece Piece(int id, BuildKind kind, int level = 1) =>
        new() { Id = id, Kind = kind, X = 40 + (id * 3), Y = 60, Level = level, PlacedAtUtcTicks = T0.AddDays(-9).Ticks };

    private static List<(WorldRegionData Region, HordeCause Cause)> ToGather(params WorldRegionData[] regions) =>
        HordeReturnRules.ToGather(regions, T0, new Dictionary<string, DateTime>(), false);

    // ------------------------------------------------ the rules

    [Fact]
    public void FullUnrestGathersAHorde_InABasesRealmAlone_AndAMissingStewardDoesNotThere()
    {
        Assert.Equal(HordeCause.Uprising, ToGather(Land(unrest: 100)).Single().Cause);
        Assert.Empty(ToGather(Land(unrest: 99.9)));

        var unruly = Land();
        unruly.StewardNeeded = true;
        unruly.UnrulySinceUtcTicks = T0.AddDays(-2).Ticks;
        Assert.True(StewardRules.IsUnruly(unruly));
        Assert.Empty(ToGather(unruly));
        unruly.RuleSet = 0;
        Assert.Equal(HordeCause.Unruly, ToGather(unruly).Single().Cause);

        var today = Land(unrest: 100);
        today.RuleSet = 0;
        Assert.Empty(ToGather(today));
    }

    [Fact]
    public void AnOlderInvasionGoesFirst_AndAKingdomHasOneHorde()
    {
        var regions = new[] { Land(unrest: 100), Land("r2", at: 1) };
        var invaded = new Dictionary<string, DateTime> { ["r2"] = T0.AddHours(-13) };
        Assert.Equal(("r2", HordeCause.Invaded), HordeReturnRules.ToGather(regions, T0, invaded, false).Select(g => (g.Region.RegionId, g.Cause)).Single());
        Assert.Empty(HordeReturnRules.ToGather(regions, T0, invaded, seasonClosing: true));
        Gathering(regions[0], T0);
        Assert.Empty(HordeReturnRules.ToGather(regions, T0, invaded, false));
        var safe = Land(unrest: 100);
        safe.HordeSafeUntilUtcTicks = T0.AddHours(1).Ticks;
        Assert.Empty(ToGather(safe));
    }

    [Fact]
    public void ASeatIsStruckOnlyByItsUnrest_AndOnlyOnceThereIsASecondRegion()
    {
        var seat = Land("r0", seat: true, unrest: 100);
        Assert.Empty(ToGather(seat));
        Assert.Equal("r0", ToGather(seat, Land("r2", at: 1)).Single().Region.RegionId);
        // Land the horde took back is no second region: it has done enough.
        var fallen = Land("r2", at: 1);
        fallen.Horde = HordeRules.NewWildHorde(2);
        Assert.True(HordeRules.IsOverrun(fallen));
        Assert.Empty(ToGather(seat, fallen));
        Assert.False(HordeReturnRules.CanBeStruck(seat, HordeCause.Invaded));
        // Begun, it goes on, though the second region is lost meanwhile.
        Assert.False(HordeReturnRules.CalledOff(Gathering(seat, T0)));

        var today = Land("r0", seat: true);
        today.RuleSet = 0;
        Assert.False(HordeReturnRules.CanBeStruck(today, HordeCause.Uprising));
        seat.Unrest = null;
        seat.Gathering = null;
        Assert.Empty(HordeReturnRules.ToGather(new[] { seat, Land("r2", at: 1) }, T0, new Dictionary<string, DateTime> { ["r0"] = T0.AddDays(-2) }, false));
    }

    [Fact]
    public void ItScattersUnderHalf_AndClearingThreeSettledTroublesDoesThat()
    {
        var region = Gathering(Land(unrest: 50), T0);
        Assert.True(HordeReturnRules.CauseStands(region, false, T0));
        region.Unrest.Value = 49.9;
        Assert.False(HordeReturnRules.CauseStands(region, false, T0));

        var state = new TendingState { Unrest = new UnrestAnchor { Value = 100, AtUtcTicks = T0.Ticks } };
        for (int id = 1; id <= 3; id++) state.Troubles.Add(new TroubleStanding { Id = id, ArrivesAtUtcTicks = T0.AddDays(-1).Ticks, Judged = true });
        for (int id = 1; id <= 3; id++) TroubleRules.Clear(state, id, T0);
        Assert.Equal(100 - (3 * TroubleRules.ClearDrops), state.Unrest.Value, 6);
        Assert.True(state.Unrest.Value < UprisingRules.ScattersBelow);
    }

    [Fact]
    public void OneThatNeverSettledTakesNothingOff_EvenAtTheMomentItsMarchEnds()
    {
        var before = new UnrestAnchor { Value = 60, AtUtcTicks = T0.Ticks };
        var state = new TendingState { Unrest = before };
        state.Troubles.Add(new TroubleStanding { Id = 1, ArrivesAtUtcTicks = T0.Ticks });
        state.Troubles.Add(new TroubleStanding { Id = 2, ArrivesAtUtcTicks = T0.Ticks, Judged = true });
        Assert.True(state.Troubles[0].HasSettled(T0));
        TroubleRules.Clear(state, 1, T0);
        Assert.Equal(60, state.Unrest.Value, 6);
        TroubleRules.Clear(state, 2, T0);
        Assert.Equal(40, state.Unrest.Value, 6);
        Assert.Equal(60, before.Value);   // the map's copy may be this very object
    }

    [Fact]
    public void TheHolderFightsItOnce_BeforeItStrikes()
    {
        var region = Gathering(Land(), T0);
        Assert.Null(UprisingRules.WhyNot(region, Player, T0.AddHours(7)));
        Assert.NotNull(UprisingRules.WhyNot(region, Rival, T0));
        Assert.NotNull(UprisingRules.WhyNot(region, Player, T0 + HordeReturnRules.Gathers));   // due: not put off by a begin
        Assert.NotNull(UprisingRules.WhyNot(Land(), Player, T0));

        var begun = T0.AddHours(7.9);
        UprisingRules.Meet(region.Gathering, begun);
        Assert.Equal(begun + UprisingRules.Hold, HordeReturnRules.StrikesAt(region));
        Assert.Null(UprisingRules.WhyNot(region, Player, begun.AddSeconds(59)));
        Assert.NotNull(UprisingRules.WhyNot(region, Player, begun.AddSeconds(60)));
        Assert.NotNull(UprisingRules.WhyNot(region, Player, begun.AddHours(1)));
        var warband = HordeReturnRules.GatheringPacks(region)[0].Id;
        Assert.NotNull(HordeRules.WhyNotBreak(region, warband, Player, begun.AddMinutes(5)));
        Assert.Null(HordeRules.WhyNotBreak(region, warband, Player, begun.AddMinutes(18)));
        Assert.NotNull(BuildingRules.Closed(region, Player, false, begun.AddMinutes(5)));
        Assert.Null(BuildingRules.Closed(region, Player, false, begun.AddMinutes(18)));

        region.RuleSet = 0;
        Assert.NotNull(UprisingRules.WhyNot(region, Player, T0));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void ItsBandsAreItsWarbandsStillStanding_TheChieftainLast(int tier)
    {
        var region = Gathering(Land(), T0);
        region.Tier = tier;
        var all = UprisingRules.Bands(region);
        Assert.Equal(HordeReturnRules.GatheringPacks(region).Count, all.Count);
        Assert.True(all[^1].Chieftain && all.Count(b => b.Chieftain) == 1);
        Assert.InRange(all.Sum(b => b.Size), 20, UprisingRules.MostEnemies);
        Assert.Equal(1, UprisingRules.ShareStanding(region), 6);
        region.Gathering.Broken.Add(HordeReturnRules.GatheringPacks(region).First(p => !HordeReturnRules.IsChieftain(p.Id)).Id);
        Assert.Equal(all.Count - 1, UprisingRules.Bands(region).Count);
        Assert.True(UprisingRules.ShareStanding(region) < 1);
    }

    [Fact]
    public void AHordeThatWinsBreaksHalf_TheSameHoweverOftenItIsWorkedOut()
    {
        var region = Gathering(Land(), T0);
        List<BuiltPiece> Pieces()
        {
            var pieces = Enumerable.Range(1, 8).Select(i => Piece(i, BuildKind.Palisade)).ToList();
            pieces[0].BrokenAtUtcTicks = 5;
            return pieces;
        }
        var pieces = Pieces();
        var broken = UprisingRules.Sack("realm", region, pieces, T0);
        Assert.Equal(4, broken.Count);   // half of the seven whole ones, rounded up
        Assert.Equal(5, pieces.Count(p => p.IsBroken));
        Assert.Equal(5, pieces[0].BrokenAtUtcTicks);
        Assert.Equal(broken.Select(b => b.Id), UprisingRules.Sack("realm", region, Pieces(), T0).Select(b => b.Id));
        Assert.Empty(UprisingRules.Sack("realm", region, new List<BuiltPiece>(), T0));
    }

    /// <summary>Dressing is neither broken nor counted (B12): with thirty benches about, the same walls fall as without them.</summary>
    [Fact]
    public void AHorde_LeavesDressing_AndBreaksNoFewerWallsForIt()
    {
        var region = Gathering(Land(), T0);
        var walls = Enumerable.Range(1, 8).Select(i => Piece(i, BuildKind.Palisade)).ToList();
        var bare = UprisingRules.Sack("realm", region, walls, T0).Select(b => b.Id).ToList();
        foreach (var wall in walls) wall.BrokenAtUtcTicks = 0;
        var dressed = walls.Concat(Enumerable.Range(9, 30).Select(i => Piece(i, BuildKind.Bench))).ToList();
        Assert.Equal(bare, UprisingRules.Sack("realm", region, dressed, T0).Select(b => b.Id));
        Assert.DoesNotContain(dressed, p => p.Kind == BuildKind.Bench && p.IsBroken);
    }

    [Fact]
    public void ABaseFightsAtItsLandsLevelOrItsGuardsBest_AndFallenLandsLetterIsReadInBothShapes()
    {
        Assert.Equal(6, DefenceRules.FightLevel(2, 0));
        Assert.Equal(6, DefenceRules.FightLevel(2, 4));
        Assert.Equal(17, DefenceRules.FightLevel(2, 17));
        Assert.Equal((3, 0), UprisingRules.ReadFell("3"));
        Assert.Equal((0, 7), UprisingRules.ReadFell(UprisingRules.WriteFell(0, 7)));
        Assert.Equal((0, 0), UprisingRules.ReadFell(null!));
    }

    // ------------------------------------------------ the service

    private async Task RealmAsync(WorldRegionData[] regions, params BuiltPiece[] pieces)
    {
        var region = regions[0];
        TroubleStrikes.Restamp(region, pieces, _now);
        _realm = (await _db.AddInstanceAsync(TestIds.Owner, TestIds.Owner)).Id;
        var blob = TestWorld.Blob(regions);
        var node = WorldRegionBlob.FindRegion(blob, region.RegionId)!;
        WorldRegionBlob.SetWorks(node, region.Works);
        WorldRegionBlob.SetHalls(node, region.Halls);
        WorldRegionBlob.SetBuilt(node, region.Built, region.Toughened);
        await _db.AddWorldAsync(_realm, blob);
        foreach (var user in new[] { Player, Rival })
            await _db.AddPlayerSaveAsync(_realm, user, TestSave.ToJson(TestSave.Roster(TestSave.Character(Hero, 20))));
        if (pieces.Length > 0)
            _db.RegionBuilds.Add(new RegionBuild
            {
                GameInstanceId = _realm, RegionId = region.RegionId, OwnerUserId = Player, RegionSeed = region.Seed, CreatedAt = _now, UpdatedAt = _now,
                Document = new RegionBuildDocument { NextId = 100, Pieces = pieces.ToList() }.Write()
            });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        await Tending.SettleIfDueAsync(_realm, Player);
        _db.ChangeTracker.Clear();
    }

    /// <summary>Fills the land's unrest and sweeps: a horde gathers there from now.</summary>
    private async Task RiseAsync(string regionId = "r1")
    {
        await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            await Tending.ForceAsync(_realm, Player, (await realm.LoadMapAsync())!, regionId, "fill", _now);
            await realm.SaveMapAsync(null);
            return 0;
        });
        _db.ChangeTracker.Clear();
        await SweepAsync();
    }

    private async Task<HordeReturnService.Outcome> SweepAsync(string? region = null, string? force = null)
    {
        var done = await Hordes.SweepAsync(_realm, _now, region, force);
        _db.ChangeTracker.Clear();
        return done;
    }

    private async Task<WorldRegionData> RegionAsync(string id = "r1") => TestWorld.ReadRegion(await _db.ReadWorldAsync(_realm), id);
    private async Task<List<BuiltPiece>> PiecesAsync() => RegionBuildDocument.Read((await _db.RegionBuilds.AsNoTracking().SingleAsync()).Document).Pieces;
    private Task<List<Letter>> LettersAsync(LetterKind kind) => _db.Letters.AsNoTracking().Where(l => l.Kind == kind.ToString()).ToListAsync();

    private async Task<Guid> CompanyAsync(string userId = Player, string regionId = "r1")
    {
        var party = new PlayerParty
        {
            GameInstanceId = _realm, UserId = userId, Name = "The Vanguard", CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { Hero }),
            State = CompanyState.Idle, RegionId = regionId, SiteId = TestWorld.KeepIn(await RegionAsync(regionId))
        };
        _db.PlayerParties.Add(party);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return party.Id;
    }

    private async Task<(PveOutcome Outcome, Guid RunId)> FaceAsync(Guid company, string user = Player, string region = "r1")
    {
        var begun = await Pve.BeginUprisingAsync(_realm, user, new PveBeginRequest(UprisingRules.SiteIdOf(region), SharedContract.Version, null, company));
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

    private async Task<(PveOutcome Outcome, PveAbandonResponse? Response)> GiveUpAsync(Guid run, bool ranOut = false)
    {
        var gave = await Pve.AbandonAsync(_realm, Player, new PveAbandonRequest(run, SharedContract.Version, ranOut));
        _db.ChangeTracker.Clear();
        return gave;
    }

    private static BuiltPiece[] Base() => new[]
    {
        Piece(1, BuildKind.Farm), Piece(2, BuildKind.Mine), Piece(3, BuildKind.ArcherTower), Piece(4, BuildKind.Palisade), Piece(5, BuildKind.Storehouse), Piece(6, BuildKind.Palisade)
    };

    [Fact]
    public async Task ItGathersAtFullUnrest_ForAWholeEightHours_HoweverLateTheSweep()
    {
        await RealmAsync(new[] { Land() });
        await RiseAsync();
        var gathering = (await RegionAsync()).Gathering;
        Assert.Equal((HordeCause.Uprising, _now.Ticks, (_now + HordeReturnRules.Gathers).Ticks), (gathering.Cause, gathering.StartedAtUtcTicks, gathering.StrikesAtUtcTicks));
        Assert.Equal("Uprising", (await LettersAsync(LetterKind.HordeGathers)).Single().Detail);
        Assert.Empty((await SweepAsync()).Done);
    }

    [Fact]
    public async Task UnrestThatDrainsUnderHalf_ScattersIt()
    {
        await RealmAsync(new[] { Gathering(Land(unrest: 100), _now) });
        await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            await Tending.CalmAsync(_realm, Player, (await realm.LoadMapAsync())!, "r1", _now);
            await realm.SaveMapAsync(null);
            return 0;
        });
        _db.ChangeTracker.Clear();
        await SweepAsync();
        Assert.Null((await RegionAsync()).Gathering);
        Assert.Equal("fixed", (await LettersAsync(LetterKind.HordeScattered)).Single().Detail);
    }

    [Fact]
    public async Task WhenItWins_TheLandFalls_AndWhatItBrokeIsBroken_OnTheRowAndTheMap()
    {
        await RealmAsync(new[] { Land() }, Base());
        await RiseAsync();
        int built = (await RegionAsync()).Built;
        await SweepAsync("r1", "fall");

        var region = await RegionAsync();
        Assert.True(HordeRules.IsOverrun(region) && region.IsOwnedByPlayer(Player));
        var pieces = await PiecesAsync();
        Assert.Equal(3, pieces.Count(p => p.IsBroken));
        Assert.True(region.Built <= built);
        Assert.Equal(DefenceRules.Built(pieces, region.Tier, _now), region.Built);
        Assert.Equal(WorksRules.WorksOf("r1", pieces).Select(w => (w.Id, w.BrokenAtUtcTicks)), region.Works.Select(w => (w.Id, w.BrokenAtUtcTicks)));
        Assert.Equal((0, 3), UprisingRules.ReadFell((await LettersAsync(LetterKind.RegionFell)).Single().Detail!));
        // Nothing troubles overrun land: gone at the next look.
        await Tending.SettleIfDueAsync(_realm, Player);
        _db.ChangeTracker.Clear();
        Assert.Null((await RegionAsync()).Unrest);
    }

    [Fact]
    public async Task ASeatIsBrokenInto_AndNeverFalls_AndItsUnrestStartsOver()
    {
        await RealmAsync(new[] { Land("r1", seat: true), Land("r2", at: 1) }, Base());
        await RiseAsync();
        Assert.NotNull((await RegionAsync()).Gathering);
        await SweepAsync("r1", "fall");

        var seat = await RegionAsync();
        Assert.False(HordeRules.IsOverrun(seat));
        Assert.True(seat.IsCapital && seat.IsOwnedByPlayer(Player));
        Assert.Null(seat.Gathering);
        Assert.True(HordeReturnRules.IsSafe(seat, _now.AddHours(23)));
        Assert.Equal(0, TroubleRules.UnrestAt(seat, _now), 6);
        Assert.Equal(3, (await PiecesAsync()).Count(p => p.IsBroken));
        Assert.Equal("3", (await LettersAsync(LetterKind.SeatStruck)).Single().Detail);
        Assert.Empty(await LettersAsync(LetterKind.RegionFell));
    }

    [Fact]
    public async Task BuildingsANewerServerWrote_AreLeftAlone_AndTheLandStillFalls()
    {
        await RealmAsync(new[] { Land() }, Base());
        await RiseAsync();
        var row = await _db.RegionBuilds.SingleAsync();
        var before = row.Document = System.Text.RegularExpressions.Regex.Replace(row.Document, "\"(v|Version)\":[0-9]+", "\"$1\":999");
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        await SweepAsync("r1", "fall");
        Assert.True(HordeRules.IsOverrun(await RegionAsync()));
        Assert.Equal(before, (await _db.RegionBuilds.AsNoTracking().SingleAsync()).Document);
    }

    // ------------------------------------------------ at the walls

    [Fact]
    public async Task BeatenAtTheWalls_ItIsGone_TheLandIsSafe_AndItPaysWhatItShowed_Once()
    {
        await RealmAsync(new[] { Land() }, Base());
        await RiseAsync();
        _now = _now.AddHours(2);
        var (begun, run) = await FaceAsync(await CompanyAsync());
        Assert.True(begun.Succeeded, begun.Message);
        Assert.True(UprisingRules.IsHeld(await RegionAsync(), _now));
        var quoted = await Pve.PayOfAsync(_realm, UprisingRules.SiteIdOf("r1"), null, null, null, null, null);
        Assert.Equal(PveError.RunTooFast, (await ClaimAsync(run)).Outcome.Error);

        // Nothing is built or mended meanwhile, and the sweep leaves it be.
        _now = _now.AddMinutes(5);
        Assert.False((await Builds.MendAsync(_realm, Player, "r1", null)).Succeeded);
        _db.ChangeTracker.Clear();
        await SweepAsync();
        Assert.NotNull((await RegionAsync()).Gathering);

        var (won, paid) = await ClaimAsync(run);
        Assert.True(won.Succeeded, won.Message);
        Assert.Equal((quoted!.Experience, quoted.Gold), (paid!.Experience, paid.Gold));
        Assert.False(paid.WorldRewards);
        var region = await RegionAsync();
        Assert.Null(region.Gathering);
        Assert.Equal(_now.AddHours(4).Ticks, region.HordeSafeUntilUtcTicks);
        Assert.DoesNotContain(await PiecesAsync(), p => p.IsBroken);
        Assert.Equal(PveError.RunAlreadyClaimed, (await ClaimAsync(run)).Outcome.Error);
    }

    [Fact]
    public async Task WarbandsBrokenOnFoot_AreTakenOffItsPay()
    {
        await RealmAsync(new[] { Land() });
        await RiseAsync();
        var whole = await Pve.PayOfAsync(_realm, UprisingRules.SiteIdOf("r1"), null, null, null, null, null);
        var world = await _db.WorldViewGameData.SingleAsync();
        var node = System.Text.Json.Nodes.JsonNode.Parse(world.GameData)!;
        WorldRegionBlob.BreakGatheringPack(WorldRegionBlob.FindRegion(node, "r1")!, HordeReturnRules.GatheringPacks(await RegionAsync()).Last().Id);
        world.GameData = node.ToJsonString();
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var less = await Pve.PayOfAsync(_realm, UprisingRules.SiteIdOf("r1"), null, null, null, null, null);
        Assert.True(less!.Experience < whole!.Experience && less.PlannedEnemies < whole.PlannedEnemies);
    }

    [Fact]
    public async Task LostOrGivenUp_IsTheHordesWin_AtOnce()
    {
        await RealmAsync(new[] { Land() }, Base());
        await RiseAsync();
        var company = await CompanyAsync();
        var (_, run) = await FaceAsync(company);
        _now = _now.AddMinutes(5);
        var (gave, lost) = await GiveUpAsync(run);
        Assert.True(gave.Succeeded, gave.Message);
        Assert.Empty(lost!.Bloodied);   // giving up Bloodies nobody (Mike, 2026-12-21)
        Assert.True(HordeRules.IsOverrun(await RegionAsync()));
        Assert.Equal(3, (await PiecesAsync()).Count(p => p.IsBroken));
        Assert.Single(await LettersAsync(LetterKind.RegionFell));
        Assert.False((await FaceAsync(company)).Outcome.Succeeded);
        Assert.False((await ClaimAsync(run)).Outcome.Succeeded);
    }

    [Fact]
    public async Task RunOut_ItGoesOnAsIfNobodyCame_AndIsNotFoughtTwice_EvenAfterAWarbandIsBroken()
    {
        await RealmAsync(new[] { Land() }, Base());
        await RiseAsync();
        var strikes = (await RegionAsync()).Gathering.StrikesAtUtcTicks;
        var company = await CompanyAsync();
        var (_, run) = await FaceAsync(company);
        _now += UprisingRules.Hold + TimeSpan.FromSeconds(1);

        // Given up after the hold: the party is hurt, the land is not.
        Assert.True((await GiveUpAsync(run)).Outcome.Succeeded);
        var region = await RegionAsync();
        Assert.False(HordeRules.IsOverrun(region));
        Assert.Equal(strikes, HordeReturnRules.StrikesAt(region).Ticks);
        Assert.DoesNotContain(await PiecesAsync(), p => p.IsBroken);
        // Told so, it is not taken for a fight that was left.
        Assert.True(region.Gathering.FoughtOut);
        _now += UprisingRules.WordWithin;
        Assert.Empty((await SweepAsync()).Done);
        Assert.NotNull((await RegionAsync()).Gathering);

        var world = await _db.WorldViewGameData.SingleAsync();
        var node = System.Text.Json.Nodes.JsonNode.Parse(world.GameData)!;
        Assert.True(WorldRegionBlob.BreakGatheringPack(WorldRegionBlob.FindRegion(node, "r1")!, HordeReturnRules.GatheringPacks(region)[0].Id));
        world.GameData = node.ToJsonString();
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        Assert.Equal(PveError.SiteClosed, (await FaceAsync(company)).Outcome.Error);
    }

    [Fact]
    public async Task LandThatTurnedItAway_CanBeStruckAgainFourHoursLater()
    {
        await RealmAsync(new[] { Land() });
        await RiseAsync();
        await SweepAsync("r1", "hold");
        Assert.Equal(_now.AddHours(4).Ticks, (await RegionAsync()).HordeSafeUntilUtcTicks);
        _now = _now.AddHours(4).AddMinutes(-1);
        await RiseAsync();   // its unrest still full
        Assert.Null((await RegionAsync()).Gathering);
        _now = _now.AddMinutes(2);
        await RiseAsync();
        Assert.Equal(HordeCause.Uprising, (await RegionAsync()).Gathering?.Cause);
    }

    [Fact]
    public async Task BegunAgainAfterItNeverLoaded_LeavingItIsStillLosing()
    {
        await RealmAsync(new[] { Land() });
        await RiseAsync();
        var company = await CompanyAsync();
        var (_, run) = await FaceAsync(company);
        _now = _now.AddSeconds(10);
        Assert.True((await Pve.AbandonAsync(_realm, Player, new PveAbandonRequest(run, SharedContract.Version, true))).Outcome.Succeeded);
        _db.ChangeTracker.Clear();
        Assert.True((await RegionAsync()).Gathering!.FoughtOut);
        _now = _now.AddSeconds(20);
        var (again, _) = await FaceAsync(company);
        Assert.True(again.Succeeded, again.Message);
        Assert.False((await RegionAsync()).Gathering!.FoughtOut);
        _now += UprisingRules.Hold + UprisingRules.WordWithin;
        await SweepAsync();
        Assert.True(HordeRules.IsOverrun(await RegionAsync()));
    }

    [Fact]
    public async Task LeftWithoutAWord_IsTheHordesWin_OnceTheTimeToSaySoIsUp()
    {
        await RealmAsync(new[] { Land(), Land("r2", at: 1) }, Base());
        await RiseAsync();
        var (begun, run) = await FaceAsync(await CompanyAsync());
        Assert.True(begun.Succeeded, begun.Message);
        _now += UprisingRules.Hold + TimeSpan.FromMinutes(1);
        Assert.Empty((await SweepAsync()).Done);   // it may still be told

        _now += UprisingRules.WordWithin;
        Assert.NotEmpty((await SweepAsync()).Done);
        Assert.True(HordeRules.IsOverrun(await RegionAsync()));
        Assert.Contains(await PiecesAsync(), p => p.IsBroken);
        Assert.Single(await LettersAsync(LetterKind.RegionFell));
        Assert.NotNull((await _db.PveRuns.AsNoTracking().SingleAsync()).ClaimedAt);
        Assert.Empty(await AutoFightService.BloodiedAsync(_db, _realm, Player, _now));   // leaving Bloodies nobody (Mike, 2026-12-21)
        // Nothing said after that changes it.
        Assert.False((await GiveUpAsync(run)).Outcome.Succeeded);
    }

    [Theory]
    [InlineData(30, true)]          // it never loaded
    [InlineData(120, false)]        // left, whatever the game says
    [InlineData(14 * 60 - 1, false)]
    [InlineData(15 * 60, true)]        // a slow begin, or a clock that is off
    [InlineData(17 * 60 - 10, true)]   // where the game ends it
    public async Task SayingItRanOut_IsBelievedOnlyWhenItCanBeSo(int seconds, bool believed)
    {
        await RealmAsync(new[] { Land() }, Base());
        await RiseAsync();
        var (_, run) = await FaceAsync(await CompanyAsync());
        _now = _now.AddSeconds(seconds);
        Assert.True((await GiveUpAsync(run, ranOut: true)).Outcome.Succeeded);
        Assert.Equal(!believed, HordeRules.IsOverrun(await RegionAsync()));
        if (!believed) return;
        // Closing the game after that changes nothing.
        _now += UprisingRules.Hold + UprisingRules.WordWithin;
        Assert.Empty((await SweepAsync()).Done);
        Assert.NotNull((await RegionAsync()).Gathering);
    }

    [Fact]
    public async Task AWinClaimedTooLate_IsNotTakenForLeaving()
    {
        _now = DateTime.UtcNow.AddMinutes(-20);   // else the run has expired by the real clock
        await RealmAsync(new[] { Land() }, Base());
        await RiseAsync();
        var (_, run) = await FaceAsync(await CompanyAsync());
        _now += UprisingRules.Hold + TimeSpan.FromSeconds(5);
        Assert.Equal(PveError.SiteClosed, (await ClaimAsync(run)).Outcome.Error);
        Assert.True((await RegionAsync()).Gathering.FoughtOut);
    }

    [Fact]
    public async Task LeavingIt_IsNotMendedByCalmingTheLand_OrByLosingTheRun()
    {
        await RealmAsync(new[] { Land() }, Base());
        await RiseAsync();
        await FaceAsync(await CompanyAsync());
        _db.PveRuns.RemoveRange(await _db.PveRuns.ToListAsync());
        var world = await _db.WorldViewGameData.SingleAsync();
        var node = System.Text.Json.Nodes.JsonNode.Parse(world.GameData)!;
        foreach (var pack in HordeReturnRules.GatheringPacks(await RegionAsync()))
            WorldRegionBlob.BreakGatheringPack(WorldRegionBlob.FindRegion(node, "r1")!, pack.Id);
        world.GameData = node.ToJsonString();
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        _now += UprisingRules.Hold + UprisingRules.WordWithin;
        await SweepAsync();
        Assert.True(HordeRules.IsOverrun(await RegionAsync()));
    }

    [Fact]
    public async Task AFightBegunJustBeforeItStrikes_PutsItOffUntilTheHoldEnds()
    {
        _now = DateTime.UtcNow.AddHours(-9);   // the fight itself is not in the future
        await RealmAsync(new[] { Land() });
        await RiseAsync();
        _now += HordeReturnRules.Gathers - TimeSpan.FromMinutes(1);
        var (begun, run) = await FaceAsync(await CompanyAsync());
        Assert.True(begun.Succeeded, begun.Message);
        _now = _now.AddMinutes(10);
        Assert.Empty((await SweepAsync()).Done);
        _now = _now.AddMinutes(11);
        Assert.NotEmpty((await SweepAsync()).Done);
        Assert.Null((await RegionAsync()).Gathering);
        // A claim after it is settled pays nothing.
        var (late, paid) = await ClaimAsync(run);
        Assert.Equal(PveError.RunAlreadyClaimed, late.Error);
        Assert.Null(paid);
    }

    [Fact]
    public async Task OnlyItsHolder_WithACompanyThere_AndABeginSentAgainIsTheSameOne()
    {
        await RealmAsync(new[] { Land(), Land("r2", at: 1) });
        Assert.Equal(PveError.SiteClosed, (await FaceAsync(await CompanyAsync())).Outcome.Error);   // nothing gathers yet
        await RiseAsync();
        Assert.Equal(PveError.SiteClosed, (await FaceAsync(await CompanyAsync(Rival), Rival)).Outcome.Error);
        Assert.Equal(PveError.NoCompanyThere, (await FaceAsync(await CompanyAsync(regionId: "r2"))).Outcome.Error);
        Assert.Equal(0, (await RegionAsync()).Gathering.MetUntilUtcTicks);   // a refusal spends nothing
        var mine = await _db.PlayerParties.Where(p => p.UserId == Player && p.RegionId == "r1").Select(p => p.Id).SingleAsync();
        Assert.True((await FaceAsync(mine)).Outcome.Succeeded);
        var hold = (await RegionAsync()).Gathering.MetUntilUtcTicks;
        _now = _now.AddSeconds(30);
        Assert.True((await FaceAsync(mine)).Outcome.Succeeded);
        Assert.Equal(hold, (await RegionAsync()).Gathering.MetUntilUtcTicks);
        Assert.Single(await _db.PveRuns.ToListAsync());
        _now = _now.AddSeconds(40);
        Assert.Equal(PveError.SiteClosed, (await FaceAsync(mine)).Outcome.Error);
    }

    [Fact]
    public async Task ASeatLostAtTheWalls_IsBrokenIntoAtOnce_AndStays()
    {
        await RealmAsync(new[] { Land("r1", seat: true), Land("r2", at: 1) }, Base());
        await RiseAsync();
        var (begun, run) = await FaceAsync(await CompanyAsync());
        Assert.True(begun.Succeeded, begun.Message);
        _now = _now.AddMinutes(3);
        await GiveUpAsync(run);
        var seat = await RegionAsync();
        Assert.False(HordeRules.IsOverrun(seat));
        Assert.Null(seat.Gathering);
        Assert.Equal(3, (await PiecesAsync()).Count(p => p.IsBroken));
    }
}
