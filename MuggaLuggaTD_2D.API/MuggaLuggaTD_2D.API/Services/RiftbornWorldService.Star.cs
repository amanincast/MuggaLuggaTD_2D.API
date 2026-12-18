using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Hubs;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The Riftborn's star map (design riftborn-world §5, Unity repo; next-direction #20): the race is the realm's, the road is
/// yours. Everyone in the realm sees where each player's banner stands and who has freed which region; a player's steps,
/// losses, drops and refills stay their own. Read-only: the star gives no road (the road's own look does).
/// </summary>
public partial class RiftbornWorldService
{
    /// <summary>The hub's event: someone's banner moved, a road was given or a traveller left. The client reads the star again.</summary>
    public const string StarChangedEvent = "RiftbornStarChanged";

    /// <summary>The star as this player sees it, or null while the Riftborn's world is not open to them.</summary>
    public async Task<RiftbornStarDto?> StarAsync(Guid gameInstanceId, string userId)
    {
        if (!await IsOpenAsync(_context, gameInstanceId, userId)) return null;
        int season = await SeasonAsync(_context, gameInstanceId);

        var travellers = await _context.RiftbornTravellers.AsNoTracking()
            .Where(t => t.GameInstanceId == gameInstanceId && t.SeasonNumber == season
                        && t.Road >= 1 && t.Road <= RiftbornWorldRules.Roads)
            .Select(t => new { t.Id, t.UserId, t.Road, t.RoadGivenAt })
            .ToListAsync();
        var ids = travellers.Select(t => t.Id).ToList();
        var freed = await _context.RiftbornRegions.AsNoTracking()
            .Where(r => ids.Contains(r.TravellerId) && r.FirstFreedAt != null
                        && r.Region >= 1 && r.Region <= RiftbornWorldRules.RegionsPerRoad)
            .Select(r => new { r.TravellerId, r.Region, r.FirstFreedAt })
            .ToListAsync();
        var names = await PlayerNames.OfAsync(_context, travellers.Select(t => t.UserId).ToList());

        var byTraveller = freed.GroupBy(r => r.TravellerId).ToDictionary(g => g.Key, g => g.Aggregate(0, (mask, r) => mask | (1 << (r.Region - 1))));
        var rows = travellers
            .OrderBy(t => t.Road).ThenBy(t => t.RoadGivenAt).ThenBy(t => t.UserId, StringComparer.Ordinal)
            .Select(t =>
            {
                int mask = byTraveller.TryGetValue(t.Id, out var m) ? m : 0;
                return new RiftbornStarTravellerDto(t.UserId, names.TryGetValue(t.UserId, out var name) ? name : PlayerNames.Of(null, null),
                    t.Road, RiftbornWorldRules.ReachedRegion(mask), mask);
            })
            .ToList();

        // Who freed each region, first first. Only the order is told, not when: when others play is theirs.
        var roadOf = travellers.ToDictionary(t => t.Id, t => (t.Road, t.UserId));
        var regions = freed
            .GroupBy(r => (roadOf[r.TravellerId].Road, r.Region))
            .OrderBy(g => g.Key.Road).ThenBy(g => g.Key.Region)
            .Select(g => new RiftbornStarRegionDto(g.Key.Road, g.Key.Region,
                g.OrderBy(r => r.FirstFreedAt).ThenBy(r => roadOf[r.TravellerId].UserId, StringComparer.Ordinal)
                    .Select(r => roadOf[r.TravellerId].UserId).ToList()))
            .ToList();

        int mine = travellers.FirstOrDefault(t => t.UserId == userId)?.Road ?? 0;
        return new RiftbornStarDto(season, mine, rows, regions);
    }

    /// <summary>
    /// Tells the realm its star changed, once what changed it is saved: after the commit while the realm's lock is held, else now.
    /// Call it only on a path that saves. With no hub (tests, tools) it does nothing.
    /// </summary>
    public static Task TellStarAsync(ApplicationDbContext context, IHubContext<GameHub>? hub, Guid gameInstanceId, int season) =>
        hub == null
            ? Task.CompletedTask
            : context.TellAsync(() => hub.Clients.Group(gameInstanceId.ToString()).SendAsync(StarChangedEvent, new RiftbornStarChangedDto(season)));
}
