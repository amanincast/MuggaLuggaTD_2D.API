using System.Collections.Concurrent;
using System.Security.Claims;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// Stamps when a signed-in player was last seen in a realm, from any request whose route names one (bases B3c: trouble comes faster
/// while a player is online, §8). At most once a minute per player and realm, in memory; the stamp runs in a scope of its own after
/// the request, so it never slows, fails or joins the request's own save. The live connection list can't do this: it is lost on a restart.
/// Only a request that succeeded counts (its controller checked the realm is theirs), only a few stamps run at once (the rest are
/// dropped: a later request stamps again), and the minute's memory forgets what it has not seen for an hour.
/// </summary>
public class PresenceStamp
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Forget = TimeSpan.FromHours(1);
    private static readonly ConcurrentDictionary<(Guid, string), DateTime> Last = new();
    private static readonly SemaphoreSlim Running = new(4);
    private static DateTime _lastPrune = DateTime.UtcNow;

    private readonly RequestDelegate _next;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<PresenceStamp> _logger;

    public PresenceStamp(RequestDelegate next, IServiceScopeFactory scopes, ILogger<PresenceStamp> logger)
    {
        _next = next;
        _scopes = scopes;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext http)
    {
        await _next(http);
        if (http.Response.StatusCode is < 200 or >= 300) return;

        var userId = http.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId) || http.GetRouteValue("gameInstanceId") is not { } value
            || !Guid.TryParse(value.ToString(), out var realm)) return;
        var now = DateTime.UtcNow;
        var key = (realm, userId);
        if (Last.TryGetValue(key, out var at) && now - at < Every) return;
        if (!Running.Wait(0)) return;
        Last[key] = now;
        if (now - _lastPrune > Forget)
        {
            _lastPrune = now;
            foreach (var old in Last.Where(e => now - e.Value > Forget).Select(e => e.Key).ToList()) Last.TryRemove(old, out _);
        }

        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await RegionTendingService.SeenAsync(context, realm, userId, now, _logger);
            }
            finally { Running.Release(); }
        });
    }
}
