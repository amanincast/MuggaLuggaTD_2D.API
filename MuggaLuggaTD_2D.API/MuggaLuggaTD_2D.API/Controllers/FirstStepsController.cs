using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

/// <summary>The Guided Path (grown from First Steps, design 12c): the player's progress on this world, and its chest.</summary>
[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/first-steps")]
[Authorize]
public class FirstStepsController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly FirstStepsService _steps;
    private readonly SeasonScoreService _seasons;
    private readonly IWebHostEnvironment _environment;

    public FirstStepsController(ApplicationDbContext context, FirstStepsService steps, SeasonScoreService seasons,
        IWebHostEnvironment environment)
    {
        _environment = environment;
        _context = context;
        _steps = steps;
        _seasons = seasons;
    }

    [HttpGet]
    public async Task<ActionResult<FirstStepsResponse>> Read(Guid gameInstanceId)
    {
        var userId = UserId();
        if (userId == null) return Unauthorized();
        if (!await HasAccess(gameInstanceId, userId)) return Forbid();
        await _seasons.EnsureSeasonCurrentAsync(gameInstanceId);
        return Ok(await ProgressOf(gameInstanceId, userId));
    }

    /// <summary>Ticks a step the client may report: only those that grant nothing on their own.</summary>
    [HttpPost("mark")]
    public async Task<ActionResult<FirstStepsResponse>> Mark(Guid gameInstanceId, [FromBody] FirstStepsMarkRequest request)
    {
        var userId = UserId();
        if (userId == null) return Unauthorized();
        if (!await HasAccess(gameInstanceId, userId)) return Forbid();
        if (!GuidedPathRules.MayClientReport(request.Step))
            return BadRequest(new { error = "That step is recorded where it happens, not reported." });

        await _steps.RecordAsync(gameInstanceId, userId, request.Step);
        return Ok(await ProgressOf(gameInstanceId, userId));
    }

    /// <summary>The player has seen a world's crossing (worlds-story §7.1), so it isn't played for them again this season.</summary>
    [HttpPost("seen")]
    public async Task<ActionResult<FirstStepsResponse>> Seen(Guid gameInstanceId, [FromBody] FirstStepsSeenRequest request)
    {
        var userId = UserId();
        if (userId == null) return Unauthorized();
        if (!await HasAccess(gameInstanceId, userId)) return Forbid();
        if (!OtherWorldRules.TryParseKey(request.World, out var world)) return BadRequest(new { error = "There is no such world." });

        await _steps.SawAsync(gameInstanceId, userId, world);
        return Ok(await ProgressOf(gameInstanceId, userId));
    }

    [HttpPost("open-chest")]
    public async Task<ActionResult<FirstStepsChestResponse>> OpenChest(Guid gameInstanceId)
    {
        var userId = UserId();
        if (userId == null) return Unauthorized();
        if (!await HasAccess(gameInstanceId, userId)) return Forbid();
        await _seasons.EnsureSeasonCurrentAsync(gameInstanceId);

        var (error, item) = await _steps.OpenChestAsync(gameInstanceId, userId);
        return error switch
        {
            FirstStepsError.None => Ok(new FirstStepsChestResponse(item!, (await ProgressOf(gameInstanceId, userId)).Done)),
            FirstStepsError.NotFinished => Conflict(new { error = "Finish every step first." }),
            FirstStepsError.AlreadyOpened => Conflict(new { error = "You have already opened this world's chest." }),
            _ => Conflict(new { error = "The chest is empty: there is no gear to give." })
        };
    }

    /// <summary>
    /// Old Hobb's gift for the Forge step (ClickUp 21): a matching pair and one ascent's cost, once, while that step is
    /// the current one. The pieces come back for the client to add to its inventory; the materials and gold are in the
    /// wallet and the purse.
    /// </summary>
    [HttpPost("gift")]
    public async Task<ActionResult<FirstStepsGiftResponse>> TakeGift(Guid gameInstanceId)
    {
        var userId = UserId();
        if (userId == null) return Unauthorized();
        if (!await HasAccess(gameInstanceId, userId)) return Forbid();
        await _seasons.EnsureSeasonCurrentAsync(gameInstanceId);

        var (error, items, cost) = await _steps.TakeGiftAsync(gameInstanceId, userId);
        return error switch
        {
            FirstStepsError.None => Ok(new FirstStepsGiftResponse(items, cost!.Materials, cost.Gold, (await ProgressOf(gameInstanceId, userId)).Done)),
            FirstStepsError.NotFinished => Conflict(new { error = "Hobb's gift waits for the Forge step." }),
            FirstStepsError.AlreadyOpened => Conflict(new { error = "Hobb has already given you his gift on this world." }),
            _ => Conflict(new { error = "There is no gear to give." })
        };
    }

    /// <summary>Debug, Development only: records every step up to and including the one named (Combat Debug).</summary>
    [HttpPost("debug/complete")]
    public async Task<ActionResult<FirstStepsResponse>> DebugComplete(Guid gameInstanceId, [FromBody] FirstStepsMarkRequest request)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = UserId();
        if (userId == null) return Unauthorized();
        if (!await HasAccess(gameInstanceId, userId)) return Forbid();
        await _steps.DebugCompleteToAsync(gameInstanceId, userId, request.Step, request.PassOver);
        return Ok(await ProgressOf(gameInstanceId, userId));
    }

    /// <summary>
    /// Debug, Development only: forgets this player's path on this world (Combat Debug), to begin it as a newcomer or as
    /// someone who has finished <paramref name="chaptersBefore"/> chapters.
    /// </summary>
    [HttpPost("debug/reset")]
    public async Task<ActionResult<FirstStepsResponse>> DebugReset(Guid gameInstanceId, [FromQuery] int chaptersBefore = 0)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = UserId();
        if (userId == null) return Unauthorized();
        if (!await HasAccess(gameInstanceId, userId)) return Forbid();
        await _steps.DebugResetAsync(gameInstanceId, userId, Math.Clamp(chaptersBefore, 0, RoadRules.LastChapter));
        return Ok(await ProgressOf(gameInstanceId, userId));
    }

    private async Task<FirstStepsResponse> ProgressOf(Guid gameInstanceId, string userId)
    {
        var path = await _steps.PathAsync(gameInstanceId, userId);
        return new FirstStepsResponse(path.Done, path.ChestOpened, path.Current, path.TargetRegionId, path.Veteran, path.GiftTaken,
            path.Road, path.RoadCurrent, path.RoadLand, path.ChaptersBefore, path.KeepsAll, path.Marches, path.Bases, path.Marks, path.Seen, path.UnderworldOpen);
    }

    private string? UserId() => User.FindFirstValue(ClaimTypes.NameIdentifier);

    private async Task<bool> HasAccess(Guid gameInstanceId, string userId)
        => await _context.GameInstances.AnyAsync(g => g.Id == gameInstanceId &&
            (g.OwnerId == userId || g.PlayerGameData.Any(p => p.UserId == userId)));
}
