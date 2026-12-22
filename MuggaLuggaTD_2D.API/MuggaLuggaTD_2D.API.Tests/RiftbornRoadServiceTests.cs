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
        DroppableItems = new[]
        {
            new ItemTemplate { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon },
            new ItemTemplate { ItemName = "Grips", ItemType = ItemTypes.Gloves },
            new ItemTemplate { ItemName = "Charm", ItemType = ItemTypes.Amulet },
            new ItemTemplate { ItemName = "Mantle", ItemType = ItemTypes.Cape },
        }
    };
    private Guid _realm;
    private Guid _company;

    public void Dispose() => _db.Dispose();

    private static string Contract => SharedContract.Version;

    private ItemLedgerService Items => new(_db, _log, NullLogger<ItemLedgerService>.Instance);
    private GoldService Gold => new(_db, _log, NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet => new(_db, _log, NullLogger<MaterialWalletService>.Instance);
    private TavernService Tavern => new(_db, _content, Wallet, Gold, _log, NullLogger<TavernService>.Instance);
    private WorldPveService Pve => new(_db, _content, Wallet, Gold, Tavern, NullLogger<WorldPveService>.Instance, Items, hub: _hub);
    private PartyService Parties => new(_db, Tavern, _content, Wallet, Gold, _log, NullLogger<PartyService>.Instance, Items);
    private RiftbornWorldService Riftborn => new(_db, _log, _hub);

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

    /// <summary>The one roll a fight (worlds-story §6.1): what it gave is kept through a loss and a step down, and is paid by the win.</summary>
    [Fact]
    public async Task TheRiftforgedRoll_OutlivesALossAndAStepDown_AndIsPaidByTheWin()
    {
        await RealmAsync();
        int road = await RoadAsync();
        await Riftborn.DebugSetRegionAsync(_realm, TestIds.Player, new RiftbornRoadDebugRequest(1, 0, 3, false));
        await BeginAsync(Place(road, 1, 1));
        Assert.Contains("\"0:1\"", (await RowAsync(1)).TopDropsJson);   // rolled at the first begin, hit or miss

        var top = new RunDrop { Kill = 5, Quantity = 1, Item = new StateManagement.Models.ItemSaveData
            { Id = "the-hit", ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon, ItemCount = 1, Rarity = ItemRarityTypes.Riftforged, PowerTier = ItemPowerTier.Tier5 } };
        await SetTopAsync(new() { ["0:1"] = top, ["0:2"] = null });
        await AgeOpenAsync();
        await BeginAsync(Place(road, 1, 2));   // place 1 lost: a step down
        var row = await RowAsync(1);
        Assert.Equal(2, row.Step);
        Assert.Contains("the-hit", row.TopDropsJson);
        Assert.DoesNotContain(await PlannedAsync(), d => d.Item?.Rarity == ItemRarityTypes.Riftforged);   // place 2's was a miss, and stays one

        var won = await WinAsync(Place(road, 1, 1));
        Assert.Equal("the-hit", Assert.Single(won.Items, i => i.Rarity == ItemRarityTypes.Riftforged).Id);
    }

    [Fact]
    public async Task ARefill_RollsForRiftforgedAnew()
    {
        await RealmAsync();
        int road = await RoadAsync();
        await BeginAsync(Place(road, 1, 1));
        await SetTopAsync(new() { ["0:1"] = null, ["0:2"] = null });
        var row = await _db.RiftbornRegions.SingleAsync();
        row.LordFellAt = DateTime.UtcNow - RiftbornWorldRules.RefillAfter - TimeSpan.FromMinutes(1);
        Assert.True(RiftbornWorldService.Settle(row, 30, DateTime.UtcNow));
        Assert.Null(row.TopDropsJson);
    }

    /// <summary>A realm whose season was running when the worlds' rarities came keeps its odds, and rolls nothing new, until its next.</summary>
    [Fact]
    public async Task ASeasonFromBefore_HasNoRiftforgedRoll()
    {
        await RealmAsync();
        (await _db.GameInstances.SingleAsync()).WorldRaritiesFromSeason = 0;
        await _db.SaveChangesAsync();
        int road = await RoadAsync();
        await BeginAsync(Place(road, 1, 1));
        Assert.Null((await RowAsync(1)).TopDropsJson);
    }

    private async Task SetTopAsync(Dictionary<string, RunDrop?> rolled)
    {
        _db.ChangeTracker.Clear();
        (await _db.RiftbornRegions.SingleAsync(r => r.Region == 1)).TopDropsJson =
            System.Text.Json.JsonSerializer.Serialize(rolled, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        await _db.SaveChangesAsync();
    }

    private async Task<List<RunDrop>> PlannedAsync() => WorldPveService.DropsOf(await _db.PveRuns.AsNoTracking().SingleAsync(r => r.ClaimedAt == null))!;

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

    private async Task<PveClaimResponse> FreeAsync(int road, int region)
    {
        for (int place = 1; place < RiftbornWorldRules.Places; place++) await WinAsync(Place(road, region, place));
        return await WinAsync(Place(road, region, Seat));
    }

    [Fact]
    public async Task AFirstFreeing_PaysAChest_ItsPoints_AndTheFirstLordOfItsTier_HisInfluence()
    {
        await RealmAsync();
        int road = await RoadAsync();
        var place = await WinAsync(Place(road, 1, 1));
        Assert.Null(place.Road!.ChestItemIds);   // a held place frees nothing
        Assert.Null(place.Road.InfluenceItemId);
        Assert.Equal(0, place.Road.FirstFreedPoints);
        for (int p = 2; p < RiftbornWorldRules.Places; p++) await WinAsync(Place(road, 1, p));
        var lord = await WinAsync(Place(road, 1, Seat));

        Assert.Equal(20, lord.Road!.FirstFreedPoints);
        Assert.Equal(QuestRules.ChestPieces, lord.Road.ChestItemIds!.Count);
        var ids = lord.Items.Select(i => i.Id).ToHashSet();
        Assert.All(lord.Road.ChestItemIds, id => Assert.Contains(id, ids));   // in the claim's items, so the client keeps them
        var influenced = lord.Items.Single(i => i.Id == lord.Road.InfluenceItemId);   // certain: the first lord of tier V
        Assert.Equal(BossInfluenceRules.RiftTear, influenced.BossInfluence);
        Assert.True(influenced.Rarity >= ItemRarityTypes.Magic);
        Assert.All(lord.Items, i => Assert.True((int)i.PowerTier >= 5, $"{i.ItemName} is tier {i.PowerTier}"));
        foreach (var id in ids) Assert.True(await _db.ItemGrants.AnyAsync(g => g.ItemId == id), $"{id} was not granted");
    }

    [Fact]
    public async Task AFreeingAgain_AfterARefill_PaysNoChestAndNoPoints()
    {
        await RealmAsync();
        int road = await RoadAsync();
        await Riftborn.DebugSetRegionAsync(_realm, TestIds.Player, new RiftbornRoadDebugRequest(1, 0b1111, 1, false));
        var row = await _db.RiftbornRegions.SingleAsync(r => r.Region == 1);
        row.LordFellAt = DateTime.UtcNow.AddHours(-2);
        await _db.SaveChangesAsync();
        var lord = await FreeAsync(road, 1);
        Assert.True(lord.Road!.LordFell);
        Assert.Null(lord.Road.ChestItemIds);
        Assert.Equal(0, lord.Road.FirstFreedPoints);
        Assert.All(lord.Items, i => Assert.True((int)i.PowerTier >= RiftbornWorldRules.LowestGearTier(5, 2)));
    }

    [Fact]
    public async Task ARoadPiece_IsOfItsRegionsLowestGearTier_OrBetter()
    {
        await RealmAsync();
        int road = await RoadAsync();
        await Riftborn.DebugSetRegionAsync(_realm, TestIds.Player, new RiftbornRoadDebugRequest(5, 0, 5, false));
        for (int place = 1; place < RiftbornWorldRules.Places; place++)
        {
            var won = await WinAsync(Place(road, 5, place));
            Assert.All(won.Items, i => Assert.True((int)i.PowerTier >= 8, $"{i.ItemName} is tier {i.PowerTier}"));   // VII at step 5
        }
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

    // ---- The star map (next-direction #20) ----

    private int StarSignals => _hub.Sent.Count(s => s.Method == RiftbornWorldService.StarChangedEvent && s.Group == _realm.ToString());

    /// <summary>The rival passes the trial too, and takes a road.</summary>
    private async Task<int> RivalRoadAsync()
    {
        await Riftborn.DebugSetWonAsync(_realm, TestIds.Rival, RiftbornWorldRules.GatePlaces);
        return (await Riftborn.RoadAsync(_realm, TestIds.Rival)).Road;
    }

    [Fact]
    public async Task TheStar_IsShutToAPlayerWhoHasNotPassedTheTrial()
    {
        await RealmAsync(passed: false);
        Assert.Null(await Riftborn.StarAsync(_realm, TestIds.Player));
    }

    [Fact]
    public async Task TheStar_ShowsEveryBannerAndWhoFreedWhat_ButNobodysStepsOrDrops()
    {
        await RealmAsync();
        int mine = await RoadAsync();
        int theirs = await RivalRoadAsync();
        Assert.NotEqual(mine, theirs);   // the road fewest players have
        // Region 2's lord fell: region 1 counts as freed once, and region 3 is open to the player.
        await Riftborn.DebugSetRegionAsync(_realm, TestIds.Player, new RiftbornRoadDebugRequest(2, 0b1111, 4, false));

        var star = await Riftborn.StarAsync(_realm, TestIds.Rival);
        Assert.NotNull(star);
        Assert.Equal(theirs, star!.MyRoad);
        var player = star.Travellers.Single(t => t.UserId == TestIds.Player);
        Assert.Equal(mine, player.Road);
        Assert.Equal(3, player.Reached);
        Assert.Equal(0b11, player.FirstFreed);
        Assert.Equal(TestIds.Player, player.Name);
        Assert.Equal(1, star.Travellers.Single(t => t.UserId == TestIds.Rival).Reached);
        Assert.Equal(new[] { (mine, 1), (mine, 2) }, star.Regions.Select(r => (r.Road, r.Region)));
        Assert.All(star.Regions, r => Assert.Equal(new[] { TestIds.Player }, r.FreedBy));
    }

    [Fact]
    public async Task TheStar_ListsWhoFreedARegion_FirstFirst()
    {
        await RealmAsync();
        int mine = await RoadAsync();
        // A second player on the same road: five more take the other roads first.
        for (int other = 0; other < RiftbornWorldRules.Roads - 1; other++)
        {
            var id = $"walker-{other}";
            _db.RiftbornTravellers.Add(new RiftbornTraveller { GameInstanceId = _realm, SeasonNumber = 1, UserId = id, Road = other + 1 == mine ? RiftbornWorldRules.Roads : other + 1 });
        }
        await _db.SaveChangesAsync();
        int theirs = await RivalRoadAsync();
        Assert.Equal(mine, theirs);
        await Riftborn.DebugSetRegionAsync(_realm, TestIds.Rival, new RiftbornRoadDebugRequest(1, 0b1111, 0, false));
        await Riftborn.DebugSetRegionAsync(_realm, TestIds.Player, new RiftbornRoadDebugRequest(1, 0b1111, 0, false));

        var star = await Riftborn.StarAsync(_realm, TestIds.Player);
        Assert.Equal(new[] { TestIds.Rival, TestIds.Player }, star!.Regions.Single(r => r.Road == mine && r.Region == 1).FreedBy);
        Assert.Equal(RiftbornWorldRules.Roads + 1, star.Travellers.Count);
        Assert.Equal("Unknown", star.Travellers.Single(t => t.UserId == "walker-0").Name);
    }

    [Fact]
    public async Task TheRealmIsTold_WhenARoadIsGiven_AndWhenARegionIsFirstFreed_NotWhenItIsFreedAgain()
    {
        await RealmAsync();
        int road = await RoadAsync();
        Assert.Equal(1, StarSignals);
        await RoadAsync();
        Assert.Equal(1, StarSignals);   // a look at a road already given tells nobody

        for (int place = 1; place < RiftbornWorldRules.Places; place++) await WinAsync(Place(road, 1, place));
        Assert.Equal(1, StarSignals);
        await WinAsync(Place(road, 1, Seat));
        Assert.Equal(2, StarSignals);

        // It fills again; freed a second time, the banner does not move.
        var row = await _db.RiftbornRegions.SingleAsync(r => r.Region == 1);
        row.LordFellAt = DateTime.UtcNow - RiftbornWorldRules.RefillAfter;
        await _db.SaveChangesAsync();
        for (int place = 1; place < RiftbornWorldRules.Places; place++) await WinAsync(Place(road, 1, place));
        await WinAsync(Place(road, 1, Seat));
        Assert.Equal(2, StarSignals);
        Assert.Equal(new RiftbornStarChangedDto(1), _hub.LastPayloadOf(RiftbornWorldService.StarChangedEvent));
    }

    [Fact]
    public async Task ARefusedBegin_TellsNobodyOfARoadItNeverSaved()
    {
        await RealmAsync(abroad: false);
        Assert.Contains("beyond the Riftborn's gate", await RefusedAsync(Place(1, 1, 1)));
        Assert.Equal(0, StarSignals);
        _db.ChangeTracker.Clear();
        Assert.Equal(0, (await _db.RiftbornTravellers.SingleAsync(t => t.UserId == TestIds.Player)).Road);
    }

    [Fact]
    public async Task APlayerWhoLeaves_TakesTheirBannerOffTheStar()
    {
        await RealmAsync();
        await RoadAsync();
        await RivalRoadAsync();
        int before = StarSignals;
        Assert.Equal(RealmLeaveOutcome.Left, await new RealmDepartureService(_db, _log, Gold, _hub).LeaveAsync(_realm, TestIds.Player));
        Assert.Equal(before + 1, StarSignals);
        _db.ChangeTracker.Clear();
        Assert.DoesNotContain((await Riftborn.StarAsync(_realm, TestIds.Rival))!.Travellers, t => t.UserId == TestIds.Player);
    }
}
