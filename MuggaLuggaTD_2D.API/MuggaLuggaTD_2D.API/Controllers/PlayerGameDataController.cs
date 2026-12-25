using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/playerdata")]
[Authorize]
public class PlayerGameDataController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly PlayerSaveValidator _saveValidator;
    private readonly ISessionLog _sessionLog;

    private readonly TavernService _tavern;
    private readonly ItemLedgerService _itemLedger;
    private readonly IGameContentProvider? _content;
    private readonly LetterService? _letters;
    private readonly SeasonSettings _seasonSettings;
    private readonly Microsoft.AspNetCore.SignalR.IHubContext<Hubs.GameHub>? _hub;

    public PlayerGameDataController(
        ApplicationDbContext context, PlayerSaveValidator saveValidator, TavernService tavern, ISessionLog sessionLog,
        ItemLedgerService itemLedger, IGameContentProvider? content = null, LetterService? letters = null,
        SeasonSettings? seasonSettings = null, Microsoft.AspNetCore.SignalR.IHubContext<Hubs.GameHub>? hub = null)
    {
        _hub = hub;
        _seasonSettings = seasonSettings ?? new SeasonSettings();
        _content = content;
        _letters = letters;
        _itemLedger = itemLedger;
        _context = context;
        _saveValidator = saveValidator;
        _tavern = tavern;
        _sessionLog = sessionLog;
    }

    [HttpGet]
    public async Task<ActionResult<PlayerGameDataListResponse>> GetAllPlayerData(Guid gameInstanceId)
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        // Only owner can see all player data
        var gameInstance = await _context.GameInstances
            .FirstOrDefaultAsync(g => g.Id == gameInstanceId);

        if (gameInstance == null)
        {
            return NotFound(new { message = "Game instance not found" });
        }

        if (gameInstance.OwnerId != userId)
        {
            return Forbid();
        }

        var playerData = await _context.PlayerGameData
            .Where(p => p.GameInstanceId == gameInstanceId)
            .OrderByDescending(p => p.UpdatedAt)
            .Select(p => new PlayerGameDataSummary(p.Id, p.GameInstanceId, p.UserId, p.CreatedAt, p.UpdatedAt))
            .ToListAsync();

        return Ok(new PlayerGameDataListResponse(playerData));
    }

    [HttpGet("me")]
    public async Task<ActionResult<PlayerGameDataResponse>> GetMyPlayerData(Guid gameInstanceId)
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        var gameInstance = await _context.GameInstances
            .FirstOrDefaultAsync(g => g.Id == gameInstanceId);

        if (gameInstance == null)
        {
            return NotFound(new { message = "Game instance not found" });
        }

        var playerData = await _context.PlayerGameData
            .FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);

        // A member who has joined but not yet saved has no save: answering 404 is what starts them.
        if (playerData == null || playerData.GameData == RealmMembershipService.NoSaveYet)
        {
            // The season with it: a new player's first save names it too. Nobody else is told anything of the realm.
            bool belongs = playerData != null || gameInstance.OwnerId == userId;
            return NotFound(new { message = "Player data not found", season = belongs ? gameInstance.SeasonNumber : (int?)null,
                levelCap = belongs ? CharacterProgression.CapFor(gameInstance.LevelLifts) : (long?)null });
        }

        var gameData = JsonSerializer.Deserialize<object>(playerData.GameData) ?? new { };
        return Ok(new PlayerGameDataResponse(
            playerData.Id,
            playerData.GameInstanceId,
            playerData.UserId,
            gameData,
            playerData.CreatedAt,
            playerData.UpdatedAt,
            gameInstance.SeasonNumber,
            CharacterProgression.CapFor(gameInstance.LevelLifts)));
    }

    [HttpPost("me")]
    public async Task<ActionResult<PlayerGameDataResponse>> SaveMyPlayerData(
        Guid gameInstanceId,
        [FromBody] SavePlayerGameDataRequest request)
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        var gameInstance = await _context.GameInstances
            .FirstOrDefaultAsync(g => g.Id == gameInstanceId);

        if (gameInstance == null)
        {
            return NotFound(new { message = "Game instance not found" });
        }

        var existingData = await _context.PlayerGameData
            .FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);

        // A save no longer makes a member (Hardening 2): POST gameinstance/{id}/join does, after
        // checking the realm's access type and capacity. Only the owner may save without having joined.
        if (existingData == null && gameInstance.OwnerId != userId)
        {
            _sessionLog.Log("SAVE-DENY", $"user={userId} instance={gameInstanceId} not a member");
            return Forbid();
        }

        // The season closed between this request's check at the door (SeasonBellFilter) and the read above: what it
        // carries was played before the bell.
        if (existingData != null && SeasonBellFilter.Named(Request) is int named && named < existingData.Season)
            return SeasonBellFilter.Turned(existingData.Season);

        // A save that names no season is an old game's, and it may hold last season's heroes. Read after the row above: a
        // close in between has then either set the mark already, or turned the row under this save.
        if (existingData != null && SeasonBellFilter.Named(Request) == null
            && await _context.GameInstances.AnyAsync(g => g.Id == gameInstanceId && g.FullResetSeason > 0))
            return SeasonBellFilter.Turned(null);

        // Merge rather than replace: the roster save and fog discovery each send only their own
        // fields, and replacing the blob let either one erase the other (see PlayerDataMerger).
        JsonNode? saveNode;
        try
        {
            saveNode = PlayerDataMerger.Merge(existingData?.GameData, JsonSerializer.SerializeToNode(request.GameData));
            // First, so that every check below sees what the server will read later.
            SaveShape.Tidy(saveNode);
        }
        catch (Exception ex) when (SaveShape.IsUnreadable(ex))
        {
            _sessionLog.Log("SAVE-UNREADABLE", $"user={userId} instance={gameInstanceId} {ex.GetType().Name}");
            return BadRequest(new { message = "The save could not be read." });
        }

        // A save carries no ability upgrades: a run's picks end with the run. Any it holds is an old
        // build or a forgery, and upgrades raise the PvP power priced from this roster, so they go.
        // It runs on the merged document, so it always sees the full roster.
        var validation = _saveValidator.StripRunPicks(saveNode);
        if (validation.Rejected > 0)
        {
            _sessionLog.Log("SAVE-REJECT",
                $"user={userId} accepted={validation.Accepted} rejected={validation.Rejected} " +
                $"[{string.Join(", ", validation.RejectedDetails)}]");
        }
        else if (_sessionLog.Enabled)
        {
            _sessionLog.Log("SAVE", $"user={userId} upgrades ok={validation.Accepted}");
        }

        // Materials are server-owned (they buy characters at the Tavern), so a save cannot carry them.
        // Old clients still write them; dropping them costs those clients nothing, because the wallet
        // is what the game reads.
        var materials = _saveValidator.StripMaterials(saveNode);
        if (materials.Changed)
        {
            _sessionLog.Log("SAVE-MATERIALS",
                $"user={userId} dropped={materials.Removed} stack(s) quantity={materials.TotalQuantity}");
        }

        // Equipment is held to the ledger: an item is what the server granted, or it is not kept.
        var items = await _itemLedger.ReconcileSaveAsync(gameInstanceId, userId, saveNode);
        if (items.Changed)
        {
            _sessionLog.Log("SAVE-ITEMS",
                $"user={userId} kept={items.Kept} corrected={items.Corrected} dropped={items.Dropped} " +
                $"[{string.Join(", ", items.Details.Take(20))}]");
        }

        int raised = HeroLevels.KeepLevels(saveNode, existingData?.GameData, _content?.HeroTemplates);
        if (raised > 0) _sessionLog.Log("SAVE-LEVEL-LOWER", $"user={userId} heroes={raised} put back to their stored level");

        // Level is worth power, and the realm has a cap to hold it to.
        long cap = CharacterProgression.CapFor(gameInstance.LevelLifts);
        var levels = _saveValidator.ClampLevels(saveNode, cap);
        if (levels.Changed)
        {
            _sessionLog.Log("SAVE-LEVEL",
                $"user={userId} clamped={levels.Clamped} highest={levels.HighestSeen} " +
                $"max={cap}");
        }

        // The identity roll drives the kit and PvP power is computed from it, so a roll the server
        // did not hand out is a character the player awarded themselves. Every roster is written back
        // to what the hire records say - design doc 05 §5.2.
        var roster = _saveValidator.ReconcileRoster(
            saveNode, await _tavern.ReadHiredAsync(gameInstanceId, userId));

        if (roster.Changed)
        {
            _sessionLog.Log("SAVE-ROSTER",
                $"user={userId} corrected={roster.Corrected} stripped={roster.Stripped} " +
                $"[{string.Join(", ", roster.Details)}]");
        }

        // After a full reset, no hero may hold more experience than the server has paid its player since. After the roster is
        // put right, as a hero's health is worked out from its sheet.
        var lowered = new List<LoweredHero>();
        if (_seasonSettings.CheckLevels != LevelCheck.Off && await EarnedAsync(gameInstance, userId) is { } earned)
        {
            bool enforce = _seasonSettings.CheckLevels == LevelCheck.Enforce;
            lowered = HeroLevels.HoldTo(saveNode, earned.Held, cap, _content?.HeroTemplates, enforce);
            if (lowered.Count > 0)
                // Everything needed to put a hero back by hand, should the count ever be wrong.
                _sessionLog.Log("SAVE-LEVEL-UNPAID",
                    $"user={userId} instance={gameInstanceId} earned={earned.Paid} held={earned.Held} cap={cap} heroes={lowered.Count} {(enforce ? "lowered" : "left alone")} " +
                    $"[{string.Join(", ", lowered.Take(60).Select(h => $"{(h.Id.Length > 40 ? h.Id[..40] : h.Id)}: lv {h.Level} +{h.Experience} -> lv {h.ToLevel} +{h.ToExperience}"))}]");
            if (!enforce) lowered.Clear();
        }

        // Talents are the Trainer's to write (TalentService): each character keeps what the stored
        // save held, whatever this one claims. They are worth power, like the roll above.
        int talents = TalentService.ReconcileTalents(saveNode, existingData?.GameData);
        if (talents > 0)
            _sessionLog.Log("SAVE-TALENTS", $"user={userId} corrected={talents}");

        HeroLevels.DropUnpaidTalents(saveNode, lowered, _content?.Signatures);

        // The redesigned trees (design 19): talents an old tree gave are unlearnt and their points handed
        // back, with one letter a realm saying so.
        var talentsReset = TalentService.ResetIllegal(saveNode, _content?.Signatures);
        if (talentsReset.Count > 0)
        {
            _sessionLog.Log("SAVE-TALENTS-RESET", $"user={userId} heroes={talentsReset.Count} points={talentsReset.Sum(r => r.Points)}");
            await TalentService.SendResetLetterAsync(_letters, gameInstanceId, userId, talentsReset);
        }

        // Heroes that follow a build direction (ClickUp 12) spend the points a new level brought, the direction's way.
        // The response carries the roster back, so the client takes the ranks from it.
        var followed = TalentService.FollowDirections(saveNode, _content?.Signatures);
        if (followed.Count > 0)
        {
            _sessionLog.Log("SAVE-TALENTS-DIRECTION",
                $"user={userId} [{string.Join("; ", followed.Select(f => $"{f.Name}: {string.Join(",", f.Learnt)}"))}]");
        }

        var gameDataJson = saveNode?.ToJsonString() ?? JsonSerializer.Serialize(request.GameData);

        if (existingData != null)
        {
            existingData.GameData = gameDataJson;
            existingData.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            return Ok(new PlayerGameDataResponse(
                existingData.Id,
                existingData.GameInstanceId,
                existingData.UserId,
                (object?)saveNode ?? request.GameData,
                existingData.CreatedAt,
                existingData.UpdatedAt,
                gameInstance.SeasonNumber,
                cap));
        }

        var playerData = new PlayerGameData
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            GameData = gameDataJson,
            Season = gameInstance.SeasonNumber,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _context.PlayerGameData.Add(playerData);
        await _context.SaveChangesAsync();

        return CreatedAtAction(
            nameof(GetMyPlayerData),
            new { gameInstanceId },
            new PlayerGameDataResponse(
                playerData.Id,
                playerData.GameInstanceId,
                playerData.UserId,
                (object?)saveNode ?? request.GameData,
                playerData.CreatedAt,
                playerData.UpdatedAt,
                gameInstance.SeasonNumber,
                cap));
    }

    /// <summary>
    /// The hero experience this player has been paid since the realm's last full reset, and the most of it one hero can hold
    /// under the caps it was paid under; null in a realm that counts none (<see cref="RealmLevels.CountsAsync"/>). A player with no purse yet has been paid nothing.
    /// </summary>
    private async Task<(long Paid, long Held)?> EarnedAsync(GameInstance realm, string userId)
    {
        // Before the purse: a realm's first lift makes the purses and the count together, and a save doesn't wait for it. Asked after,
        // a purse missed a moment ago would read as nothing paid, and every hero would go to level 1.
        bool counts = await RealmLevels.CountsAsync(_context, realm.Id);
        var purse = await _context.PlayerGold.AsNoTracking()
            .FirstOrDefaultAsync(g => g.GameInstanceId == realm.Id && g.UserId == userId);
        if (purse != null)
            return purse.ExperienceEarned is { } paid ? (paid, CharacterProgression.MostHeld(paid, purse.EarnedAtLifts(realm.LevelLifts))) : null;
        return counts ? (0, 0) : null;
    }

    [HttpDelete("me")]
    public async Task<IActionResult> DeleteMyPlayerData(Guid gameInstanceId)
    {
        var userId = GetUserId();
        if (userId == null) return Unauthorized();

        // Asked first without the realm's turn: whoever has nothing here must not make a realm wait.
        if (!await _context.PlayerGameData.AsNoTracking().AnyAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId))
            return NotFound(new { message = "Player data not found" });

        // In the realm's turn, as their party goes on without them (SocialPartyService).
        var party = await RealmLock.QueueAsync(_context, gameInstanceId, async () =>
        {
            var playerData = await _context.PlayerGameData
                .FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
            if (playerData == null) return null;
            var told = await SocialPartyService.DepartAsync(_context, gameInstanceId, userId);
            _context.PlayerGameData.Remove(playerData);
            await _context.SaveChangesAsync();
            return told;
        });
        if (party == null) return NotFound(new { message = "Player data not found" });
        if (_hub != null)
            foreach (var member in party) await SocialPartyService.PushAsync(_hub, null, member, SocialPartyService.Changed, gameInstanceId);

        return NoContent();
    }

    private string? GetUserId()
    {
        return User.FindFirstValue(ClaimTypes.NameIdentifier);
    }
}
