using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

public enum RealmDeleteOutcome
{
    Deleted,
    NotFound,

    /// <summary>Only the realm's founder may delete it.</summary>
    NotOwner,

    /// <summary>Another herald has joined: the realm is theirs too now, so it stays.</summary>
    HasMembers
}

public enum RealmLeaveOutcome
{
    Left,
    NotFound,

    /// <summary>Not a member: nothing to leave.</summary>
    NotMember,

    /// <summary>The founder cannot leave their own realm; they delete it once it is theirs alone.</summary>
    Owner
}

/// <summary>
/// Getting out of a realm (ClickUp 33, Mike 2026-12-01): a tester forged three realms by accident and could not get rid
/// of them.
///
/// <list type="bullet">
/// <item><b>Delete</b> is the founder's, and only while nobody else has joined (an empty or solo realm). It is soft:
/// <see cref="GameInstance.DeletedAt"/> is stamped and the realm is hidden everywhere (both lists, the membership
/// check, join, and the schedulers' sweeps). Nothing is removed, so a realm deleted by mistake can be put back by hand.</item>
/// <item><b>Leave</b> is a joiner's, and it is full: their land goes back to the wild (no owner, no seat, its garrisons
/// and steward gone, anyone it held prisoner freed), their Bazaar listings and buy orders are deleted (forfeit, not
/// refunded: they gave up everything in the realm), raids and sieges on or by them end, and every row they had in the
/// realm goes, but for what their path has paid them, kept until the season ends so that joining again is not paid twice. Their past seasons' results stay: they are the leaderboards' history, not the realm's.</item>
/// </list>
/// </summary>
public class RealmDepartureService
{
    private readonly ApplicationDbContext _context;
    private readonly ISessionLog _sessionLog;
    private readonly GoldService? _gold;
    private readonly IHubContext<GameHub>? _hub;

    public RealmDepartureService(ApplicationDbContext context, ISessionLog sessionLog, GoldService? gold = null,
        IHubContext<GameHub>? hub = null)
    {
        _context = context;
        _sessionLog = sessionLog;
        _gold = gold;
        _hub = hub;
    }

    /// <summary>Members other than the founder: rows that are not the owner's.</summary>
    public Task<int> OtherMembersAsync(GameInstance realm) =>
        _context.PlayerGameData.CountAsync(p => p.GameInstanceId == realm.Id && p.UserId != realm.OwnerId);

    public async Task<RealmDeleteOutcome> DeleteAsync(Guid gameInstanceId, string userId, DateTime? utcNow = null)
    {
        var realm = await _context.GameInstances.FirstOrDefaultAsync(g => g.Id == gameInstanceId && g.DeletedAt == null);
        if (realm == null) return RealmDeleteOutcome.NotFound;
        if (realm.OwnerId != userId) return RealmDeleteOutcome.NotOwner;
        if (await OtherMembersAsync(realm) > 0) return RealmDeleteOutcome.HasMembers;

        realm.DeletedAt = utcNow ?? DateTime.UtcNow;
        await _context.SaveChangesAsync();
        _sessionLog.Log("REALM-DELETE", $"instance={realm.Id} user={userId} name=\"{realm.Name}\"");
        return RealmDeleteOutcome.Deleted;
    }

    public Task<RealmLeaveOutcome> LeaveAsync(Guid gameInstanceId, string userId, DateTime? utcNow = null) =>
        RealmLock.RunAsync(_context, gameInstanceId, held => LeaveCoreAsync(held, gameInstanceId, userId, utcNow));

    private async Task<RealmLeaveOutcome> LeaveCoreAsync(RealmLock held, Guid gameInstanceId, string userId, DateTime? utcNow)
    {
        var now = utcNow ?? DateTime.UtcNow;
        var realm = await _context.GameInstances.FirstOrDefaultAsync(g => g.Id == gameInstanceId && g.DeletedAt == null);
        if (realm == null) return RealmLeaveOutcome.NotFound;
        if (realm.OwnerId == userId) return RealmLeaveOutcome.Owner;
        if (!await _context.PlayerGameData.AnyAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId))
            return RealmLeaveOutcome.NotMember;

