using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

/// <summary>
/// Trouble (bases B3c) for the Editor's tests only: it reads off the map like everything else, so this controller exists in
/// Development alone. Force a region's trouble to come now, its march to be over, or its unrest to fill.
/// </summary>
[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/regions/{regionId}/trouble")]
[Authorize]
public class TroubleController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly RegionTendingService _tending;
    private readonly IWebHostEnvironment _environment;

    public TroubleController(ApplicationDbContext context, RegionTendingService tending, IWebHostEnvironment environment)
    {
        _context = context;
        _tending = tending;
        _environment = environment;
    }

    /// <summary><paramref name="what"/>: <c>arrive</c>, <c>settle</c> or <c>fill</c>.</summary>
    [HttpPost("debug/{what}")]
    public async Task<IActionResult> Debug(Guid gameInstanceId, string regionId, string what)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        var said = await RealmLock.RunAsync(_context, gameInstanceId, async realm =>
        {
            var world = await realm.LoadMapAsync();
            if (world == null) return "No map.";
            var answer = await _tending.ForceAsync(gameInstanceId, userId, world, regionId, what, DateTime.UtcNow);
            await realm.SaveMapAsync(_tending.Hub);
            return answer;
        });
        return Ok(new { message = said });
    }
}
