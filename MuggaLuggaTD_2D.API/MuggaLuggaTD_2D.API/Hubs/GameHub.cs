using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Hubs;

[Authorize]
public class GameHub : Hub
{
    private readonly ApplicationDbContext _context;
    private readonly RealmPresence? _presence;
    private readonly ILogger<GameHub>? _logger;

    public GameHub(ApplicationDbContext context, RealmPresence? presence = null, ILogger<GameHub>? logger = null)
    {
        _context = context;
        _presence = presence;
        _logger = logger;
    }

    public async Task JoinGameInstance(Guid gameInstanceId)
    {
        var userId = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? throw new HubException("User not authenticated.");

        var gameInstance = await _context.GameInstances
            .FirstOrDefaultAsync(g => g.Id == gameInstanceId)
            ?? throw new HubException("Game instance not found.");

        if (!await HasAccessToGameInstance(gameInstance, userId))
        {
            throw new HubException("You do not have access to this game instance.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, gameInstanceId.ToString());
        // Named, so the presence report and the log read as people (who's online, Mike 2026-11-29).
        var name = await _context.Users.Where(u => u.Id == userId).Select(u => u.DisplayName).FirstOrDefaultAsync();
        _presence?.Joined(Context.ConnectionId, gameInstanceId, userId, name, gameInstance.Name);
        _logger?.LogInformation("PRESENCE join {Name} realm={Realm} ({Count} window(s))",
            name ?? userId, gameInstance.Name, _presence?.ConnectionsOf(gameInstanceId, userId) ?? 1);
    }

    /// <summary>The kind of screen the player is on, for their friends and party (<see cref="RealmPresence.At"/>). Never which region.</summary>
    public Task SetPlace(string place)
    {
        _presence?.At(Context.ConnectionId, place);
        return Task.CompletedTask;
    }

    public async Task LeaveGameInstance(Guid gameInstanceId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, gameInstanceId.ToString());
        LogLeft(_presence?.Left(Context.ConnectionId), "left");
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        LogLeft(_presence?.Left(Context.ConnectionId), exception == null ? "disconnected" : "dropped");
        return base.OnDisconnectedAsync(exception);
    }

    private void LogLeft(RealmPresence.Connection? who, string how)
    {
        if (who == null || _logger == null) return;
        var stayed = DateTime.UtcNow - who.Since;
        _logger.LogInformation("PRESENCE {How} {Name} realm={Realm} after {Minutes}m",
            how, who.Name ?? who.UserId, who.RealmName, (int)stayed.TotalMinutes);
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
