using Enums;
using Items.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// A player's road through the Riftborn's world (design riftborn-world §5, §6, Unity repo; next-direction #19): the road is
/// given once the trial is passed, its places are fought from abroad, the seat opens last, a lord's fall opens the next region,
/// refills come back a step stronger, and losses ease a place until its region is first freed.
/// </summary>
public class RiftbornRoadServiceTests : IDisposable
{
    private const string Hero = "hero";
    private const int Seat = RiftbornWorldRules.SeatIndex;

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

    private ItemLedgerService Items => new(_db, _log, NullLogger<ItemLedgerService>.Instance);
    private GoldService Gold => new(_db, _log, NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet => new(_db, _log, NullLogger<MaterialWalletService>.Instance);
    private TavernService Tavern => new(_db, _content, Wallet, Gold, _log, NullLogger<TavernService>.Instance);
    private WorldPveService Pve => new(_db, _content, Wallet, Gold, Tavern, NullLogger<WorldPveService>.Instance, Items);
    private PartyService Parties => new(_db, Tavern, _content, Wallet, Gold, _log, NullLogger<PartyService>.Instance, Items);
    private RiftbornWorldService Riftborn => new(_db, _log);

    /// <summary>A realm whose gate is open, the player through the trial, and their company abroad beyond it.</summary>
    private async Task RealmAsync(bool passed = true, bool abroad = true)
    {
        var instance = await _db.AddInstanceAsync();
        _realm = instance.Id;
        var capital = TestWorld.OwnedBy(TestIds.Player, "r1");
        capital.IsCapital = true;
        await _db.AddWorldAsync(_realm, TestWorld.Blob(capital, TestWorld.Region("r2", 1, 0, tier: 3), TestWorld.OwnedBy(TestIds.Rival, "r4")));
        foreach (var user in new[] { TestIds.Player, TestIds.Rival })
        {
            _db.Users.Add(new ApplicationUser { Id = user, UserName = user, DisplayName = user });
            await _db.AddPlayerSaveAsync(_realm, user, TestSave.ToJson(TestSave.Roster(TestSave.Character(Hero))));
        }
        var company = new PlayerParty
        {
            GameInstanceId = _realm, UserId = TestIds.Player, Name = "The Vanguard", State = CompanyState.Idle, RegionId = "r1",
            SiteId = TestWorld.KeepIn(capital), CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { Hero }),
        };
        _db.PlayerParties.Add(company);
        var now = DateTime.UtcNow;
        _db.Rifts.Add(new Rift
        {
            GameInstanceId = _realm, SeasonNumber = 1, Kind = RiftKind.Great, EventNumber = 1, RegionId = "r2", Stage = RiftStage.Open,
            OmenAt = now.AddHours(-2), OpensAt = now.AddHours(-1), ClosesAt = now.AddHours(1), BreachMax = 1, Breach = 1,
            SealedAt = now.AddMinutes(-20), SealedByUserId = TestIds.Rival,
        });
        await _db.SaveChangesAsync();
        _company = company.Id;
        if (!passed) return;
        await Riftborn.DebugSetWonAsync(_realm, TestIds.Player, RiftbornWorldRules.GatePlaces);
        if (!abroad) return;
        var (outcome, _) = await Parties.PortalAsync(_realm, TestIds.Player, _company, new PartyPortalRequest("riftborn", Contract));
        Assert.True(outcome.Succeeded, outcome.Message);
    }

    private async Task<int> RoadAsync() => (await Riftborn.RoadAsync(_realm, TestIds.Player)).Road;

    private static string Place(int road, int region, int place) => RiftbornWorldRules.PlaceId(road, region, place);

    private PveBeginRequest Ask(string site, string? key = null, int empower = 0) =>
        new(site, Contract, null, _company, AttemptKey: key, Empower: empower);

    private async Task<(Guid Run, RiftEncounterDto Encounter)> BeginAsync(string site, string? key = null)
    {
        var (outcome, run, encounter) = await Pve.BeginRoadAsync(_realm, TestIds.Player, Ask(site, key));
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.NotNull(encounter);
        return (run, encounter!);
    }

    private async Task<string> RefusedAsync(string site)
    {
        var (outcome, run, encounter) = await Pve.BeginRoadAsync(_realm, TestIds.Player, Ask(site));
        Assert.False(outcome.Succeeded);
        Assert.Equal(Guid.Empty, run);
        Assert.Null(encounter);
        return outcome.Message;
    }

    private async Task<PveClaimResponse> WinAsync(string site)
    {
        var (run, _) = await BeginAsync(site);
        var row = await _db.PveRuns.SingleAsync(r => r.Id == run);
        row.StartedAt = DateTime.UtcNow.AddMinutes(-10);
        await _db.SaveChangesAsync();
        var (outcome, response, world) = await Pve.ClaimAsync(_realm, TestIds.Player, TestIds.Player, new PveClaimRequest(run, Contract, KillCount: 10000));
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Null(world);   // the road changes no land of the realm's
        Assert.NotNull(response!.Road);
        return response;
    }

