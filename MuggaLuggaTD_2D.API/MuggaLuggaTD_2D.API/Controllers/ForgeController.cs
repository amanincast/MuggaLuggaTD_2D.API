using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

/// <summary>A Forge action's body: the piece, the piece Ascend eats, the affinity Imbue adds, and the step and Embers of an Overtemper.</summary>
public record ForgeRequest(string? ItemId, string? SecondId, Enums.AffinityTypes? Affinity = null, string? Material = null,
    int Step = 0, int Embers = 0);

/// <summary>A bulk action's body (design 18e): the pieces.</summary>
public record ForgeManyRequest(List<string>? ItemIds);

/// <summary>The Forge (Forge spec): Temper, Ascend, Imbue, Rift-touch, Set a gem, Crack a geode, Reforge, Overtemper, Rekindle and Salvage, and the debug hooks.</summary>
[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/forge")]
[Authorize]
public class ForgeController : ControllerBase
{
    private readonly ForgeService _forge;
    private readonly RealmMembershipService _membership;
    private readonly IWebHostEnvironment _environment;

    public ForgeController(ForgeService forge, RealmMembershipService membership, IWebHostEnvironment environment)
    {
        _forge = forge;
        _membership = membership;
        _environment = environment;
    }

    [HttpPost("temper")]
    public async Task<ActionResult<ForgeResponse>> Temper(Guid gameInstanceId, [FromBody] ForgeRequest request)
    {
        var userId = await MemberAsync(gameInstanceId);
        return userId == null ? Forbid() : Answer(await _forge.TemperAsync(gameInstanceId, userId, request.ItemId));
    }

    [HttpPost("ascend")]
    public async Task<ActionResult<ForgeResponse>> Ascend(Guid gameInstanceId, [FromBody] ForgeRequest request)
    {
        var userId = await MemberAsync(gameInstanceId);
        return userId == null ? Forbid() : Answer(await _forge.AscendAsync(gameInstanceId, userId, request.ItemId, request.SecondId));
    }

    [HttpPost("imbue")]
    public async Task<ActionResult<ForgeResponse>> Imbue(Guid gameInstanceId, [FromBody] ForgeRequest request)
    {
        var userId = await MemberAsync(gameInstanceId);
        return userId == null ? Forbid() : Answer(await _forge.ImbueAsync(gameInstanceId, userId, request.ItemId, request.Affinity));
    }

    /// <summary>Rift-touches a piece (design rift-fights §7): Rift Shards for one Dark or Arcane line.</summary>
    [HttpPost("rift-touch")]
    public async Task<ActionResult<ForgeResponse>> RiftTouch(Guid gameInstanceId, [FromBody] ForgeRequest request)
    {
        var userId = await MemberAsync(gameInstanceId);
        return userId == null ? Forbid() : Answer(await _forge.RiftTouchAsync(gameInstanceId, userId, request.ItemId, request.Affinity));
    }

    /// <summary>Sets a gem (<c>material</c>) in the piece's socket (design earth-kingdom §7); a gem it held goes back to the wallet.</summary>
    [HttpPost("set-gem")]
    public async Task<ActionResult<ForgeResponse>> SetGem(Guid gameInstanceId, [FromBody] ForgeRequest request)
    {
        var userId = await MemberAsync(gameInstanceId);
        return userId == null ? Forbid() : Answer(await _forge.SetGemAsync(gameInstanceId, userId, request.ItemId, request.Material));
    }

    /// <summary>Cracks a geode (<c>material</c>, no piece): <c>gained</c> is what it held.</summary>
    [HttpPost("crack")]
    public async Task<ActionResult<ForgeResponse>> Crack(Guid gameInstanceId, [FromBody] ForgeRequest request)
    {
        var userId = await MemberAsync(gameInstanceId);
        return userId == null ? Forbid() : Answer(await _forge.CrackAsync(gameInstanceId, userId, request.Material));
    }

    [HttpPost("reforge")]
    public async Task<ActionResult<ForgeResponse>> Reforge(Guid gameInstanceId, [FromBody] ForgeRequest request)
    {
        var userId = await MemberAsync(gameInstanceId);
        return userId == null ? Forbid() : Answer(await _forge.ReforgeAsync(gameInstanceId, userId, request.ItemId));
    }

    /// <summary>Tries the next Overtemper step of a tier 10 piece: <c>step</c> names it, <c>embers</c> is how many go in.</summary>
    [HttpPost("overtemper")]
    public async Task<ActionResult<ForgeResponse>> Overtemper(Guid gameInstanceId, [FromBody] ForgeRequest request)
    {
        var userId = await MemberAsync(gameInstanceId);
        return userId == null ? Forbid() : Answer(await _forge.OvertemperAsync(gameInstanceId, userId, request.ItemId, request.Step, request.Embers));
    }

    /// <summary>One reforge past the limit, for a Phoenix Ash, once a piece.</summary>
    [HttpPost("rekindle")]
    public async Task<ActionResult<ForgeResponse>> Rekindle(Guid gameInstanceId, [FromBody] ForgeRequest request)
    {
        var userId = await MemberAsync(gameInstanceId);
        return userId == null ? Forbid() : Answer(await _forge.RekindleAsync(gameInstanceId, userId, request.ItemId));
    }

    [HttpPost("salvage")]
    public async Task<ActionResult<ForgeResponse>> Salvage(Guid gameInstanceId, [FromBody] ForgeRequest request)
    {
        var userId = await MemberAsync(gameInstanceId);
        return userId == null ? Forbid() : Answer(await _forge.SalvageAsync(gameInstanceId, userId, request.ItemId));
    }

    /// <summary>Breaks many pieces down at once (design 18e). Refused pieces come back in <c>refused</c>; the rest go.</summary>
    [HttpPost("salvage-many")]
    public async Task<ActionResult<ForgeManyResponse>> SalvageMany(Guid gameInstanceId, [FromBody] ForgeManyRequest request)
    {
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        return Ok(await _forge.SalvageManyAsync(gameInstanceId, userId, request.ItemIds));
    }

    /// <summary>Development only (Combat Debug): essences, shards, crystals of every grade and 5,000 gold.</summary>
    [HttpPost("debug/stock")]
    public async Task<IActionResult> DebugStock(Guid gameInstanceId)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        await _forge.DebugStockAsync(gameInstanceId, userId);
        return Ok(new { message = "The forge is stocked." });
    }

    /// <summary>Development only (Combat Debug): two Common tier-1 pieces of one kind, or with <c>top</c> one Legendary tier 10 piece out of reforges.</summary>
    [HttpPost("debug/pieces")]
    public async Task<IActionResult> DebugPieces(Guid gameInstanceId, [FromQuery] bool top = false)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = await MemberAsync(gameInstanceId);
        if (userId == null) return Forbid();
        return Ok(top ? await _forge.DebugTopPieceAsync(gameInstanceId, userId) : await _forge.DebugPiecesAsync(gameInstanceId, userId));
    }

    private ActionResult<ForgeResponse> Answer(ForgeOutcome outcome) => outcome.Error switch
    {
        ForgeError.None => Ok(outcome.Response),
        ForgeError.NoSuchItem => NotFound(new { message = outcome.Message }),
        ForgeError.NotEnough => BadRequest(new { message = outcome.Message }),
        _ => Conflict(new { message = outcome.Message }),
    };

    private async Task<string?> MemberAsync(Guid gameInstanceId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null || !await _membership.IsMemberAsync(gameInstanceId, userId)) return null;
        return userId;
    }
}
