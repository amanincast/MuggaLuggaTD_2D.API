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
    private readonly EnvoyService _envoy;

    public OtherWorldController(OtherWorldService worlds, RealmMembershipService membership, IWebHostEnvironment environment, EnvoyService envoy)
    {
        _worlds = worlds;
        _envoy = envoy;
        _membership = membership;
        _environment = environment;
    }

    [HttpGet]
    public async Task<ActionResult<OtherWorldsResponse>> List(Guid gameInstanceId)
    {
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        // The Deep Envoy writes once she is due (earth-kingdom #2), so the map's first read shows the land sealed.
        return Ok(await _worlds.ListAsync(gameInstanceId, userId, await _envoy.CheckAsync(gameInstanceId, userId)));
    }

    /// <summary>Debug: the Envoy writes now, whatever the Path and levels (Combat Debug → Other Worlds).</summary>
    [HttpPost("debug/envoy")]
    public async Task<ActionResult<OtherWorldsResponse>> DebugEnvoy(Guid gameInstanceId)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        return Ok(await _worlds.ListAsync(gameInstanceId, userId, await _envoy.CheckAsync(gameInstanceId, userId, force: true)));
    }

    /// <summary>Debug: forgets the Envoy's quest, so she writes again when next due.</summary>
    [HttpPost("debug/envoy/forget")]
    public async Task<ActionResult<OtherWorldsResponse>> DebugForgetEnvoy(Guid gameInstanceId)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        await _envoy.DebugForgetAsync(gameInstanceId, userId);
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
        return Ok(await _worlds.ListAsync(gameInstanceId, userId, await _envoy.CheckAsync(gameInstanceId, userId)));
    }

    [HttpPost("{world}/debug/seal")]
    public async Task<ActionResult<OtherWorldsResponse>> DebugSeal(Guid gameInstanceId, string world)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        if (!OtherWorldRules.TryParseKey(world, out var which)) return NotFound(new { message = "There is no such world." });

        await _worlds.SealAsync(gameInstanceId, userId, which);
        return Ok(await _worlds.ListAsync(gameInstanceId, userId, await _envoy.CheckAsync(gameInstanceId, userId)));
    }

    private async Task<string?> MemberAsync(Guid gameInstanceId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null || !await _membership.IsMemberAsync(gameInstanceId, userId)) return null;
        return userId;
    }
}