    /// <summary>Every open run began <paramref name="minutes"/> ago: fought long enough for its end to count.</summary>
    private async Task AgeOpenAsync(double minutes = 5)
    {
        foreach (var run in await _db.PveRuns.Where(r => r.ClaimedAt == null).ToListAsync()) run.StartedAt = DateTime.UtcNow.AddMinutes(-minutes);
        await _db.SaveChangesAsync();
    }

    private async Task<RiftbornRegion> RowAsync(int region)
    {
        _db.ChangeTracker.Clear();
        return await _db.RiftbornRegions.AsNoTracking().SingleAsync(r => r.Region == region);
    }

    private async Task<RiftbornRoadRegionDto> SeenAsync(int region) =>
        (await Riftborn.RoadAsync(_realm, TestIds.Player)).Regions.Single(r => r.Region == region);

    [Fact]
    public async Task NoRoad_UntilTheTrialIsPassed_ThenOneIsGivenAtTheFirstLook()
    {
        await RealmAsync(passed: false);
        Assert.Equal(0, await RoadAsync());
        await Riftborn.DebugSetWonAsync(_realm, TestIds.Player, RiftbornWorldRules.GatePlaces);
        int road = await RoadAsync();
        Assert.InRange(road, 1, RiftbornWorldRules.Roads);
        Assert.Equal(road, await RoadAsync());   // given once
        var seen = await Riftborn.RoadAsync(_realm, TestIds.Player);
        Assert.Equal(RiftbornWorldRules.RegionsPerRoad, seen.Regions.Count);
        Assert.True(seen.Regions[0].Open);
        Assert.False(seen.Regions[1].Open);
    }

    [Fact]
    public async Task APlaceWon_IsFree_AndPaysOnce()
    {
        await RealmAsync();
        int road = await RoadAsync();
        var won = await WinAsync(Place(road, 1, 1));
        Assert.Equal(1, won.Road!.Place);
        Assert.False(won.Road.LordFell);
        Assert.True(won.Experience > 0);
        Assert.True(won.Gold > 0);
        Assert.False(RiftbornWorldRules.IsHeld((await RowAsync(1)).Freed, 1));
        Assert.Contains("freed that place already", await RefusedAsync(Place(road, 1, 1)));
    }

    [Fact]
    public async Task TheSeat_OpensLast_AndItsLordsFall_OpensTheNextRegion()
    {
        await RealmAsync();
        int road = await RoadAsync();
        Assert.Contains("open to you yet", await RefusedAsync(Place(road, 2, 1)));
        Assert.Contains("3 more to go", await RefusedAsync(Place(road, 1, Seat)));
        for (int place = 1; place < RiftbornWorldRules.Places; place++) await WinAsync(Place(road, 1, place));
        var lord = await WinAsync(Place(road, 1, Seat));
        Assert.True(lord.Road!.LordFell);
        Assert.True(lord.Road.NextOpened);
        Assert.NotNull(lord.Road.RefillsAt);
        Assert.True((await SeenAsync(2)).Open);
        await BeginAsync(Place(road, 2, 1));
    }

    [Fact]
    public async Task OnlyACompanyBeyondTheGate_MayFight_AndNobodysCrystals()
    {
        await RealmAsync(abroad: false);
        int road = await RoadAsync();
        Assert.Contains("not beyond the Riftborn's gate", await RefusedAsync(Place(road, 1, 1)));

        var (outcome, _) = await Parties.PortalAsync(_realm, TestIds.Player, _company, new PartyPortalRequest("riftborn", Contract));
        Assert.True(outcome.Succeeded, outcome.Message);
        var (empowered, _, _) = await Pve.BeginRoadAsync(_realm, TestIds.Player, Ask(Place(road, 1, 1), empower: 1));
        Assert.False(empowered.Succeeded);

        int other = road % RiftbornWorldRules.Roads + 1;
        Assert.Contains("not yours", await RefusedAsync(Place(other, 1, 1)));
    }

    [Fact]
    public async Task ABeginSentAgain_IsTheSameFight_AndNoLoss()
    {
        await RealmAsync();
        int road = await RoadAsync();
        await Riftborn.DebugSetRegionAsync(_realm, TestIds.Player, new RiftbornRoadDebugRequest(1, 0, 2, false));
        var (first, _) = await BeginAsync(Place(road, 1, 1), key: "k1");
        var (again, _) = await BeginAsync(Place(road, 1, 1), key: "k1");
        Assert.Equal(first, again);
        var row = await RowAsync(1);
        Assert.Equal(2, row.Step);
        Assert.Equal(0, row.Losses);
    }

