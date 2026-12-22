using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// How rift fights are checked, from the "Rifts" section of the settings. Strict unless a setting says otherwise:
/// Development turns the minimum off, as Combat Debug's tools win a fight in seconds.
/// </summary>
public sealed record RiftSettings(bool EnforceMinimumFight = true)
{
    public static RiftSettings From(IConfiguration configuration) =>
        new(configuration.GetValue("Rifts:EnforceMinimumFight", true));
}

public enum PveError
{
    None = 0,
    WorldNotFound,
    LocationNotFound,
    NotPveTarget,
    RunNotFound,
    RunAlreadyClaimed,
    RunTooFast,
    ContractMismatch,
    NoConquestEffect,
    FightersUnavailable,
    NoCompanyThere,
    SiteLocked,
    /// <summary>Too little of a material the fight burns (a delve leg's Glimmer).</summary>
    NotEnoughMaterials,
    /// <summary>A run of a co-op fight that has not been won, or is the pair's to end.</summary>
    CoopFight,
    /// <summary>Cleansed land in a bases realm: the place stands closed but to the player's own open hunt (bases B3b).</summary>
    SiteClosed
}

public record PveOutcome(PveError Error, string? Message = null)
{
    public bool Succeeded => Error == PveError.None;
}

/// <summary>
/// Server-side PvE conquest.
///
/// Unlike PvP, the server cannot recompute the result: PvE is real-time bullet-hell combat that the
/// server does not simulate, so it has no way to know whether the player actually won. What it can
/// own — and now does — is everything around that:
///
///   - eligibility: the location exists, is a legitimate PvE target, and is not another player's
///   - proof of attempt: a claim must reference a run this player opened against this location
///   - single use: a run can be claimed once, and the claim re-validates against the live world
///   - the state transition: the server applies the capture or removal and writes the world itself
///
/// Previously the client applied the conquest locally and pushed the whole world blob, so a
/// conquest could be fabricated outright. It no longer can. What remains possible is cheating
/// *within* the combat scene to produce a genuine-looking win; that is inherent to client-side
/// real-time combat and is not addressed here.
/// </summary>
public partial class WorldPveService
{
    /// <summary>
    /// A run claimed faster than this never happened — the combat scene cannot be completed in less.
    /// Deliberately generous: this is a floor against instant scripted claims, not a balance knob.
    /// </summary>
    public static readonly TimeSpan MinimumRunDuration = TimeSpan.FromSeconds(10);

    /// <summary>Open runs older than this are treated as abandoned.</summary>
    public static readonly TimeSpan RunExpiry = TimeSpan.FromHours(6);

    private readonly ApplicationDbContext _context;
    private readonly IGameContentProvider _content;
    private readonly MaterialWalletService _wallet;
    private readonly GoldService _gold;
    private readonly TavernService _tavern;
    private readonly ILogger<WorldPveService> _logger;

    private readonly ItemLedgerService _items;

    /// <summary>Ticks First Steps where they happen; optional so tests can build this without it.</summary>
    private readonly FirstStepsService? _firstSteps;

    /// <summary>A clear resets the refresh price at the Hiring Hall; optional so tests can build this without it.</summary>
    private readonly HiringService? _hiring;

    /// <summary>Counts the clear and the kills toward the player's quests. Optional so tests can leave it out.</summary>
    private readonly QuestService? _quests;

    /// <summary>Records a rift's wins and seals it (Invasions spec, phase 3). Optional so tests can leave it out.</summary>
    private readonly RiftService? _rifts;

    /// <summary>Wanted champions (Active Content A). Optional so tests can leave it out.</summary>
    private readonly BountyService? _bounties;

    /// <summary>Treasure maps and their caches (Active Content D). Optional so tests can leave it out.</summary>
    private readonly TreasureMapService? _maps;

    /// <summary>The Sovereign Beyond, the realm's own foe (riftborn-world §9). Optional so tests can leave it out.</summary>
    private readonly SovereignService? _sovereign;
    private readonly IHubContext<GameHub>? _hub;

    private readonly RiftSettings _riftSettings;

    private readonly RegionTendingService? _tending;

    /// <summary>What becomes of land whose holder lost to a horde at its walls (bases B8b). Optional so tests can leave it out.</summary>
    private readonly HordeReturnService? _hordes;
    private readonly FactionService? _factions;

    public WorldPveService(
        ApplicationDbContext context,
        IGameContentProvider content,
        MaterialWalletService wallet,
        GoldService gold,
        TavernService tavern,
        ILogger<WorldPveService> logger,
        ItemLedgerService items,
        FirstStepsService? firstSteps = null,
        HiringService? hiring = null,
        QuestService? quests = null,
        RiftService? rifts = null,
        BountyService? bounties = null,
        TreasureMapService? maps = null,
        RiftSettings? riftSettings = null,
        IHubContext<GameHub>? hub = null,
        RegionTendingService? tending = null,
        SovereignService? sovereign = null,
        HordeReturnService? hordes = null,
        FactionService? factions = null)
    {
        _factions = factions;
        _hordes = hordes;
        _tending = tending;
        _sovereign = sovereign;
        _hub = hub;
        _riftSettings = riftSettings ?? new RiftSettings();
        _maps = maps;
        _bounties = bounties;
        _rifts = rifts;
        _quests = quests;
        _hiring = hiring;
        _firstSteps = firstSteps;
        _items = items;
        _context = context;
        _content = content;
        _wallet = wallet;
        _gold = gold;
        _tavern = tavern;
        _logger = logger;
    }

    /// <summary>
    /// Opens a run against a PvE location. Called as the player enters combat, so a later claim has
    /// something to prove itself against.
    /// </summary>
    public async Task<(PveOutcome Outcome, Guid RunId)> BeginAsync(
        Guid gameInstanceId, string userId, PveBeginRequest request)
    {
        if (!ContractMatches(request.SharedContractVersion, out var mismatch))
            return (mismatch, Guid.Empty);

        var (refused, leg) = await CheckSiteAsync(gameInstanceId, userId, request.SiteId, request.PartyId);
        if (leg == null) return (refused, Guid.Empty);

        var run = await OpenSiteAsync(gameInstanceId, userId, leg.Resolved, leg.Fighters, leg.Company, leg.Hunt);
        _logger.LogInformation("PvE run {RunId} opened by {User} at {Site}.", run.Id, userId, request.SiteId);
        return (new PveOutcome(PveError.None), run.Id);
    }

    /// <summary>A site a player may begin with this company: everything checked, nothing written (<see cref="CheckSiteAsync"/>).</summary>
    internal sealed record SiteLeg(SiteResolution Resolved, PlayerParty Company, List<string> Fighters, Opening? Hunt);

    /// <summary>
    /// Whether the player may begin <paramref name="siteId"/> with this company, or with <paramref name="heroes"/> of it (co-op: only
    /// the two named go in). The solo begin's checks, shared with a fight of two (<see cref="Coop.SiteKind"/>). Reads only.
    /// </summary>
    internal async Task<(PveOutcome Outcome, SiteLeg? Leg)> CheckSiteAsync(Guid gameInstanceId, string userId, string siteId,
        Guid? partyId, IReadOnlyCollection<string>? heroes = null)
    {
        var worldRow = await _context.WorldViewGameData.AsNoTracking()
            .FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);

        if (worldRow == null)
            return (new PveOutcome(PveError.WorldNotFound, "World view data not found."), null);

        var world = JsonNode.Parse(worldRow.GameData);

        // The site is resolved by regenerating its region from the stored seed, so a client naming a
        // site the world does not actually contain is refused here rather than at claim time.
        var resolved = WorldRegionBlob.ResolveSite(world, siteId);
        if (resolved == null)
            return (new PveOutcome(PveError.LocationNotFound, "Site not found in this world."), null);

        var check = ValidatePveTarget(resolved, userId);
        if (!check.Succeeded)
            return (check, null);
        var wild = await WhyNotClaimWildAsync(gameInstanceId, userId, world, resolved);
        if (wild != null)
            return (new PveOutcome(PveError.NotPveTarget, wild), null);

        // Cleansed land is clear (bases B3b): its caves, ruins, camps and portals open only to the player's own hunt, or to trouble
        // settled on their own land (B3c).
        var (closed, hunt) = await HuntAtAsync(gameInstanceId, userId, resolved);
        if (closed != null)
            return (closed, null);

        // The rotation (SiteRotationRules): a player who has just cleared this site fights elsewhere
        // for ten minutes. Their own clear only - nobody else is locked out by it.
        var clear = await ClearOfAsync(gameInstanceId, userId, siteId);
        if (SiteRotationRules.IsLocked(clear?.LastClearedAt, DateTime.UtcNow))
        {
            var minutes = Math.Max(1, (int)Math.Ceiling((SiteRotationRules.LockedUntil(clear!.LastClearedAt) - DateTime.UtcNow).TotalMinutes));
            return (new PveOutcome(PveError.SiteLocked,
                $"You cleared this site moments ago. Fight elsewhere; it is open to you again in {minutes} min."), null);
        }

