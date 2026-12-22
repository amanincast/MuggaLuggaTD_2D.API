using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// A player's road through the Riftborn's world (design riftborn-world §5, §6, Unity repo; next-direction #19). The road is
/// given at the first STEP THROUGH; each region of it is a row of its own (<see cref="RiftbornRegion"/>), made by the first
/// begin there. A refill is settled when someone looks (<see cref="Settle"/>), so nothing ticks. Every write is under the
/// realm's lock, in the season (<see cref="RealmLock.QueueAsync{T}"/> with <c>ofThisSeason</c>).
/// </summary>
public partial class RiftbornWorldService
{
    /// <summary>
    /// This player's road this season, given now if they have none: the one fewest players of the realm have. Only under the
    /// realm's lock, by what saves afterwards. 0 when there is no traveller (the trial not begun) and <paramref name="give"/> is false.
    /// </summary>
    public static async Task<int> RoadOfAsync(ApplicationDbContext context, Guid gameInstanceId, int season, string userId, bool give)
    {
        var traveller = give
            ? await TravellerAsync(context, gameInstanceId, season, userId)
            : await context.RiftbornTravellers.FirstOrDefaultAsync(t =>
                t.GameInstanceId == gameInstanceId && t.SeasonNumber == season && t.UserId == userId);
        if (traveller == null) return 0;
        if (traveller.Road >= 1 && traveller.Road <= RiftbornWorldRules.Roads || !give) return traveller.Road;

        // Counted under the realm's lock, so two players stepping through at once can't both take the emptiest road.
        var taken = await context.RiftbornTravellers.AsNoTracking()
            .Where(t => t.GameInstanceId == gameInstanceId && t.SeasonNumber == season && t.Road >= 1 && t.Road <= RiftbornWorldRules.Roads)
            .GroupBy(t => t.Road).Select(g => new { Road = g.Key, Players = g.Count() }).ToListAsync();
        var perRoad = Enumerable.Range(1, RiftbornWorldRules.Roads)
            .Select(road => taken.FirstOrDefault(t => t.Road == road)?.Players ?? 0).ToList();
        traveller.Road = RiftbornWorldRules.GiveRoad(perRoad);
        traveller.RoadGivenAt = DateTime.UtcNow;
        return traveller.Road;
    }

    /// <summary>The traveller's regions, by number (1 to 6), as stored: a region never begun has none.</summary>
    public static async Task<Dictionary<int, RiftbornRegion>> RegionsOfAsync(ApplicationDbContext context, Guid travellerId, bool tracked)
    {
        var query = context.RiftbornRegions.Where(r => r.TravellerId == travellerId);
        if (!tracked) query = query.AsNoTracking();
        return (await query.ToListAsync()).ToDictionary(r => r.Region);
    }

    /// <summary>A region's row, made if there is none. Only under the realm's lock, by what will write it.</summary>
    public static async Task<RiftbornRegion> RegionRowAsync(ApplicationDbContext context, RiftbornTraveller traveller, int region,
        int seasonLengthDays)
    {
        var row = context.RiftbornRegions.Local.FirstOrDefault(r => r.TravellerId == traveller.Id && r.Region == region)
                  ?? await context.RiftbornRegions.FirstOrDefaultAsync(r => r.TravellerId == traveller.Id && r.Region == region);
        if (row != null) return row;
        row = new RiftbornRegion
        {
            TravellerId = traveller.Id,
            Region = region,
            Freed = RiftbornWorldRules.StartFreed(seasonLengthDays),
        };
        context.RiftbornRegions.Add(row);
        return row;
    }

    /// <summary>
    /// Fills a freed region again if it is time (§6.2): its places held again, a step stronger, its drops to be rolled anew. A
    /// refill that came while the player was away is one refill: they don't pile up. True when it changed.
    /// </summary>
    public static bool Settle(RiftbornRegion row, int seasonLengthDays, DateTime now)
    {
        if (!RiftbornWorldRules.RefillDue(row.LordFellAt, now)) return false;
        row.Refill++;
        row.Freed = RiftbornWorldRules.StartFreed(seasonLengthDays);
        row.Step = RiftbornWorldRules.StepAfterRefill(row.Step);
        row.LordFellAt = null;
        row.DropsJson = null;
        row.TopDropsJson = null;
        return true;
    }

    /// <summary>Bit n-1 for each region n of the road whose lord has fallen once: what opens the next.</summary>
    public static int FirstFreedMask(IEnumerable<RiftbornRegion> regions) =>
        regions.Where(r => r.FirstFreedAt != null && r.Region >= 1 && r.Region <= RiftbornWorldRules.RegionsPerRoad)
            .Aggregate(0, (mask, r) => mask | (1 << (r.Region - 1)));

    internal static Task<int> SeasonLengthAsync(ApplicationDbContext context, Guid gameInstanceId) =>
        context.GameInstances.AsNoTracking().Where(g => g.Id == gameInstanceId).Select(g => g.SeasonLengthDays).FirstOrDefaultAsync();

