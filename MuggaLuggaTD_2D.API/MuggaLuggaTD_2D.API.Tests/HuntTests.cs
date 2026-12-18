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
/// Hunts from the village (bases B3b, docs/design/bases.md §4.2, Unity repo). What is pinned: cleansed land's places stand closed
/// but to the player's own open hunt, the board is rolled once and kept, a hunt closes when cleared and its slot fills again later,
/// a stale order is refused, and realms on today's rules are untouched.
/// </summary>
public class HuntTests : IDisposable
{
    private const string Player = TestIds.Player, Rival = TestIds.Rival, Hero = "hero";

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeGameContent _content = new();
    private DateTime _now = DateTime.UtcNow;
    private Guid _realm;

    public void Dispose() => _db.Dispose();

    private HuntService Hunts => new(_db) { Clock = () => _now };

    private MaterialWalletService Wallet => new(_db, new FakeSessionLog(), NullLogger<MaterialWalletService>.Instance);
    private GoldService Gold => new(_db, new FakeSessionLog(), NullLogger<GoldService>.Instance);
    private TavernService Tavern => new(_db, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<TavernService>.Instance);
    private ItemLedgerService Items => new(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance);
    private WorldPveService Pve => new(_db, _content, Wallet, Gold, Tavern, NullLogger<WorldPveService>.Instance, Items);

    /// <summary>Land the player holds in a bases realm, cleansed: its village stands.</summary>
    private static WorldRegionData Cleansed(string owner = Player, int ruleSet = WorldRuleSets.Bases)
    {
        var region = TestWorld.OwnedBy(owner, "r1", tier: 2);
        region.Hex = new HexCoord(4, 0);   // in the seats' band: the centre of a bases world is the wild middle (B2)
        region.RuleSet = ruleSet;
        return region;
    }

    private async Task RealmAsync(WorldRegionData region)
    {
        _realm = (await _db.AddInstanceAsync(TestIds.Owner, TestIds.Owner)).Id;
        await _db.AddWorldAsync(_realm, TestWorld.Blob(region));
        foreach (var user in new[] { Player, Rival })
            await _db.AddPlayerSaveAsync(_realm, user, TestSave.ToJson(TestSave.Roster(TestSave.Character(Hero))));
    }

    private async Task<HuntBoardResponse> BoardAsync(string user = Player)
    {
        var outcome = await Hunts.BoardAsync(_realm, user, "r1");
        Assert.True(outcome.Succeeded, outcome.Message);
        return outcome.Board!;
    }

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
    public void CleansedLandStandsClear_ButOverrunLandAndOtherRealmsAreOpen()
    {
        var region = Cleansed();
        var place = HuntRules.Places(region, RegionGenerator.Generate(region)).First();

        Assert.False(UnrestRules.IsOpen(region, place, null));
        Assert.True(UnrestRules.IsOpen(region, place, new HashSet<string> { place.SiteId }));

        region.Horde = HordeRules.NewHorde(5);
        Assert.True(UnrestRules.IsOpen(region, place, null));

        var today = Cleansed(ruleSet: WorldRuleSets.Today);
        foreach (var site in RegionGenerator.Generate(today).Sites)
            Assert.True(UnrestRules.IsOpen(today, site, null));
    }

    [Fact]
    public void AKeepOrAVillageIsNeverClosed()
    {
        var region = Cleansed();
        foreach (var site in RegionGenerator.Generate(region).Sites.Where(s => !s.IsFightable))
            Assert.True(UnrestRules.IsOpen(region, site, null));
    }

    [Fact]
    public void AHuntsLevelMovesWithItsDifficulty_ButItsTierIsItsPlaces()
    {
        var region = Cleansed();
        var layout = RegionGenerator.Generate(region);
        for (int slot = 0; slot < HuntRules.Slots; slot++)
        {
            var roll = HuntRules.Roll("realm", Player, region, layout, slot, 0, null)!;
            var place = layout.FindSite(roll.SiteId)!;
            Assert.Equal(place.Tier, roll.Tier);
            Assert.Equal(HuntRules.LevelOf(place.Level, HuntRules.DifficultyOf(slot)), roll.Level);
            // The same inputs roll the same hunt.
            Assert.Equal(roll.SiteId, HuntRules.Roll("realm", Player, region, layout, slot, 0, null)!.SiteId);
        }
        Assert.Equal(1, HuntRules.LevelOf(2, HuntDifficulty.Easy));
        Assert.Equal(14, HuntRules.LevelOf(10, HuntDifficulty.Hard));
    }