        // You fight where you stand (1.33.0): a company must have walked there, and it is who goes in.
        if (partyId == null)
            return (new PveOutcome(PveError.NoCompanyThere, "Send a company there first."), null);
        var company = await PartyService.CompanyAtAsync(_context, gameInstanceId, userId, partyId.Value, siteId);
        if (company == null)
            return (new PveOutcome(PveError.NoCompanyThere, "That company is not standing there. Send it, and fight when it arrives."), null);

        // Who is going in. A garrisoned, captive or sieging character cannot also be in a dungeon;
        // the server used to take the client's word for the party entirely.
        var fighters = MarchingArmy.ReadIds(company.CharacterIdsJson)
            .Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        if (heroes != null)
        {
            var notTwo = CoopRules.WhyNotHeroes(heroes, fighters);
            if (notTwo != null) return (new PveOutcome(PveError.FightersUnavailable, notTwo), null);
            fighters = heroes.ToList();
        }
        var why = await PartyService.WhyCannotFightAsync(_context, _logger, world, gameInstanceId, userId, fighters);
        if (why != null)
            return (new PveOutcome(PveError.FightersUnavailable, why), null);
        return (new PveOutcome(PveError.None), new SiteLeg(resolved, company, fighters, hunt));
    }

    /// <summary>
    /// Opens a run at a site of the world. Alone, the company's run, at the site's level or its hunt's. In a fight of two
    /// (<paramref name="coopFight"/>), each player's own, at the host's level (<paramref name="level"/>), its plan a pair's share
    /// (<see cref="CoopRules.Share"/>); the helper (<paramref name="guest"/>) brings no company and opens under no hunt.
    /// </summary>
    internal async Task<PveRun> OpenSiteAsync(Guid gameInstanceId, string userId, SiteResolution resolved, List<string> fighters,
        PlayerParty? company, Opening? hunt, int? level = null, Guid? coopFight = null, bool guest = false)
    {
        // One open run per player per site: re-entering replaces the previous attempt rather
        // than accumulating claimable runs, and keeps what it was going to drop.
        var started = DateTime.UtcNow;
        string siteId = resolved.Site.SiteId;
        // A hunt's run carries only a plan rolled under this same hunt (or trouble): one begun before it opened was another fight.
        // A fight of two carries from the tries of two there (a pair's share), never a solo plan, and leaves the solo run open.
        var (carried, carriedLevel) = await ReplaceOpenRunsCarryingAsync(gameInstanceId, userId, siteId, started, hunt?.OpenedAt,
            coop: coopFight != null);

        // It has gone in: what it was sent for is done.
        if (company != null) PartyService.ClearPurpose(company);

        // A carried plan keeps the level it was rolled at; a fresh one is rolled at today's. A pair fights at the host's level, and
        // keeps a plan carried from another level all the same: dropping it would be a reroll (Gate B).
        int fightLevel = level ?? (carried != null && carriedLevel.HasValue ? carriedLevel.Value : hunt?.Level ?? FightLevel(resolved));
        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LocationId = siteId,
            LocationType = (int)resolved.Site.Type,
            FighterIdsJson = MarchingArmy.WriteIds(fighters),
            StartedAt = started,
            FightLevel = fightLevel,
            CoopFightId = coopFight,
            CoopGuest = coopFight == null ? null : guest,
        };
        if (carried != null)
        {
            StoreDrops(run, carried);
        }
        else
        {
            PlanSiteDrops(run, fightLevel, resolved.Site);
            // Two players earn what one run would: each planned piece is kept on a coin, once, as the run opens.
            if (coopFight != null) StoreDrops(run, RunDropPlan.Kept(DropsOf(run) ?? new List<RunDrop>(), CoopRules.Share, Random.Shared));
        }

        _context.PveRuns.Add(run);
        await _context.SaveChangesAsync();
        return run;
    }

    /// <summary>
    /// The player gave the run up. It is closed, so it can never be claimed, and costs only what the run would have paid:
    /// nobody is Bloodied (Mike, 2026-12-21; it Bloodied everyone from 2026-10-04, which made a fall, never reported, the
    /// cheaper way out once a lost run stopped taking prisoners). Giving up an ambush or a siege assault is reported as a
    /// lost claim of its own, which keeps its own cost there.
    /// </summary>
    public async Task<(PveOutcome Outcome, PveAbandonResponse? Response)> AbandonAsync(
        Guid gameInstanceId, string userId, PveAbandonRequest request)
    {
        try
        {
            return await AbandonCoreAsync(gameInstanceId, userId, request);
        }
        catch (DbUpdateConcurrencyException race) when (race.Entries.FirstOrDefault(e => e.Entity is PveRun)?.Entity is PveRun lost)
        {
            _context.ChangeTracker.Clear();
            if (await Seasons.TurnedSinceAsync(_context, gameInstanceId, lost.StartedAt)) throw new SeasonTurnedException(gameInstanceId, race);
            // A claim settled it first (ClaimedAt is a concurrency token): it was won, so nobody is Bloodied.
            return (new PveOutcome(PveError.RunAlreadyClaimed, "That run has already been settled."), null);
        }
    }

    private async Task<(PveOutcome Outcome, PveAbandonResponse? Response)> AbandonCoreAsync(
        Guid gameInstanceId, string userId, PveAbandonRequest request)
    {
        if (!ContractMatches(request.SharedContractVersion, out var mismatch))
            return (mismatch, null);

        var run = await _context.PveRuns.FirstOrDefaultAsync(r =>
            r.Id == request.RunId && r.GameInstanceId == gameInstanceId && r.UserId == userId);
        if (run == null)
            return (new PveOutcome(PveError.RunNotFound, "No such run for this player."), null);
        if (run.ClaimedAt != null)
            return (new PveOutcome(PveError.RunAlreadyClaimed, "That run has already been settled."), null);
        // Leaving a fight of two settles the other player too (CoopService).
        if (run.CoopFightId != null)
            return (new PveOutcome(PveError.CoopFight, "That fight has two players: leave it instead."), null);

        var now = DateTime.UtcNow;
        run.ClaimedAt = now;
        run.GivenUpAt = now;   // its plan still passes to the next try (ReplaceOpenRunsCarryingAsync)

        await _context.SaveChangesAsync();
        if (TroubleRoad.IsSiteId(run.LocationId)) await LetTroubleGoAsync(gameInstanceId, userId, run);
        if (UprisingRules.RegionIdOf(run.LocationId) is { } besieged && _hordes != null && _tending != null)
            await _hordes.LostAtTheWallsAsync(gameInstanceId, userId, besieged, run.StartedAt, _tending.Clock(), request.RanOut);
        if (FactionSiegeRules.IsSiteId(run.LocationId) && _factions != null && _tending != null)
            await _factions.LostAtTheWallsAsync(gameInstanceId, run.Id, _tending.Clock(), request.RanOut);

        return (new PveOutcome(PveError.None), new PveAbandonResponse(new List<BloodiedDto>()));
    }

    /// <summary>
    /// Claims the conquest for a completed run. Returns the mutated world for the caller to persist
    /// and broadcast, so persistence stays in one place.
    ///
    /// <para>A run pays once, and whole (epic review, 2026-12-10). Every kind of claim marks its run claimed and saves
    /// it before paying anything (<see cref="TakeRunAsync"/>), and ClaimedAt is a concurrency token, so of two claims
    /// of one run sent at once the second is refused rather than paid again. The claim runs in one transaction, so a
    /// grant that fails part-way leaves the run open to claim again instead of spent and unpaid.</para>
    /// </summary>
    public async Task<(PveOutcome Outcome, PveClaimResponse? Response, JsonNode? UpdatedWorld)> ClaimAsync(
        Guid gameInstanceId, string userId, string? displayName, PveClaimRequest request)
    {
        return await RealmLock.RunAsync(_context, gameInstanceId, async realm =>
        {
            var claimed = await ClaimCoreAsync(realm, gameInstanceId, userId, displayName, request);
            claimed.Item2 = await LiftByStudiesAsync(gameInstanceId, userId, request.RunId, claimed.Item2);
            // Here and nowhere else: every kind of run is claimed through this.
            await _gold.AddExperienceAsync(gameInstanceId, userId, claimed.Item2?.Experience ?? 0);
            // Only once it is committed can anyone else read what the win did to the rift.
            if (_rifts != null && claimed.Item2?.Rift is { } rift) realm.After(() => _rifts.AnnounceAsync(rift.RiftId));
            return claimed;
        });
    }

    /// <summary>
    /// Marks <paramref name="run"/> claimed and saves at once, before anything is paid. Of two claims racing for one run,
    /// the second's save finds ClaimedAt already set (a concurrency token) and throws, which <see cref="ClaimAsync"/>
    /// turns into <see cref="PveError.RunAlreadyClaimed"/>. It must be its own save: a grant's save retries on a lost
    /// race (<see cref="Concurrency.RetryAsync{T}"/>) and would reload the run and pay anyway.
    /// </summary>
    private async Task TakeRunAsync(PveRun run, DateTime at)
    {
        run.ClaimedAt = at;
        await _context.SaveChangesAsync();
    }

    private async Task<(PveOutcome Outcome, PveClaimResponse? Response, JsonNode? UpdatedWorld)> ClaimCoreAsync(
        RealmLock realm, Guid gameInstanceId, string userId, string? displayName, PveClaimRequest request)
    {
        // The player's companies first, as their own settling takes them: two that each hold what the other wants next
        // (a purse, the goods) would have to be picked apart by the database.
        await AutoFightService.HoldCompaniesAsync(_context, gameInstanceId, userId);

        if (!ContractMatches(request.SharedContractVersion, out var mismatch))
            return (mismatch, null, null);

        var run = await _context.PveRuns.FirstOrDefaultAsync(r =>
            r.Id == request.RunId && r.GameInstanceId == gameInstanceId && r.UserId == userId);

        if (run == null)
            return (new PveOutcome(PveError.RunNotFound, "No such run for this player."), null, null);

        if (run.ClaimedAt != null)
            return (new PveOutcome(PveError.RunAlreadyClaimed, "That run has already been claimed."), null, null);

        var elapsed = DateTime.UtcNow - run.StartedAt;
        if (elapsed < MinimumRunDuration)
            return (new PveOutcome(PveError.RunTooFast, "That run completed implausibly fast."), null, null);

        if (elapsed > RunExpiry)
            return (new PveOutcome(PveError.RunNotFound, "That run has expired."), null, null);

        // A fight of two is paid only once its end is stored as won (design co-op §4): the host reports it, not the claimer. A guest
        // whose kind keeps the world the host's is paid their share there and nothing else (design coop-fights §3); the response is
        // marked, so the controller returns it before any world change.
        if (run.CoopFightId != null)
        {
            if (run.CoopOutcome != CoopOutcome.Won)
                return (new PveOutcome(PveError.CoopFight, "That fight was not won."), null, null);
            // A fight of two of no kind this server knows is never claimed as a solo one: it could take the host's world.
            if (Coop.CoopKinds.ForSite(run.LocationId) is not { } kind)
                return (new PveOutcome(PveError.CoopFight, "That fight can't be claimed here."), null, null);
            if (run.CoopGuest != false && !kind.GuestClaimsAsAlone)
            {
                await TakeRunAsync(run, DateTime.UtcNow);   // taken before the kind pays, so a claim asked again finds it claimed
                var (guestOutcome, guestResponse) = await kind.ClaimGuestAsync(new Coop.CoopCtx(_context, this, _wallet, gameInstanceId, true), run, request);
                return (guestOutcome, guestResponse == null ? null : guestResponse with { CoopHelper = true }, null);
            }
        }

        if (RiftRules.IsSiteId(run.LocationId))
        {
            var (riftOutcome, riftResponse) = await ClaimRiftAsync(gameInstanceId, userId, run, request);
            return (riftOutcome, riftResponse, null);
        }

        // A leg of the delve changes no land (earth-kingdom #3).
        if (DelveRules.IsSiteId(run.LocationId))
        {
            var (delveOutcome, delveResponse) = await ClaimDelveAsync(gameInstanceId, userId, run, request);
            return (delveOutcome, delveResponse, null);
        }

        if (RiftbornWorldRules.IsGateSite(run.LocationId))
        {
            var (gateOutcome, gateResponse) = await ClaimGateAsync(gameInstanceId, userId, run, request);
            return (gateOutcome, gateResponse, null);
        }

        // An attempt at the Sovereign is never won: what it did was reported, and paid as it ended (§9.2).
        if (SovereignRules.IsSite(run.LocationId))
            return (new PveOutcome(PveError.NotPveTarget, "An attempt at the Sovereign is settled by its reports."), null, null);

        if (RiftbornWorldRules.IsRoadPlace(run.LocationId))
        {
            var (roadOutcome, roadResponse) = await ClaimRoadAsync(gameInstanceId, userId, run, request);
            return (roadOutcome, roadResponse, null);
        }

        if (BountyRules.IsSiteId(run.LocationId))
        {
            var (bountyOutcome, bountyResponse) = await ClaimBountyAsync(gameInstanceId, userId, displayName, run, request);
            return (bountyOutcome, bountyResponse, null);
        }

        if (TreasureMapRules.IsSiteId(run.LocationId))
        {
            var (cacheOutcome, cacheResponse) = await ClaimCacheAsync(gameInstanceId, userId, run, request);
            return (cacheOutcome, cacheResponse, null);
        }

        // Nor does the Warlord of the Marches: his camp is on land that is the player's already.
        if (MarchesRules.IsSiteId(run.LocationId))
        {
            var (marchesOutcome, marchesResponse) = await ClaimMarchesAsync(gameInstanceId, userId, run, request);
            return (marchesOutcome, marchesResponse, null);
        }

        if (HordeRules.IsSiteId(run.LocationId))
            return await ClaimHordeAsync(realm, gameInstanceId, userId, run, request);
        if (HordeRules.IsPackSiteId(run.LocationId))
            return await ClaimPackAsync(realm, gameInstanceId, userId, run, request);
        if (TroubleRoad.IsSiteId(run.LocationId))
            return await ClaimTroubleAsync(realm, gameInstanceId, userId, run, request);
        if (UprisingRules.IsSiteId(run.LocationId))
            return await ClaimUprisingAsync(realm, gameInstanceId, userId, run, request);
        if (FactionSiegeRules.IsSiteId(run.LocationId))
            return await ClaimFactionSiegeAsync(realm, gameInstanceId, userId, run, request);

        var world = await realm.LoadMapAsync();
        if (world == null)
            return (new PveOutcome(PveError.WorldNotFound, "World view data not found."), null, null);

        // The land first, so this claim and a guard are never both paid for one trouble. Saved whatever becomes of the claim.
        if (_tending != null && WorldRegionBlob.IsBasesWorld(world)
            && await _tending.SettleOwnerAsync(gameInstanceId, userId, world, _tending.Clock())) await realm.SaveMapAsync(_hub);

        var resolved = WorldRegionBlob.ResolveSite(world, run.LocationId);
        if (resolved == null)
        {
            // The region is gone, or the world was regenerated under this player's feet. Close the
            // run so it cannot be held open and replayed if that site id ever comes back.
            run.ClaimedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            return (new PveOutcome(PveError.LocationNotFound, "That site no longer exists."), null, null);
        }

        // Re-validate against the live world, not against what was true when the run started —
        // another player may have cleared the site or taken the region in the meantime.
        var check = ValidatePveTarget(resolved, userId);
        if (!check.Succeeded)
            return (check, null, null);

        // A hunt's place is still open to them, and under the hunt the run began in (bases B3b): one dropped, or taken
        // again after this run began, pays nothing here.
        var (closed, hunt) = await HuntAtAsync(gameInstanceId, userId, resolved);
        // Begun while the horde still held the land (open to everyone) and won after it was cleansed: still paid.
        if (closed != null && resolved.Region.Horde is { ReclaimedAtUtcTicks: > 0 } horde && run.StartedAt.Ticks < horde.ReclaimedAtUtcTicks)
            closed = null;
        if (closed == null && hunt?.OpenedAt > run.StartedAt)
            closed = new PveOutcome(PveError.SiteClosed, hunt.Trouble != null
                ? "That trouble came after this fight began."
                : "That hunt was taken after this fight began.");
        if (closed != null)
        {
            run.ClaimedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            return (closed, null, null);
        }

        var outcome = ConquestResolver.ResolveOnPlayerVictory(resolved.Site.Type);

        if (outcome == ConquestOutcome.None)
            return (new PveOutcome(PveError.NoConquestEffect, "Winning here has no conquest effect."), null, null);

        // A wild keep's claim ends on a boss whatever the tier (ClickUp 18): priced, and counted, as one. Read before the
        // capture below makes the land someone's.
        bool claimBoss = SiteClaimEndsOnBoss(resolved);

        // Wild land (phase 2a-ii): the border and the stewards hold at the claim too; the world may have moved on.
        // The roster check was made when the fight began: the heroes who won it are the ones who could steward.
        string? notWild = outcome == ConquestOutcome.CaptureForPlayer
            ? StewardRules.WhyNotClaim(resolved.Region, userId, WorldRegionBlob.ReadAllRegions(world), nowUtc: DateTime.UtcNow)
            : null;
        if (notWild != null)
            return (new PveOutcome(PveError.NotPveTarget, notWild), null, null);

        // One clear per rotation (Gate B, coop-fights #8): a run begun before this player's last clear here is another try at a
        // fight already won. A fight of two leaves a solo run open beside it, so two could otherwise be claimed for one clear.
        if (outcome == ConquestOutcome.RemoveLocation
            && (await ClearOfAsync(gameInstanceId, userId, run.LocationId))?.LastClearedAt is { } lastClear && lastClear > run.StartedAt)
        {
            await TakeRunAsync(run, DateTime.UtcNow);
            return (new PveOutcome(PveError.SiteLocked, "You cleared this site after this fight began."), null, null);
        }

        // Every check has passed: the run is taken before anything else is written. A second claim racing this one must
        // meet the run first (refused, RunAlreadyClaimed), not the site-clear row below (a duplicate key, a 500).
        await TakeRunAsync(run, DateTime.UtcNow);

        switch (outcome)
        {
            case ConquestOutcome.CaptureForPlayer:
            {
                // Taking the keep takes the region: regions are what a player owns.
                bool wildClaim = StewardRules.IsWildClaim(resolved.Region);
                WorldRegionBlob.CaptureRegion(resolved.RegionNode, userId, displayName);
                // Claimed from the wild beyond the seat's ring: it needs a steward at its keep (row P2-10).
                if (wildClaim && StewardRules.WouldNeedSteward(resolved.Region, userId, WorldRegionBlob.ReadAllRegions(world)))
                    WorldRegionBlob.NeedSteward(resolved.RegionNode, true);
                break;
            }
            case ConquestOutcome.RemoveLocation:
                // A cleared dungeon or portal is no longer written into the shared world: the clear
                // is this player's alone (SiteRotationRules), recorded below.
                break;
        }

        // The rotation. A clear locks its clearer out for ten minutes, and shapes the realm (resolve,
        // a recruit, refresh resets, season points) once per player per site every two hours.
        // Experience, gold, gear and materials are paid on every clear.
        bool worldRewards = true;
        DateTime? lockedUntil = null, worldRewardsBackAt = null;
        if (outcome == ConquestOutcome.RemoveLocation)
        {
            var now = DateTime.UtcNow;
            var clear = await ClearOfAsync(gameInstanceId, userId, run.LocationId);
            if (clear == null)
            {
                clear = new PlayerSiteClear { GameInstanceId = gameInstanceId, UserId = userId, SiteId = run.LocationId };
                _context.PlayerSiteClears.Add(clear);
            }
            worldRewards = SiteRotationRules.WorldRewardsDue(clear.WorldRewardsAt, now);
            clear.LastClearedAt = now;
            if (worldRewards) clear.WorldRewardsAt = now;
            lockedUntil = SiteRotationRules.LockedUntil(clear.LastClearedAt);
            worldRewardsBackAt = SiteRotationRules.WorldRewardsBackAt(clear.WorldRewardsAt);
            // A hunt closes when it is cleared: its slot fills again later. Saved with the claim.
            if (hunt?.Hunt != null) await HuntService.ClearedAsync(_context, gameInstanceId, userId, resolved.Region, run.LocationId, now);
            // Trouble beaten goes, from its row and the map, and the region's unrest begins to ease (B3c). Saved with the claim.
            if (hunt?.Trouble != null && _tending != null)
                await _tending.BeatenAsync(gameInstanceId, userId, world, resolved.Region.RegionId, run.LocationId, run.StartedAt, now);
        }

        // Clearing a hostile site inside your own region steadies it. This is the defender's half of
        // raiding: a rival wears a region's resolve down from outside, and the owner answers by going
        // into the region and dealing with what is under it. Without this, being raided has no reply
        // — which is why the own-region PvE fix had to land before raiding could.
        int resolveRestored = 0;
        if (worldRewards && resolved.Region.IsOwnedByPlayer(userId))
        {
            // A Chaplain steward builds it back faster (Reclaiming phase 4).
            resolveRestored = StewardBonusRules.RaiseGain(resolved.Region, RegionResolveRules.RestoredByClearing(resolved.Site.Type));
            if (resolveRestored > 0)
            {
                int before = resolved.Region.Resolve;
                int after = WorldRegionBlob.SetResolve(
                    resolved.RegionNode, RegionResolveRules.Apply(before, resolveRestored));

                // Report what was actually restored, which is less than the roll near full morale.
                resolveRestored = after - before;
            }
        }

        // Rewards are rolled here, from the site, rather than accepted from the client. A
        // self-reported total is unbounded, and fabricated XP/gear inflates the same persisted roster
        // that PvP power is computed from.
        // Gear and materials are the run's plan, rolled when it opened, up to the kills made (ClickUp 32): what fell is
        // what is kept. So the pricing here rolls no gear of its own.
        // The level it was begun at: the Riftborn may have taken or lost the region since (epic review).
        int fightLevel = run.FightLevel ?? FightLevel(resolved);
        var rewards = RunRewardCalculator.Calculate(
            fightLevel,
            resolved.Site.Tier,
            _content.RunTuning,
            null,
            Random.Shared,
            site: resolved.Site.Type,
            forceBoss: claimBoss);

        // Materials are the Tavern's currency, so they are granted here and held server-side rather
        // than written by the client into its own save.
        var (dropped, materials) = DropsForClaim(run, request.KillCount,
            RunRewardCalculator.PlannedEnemies(resolved.Site.Tier, _content.RunTuning, resolved.Site.Type, claimBoss),
            fightLevel, resolved.Site.Tier, resolved.Site.Type);
        rewards.Items = dropped;

        // A Plague of Rats in the hour the run began: a cave or ruin held more, and pays more (Active Content C).
        double rats = RegionConditionRules.ClearPayFactor(RegionConditionRules.At(gameInstanceId.ToString(),
            resolved.Region.RegionId, run.StartedAt, WorldRegionBlob.ReadAllRegions(world)), resolved.Site.Type);
        if (rats != 1.0)
            foreach (var grant in materials) grant.Quantity = (int)Math.Round(grant.Quantity * rats);

        // The realm's boon: today's goal reached, gold from clears is a tenth more until the day turns (Active Content B).
        bool realmBoon = await RealmGoalService.BoonOnAsync(_context, gameInstanceId, DateTime.UtcNow);
        // The same factors the fight was shown at its start (PayOfAsync).
        ApplySiteFactors(rewards, rats, realmBoon);
        // The host of a fight of two: as alone, at a pair's share (the plan was halved as the run opened).
        if (run.CoopFightId != null)
        {
            rewards.Experience = CoopRules.ExperienceFor(rewards.Experience);
            rewards.Gold = CoopRules.GoldFor(rewards.Gold);
        }

        await _wallet.GrantAsync(gameInstanceId, userId, materials, $"pve-claim run={run.Id}");

        // Every item rolled is recorded, so the save that carries it home is believed - and a save
        // carrying anything else is not (ItemLedgerService).
        await _items.GrantAsync(gameInstanceId, userId, rewards.Items, $"pve-claim run={run.Id}");

        // Gold is paid as one figure at the end rather than dropped during the fight, so the client
        // never holds a coin it could have minted. GrantAsync settles the purse first, which means
        // the balance it returns already includes whatever the players land earned mid-run.
        long goldBalance = await _gold.GrantAsync(
            gameInstanceId, userId, rewards.Gold, $"pve-claim run={run.Id}");

        // Clearing a dungeon brings somebody new to the Tavern - one recruit, into a free seat. It
        // does NOT replace the board: farming the materials to afford a recruit used to be the very
        // thing that took that recruit away, which made saving up self-defeating. The tier still
        // raises the rarity odds and the region's biome still nudges the affinity, so where you
        // cleared shows up in who walks in. Design doc 05 §4.
        if (TavernRules.BringsARecruit(resolved.Site.Type))
        {
            // A recruit and the refresh resets are realm rewards: once per site every two hours,
            // or a ten-minute loop would fill the Tavern and keep both refreshes at their base price.
            if (worldRewards)
            {
                await _tavern.BringARecruitAsync(
                    gameInstanceId, userId, resolved.Site.Tier, resolved.Region.Biome,
                    $"pve-claim run={run.Id} site={run.LocationId}");
                if (_hiring != null) await _hiring.ResetRefreshAsync(gameInstanceId, userId);
            }

            // The same sites count for First Steps' "clear a dungeon" (a dungeon or a portal).
            if (_firstSteps != null) await _firstSteps.RecordAsync(gameInstanceId, userId, FirstStepsRules.Clear);
        }

        // Quests: the clear of a fightable site, and the kills the client reports, held to the fight.
        if (_quests != null)
        {
            await _quests.RecordAsync(gameInstanceId, userId, new QuestDeed
            {
                RegionId = resolved.Region.RegionId,
                ClearedSiteId = resolved.Site.IsFightable ? run.LocationId : null,
                Kills = new Dictionary<string, int>(_quests.ClampKills(
                    request.Kills, resolved.Region.Biome, resolved.Site.Tier, resolved.Site.Type,
                    FactionCatalog.PeopleHolderOf(resolved.Region)))
            });
        }

        _logger.LogInformation(
            "PvE conquest {Outcome} at {Site} by {User} (run {RunId}, {Seconds:F0}s) — {Xp} XP, {Items} item(s), {Materials} material(s).",
            outcome, run.LocationId, userId, run.Id, elapsed.TotalSeconds, rewards.Experience, rewards.Items.Count,
            materials.Sum(m => m.Quantity));

        // A dungeon's boss, now and then a portal, may have carried a treasure map (Active Content D).
        TreasureMapView? foundMap = null;
        if (_maps != null && resolved.Site.IsFightable)
            foundMap = await _maps.TryFindAsync(gameInstanceId, userId, resolved.Site.Type, run.LocationId, Random.Shared.NextDouble(), world);

        var response = new PveClaimResponse(
            run.LocationId, outcome.ToString(), rewards.Experience, rewards.Items, resolveRestored, materials,
            rewards.Gold, goldBalance, worldRewards, lockedUntil, worldRewardsBackAt, RealmBoon: realmBoon, FoundMap: foundMap);

        return (new PveOutcome(PveError.None), response, world);
    }

    /// <summary>
    /// A site is a legitimate PvE target when the player is not being handed a rival's territory,
    /// and the site itself has combat to offer. (Whether this player has just cleared it is the
    /// lockout's question, asked in <see cref="BeginAsync"/>.)
    ///
    /// <para>A <b>rival's</b> region is a PvP target and must go through the PvP endpoint, which
    /// resolves a contested fight rather than handing over a capture on the attacker's say-so.</para>
    ///
    /// <para>Your <b>own</b> region is not. Holding a region does not clear the dungeons inside it,
    /// and clearing them is a loop the design leans on — it is how resolve is restored. Rejecting
    /// every site in an owned region shut that off entirely: a player who took a region could never
    /// fight in it again.</para>
    /// </summary>
    /// <summary>
    /// Why this player may not fight for a cleansed wild keep (Reclaiming phase 2a-ii), or null: the land must border
    /// theirs, none of their land may be unruly, and land beyond their seat's ring needs a hero free and strong enough
    /// to steward it (not stationed, held or in a siege army).
    /// </summary>
    private async Task<string?> WhyNotClaimWildAsync(Guid gameInstanceId, string userId, JsonNode? world, SiteResolution resolved)
    {
        if (resolved.Site.Type != LocationType.Castle || !StewardRules.IsWildClaim(resolved.Region)) return null;
        var regions = WorldRegionBlob.ReadAllRegions(world);
        int? best = null;
        if (StewardRules.WouldNeedSteward(resolved.Region, userId, regions))
        {
            var save = await MarchingArmy.LoadPlayerSaveAsync(_context, _logger, gameInstanceId, userId);
            // In a bases realm the steward is one of the company that will guard it: one that guards nothing now (bases B3d).
            var free = WorldRuleSets.IsBases(resolved.Region)
                ? (await _context.PlayerParties.AsNoTracking().Where(p => p.GameInstanceId == gameInstanceId && p.UserId == userId
                    && !(p.AutoMode && p.AutoOrder == AutoOrder.Guard)).Select(p => p.CharacterIdsJson).ToListAsync())
                    .SelectMany(MarchingArmy.ReadIds).ToHashSet(StringComparer.Ordinal)
                : null;
            var committed = WorldRegionBlob.CollectCommittedCharacterIds(world, userId);
            committed.UnionWith(await MarchingArmy.SiegeLockedIdsAsync(_context, gameInstanceId, userId));
            best = save?.Characters?
                .Where(c => c?.Id != null && !committed.Contains(c.Id) && (free == null || free.Contains(c.Id)))
                .Select(c => (int)Math.Max(1, c.Level))
                .DefaultIfEmpty(0).Max() ?? 0;
        }
        return StewardRules.WhyNotClaim(resolved.Region, userId, regions, best, DateTime.UtcNow);
    }

    private static PveOutcome ValidatePveTarget(SiteResolution resolved, string userId)
    {
        var region = resolved.Region;

        if (region.Ownership == LocationOwnership.Player && !string.IsNullOrEmpty(region.OwnerUserId))
        {
            if (!string.Equals(region.OwnerUserId, userId, StringComparison.Ordinal))
                return new PveOutcome(PveError.NotPveTarget, "That region belongs to another player — lay siege to it instead.");

            // In your own region only the hostile sites are still a fight. The keep and the
            // settlements are yours along with the ground they stand on; the dungeons and portals
            // are not, and never become so — holding the region does not empty them.
            if (!resolved.Site.IsFightable)
                return new PveOutcome(PveError.NotPveTarget, "That site is already yours.");
        }

        // A site that isn't there to be fought: a bases village still under the horde, or the keep and village the wild
        // middle of a bases world never has (bases §3). Begin and claim both pass here.
        if (!HordeRules.IsStanding(region, resolved.Site))
            return new PveOutcome(PveError.LocationNotFound, "There is nothing there to fight.");
        // Nobody holds the middle, whatever a fight there would win (bases §3). A backstop: the middle's keep already does
        // not stand (above), and no other place there captures today; a new capturing site kind would still be refused.
        if (FactionBaseRules.WhyNotFought(region, resolved.Site.Type) is { } besiege)
            return new PveOutcome(PveError.NotPveTarget, besiege);
        if (ConquestResolver.ResolveOnPlayerVictory(resolved.Site.Type) == ConquestOutcome.CaptureForPlayer &&
            WorldRuleSets.WhyUninhabitable(region) is { } wild)
            return new PveOutcome(PveError.NotPveTarget, wild);

        // Overrun land (Reclaiming): a site the horde holds is freed first, with its horde fight.
        // Wild land (phase 2, row P2-6): every site and the keep wait until the region is cleansed.
        if (HordeRules.KeepLocked(region, resolved.Site))
            return new PveOutcome(PveError.NotPveTarget, HordeRules.KeepHeld);
        // A sharer (2 warbands broken there) may fight a wild region's caves, camps and ruins before its warlord falls.
        if (HordeRules.IsHeldFor(region, resolved.Site, userId))
            return new PveOutcome(PveError.NotPveTarget, HordeRules.IsWild(region) ? HordeRules.WildSiteHeld : HordeRules.SiteHeld);

        if (ConquestResolver.ResolveOnPlayerVictory(resolved.Site.Type) == ConquestOutcome.None)
            return new PveOutcome(PveError.NotPveTarget, "That site has no combat to complete.");

        // A site is never spent for the realm any more: whether this player may fight it again is
        // their own clear's lockout (SiteRotationRules), checked in BeginAsync.
        return new PveOutcome(PveError.None);
    }

    /// <summary>This player's last clear of a site, or null if they have never cleared it.</summary>
    private Task<PlayerSiteClear?> ClearOfAsync(Guid gameInstanceId, string userId, string siteId) =>
        _context.PlayerSiteClears.FirstOrDefaultAsync(c =>
            c.GameInstanceId == gameInstanceId && c.UserId == userId && c.SiteId == siteId);

    /// <summary>
    /// Every site this player has cleared that is still locked to them or not yet shaping the realm
    /// again, for the region view to draw.
    /// </summary>
    public async Task<SiteClearsResponse> ClearsAsync(Guid gameInstanceId, string userId)
    {
        var now = DateTime.UtcNow;
        var since = now - SiteRotationRules.WorldRewardWindow - SiteRotationRules.Lockout;
        var rows = await _context.PlayerSiteClears
            .Where(c => c.GameInstanceId == gameInstanceId && c.UserId == userId
                        && (c.LastClearedAt > since || (c.WorldRewardsAt != null && c.WorldRewardsAt > since)))
            .ToListAsync();

        var clears = rows
            .Select(c => RiftRules.IsSiteId(c.SiteId)
                ? new SiteClearDto(c.SiteId, RiftRules.LockedUntil(c.LastClearedAt), DateTime.MinValue)
                : new SiteClearDto(c.SiteId,
                    SiteRotationRules.LockedUntil(c.LastClearedAt),
                    SiteRotationRules.WorldRewardsBackAt(c.WorldRewardsAt)))
            .Where(c => c.LockedUntil > now || c.WorldRewardsBackAt > now)
            .OrderBy(c => c.SiteId, StringComparer.Ordinal)
            .ToList();
        return new SiteClearsResponse(clears, now);
    }

    // ---------------------------------------------------------------------
    // Rift sites (Invasions spec §5.3, R3, R6 phase 3)
    // ---------------------------------------------------------------------

    /// <summary>
    /// Opens a run at a rift site (<c>rift:{riftId}:{index}</c>). The rift must be open (or invading);
    /// a Lesser Rift is its region's owner's alone (R4); the player's own lockout
    /// (<see cref="RiftRules.SiteLockout"/>) must have passed; and a company must be at rest somewhere in the rift's
    /// region. Returns the encounter, so the client fights what the claim will pay for. A Great Rift's fight may be
    /// empowered (<see cref="RiftEmpowerRules"/>): its Dark crystals are spent here, after every other check.
    /// </summary>
    public async Task<(PveOutcome Outcome, Guid RunId, RiftEncounterDto? Encounter)> BeginRiftAsync(
        Guid gameInstanceId, string userId, PveBeginRequest request)
    {
        if (!ContractMatches(request.SharedContractVersion, out var mismatch))
            return (mismatch, Guid.Empty, null);

        var (rift, index, refusal) = await RiftSiteAsync(gameInstanceId, request.SiteId);
        if (rift == null) return (refusal!, Guid.Empty, null);

        // The site's one true id from here on: "rift:{ID}:00" reads as the same site, and the rest, the open run and its
        // drops are all kept under the id, so another spelling would have had a set of its own.
        request = request with { SiteId = RiftRules.SiteId(rift.Id.ToString(), index) };

        // The same attempt asked for again (its answer was lost on the way): the run it opened, and nothing more to pay. Before
        // any other check, or a rift closing in between would refuse it and leave what was paid with a run nobody knows of.
        var resent = await SameAttemptAsync(gameInstanceId, userId, request);
        if (resent != null)
        {
            var paidRow = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
            var paidRegion = paidRow == null ? null : WorldRegionBlob.FindRegion(JsonNode.Parse(paidRow.GameData), rift.RegionId);
            if (paidRegion != null)
                return (new PveOutcome(PveError.None), resent.Id,
                    EncounterOf(rift, index, WorldRegionBlob.ReadRegion(paidRegion)) with { Empower = request.Empower });
        }

        // A Great Rift's end is the clock's, not the sweep's that marks it a little later: a fight begun in time earns its chest.
        var now = DateTime.UtcNow;
        if (!RiftRules.CanFight(rift.Stage) || (rift.Kind == RiftKind.Great && now >= rift.ClosesAt))
            return (new PveOutcome(PveError.NotPveTarget, rift.Stage == RiftStage.Omen
                ? "The rift has not opened yet."
                : "That rift is closed."), Guid.Empty, null);

        if (!RiftEmpowerRules.IsValid(rift.Kind, request.Empower))
            return (new PveOutcome(PveError.NotPveTarget, rift.Kind == RiftKind.Great
                ? $"A Great Rift's fight can be empowered up to {RiftEmpowerRules.MaxLevel}."
                : "Only a Great Rift's fight can be empowered."), Guid.Empty, null);

        var clear = await ClearOfAsync(gameInstanceId, userId, request.SiteId);
        if (now < RiftRules.LockedUntil(clear?.LastClearedAt))
        {
            var minutes = Math.Max(1, (int)Math.Ceiling((RiftRules.LockedUntil(clear!.LastClearedAt) - now).TotalMinutes));
            return (new PveOutcome(PveError.SiteLocked,
                $"You fought here moments ago. Try another of the rift's sites; this one is open to you again in {minutes} min."),
                Guid.Empty, null);
        }

        var worldRow = await _context.WorldViewGameData.AsNoTracking()
            .FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        if (worldRow == null)
            return (new PveOutcome(PveError.WorldNotFound, "World view data not found."), Guid.Empty, null);
        var world = JsonNode.Parse(worldRow.GameData);
        var regionNode = WorldRegionBlob.FindRegion(world, rift.RegionId);
        if (regionNode == null)
            return (new PveOutcome(PveError.LocationNotFound, "The rift's region is gone."), Guid.Empty, null);
        var region = WorldRegionBlob.ReadRegion(regionNode);

        // A Great Rift's places are won in order, over as many rifts as it takes (long-road §4.4).
        if (rift.Kind == RiftKind.Great && index > 0)
        {
            var won = await RiftService.GreatPlacesWonAsync(_context, gameInstanceId, rift.SeasonNumber, userId,
                WorldRegionBlob.ReadAllRegions(world), rift.Id);
            if (!RiftRules.MayEnter(rift.Kind, index, won))
                return (new PveOutcome(PveError.NotPveTarget,
                    "A Great Rift's places are won in order: the Breach, then the Hollow, then the Heart."), Guid.Empty, null);
        }

        // A Lesser Rift is its land's lord's to close (R4), and goes with the land: whoever holds the region now.
        // Land no player holds leaves it with its last lord. While someone holds its contract, it is theirs (R7).
        if (rift.Kind == RiftKind.Lesser)
        {
            string? lord = region.Ownership == LocationOwnership.Player && !string.IsNullOrEmpty(region.OwnerUserId)
                ? region.OwnerUserId : rift.TargetUserId;
            var contract = await RiftService.LiveContractAsync(_context, rift.Id);
            string? holder = contract?.Status == RiftContractStatus.Taken ? contract.HolderUserId : null;
            if (!RiftRules.MayCloseLesser(userId, lord, holder, contract?.HeldUntil, now))
            {
                bool heldByOther = holder != null && RiftRules.IsHeld(contract!.Status, contract.HeldUntil, now);
                return (new PveOutcome(PveError.NotPveTarget, heldByOther
                    ? "Someone holds this rift's contract: it is theirs to close until their hold runs out."
                    : "Only the lord of this land, or whoever holds its contract, can close this rift."), Guid.Empty, null);
            }
        }

        if (request.PartyId == null)
            return (new PveOutcome(PveError.NoCompanyThere, "Send a company into the region first."), Guid.Empty, null);
        var company = await PartyService.CompanyInRegionAsync(_context, gameInstanceId, userId, request.PartyId.Value, rift.RegionId);
        if (company == null)
            return (new PveOutcome(PveError.NoCompanyThere,
                "That company is not at rest in the rift's region. Send it there, and fight when it arrives."), Guid.Empty, null);

        var fighters = MarchingArmy.ReadIds(company.CharacterIdsJson)
            .Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        var why = await PartyService.WhyCannotFightAsync(_context, _logger, world, gameInstanceId, userId, fighters);
        if (why != null)
            return (new PveOutcome(PveError.FightersUnavailable, why), Guid.Empty, null);

        var encounter = EncounterOf(rift, index, region) with { Empower = request.Empower };

        // Empowering is paid after every other check and before anything else is written: a refusal still commits, and the
        // spend saves whatever the context holds, so an open run must not be waiting to be removed (as the delve's Glimmer).
        var (paid, tooLittle) = await SpendOnEmpowerAsync(gameInstanceId, userId, request);
        if (tooLittle != null) return (tooLittle, Guid.Empty, null);

        // Starting again keeps the open attempt's drops, its boosted piece with them (ReplaceOpenRunsAsync).
        var carried = await ReplaceOpenRunsAsync(gameInstanceId, userId, request.SiteId, now);

        // It has gone in: what it was sent for is done.
        PartyService.ClearPurpose(company);

        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LocationId = request.SiteId,
            LocationType = (int)RiftRules.SiteType,
            FighterIdsJson = MarchingArmy.WriteIds(fighters),
            StartedAt = now,
            AttemptKey = request.AttemptKey,
            RiftEmpower = request.Empower > 0 ? request.Empower : null,
            RiftEmpowerPaidJson = paid == null ? null : JsonSerializer.Serialize(paid, DropJson),
        };
        var plan = carried ?? PlanRiftDrops(run, rift.Kind, index, encounter);
        // What every empower level would add, each marked with the level it needs: stored whole, so the same drops wait whatever
        // level the next try is at. A plan carried from before 2.19.0 has none yet.
        if (rift.Kind == RiftKind.Great && plan.All(d => d.Empower == 0))
            plan.AddRange(RiftLoot.RollEmpowered(encounter.Level,
                RunRewardCalculator.PlannedEnemies(encounter.Tier, _content.RunTuning, RiftRules.SiteType),
                _content.DroppableItems, Random.Shared));
        StoreDrops(run, plan);
        _context.PveRuns.Add(run);
        await _context.SaveChangesAsync();

        _logger.LogInformation("Rift run {RunId} opened by {User} at {Site} (tier {Tier}, {Donor}, {Mutators}, empower {Empower}).",
            run.Id, userId, request.SiteId, encounter.Tier, encounter.DonorBiome, string.Join("+", encounter.Mutators), request.Empower);
        return (new PveOutcome(PveError.None), run.Id, encounter);
    }

    /// <summary>
    /// What a rift fight drops, decided as it opens (ClickUp 32, phase 2): the fight shows these and the claim grants them. A
    /// rift adds its own (rift-fights §7): a drop one rarity up and Rift Shards.
    /// </summary>
    private List<RunDrop> PlanRiftDrops(PveRun run, RiftKind kind, int index, RiftEncounterDto encounter)
    {
        var plan = PlanDrops(run, encounter.Level, encounter.Tier, RiftRules.SiteType);
        plan.AddRange(RiftLoot.Roll(kind, index, encounter.Level,
            RunRewardCalculator.PlannedEnemies(encounter.Tier, _content.RunTuning, RiftRules.SiteType),
            WavePlan.Waves(_content.RunTuning, encounter.Tier), _content.DroppableItems, Random.Shared));
        return plan;
    }

    /// <summary>The open run this attempt's key already opened at this site and level, or null.</summary>
    private async Task<PveRun?> SameAttemptAsync(Guid gameInstanceId, string userId, PveBeginRequest request)
    {
        if (string.IsNullOrEmpty(request.AttemptKey)) return null;
        var since = DateTime.UtcNow - RunExpiry;
        var run = await _context.PveRuns.AsNoTracking().FirstOrDefaultAsync(r =>
            r.GameInstanceId == gameInstanceId && r.UserId == userId && r.LocationId == request.SiteId
            && r.ClaimedAt == null && r.AttemptKey == request.AttemptKey && r.StartedAt >= since);
        return run != null && (run.RiftEmpower ?? 0) == request.Empower ? run : null;
    }

    /// <summary>Spends the Dark crystals a rift fight's empower level costs. What was paid (null for a plain fight), or why not.</summary>
    private async Task<(List<MaterialGrant>? Paid, PveOutcome? Refusal)> SpendOnEmpowerAsync(
        Guid gameInstanceId, string userId, PveBeginRequest request)
    {
        if (request.Empower <= 0) return (null, null);

        var held = await _wallet.ReadAsync(gameInstanceId, userId);
        long Of(string crystal) => held.FirstOrDefault(m => m.MaterialName == crystal)?.Quantity ?? 0;
        long minor = Of(RiftEmpowerRules.MinorCrystal), major = Of(RiftEmpowerRules.MajorCrystal), perfect = Of(RiftEmpowerRules.PerfectCrystal);

        var payment = RiftEmpowerRules.Payment(request.Empower, minor, major, perfect);
        if (payment == null)
            return (null, new PveOutcome(PveError.NotEnoughMaterials, RiftEmpowerRules.WhyShort(request.Empower, minor, major, perfect)));

        var spent = await _wallet.SpendAsync(gameInstanceId, userId, payment, $"rift-empower level={request.Empower} site={request.SiteId}");
        return spent.Succeeded
            ? (payment, null)
            : (null, new PveOutcome(PveError.NotEnoughMaterials, spent.Message));
    }

    /// <summary>
    /// Hands back the Dark crystals a run was empowered with, when its rift is gone from the realm and the win can't be paid
    /// at all. Only after the run is taken (<c>TakeRunAsync</c>), so one run never pays back twice.
    /// </summary>
    private async Task ReturnEmpowerAsync(Guid gameInstanceId, string userId, PveRun run)
    {
        if (string.IsNullOrEmpty(run.RiftEmpowerPaidJson)) return;
        var paid = JsonSerializer.Deserialize<List<MaterialGrant>>(run.RiftEmpowerPaidJson, DropJson);
        if (paid == null || paid.Count == 0) return;
        await _wallet.GrantAsync(gameInstanceId, userId, paid, $"rift-empower-return run={run.Id}");
    }

    /// <summary>
    /// Whether a world place is open to this player (<see cref="UnrestRules.IsOpen"/>), and what opened it: their open hunt there, or
    /// trouble settled on their own land (bases B3c). The outcome is null when it is open; the opening is null when the place is open
    /// anyway (not bases land, or overrun). The claim checks the opening came before its run (<see cref="Opening.OpenedAt"/>).
    /// </summary>
    private async Task<(PveOutcome? Closed, Opening? Hunt)> HuntAtAsync(Guid gameInstanceId, string userId, SiteResolution resolved)
    {
        if (!WorldRuleSets.IsBases(resolved.Region) || !resolved.Site.IsFightable) return (null, null);
        var hunt = HordeRules.IsOverrun(resolved.Region)
            ? null
            : await HuntService.OpenHuntAtAsync(_context, gameInstanceId, userId, resolved.Region, resolved.Site.SiteId);
        var open = hunt == null ? new HashSet<string>() : new HashSet<string> { hunt.SiteId! };
        var now = DateTime.UtcNow;
        if (!UnrestRules.IsOpen(resolved.Region, resolved.Site, userId, open, now))
        {
            // Trouble on someone else's land is theirs to deal with.
            bool theirs = TroubleRules.SettledAt(resolved.Region, resolved.Site.SiteId, now) != null;
            return (new PveOutcome(PveError.SiteClosed, theirs
                ? "Only the land's owner may fight it."
                : "This land is clear. Take a hunt from its village to open this place."), null);
        }
        if (hunt != null) return (null, new Opening(hunt, null));
        var trouble = HordeRules.IsOverrun(resolved.Region) ? null : TroubleRules.SettledAt(resolved.Region, resolved.Site.SiteId, now);
        return (null, trouble == null ? null : new Opening(null, trouble));
    }

    /// <summary>What opened a cleansed place to a player: a hunt or a trouble (bases B3b, B3c).</summary>
    internal sealed record Opening(RegionHunt? Hunt, TroubleStanding? Trouble)
    {
        public int? Level => Hunt?.Level ?? Trouble?.Level;

        /// <summary>When it opened: the hunt taken, the trouble settled.</summary>
        public DateTime? OpenedAt => Hunt?.OpenedAt ?? (Trouble == null ? null : new DateTime(Trouble.SettlesAtUtcTicks, DateTimeKind.Utc));
    }

    /// <summary>The level a run under a hunt is fought at (bases B3b), for the client to spawn at; null for any other run.</summary>
    public async Task<int?> HuntLevelOfAsync(Guid runId)
    {
        var run = await _context.PveRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId);
        if (run == null) return null;
        var map = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == run.GameInstanceId);
        var resolved = map == null ? null : WorldRegionBlob.ResolveSite(JsonNode.Parse(map.GameData), run.LocationId);
        if (resolved == null) return null;
        var (_, hunt) = await HuntAtAsync(run.GameInstanceId, run.UserId, resolved);
        return hunt == null ? null : run.FightLevel;
    }

    /// <summary>The level a hunt's place is fought at for this player, or its own fight level (<see cref="FightLevel"/>).</summary>
    public async Task<int> FightLevelForAsync(Guid gameInstanceId, string userId, SiteResolution resolved)
    {
        var (_, hunt) = await HuntAtAsync(gameInstanceId, userId, resolved);
        return hunt?.Level ?? FightLevel(resolved);
    }

    /// <summary>
    /// The level a site is fought at: its own, or one tier up in land the Riftborn hold (rift-fights §3, Mike's Q3). The
    /// client scales the fight the same way (<c>RiftFight.LevelOf</c>).
    /// </summary>
    public static int FightLevel(SiteResolution resolved) =>
        FactionStrengthRules.Holds(FactionId.Riftborn, resolved.Region)
            ? RiftRules.SteppedLevel(resolved.Site.Level)
            : resolved.Site.Level;

    /// <summary>A rift site's fight: a pure function of the rift and its region (<see cref="RiftRules"/>).</summary>
    public static RiftEncounterDto EncounterOf(Rift rift, int index, WorldRegionData region)
    {
        int tier = RiftRules.SiteTier(rift.Kind, region.Tier, index);
        string key = rift.Id.ToString();
        return new RiftEncounterDto(rift.Id, rift.Kind, index, rift.RegionId, RiftRules.SiteLevel(rift.Kind, region.Tier, index), tier,
            RiftRules.DonorBiome(key, region.Biome), RiftRules.Mutators(key, rift.Kind, index));
    }

    /// <summary>The rift a rift site's id names, in this realm, and which of its sites; or why not.</summary>
    private async Task<(Rift? Rift, int Index, PveOutcome? Refusal)> RiftSiteAsync(Guid gameInstanceId, string siteId)
    {
        if (!RiftRules.TryParseSiteId(siteId, out var key, out var index) || !Guid.TryParse(key, out var riftId))
            return (null, -1, new PveOutcome(PveError.LocationNotFound, "No such rift site."));

        var rift = await _context.Rifts.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == riftId && r.GameInstanceId == gameInstanceId);
        if (rift == null || index >= RiftRules.SiteCount(rift.Kind))
            return (null, -1, new PveOutcome(PveError.LocationNotFound, "No such rift site."));
        return (rift, index, null);
    }

    /// <summary>
    /// Pays a won rift run: a run at the site's level and tier, ×1.25 (§4.4), and whatever the win did to the rift
    /// (<see cref="RiftService.RecordWinAsync"/>: sealing it, and its chest). A rift that closed while the player
    /// fought still pays the run, but is not sealed by it. Nothing about the world changes, so there is no world to write back.
    /// </summary>
    private async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimRiftAsync(
        Guid gameInstanceId, string userId, PveRun run, PveClaimRequest request)
    {
        var (rift, index, refusal) = await RiftSiteAsync(gameInstanceId, run.LocationId);
        var worldRow = rift == null ? null : await _context.WorldViewGameData.AsNoTracking()
            .FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        var regionNode = worldRow == null ? null : WorldRegionBlob.FindRegion(JsonNode.Parse(worldRow.GameData), rift!.RegionId);
        if (rift == null || regionNode == null)
        {
            run.ClaimedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            await ReturnEmpowerAsync(gameInstanceId, userId, run);
            return (refusal ?? new PveOutcome(PveError.LocationNotFound, "That rift is gone."), null);
        }

        var region = WorldRegionBlob.ReadRegion(regionNode);
        int empower = run.RiftEmpower ?? 0;
        var encounter = EncounterOf(rift, index, region) with { Empower = empower };
        var now = DateTime.UtcNow;

        var tooFast = WhyTooFast(run, userId, encounter.Tier, now, "The rift is as it was");
        if (tooFast != null) return (tooFast, null);

        await TakeRunAsync(run, now);

        var clear = await ClearOfAsync(gameInstanceId, userId, run.LocationId);
        if (clear == null)
        {
            clear = new PlayerSiteClear { GameInstanceId = gameInstanceId, UserId = userId, SiteId = run.LocationId };
            _context.PlayerSiteClears.Add(clear);
        }
        clear.LastClearedAt = now;
        await _context.SaveChangesAsync();

        // A rift that closed before this win is not sealed by it, but the fight was entered, and its crystals paid, while the
        // rift was open: it pays in full (Mike, 2026-12-12; it used to return them and pay a plain win), a Heart's chest too.
        var did = _rifts == null ? new RiftWinResult() : await _rifts.RecordWinAsync(rift.Id, userId, index, empower);

        var (rewards, materials, goldBalance) = await PayRiftWinAsync(gameInstanceId, userId, run, request, encounter, empower,
            rift.RegionId, "rift-claim");

        var after = await _context.Rifts.AsNoTracking().FirstAsync(r => r.Id == rift.Id);

        _logger.LogInformation(
            "Rift win at {Site} by {User} (run {RunId}): {Xp} XP, {Items} item(s), empower {Empower}, sealed {Sealed}, chest {Chest} ({Stage}).",
            run.LocationId, userId, run.Id, rewards.Experience, rewards.Items.Count, empower, did.Sealed, did.Chest, after.Stage);

        bool late = !did.Sealed && (!RiftRules.CanFight(after.Stage) || (after.Kind == RiftKind.Great && now >= after.ClosesAt));
        var win = new RiftWinDto(rift.Id, rift.Kind, index, after.Stage, did.Sealed, did.Chest, late, empower);
        return (new PveOutcome(PveError.None), new PveClaimResponse(
            run.LocationId, nameof(ConquestOutcome.RemoveLocation), rewards.Experience, rewards.Items, 0, materials,
            rewards.Gold, goldBalance, WorldRewards: true, LockedUntil: RiftRules.LockedUntil(now), WorldRewardsBackAt: null,
            Rift: win));
    }

    /// <summary>
    /// Why a won rift fight is not counted: over sooner than its waves can arrive. One Heart win seals a Great Rift for the
    /// realm, so the ten seconds every run must last are not enough (next-direction #56). Asked before the run is taken:
    /// nothing is written, paid or handed back. Null: it counts (or the rule only logs).
    /// </summary>
    private PveOutcome? WhyTooFast(PveRun run, string userId, int tier, DateTime now, string asItWas) =>
        WhyTooFast(run, userId, RiftRules.MinimumFightSeconds(_content.RunTuning, tier), now, $"tier {tier} rift", asItWas);

    /// <summary>A rift fight, or one fought as one, claimed sooner than its waves can arrive (<paramref name="least"/> seconds).</summary>
    private PveOutcome? WhyTooFast(PveRun run, string userId, double least, DateTime now, string what, string asItWas)
    {
        double fought = (now - run.StartedAt).TotalSeconds;
        if (fought >= least) return null;
        _logger.LogWarning(
            "Rift win at {Site} by {User} (run {RunId}) claimed after {Fought:F1}s, under the {Least:F1}s a {What} takes: {Verdict}.",
            run.LocationId, userId, run.Id, fought, least, what, _riftSettings.EnforceMinimumFight ? "refused" : "let through");
        return !_riftSettings.EnforceMinimumFight ? null : new PveOutcome(PveError.RunTooFast,
            $"That rift fight was over sooner than its waves can arrive, so the win could not be counted. {asItWas}, and you may fight it again.");
    }

    /// <summary>
    /// What a won rift fight pays, at a rift or the Riftborn's gate: priced by its level, tier and empower level, its planned
    /// drops up to the kills made, all granted here, and its kills counted for quests (<paramref name="regionId"/>: where, if in the realm).
    /// </summary>
    private async Task<(RunRewards Rewards, List<MaterialGrant> Materials, long GoldBalance)> PayRiftWinAsync(Guid gameInstanceId, string userId,
        PveRun run, PveClaimRequest request, RiftEncounterDto encounter, int empower, string? regionId, string source)
    {
        // Gear and materials are the run's plan up to the kills made (ClickUp 32, phase 2); the pricing rolls no gear.
        var rewards = RunRewardCalculator.Calculate(encounter.Level, encounter.Tier, _content.RunTuning,
            null, Random.Shared, site: RiftRules.SiteType);
        rewards.Experience = RiftEmpowerRules.Paid(rewards.Experience, empower);
        rewards.Gold = RiftEmpowerRules.Paid(rewards.Gold, empower);
        var (dropped, materials) = DropsForClaim(run, request.KillCount,
            RunRewardCalculator.PlannedEnemies(encounter.Tier, _content.RunTuning, RiftRules.SiteType),
            encounter.Level, encounter.Tier, RiftRules.SiteType, empower);
        rewards.Items = dropped;
        // A rift's boost is on its loot; its Rift Shards are the rift's own rule (RiftLoot.ShardsForWin) and come as rolled
        // (Mike, 2026-12-10: 1-3 / 2-4 / 3-5 a win, as designed).
        foreach (var grant in materials.Where(g => g.MaterialName != RiftLoot.ShardName))
            grant.Quantity = (int)RiftEmpowerRules.Paid(grant.Quantity, empower);

        await _wallet.GrantAsync(gameInstanceId, userId, materials, $"{source} run={run.Id}");
        await _items.GrantAsync(gameInstanceId, userId, rewards.Items, $"{source} run={run.Id}");
        long goldBalance = await _gold.GrantAsync(gameInstanceId, userId, rewards.Gold, $"{source} run={run.Id}");

        if (_quests != null)
        {
            await _quests.RecordAsync(gameInstanceId, userId, new QuestDeed
            {
                RegionId = regionId,
                Kills = new Dictionary<string, int>(_quests.ClampKills(
                    request.Kills, encounter.DonorBiome, encounter.Tier, RiftRules.SiteType))
            });
        }
        return (rewards, materials, goldBalance);
    }

    private static bool ContractMatches(string clientVersion, out PveOutcome mismatch)
    {
        if (string.Equals(clientVersion, MuggaLuggaTD.Shared.SharedContract.Version, StringComparison.Ordinal))
        {
            mismatch = new PveOutcome(PveError.None);
            return true;
        }

        mismatch = new PveOutcome(PveError.ContractMismatch,
            $"Client gameplay rules v{clientVersion} do not match the server's " +
            $"v{MuggaLuggaTD.Shared.SharedContract.Version}. Update the game to continue.");
        return false;
    }
}