        var id = gameInstanceId;

        // 1. The world: their land goes back to the wild, and their stakes in wild hordes go.
        var world = await held.LoadMapAsync();
        int abandoned = 0;
        if (world != null)
        {
            foreach (var region in WorldRegionBlob.ReadAllRegions(world))
            {
                var node = WorldRegionBlob.FindRegion(world, region.RegionId);
                if (node == null) continue;
                if (region.IsOwnedByPlayer(userId))
                {
                    WorldRegionBlob.Abandon(node, region.Tier);
                    abandoned++;
                }
                else
                {
                    WorldRegionBlob.DropStake(node, userId);
                }
            }
            await held.SaveMapAsync(_hub);
        }

        // 2. Rift contracts they posted or hold end; the other party's gold goes back to them.
        var contracts = await _context.RiftContracts
            .Where(c => c.GameInstanceId == id && (c.OwnerUserId == userId || c.HolderUserId == userId))
            .ToListAsync();
        var refunds = contracts
            .Where(c => RiftRules.IsLive(c.Status) && c.Escrow > 0)
            .Select(c => (To: RiftRules.RefundTo(c.Kind, c.OwnerUserId, c.HolderUserId ?? string.Empty), c.Escrow, c.RiftId))
            .Where(r => !string.IsNullOrEmpty(r.To) && r.To != userId)
            .ToList();
        _context.RiftContracts.RemoveRange(contracts);

        // 3. The Bazaar: their goods and orders go, forfeit. A sold listing is the buyer's history and stays.
        _context.MarketplaceListings.RemoveRange(_context.MarketplaceListings.Where(l =>
            l.GameInstanceId == id && l.SellerId == userId && l.Status == ListingStatus.Active));
        _context.MarketOrders.RemoveRange(_context.MarketOrders.Where(o => o.GameInstanceId == id && o.BuyerId == userId));

        // 4. Raids and sieges on or by them end.
        _context.Sieges.RemoveRange(_context.Sieges.Where(s =>
            s.GameInstanceId == id && (s.AttackerUserId == userId || s.DefenderUserId == userId)));
        _context.FactionSieges.RemoveRange(_context.FactionSieges.Where(s => s.GameInstanceId == id && s.DefenderUserId == userId));
        if (await BaseSiegeService.LeaveAsync(held, userId, world, now, _hub)) await held.SaveMapAsync(_hub);
        _context.FactionRaids.RemoveRange(_context.FactionRaids.Where(r => r.GameInstanceId == id && r.DefenderUserId == userId));
        _context.RegionRaids.RemoveRange(_context.RegionRaids.Where(r =>
            r.GameInstanceId == id && (r.UserId == userId || r.DefenderUserId == userId)));

        // 5. Everything else they had in the realm.
        var riftIds = _context.Rifts.Where(r => r.GameInstanceId == id).Select(r => r.Id);
        _context.RiftContributions.RemoveRange(_context.RiftContributions.Where(c => c.UserId == userId && riftIds.Contains(c.RiftId)));
        var goalIds = _context.RealmGoals.Where(g => g.GameInstanceId == id).Select(g => g.Id);
        _context.RealmGoalShares.RemoveRange(_context.RealmGoalShares.Where(s => s.UserId == userId && goalIds.Contains(s.GoalId)));

