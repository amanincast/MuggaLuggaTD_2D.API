using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

/// <summary>
/// The Tavern: the six recruits a player may take on, and taking one on.
///
/// <para>Design doc 05 §4. The board is rolled and held by the server, restocked by clearing a
/// dungeon, and paid for out of the material wallet. The client draws cards and names a slot; it
/// never sends a recruit, and the character id it ends up with is the one chosen here.</para>
/// </summary>
[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/tavern")]
[Authorize]
public class TavernController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly TavernService _tavern;
    private readonly MaterialWalletService _wallet;
    private readonly GoldService _gold;

    public TavernController(
        ApplicationDbContext context, TavernService tavern, MaterialWalletService wallet,
        GoldService gold)
    {
        _context = context;
        _tavern = tavern;
        _wallet = wallet;
        _gold = gold;
    }

    [HttpGet]
    public async Task<ActionResult<TavernBoardResponse>> Read(Guid gameInstanceId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        if (!await HasAccessToGameInstance(gameInstanceId, userId)) return Forbid();

        return Ok(await BoardResponseAsync(gameInstanceId, userId));
    }

    [HttpPost("hire")]
    public async Task<ActionResult<TavernHireResponse>> Hire(
        Guid gameInstanceId, [FromBody] TavernHireRequest request)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        if (!await HasAccessToGameInstance(gameInstanceId, userId)) return Forbid();

        if (request.SharedContractVersion != SharedContract.Version)
        {
            return Conflict(new
            {
                error = "Shared contract version mismatch.",
                expected = SharedContract.Version,
                received = request.SharedContractVersion
            });
        }

        var (outcome, hired) = await _tavern.HireAsync(gameInstanceId, userId, request.Slot);

        if (!outcome.Succeeded || hired == null)
        {
            return outcome.Error switch
            {
                TavernError.NoSuchSlot => NotFound(new { error = outcome.Message }),
                TavernError.AlreadyHired => Conflict(new { error = outcome.Message }),
                TavernError.RosterFull => Conflict(new { error = outcome.Message }),
                TavernError.CannotAfford => Conflict(new { error = outcome.Message }),
                _ => BadRequest(new { error = outcome.Message })
            };
        }

        var materials = await _wallet.ReadAsync(gameInstanceId, userId);

        return Ok(new TavernHireResponse(
            ToDto(hired),
            await BoardResponseAsync(gameInstanceId, userId),
            materials.Select(m => new MaterialBalance(m.MaterialName, m.Quantity)).ToList()));
    }

    /// <summary>
    /// A new player's starting heroes, rolled here (one Common of each class), and one Common piece of gear. The client builds its first
    /// roster from these and saves it; asked again before that save, the same heroes come back.
    /// </summary>
    [HttpPost("starters")]
    public async Task<ActionResult<TavernStartersResponse>> Starters(Guid gameInstanceId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        // A newcomer has joined (Hardening 2) but not yet saved, so membership can be asked.
        if (!await _context.GameInstances.AnyAsync(g => g.Id == gameInstanceId)) return NotFound();
        if (!await HasAccessToGameInstance(gameInstanceId, userId)) return Forbid();

        var (outcome, starters, gear) = await _tavern.ClaimStartersAsync(gameInstanceId, userId);
        return outcome.Error switch
        {
            TavernError.None => Ok(new TavernStartersResponse(starters.Select(ToDto).ToList(), gear)),
            TavernError.AlreadyStarted => Conflict(new { error = outcome.Message }),
            _ => BadRequest(new { error = outcome.Message }),
        };
    }

    /// <summary>
    /// Offers a crystal against the next restock. The crystal is spent now; the board it buys arrives
    /// with the next dungeon cleared, because a dungeon is still the only refresh.
    /// </summary>
    [HttpPost("lure")]
    public async Task<ActionResult<TavernBoardResponse>> Lure(
        Guid gameInstanceId, [FromBody] TavernLureRequest request)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        if (!await HasAccessToGameInstance(gameInstanceId, userId)) return Forbid();

        if (request.SharedContractVersion != SharedContract.Version)
        {
            return Conflict(new
            {
                error = "Shared contract version mismatch.",
                expected = SharedContract.Version,
                received = request.SharedContractVersion
            });
        }

        var (outcome, _) = await _tavern.PlaceLureAsync(
            gameInstanceId, userId, request.Affinity, request.Strength);

        if (!outcome.Succeeded)
        {
            return outcome.Error switch
            {
                TavernError.LureAlreadyStanding => Conflict(new { error = outcome.Message }),
                TavernError.CannotAfford => Conflict(new { error = outcome.Message }),
                _ => BadRequest(new { error = outcome.Message })
            };
        }

        return Ok(await BoardResponseAsync(gameInstanceId, userId));
    }

    /// <summary>
    /// Buys a fresh room. The only thing that removes a recruit the player did not hire, so it is
    /// always their decision that a face on the board is no longer worth waiting for.
    /// </summary>
    [HttpPost("refresh")]
    public async Task<ActionResult<TavernBoardResponse>> Refresh(
        Guid gameInstanceId, [FromBody] TavernRefreshRequest request)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        if (!await HasAccessToGameInstance(gameInstanceId, userId)) return Forbid();

        if (request.SharedContractVersion != SharedContract.Version)
        {
            return Conflict(new
            {
                error = "Shared contract version mismatch.",
                expected = SharedContract.Version,
                received = request.SharedContractVersion
            });
        }

        var outcome = await _tavern.RefreshAsync(gameInstanceId, userId);

        if (!outcome.Succeeded)
        {
            return outcome.Error switch
            {
                TavernError.CannotAfford => Conflict(new { error = outcome.Message }),
                _ => BadRequest(new { error = outcome.Message })
            };
        }

        return Ok(await BoardResponseAsync(gameInstanceId, userId));
    }

    /// <summary>
    /// Buys one permanent roster slot for gold.
    ///
    /// <para>It lives at the Tavern because that is where the cap is felt — it is the wall a hire runs
    /// into — even though the roster itself belongs to the Guild Hall.</para>
    /// </summary>
    [HttpPost("slot")]
    public async Task<ActionResult<TavernBoardResponse>> BuySlot(
        Guid gameInstanceId, [FromBody] TavernSlotRequest request)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        if (!await HasAccessToGameInstance(gameInstanceId, userId)) return Forbid();

        if (request.SharedContractVersion != SharedContract.Version)
        {
            return Conflict(new
            {
                error = "Shared contract version mismatch.",
                expected = SharedContract.Version,
                received = request.SharedContractVersion
            });
        }

        var (outcome, _) = await _tavern.BuyRosterSlotAsync(gameInstanceId, userId);

        if (!outcome.Succeeded)
        {
            return outcome.Error switch
            {
                TavernError.CannotAfford => Conflict(new { error = outcome.Message }),
                _ => BadRequest(new { error = outcome.Message })
            };
        }

        return Ok(await BoardResponseAsync(gameInstanceId, userId));
    }

    private async Task<TavernBoardResponse> BoardResponseAsync(Guid gameInstanceId, string userId)
    {
        var board = await _tavern.ReadBoardAsync(gameInstanceId, userId);
        var lures = await _tavern.ReadLuresAsync(gameInstanceId, userId);

        return new TavernBoardResponse(
            board.Select(ToCard).ToList(),
            board.Count > 0 ? board[0].RolledAt : DateTime.UtcNow,
            ToRosterState(await _tavern.RosterStandingAsync(gameInstanceId, userId)),
            lures.Select(ToLureState).ToList(),
            await _tavern.RefreshCostAsync(gameInstanceId, userId),
            await _gold.BalanceAsync(gameInstanceId, userId));
    }

    private static TavernRosterState ToRosterState(TavernService.RosterStanding standing)
        => new(
            standing.Used,
            standing.Cap,
            standing.RegionsHeld,
            standing.FromTerritory,
            standing.Purchased,
            RosterCapRules.MaximumPurchasedSlots,
            standing.NextSlotCostGold,
            standing.CanBuyAnother,
            standing.FromBarracks);

    private static TavernLureState ToLureState(Models.TavernLure lure)
        => new(
            lure.Affinity,
            lure.PendingStrength,
            lure.MissedRestocks,
            // What the NEXT lured board would aim for. When an offer is standing that is its own
            // target; when none is, it is what a Minor crystal would buy today, pity included -
            // which is the number that tells a player whether their drought is worth anything.
            TavernRules.EffectiveLureTarget(
                lure.PendingStrength == TavernRules.LureStrength.None
                    ? TavernRules.LureStrength.Minor
                    : lure.PendingStrength,
                lure.MissedRestocks));

    private static TavernRecruitCard ToCard(TavernRecruit recruit)
        => new(
            recruit.Slot,
            recruit.Name,
            recruit.Sheet,
            recruit.CharacterClass,
            recruit.SignatureId,
            recruit.Affinity,
            recruit.Rarity,
            TavernRules.HireCost(recruit.Rarity)
                .Select(c => new MaterialBalance(c.MaterialName, c.Quantity)).ToList(),
            recruit.HiredAt != null);

    private static HiredCharacterDto ToDto(HiredCharacter hired)
        => new(
            hired.CharacterId,
            hired.Name,
            hired.Sheet,
            hired.CharacterClass,
            hired.SignatureId,
            hired.Affinity,
            hired.Rarity,
            hired.HiredAt);

    private async Task<bool> HasAccessToGameInstance(Guid gameInstanceId, string userId)
        => await _context.GameInstances.AnyAsync(g => g.Id == gameInstanceId &&
            (g.OwnerId == userId || g.PlayerGameData.Any(p => p.UserId == userId)));
}
