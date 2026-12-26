using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

/// <summary>What is built in a region, and building there (bases B4, docs/design/bases.md §5, Unity repo).</summary>
[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/regions/{regionId}/base")]
[Authorize]
[RequestSizeLimit(32 * 1024)]
public class RegionBaseController : ControllerBase
{
    private readonly RealmMembershipService _membership;
    private readonly RegionBuildService _builds;
    private readonly SeasonScoreService _seasons;
    private readonly ISessionLog _sessionLog;

    public RegionBaseController(RealmMembershipService membership, RegionBuildService builds, SeasonScoreService seasons, ISessionLog sessionLog)
    {
        _membership = membership;
        _builds = builds;
        _seasons = seasons;
        _sessionLog = sessionLog;
    }

    [HttpGet]
    public async Task<ActionResult<RegionBaseResponse>> Read(Guid gameInstanceId, string regionId)
    {
        if (UserId is not { } userId) return Unauthorized();
        if (!await _membership.IsMemberAsync(gameInstanceId, userId)) return Forbid();
        return Answer(await _builds.ReadAsync(gameInstanceId, userId, regionId));
    }

    [HttpPost("place")]
    public Task<ActionResult<RegionBaseResponse>> Place(Guid gameInstanceId, string regionId, [FromBody] PlacePiecesRequest request) =>
        OrderAsync(gameInstanceId, regionId, request.SharedContractVersion, user => _builds.PlaceAsync(gameInstanceId, user, regionId, request.Pieces));

    [HttpPost("move")]
    public Task<ActionResult<RegionBaseResponse>> Move(Guid gameInstanceId, string regionId, [FromBody] MovePieceRequest request) =>
        OrderAsync(gameInstanceId, regionId, request.SharedContractVersion,
            user => _builds.MoveAsync(gameInstanceId, user, regionId, request.PieceId, request.X, request.Y, request.Turned));

    [HttpPost("raise")]
    public Task<ActionResult<RegionBaseResponse>> Raise(Guid gameInstanceId, string regionId, [FromBody] RaisePieceRequest request) =>
        OrderAsync(gameInstanceId, regionId, request.SharedContractVersion, user => _builds.RaiseAsync(gameInstanceId, user, regionId, request.PieceId));

    [HttpPost("teach")]
    public Task<ActionResult<RegionBaseResponse>> Teach(Guid gameInstanceId, string regionId, [FromBody] TeachStudyRequest request) =>
        OrderAsync(gameInstanceId, regionId, request.SharedContractVersion,
            user => _builds.TeachAsync(gameInstanceId, user, regionId, request.PieceId, request.Subject, request.Focus));

    [HttpPost("attune")]
    public Task<ActionResult<RegionBaseResponse>> Attune(Guid gameInstanceId, string regionId, [FromBody] AttuneTowerRequest request) =>
        OrderAsync(gameInstanceId, regionId, request.SharedContractVersion,
            user => _builds.AttuneAsync(gameInstanceId, user, regionId, request.PieceId, request.Element));

    [HttpPost("mend")]
    public Task<ActionResult<RegionBaseResponse>> Mend(Guid gameInstanceId, string regionId, [FromBody] MendPiecesRequest request) =>
        OrderAsync(gameInstanceId, regionId, request.SharedContractVersion, user => _builds.MendAsync(gameInstanceId, user, regionId, request.PieceIds));

    [HttpPost("takedown")]
    public Task<ActionResult<RegionBaseResponse>> TakeDown(Guid gameInstanceId, string regionId, [FromBody] TakeDownPiecesRequest request) =>
        OrderAsync(gameInstanceId, regionId, request.SharedContractVersion, user => _builds.TakeDownAsync(gameInstanceId, user, regionId, request.PieceIds));

    private string? UserId => User.FindFirstValue(ClaimTypes.NameIdentifier);

    private async Task<ActionResult<RegionBaseResponse>> OrderAsync(Guid gameInstanceId, string regionId, string contract,
        Func<string, Task<RegionBuildOutcome>> order)
    {
        if (UserId is not { } userId) return Unauthorized();
        if (!await _membership.IsMemberAsync(gameInstanceId, userId)) return Forbid();
        if (contract != SharedContract.Version)
            return Conflict(new { error = "Shared contract version mismatch.", expected = SharedContract.Version, received = contract });

        // Building after the bell would pay for walls on a map that is about to be replaced.
        await _seasons.RefuseAfterTheBellAsync(gameInstanceId);

        var outcome = await order(userId);
        if (!outcome.Succeeded) _sessionLog.Log("BUILD-DENY", $"user={userId} region={regionId} {outcome.Error}: {outcome.Message}");
        return Answer(outcome);
    }

    private ActionResult<RegionBaseResponse> Answer(RegionBuildOutcome outcome) => outcome.Error switch
    {
        RegionBuildError.None => Ok(outcome.Response),
        RegionBuildError.WorldNotFound or RegionBuildError.RegionNotFound => NotFound(new { error = outcome.Message }),
        _ => Conflict(new { error = outcome.Message })
    };
}