    [Fact]
    public async Task AFightLeftOpen_IsALoss_AtTheNextBegin_AndEasesThePlaceUntilTheRegionIsFreed()
    {
        await RealmAsync();
        int road = await RoadAsync();
        await Riftborn.DebugSetRegionAsync(_realm, TestIds.Player, new RiftbornRoadDebugRequest(1, 0, 2, false));
        var (_, before) = await BeginAsync(Place(road, 1, 1));
        await AgeOpenAsync();
        await BeginAsync(Place(road, 1, 1));   // the first was never won
        var row = await RowAsync(1);
        Assert.Equal(1, row.Step);
        Assert.Equal(1, RiftbornWorldRules.LossesAt(row.Losses, 1));

        await AgeOpenAsync();
        await BeginAsync(Place(road, 1, 1));
        await AgeOpenAsync();
        var (_, eased) = await BeginAsync(Place(road, 1, 1));   // three lost now
        Assert.Equal(3, RiftbornWorldRules.LossesAt((await RowAsync(1)).Losses, 1));
        Assert.Equal(RiftbornWorldRules.RoadLevel(5, 0, 1), eased.Level);
        Assert.True(eased.Level < before.Level);
        Assert.Equal(0, eased.Empower);
        Assert.Equal(0, eased.Step);
    }

    [Fact]
    public async Task AFightGivenUp_IsALoss_AndBloodiesNobody()
    {
        await RealmAsync();
        int road = await RoadAsync();
        await Riftborn.DebugSetRegionAsync(_realm, TestIds.Player, new RiftbornRoadDebugRequest(1, 0, 3, false));
        var (run, _) = await BeginAsync(Place(road, 1, 2));
        await AgeOpenAsync();
        var (outcome, response) = await Pve.LoseRoadAsync(_realm, TestIds.Player, run);
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Empty(response!.Bloodied);
        var row = await RowAsync(1);
        Assert.Equal(2, row.Step);
        Assert.Equal(1, RiftbornWorldRules.LossesAt(row.Losses, 2));
        Assert.Empty(await _db.BloodiedCharacters.ToListAsync());
    }

    [Fact]
    public async Task AFightGivenUpAtOnce_IsNoLoss_AndEasesNothing()
    {
        await RealmAsync();
        int road = await RoadAsync();
        await Riftborn.DebugSetRegionAsync(_realm, TestIds.Player, new RiftbornRoadDebugRequest(1, 0, 3, false));
        for (int i = 0; i < 4; i++)
        {
            var (run, _) = await BeginAsync(Place(road, 1, 1));
            var (outcome, _) = await Pve.LoseRoadAsync(_realm, TestIds.Player, run);
            Assert.True(outcome.Succeeded, outcome.Message);
        }
        await BeginAsync(Place(road, 1, 1));
        await BeginAsync(Place(road, 1, 1));   // the one before left open, but not fought
        var row = await RowAsync(1);
        Assert.Equal(3, row.Step);
        Assert.Equal(0, row.Losses);
    }

    [Fact]
    public async Task ALossThatWeakensTheRegion_RollsItsPlacesDropsAgain()
    {
        await RealmAsync();
        int road = await RoadAsync();
        await Riftborn.DebugSetRegionAsync(_realm, TestIds.Player, new RiftbornRoadDebugRequest(1, 0, 3, false));
        await BeginAsync(Place(road, 1, 2));
        await BeginAsync(Place(road, 1, 1));   // place 2's plan kept, as nothing was lost: it was left at once
        Assert.NotNull((await RowAsync(1)).DropsJson);
        await AgeOpenAsync();
        await BeginAsync(Place(road, 1, 3));   // place 1 lost: a step down
        var row = await RowAsync(1);
        Assert.Equal(2, row.Step);
        Assert.DoesNotContain("\"2\"", row.DropsJson ?? "");   // rolled at step 3: gone
    }

    [Fact]
    public async Task AFightOfAnEarlierRefill_CountsNoLoss()
    {
        await RealmAsync();
        int road = await RoadAsync();
        await Riftborn.DebugSetRegionAsync(_realm, TestIds.Player, new RiftbornRoadDebugRequest(1, 0, 3, false));
        await BeginAsync(Place(road, 1, 1));
        var row = await _db.RiftbornRegions.SingleAsync(r => r.Region == 1);
        row.Refill = 1;   // it filled again since that fight began
        await _db.SaveChangesAsync();
        await AgeOpenAsync();
        await BeginAsync(Place(road, 1, 2));
        var after = await RowAsync(1);
        Assert.Equal(3, after.Step);
        Assert.Equal(0, after.Losses);
    }

    [Fact]
    public async Task ARegionNotYetOpen_GetsNoRow()
    {
        await RealmAsync();
        int road = await RoadAsync();
        Assert.Contains("open to you yet", await RefusedAsync(Place(road, 4, 1)));
        Assert.Empty(await _db.RiftbornRegions.Where(r => r.Region == 4).ToListAsync());
    }

