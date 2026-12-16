using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

/// <summary>Rifts from other realms (Invasions spec): the realm's rifts, a sealed rift's chest, and the debug hooks.</summary>
[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/rifts")]
[Authorize]
public class RiftController : ControllerBase
{
    private readonly RiftService _rifts;
    private readonly RealmMembershipService _membership;
    private readonly IWebHostEnvironment _environment;

    public RiftController(RiftService rifts, RealmMembershipService membership, IWebHostEnvironment environment)
    {
        _rifts = rifts;
        _membership = membership;
        _environment = environment;
    }

    [HttpGet]
    public async Task<ActionResult<RiftsResponse>> List(Guid gameInstanceId)
    {
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        return Ok(await _rifts.ViewAsync(gameInstanceId, userId));
    }

    [HttpPost("{riftId:guid}/chest")]
    public async Task<ActionResult<RiftChestResponse>> OpenChest(Guid gameInstanceId, Guid riftId)
    {
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();

        var (error, chest) = await _rifts.OpenChestAsync(gameInstanceId, userId, riftId);
        return error switch
        {
            RiftChestError.None => Ok(chest),
            RiftChestError.NoSuchRift => NotFound(new { message = "No such rift." }),
            RiftChestError.NoChest => BadRequest(new { message = "You have no chest from this rift." }),
            RiftChestError.AlreadyOpened => Conflict(new { message = "You have already opened this chest." }),
            _ => StatusCode(500, new { message = "The chest held nothing." }),
        };
    }

    // -----------------------------------------------------------------
    // Rift contracts (Invasions R7)
    // -----------------------------------------------------------------

    /// <summary>The lord posts a contract on their Lesser Rift: Sell (the taker pays) or Hire (the lord pays).</summary>
    [HttpPost("{riftId:guid}/contract")]
    public async Task<ActionResult<RiftsResponse>> PostContract(Guid gameInstanceId, Guid riftId, [FromBody] PostRiftContractRequest request)
    {
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        return await ContractAnswerAsync(gameInstanceId, userId,
            await _rifts.PostContractAsync(gameInstanceId, userId, riftId, request.Kind, request.Price));
    }

    /// <summary>The lord withdraws a contract nobody has taken.</summary>
    [HttpDelete("{riftId:guid}/contract")]
    public async Task<ActionResult<RiftsResponse>> WithdrawContract(Guid gameInstanceId, Guid riftId)
    {
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        return await ContractAnswerAsync(gameInstanceId, userId, await _rifts.WithdrawContractAsync(gameInstanceId, userId, riftId));
    }

    /// <summary>Takes a posted contract: the right to close the rift, for its hold.</summary>
    [HttpPost("{riftId:guid}/contract/take")]
    public async Task<ActionResult<RiftsResponse>> TakeContract(Guid gameInstanceId, Guid riftId)
    {
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        return await ContractAnswerAsync(gameInstanceId, userId, await _rifts.TakeContractAsync(gameInstanceId, userId, riftId));
    }

    private async Task<ActionResult<RiftsResponse>> ContractAnswerAsync(Guid gameInstanceId, string userId, RiftContractOutcome outcome)
    {
        if (outcome.Succeeded) return Ok(await _rifts.ViewAsync(gameInstanceId, userId));
        var body = new { message = outcome.Message };
        return outcome.Error switch
        {
            RiftContractError.NoSuchRift or RiftContractError.NoContract => NotFound(body),
            RiftContractError.NotYours or RiftContractError.OwnContract => StatusCode(403, body),
            RiftContractError.AlreadyPosted or RiftContractError.Held => Conflict(body),
            _ => BadRequest(body),
        };
    }

    // -----------------------------------------------------------------
    // Debug (Development only; Combat Debug → Rifts)
    // -----------------------------------------------------------------

    /// <summary>Opens a rift now, with no omen: Lesser in one of my regions, Great where the rules put it, or in <paramref name="regionId"/>.</summary>
    [HttpPost("debug/open")]
    public async Task<ActionResult<RiftsResponse>> DebugOpen(Guid gameInstanceId, [FromQuery] RiftKind kind, [FromQuery] string? regionId = null)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();

        var (_, error) = await _rifts.DebugOpenAsync(gameInstanceId, userId, kind, regionId);
        if (error != null) return BadRequest(new { message = error });
        return Ok(await _rifts.ViewAsync(gameInstanceId, userId));
    }

    /// <summary>Runs the newest live rift of a kind out of time: a Great Rift erupts, a Lesser Rift invades.</summary>
    [HttpPost("debug/timeout")]
    public async Task<ActionResult<RiftsResponse>> DebugTimeOut(Guid gameInstanceId, [FromQuery] RiftKind kind)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();

        var rift = await _rifts.DebugNewestAsync(gameInstanceId, userId, kind);
        if (rift == null) return BadRequest(new { message = $"No live {kind} Rift." });
        await _rifts.DebugTimeOutAsync(rift);
        return Ok(await _rifts.ViewAsync(gameInstanceId, userId));
    }

    /// <summary>Seals the newest live rift of a kind, as my win: a Great Rift's three places, won in order.</summary>
    [HttpPost("debug/seal")]
    public async Task<ActionResult<RiftsResponse>> DebugSeal(Guid gameInstanceId, [FromQuery] RiftKind kind)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();

        var rift = await _rifts.DebugNewestAsync(gameInstanceId, userId, kind);
        if (rift == null) return BadRequest(new { message = $"No live {kind} Rift." });
        if (!RiftRules.CanFight(rift.Stage)) return BadRequest(new { message = "The rift has not opened yet." });
        if (kind == RiftKind.Great) await _rifts.DebugSetPlacesWonAsync(rift, userId, RiftRules.SiteCount(kind));
        await _rifts.RecordWinAsync(rift.Id, userId, RiftRules.SiteCount(kind) - 1);
        await _rifts.AnnounceAsync(rift.Id);
        return Ok(await _rifts.ViewAsync(gameInstanceId, userId));
    }

    /// <summary>Sets how many of a Great Rift's places I have won this season, 0 to 3, so any of them can be tried at once.</summary>
    [HttpPost("debug/places")]
    public async Task<ActionResult<RiftsResponse>> DebugPlaces(Guid gameInstanceId, [FromQuery] int won)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();

        var rift = await _rifts.DebugNewestAsync(gameInstanceId, userId, RiftKind.Great);
        if (rift == null) return BadRequest(new { message = "No live Great Rift." });
        await _rifts.DebugSetPlacesWonAsync(rift, userId, won);
        return Ok(await _rifts.ViewAsync(gameInstanceId, userId));
    }

    private async Task<string?> MemberAsync(Guid gameInstanceId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null || !await _membership.IsMemberAsync(gameInstanceId, userId)) return null;
        return userId;
    }
}
