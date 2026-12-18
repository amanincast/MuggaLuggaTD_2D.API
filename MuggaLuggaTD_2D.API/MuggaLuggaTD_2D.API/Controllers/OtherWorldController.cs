using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Services;
using StateManagement.Models;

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
    private readonly DelveService _delve;
    private readonly ItemLedgerService _items;
    private readonly IGameContentProvider _content;
    private readonly RiftbornWorldService _riftborn;

    public OtherWorldController(OtherWorldService worlds, RealmMembershipService membership, IWebHostEnvironment environment, EnvoyService envoy,
        DelveService delve, ItemLedgerService items, IGameContentProvider content, RiftbornWorldService riftborn)
    {
        _riftborn = riftborn;
        _worlds = worlds;
        _items = items;
        _content = content;
        _delve = delve;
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

        if (OtherWorldRules.Info(which).KeepsUnlock) await _worlds.UnlockAsync(gameInstanceId, userId, which, "debug");
        else await _riftborn.DebugSetWonAsync(gameInstanceId, userId, RiftbornWorldRules.GatePlaces);
        return Ok(await _worlds.ListAsync(gameInstanceId, userId, await _envoy.CheckAsync(gameInstanceId, userId)));
    }

    [HttpPost("{world}/debug/seal")]
    public async Task<ActionResult<OtherWorldsResponse>> DebugSeal(Guid gameInstanceId, string world)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        if (!OtherWorldRules.TryParseKey(world, out var which)) return NotFound(new { message = "There is no such world." });

        if (OtherWorldRules.Info(which).KeepsUnlock) await _worlds.SealAsync(gameInstanceId, userId, which);
        else await _riftborn.DebugSetWonAsync(gameInstanceId, userId, 0);
        return Ok(await _worlds.ListAsync(gameInstanceId, userId, await _envoy.CheckAsync(gameInstanceId, userId)));
    }

    /// <summary>Debug: how many of the trial's fights you have won at the Riftborn's gate. The realm's gate itself opens with a sealed Great Rift.</summary>
    [HttpPost("riftborn/debug/gate")]
    public async Task<ActionResult<OtherWorldsResponse>> DebugGate(Guid gameInstanceId, [FromBody] RiftbornGateDebugRequest request)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        await _riftborn.DebugSetWonAsync(gameInstanceId, userId, request?.Won ?? 0);
        return Ok(await _worlds.ListAsync(gameInstanceId, userId, await _envoy.CheckAsync(gameInstanceId, userId)));
    }

    /// <summary>Your road through the Riftborn's world (next-direction #19): given at the first look once the trial is passed.</summary>
    [HttpGet("riftborn/road")]
    public async Task<ActionResult<RiftbornRoadDto>> Road(Guid gameInstanceId)
    {
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        return Ok(await _riftborn.RoadAsync(gameInstanceId, userId));
    }

    /// <summary>
    /// The Riftborn's star map (next-direction #20): every road's players, where their banners stand and who freed what. Only once
    /// the world is open to you; it gives no road.
    /// </summary>
    [HttpGet("riftborn/star")]
    public async Task<ActionResult<RiftbornStarDto>> Star(Guid gameInstanceId)
    {
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        var star = await _riftborn.StarAsync(gameInstanceId, userId);
        return star == null ? Forbid() : Ok(star);
    }

    /// <summary>Debug: sets one region of your road (Combat Debug → Other Worlds).</summary>
    [HttpPost("riftborn/debug/road")]
    public async Task<ActionResult<RiftbornRoadDto>> DebugRoad(Guid gameInstanceId, [FromBody] RiftbornRoadDebugRequest request)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        if (request == null) return BadRequest();
        return Ok(await _riftborn.DebugSetRegionAsync(gameInstanceId, userId, request));
    }

    // -----------------------------------------------------------------
    // The delve (earth-kingdom #3). Its legs are fought through pve/begin and pve/claim at world:earth:{depth}.
    // -----------------------------------------------------------------

    /// <summary>The Shaft's numbers: open or not, your deepest, the realm's deepest, the season.</summary>
    [HttpGet("earth/delve")]
    public async Task<ActionResult<DelveStateDto>> Delve(Guid gameInstanceId)
    {
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        return Ok(await _delve.StateAsync(gameInstanceId, userId));
    }

    /// <summary>Debug: sets your deepest checkpoint (Combat Debug → Other Worlds). 0 sends you back to the gate.</summary>
    [HttpPost("earth/delve/debug")]
    public async Task<ActionResult<DelveStateDto>> DebugDelve(Guid gameInstanceId, [FromBody] DelveDebugRequest request)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        await _delve.DebugSetDeepestAsync(gameInstanceId, userId, request?.Deepest ?? 0);
        return Ok(await _delve.StateAsync(gameInstanceId, userId));
    }

    /// <summary>
    /// Debug: grants a piece carrying the influence of the stratum boss at <c>depth</c> (earth-kingdom #13), at that
    /// leg's level and rarity floor, whether or not its boss is live yet. Combat Debug → Other Worlds.
    /// </summary>
    [HttpPost("earth/delve/debug/influence")]
    public async Task<ActionResult<ItemSaveData>> DebugInfluence(Guid gameInstanceId, [FromBody] DelveDebugRequest request)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        int depth = Math.Max(DelveRules.LegsPerStratum, request?.Deepest ?? DelveRules.LegsPerStratum);
        depth -= depth % DelveRules.LegsPerStratum;
        var piece = BossInfluenceRules.Make(depth, DelveRules.Level(depth), _content.DroppableItems.ToList(), Random.Shared);
        if (piece == null) return NotFound();
        await _items.GrantAsync(gameInstanceId, userId, new[] { piece }, $"delve-debug influence depth={depth}");
        return Ok(piece);
    }

    /// <summary>
    /// Debug: grants a piece carrying the influence the Riftborn's lords of road tier <c>Tier</c> (5 to 7) leave (riftborn-world
    /// §8), as a lord's would be: level 30, that tier's rarity floor and lowest gear tier. Combat Debug, Other Worlds.
    /// </summary>
    [HttpPost("riftborn/debug/influence")]
    public async Task<ActionResult<ItemSaveData>> DebugRiftbornInfluence(Guid gameInstanceId, [FromBody] RiftbornInfluenceDebugRequest request)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        var influence = BossInfluenceRules.OfRiftbornTier(request?.Tier ?? 0);
        if (influence == null) return BadRequest("No Riftborn lord leaves an influence at that tier.");
        int tier = influence.RiftbornTier;
        var piece = RiftbornWorldRules.LordPiece(tier, 1, _content.DroppableItems.ToList(), Random.Shared);
        if (piece == null) return NotFound();
        await _items.GrantAsync(gameInstanceId, userId, new[] { piece }, $"riftborn-debug influence tier={tier}");
        return Ok(piece);
    }

    private async Task<string?> MemberAsync(Guid gameInstanceId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null || !await _membership.IsMemberAsync(gameInstanceId, userId)) return null;
        return userId;
    }
}
