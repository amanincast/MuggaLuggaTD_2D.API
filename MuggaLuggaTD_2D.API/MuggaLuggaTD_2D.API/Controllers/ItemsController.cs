using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

/// <summary>
/// What the ledger says a player holds (Hardening 6). A bought or rewarded item is granted on the
/// server and added to the client's inventory, which saves later; a client that crashed between
/// the two had a grant with no item, and saves only ever drop what the ledger lacks, never add.
/// The Hall reads this on entry and puts back whatever is missing.
/// </summary>
[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/items")]
[Authorize]
public class ItemsController : ControllerBase
{
    private readonly ItemLedgerService _items;
    private readonly RealmMembershipService _membership;

    public ItemsController(ItemLedgerService items, RealmMembershipService membership)
    {
        _items = items;
        _membership = membership;
    }

    [HttpGet("held")]
    public async Task<IActionResult> Held(Guid gameInstanceId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        if (!await _membership.IsMemberAsync(gameInstanceId, userId)) return Forbid();

        await _items.EnsureAdoptedAsync(gameInstanceId, userId);
        var held = await _items.HeldAsync(gameInstanceId, userId);
        return Ok(new { items = held.Select(g => JsonSerializer.Deserialize<JsonElement>(g.ItemJson)).ToList() });
    }

    /// <summary>The ids of the pieces the player has locked (design 18e). The Hall reads it with the stash.</summary>
    [HttpGet("locks")]
    public async Task<IActionResult> Locks(Guid gameInstanceId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        if (!await _membership.IsMemberAsync(gameInstanceId, userId)) return Forbid();
        return Ok(new { itemIds = await _items.LockedIdsAsync(gameInstanceId, userId) });
    }

    public record LockRequest(bool Locked);

    /// <summary>Locks or unlocks one piece the player holds.</summary>
    [HttpPut("{itemId}/lock")]
    public async Task<IActionResult> Lock(Guid gameInstanceId, string itemId, [FromBody] LockRequest request)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        if (!await _membership.IsMemberAsync(gameInstanceId, userId)) return Forbid();
        if (!await _items.SetLockedAsync(gameInstanceId, userId, itemId, request.Locked))
            return NotFound(new { error = "You do not hold that piece, or it is on the Bazaar." });
        return Ok(new { itemId, locked = request.Locked });
    }

    /// <summary>A piece's story, oldest first (design 18a, ITS STORY).</summary>
    [HttpGet("{itemId}/story")]
    public async Task<IActionResult> Story(Guid gameInstanceId, string itemId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        if (!await _membership.IsMemberAsync(gameInstanceId, userId)) return Forbid();
        var story = await _items.StoryAsync(gameInstanceId, userId, itemId);
        if (story == null) return NotFound(new { error = "You do not hold that piece." });
        return Ok(new
        {
            itemId,
            entries = story.Select(e => new { kind = e.Kind, at = e.At, siteId = e.SiteId, company = e.Company, detail = e.Detail }).ToList(),
        });
    }
}
