using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

/// <summary>Two friends on one leg of the delve: gathering, beginning and ending it (<see cref="CoopService"/>). The winnings are claimed at <c>pve/claim</c>.</summary>
[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/coop")]
[Authorize]
[RequestSizeLimit(4096)]
public class CoopController : ControllerBase
{
    private readonly CoopService _coop;

    public CoopController(CoopService coop) => _coop = coop;

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    [HttpGet("friends")]
    public async Task<IActionResult> Friends(Guid gameInstanceId, [FromQuery] string? kind = null, [FromQuery] string? target = null) =>
        Ok(await _coop.FriendsAsync(gameInstanceId, UserId, kind, target));

    /// <summary>Everyone else in this realm and what they are to the caller: friend, asks you, asked, none.</summary>
    [HttpGet("people")]
    public async Task<IActionResult> People(Guid gameInstanceId, [FromQuery] string? kind = null, [FromQuery] string? target = null) =>
        Ok(await _coop.PeopleAsync(gameInstanceId, UserId, kind, target));

    /// <summary>The room the caller is in or invited to, or 204: for a push that was missed.</summary>
    [HttpGet("rooms/mine")]
    public async Task<IActionResult> Mine(Guid gameInstanceId) => await _coop.MineAsync(gameInstanceId, UserId) is { } room ? Ok(room) : NoContent();

    [HttpPost("rooms")]
    public async Task<IActionResult> Invite(Guid gameInstanceId, [FromBody] CoopInviteRequest request) =>
        Answer(await _coop.InviteAsync(gameInstanceId, UserId, request));

    [HttpPost("rooms/{roomId:guid}/accept")]
    public async Task<IActionResult> Accept(Guid gameInstanceId, Guid roomId, [FromBody] CoopAcceptRequest request) =>
        Answer(await _coop.AcceptAsync(gameInstanceId, roomId, UserId, request));

    [HttpPost("rooms/{roomId:guid}/terms")]
    public async Task<IActionResult> Terms(Guid gameInstanceId, Guid roomId, [FromBody] CoopTermsRequest request) =>
        Answer(await _coop.TermsAsync(gameInstanceId, roomId, UserId, request));

    [HttpPost("rooms/{roomId:guid}/ready")]
    public async Task<IActionResult> Ready(Guid gameInstanceId, Guid roomId, [FromBody] CoopReadyRequest request) =>
        Answer(await _coop.ReadyAsync(gameInstanceId, roomId, UserId, request));

    [HttpPost("rooms/{roomId:guid}/begin")]
    public async Task<IActionResult> Begin(Guid gameInstanceId, Guid roomId, [FromBody] CoopBeginRequest request) =>
        Answer(await _coop.BeginAsync(gameInstanceId, roomId, UserId, request));

    [HttpGet("rooms/{roomId:guid}/run")]
    public async Task<IActionResult> Run(Guid gameInstanceId, Guid roomId) => Answer(await _coop.RunAsync(gameInstanceId, roomId, UserId));

    [HttpPost("rooms/{roomId:guid}/result")]
    public async Task<IActionResult> Result(Guid gameInstanceId, Guid roomId, [FromBody] CoopResultRequest request) =>
        Answer(await _coop.ResultAsync(gameInstanceId, roomId, UserId, request));

    /// <summary>Out of the room: declining an invite, leaving a group, or quitting a fight.</summary>
    [HttpPost("rooms/{roomId:guid}/decline")]
    [HttpPost("rooms/{roomId:guid}/leave")]
    public async Task<IActionResult> Leave(Guid gameInstanceId, Guid roomId) => Answer(await _coop.LeaveAsync(gameInstanceId, roomId, UserId));

    private IActionResult Answer<T>(CoopAnswer<T> answer) where T : class =>
        answer.Ok ? Ok(answer.Value) : StatusCode(answer.Status, new { message = answer.Message });
}