    // ------------------------------------------------ the board

    [Fact]
    public async Task TheVillageOffersThreeHuntsOnThreePlaces_AndAskingAgainRollsNothing()
    {
        await RealmAsync(Cleansed());
        var board = await BoardAsync();

        Assert.Equal(new[] { 0, 1, 2 }, board.Hunts.Select(h => h.Slot));
        Assert.All(board.Hunts, h => Assert.Equal((int)HuntState.Offered, h.State));
        Assert.Equal(3, board.Hunts.Select(h => h.SiteId).Distinct().Count());

        var again = await BoardAsync();
        Assert.Equal(board.Hunts.Select(h => h.SiteId), again.Hunts.Select(h => h.SiteId));
        Assert.Equal(3, await _db.RegionHunts.CountAsync());
    }

    [Fact]
    public async Task OnlyTheHolderOfCleansedLandIsOffered()
    {
        var region = Cleansed();
        region.Horde = HordeRules.NewHorde(5);
        await RealmAsync(region);

        Assert.Equal(HuntError.NotOffered, (await Hunts.BoardAsync(_realm, Player, "r1")).Error);
        Assert.Equal(HuntError.NotOffered, (await Hunts.BoardAsync(_realm, Rival, "r1")).Error);
        Assert.Empty(await _db.RegionHunts.ToListAsync());
    }

    [Fact]
    public async Task AHuntIsTakenByThePlaceTheBoardShowed_AndDroppingItRefillsLater()
    {
        await RealmAsync(Cleansed());
        var hard = (await BoardAsync()).Hunts[2];

        // A stale order (another place) is refused, and acts on nothing.
        var stale = await Hunts.TakeAsync(_realm, Player, "r1", 2, "r1:999");
        Assert.Equal(HuntError.Refused, stale.Error);
        Assert.Equal(HuntState.Offered, (await _db.RegionHunts.SingleAsync(h => h.Slot == 2)).State);

        var taken = await Hunts.TakeAsync(_realm, Player, "r1", 2, hard.SiteId);
        Assert.True(taken.Succeeded, taken.Message);
        Assert.Equal((int)HuntState.Open, taken.Board!.Hunts[2].State);
        Assert.Equal(HuntError.Refused, (await Hunts.TakeAsync(_realm, Player, "r1", 2, hard.SiteId)).Error);

        var dropped = await Hunts.DropAsync(_realm, Player, "r1", 2, hard.SiteId);
        Assert.True(dropped.Succeeded, dropped.Message);
        Assert.Equal((int)HuntState.Refilling, dropped.Board!.Hunts[2].State);
        Assert.Equal(_now + HuntRules.Refill, dropped.Board.Hunts[2].RefillAt);

        _now += HuntRules.Refill - TimeSpan.FromSeconds(1);
        Assert.Equal((int)HuntState.Refilling, (await BoardAsync()).Hunts[2].State);
        _now += TimeSpan.FromSeconds(2);
        var refilled = (await BoardAsync()).Hunts[2];
        Assert.Equal((int)HuntState.Offered, refilled.State);
        Assert.Equal(2, (await _db.RegionHunts.SingleAsync(h => h.Slot == 2)).Rolls);
    }

    [Fact]
    public async Task ABoardWithNothingDueIsReadWithoutWriting()
    {
        await RealmAsync(Cleansed());
        Assert.Null(await Hunts.PeekAsync(_realm, Player, "r1"));
        await BoardAsync();
        var peeked = await Hunts.PeekAsync(_realm, Player, "r1");
        Assert.True(peeked!.Succeeded);
        Assert.Equal(3, peeked.Board!.Hunts.Count);

        var hunt = peeked.Board.Hunts[0];
        Assert.True((await Hunts.DropAsync(_realm, Player, "r1", 0, hunt.SiteId)).Succeeded);
        Assert.NotNull(await Hunts.PeekAsync(_realm, Player, "r1"));
        _now += HuntRules.Refill + TimeSpan.FromSeconds(1);
        Assert.Null(await Hunts.PeekAsync(_realm, Player, "r1"));
    }

