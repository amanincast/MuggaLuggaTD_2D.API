namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The Delvers board's rows (each delver's best, ordered), kept for <see cref="MaxAge"/> so the board and the Shaft do not
/// read and group every delve row on every open (epic-review-cleanup #4). A singleton; the rows are shared read-only, so
/// callers copy before changing them (<c>PageAsync</c> builds new records). Unlike the hourly living boards this one is
/// meant to look live, hence seconds.
/// </summary>
public class DelversBoardCache
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _building = new(1, 1);
    private readonly Dictionary<bool, (DateTime At, List<LeaderboardRow> Rows)> _kept = new();

    /// <summary>The rows for this view, built by <paramref name="build"/> when none are kept or they are older than <see cref="MaxAge"/>.</summary>
    public async Task<List<LeaderboardRow>> GetAsync(bool allTime, DateTime now, Func<Task<List<LeaderboardRow>>> build)
    {
        await _building.WaitAsync();
        try
        {
            if (_kept.TryGetValue(allTime, out var kept) && now - kept.At < MaxAge) return kept.Rows;
            var rows = await build();
            _kept[allTime] = (now, rows);
            return rows;
        }
        finally { _building.Release(); }
    }
}

/// <summary>The same for THE ASH LINE (furnace §8).</summary>
public sealed class AshLineBoardCache : DelversBoardCache;
