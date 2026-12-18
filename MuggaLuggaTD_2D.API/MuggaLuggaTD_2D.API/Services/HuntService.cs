using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

public enum HuntError
{
    None,
    WorldNotFound,
    RegionNotFound,
    NotOffered,
    Refused
}

public record HuntOutcome(HuntError Error, HuntBoardResponse? Board = null, string? Message = null)
{
    public bool Succeeded => Error == HuntError.None;
}

/// <summary>
/// Hunts from the village (bases B3b, docs/design/bases.md §4.2, Unity repo): a player's three slots in a region they hold, rolled
/// and kept here and sent only to them. Nothing ticks: an emptied slot is rolled when it is next read after its refill time.
/// Every write runs under the realm's lock (the controller and the PvE claim take it), with a revision on each row as a backstop.
/// </summary>
public class HuntService
{
    private readonly ApplicationDbContext _context;

    public HuntService(ApplicationDbContext context)
    {
        _context = context;
    }

    /// <summary>The clock, settable by tests.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>The three slots, rolling those due. Under the realm's lock: it may write.</summary>
    public async Task<HuntOutcome> BoardAsync(Guid realm, string userId, string regionId)
    {
        var (error, region, layout) = await LandAsync(realm, regionId);
        if (error != HuntError.None) return new HuntOutcome(error);
        if (!HuntRules.IsOffered(region!, layout!, userId))
            return new HuntOutcome(HuntError.NotOffered, Message: "Only the village of land you hold, cleansed, offers hunts.");

        var rows = await SettleAsync(realm, userId, region!, layout!);
        await _context.SaveChangesAsync();
        return new HuntOutcome(HuntError.None, Board(region!, layout!, rows));
    }

