using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The Riftborn's world (design riftborn-world §4, Unity repo; next-direction #18). Its gate is the realm's: open once a
/// Great Rift has been sealed this season, read from the season's rifts and stored nowhere else. Passing it is the player's
/// own: three fights, each won here or at a Great Rift this season. Nothing ticks.
/// </summary>
public partial class RiftbornWorldService
{
    private readonly ApplicationDbContext _context;
    private readonly ISessionLog _sessionLog;
    private readonly IHubContext<GameHub>? _hub;

    public RiftbornWorldService(ApplicationDbContext context, ISessionLog sessionLog, IHubContext<GameHub>? hub = null)
    {
        _context = context;
        _sessionLog = sessionLog;
        _hub = hub;
    }

    /// <summary>The Great Rift whose sealing opened the realm's gate this season, or null while it is shut.</summary>
    public static Task<Rift?> OpenedByAsync(ApplicationDbContext context, Guid gameInstanceId, int season) =>
        context.Rifts.AsNoTracking()
            .Where(r => r.GameInstanceId == gameInstanceId && r.SeasonNumber == season && r.Kind == RiftKind.Great && r.SealedAt != null)
            .OrderBy(r => r.SealedAt).FirstOrDefaultAsync();

    /// <summary>
    /// The trial's places this player has won this season, as bits: at the gate, or at a Great Rift in land hard enough to
    /// count (<see cref="RiftService.GreatPlacesWonAsync"/>). The one record: whatever asks "has this player beaten a Heart" asks here.
    /// </summary>
    /// <param name="regions">The realm's regions, if the caller has them; read only if a rift was won.</param>
    public static async Task<int> WonAsync(ApplicationDbContext context, Guid gameInstanceId, int season, string userId,
        IReadOnlyList<WorldRegionData>? regions = null)
    {
        int won = await context.RiftbornTravellers.AsNoTracking()
            .Where(t => t.GameInstanceId == gameInstanceId && t.SeasonNumber == season && t.UserId == userId)
            .Select(t => (int?)t.GateWon).FirstOrDefaultAsync() ?? 0;
        if (RiftbornWorldRules.GatePassed(won)) return won;

        if (regions == null)
        {
            // The map is one big document: not parsed for a player who has won no rift fight.
            if (!await context.PlayerSiteClears.AnyAsync(c => c.GameInstanceId == gameInstanceId && c.UserId == userId
                    && c.SiteId.StartsWith(RiftRules.SitePrefix))) return won;
            var row = await context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
            var world = row == null ? null : JsonNode.Parse(row.GameData);
            if (world == null) return won;
            regions = WorldRegionBlob.ReadAllRegions(world);
        }
        foreach (int place in await RiftService.GreatPlacesWonAsync(context, gameInstanceId, season, userId, regions))
            won |= 1 << place;
        return won;
    }

    /// <summary>Whether this player may go through: the realm's gate is open and they have passed the trial.</summary>
    public static async Task<bool> IsOpenAsync(ApplicationDbContext context, Guid gameInstanceId, string userId,
        IReadOnlyList<WorldRegionData>? regions = null)
    {
        int season = await SeasonAsync(context, gameInstanceId);
        return await OpenedByAsync(context, gameInstanceId, season) != null
               && RiftbornWorldRules.GatePassed(await WonAsync(context, gameInstanceId, season, userId, regions));
    }

    /// <summary>The gate as this player sees it, open or shut.</summary>
    public static async Task<RiftbornGateDto> GateAsync(ApplicationDbContext context, Guid gameInstanceId, string userId)
    {
        int season = await SeasonAsync(context, gameInstanceId);
        var opened = await OpenedByAsync(context, gameInstanceId, season);
        string? by = null;
        if (opened?.SealedByUserId != null)
        {
            var user = await context.Users.AsNoTracking().Where(u => u.Id == opened.SealedByUserId)
                .Select(u => new { u.DisplayName, u.UserName }).FirstOrDefaultAsync();
            by = PlayerNames.Of(user?.DisplayName, user?.UserName);
        }
        return new RiftbornGateDto(opened != null, by,
            opened?.SealedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null, opened?.RegionId,
            RiftbornWorldRules.GateKey(gameInstanceId.ToString(), season), await WonAsync(context, gameInstanceId, season, userId));
    }

