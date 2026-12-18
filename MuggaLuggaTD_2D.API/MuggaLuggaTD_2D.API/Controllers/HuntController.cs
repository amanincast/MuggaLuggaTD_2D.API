using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

/// <summary>
/// Hunts from the village (bases B3b, docs/design/bases.md §4.2, Unity repo). Only ever the asking player's own. Reading may roll a
/// slot that is due, so every call takes the realm's lock, as the PvE claim that clears a hunt does; writes spend from the trade bucket.
/// </summary>
[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/regions/{regionId}/hunts")]
[Authorize]
[RequestSizeLimit(4 * 1024)]
public class HuntController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly RealmMembershipService _membership;
    private readonly HuntService _hunts;
    private readonly SeasonScoreService _seasons;
    private readonly ISessionLog _sessionLog;

    public HuntController(ApplicationDbContext context, RealmMembershipService membership, HuntService hunts, SeasonScoreService seasons, ISessionLog sessionLog)
    {
        _context = context;
        _membership = membership;
        _hunts = hunts;
        _seasons = seasons;
        _sessionLog = sessionLog;
    }

    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<HuntBoardResponse>> Read(Guid gameInstanceId, string regionId)
    {
        if (UserId is not { } userId) return Unauthorized();
        if (!await _membership.IsMemberAsync(gameInstanceId, userId)) return Forbid();
        // Most reads roll nothing: answered without the realm's lock, which only a roll needs.
        var settled = await _hunts.PeekAsync(gameInstanceId, userId, regionId);
        return Answer(settled ?? await RealmLock.RunAsync(_context, gameInstanceId, _ => _hunts.BoardAsync(gameInstanceId, userId, regionId)));
    }

    /// <summary>Every hunt of the player's in the realm, rolling nothing: what the map and the region view ask of a place.</summary>
    [HttpGet("~/api/gameinstance/{gameInstanceId:guid}/hunts")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<HuntBoardResponse>> Mine(Guid gameInstanceId)
    {
        if (UserId is not { } userId) return Unauthorized();
        if (!await _membership.IsMemberAsync(gameInstanceId, userId)) return Forbid();
        return Ok(await _hunts.MineAsync(gameInstanceId, userId));
    }

    [HttpPost("take")]
    public Task<ActionResult<HuntBoardResponse>> Take(Guid gameInstanceId, string regionId, [FromBody] HuntOrderRequest request) =>
        OrderAsync(gameInstanceId, regionId, request, "HUNT-TAKE", user => _hunts.TakeAsync(gameInstanceId, user, regionId, request.Slot, request.SiteId));

    [HttpPost("drop")]
    public Task<ActionResult<HuntBoardResponse>> Drop(Guid gameInstanceId, string regionId, [FromBody] HuntOrderRequest request) =>
        OrderAsync(gameInstanceId, regionId, request, "HUNT-DROP", user => _hunts.DropAsync(gameInstanceId, user, regionId, request.Slot, request.SiteId));

    private string? UserId => User.FindFirstValue(ClaimTypes.NameIdentifier);

    private async Task<ActionResult<HuntBoardResponse>> OrderAsync(Guid gameInstanceId, string regionId, HuntOrderRequest request, string what,
        Func<string, Task<HuntOutcome>> order)
    {
        if (UserId is not { } userId) return Unauthorized();
        if (!await _membership.IsMemberAsync(gameInstanceId, userId)) return Forbid();
        if (request.SharedContractVersion != SharedContract.Version)
            return Conflict(new { error = "Shared contract version mismatch.", expected = SharedContract.Version, received = request.SharedContractVersion });

        // A hunt taken after the bell would open a place on a map that is about to be replaced.
        await _seasons.RefuseAfterTheBellAsync(gameInstanceId);

        var outcome = await RealmLock.RunAsync(_context, gameInstanceId, _ => order(userId));
        _sessionLog.Log(outcome.Succeeded ? what : what + "-DENY", $"user={userId} region={regionId} slot={request.Slot}" +
            (outcome.Succeeded ? "" : $" {outcome.Error}: {outcome.Message}"));
        return Answer(outcome);
    }

    private ActionResult<HuntBoardResponse> Answer(HuntOutcome outcome) => outcome.Error switch
    {
        HuntError.None => Ok(outcome.Board),
        // Refused with the board as it stands, so the client shows what is really on offer.
        HuntError.Refused when outcome.Board != null => Conflict(new { message = outcome.Message, board = outcome.Board }),
        HuntError.WorldNotFound or HuntError.RegionNotFound => NotFound(new { message = outcome.Message }),
        _ => Conflict(new { message = outcome.Message })
    };
}
