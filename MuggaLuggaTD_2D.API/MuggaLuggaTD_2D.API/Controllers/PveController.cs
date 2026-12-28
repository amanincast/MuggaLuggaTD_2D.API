using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Controllers;

/// <summary>
/// PvE conquest. The client reports entering and completing a location; the server decides whether
/// that claim is admissible and applies the resulting world change itself.
/// </summary>
[ApiController]
[Route("api/gameinstance/{gameInstanceId:guid}/pve")]
[Authorize]
public class PveController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly IHubContext<GameHub> _hubContext;
    private readonly WorldPveService _pve;
    private readonly SeasonScoreService _seasons;
    private readonly ISessionLog _sessionLog;
    private readonly BountyService _bounties;
    private readonly LetterService? _letters;
    private readonly BossFightRecordService _bossFights;
    private readonly FightRecordService _fights;
    private readonly CoopService? _coop;

    public PveController(
        ApplicationDbContext context,
        IHubContext<GameHub> hubContext,
        WorldPveService pve,
        SeasonScoreService seasons,
        ISessionLog sessionLog,
        BountyService bounties,
        BossFightRecordService bossFights,
        FightRecordService fights,
        LetterService? letters = null,
        CoopService? coop = null)
    {
        _coop = coop;
        _bossFights = bossFights;
        _fights = fights;
        _bounties = bounties;
        _letters = letters;
        _context = context;
        _hubContext = hubContext;
        _pve = pve;
        _seasons = seasons;
        _sessionLog = sessionLog;
    }

    /// <summary>Opens a run as the player enters the combat scene.</summary>
    [HttpPost("begin")]
    public async Task<ActionResult<PveBeginResponse>> Begin(Guid gameInstanceId, [FromBody] PveBeginRequest request)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        if (!await HasAccessToGameInstance(gameInstanceId, userId)) return Forbid();

        // A run opened after the bell would be claimed into a season that no longer exists,
        // so the closing happens here too rather than only when the map is opened.
        await _seasons.RefuseAfterTheBellAsync(gameInstanceId);

        // Not under a fight with a friend: that one is left first, so the friend is told and settled.
        if (_coop?.IsFighting(userId) == true) return ToError(new PveOutcome(PveError.CoopFight, CoopService.InAFight));

        // A player's land is brought up to date first: it may take the realm's lock, which comes before the player's turn.
        await _pve.SettleLandAsync(gameInstanceId, userId);

        // One begin at a time per player (epic review, 2026-12-10): begins sent at once would each miss the others' open
        // run and open one apiece, every one claimable.
        // A horde's fight counts a try on the map (BeginHordeAsync joins this lock), and trouble met on the road or a horde at the walls is held there, so it holds the realm, and that comes before the player's own turn.
        var begin = () => _pve.OneBeginAtATimeAsync(gameInstanceId, userId, async () =>
        {
            var begun = await BeginByKindAsync(gameInstanceId, userId, request);
            // Here and nowhere else: every kind of run but an ambush's and a co-op fight's is opened through this.
            if (begun.Outcome.Succeeded) await _pve.FreezeStudiesAsync(gameInstanceId, userId, begun.RunId);
            return begun;
        });
        // The Marches' warlord counts his tries on the player's path, which a read of it writes in its turn for the realm.
        var (outcome, runId, rift, bounty, cache, horde, delve, marches) = HordeRules.IsSiteId(request.SiteId) || TroubleRoad.TryRead(request.SiteId, out _, out _) || IsAtTheWalls(request.SiteId)
            ? await RealmLock.RunAsync(_context, gameInstanceId, _ => begin())
            // The trial's row is the season's: it may not be written as the season closes.
            : RiftbornWorldRules.IsGateSite(request.SiteId) || RiftbornWorldRules.IsRoadPlace(request.SiteId) || MarchesRules.IsSiteId(request.SiteId)
              || SovereignRules.IsSite(request.SiteId) || SovereignRules.IsFirstSite(request.SiteId) || UnderworldRules.IsPlace(request.SiteId)
                ? await RealmLock.QueueAsync(_context, gameInstanceId, begin, ofThisSeason: true)
                : await begin();
        if (!outcome.Succeeded)
        {
            _sessionLog.Log("PVE-BEGIN-DENY", $"user={userId} site={request.SiteId} {outcome.Error}: {outcome.Message}");
            return ToError(outcome);
        }

        if (_coop != null) await _coop.StandDownAsync(userId);   // a seat in a lobby is given up for it

        _sessionLog.Log("PVE-BEGIN", $"user={userId} site={request.SiteId} run={runId}" +
            (rift == null ? "" : $" rift tier={rift.Tier} donor={rift.DonorBiome} mutators={string.Join("+", rift.Mutators)} empower={rift.Empower}") +
            (bounty == null ? "" : $" bounty={bounty.Name} region={bounty.RegionId} tier={bounty.Tier} mutators={string.Join("+", bounty.Mutators)}") +
            (cache == null ? "" : $" cache={cache.MapId} region={cache.RegionId} tier={cache.Tier} level={cache.Level}") +
            (horde == null ? "" : $" horde={horde.SiteId} level={horde.Level} lair={horde.IsLair}") +
            (delve == null ? "" : $" delve depth={delve.Depth} level={delve.Level} tier={delve.Tier} boss={delve.Boss} mutators={string.Join("+", delve.Mutators)}") +
            (marches == null ? "" : $" marches={marches.RegionId} level={marches.Level} eased={marches.Eased}"));
        // What the fight drops (ClickUp 32): rolled with the run, sent so the client drops exactly these.
        var drops = await _pve.DropsOfAsync(runId);
        if (drops != null)
            _sessionLog.Log("PVE-DROPS", $"user={userId} run={runId} items={drops.Count(d => d.Item != null)} " +
                $"materials={drops.Where(d => d.Item == null).Sum(d => d.Quantity)} " +
                $"best={drops.Where(d => d.Item != null).Select(d => d.Item.Rarity).DefaultIfEmpty().Max()}");
        // What a win would pay, for the fight to show as it goes (testers 2026-12-07).
        var studies = await _pve.StudiesOfAsync(runId);
        var underworld = await _pve.UnderworldEncounterOfAsync(runId);
        var pay = await _pve.PayOfAsync(gameInstanceId, request.SiteId, rift, bounty, cache, horde, delve, marches, userId, underworld: underworld);
        if (pay != null && studies != null) pay = pay with { Experience = RunStudies.Lift(pay.Experience, studies.Experience) };
        var huntLevel = await _pve.HuntLevelOfAsync(runId);
        return Ok(new PveBeginResponse(runId, rift, bounty, cache, horde, drops, delve, pay, marches, huntLevel, studies, underworld));
    }

    /// <summary>Opens the run its site's kind calls for. A rift's site (Invasions spec, phase 3) is not a place in the world blob: it has a path of its own.</summary>
    private async Task<(PveOutcome Outcome, Guid RunId, RiftEncounterDto? Rift, BountyEncounterDto? Bounty, CacheEncounterDto? Cache,
        HordeEncounterDto? Horde, DelveEncounterDto? Delve, MarchesEncounterDto? Marches)> BeginByKindAsync(Guid gameInstanceId, string userId, PveBeginRequest request)
    {
        if (RiftRules.IsSiteId(request.SiteId))
        {
            var (outcome, runId, rift) = await _pve.BeginRiftAsync(gameInstanceId, userId, request);
            return (outcome, runId, rift, null, null, null, null, null);
        }
        if (RiftbornWorldRules.IsGateSite(request.SiteId))
        {
            var (outcome, runId, gate) = await _pve.BeginGateAsync(gameInstanceId, userId, request);
            return (outcome, runId, gate, null, null, null, null, null);
        }
        // A place on a road of the Riftborn's world (next-direction #19): a rift fight to the client, its land's own here.
        if (RiftbornWorldRules.IsRoadPlace(request.SiteId))
        {
            var (outcome, runId, road) = await _pve.BeginRoadAsync(gameInstanceId, userId, request);
            return (outcome, runId, road, null, null, null, null, null);
        }
        // The Sovereign itself, at the world's centre (worlds-story §4.4)...
        if (SovereignRules.IsFirstSite(request.SiteId))
        {
            var (outcome, runId, first) = await _pve.BeginSovereignFirstAsync(gameInstanceId, userId, request);
            return (outcome, runId, first, null, null, null, null, null);
        }
        // ...and its Echo, the realm's own foe (next-direction #22).
        if (SovereignRules.IsSite(request.SiteId))
        {
            var (outcome, runId, sovereign) = await _pve.BeginSovereignAsync(gameInstanceId, userId, request);
            return (outcome, runId, sovereign, null, null, null, null, null);
        }
        if (BountyRules.IsSiteId(request.SiteId))
        {
            var (outcome, runId, bounty) = await _pve.BeginBountyAsync(gameInstanceId, userId, request);
            return (outcome, runId, null, bounty, null, null, null, null);
        }
        if (TreasureMapRules.IsSiteId(request.SiteId))
        {
            var (outcome, runId, cache) = await _pve.BeginCacheAsync(gameInstanceId, userId, request);
            return (outcome, runId, null, null, cache, null, null, null);
        }
        if (HordeRules.IsSiteId(request.SiteId))
        {
            var (outcome, runId, horde) = await _pve.BeginHordeAsync(gameInstanceId, userId, request);
            return (outcome, runId, null, null, null, horde, null, null);
        }
        if (HordeRules.IsPackSiteId(request.SiteId))
        {
            var (outcome, runId, horde) = await _pve.BeginPackAsync(gameInstanceId, userId, request);
            return (outcome, runId, null, null, null, horde, null, null);
        }
        if (DelveRules.IsSiteId(request.SiteId))
        {
            var (outcome, runId, delve) = await _pve.BeginDelveAsync(gameInstanceId, userId, request);
            return (outcome, runId, null, null, null, null, delve, null);
        }
        if (MarchesRules.IsSiteId(request.SiteId))
        {
            var (outcome, runId, marches) = await _pve.BeginMarchesAsync(gameInstanceId, userId, request);
            return (outcome, runId, null, null, null, null, null, marches);
        }
        var (siteOutcome, siteRunId) = UnderworldRules.IsPlace(request.SiteId)
            ? await _pve.BeginUnderworldAsync(gameInstanceId, userId, request)
            : TroubleRoad.IsSiteId(request.SiteId)
            ? await _pve.BeginTroubleAsync(gameInstanceId, userId, request)
            : UprisingRules.IsSiteId(request.SiteId) ? await _pve.BeginUprisingAsync(gameInstanceId, userId, request)
            : FactionSiegeRules.IsSiteId(request.SiteId) ? await _pve.BeginFactionSiegeAsync(gameInstanceId, userId, request)
            : await _pve.BeginAsync(gameInstanceId, userId, request);
        return (siteOutcome, siteRunId, null, null, null, null, null, null);
    }

    /// <summary>A fight at the walls of the player's own land, with a horde or a faction's army.</summary>
    private static bool IsAtTheWalls(string? siteId) => UprisingRules.IsSiteId(siteId) || FactionSiegeRules.IsSiteId(siteId);

    /// <summary>
    /// This player's recent clears (<c>SiteRotationRules</c>): which sites are locked to them and
    /// when each will shape the realm again.
    /// </summary>
    [HttpGet("clears")]
    public async Task<ActionResult<SiteClearsResponse>> Clears(Guid gameInstanceId)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        if (!await HasAccessToGameInstance(gameInstanceId, userId)) return Forbid();

        return Ok(await _pve.ClearsAsync(gameInstanceId, userId));
    }

    /// <summary>Claims the conquest for a completed run.</summary>
    [HttpPost("claim")]
    public async Task<ActionResult<PveClaimResponse>> Claim(Guid gameInstanceId, [FromBody] PveClaimRequest request)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        if (!await HasAccessToGameInstance(gameInstanceId, userId)) return Forbid();

        var user = await _context.Users.FirstOrDefaultAsync(u => u.Id == userId);
        var displayName = user?.DisplayName ?? user?.UserName;

        // What it pays, what it does to the land and the points it scores are one change: all of it happens, or none.
        return await RealmLock.RunAsync(_context, gameInstanceId, realm => ClaimCoreAsync(realm, gameInstanceId, userId, displayName, request));
    }

    private async Task<ActionResult<PveClaimResponse>> ClaimCoreAsync(RealmLock realm, Guid gameInstanceId, string userId, string? displayName,
        PveClaimRequest request)
    {
        var (outcome, response, updatedWorld) = await _pve.ClaimAsync(gameInstanceId, userId, displayName, request);
        if (!outcome.Succeeded)
        {
            _sessionLog.Log("PVE-CLAIM-DENY", $"user={userId} run={request.RunId} {outcome.Error}: {outcome.Message}");
            return ToError(outcome);
        }

        // A friend who helped in a fight together: paid their share, and nothing of the host's world is theirs to change or score
        // (design coop-fights §3). Before every branch below.
        if (response?.CoopHelper == true)
        {
            _sessionLog.Log("PVE-CLAIM", $"user={userId} site={response.SiteId} coopHelper xp={response.Experience} items={response.Items.Count} gold={response.Gold}");
            return Ok(response);
        }

        // A rift win changes no land: it was paid, and the claim told the realm once it was committed.
        if (response?.Rift != null)
        {
            _sessionLog.Log("PVE-CLAIM",
                $"user={userId} site={response.SiteId} rift={response.Rift.RiftId} sealed={response.Rift.SealedByMe} " +
                $"chest={response.Rift.Chest} stage={response.Rift.Stage} xp={response.Experience} items={response.Items.Count}");
            return Ok(response);
        }

        // Nor does a fight at the Riftborn's gate.
        if (response?.Gate != null)
        {
            _sessionLog.Log("PVE-CLAIM", $"user={userId} site={response.SiteId} gate={response.Gate.Place + 1} won={response.Gate.Won} " +
                $"passed={response.Gate.Passed} xp={response.Experience} items={response.Items.Count}");
            return Ok(response);
        }

        // Nor does a place on a road of the Riftborn's world: the road is the player's own.
        if (response?.Road != null)
        {
            // A region freed for the first time scores (riftborn-world §8).
            if (response.Road.FirstFreedPoints > 0)
                await _seasons.AwardAsync(gameInstanceId, userId, SeasonDeed.RiftbornRegionFreed, response.Road.FirstFreedPoints);
            _sessionLog.Log("PVE-CLAIM", $"user={userId} site={response.SiteId} road-region={response.Road.Region} place={response.Road.Place} " +
                $"freed={response.Road.Freed} lord={response.Road.LordFell} next={response.Road.NextOpened} xp={response.Experience} items={response.Items.Count}" +
                $" influence={response.Road.InfluenceItemId ?? "-"} chest={response.Road.ChestItemIds?.Count ?? 0} points={response.Road.FirstFreedPoints:F0}");
            return Ok(response);
        }

        // Nor does a place of the Underworld: the realm was told of a Great Gate with the claim.
        if (response?.Underworld is { } gates)
        {
            if (gates.FirstFreedPoints > 0)
                await _seasons.AwardAsync(gameInstanceId, userId, SeasonDeed.UnderworldRegionFreed, gates.FirstFreedPoints);
            _sessionLog.Log("PVE-CLAIM", $"user={userId} site={response.SiteId} underworld={gates.Region} place={gates.Place} freed={gates.Freed} " +
                $"greatGate={gates.GateBroke} next={gates.NextOpened} xp={response.Experience} items={response.Items.Count} " +
                $"influence={gates.InfluenceItemId ?? "-"} chest={gates.ChestItemIds?.Count ?? 0} points={gates.FirstFreedPoints:F0} lordFirst={gates.LordFirst}");
            return Ok(response);
        }

        // Nor does the Sovereign's fall: the realm was told of it with the claim (worlds-story §4.4).
        if (response?.Sovereign != null)
        {
            _sessionLog.Log("PVE-CLAIM", $"user={userId} site={response.SiteId} sovereign first={response.Sovereign.First} " +
                $"echo={response.Sovereign.EchoAt:o} xp={response.Experience} items={response.Items.Count}");
            return Ok(response);
        }

        // Nor does a leg of the delve (earth-kingdom #3).
        if (response?.Delve != null)
        {
            // A stratum boss beaten for the first time this season scores (earth-kingdom #13).
            if (response.Delve.FirstDefeatPoints > 0)
                await _seasons.AwardAsync(gameInstanceId, userId, SeasonDeed.DelveBossDefeated, response.Delve.FirstDefeatPoints);
            _sessionLog.Log("PVE-CLAIM", $"user={userId} site={response.SiteId} delve={response.Delve.Depth} " +
                $"deepest={response.Delve.Deepest} new={response.Delve.NewDeepest} xp={response.Experience} items={response.Items.Count}" +
                $" influence={response.Delve.InfluenceItemId ?? "-"} points={response.Delve.FirstDefeatPoints:F0}");
            return Ok(response);
        }

        // Nor does the Warlord of the Marches, and the deeds before him have scored already (long-road §5.3).
        if (response?.Marches != null)
        {
            _sessionLog.Log("PVE-CLAIM", $"user={userId} site={response.SiteId} marches={response.Marches.RegionId} xp={response.Experience} " +
                $"items={response.Items.Count} reward={response.Marches.RewardItemId ?? "-"} lure={response.Marches.Lure ?? "-"}");
            return Ok(response);
        }

        // A champion's fall changes no land either. The first win scores the deed and tells the realm.
        if (response?.Bounty != null)
        {
            var won = response.Bounty;
            if (won.First)
            {
                await _seasons.AwardAsync(gameInstanceId, userId, SeasonDeed.BountyClaimed);
                await _bounties.AnnounceClaimedAsync(gameInstanceId, userId,
                    new BountyClaimedNotification(won.Slot, won.Name, won.Title, won.ClaimedByName ?? "A herald", won.RegionId));
            }
            _sessionLog.Log("PVE-CLAIM",
                $"user={userId} site={response.SiteId} bounty={won.Name} first={won.First} gold={won.Gold} chest={won.ChestRarity}");
            return Ok(response);
        }

        // An opened cache changes no land either.
        if (response?.Cache != null)
        {
            var won = response.Cache;
            _sessionLog.Log("PVE-CLAIM",
                $"user={userId} site={response.SiteId} cache={won.MapId} gold={won.Gold} chest={won.ChestRarity} chain={won.NextMap != null}");
            return Ok(response);
        }

        // A site freed from the horde changes the land: everyone sees the region's count, and its hex lights when reclaimed.
        if (response?.Horde != null && updatedWorld != null)
        {
            await realm.SaveMapAsync(_hubContext);
            // Reclaimed land starts earning: the rates are worked out again from the changed world.
            if (response.Horde.Reclaimed) await _seasons.SettleAllAsync(gameInstanceId);
            // A wild region cleansed (phase 2): every sharer gets the season points, and the others a letter (their
            // chest is already in their pack).
            if (response.Horde.Cleansed)
            {
                var region = response.Horde.RegionId;
                var tier = Math.Max(1, WorldRegionBlob.ReadAllRegions(updatedWorld).FirstOrDefault(r => r.RegionId == region)?.Tier ?? 1);
                string? killer = (await _context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId))?.UserName;
                foreach (var sharer in response.Horde.Sharers)
                {
                    await _seasons.AwardAsync(gameInstanceId, sharer, SeasonDeed.RegionCleansed, HordeRules.CleansingPoints(tier));
                    if (sharer != userId && _letters != null)
                        await _letters.SendAsync(gameInstanceId, sharer, LetterKind.RegionCleansed, DateTime.UtcNow,
                            $"cleansed:{region}", region, actorName: killer, detail: HordeRules.CleansingChest(tier).ToString());
                }
            }
            var freed = response.Horde;
            _sessionLog.Log("PVE-CLAIM",
                $"user={userId} site={response.SiteId} horde freed={freed.Freed}/{freed.Total} reclaimed={freed.Reclaimed} " +
                $"xp={response.Experience} gold={response.Gold} chest={freed.ChestRarity}");
            return Ok(response);
        }

        if (updatedWorld == null || response == null)
        {
            return StatusCode(StatusCodes.Status500InternalServerError,
                new { message = "Conquest resolved without producing world state." });
        }

        await realm.SaveMapAsync(_hubContext);

        // Scored after the world is written, so the settle is rated against what the claim changed.
        // Clearing a site pays a lump - it is the bounce-back lever, available to a player with no
        // territory at all. Taking a keep pays nothing directly; it pays by earning from then on,
        // which is why a capture only re-rates.
        // Once per player per site every two hours (SiteRotationRules), like the other realm rewards.
        if (string.Equals(response.ConquestOutcome, nameof(ConquestOutcome.RemoveLocation), StringComparison.Ordinal)
            && response.WorldRewards)
            await _seasons.AwardAsync(gameInstanceId, userId, SeasonDeed.SiteCleared);
        else
            await _seasons.SettleAllAsync(gameInstanceId);

        _sessionLog.Log("PVE-CLAIM",
            $"user={userId} site={response.SiteId} outcome={response.ConquestOutcome} " +
            $"xp={response.Experience} items={response.Items.Count}");
        return Ok(response);
    }

    /// <summary>The player gave a run up: it closes. Nobody is Bloodied (Mike, 2026-12-21).</summary>
    [HttpPost("abandon")]
    public async Task<ActionResult<PveAbandonResponse>> Abandon(Guid gameInstanceId, [FromBody] PveAbandonRequest request)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();
        if (!await HasAccessToGameInstance(gameInstanceId, userId)) return Forbid();

        // A fight on a road of the Riftborn's world or in the Underworld lost: the region's row is written, so it takes the realm's turn, in the
        // season, and the player's, as its begin does.
        var at = await _context.PveRuns.AsNoTracking().Where(r => r.Id == request.RunId && r.GameInstanceId == gameInstanceId && r.UserId == userId)
            .Select(r => r.LocationId).FirstOrDefaultAsync();
        var (outcome, response) = at != null && (RiftbornWorldRules.IsRoadPlace(at) || UnderworldRules.IsPlace(at))
            ? await RealmLock.QueueAsync(_context, gameInstanceId,
                () => _pve.OneBeginAtATimeAsync(gameInstanceId, userId, () => UnderworldRules.IsPlace(at)
                    ? _pve.LoseUnderworldAsync(gameInstanceId, userId, request.RunId)
                    : _pve.LoseRoadAsync(gameInstanceId, userId, request.RunId)),
                ofThisSeason: true)
            // Trouble met on the road goes on from where it was held, and a horde or an army at the walls wins: the map is written with the run.
            : TroubleRoad.IsSiteId(at) || IsAtTheWalls(at)
                ? await RealmLock.RunAsync(_context, gameInstanceId, _ => _pve.AbandonAsync(gameInstanceId, userId, request))
            : at != null && SovereignRules.IsSite(at) ? await _pve.EndSovereignAsync(gameInstanceId, userId, request.RunId)
            : await _pve.AbandonAsync(gameInstanceId, userId, request);
        if (!outcome.Succeeded)
        {
            _sessionLog.Log("PVE-ABANDON-DENY", $"user={userId} run={request.RunId} {outcome.Error}: {outcome.Message}");
            return ToError(outcome);
        }

        _sessionLog.Log("PVE-ABANDON", $"user={userId} run={request.RunId} bloodied={response!.Bloodied.Count}");
        return Ok(response);
    }

    /// <summary>
    /// How a boss fight ended, for our tuning (<see cref="BossFightRecordService"/>). It grants nothing and settles nothing.
    /// A repeat, or a run that is gone or not this player's, answers OK like any other: there is nothing for the client to do.
    /// </summary>
    [HttpPost("boss")]
    [RequestSizeLimit(4096)]
    public async Task<IActionResult> Boss(Guid gameInstanceId, [FromBody] BossFightReportRequest request)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        var result = await _bossFights.RecordAsync(gameInstanceId, userId, request, Request.Headers[ClientVersionGate.Header]);
        if (result == BossFightRecordService.Result.Invalid) return BadRequest(new { message = "Not a boss fight." });

        if (result == BossFightRecordService.Result.Recorded)
            _sessionLog.Log("PVE-BOSS", $"user={userId} run={request.RunId} boss={request.BossKey} {request.Outcome} tier={request.Tier} seconds={request.Seconds:F0}");
        return Ok(new { recorded = result == BossFightRecordService.Result.Recorded });
    }

    /// <summary>
    /// How a whole fight went, for our tuning (<see cref="FightRecordService"/>). It grants nothing and settles nothing, and
    /// answers a repeat or a run that is gone as <see cref="Boss"/> does.
    /// </summary>
    [HttpPost("fight")]
    [RequestSizeLimit(16384)]
    public async Task<IActionResult> Fight(Guid gameInstanceId, [FromBody] FightReportRequest request)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId == null) return Unauthorized();

        var result = await _fights.RecordAsync(gameInstanceId, userId, request, Request.Headers[ClientVersionGate.Header]);
        if (result == BossFightRecordService.Result.Invalid) return BadRequest(new { message = "Not a fight we keep." });
        return Ok(new { recorded = result == BossFightRecordService.Result.Recorded });
    }

    private ActionResult ToError(PveOutcome outcome) => outcome.Error switch
    {
        PveError.WorldNotFound or PveError.LocationNotFound or PveError.RunNotFound
            => NotFound(new { message = outcome.Message }),
        PveError.ContractMismatch or PveError.RunAlreadyClaimed or PveError.FightersUnavailable or PveError.NoCompanyThere
            or PveError.SiteLocked or PveError.NotEnoughMaterials or PveError.CoopFight or PveError.SiteClosed
            => Conflict(new { message = outcome.Message }),
        _ => BadRequest(new { message = outcome.Message })
    };

    private async Task<bool> HasAccessToGameInstance(Guid gameInstanceId, string userId)
    {
        return await _context.GameInstances
            .AnyAsync(g => g.Id == gameInstanceId &&
                (g.OwnerId == userId || g.PlayerGameData.Any(p => p.UserId == userId)));
    }
}
