using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

/// <summary>
/// The other worlds beyond the map and which of them this player has opened (design earth-kingdom §2, Unity repo).
/// Companies go there and come back through <c>parties/{id}/portal</c> and <c>parties/{id}/recall</c>.
/// </summary>
[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/worlds")]
[Authorize]
public class OtherWorldController : ControllerBase
{
    private readonly OtherWorldService _worlds;
    private readonly RealmMembershipService _membership;
    private readonly IWebHostEnvironment _environment;

    public OtherWorldController(OtherWorldService worlds, RealmMembershipService membership, IWebHostEnvironment environment)
    {
        _worlds = worlds;
        _membership = membership;
        _environment = environment;
    }

    [HttpGet]
    public async Task<ActionResult<OtherWorldsResponse>> List(Guid gameInstanceId)
    {
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        return Ok(await _worlds.ListAsync(gameInstanceId, userId));
    }

    // -----------------------------------------------------------------
    // Debug (Development only; Combat Debug → Other Worlds). The real unlock is the Deep Envoy's quest (#2).
    // -----------------------------------------------------------------

    [HttpPost("{world}/debug/unlock")]
    public async Task<ActionResult<OtherWorldsResponse>> DebugUnlock(Guid gameInstanceId, string world)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        if (!OtherWorldRules.TryParseKey(world, out var which)) return NotFound(new { message = "There is no such world." });

        await _worlds.UnlockAsync(gameInstanceId, userId, which, "debug");
        return Ok(await _worlds.ListAsync(gameInstanceId, userId));
    }

    [HttpPost("{world}/debug/seal")]
    public async Task<ActionResult<OtherWorldsResponse>> DebugSeal(Guid gameInstanceId, string world)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        if (!OtherWorldRules.TryParseKey(world, out var which)) return NotFound(new { message = "There is no such world." });

        await _worlds.SealAsync(gameInstanceId, userId, which);
        return Ok(await _worlds.ListAsync(gameInstanceId, userId));
    }

    private async Task<string?> MemberAsync(Guid gameInstanceId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null || !await _membership.IsMemberAsync(gameInstanceId, userId)) return null;
        return userId;
    }
}
