using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using Npgsql;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The other worlds a player has opened (design earth-kingdom §2, Unity repo). The unlock is a record the server
/// writes (the Deep Envoy's hand-in, queue item #2; the Combat Debug window in Development) and the client only reads.
/// It is kept through the season's end (Mike, 2026-12-06), so <see cref="SeasonScoreService"/> never resets it.
/// Sending and recalling companies is <see cref="PartyService.PortalAsync"/> / <see cref="PartyService.RecallAsync"/>.
/// </summary>
public class OtherWorldService
{
    private readonly ApplicationDbContext _context;
    private readonly ISessionLog _sessionLog;

    public OtherWorldService(ApplicationDbContext context, ISessionLog sessionLog)
    {
        _context = context;
        _sessionLog = sessionLog;
    }

    /// <summary>
    /// Every other world, and whether this player has opened it. <paramref name="envoyRegionId"/>: where the Deep Envoy waits
    /// for the Earth Kingdom (<see cref="EnvoyService.CheckAsync"/>), so the map shows it sealed with her region named.
    /// </summary>
    public async Task<OtherWorldsResponse> ListAsync(Guid gameInstanceId, string userId, string? envoyRegionId = null)
    {
        var open = await _context.PlayerOtherWorlds.AsNoTracking()
            .Where(w => w.GameInstanceId == gameInstanceId && w.UserId == userId)
            .ToDictionaryAsync(w => w.World, w => w.UnlockedAt);
        return new OtherWorldsResponse(OtherWorldRules.All
            .Select(info => open.TryGetValue(info.Key, out var at)
                ? new OtherWorldDto(info.Key, true, DateTime.SpecifyKind(at, DateTimeKind.Utc))
                : new OtherWorldDto(info.Key, false, null, info.World == OtherWorld.Earth ? envoyRegionId : null))
            .ToList());
    }

    /// <summary>Whether this player has opened <paramref name="world"/>.</summary>
    public Task<bool> IsUnlockedAsync(Guid gameInstanceId, string userId, OtherWorld world)
    {
        string key = OtherWorldRules.Key(world);
        return _context.PlayerOtherWorlds.AnyAsync(w => w.GameInstanceId == gameInstanceId && w.UserId == userId && w.World == key);
    }

    /// <summary>Opens <paramref name="world"/> to this player. Idempotent: true only when it was sealed until now. Saves.</summary>
    public async Task<bool> UnlockAsync(Guid gameInstanceId, string userId, OtherWorld world, string why)
    {
        if (await IsUnlockedAsync(gameInstanceId, userId, world)) return false;
        string key = OtherWorldRules.Key(world);
        var row = new PlayerOtherWorld { GameInstanceId = gameInstanceId, UserId = userId, World = key };
        _context.PlayerOtherWorlds.Add(row);
        try
        {
            await _context.SaveChangesAsync();
        }
        catch (DbUpdateException duplicate) when (duplicate.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Two unlocks at once: the unique index kept one, which is all that was wanted. Only this row is let go: the
            // caller has its own changes in hand. Any other failure is thrown, so a hand-in that could not open the world
            // rolls back whole rather than being kept without it (epic review, 2026-12-10). Inside the hand-in's
            // transaction the failed insert does not abort the rest: EF Core saves behind a savepoint of its own and
            // rolls back to it (pinned on Postgres by ConcurrencyTests.AnUnlockThatLosesTheRace_InsideATransaction).
            _context.Entry(row).State = EntityState.Detached;
            return false;
        }
        _sessionLog.Log("WORLD-UNLOCK", $"user={userId} realm={gameInstanceId} world={key} why={why}");
        return true;
    }

    /// <summary>Seals <paramref name="world"/> again (Combat Debug only). Companies there stay until recalled.</summary>
    public async Task<bool> SealAsync(Guid gameInstanceId, string userId, OtherWorld world)
    {
        string key = OtherWorldRules.Key(world);
        var rows = await _context.PlayerOtherWorlds
            .Where(w => w.GameInstanceId == gameInstanceId && w.UserId == userId && w.World == key).ToListAsync();
        if (rows.Count == 0) return false;
        _context.PlayerOtherWorlds.RemoveRange(rows);
        await _context.SaveChangesAsync();
        _sessionLog.Log("WORLD-SEAL", $"user={userId} realm={gameInstanceId} world={key} (debug)");
        return true;
    }
}
