using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

/// <summary>A party in one fight: its lobby, beginning it and ending it (<see cref="CoopService"/>). The winnings are claimed at <c>pve/claim</c>.</summary>
[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/coop")]
[Authorize]
[RequestSizeLimit(4096)]
public class CoopController : ControllerBase
{
    private readonly CoopService _coop;

    public CoopController(CoopService coop) => _coop = coop;

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    /// <summary>The room the caller sits in, or the lobby that calls them, or 204: for a push that was missed. A leader's read keeps their lobby open.</summary>
    [HttpGet("rooms/mine")]
    public async Task<IActionResult> Mine(Guid gameInstanceId) => await _coop.MineAsync(gameInstanceId, UserId) is { } room ? Ok(room) : NoContent();

    /// <summary>A party leader's GO IN: opens the lobby and calls the party.</summary>
    [HttpPost("rooms")]
    public async Task<IActionResult> Open(Guid gameInstanceId, [FromBody] CoopOpenRequest request) =>
        Answer(await _coop.OpenAsync(gameInstanceId, UserId, request));

    [HttpPost("rooms/{roomId:guid}/again")]
    public async Task<IActionResult> Again(Guid gameInstanceId, Guid roomId) => Answer(await _coop.AgainAsync(gameInstanceId, roomId, UserId));

    [HttpPost("rooms/{roomId:guid}/join")]
    public async Task<IActionResult> Join(Guid gameInstanceId, Guid roomId, [FromBody] CoopGame game) =>
        Answer(await _coop.JoinAsync(gameInstanceId, roomId, UserId, game));

    [HttpPost("rooms/{roomId:guid}/pick")]
    public async Task<IActionResult> Pick(Guid gameInstanceId, Guid roomId, [FromBody] CoopPickRequest request) =>
        Answer(await _coop.PickAsync(gameInstanceId, roomId, UserId, request));

    [HttpPost("rooms/{roomId:guid}/ready")]
    public async Task<IActionResult> Ready(Guid gameInstanceId, Guid roomId, [FromBody] CoopReadyRequest request) =>
        Answer(await _coop.ReadyAsync(gameInstanceId, roomId, UserId, request));

    [HttpPost("rooms/{roomId:guid}/start")]
    public async Task<IActionResult> Start(Guid gameInstanceId, Guid roomId, [FromBody] CoopStartRequest request) =>
        Answer(await _coop.StartAsync(gameInstanceId, roomId, UserId, request));

    [HttpGet("rooms/{roomId:guid}/run")]
    public async Task<IActionResult> Run(Guid gameInstanceId, Guid roomId) => Answer(await _coop.RunAsync(gameInstanceId, roomId, UserId));

    [HttpPost("rooms/{roomId:guid}/result")]
    public async Task<IActionResult> Result(Guid gameInstanceId, Guid roomId, [FromBody] CoopResultRequest request) =>
        Answer(await _coop.ResultAsync(gameInstanceId, roomId, UserId, request));

    /// <summary>Out of the room: NOT THIS TIME, a seat given up, a lobby called off, or a fight quit.</summary>
    [HttpPost("rooms/{roomId:guid}/leave")]
    public async Task<IActionResult> Leave(Guid gameInstanceId, Guid roomId) => Answer(await _coop.LeaveAsync(gameInstanceId, roomId, UserId));

    private IActionResult Answer<T>(CoopAnswer<T> answer) where T : class =>
        answer.Ok ? Ok(answer.Value) : StatusCode(answer.Status, new { message = answer.Message });
}
