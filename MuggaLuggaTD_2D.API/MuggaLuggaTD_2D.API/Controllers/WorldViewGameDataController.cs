using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/worldview")]
[Authorize]
public class WorldViewGameDataController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly IHubContext<GameHub> _hubContext;
    private readonly WorldProvisioningService _provisioning;
    private readonly SeasonScoreService _seasons;
    private readonly FortifyService? _fortify;
    private readonly IWebHostEnvironment _environment;
    private readonly ISessionLog _sessionLog;

    public WorldViewGameDataController(
        ApplicationDbContext context,
        IHubContext<GameHub> hubContext,
        WorldProvisioningService provisioning,
        SeasonScoreService seasons,
        IWebHostEnvironment environment,
        ISessionLog sessionLog,
        FortifyService? fortify = null)
    {
        _fortify = fortify;
        _environment = environment;
        _sessionLog = sessionLog;
        _context = context;
        _hubContext = hubContext;
        _provisioning = provisioning;
        _seasons = seasons;
    }

    [HttpGet]
    public async Task<ActionResult<WorldViewGameDataResponse>> GetWorldViewGameData(Guid gameInstanceId)
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        if (!await HasAccessToGameInstance(gameInstanceId, userId))
        {
            return Forbid();
        }

        // Without a scheduler, arriving traffic is what notices that a season's time is up. Opening
        // the map is the busiest such path, so it is the one that most often closes a finished
        // season and starts the next - which regenerates the world read just below.
        await _seasons.EnsureSeasonCurrentAsync(gameInstanceId);

        // The server owns the world's existence now: it generates one on first request, regenerates
        // anything written before the region map, and seats a player who joined after generation.
        // The client renders what it is handed rather than building a map the server cannot verify.
        var worldData = await _provisioning.EnsureWorldAsync(gameInstanceId);
        await _provisioning.EnsureSeatAsync(gameInstanceId, userId, User?.Identity?.Name);

        // Works that are due finish before the map is handed out, so nobody sees finished walls
        // still under scaffolding.
        if (_fortify != null) await _fortify.CompleteDueAsync(gameInstanceId);

        // Settling here is what gives a player a scoreboard row from the moment they are seated,
        // rather than from whenever they first do something that scores. A capital held from day one
        // has to earn from day one.
        await _seasons.SettleAllAsync(gameInstanceId);

        // Re-read: seating a late joiner rewrites the map, and settling may have waited for somebody's change to it. Untracked,
        // or it would be the map this request first saw.
        worldData = await _context.WorldViewGameData.AsNoTracking()
            .FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);

        if (worldData == null)
        {
            return NotFound(new { message = "World view data not found" });
        }

        var gameData = JsonSerializer.Deserialize<object>(worldData.GameData) ?? new { };
        return Ok(new WorldViewGameDataResponse(
            worldData.Id,
            worldData.GameInstanceId,
            gameData,
            worldData.CreatedAt,
            worldData.UpdatedAt));
    }

    [HttpPost]
    public async Task<ActionResult<WorldViewGameDataResponse>> SaveWorldViewGameData(
        Guid gameInstanceId,
        [FromBody] SaveWorldViewGameDataRequest request)
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        // Hardening 1: the server owns the world, and a client world write once made it regenerate
        // the whole realm. No client calls this any more; outside Development it does not exist, so
        // a member with a token cannot overwrite everyone's territory from outside the game.
        if (!_environment.IsDevelopment())
        {
            _sessionLog.Log("WORLD-WRITE-DENY", $"user={userId} instance={gameInstanceId}");
            return NotFound();
        }

        var gameInstance = await _context.GameInstances
            .FirstOrDefaultAsync(g => g.Id == gameInstanceId);

        if (gameInstance == null)
        {
            return NotFound(new { message = "Game instance not found" });
        }

        // Any member of the instance may write the shared world, not just its owner. Restricting
        // this to the owner silently dropped every non-owner's conquest: their capture applied
        // locally, 403'd here, and was overwritten on the next sync from someone else.
        //
        // This is still a last-writer-wins blob write. Outcomes that must not be forgeable are not
        // resolved here at all — PvP goes through PvPController, which decides the result itself.
        if (!await HasAccessToGameInstance(gameInstanceId, userId))
        {
            return Forbid();
        }

        var gameDataJson = JsonSerializer.Serialize(request.GameData);
        var existingData = await RealmLock.RunAsync(_context, gameInstanceId, async _ =>
        {
            var row = await _context.WorldViewGameData.FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
            if (row == null) return null;
            row.GameData = gameDataJson;
            row.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            return row;
        });

        if (existingData != null)
        {
            await _hubContext.Clients.Group(gameInstanceId.ToString())
                .SendAsync("WorldViewGameDataUpdated", new WorldViewGameDataUpdated(
                    gameInstanceId, request.GameData, existingData.UpdatedAt));

            return Ok(new WorldViewGameDataResponse(
                existingData.Id,
                existingData.GameInstanceId,
                request.GameData,
                existingData.CreatedAt,
                existingData.UpdatedAt));
        }

        var worldData = new WorldViewGameData
        {
            GameInstanceId = gameInstanceId,
            GameData = gameDataJson,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _context.WorldViewGameData.Add(worldData);
        await _context.SaveChangesAsync();

        await _hubContext.Clients.Group(gameInstanceId.ToString())
            .SendAsync("WorldViewGameDataUpdated", new WorldViewGameDataUpdated(
                gameInstanceId, request.GameData, worldData.UpdatedAt));

        return CreatedAtAction(
            nameof(GetWorldViewGameData),
            new { gameInstanceId },
            new WorldViewGameDataResponse(
                worldData.Id,
                worldData.GameInstanceId,
                request.GameData,
                worldData.CreatedAt,
                worldData.UpdatedAt));
    }

    private string? GetUserId()
    {
        return User.FindFirstValue(ClaimTypes.NameIdentifier);
    }

    private async Task<bool> HasAccessToGameInstance(Guid gameInstanceId, string userId)
    {
        return await _context.GameInstances
            .AnyAsync(g => g.Id == gameInstanceId &&
                (g.OwnerId == userId || g.PlayerGameData.Any(p => p.UserId == userId)));
    }
}
