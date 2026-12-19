using MuggaLuggaTD.Shared.Gameplay;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// Sweeps once a minute for sieges whose windows have closed, and moves them on.
///
/// <para>This is the one place in the game that runs on a clock rather than on requests, and it is
/// here for one reason: a region's hold must be frozen at the moment muster <i>actually</i> closes.
/// Everything else about a siege would be correct evaluated lazily - every read advances what is due
/// - but a hold frozen whenever somebody next happened to look would let the defender keep
/// reinforcing after the window that was theirs had shut.</para>
///
/// <para>Nothing depends on it for correctness beyond that. If it stops, reads still advance sieges,
/// just with a looser freeze. A failed sweep is logged and the next one tries again.</para>
/// </summary>
public class SiegeScheduler : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<SiegeScheduler> _logger;

    /// <summary>
    /// When the factions last took a turn. Starts at a restart, so a restart is a quarter hour of
    /// quiet rather than a burst.
    /// </summary>
    private DateTime _lastFactionTurn = DateTime.UtcNow;

    public SiegeScheduler(IServiceScopeFactory scopes, ILogger<SiegeScheduler> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);

        do
        {
            // Before the sieges, which freeze a region's hold: a tower done since the last sweep belongs in it (bases B4).
            await SweepAsync("Buildings", "{Count} region(s) shown", s => s.GetRequiredService<RegionBuildService>().ShowAllDueAsync(_logger));

            await SweepAsync("Siege", "{Count} siege(s) advanced", s => s.GetRequiredService<WorldSiegeService>().AdvanceAllDueAsync(_logger));

            await SweepAsync("Base siege", "{Count} ended or paid back", s => s.GetRequiredService<BaseSiegeService>().SweepAsync());

            // Fortification works finish on the same sweep, so a region's walls rise within a
            // minute of their time even if nobody opens the map.
            await SweepAsync("Fortify", "{Count} work(s) finished", s => s.GetRequiredService<FortifyService>().CompleteAllDueAsync(_logger));

            // A faction's siege is settled at its muster's close, so it is swept every minute as a
            // player's muster is (npc-factions.md phase 3).
            await SweepAsync("Faction siege", "{Count} settled",
                s => s.GetRequiredService<FactionService>().SettleAllDueSiegesAsync(DateTime.UtcNow, _logger));

            // Rate-limit refusals counted since the last sweep are written down (Hardening 8).
            await SweepAsync("Rate limit", "{Count} request(s) refused in the last minute",
                s => s.GetRequiredService<RateLimitTally>().FlushAsync(s.GetRequiredService<MuggaLuggaTD_2D.API.Data.ApplicationDbContext>()),
                LogLevel.Warning);

            // Bazaar listings and buy orders whose 72 hours are up go back (Marketplace row 5).
            await SweepAsync("Bazaar", "{Count} listing(s) or order(s) went back", s => s.GetRequiredService<BazaarService>().SweepAsync());

            // Rifts are announced, opened and run out on the same sweep (Invasions spec §5.2).
            await SweepAsync("Rift", "{Count} rift(s) announced or moved on", s => s.GetRequiredService<RiftService>().AdvanceAllAsync());

            // Trouble comes to held land and settles there, before the horde's step (bases B3c). Only realms with something due.
            await SweepAsync("Trouble", "{Count} kingdom(s) settled", s => s.GetRequiredService<RegionTendingService>().SettleAllDueAsync(_logger));

            // The horde returns to neglected land (Reclaiming phase 3): gatherings start, scatter, strike and lapse.
            await SweepAsync("Horde", "{Count} thing(s) done", s => s.GetRequiredService<HordeReturnService>().SweepAllAsync());

            // The NPC factions take their turn every quarter hour, not every minute
            // (docs/design/npc-factions.md §4).
            var now = DateTime.UtcNow;
            if (now - _lastFactionTurn >= FactionDecisionRules.SweepInterval)
            {
                _lastFactionTurn = now;
                await SweepAsync("Faction turn", "{Count} thing(s) done", s => s.GetRequiredService<FactionService>().ActAllAsync(now, _logger));
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>
    /// One sweep, in a scope of its own: the DbContext is scoped, so nothing one sweep left unsaved (a season that closed
    /// under it, say) is written or tripped over by the next, and one that fails does not cost the others their turn.
    /// </summary>
    private async Task SweepAsync(string name, string did, Func<IServiceProvider, Task<int>> sweep, LogLevel level = LogLevel.Information)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            int count = await sweep(scope.ServiceProvider);
            if (count > 0) _logger.Log(level, "{Sweep} sweep: " + did + ".", name, count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "{Sweep} sweep failed; the next one will try again.", name);
        }
    }
}
