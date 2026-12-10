using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>The Delvers board is read once per <see cref="DelversBoardCache.MaxAge"/> per view (epic-review-cleanup #4).</summary>
public class DelversBoardCacheTests
{
    [Fact]
    public async Task TheRows_AreBuiltOnce_UntilTheyAreOld_AndEachViewKeepsItsOwn()
    {
        var cache = new DelversBoardCache();
        int builds = 0;
        Task<List<LeaderboardRow>> Build() { builds++; return Task.FromResult(new List<LeaderboardRow> { new() { UserId = $"u{builds}" } }); }
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

        var first = await cache.GetAsync(false, now, Build);
        var again = await cache.GetAsync(false, now + DelversBoardCache.MaxAge - TimeSpan.FromSeconds(1), Build);
        Assert.Same(first, again);
        Assert.Equal(1, builds);

        await cache.GetAsync(true, now, Build);   // ALL-TIME is its own table
        Assert.Equal(2, builds);

        var later = await cache.GetAsync(false, now + DelversBoardCache.MaxAge, Build);
        Assert.NotSame(first, later);
        Assert.Equal(3, builds);
    }
}
