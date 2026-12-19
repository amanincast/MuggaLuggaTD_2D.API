using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

/// <summary>Sieges between players in a bases realm (bases B10a). Today's sieges are <see cref="SiegeController"/>'s.</summary>
[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/base-sieges")]
[Authorize]
public class BaseSiegeController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly BaseSiegeService _sieges;
    private readonly SeasonScoreService _seasons;
    private readonly IWebHostEnvironment _environment;
    private readonly BaseSiegeEndings _endings;

    public BaseSiegeController(ApplicationDbContext context, BaseSiegeService sieges, SeasonScoreService seasons, IWebHostEnvironment environment, BaseSiegeEndings endings)
    {
        _endings = endings;
        _environment = environment;
        _context = context;
        _sieges = sieges;
        _seasons = seasons;
    }

    /// <summary>The sieges being fought, and the land that has held and is left alone for now.</summary>
    [HttpGet]
    public async Task<IActionResult> List(Guid gameInstanceId) =>
        await RefusedAsync(gameInstanceId) ?? Ok(await _sieges.ListAsync(gameInstanceId));

    /// <summary>What besieging this land with this company would cost and take, or why it can't be done.</summary>
    [HttpGet("quote")]
    public async Task<IActionResult> Quote(Guid gameInstanceId, [FromQuery] string regionId, [FromQuery] Guid companyId) =>
        await RefusedAsync(gameInstanceId) ?? Answer(await _sieges.QuoteAsync(gameInstanceId, Me, regionId, companyId));

    /// <summary>Pays for the siege and opens its one fight.</summary>
    [HttpPost("begin")]
    public async Task<IActionResult> Begin(Guid gameInstanceId, [FromBody] BaseSiegeBeginRequest request)
    {
        if (await RefusedAsync(gameInstanceId) is { } refused) return refused;
        await _seasons.RefuseAfterTheBellAsync(gameInstanceId);
        return Answer(await _sieges.BeginAsync(gameInstanceId, Me, request));
    }

    /// <summary>Says how the fight went; giving up is not having won.</summary>
    [HttpPost("{siegeId:guid}/claim")]
    [RequestSizeLimit(64 * 1024)]   // a thousand pieces and as many blows
    public async Task<IActionResult> Claim(Guid gameInstanceId, Guid siegeId, [FromBody] BaseSiegeClaimRequest request) =>
        await RefusedAsync(gameInstanceId) ?? Answer(await _sieges.ClaimAsync(gameInstanceId, Me, siegeId, request));

    /// <summary>How a siege went, for the two who were in it.</summary>
    [HttpGet("{siegeId:guid}/report")]
    public async Task<IActionResult> Report(Guid gameInstanceId, Guid siegeId)
    {
        if (await RefusedAsync(gameInstanceId) is { } refused) return refused;
        return await _endings.ReportAsync(gameInstanceId, Me, siegeId) is { } report ? Ok(report) : NotFound(new { message = "The record of that siege is gone." });
    }

    /// <summary>Development only (Combat Debug): the caller's heroes may besiege again at once, and no land of this realm is shielded.</summary>
    [HttpPost("debug/rested")]
    public async Task<IActionResult> DebugRested(Guid gameInstanceId)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        if (await RefusedAsync(gameInstanceId) is { } refused) return refused;
        return Ok(new { message = await _sieges.RestedAsync(gameInstanceId, Me) });
    }

    private string Me => User.FindFirstValue(ClaimTypes.NameIdentifier)!;

    private IActionResult Answer<T>(SiegeAnswer<T> answer) where T : class =>
        answer.Ok ? Ok(answer.Value) : StatusCode(answer.Status, new { message = answer.Message });

    /// <summary>Why this caller has no business in the realm, or null for one of its players.</summary>
    private async Task<IActionResult?> RefusedAsync(Guid gameInstanceId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        return await _context.PlayerGameData.AnyAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId && p.GameInstance.DeletedAt == null)
            ? null : Forbid();
    }
}
