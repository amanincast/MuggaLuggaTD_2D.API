using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

/// <summary>Parties of players, and finding friends (<see cref="SocialPartyService"/>). Companies of heroes are <see cref="PartyController"/>'s.</summary>
[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/social-party")]
[Authorize]
[RequestSizeLimit(4096)]
public class SocialPartyController : ControllerBase
{
    private readonly SocialPartyService _parties;

    public SocialPartyController(SocialPartyService parties) => _parties = parties;

    private string UserId => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    [HttpGet]
    public async Task<IActionResult> Mine(Guid gameInstanceId) => await _parties.StateAsync(gameInstanceId, UserId) is { } state ? Ok(state) : NotFound();

    [HttpGet("friends")]
    public async Task<IActionResult> Friends(Guid gameInstanceId) => await _parties.FriendsAsync(gameInstanceId, UserId) is { } friends ? Ok(friends) : NotFound();

    /// <summary>Who else plays here and is no friend yet.</summary>
    [HttpGet("people")]
    public async Task<IActionResult> People(Guid gameInstanceId) => await _parties.PeopleAsync(gameInstanceId, UserId) is { } people ? Ok(people) : NotFound();

    [HttpPost("invites")]
    public async Task<IActionResult> Invite(Guid gameInstanceId, [FromBody] SocialUserRequest request) =>
        Answer(await _parties.InviteAsync(gameInstanceId, UserId, request.UserId ?? ""));

    [HttpPost("invites/{inviteId:guid}/join")]
    public async Task<IActionResult> Join(Guid gameInstanceId, Guid inviteId) => Answer(await _parties.JoinAsync(gameInstanceId, UserId, inviteId));

    /// <summary>A no to an invite, or taking one's own back.</summary>
    [HttpPost("invites/{inviteId:guid}/drop")]
    public async Task<IActionResult> DropInvite(Guid gameInstanceId, Guid inviteId) => Answer(await _parties.DropInviteAsync(gameInstanceId, UserId, inviteId));

    [HttpPost("leave")]
    public async Task<IActionResult> Leave(Guid gameInstanceId) => Answer(await _parties.LeaveAsync(gameInstanceId, UserId));

    [HttpPost("remove")]
    public async Task<IActionResult> Remove(Guid gameInstanceId, [FromBody] SocialUserRequest request) =>
        Answer(await _parties.RemoveAsync(gameInstanceId, UserId, request.UserId ?? ""));

    [HttpPost("leader")]
    public async Task<IActionResult> MakeLeader(Guid gameInstanceId, [FromBody] SocialUserRequest request) =>
        Answer(await _parties.MakeLeaderAsync(gameInstanceId, UserId, request.UserId ?? ""));

    /// <summary>LEAD THIS: the lead for one fight.</summary>
    [HttpPost("lend")]
    public async Task<IActionResult> Lend(Guid gameInstanceId, [FromBody] SocialUserRequest request) =>
        Answer(await _parties.LendAsync(gameInstanceId, UserId, request.UserId ?? ""));

    [HttpPost("take-back")]
    public async Task<IActionResult> TakeBack(Guid gameInstanceId) => Answer(await _parties.TakeBackAsync(gameInstanceId, UserId));

    /// <summary>Every member's next step on THE ROAD, and the party's next fight.</summary>
    [HttpGet("road")]
    public async Task<IActionResult> Road(Guid gameInstanceId) => await _parties.RoadAsync(gameInstanceId, UserId) is { } road ? Ok(road) : NotFound();

    [HttpGet("code")]
    public async Task<IActionResult> Code() => Ok(new FriendCodeDto(await _parties.CodeAsync(UserId)));

    /// <summary>A write as far as the rate limits go: it is a guess at a name or a code (<see cref="RateLimits.IsTrade"/>).</summary>
    [HttpPost("find")]
    public async Task<IActionResult> Find([FromBody] SocialFindRequest request) => Ok(await _parties.FindAsync(UserId, request.Text));

    private IActionResult Answer(SocialAnswer answer) => answer.Why == null ? Ok(answer.State) : Conflict(new { message = answer.Why });
}
