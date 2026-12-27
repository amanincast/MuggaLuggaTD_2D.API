using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Services;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Controllers;

/// <summary>The Furnace (design furnace, Unity repo): its state, its runs and its Workshop. All of it answers 404 while <c>Furnace:Open</c> is off.</summary>
[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/worlds/furnace")]
[Authorize]
public class FurnaceController : ControllerBase
{
    private readonly FurnaceService _furnace;
    private readonly RealmMembershipService _membership;
    private readonly IWebHostEnvironment _environment;
    private readonly FurnaceSettings _settings;

    public FurnaceController(FurnaceService furnace, RealmMembershipService membership, IWebHostEnvironment environment, FurnaceSettings settings)
    {
        _furnace = furnace;
        _membership = membership;
        _environment = environment;
        _settings = settings;
    }

    [HttpGet]
    public Task<ActionResult<FurnaceDto>> State(Guid gameInstanceId) => ForMemberAsync<FurnaceDto>(gameInstanceId, async userId =>
        await _furnace.StateAsync(gameInstanceId, userId) is { } state ? Ok(state) : NotFound());

    /// <summary>Begins a run; any the player still had open in this realm ends.</summary>
    [HttpPost("runs")]
    public Task<ActionResult<FurnaceRunDto>> Begin(Guid gameInstanceId, [FromBody] FurnaceBeginRequest request) =>
        ForMemberAsync(gameInstanceId, async userId => Answer(await _furnace.BeginAsync(gameInstanceId, userId, request)));

    /// <summary>The next checkpoint held: its ten waves are paid.</summary>
    [HttpPost("runs/{runId:guid}/checkpoint")]
    public Task<ActionResult<FurnaceHeldDto>> Checkpoint(Guid gameInstanceId, Guid runId, [FromBody] FurnaceHeldRequest request) =>
        ForMemberAsync(gameInstanceId, async userId => Answer(await _furnace.HeldAsync(gameInstanceId, userId, runId, request, finish: false)));

    /// <summary>The run is over: the waves held since its last checkpoint are paid.</summary>
    [HttpPost("runs/{runId:guid}/finish")]
    public Task<ActionResult<FurnaceHeldDto>> Finish(Guid gameInstanceId, Guid runId, [FromBody] FurnaceHeldRequest request) =>
        ForMemberAsync(gameInstanceId, async userId => Answer(await _furnace.HeldAsync(gameInstanceId, userId, runId, request, finish: true)));

    [HttpPost("workshop/raise")]
    public Task<ActionResult<FurnaceDto>> Raise(Guid gameInstanceId, [FromBody] WorkshopRaiseRequest request) =>
        ForMemberAsync(gameInstanceId, async userId => Answer(await _furnace.RaiseAsync(gameInstanceId, userId, request)));

    /// <summary>Development only (Combat Debug): the season's deepest wave, and today's paid runs back.</summary>
    [HttpPost("debug/best")]
    public Task<ActionResult<FurnaceDto>> DebugBest(Guid gameInstanceId, [FromBody] FurnaceDebugRequest request) =>
        ForMemberAsync<FurnaceDto>(gameInstanceId, async userId => !_environment.IsDevelopment() ? NotFound()
            : await _furnace.DebugSetAsync(gameInstanceId, userId, request.Deepest) is { } state ? Ok(state) : NotFound());

    /// <summary>Development only (Combat Debug): a Furnace unique, as a boss wave would leave it.</summary>
    [HttpPost("debug/unique")]
    public Task<ActionResult<ItemSaveData>> DebugUnique(Guid gameInstanceId, [FromBody] FurnaceUniqueDebugRequest request) =>
        ForMemberAsync<ItemSaveData>(gameInstanceId, async userId => !_environment.IsDevelopment() ? NotFound()
            : await _furnace.DebugUniqueAsync(gameInstanceId, userId, request.Wave, request.Id) is { } piece ? Ok(piece) : NotFound());

    private ActionResult<T> Answer<T>(FurnaceOutcome<T> outcome) where T : class
    {
        var said = new { message = outcome.Message, retryAfterSeconds = outcome.RetryAfterSeconds };
        return outcome.Error switch
        {
            FurnaceError.None => Ok(outcome.Answer),
            FurnaceError.NoSuchRun => NotFound(said),
            FurnaceError.NotEnough or FurnaceError.NotBelieved => BadRequest(said),
            _ => Conflict(said),
        };
    }

    private async Task<ActionResult<T>> ForMemberAsync<T>(Guid gameInstanceId, Func<string, Task<ActionResult<T>>> work)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null || !await _membership.IsMemberAsync(gameInstanceId, userId)) return Forbid();
        return _settings.Open ? await work(userId) : NotFound();
    }
}
