using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class GameInstanceController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly RealmMembershipService _membership;
    private readonly RealmDepartureService _departure;

    public GameInstanceController(ApplicationDbContext context, RealmMembershipService membership,
        RealmDepartureService departure)
    {
        _context = context;
        _membership = membership;
        _departure = departure;
    }

    /// <summary>
    /// Leaves a realm for good (ClickUp 33): the joiner's land goes back to the wild and everything they had in it
    /// goes (<see cref="RealmDepartureService.LeaveAsync"/>). The founder cannot leave; they delete it when alone.
    /// </summary>
    [HttpPost("{id:guid}/leave")]
    public async Task<IActionResult> LeaveGameInstance(Guid id)
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        return await _departure.LeaveAsync(id, userId) switch
        {
            RealmLeaveOutcome.Left => NoContent(),
            RealmLeaveOutcome.Owner => Conflict(new { message = "You founded this realm. Delete it instead, once nobody else is in it." }),
            _ => NotFound(new { message = "Game instance not found" }),
        };
    }

    /// <summary>
    /// Joins a realm (Hardening 2): the access type and capacity are checked here, and nowhere else
    /// makes a member. A member's join changes nothing, so the client calls it on every ENTER.
    /// </summary>
    [HttpPost("{id:guid}/join")]
    public async Task<IActionResult> JoinGameInstance(Guid id)
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        return await _membership.JoinAsync(id, userId) switch
        {
            JoinOutcome.Joined or JoinOutcome.AlreadyMember => NoContent(),
            JoinOutcome.Full => Conflict(new { message = "This realm is full." }),
            // A realm you may not enter is answered as one that does not exist, as GET does.
            _ => NotFound(new { message = "Game instance not found" }),
        };
    }

    [HttpGet]
    public async Task<ActionResult<GameInstanceListResponse>> GetAllGameInstances()
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        // Get game instances owned by the user OR where user has player data
        var gameInstances = await _context.GameInstances
            .Where(g => g.DeletedAt == null && (g.OwnerId == userId || g.PlayerGameData.Any(p => p.UserId == userId)))
            .OrderByDescending(g => g.UpdatedAt)
            .Select(g => new GameInstanceSummary(g.Id, g.Name, g.OwnerId, g.AccessType, g.Capacity, g.CreatedAt, g.UpdatedAt,
                g.SeasonLengthDays, g.SeasonNumber, g.SeasonStartedAt.AddDays(g.SeasonLengthDays),
                g.PlayerGameData.Count(p => p.UserId != g.OwnerId) + 1))
            .ToListAsync();

        return Ok(new GameInstanceListResponse(gameInstances));
    }

    [HttpGet("browse")]
    public async Task<ActionResult<GameInstanceListResponse>> BrowseGameInstances()
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        var gameInstances = await _context.GameInstances
            .Where(g => g.DeletedAt == null && g.OwnerId != userId
                && !g.PlayerGameData.Any(p => p.UserId == userId)
                && !_context.UserBlocks.Any(b =>
                    (b.BlockerId == userId && b.BlockedUserId == g.OwnerId) ||
                    (b.BlockerId == g.OwnerId && b.BlockedUserId == userId))
                && (g.AccessType == GameInstanceAccessType.Public
                    || (g.AccessType == GameInstanceAccessType.FriendsAndInviteOnly
                        && _context.Friendships.Any(f =>
                            f.Status == FriendshipStatus.Accepted
                            && ((f.RequesterId == userId && f.AddresseeId == g.OwnerId)
                                || (f.RequesterId == g.OwnerId && f.AddresseeId == userId))))))
            .OrderByDescending(g => g.UpdatedAt)
            .Select(g => new GameInstanceSummary(g.Id, g.Name, g.OwnerId, g.AccessType, g.Capacity, g.CreatedAt, g.UpdatedAt,
                g.SeasonLengthDays, g.SeasonNumber, g.SeasonStartedAt.AddDays(g.SeasonLengthDays),
                g.PlayerGameData.Count(p => p.UserId != g.OwnerId) + 1))
            .ToListAsync();

        return Ok(new GameInstanceListResponse(gameInstances));
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<GameInstanceResponse>> GetGameInstance(Guid id)
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        var gameInstance = await _context.GameInstances
            .FirstOrDefaultAsync(g => g.Id == id && g.DeletedAt == null);

        if (gameInstance == null)
        {
            return NotFound(new { message = "Game instance not found" });
        }

        if (!await HasAccessToGameInstance(gameInstance, userId))
        {
            return NotFound(new { message = "Game instance not found" });
        }

        return Ok(new GameInstanceResponse(
            gameInstance.Id,
            gameInstance.Name,
            gameInstance.OwnerId,
            gameInstance.AccessType,
            gameInstance.Capacity,
            gameInstance.CreatedAt,
            gameInstance.UpdatedAt,
            gameInstance.SeasonLengthDays,
            gameInstance.SeasonNumber,
            gameInstance.SeasonEndsAt));
    }

    [HttpPost]
    public async Task<ActionResult<GameInstanceResponse>> CreateGameInstance([FromBody] CreateGameInstanceRequest request)
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        var gameInstance = new GameInstance
        {
            Name = request.Name,
            OwnerId = userId,
            AccessType = request.AccessType,
            Capacity = request.Capacity,
            SeasonLengthDays = request.SeasonLengthDays,
            SeasonStartedAt = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _context.GameInstances.Add(gameInstance);
        await _context.SaveChangesAsync();

        return CreatedAtAction(
            nameof(GetGameInstance),
            new { id = gameInstance.Id },
            new GameInstanceResponse(
                gameInstance.Id,
                gameInstance.Name,
                gameInstance.OwnerId,
                gameInstance.AccessType,
                gameInstance.Capacity,
                gameInstance.CreatedAt,
                gameInstance.UpdatedAt,
                gameInstance.SeasonLengthDays,
                gameInstance.SeasonNumber,
                gameInstance.SeasonEndsAt));
    }

    [HttpPut("{id:guid}")]
    public async Task<ActionResult<GameInstanceResponse>> UpdateGameInstance(Guid id, [FromBody] UpdateGameInstanceRequest request)
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        var gameInstance = await _context.GameInstances
            .FirstOrDefaultAsync(g => g.Id == id && g.DeletedAt == null);

        if (gameInstance == null)
        {
            return NotFound(new { message = "Game instance not found" });
        }

        // Only owner can update
        if (gameInstance.OwnerId != userId)
        {
            return Forbid();
        }

        gameInstance.Name = request.Name;
        gameInstance.AccessType = request.AccessType;
        gameInstance.Capacity = request.Capacity;
        gameInstance.UpdatedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync();

        return Ok(new GameInstanceResponse(
            gameInstance.Id,
            gameInstance.Name,
            gameInstance.OwnerId,
            gameInstance.AccessType,
            gameInstance.Capacity,
            gameInstance.CreatedAt,
            gameInstance.UpdatedAt,
            gameInstance.SeasonLengthDays,
            gameInstance.SeasonNumber,
            gameInstance.SeasonEndsAt));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> DeleteGameInstance(Guid id)
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        // Soft, and only while the founder is alone in it (ClickUp 33): see RealmDepartureService.
        return await _departure.DeleteAsync(id, userId) switch
        {
            RealmDeleteOutcome.Deleted => NoContent(),
            RealmDeleteOutcome.NotOwner => Forbid(),
            RealmDeleteOutcome.HasMembers => Conflict(new { message = "Other heralds have joined this realm, so it can't be deleted." }),
            _ => NotFound(new { message = "Game instance not found" }),
        };
    }

    private string? GetUserId()
    {
        return User.FindFirstValue(ClaimTypes.NameIdentifier);
    }

    private async Task<bool> HasAccessToGameInstance(GameInstance gameInstance, string userId)
    {
        // Block check: if a block exists in either direction, deny access
        var blockExists = await _context.UserBlocks.AnyAsync(b =>
            (b.BlockerId == userId && b.BlockedUserId == gameInstance.OwnerId) ||
            (b.BlockerId == gameInstance.OwnerId && b.BlockedUserId == userId));

        if (blockExists)
            return false;

        // Owner or existing player always has access
        var isOwnerOrPlayer = gameInstance.OwnerId == userId
            || await _context.PlayerGameData.AnyAsync(p => p.GameInstanceId == gameInstance.Id && p.UserId == userId);

        if (isOwnerOrPlayer)
            return true;

        // Access based on AccessType
        return gameInstance.AccessType switch
        {
            GameInstanceAccessType.Public => true,
            GameInstanceAccessType.FriendsAndInviteOnly => await _context.Friendships.AnyAsync(f =>
                f.Status == FriendshipStatus.Accepted
                && ((f.RequesterId == userId && f.AddresseeId == gameInstance.OwnerId)
                    || (f.RequesterId == gameInstance.OwnerId && f.AddresseeId == userId))),
            GameInstanceAccessType.InviteOnly => false,
            _ => false
        };
    }
}
