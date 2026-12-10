using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// A player's depth in the Earth Kingdom's delve (design earth-kingdom §5.2, Unity repo; queue earth-kingdom #3): the
/// deepest checkpoint reached this season (<see cref="PlayerDelve"/>), what the Shaft shows, and the season's reset. The
/// legs themselves are fought through <see cref="WorldPveService.BeginDelveAsync"/> and its claim.
/// </summary>
public class DelveService
{
    private readonly ApplicationDbContext _context;

    public DelveService(ApplicationDbContext context)
    {
        _context = context;
    }

    /// <summary>What the Shaft shows: whether the land is open, your deepest, the realm's deepest, and the season.</summary>
    public async Task<DelveStateDto> StateAsync(Guid gameInstanceId, string userId)
    {
        int season = await _context.GameInstances.AsNoTracking()
            .Where(g => g.Id == gameInstanceId).Select(g => g.SeasonNumber).FirstOrDefaultAsync();
        int realm = await _context.PlayerDelves.AsNoTracking()
            .Where(d => d.GameInstanceId == gameInstanceId)
            .Select(d => (int?)d.Deepest).MaxAsync() ?? 0;
        return new DelveStateDto(await IsUnlockedAsync(_context, gameInstanceId, userId),
            await DeepestOfAsync(_context, gameInstanceId, userId), realm, Math.Max(1, season),
            await RealmListAsync(gameInstanceId, userId));
    }

    /// <summary>How many of the realm's delvers the Shaft is sent: five in the panel, the rest as flags on the ladder.</summary>
    public const int RealmListSize = 10;

    /// <summary>The realm's deepest this season, best first (earlier first on a tie), with names.</summary>
    public async Task<List<DelverDto>> RealmListAsync(Guid gameInstanceId, string userId)
    {
        var rows = await _context.PlayerDelves.AsNoTracking()
            .Where(d => d.GameInstanceId == gameInstanceId && d.Deepest > 0)
            .OrderByDescending(d => d.Deepest).ThenBy(d => d.DeepestAt)
            .Take(RealmListSize)
            .Select(d => new { d.UserId, d.Deepest })
            .ToListAsync();
        var ids = rows.Select(r => r.UserId).ToList();
        var names = await _context.Users.AsNoTracking().Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.DisplayName, u.UserName }).ToListAsync();
        return rows.Select(r =>
        {
            var user = names.FirstOrDefault(u => u.Id == r.UserId);
            return new DelverDto(PlayerNames.Of(user?.DisplayName, user?.UserName), r.Deepest, r.UserId == userId);
        }).ToList();
    }

    public static Task<bool> IsUnlockedAsync(ApplicationDbContext context, Guid gameInstanceId, string userId)
    {
        string key = OtherWorldRules.Key(DelveRules.World);
        return context.PlayerOtherWorlds.AsNoTracking()
            .AnyAsync(w => w.GameInstanceId == gameInstanceId && w.UserId == userId && w.World == key);
    }

    public static async Task<int> DeepestOfAsync(ApplicationDbContext context, Guid gameInstanceId, string userId) =>
        await context.PlayerDelves.AsNoTracking()
            .Where(d => d.GameInstanceId == gameInstanceId && d.UserId == userId)
            .Select(d => (int?)d.Deepest).FirstOrDefaultAsync() ?? 0;

    /// <summary>Checkpoint <paramref name="depth"/> reached: the deepest becomes the larger. Saves. Returns it, and whether it is new.</summary>
    public static async Task<(int Deepest, bool IsNew)> ReachAsync(ApplicationDbContext context, Guid gameInstanceId,
        string userId, int depth, DateTime at)
    {
        var row = await context.PlayerDelves.FirstOrDefaultAsync(d => d.GameInstanceId == gameInstanceId && d.UserId == userId);
        if (row == null)
        {
            row = new PlayerDelve { GameInstanceId = gameInstanceId, UserId = userId };
            context.PlayerDelves.Add(row);
        }

        bool isNew = depth > row.Deepest;
        if (isNew)
        {
            row.Deepest = depth;
            row.DeepestAt = at;
        }
        row.UpdatedAt = at;
        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateException duplicate) when (Concurrency.IsUniqueViolation(duplicate))
        {
            // Two legs claimed at once made the row twice: the other one stands; take the larger. Anything else is a real
            // failure and goes up (the claim's transaction rolls back).
            context.Entry(row).State = EntityState.Detached;
            var other = await context.PlayerDelves.FirstAsync(d => d.GameInstanceId == gameInstanceId && d.UserId == userId);
            if (depth > other.Deepest)
            {
                other.Deepest = depth;
                other.DeepestAt = at;
                other.UpdatedAt = at;
                await context.SaveChangesAsync();
                return (depth, true);
            }
            return (other.Deepest, false);
        }
        return (row.Deepest, isNew);
    }

    /// <summary>Combat Debug: sets this player's deepest checkpoint (0 forgets the delve).</summary>
    public async Task<int> DebugSetDeepestAsync(Guid gameInstanceId, string userId, int deepest)
    {
        deepest = Math.Max(0, deepest);
        var row = await _context.PlayerDelves.FirstOrDefaultAsync(d => d.GameInstanceId == gameInstanceId && d.UserId == userId);
        if (row == null)
        {
            if (deepest == 0) return 0;
            row = new PlayerDelve { GameInstanceId = gameInstanceId, UserId = userId };
            _context.PlayerDelves.Add(row);
        }
        row.Deepest = deepest;
        row.DeepestAt = deepest == 0 ? null : DateTime.UtcNow;
        row.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        return deepest;
    }

    /// <summary>The season's end (design §5.2): every depth in the realm goes back to the gate. The unlock is kept.</summary>
    public static async Task ResetRealmAsync(ApplicationDbContext context, Guid realmId)
    {
        var rows = await context.PlayerDelves.Where(d => d.GameInstanceId == realmId).ToListAsync();
        context.PlayerDelves.RemoveRange(rows);
    }
}