    /// <summary>
    /// Every hunt this player holds in the realm, as stored: nothing is rolled, so it is safe to read whenever a region is drawn.
    /// A slot whose refill is due shows as refilling until its village's board is next read.
    /// </summary>
    public async Task<HuntBoardResponse> MineAsync(Guid realm, string userId)
    {
        var rows = await _context.RegionHunts.AsNoTracking()
            .Where(h => h.GameInstanceId == realm && h.UserId == userId)
            .OrderBy(h => h.RegionId).ThenBy(h => h.Slot)
            .ToListAsync();
        var hunts = new List<HuntDto>();
        if (rows.Count == 0) return new HuntBoardResponse(null, hunts, Clock());
        var map = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == realm);
        var world = map == null ? null : JsonNode.Parse(map.GameData);
        foreach (var row in rows)
        {
            // Land no longer theirs keeps no hunt (LandEndings clears it; this is for a row an older server left).
            var node = WorldRegionBlob.FindRegion(world, row.RegionId);
            if (node == null || !WorldRegionBlob.ReadRegion(node).IsOwnedByPlayer(userId)) continue;
            // Another season's land, or a place that no longer stands, is no hunt.
            var resolved = row.SiteId == null ? null : WorldRegionBlob.ResolveSite(world, row.SiteId);
            if (row.State != HuntState.Refilling && (resolved == null || resolved.Region.Seed != row.RegionSeed)) continue;
            hunts.Add(HuntDto.Of(row, resolved?.Site));
        }
        return new HuntBoardResponse(null, hunts, Clock());
    }

    /// <summary>
    /// The board when nothing on it is due to roll (every slot made, of this season's land, none refilled yet, every place still
    /// standing), read without writing; null when <see cref="BoardAsync"/> must settle it under the realm's lock.
    /// </summary>
    public async Task<HuntOutcome?> PeekAsync(Guid realm, string userId, string regionId)
    {
        var (error, region, layout) = await LandAsync(realm, regionId);
        if (error != HuntError.None) return new HuntOutcome(error);
        if (!HuntRules.IsOffered(region!, layout!, userId))
            return new HuntOutcome(HuntError.NotOffered, Message: "Only the village of land you hold, cleansed, offers hunts.");
        var rows = await _context.RegionHunts.AsNoTracking()
            .Where(h => h.GameInstanceId == realm && h.UserId == userId && h.RegionId == region!.RegionId).ToListAsync();
        var now = Clock();
        var places = new HashSet<string>(HuntRules.Places(region!, layout!).Select(s => s.SiteId), StringComparer.Ordinal);
        bool settled = rows.Count == HuntRules.Slots && rows.All(r => r.RegionSeed == region!.Seed
            && (r.State == HuntState.Refilling ? r.RefillAt > now : r.SiteId != null && places.Contains(r.SiteId)));
        return settled ? new HuntOutcome(HuntError.None, Board(region!, layout!, rows)) : null;
    }

    /// <summary>Takes an offered hunt: its place opens to this player.</summary>
    public async Task<HuntOutcome> TakeAsync(Guid realm, string userId, string regionId, int slot, string? siteId) =>
        await OrderAsync(realm, userId, regionId, slot, siteId, (row, now) =>
        {
            if (row.State != HuntState.Offered) return "That hunt is not on offer.";
            row.State = HuntState.Open;
            row.OpenedAt = now;
            return null;
        });

    /// <summary>Drops a hunt, offered or open: the slot fills again in <see cref="HuntRules.Refill"/>, as after a clear.</summary>
    public async Task<HuntOutcome> DropAsync(Guid realm, string userId, string regionId, int slot, string? siteId) =>
        await OrderAsync(realm, userId, regionId, slot, siteId, (row, now) =>
        {
            if (row.State == HuntState.Refilling) return "There is no hunt there to drop.";
            if (row.State == HuntState.Open && FightingThere(row)) return "A company is fighting there. Finish the fight first.";
            Empty(row, now);
            return null;
        });

    /// <summary>A run of this player's at the hunt's place still open (begun since the hunt was taken): dropping now would forfeit it.</summary>
    private bool FightingThere(RegionHunt row)
    {
        var since = Clock() - WorldPveService.RunExpiry;
        return _context.PveRuns.Any(r => r.GameInstanceId == row.GameInstanceId && r.UserId == row.UserId && r.LocationId == row.SiteId
            && r.ClaimedAt == null && r.StartedAt > since && (row.OpenedAt == null || r.StartedAt >= row.OpenedAt));
    }

    private async Task<HuntOutcome> OrderAsync(Guid realm, string userId, string regionId, int slot, string? siteId,
        Func<RegionHunt, DateTime, string?> order)
    {
        if (slot < 0 || slot >= HuntRules.Slots) return new HuntOutcome(HuntError.Refused, Message: "No such hunt.");
        var (error, region, layout) = await LandAsync(realm, regionId);
        if (error != HuntError.None) return new HuntOutcome(error);
        if (!HuntRules.IsOffered(region!, layout!, userId))
            return new HuntOutcome(HuntError.NotOffered, Message: "Only the village of land you hold, cleansed, offers hunts.");

        var rows = await SettleAsync(realm, userId, region!, layout!);
        var row = rows.First(r => r.Slot == slot);
        // The hunt the player saw: a slot that filled again since names another place, and is refused rather than acted on.
        if (!string.Equals(row.SiteId, siteId, StringComparison.Ordinal))
        {
            await _context.SaveChangesAsync();
            return new HuntOutcome(HuntError.Refused, Board(region!, layout!, rows), "The village's hunts have changed. Look again.");
        }
        var now = Clock();
        var why = order(row, now);
        if (why != null) return new HuntOutcome(HuntError.Refused, Message: why);
        Touch(row, now);
        await _context.SaveChangesAsync();
        return new HuntOutcome(HuntError.None, Board(region!, layout!, rows));
    }

    /// <summary>
    /// The place of the player's open hunt in a region, for a won run's claim: the slot empties (saved with the claim). Null when the
    /// place was no hunt of theirs. Under the claim's realm lock.
    /// </summary>
    public static async Task<RegionHunt?> ClearedAsync(ApplicationDbContext context, Guid realm, string userId, WorldRegionData region, string siteId, DateTime now)
    {
        var row = await context.RegionHunts.FirstOrDefaultAsync(h => h.GameInstanceId == realm && h.UserId == userId
            && h.RegionId == region.RegionId && h.SiteId == siteId && h.State == HuntState.Open);
        if (row == null || row.RegionSeed != region.Seed) return null;
        Empty(row, now);
        Touch(row, now);
        return row;
    }

    /// <summary>The player's open hunt on a place, as a run needs it (its level and tier), or null.</summary>
    public static async Task<RegionHunt?> OpenHuntAtAsync(ApplicationDbContext context, Guid realm, string userId, WorldRegionData region, string siteId) =>
        (await OpenHuntsAsync(context, realm, userId, region)).FirstOrDefault(h => h.SiteId == siteId);

    /// <summary>
    /// The player's open hunts in a region, the only rows <see cref="UnrestRules.IsOpen"/> is given. A row of another season's land
    /// (its seed differs) counts as none.
    /// </summary>
    public static async Task<List<RegionHunt>> OpenHuntsAsync(ApplicationDbContext context, Guid realm, string userId, WorldRegionData region)
    {
        if (!WorldRuleSets.IsBases(region)) return new List<RegionHunt>();
        var rows = await context.RegionHunts.AsNoTracking()
            .Where(h => h.GameInstanceId == realm && h.UserId == userId && h.RegionId == region.RegionId && h.State == HuntState.Open)
            .ToListAsync();
        return rows.Where(h => h.RegionSeed == region.Seed && h.SiteId != null).ToList();
    }

    // -----------------------------------------------------------------
    // Where hunts end
    // -----------------------------------------------------------------

    /// <summary>The land has a new holder, or none (<see cref="LandEndings"/>): every hunt there goes. Saves nothing itself.</summary>
    public static async Task ChangeHandsAsync(ApplicationDbContext context, Guid realm, IReadOnlyCollection<string> regionIds)
    {
        if (regionIds.Count == 0) return;
        context.RegionHunts.RemoveRange(await context.RegionHunts
            .Where(h => h.GameInstanceId == realm && regionIds.Contains(h.RegionId)).ToListAsync());
    }

    /// <summary>The realm's map starts over (a season's end, a new world): every hunt goes with it. Saves nothing itself.</summary>
    public static async Task ResetRealmAsync(ApplicationDbContext context, Guid realm) =>
        context.RegionHunts.RemoveRange(await context.RegionHunts.Where(h => h.GameInstanceId == realm).ToListAsync());

    // -----------------------------------------------------------------
    // Settling
    // -----------------------------------------------------------------

    /// <summary>
    /// The player's three rows in the region, made and rolled as due. A row of another season's land is rolled again in place; an
    /// offered or open hunt whose place no longer stands (the land changed) empties, so a slot is never held forever.
    /// </summary>
    private async Task<List<RegionHunt>> SettleAsync(Guid realm, string userId, WorldRegionData region, RegionLayout layout)
    {
        var now = Clock();
        var rows = await _context.RegionHunts
            .Where(h => h.GameInstanceId == realm && h.UserId == userId && h.RegionId == region.RegionId)
            .ToListAsync();
        var places = new HashSet<string>(HuntRules.Places(region, layout).Select(s => s.SiteId), StringComparer.Ordinal);
        // A place the player has just cleared is locked to them for a while (SiteRotationRules): a refill never offers it.
        var lockedSince = now - SiteRotationRules.Lockout;
        var locked = await _context.PlayerSiteClears.AsNoTracking()
            .Where(c => c.GameInstanceId == realm && c.UserId == userId && c.LastClearedAt > lockedSince && places.Contains(c.SiteId))
            .Select(c => c.SiteId).ToListAsync();
        // Nor a place trouble stands on, or marches to (bases B3c): that fight is already there. Trouble never picks a hunt's place.
        if (region.Troubles != null) locked.AddRange(region.Troubles.Select(t => t.SiteId));

        for (int slot = 0; slot < HuntRules.Slots; slot++)
        {
            var row = rows.FirstOrDefault(r => r.Slot == slot);
            if (row == null)
            {
                row = new RegionHunt { GameInstanceId = realm, UserId = userId, RegionId = region.RegionId, Slot = slot, RegionSeed = region.Seed };
                _context.RegionHunts.Add(row);
                rows.Add(row);
                Roll(row, realm, region, layout, rows, locked, now);
                continue;
            }
            if (row.RegionSeed != region.Seed)
            {
                row.RegionSeed = region.Seed;
                row.Rolls = 0;
                Roll(row, realm, region, layout, rows, locked, now);
                continue;
            }
            if (row.State != HuntState.Refilling && (row.SiteId == null || !places.Contains(row.SiteId)))
            {
                Empty(row, now);
                Touch(row, now);
            }
            if (row.State == HuntState.Refilling && (row.RefillAt == null || row.RefillAt <= now))
                Roll(row, realm, region, layout, rows, locked, now);
        }
        return rows.OrderBy(r => r.Slot).ToList();
    }

    private static void Roll(RegionHunt row, Guid realm, WorldRegionData region, RegionLayout layout, List<RegionHunt> rows,
        IEnumerable<string> locked, DateTime now)
    {
        var inUse = rows.Where(r => r != row && r.State != HuntState.Refilling && r.SiteId != null).Select(r => r.SiteId!).Concat(locked);
        var roll = HuntRules.Roll(realm.ToString(), row.UserId, region, layout, row.Slot, row.Rolls, inUse);
        row.Rolls++;
        Touch(row, now);
        if (roll == null)
        {
            // Every place is in use: the slot waits a while more, and tries again.
            Empty(row, now);
            return;
        }
        row.State = HuntState.Offered;
        row.SiteId = roll.SiteId;
        row.Level = roll.Level;
        row.Tier = roll.Tier;
        row.RolledAt = now;
        row.OpenedAt = null;
        row.RefillAt = null;
    }

    private static void Empty(RegionHunt row, DateTime now)
    {
        row.State = HuntState.Refilling;
        row.SiteId = null;
        row.OpenedAt = null;
        row.RefillAt = HuntRules.RefillAt(now);
    }

    private static void Touch(RegionHunt row, DateTime now)
    {
        // Revision is raised on save (ApplicationDbContext.RaiseRevisions).
        row.UpdatedAt = now;
    }

    private async Task<(HuntError, WorldRegionData?, RegionLayout?)> LandAsync(Guid realm, string regionId)
    {
        var map = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == realm);
        if (map == null) return (HuntError.WorldNotFound, null, null);
        var node = WorldRegionBlob.FindRegion(JsonNode.Parse(map.GameData), regionId);
        if (node == null) return (HuntError.RegionNotFound, null, null);
        var region = WorldRegionBlob.ReadRegion(node);
        return (HuntError.None, region, RegionGenerator.Generate(region));
    }

    private HuntBoardResponse Board(WorldRegionData region, RegionLayout layout, List<RegionHunt> rows) => new(
        region.RegionId,
        rows.OrderBy(r => r.Slot).Select(r => HuntDto.Of(r, r.SiteId == null ? null : layout.FindSite(r.SiteId))).ToList(),
        Clock());
}
