using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

/// <summary>
/// Reclaiming's debug hooks (Development only; Combat Debug → Reclaiming). The fights themselves go through pve
/// begin/claim with a <c>horde:{siteId}</c> id; the horde lives in the world blob and arrives with it.
/// </summary>
[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/horde")]
[Authorize]
public class HordeController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly IHubContext<GameHub> _hub;
    private readonly RealmMembershipService _membership;
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<HordeController> _logger;
    private readonly SeasonScoreService _seasons;

    public HordeController(ApplicationDbContext context, IHubContext<GameHub> hub, RealmMembershipService membership,
        IWebHostEnvironment environment, ILogger<HordeController> logger, SeasonScoreService seasons)
    {
        _seasons = seasons;
        _context = context;
        _hub = hub;
        _membership = membership;
        _environment = environment;
        _logger = logger;
    }

    /// <summary>
    /// Changes my capital's horde: <c>overrun</c> (a fresh one, at my level), <c>lair</c> (every site freed but the
    /// lair), <c>guard</c> (the same, but the warlord's guard still stands), <c>lost</c> (one more lair try, as a lost
    /// fight leaves; the third eases the warlord), or <c>clear</c> (no horde, as a seat made before Reclaiming).
    /// </summary>
    [HttpPost("debug/{what}")]
    public async Task<IActionResult> Debug(Guid gameInstanceId, string what)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null || !await _membership.IsMemberAsync(gameInstanceId, userId)) return Forbid();
        return await RealmLock.RunAsync(_context, gameInstanceId, realm => DebugCoreAsync(realm, gameInstanceId, userId, what));
    }

    private async Task<IActionResult> DebugCoreAsync(RealmLock realm, Guid gameInstanceId, string userId, string what)
    {
        var world = await realm.LoadMapAsync();
        if (world == null) return NotFound(new { message = "This realm has no world yet." });
        var regions = WorldRegionBlob.GetRegions(world);
        var node = regions?.FirstOrDefault(r => r?["OwnerUserId"]?.GetValue<string>() == userId && r?["IsCapital"]?.GetValue<bool>() == true);
        if (node == null) return BadRequest(new { message = "You have no seat in this realm." });

        switch (what)
        {
            case "overrun":
                WorldRegionBlob.SetHorde(node, HordeRules.NewHorde(await RealmGoalService.RosterLevelAsync(_context, _logger, gameInstanceId, userId)));
                break;
            case "lair":
            case "guard":
            {
                var region = WorldRegionBlob.ReadRegion(node);
                if (!HordeRules.IsOverrun(region)) return BadRequest(new { message = "Your land is not overrun." });
                var layout = RegionGenerator.Generate(region);
                foreach (var site in HordeRules.HeldSites(layout).Where(s => !HordeRules.IsLair(layout, s.SiteId)))
                    WorldRegionBlob.FreeHordeSite(node, site.SiteId);
                foreach (var pack in HordeRules.Packs(region).Where(p => what == "lair" || !HordeRules.IsGuard(p.Id)))
                    WorldRegionBlob.BreakHordePack(node, pack.Id);
                break;
            }
            case "lost":
                WorldRegionBlob.TryLair(node);
                break;
            case "clear":
                (node as JsonObject)?.Remove("Horde");
                break;
            default:
                return BadRequest(new { message = "overrun, lair, guard, lost or clear." });
        }

        await realm.SaveMapAsync(_hub);
        return Ok(new { message = $"Horde: {what}." });
    }

    /// <summary>
    /// Wild land (phase 2): <c>all</c> overruns every neutral region of this realm that has no horde (worlds made
    /// before phase 2); on <paramref name="regionId"/>, <c>overrun</c> (a fresh wild horde), <c>lair</c> (every warband
    /// broken, by me), <c>guard</c> (the same, but the guard still stands), <c>lost</c> (one more lair try of mine), or
    /// <c>clear</c> (no horde).
    /// </summary>
    [HttpPost("debug/wild/{what}")]
    public async Task<IActionResult> DebugWild(Guid gameInstanceId, string what, [FromQuery] string? regionId)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null || !await _membership.IsMemberAsync(gameInstanceId, userId)) return Forbid();
        return await RealmLock.RunAsync(_context, gameInstanceId, realm => DebugWildCoreAsync(realm, gameInstanceId, userId, what, regionId));
    }

    private async Task<IActionResult> DebugWildCoreAsync(RealmLock realm, Guid gameInstanceId, string userId, string what, string? regionId)
    {
        var world = await realm.LoadMapAsync();
        if (world == null) return NotFound(new { message = "This realm has no world yet." });
        var regions = WorldRegionBlob.GetRegions(world);
        if (regions == null) return NotFound(new { message = "This realm has no regions." });

        if (what == "all")
        {
            int overrun = 0;
            foreach (var each in regions)
            {
                if (each == null) continue;
                var region = WorldRegionBlob.ReadRegion(each);
                if (region.Horde != null || !HordeRules.IsWildLand(region)) continue;
                WorldRegionBlob.SetHorde(each, HordeRules.NewWildHorde(region.Tier));
                overrun++;
            }
            await realm.SaveMapAsync(_hub);
            return Ok(new { message = $"Wild land: {overrun} region(s) overrun." });
        }

        var node = string.IsNullOrEmpty(regionId) ? null : WorldRegionBlob.FindRegion(world, regionId);
        if (node == null) return BadRequest(new { message = "Name a region." });
        var target = WorldRegionBlob.ReadRegion(node);
        switch (what)
        {
            case "overrun":
                if (!HordeRules.IsWildLand(target) && !HordeRules.IsWild(target))
                    return BadRequest(new { message = "Only unowned, faction-free land can be wild." });
                WorldRegionBlob.SetHorde(node, HordeRules.NewWildHorde(target.Tier));
                break;
            case "lair":
            case "guard":
                if (!HordeRules.IsWild(target) || !HordeRules.IsOverrun(target)) return BadRequest(new { message = "That land is not overrun wild land." });
                foreach (var pack in HordeRules.Packs(target).Where(p => what == "lair" || !HordeRules.IsGuard(p.Id)))
                    WorldRegionBlob.BreakHordePack(node, pack.Id, userId);
                break;
            case "lost":
                WorldRegionBlob.TryLair(node, userId);
                break;
            case "clear":
                (node as JsonObject)?.Remove("Horde");
                break;
            case "cleanse":
                if (!HordeRules.IsWild(target)) return BadRequest(new { message = "That land is not wild." });
                WorldRegionBlob.Reclaim(node, DateTime.UtcNow, userId);
                break;
            case "claim":
            {
                // As the keep fight's win would (phase 2a-ii): the rules hold, but no fight is needed.
                var all = WorldRegionBlob.ReadAllRegions(world);
                string? why = StewardRules.WhyNotClaim(target, userId, all);
                if (!StewardRules.IsWildClaim(target)) why = "Only cleansed, unclaimed wild land can be claimed.";
                if (why != null) return BadRequest(new { message = why });
                var name = (await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId))?.UserName;
                WorldRegionBlob.CaptureRegion(node, userId, name);
                if (StewardRules.WouldNeedSteward(target, userId, all)) WorldRegionBlob.NeedSteward(node, true);
                break;
            }
            default:
                return BadRequest(new { message = "all, overrun, lair, guard, lost, clear, cleanse or claim." });
        }
        await realm.SaveMapAsync(_hub);
        if (what == "claim") await _seasons.SettleAllAsync(realm.Realm, world);
        return Ok(new { message = $"Wild {target.RegionId}: {what}." });
    }

    /// <summary>
    /// The horde returns (phase 3): on <paramref name="regionId"/>, one of mine, <c>gather</c> (a horde gathers now,
    /// whatever the cause), <c>scatter</c>, <c>hold</c> or <c>fall</c> (close the gathering now, with that outcome),
    /// <c>lapse</c> (fallen land goes back to the wild now), <c>unruly</c> (the unruly stamp 12 hours back, so the
    /// next sweep gathers), or <c>sweep</c> (run the sweep as the scheduler does).
    /// </summary>
    [HttpPost("debug/return/{what}")]
    public async Task<IActionResult> DebugReturn(Guid gameInstanceId, string what, [FromQuery] string? regionId,
        [FromServices] HordeReturnService returns, [FromServices] RegionTendingService tending)
    {
        if (!_environment.IsDevelopment()) return NotFound();
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null || !await _membership.IsMemberAsync(gameInstanceId, userId)) return Forbid();
        return await RealmLock.RunAsync(_context, gameInstanceId, realm => DebugReturnCoreAsync(realm, gameInstanceId, userId, what, regionId, returns, tending));
    }

    private async Task<IActionResult> DebugReturnCoreAsync(RealmLock realm, Guid gameInstanceId, string userId, string what, string? regionId, HordeReturnService returns,
        RegionTendingService tending)
    {
        var now = DateTime.UtcNow;

        if (what == "sweep")
        {
            var swept = await returns.SweepAsync(gameInstanceId, now);
            return Ok(new { message = swept.Done.Count == 0 ? "Horde sweep: nothing to do." : string.Join(" ", swept.Done) });
        }

        var world = await realm.LoadMapAsync();
        if (world == null) return NotFound(new { message = "This realm has no world yet." });
        var node = string.IsNullOrEmpty(regionId) ? null : WorldRegionBlob.FindRegion(world, regionId);
        if (node == null) return BadRequest(new { message = "Name a region." });
        var target = WorldRegionBlob.ReadRegion(node);
        // Cleansed wild land is nobody's: anyone may make it grow back (phase 3c).
        if (what == "regrow")
        {
            if (!StewardRules.IsWildClaim(target)) return BadRequest(new { message = "Only cleansed, unclaimed wild land grows back." });
            var regrown = await returns.SweepAsync(gameInstanceId, now, target.RegionId, what);
            return Ok(new { message = string.Join(" ", regrown.Done) });
        }
        if (!target.IsOwnedByPlayer(userId)) return BadRequest(new { message = "That land is not yours." });

        // A steward's calling (Reclaiming phase 4): make the steward standing here a Warrior/Archer/Mage/Cleric, or 5 levels
        // higher, to see each bonus without a roster of every class.
        if (what.StartsWith("calling-", StringComparison.Ordinal) || what == "steward-up")
        {
            if (!StewardRules.HasSteward(target)) return BadRequest(new { message = "No steward stands at that keep." });
            string cls = target.StewardClass ?? "";
            int level = Math.Max(target.StewardLevel, StewardRules.LevelFor(target.Tier));
            if (what == "steward-up") level += 5;
            else cls = what.Substring("calling-".Length);
            if (StewardBonusRules.CallingOf(cls) == StewardCalling.None) return BadRequest(new { message = "warrior, archer, mage or cleric." });
            cls = char.ToUpperInvariant(cls[0]) + cls.Substring(1).ToLowerInvariant();
            WorldRegionBlob.SetSteward(node, target.StewardId, cls, level);
            await realm.SaveMapAsync(_hub);
            var after = WorldRegionBlob.ReadRegion(node);
            return Ok(new { message = $"{target.RegionId}: steward is a {cls} of lv {level} · {StewardBonusRules.DescribeAt(after)}." });
        }

        switch (what)
        {
            case "warbands":
            {
                // Every warband of the gathering broken but its chieftain's band, so the last fight can be walked to.
                if (!HordeReturnRules.IsGathering(target)) return BadRequest(new { message = "No horde gathers there." });
                foreach (var pack in HordeReturnRules.GatheringPacks(target).Where(p => !HordeReturnRules.IsChieftain(p.Id)))
                    WorldRegionBlob.BreakGatheringPack(node, pack.Id);
                await realm.SaveMapAsync(_hub);
                return Ok(new { message = $"{target.RegionId}: every warband broken but the chieftain's band." });
            }
            case "unruly":
                if (!StewardRules.IsUnruly(target)) return BadRequest(new { message = "That land is not unruly: it has a steward, or needs none." });
                WorldRegionBlob.SetUnrulySince(node, (now - HordeReturnRules.CauseLasts).Ticks);
                await realm.SaveMapAsync(_hub);
                return Ok(new { message = $"{target.RegionId} has been unruly 12 hours; the next sweep gathers a horde." });
            case "gather":
                // In a bases realm it comes of full unrest, and without that it would scatter at once.
                var cause = WorldRuleSets.IsBases(target) ? HordeCause.Uprising : HordeCause.Unruly;
                if (!HordeReturnRules.CanBeStruck(target, cause)) return BadRequest(new { message = "A horde can't come to that land: it is your seat, or overrun." });
                if (cause == HordeCause.Uprising)
                {
                    await tending.ForceAsync(gameInstanceId, userId, world, target.RegionId, "fill", now);
                    await realm.SaveMapAsync(_hub);
                }
                break;
            case "scatter":
            case "hold":
            case "fall":
                if (!HordeReturnRules.IsGathering(target)) return BadRequest(new { message = "No horde gathers there." });
                break;
            case "lapse":
                if (!HordeRules.IsReturned(target) || !HordeRules.IsOverrun(target)) return BadRequest(new { message = "That land has not fallen." });
                break;
            default:
                return BadRequest(new { message = "gather, scatter, hold, fall, lapse, unruly, warbands, regrow or sweep." });
        }

        var outcome = await returns.SweepAsync(gameInstanceId, now, target.RegionId, what);
        return Ok(new { message = outcome.Done.Count == 0 ? $"Horde {what}: nothing happened." : string.Join(" ", outcome.Done) });
    }
}