    /// <summary>This player's row for the season, made if there is none. Only under the realm's lock, by what will write it.</summary>
    public static async Task<RiftbornTraveller> TravellerAsync(ApplicationDbContext context, Guid gameInstanceId, int season, string userId)
    {
        // One made earlier in this unit of work and not saved yet is the one (a road given, then a begin).
        var row = context.RiftbornTravellers.Local.FirstOrDefault(t =>
                      t.GameInstanceId == gameInstanceId && t.SeasonNumber == season && t.UserId == userId)
                  ?? await context.RiftbornTravellers.FirstOrDefaultAsync(t =>
                      t.GameInstanceId == gameInstanceId && t.SeasonNumber == season && t.UserId == userId);
        if (row != null) return row;
        row = new RiftbornTraveller { GameInstanceId = gameInstanceId, SeasonNumber = season, UserId = userId };
        context.RiftbornTravellers.Add(row);
        return row;
    }

    internal static Task<int> SeasonAsync(ApplicationDbContext context, Guid gameInstanceId) =>
        context.GameInstances.AsNoTracking().Where(g => g.Id == gameInstanceId).Select(g => g.SeasonNumber).FirstOrDefaultAsync();

    /// <summary>Combat Debug: the first <paramref name="count"/> places are won at the gate, and no drops are kept.</summary>
    public Task DebugSetWonAsync(Guid gameInstanceId, string userId, int count) =>
        RealmLock.QueueAsync(_context, gameInstanceId, async () =>
        {
            var row = await TravellerAsync(_context, gameInstanceId, await SeasonAsync(_context, gameInstanceId), userId);
            row.GateWon = (1 << Math.Clamp(count, 0, RiftbornWorldRules.GatePlaces)) - 1;
            row.GateDropsJson = null;
            await _context.SaveChangesAsync();
            _sessionLog.Log("RIFTBORN-GATE", $"user={userId} realm={gameInstanceId} won={row.GateWon} (debug)");
            return true;
        });

    /// <summary>
    /// What the Chronicles keep of a season beyond the gate, by player: the regions of their road ever freed (null: never stepped
    /// through) and the falls of the Sovereign's Echo they had a part in (null: it never woke). Read before <see cref="ResetRealm"/>.
    /// </summary>
    internal static async Task<Func<string, (int? Road, int? Falls)>> ChronicleAsync(ApplicationDbContext context, Guid gameInstanceId, int season)
    {
        var roads = await context.RiftbornTravellers.AsNoTracking()
            .Where(t => t.GameInstanceId == gameInstanceId && t.SeasonNumber == season && t.Road > 0)
            .Select(t => new
            {
                t.UserId,
                Freed = context.RiftbornRegions.Count(r => r.TravellerId == t.Id && r.FirstFreedAt != null
                                                           && r.Region >= 1 && r.Region <= RiftbornWorldRules.RegionsPerRoad),
            })
            .ToDictionaryAsync(t => t.UserId, t => t.Freed);
        bool woke = await context.RiftbornWakings.AnyAsync(w => w.GameInstanceId == gameInstanceId && w.SeasonNumber == season);
        var falls = await context.RiftbornShares.AsNoTracking()
            .Where(s => s.Amount > 0 && s.Waking.GameInstanceId == gameInstanceId && s.Waking.SeasonNumber == season && s.Waking.FellAt != null)
            .GroupBy(s => s.UserId).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count);
        return user => (roads.TryGetValue(user, out int freed) ? freed : null, woke ? falls.GetValueOrDefault(user) : null);
    }

    /// <summary>A season's close: every trial starts again. The caller saves.</summary>
    public static void ResetRealm(ApplicationDbContext context, Guid gameInstanceId)
    {
        // Who felled the Sovereign, and whatever other world's lord (worlds-story §4.4)...
        context.LordFalls.RemoveRange(context.LordFalls.Where(f => f.GameInstanceId == gameInstanceId));
        // ...its Echo's wakings, with their shares and attempts (next-direction #22)...
        context.RiftbornAttempts.RemoveRange(context.RiftbornAttempts.Where(a => a.GameInstanceId == gameInstanceId));
        context.RiftbornShares.RemoveRange(context.RiftbornShares.Where(s => s.Waking.GameInstanceId == gameInstanceId));
        context.RiftbornWakings.RemoveRange(context.RiftbornWakings.Where(w => w.GameInstanceId == gameInstanceId));
        // ...and every road (next-direction #19).
        context.RiftbornRegions.RemoveRange(context.RiftbornRegions.Where(r => r.Traveller!.GameInstanceId == gameInstanceId));
        context.RiftbornTravellers.RemoveRange(context.RiftbornTravellers.Where(t => t.GameInstanceId == gameInstanceId));
    }
}