    [Fact]
    public async Task AnOpenHuntIsNotDroppedWhileItsFightIsUnderWay()
    {
        await RealmAsync(Cleansed());
        var hunt = (await BoardAsync()).Hunts[0];
        Assert.True((await Hunts.TakeAsync(_realm, Player, "r1", 0, hunt.SiteId)).Succeeded);
        var (begun, _) = await Pve.BeginAsync(_realm, Player, await HereAsync(hunt.SiteId!));
        Assert.True(begun.Succeeded, begun.Message);

        var dropped = await Hunts.DropAsync(_realm, Player, "r1", 0, hunt.SiteId);
        Assert.Equal(HuntError.Refused, dropped.Error);
        Assert.Equal(HuntState.Open, (await _db.RegionHunts.AsNoTracking().SingleAsync(h => h.Slot == 0)).State);
    }

    [Fact]
    public async Task ARowOfAnotherSeasonsLandIsRolledAgainInPlace()
    {
        await RealmAsync(Cleansed());
        await BoardAsync();
        foreach (var row in await _db.RegionHunts.ToListAsync())
        {
            row.RegionSeed += 1;
            row.State = HuntState.Open;
        }
        await _db.SaveChangesAsync();

        Assert.Empty(await HuntService.OpenHuntsAsync(_db, _realm, Player, TestWorld.ReadRegion(await _db.ReadWorldAsync(_realm), "r1")));
        var board = await BoardAsync();
        Assert.All(board.Hunts, h => Assert.Equal((int)HuntState.Offered, h.State));
        Assert.Equal(3, await _db.RegionHunts.CountAsync());
    }

    [Fact]
    public async Task HuntsGoWhenTheLandChangesHands_OrTheMapStartsOver()
    {
        await RealmAsync(Cleansed());
        await BoardAsync();

        await HuntService.ChangeHandsAsync(_db, _realm, new[] { "r2" });
        await _db.SaveChangesAsync();
        Assert.Equal(3, await _db.RegionHunts.CountAsync());

        await HuntService.ChangeHandsAsync(_db, _realm, new[] { "r1" });
        await _db.SaveChangesAsync();
        Assert.Empty(await _db.RegionHunts.ToListAsync());

        await BoardAsync();
        await HuntService.ResetRealmAsync(_db, _realm);
        await _db.SaveChangesAsync();
        Assert.Empty(await _db.RegionHunts.ToListAsync());
    }

    [Fact]
    public async Task TheRealmWideReadRollsNothing_AndShowsOnlyThePlayersOwn()
    {
        await RealmAsync(Cleansed());
        Assert.Empty((await Hunts.MineAsync(_realm, Player)).Hunts);
        await BoardAsync();

        Assert.Equal(3, (await Hunts.MineAsync(_realm, Player)).Hunts.Count);
        Assert.Empty((await Hunts.MineAsync(_realm, Rival)).Hunts);
    }

    // ------------------------------------------------ the fight

    [Fact]
    public async Task AClosedPlaceRefusesAFight_AndAnOpenHuntIsFoughtAtItsLevel_ThenCloses()
    {
        var region = Cleansed();
        await RealmAsync(region);
        var board = await BoardAsync();
        var hunt = board.Hunts[0];

        var (closed, _) = await Pve.BeginAsync(_realm, Player, await HereAsync(hunt.SiteId!));
        Assert.Equal(PveError.SiteClosed, closed.Error);

        Assert.True((await Hunts.TakeAsync(_realm, Player, "r1", 0, hunt.SiteId)).Succeeded);
        var (begun, runId) = await Pve.BeginAsync(_realm, Player, await HereAsync(hunt.SiteId!));
        Assert.True(begun.Succeeded, begun.Message);
        Assert.Equal(hunt.Level, (await _db.PveRuns.SingleAsync()).FightLevel);
        Assert.Equal(hunt.Level, await Pve.HuntLevelOfAsync(runId));

        // A fight takes a while: the run (and the hunt with it) began some minutes ago.
        foreach (var row in await _db.RegionHunts.Where(h => h.State == HuntState.Open).ToListAsync()) row.OpenedAt = DateTime.UtcNow.AddMinutes(-6);
        (await _db.PveRuns.SingleAsync()).StartedAt = DateTime.UtcNow.AddMinutes(-5);
        await _db.SaveChangesAsync();

        var (claimed, _, _) = await Pve.ClaimAsync(_realm, Player, "p", new PveClaimRequest(runId, SharedContract.Version));
        Assert.True(claimed.Succeeded, claimed.Message);
        _db.ChangeTracker.Clear();
        var slot = await _db.RegionHunts.SingleAsync(h => h.Slot == 0);
        Assert.Equal(HuntState.Refilling, slot.State);
        Assert.NotNull(slot.RefillAt);
    }

