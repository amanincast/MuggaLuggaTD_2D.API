using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD_2D.API.Controllers;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The bell, for every request in a realm (season-reset.md §5, Unity repo). Before anything that changes the realm, and
/// before the roster is loaded, a season whose time is up is closed. Then a request from a game that still plays an
/// earlier season is answered 409 rather than carried out on the new one.
///
/// <para>Only for a member of a realm that stands: anyone else is passed on to be turned away, and closes nothing.</para>
///
/// <para>The game names the season it is in with <see cref="Header"/>. A request without it is from a build older than
/// this, and passes as it always did.</para>
/// </summary>
public sealed class SeasonBellFilter : IAsyncActionFilter, IExceptionFilter
{
    public const string Header = "X-Realm-Season";

    /// <summary>How the game tells this 409 from the others.</summary>
    public const string Code = "SeasonTurned";
    public const string Message = "A new season has begun.";

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var request = context.HttpContext.Request;
        bool writes = !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method);
        bool loadsRoster = context.Controller is PlayerGameDataController && context.ActionDescriptor.RouteValues["action"] == "GetMyPlayerData";

        if ((writes || loadsRoster) && Realm(context.RouteData) is Guid realm)
        {
            var services = context.HttpContext.RequestServices;
            var db = services.GetRequiredService<ApplicationDbContext>();
            string? userId = context.HttpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);
            var season = await ReadAsync(db, realm, userId);
            if (season is { Over: true })
            {
                try { await services.GetRequiredService<SeasonScoreService>().EnsureSeasonCurrentAsync(realm); }
                catch (Exception ex) when (!writes)
                {
                    // Still the old season, whole. Its roster can be looked at; nothing is written until a close succeeds.
                    services.GetService<ILogger<SeasonBellFilter>>()?.LogError(ex, "The season of {Instance} could not be closed.", realm);
                }
                season = await ReadAsync(db, realm, userId);
            }
            if (writes && season != null && Named(request) is int named && named != season.Value.Number)
            {
                context.Result = Turned(season.Value.Number);
                return;
            }
            if (writes && season != null) db.AskedIn = (realm, season.Value.Number);
        }
        await next();
    }

    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not SeasonTurnedException) return;
        context.Result = Turned(null);
        context.ExceptionHandled = true;
    }

    /// <summary>The season the request says it is played in, or null when it names none.</summary>
    public static int? Named(HttpRequest? request) =>
        int.TryParse(request?.Headers[Header], out int season) ? season : null;

    public static ConflictObjectResult Turned(int? season) => new(new { message = Message, code = Code, season });

    private static Guid? Realm(RouteData route) =>
        Guid.TryParse(route.Values["gameInstanceId"]?.ToString(), out var realm) ? realm : null;

    /// <summary>The realm's season, or null when it is not this player's realm, or is gone.</summary>
    private static async Task<(int Number, bool Over)?> ReadAsync(ApplicationDbContext db, Guid realm, string? userId)
    {
        if (userId == null) return null;
        var row = await db.GameInstances.AsNoTracking()
            .Where(g => g.Id == realm && g.DeletedAt == null && (g.OwnerId == userId || g.PlayerGameData.Any(p => p.UserId == userId)))
            .Select(g => new { g.SeasonNumber, g.SeasonStartedAt, g.SeasonLengthDays }).FirstOrDefaultAsync();
        return row == null ? null : (row.SeasonNumber, DateTime.UtcNow >= row.SeasonStartedAt.AddDays(row.SeasonLengthDays));
    }
}
