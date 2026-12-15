using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// ClickUp 33 (Mike 2026-12-01): a realm made by accident can be deleted by its founder while nobody else is in it
/// (soft: hidden everywhere), and a joiner can leave a realm fully: their land back to the wild, their goods and
/// orders forfeit, their raids and sieges ended, their rows gone.
/// </summary>
public class RealmDepartureTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeHubContext _hub = new();

    public void Dispose() => _db.Dispose();

    private RealmDepartureService Departure() => new(_db, new FakeSessionLog(),
        new GoldService(_db, new FakeSessionLog(), NullLogger<GoldService>.Instance), _hub);

    private RealmMembershipService Membership() => new(_db);

    private async Task<GameInstance> RealmAsync()
    {
        var realm = await _db.AddInstanceAsync();
        await _db.AddPlayerSaveAsync(realm.Id, TestIds.Owner, "{}");
        return realm;
    }

    private async Task JoinAsync(GameInstance realm, string userId)
    {
        _db.Users.Add(new ApplicationUser { Id = userId, UserName = userId });
        await _db.AddPlayerSaveAsync(realm.Id, userId, "{}");
    }

    // -----------------------------------------------------------------
    // Delete
    // -----------------------------------------------------------------

    [Fact]
    public async Task TheFounder_DeletesARealmTheyAreAloneIn_AndItIsHiddenButKept()
    {
        var realm = await RealmAsync();

        Assert.Equal(RealmDeleteOutcome.Deleted, await Departure().DeleteAsync(realm.Id, TestIds.Owner));

        var row = await _db.GameInstances.AsNoTracking().SingleAsync(g => g.Id == realm.Id);
        Assert.NotNull(row.DeletedAt);
        // Soft: the founder's data is still there, but they are no longer a member and cannot join again.
        Assert.True(await _db.PlayerGameData.AnyAsync(p => p.GameInstanceId == realm.Id));
        Assert.False(await Membership().IsMemberAsync(realm.Id, TestIds.Owner));
        Assert.Equal(JoinOutcome.NotFound, await Membership().JoinAsync(realm.Id, TestIds.Owner));
    }

    [Fact]
    public async Task ARealmSomeoneElseJoined_CannotBeDeleted()
    {
        var realm = await RealmAsync();
        await JoinAsync(realm, TestIds.Player);

        Assert.Equal(RealmDeleteOutcome.HasMembers, await Departure().DeleteAsync(realm.Id, TestIds.Owner));
        Assert.Null((await _db.GameInstances.AsNoTracking().SingleAsync(g => g.Id == realm.Id)).DeletedAt);
    }

    [Fact]
    public async Task OnlyTheFounder_MayDelete()
    {
        var realm = await RealmAsync();
        Assert.Equal(RealmDeleteOutcome.NotOwner, await Departure().DeleteAsync(realm.Id, TestIds.Player));
    }

    [Fact]
    public async Task AFounderWhoNeverSaved_CanStillDelete()
    {
        var realm = await _db.AddInstanceAsync();
        Assert.Equal(RealmDeleteOutcome.Deleted, await Departure().DeleteAsync(realm.Id, TestIds.Owner));
        Assert.Equal(RealmDeleteOutcome.NotFound, await Departure().DeleteAsync(realm.Id, TestIds.Owner));
    }

    // -----------------------------------------------------------------
    // Leave
    // -----------------------------------------------------------------

    [Fact]
    public async Task TheFounder_CannotLeave()
    {
        var realm = await RealmAsync();
        Assert.Equal(RealmLeaveOutcome.Owner, await Departure().LeaveAsync(realm.Id, TestIds.Owner));
    }

    [Fact]
    public async Task AStranger_HasNothingToLeave()
    {
        var realm = await RealmAsync();
        Assert.Equal(RealmLeaveOutcome.NotMember, await Departure().LeaveAsync(realm.Id, TestIds.Player));
    }

    [Fact]
    public async Task ALeaversLand_GoesBackToTheWild_AndTheirPrisonersAreFreed()
    {
        var realm = await RealmAsync();
        await JoinAsync(realm, TestIds.Player);

        var seat = TestWorld.OwnedBy(TestIds.Player, "r0");
        seat.IsCapital = true;
        var claimed = TestWorld.OwnedBy(TestIds.Player, "r1");
        var owners = TestWorld.OwnedBy(TestIds.Owner, "r2");
        var wild = TestWorld.Region("r3");
        wild.Horde = HordeRules.NewWildHorde(wild.Tier);
        wild.Horde.Stakes.Add(new HordeStake { UserId = TestIds.Player, Broken = 2 });
        wild.Horde.Stakes.Add(new HordeStake { UserId = TestIds.Owner, Broken = 1 });
        var world = TestWorld.Blob(seat, claimed, owners, wild);

        var keep = TestWorld.KeepIn(seat);
        var seatNode = WorldRegionBlob.FindRegion(world, "r0")!;
        WorldRegionBlob.SetGarrison(seatNode, keep, new[] { "hero-1" }, 120);
        WorldRegionBlob.SetSteward(seatNode, "hero-1", "Warrior", 5);
        var held = WorldRegionBlob.EnsureOverride(seatNode, keep);
        held["CapturedCharacterIds"] = new System.Text.Json.Nodes.JsonArray("owners-hero");
        held["CapturedAtUtcTicks"] = DateTime.UtcNow.Ticks;
        await _db.AddWorldAsync(realm.Id, world);

        Assert.Equal(RealmLeaveOutcome.Left, await Departure().LeaveAsync(realm.Id, TestIds.Player));

        var after = await _db.ReadWorldAsync(realm.Id);
        foreach (var id in new[] { "r0", "r1" })
        {
            var region = TestWorld.ReadRegion(after, id);
            Assert.False(region.IsOwnedByPlayer(TestIds.Player));
            Assert.Equal(LocationOwnership.Neutral, region.Ownership);
            Assert.False(region.IsCapital);
            Assert.Null(region.StewardId);
            Assert.True(region.Horde!.Wild);
        }
        var freed = TestWorld.ReadRegion(after, "r0").SiteOverrides[keep];
        Assert.Empty(freed.GarrisonCharacterIds);
        Assert.Empty(freed.CapturedCharacterIds);

        // Someone else's land is untouched, and only the leaver's stake in a wild horde goes.
        Assert.True(TestWorld.ReadRegion(after, "r2").IsOwnedByPlayer(TestIds.Owner));
        var stakes = TestWorld.ReadRegion(after, "r3").Horde!.Stakes;
        Assert.Equal(new[] { TestIds.Owner }, stakes.Select(s => s.UserId));

        Assert.Contains("WorldViewGameDataUpdated", _hub.MethodsSentTo(realm.Id));
    }

    [Fact]
    public async Task ALeaver_LosesEverythingInTheRealm_AndNothingOfAnyoneElse()
    {
        var realm = await RealmAsync();
        await JoinAsync(realm, TestIds.Player);
        await JoinAsync(realm, TestIds.Rival);

        foreach (var user in new[] { TestIds.Player, TestIds.Rival })
        {
            _db.PlayerGold.Add(new PlayerGold { GameInstanceId = realm.Id, UserId = user, SettledGold = 500 });
            _db.Letters.Add(new Letter { GameInstanceId = realm.Id, UserId = user });
            _db.PlayerDelves.Add(new PlayerDelve { GameInstanceId = realm.Id, UserId = user, Deepest = 12 });
            _db.MarketplaceListings.Add(new MarketplaceListing { GameInstanceId = realm.Id, SellerId = user });
            _db.MarketOrders.Add(new MarketOrder { GameInstanceId = realm.Id, BuyerId = user, HeldGold = 100 });
        }
        _db.Sieges.Add(new Siege { GameInstanceId = realm.Id, AttackerUserId = TestIds.Rival, DefenderUserId = TestIds.Player, RegionId = "r0" });
        _db.Sieges.Add(new Siege { GameInstanceId = realm.Id, AttackerUserId = TestIds.Rival, DefenderUserId = TestIds.Owner, RegionId = "r2" });
        _db.RegionRaids.Add(new RegionRaid { GameInstanceId = realm.Id, UserId = TestIds.Player, DefenderUserId = TestIds.Rival, RegionId = "r1" });
        await _db.SaveChangesAsync();

        Assert.Equal(RealmLeaveOutcome.Left, await Departure().LeaveAsync(realm.Id, TestIds.Player));

        Assert.False(await Membership().IsMemberAsync(realm.Id, TestIds.Player));
        Assert.False(await _db.PlayerGold.AnyAsync(g => g.UserId == TestIds.Player));
        Assert.False(await _db.Letters.AnyAsync(l => l.UserId == TestIds.Player));
        // Or they would come back as a new player at their old depth.
        Assert.False(await _db.PlayerDelves.AnyAsync(d => d.UserId == TestIds.Player));
        // Forfeit, not refunded: the listing and the order just go.
        Assert.False(await _db.MarketplaceListings.AnyAsync(l => l.SellerId == TestIds.Player));
        Assert.False(await _db.MarketOrders.AnyAsync(o => o.BuyerId == TestIds.Player));
        Assert.Single(await _db.Sieges.ToListAsync(), s => s.DefenderUserId == TestIds.Owner);
        Assert.False(await _db.Sieges.AnyAsync(s => s.DefenderUserId == TestIds.Player));
        Assert.False(await _db.RegionRaids.AnyAsync());

        // The rival's rows are all still there.
        Assert.True(await Membership().IsMemberAsync(realm.Id, TestIds.Rival));
        Assert.Equal(500, (await _db.PlayerGold.SingleAsync(g => g.UserId == TestIds.Rival)).SettledGold);
        Assert.Equal(12, (await _db.PlayerDelves.SingleAsync(d => d.UserId == TestIds.Rival)).Deepest);
        Assert.True(await _db.MarketplaceListings.AnyAsync(l => l.SellerId == TestIds.Rival));
        Assert.True(await _db.MarketOrders.AnyAsync(o => o.BuyerId == TestIds.Rival));
    }

    [Fact]
    public async Task ALeaverMayComeBack_AsANewPlayer()
    {
        var realm = await RealmAsync();
        await JoinAsync(realm, TestIds.Player);
        await Departure().LeaveAsync(realm.Id, TestIds.Player);

        Assert.Equal(JoinOutcome.Joined, await Membership().JoinAsync(realm.Id, TestIds.Player));
        var row = await _db.PlayerGameData.SingleAsync(p => p.GameInstanceId == realm.Id && p.UserId == TestIds.Player);
        Assert.Equal(RealmMembershipService.NoSaveYet, row.GameData);
    }
}