    [Fact]
    public async Task AFreedRegion_FillsAgainOnce_AStepStronger_HoweverLongItWaited()
    {
        await RealmAsync();
        int road = await RoadAsync();
        await Riftborn.DebugSetRegionAsync(_realm, TestIds.Player, new RiftbornRoadDebugRequest(1, 0b1111, 4, false));
        var row = await _db.RiftbornRegions.SingleAsync(r => r.Region == 1);
        row.LordFellAt = DateTime.UtcNow.AddHours(-3);   // three refills' worth
        await _db.SaveChangesAsync();

        var seen = await SeenAsync(1);
        Assert.Equal(0, seen.Freed);
        Assert.Equal(5, seen.Step);

        await BeginAsync(Place(road, 1, 1));   // settles it for good
        var after = await RowAsync(1);
        Assert.Equal(1, after.Refill);
        Assert.Equal(5, after.Step);
        Assert.Null(after.LordFellAt);
        Assert.NotNull(after.FirstFreedAt);   // the next region stays open
        Assert.True((await SeenAsync(2)).Open);
        Assert.Equal(5, (await RowAsync(1)).Step);   // and a second look adds nothing
    }

    [Fact]
    public async Task AWin_FromBeforeARefill_PaysNothing()
    {
        await RealmAsync();
        int road = await RoadAsync();
        var (run, _) = await BeginAsync(Place(road, 1, 1));
        var row = await _db.RiftbornRegions.SingleAsync(r => r.Region == 1);
        row.Refill = 1;   // the region filled again since
        var pve = await _db.PveRuns.SingleAsync(r => r.Id == run);
        pve.StartedAt = DateTime.UtcNow.AddMinutes(-10);
        await _db.SaveChangesAsync();
        var (outcome, _, _) = await Pve.ClaimAsync(_realm, TestIds.Player, TestIds.Player, new PveClaimRequest(run, Contract, KillCount: 10000));
        Assert.False(outcome.Succeeded);
    }

    [Fact]
    public async Task WhatTheFightShows_IsWhatTheClaimPays()
    {
        await RealmAsync();
        int road = await RoadAsync();
        await Riftborn.DebugSetRegionAsync(_realm, TestIds.Player, new RiftbornRoadDebugRequest(3, 0, 2, false));
        var (_, encounter) = await BeginAsync(Place(road, 3, 1));
        var shown = await Pve.PayOfAsync(_realm, encounter.SiteId!, encounter, null, null, null, null);
        Assert.NotNull(shown);
        _db.PveRuns.RemoveRange(_db.PveRuns);
        await _db.SaveChangesAsync();
        var won = await WinAsync(Place(road, 3, 1));
        Assert.Equal(shown!.Experience, won.Experience);
        Assert.Equal(shown.Gold, won.Gold);
    }

    [Fact]
    public async Task TheRoad_GoesWithTheSeason_AndWithAPlayerWhoLeaves()
    {
        await RealmAsync();
        int road = await RoadAsync();
        await WinAsync(Place(road, 1, 1));
        Assert.NotEmpty(await _db.RiftbornRegions.ToListAsync());
        RiftbornWorldService.ResetRealm(_db, _realm);
        await _db.SaveChangesAsync();
        Assert.Empty(await _db.RiftbornRegions.ToListAsync());

        await Riftborn.DebugSetWonAsync(_realm, TestIds.Player, RiftbornWorldRules.GatePlaces);
        await Riftborn.DebugSetRegionAsync(_realm, TestIds.Player, new RiftbornRoadDebugRequest(2, 1, 0, false));
        Assert.NotEmpty(await _db.RiftbornRegions.ToListAsync());
        Assert.Equal(RealmLeaveOutcome.Left, await new RealmDepartureService(_db, _log, Gold, _hub).LeaveAsync(_realm, TestIds.Player));
        _db.ChangeTracker.Clear();
        Assert.Empty(await _db.RiftbornRegions.ToListAsync());
    }

    [Fact]
    public async Task TheSeatsFight_IsFoughtAsAHeart_AndEveryOtherAsABreach()
    {
        await RealmAsync();
        int road = await RoadAsync();
        var (_, held) = await BeginAsync(Place(road, 1, 1));
        Assert.Equal(0, held.SiteIndex);
        Assert.Equal(RiftbornWorldRules.RegionId(road, 1), held.RegionId);
        var seat = WorldPveService.RoadEncounter(_realm, 1, road, 1, Seat, 0, 0).Encounter;
        Assert.True(RiftRules.HasRiftLord(seat.Kind, seat.SiteIndex));
        Assert.False(RiftRules.HasRiftLord(held.Kind, held.SiteIndex));
    }
}