        _context.PveRuns.RemoveRange(_context.PveRuns.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.PlayerParties.RemoveRange(_context.PlayerParties.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.PlayerOtherWorlds.RemoveRange(_context.PlayerOtherWorlds.Where(r => r.GameInstanceId == id && r.UserId == userId));
        // Or they would come back as a new player at their old depth.
        _context.PlayerDelves.RemoveRange(_context.PlayerDelves.Where(r => r.GameInstanceId == id && r.UserId == userId));
        // Their attempts at the Sovereign's Echo, and their part of its pool. What they did to it stays done, and their share is kept.
        var poolShrank = await SovereignService.LeaveAsync(_context, _hub, id, userId);
        // Their road with them (the regions cascade from the traveller, but say so: not every store cascades what it hasn't loaded).
        // A road walked takes its banner off the realm's star map (#20): told once the leaving is saved.
        bool hadRoad = await _context.RiftbornTravellers.AnyAsync(t => t.GameInstanceId == id && t.UserId == userId && t.Road > 0);
        _context.RiftbornRegions.RemoveRange(_context.RiftbornRegions.Where(r => r.Traveller!.GameInstanceId == id && r.Traveller.UserId == userId));
        _context.RiftbornTravellers.RemoveRange(_context.RiftbornTravellers.Where(r => r.GameInstanceId == id && r.UserId == userId));
        var bannerGone = await UnderworldService.LeaveAsync(_context, _hub, id, userId);
        await FurnaceService.LeaveAsync(_context, id, userId);
        _context.AutoFightReports.RemoveRange(_context.AutoFightReports.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.BloodiedCharacters.RemoveRange(_context.BloodiedCharacters.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.PlayerSiteClears.RemoveRange(_context.PlayerSiteClears.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.SeasonScores.RemoveRange(_context.SeasonScores.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.Letters.RemoveRange(_context.Letters.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.PlayerMaterials.RemoveRange(_context.PlayerMaterials.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.PlayerGold.RemoveRange(_context.PlayerGold.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.ItemGrants.RemoveRange(_context.ItemGrants.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.ItemLedgerStates.RemoveRange(_context.ItemLedgerStates.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.ItemHistories.RemoveRange(_context.ItemHistories.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.TavernRecruits.RemoveRange(_context.TavernRecruits.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.TavernLures.RemoveRange(_context.TavernLures.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.TavernStates.RemoveRange(_context.TavernStates.Where(r => r.GameInstanceId == id && r.UserId == userId));
        await RoadRecord.StripAsync(_context, id, userId);
        _context.QuestBoardStates.RemoveRange(_context.QuestBoardStates.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.PlayerQuests.RemoveRange(_context.PlayerQuests.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.HiringCandidates.RemoveRange(_context.HiringCandidates.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.HiredWorkers.RemoveRange(_context.HiredWorkers.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.HiringStates.RemoveRange(_context.HiringStates.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.RegionFortifications.RemoveRange(_context.RegionFortifications.Where(r => r.GameInstanceId == id && r.UserId == userId));
        // Their land's went with the land above; this is for a row an older server left.
        _context.RegionBuilds.RemoveRange(_context.RegionBuilds.Where(r => r.GameInstanceId == id && r.OwnerUserId == userId));
        _context.RegionHunts.RemoveRange(_context.RegionHunts.Where(r => r.GameInstanceId == id && r.UserId == userId));
        await RegionTendingService.DepartAsync(_context, id, userId);
        _context.HiredCharacters.RemoveRange(_context.HiredCharacters.Where(r => r.GameInstanceId == id && r.UserId == userId));
        _context.TreasureMaps.RemoveRange(_context.TreasureMaps.Where(r => r.GameInstanceId == id && r.UserId == userId));
        var party = await SocialPartyService.DepartAsync(_context, id, userId);
        if (_hub != null)
            held.After(async () => { foreach (var member in party) await SocialPartyService.PushAsync(_hub, null, member, SocialPartyService.Changed, id); });
        // Last, the membership itself: from here they are no longer in the realm.
        _context.PlayerGameData.RemoveRange(_context.PlayerGameData.Where(r => r.GameInstanceId == id && r.UserId == userId));

        await _context.SaveChangesAsync();
        if (poolShrank != null) await poolShrank();
        if (bannerGone != null) await bannerGone();
        if (hadRoad) await RiftbornWorldService.TellStarAsync(_context, _hub, id, await RiftbornWorldService.SeasonAsync(_context, id));

        if (_gold != null)
        {
            foreach (var (to, escrow, riftId) in refunds)
                await _gold.CreditAsync(id, to, escrow, $"rift-contract-member-left rift={riftId}");
        }

        _sessionLog.Log("REALM-LEAVE", $"instance={id} user={userId} regions-to-wild={abandoned} contract-refunds={refunds.Count}");

        return RealmLeaveOutcome.Left;
    }
}