    /// <summary>
    /// The player's road as they see it: each region, open or not, what is free, its step, when it fills again and the level of
    /// each place. A read writes nothing: a refill that is due is shown as it will be at the next fight there.
    /// </summary>
    public static async Task<RiftbornRoadDto> RoadViewAsync(ApplicationDbContext context, Guid gameInstanceId, string userId)
    {
        int season = await SeasonAsync(context, gameInstanceId);
        int days = await SeasonLengthAsync(context, gameInstanceId);
        var traveller = await context.RiftbornTravellers.AsNoTracking().FirstOrDefaultAsync(t =>
            t.GameInstanceId == gameInstanceId && t.SeasonNumber == season && t.UserId == userId);
        int road = traveller?.Road ?? 0;
        if (road < 1 || road > RiftbornWorldRules.Roads) return new RiftbornRoadDto(0, season, new List<RiftbornRoadRegionDto>());

        var rows = await RegionsOfAsync(context, traveller!.Id, tracked: false);
        var now = DateTime.UtcNow;
        foreach (var row in rows.Values) Settle(row, days, now);
        int firstFreed = FirstFreedMask(rows.Values);

        var regions = new List<RiftbornRoadRegionDto>();
        for (int n = 1; n <= RiftbornWorldRules.RegionsPerRoad; n++)
        {
            rows.TryGetValue(n, out var row);
            int tier = RiftbornWorldRules.TierOf(n), step = row?.Step ?? 0;
            int freed = row?.Freed ?? RiftbornWorldRules.StartFreed(days);
            var levels = Enumerable.Range(0, RiftbornWorldRules.Places)
                .Select(place => RiftbornWorldRules.RoadLevel(tier, step, EasedAt(row, place))).ToList();
            regions.Add(new RiftbornRoadRegionDto(n, RiftbornWorldRules.RegionId(road, n), RiftbornWorldRules.IsRegionOpen(n, firstFreed),
                freed, step, row?.Refill ?? 0, Utc(row?.FirstFreedAt), Utc(row?.LordFellAt), Utc(RiftbornWorldRules.RefillsAt(row?.LordFellAt)),
                levels));
        }
        return new RiftbornRoadDto(road, season, regions);
    }

    /// <summary>The levels a place is eased for a player stuck there (§6.1): only until the region is first freed.</summary>
    public static int EasedAt(RiftbornRegion? row, int place) =>
        row == null || row.FirstFreedAt != null ? 0 : RiftbornWorldRules.EasedLevels(RiftbornWorldRules.LossesAt(row.Losses, place));

    private static DateTime? Utc(DateTime? at) => at is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : null;

    /// <summary>
    /// The player's road as they see it. Once the world is open to them and they have none, it is given now, in the realm's turn
    /// (the first look after the trial, which the gate's page makes as the company steps through).
    /// </summary>
    public async Task<RiftbornRoadDto> RoadAsync(Guid gameInstanceId, string userId)
    {
        var seen = await RoadViewAsync(_context, gameInstanceId, userId);
        if (seen.Road != 0 || !await IsOpenAsync(_context, gameInstanceId, userId)) return seen;
        return await RealmLock.QueueAsync(_context, gameInstanceId, async () =>
        {
            int season = await SeasonAsync(_context, gameInstanceId);
            int road = await RoadOfAsync(_context, gameInstanceId, season, userId, give: true);
            await _context.SaveChangesAsync();
            if (road != 0) await TellStarAsync(_context, _hub, gameInstanceId, season);   // a new banner at its road's tip
            _sessionLog.Log("RIFTBORN-ROAD", $"user={userId} realm={gameInstanceId} given road {road}");
            return await RoadViewAsync(_context, gameInstanceId, userId);
        }, ofThisSeason: true);
    }

    /// <summary>
    /// Combat Debug: sets one region of the player's road (given now if they have none): what is free, its step, and whether its
    /// lord fell long enough ago that it fills at the next look. Its lord's fall opens the next region. Drops are rolled anew.
    /// </summary>
    public Task<RiftbornRoadDto> DebugSetRegionAsync(Guid gameInstanceId, string userId, RiftbornRoadDebugRequest request) =>
        RealmLock.QueueAsync(_context, gameInstanceId, async () =>
        {
            int season = await SeasonAsync(_context, gameInstanceId);
            int days = await SeasonLengthAsync(_context, gameInstanceId);
            await RoadOfAsync(_context, gameInstanceId, season, userId, give: true);
            var traveller = await TravellerAsync(_context, gameInstanceId, season, userId);
            int region = Math.Clamp(request.Region, 1, RiftbornWorldRules.RegionsPerRoad);
            var row = await RegionRowAsync(_context, traveller, region, days);
            row.Freed = request.Freed & ((1 << RiftbornWorldRules.Places) - 1);
            row.Step = Math.Clamp(request.Step, 0, RiftbornWorldRules.MaxStep);
            row.DropsJson = null;
            row.TopDropsJson = null;
            var now = DateTime.UtcNow;
            if (!RiftbornWorldRules.IsHeld(row.Freed, RiftbornWorldRules.SeatIndex))
            {
                row.FirstFreedAt ??= now;
                row.LordFellAt = request.RefillNow ? now - RiftbornWorldRules.RefillAfter : now;
            }
            else row.LordFellAt = null;
            // Regions before it count as freed once, so it is open.
            for (int before = 1; before < region; before++)
            {
                var earlier = await RegionRowAsync(_context, traveller, before, days);
                earlier.FirstFreedAt ??= now;
            }
            await _context.SaveChangesAsync();
            await TellStarAsync(_context, _hub, gameInstanceId, season);
            _sessionLog.Log("RIFTBORN-ROAD", $"user={userId} realm={gameInstanceId} road={traveller.Road} region={region} freed={row.Freed} step={row.Step} refillNow={request.RefillNow} (debug)");
            return await RoadViewAsync(_context, gameInstanceId, userId);
        }, ofThisSeason: true);
}