    [Fact]
    public async Task ARunBegunBeforeItsHuntWasTakenPaysNothing()
    {
        await RealmAsync(Cleansed());
        var hunt = (await BoardAsync()).Hunts[1];
        Assert.True((await Hunts.TakeAsync(_realm, Player, "r1", 1, hunt.SiteId)).Succeeded);
        var (_, runId) = await Pve.BeginAsync(_realm, Player, await HereAsync(hunt.SiteId!));

        // Dropped and taken again (a later hunt on the same place) after the run began.
        (await _db.PveRuns.SingleAsync()).StartedAt = DateTime.UtcNow.AddMinutes(-5);
        (await _db.RegionHunts.SingleAsync(h => h.Slot == 1)).OpenedAt = DateTime.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();

        var (claimed, _, _) = await Pve.ClaimAsync(_realm, Player, "p", new PveClaimRequest(runId, SharedContract.Version));
        Assert.Equal(PveError.SiteClosed, claimed.Error);
        Assert.Equal(HuntState.Open, (await _db.RegionHunts.AsNoTracking().SingleAsync(h => h.Slot == 1)).State);
    }

    [Fact]
    public async Task AFightBegunWhileTheHordeHeldTheLand_IsPaidAfterItIsCleansed()
    {
        var region = Cleansed();
        region.Horde = HordeRules.NewHorde(5);
        region.Horde.ReclaimedAtUtcTicks = DateTime.UtcNow.AddMinutes(-1).Ticks;
        await RealmAsync(region);
        var place = HuntRules.Places(region, RegionGenerator.Generate(region)).First();
        var run = new PveRun
        {
            GameInstanceId = _realm, UserId = Player, LocationId = place.SiteId, LocationType = (int)place.Type,
            FighterIdsJson = MarchingArmy.WriteIds(new List<string> { Hero }), StartedAt = DateTime.UtcNow.AddMinutes(-5), FightLevel = place.Level,
        };
        _db.PveRuns.Add(run);
        await _db.SaveChangesAsync();

        var (claimed, _, _) = await Pve.ClaimAsync(_realm, Player, "p", new PveClaimRequest(run.Id, SharedContract.Version));
        Assert.NotEqual(PveError.SiteClosed, claimed.Error);

        // One begun after the land was cleansed, with no hunt, is not.
        var late = new PveRun
        {
            GameInstanceId = _realm, UserId = Player, LocationId = place.SiteId, LocationType = (int)place.Type,
            FighterIdsJson = MarchingArmy.WriteIds(new List<string> { Hero }), StartedAt = DateTime.UtcNow.AddSeconds(-30), FightLevel = place.Level,
        };
        _db.PveRuns.Add(late);
        await _db.SaveChangesAsync();
        var (refused, _, _) = await Pve.ClaimAsync(_realm, Player, "p", new PveClaimRequest(late.Id, SharedContract.Version));
        Assert.Equal(PveError.SiteClosed, refused.Error);
    }

    [Fact]
    public async Task OnTodaysRulesEveryPlaceStillOpens()
    {
        var region = Cleansed(ruleSet: WorldRuleSets.Today);
        await RealmAsync(region);
        var (begun, _) = await Pve.BeginAsync(_realm, Player, await HereAsync(TestWorld.DungeonIn(region)));
        Assert.True(begun.Succeeded, begun.Message);
        Assert.Equal(HuntError.NotOffered, (await Hunts.BoardAsync(_realm, Player, "r1")).Error);
    }
}
