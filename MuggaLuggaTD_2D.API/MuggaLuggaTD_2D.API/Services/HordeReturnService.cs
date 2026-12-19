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
/// The horde returns (Reclaiming phase 3a, spec §6, Mike 2026-11-16). Swept every minute with the sieges: it stamps
/// when land became unruly, starts a gathering where a cause has stood 12 hours, scatters one whose cause was fixed,
/// rolls the garrison's hold when its 8 hours are up, and sends fallen land nobody reclaimed back to the wild.
/// <see cref="HordeReturnRules"/> decides; this applies it to the world blob and tells the holder by letter.
///
/// <para>Like the factions' sieges, the roll is made at the gathering's close by the sweep, so the hold is the one the
/// holder left standing then. If the sweep stops, nothing gathers and nothing falls: it is the only driver.</para>
/// </summary>
public class HordeReturnService
{
    private readonly ApplicationDbContext _context;
    private readonly IGameContentProvider _content;
    private readonly ISessionLog _sessionLog;
    private readonly ILogger<HordeReturnService> _logger;
    private readonly IHubContext<GameHub>? _hub;
    private readonly LetterService? _letters;
    private readonly SeasonScoreService? _seasons;
    private readonly Random _random;

    private readonly RegionTendingService? _tending;

    public HordeReturnService(ApplicationDbContext context, IGameContentProvider content, ISessionLog sessionLog,
        ILogger<HordeReturnService> logger, IHubContext<GameHub>? hub = null, LetterService? letters = null,
        SeasonScoreService? seasons = null, Random? random = null, RegionTendingService? tending = null)
    {
        _tending = tending;
        _context = context;
        _content = content;
        _sessionLog = sessionLog;
        _logger = logger;
        _hub = hub;
        _letters = letters;
        _seasons = seasons;
        _random = random ?? Random.Shared;
    }

    /// <summary>What one sweep of one realm did, for the log and for Combat Debug.</summary>
    public sealed record Outcome(List<string> Done, bool WorldChanged);

    /// <summary>The scheduler's minute sweep: every realm with a world.</summary>
    public async Task<int> SweepAllAsync(DateTime? utcNow = null)
    {
        var now = utcNow ?? DateTime.UtcNow;
        var realms = await _context.WorldViewGameData.AsNoTracking().Select(w => w.GameInstanceId)
            .Where(id => _context.GameInstances.Any(g => g.Id == id && g.DeletedAt == null)).ToListAsync();
        int done = 0;
        foreach (var realm in realms)
        {
            try
            {
                done += (await SweepAsync(realm, now)).Done.Count;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The horde sweep failed in realm {Realm}; the next one will try again.", realm);
                _context.ChangeTracker.Clear();
            }
        }
        return done;
    }

    /// <summary>
    /// One realm's sweep. <paramref name="force"/> (Combat Debug) acts on one region now: "gather", "scatter",
    /// "hold", "fall" or "lapse".
    /// </summary>
    public Task<Outcome> SweepAsync(Guid gameInstanceId, DateTime now, string? forceRegionId = null, string? force = null) =>
        RealmLock.RunAsync(_context, gameInstanceId, realm => SweepCoreAsync(realm, gameInstanceId, now, forceRegionId, force));

    private async Task<Outcome> SweepCoreAsync(RealmLock realm, Guid gameInstanceId, DateTime now, string? forceRegionId, string? force)
    {
        var done = new List<string>();
        var world = await realm.LoadMapAsync();
        if (world == null) return new Outcome(done, false);
        var instance = await _context.GameInstances.AsNoTracking().FirstOrDefaultAsync(g => g.Id == gameInstanceId);
        if (instance == null) return new Outcome(done, false);

        // Who guards the land, and how hurt they are, is settled to now before a strike is judged by it (bases B3d).
        // So is land whose unrest reads full, before a horde gathers there: a guard may have
        // cleared its trouble since the map was last written (bases B8b).
        bool settled = _tending != null && await _tending.SettleHoldersAsync(gameInstanceId, WorldRegionBlob.ReadAllRegions(world)
            .Where(r => HordeReturnRules.IsGathering(r) ? HordeReturnRules.StrikesAt(r) <= now || UprisingRules.WasLeft(r, now) || r.RegionId == forceRegionId
                : !HordeReturnRules.IsSafe(r, now) && HordeReturnRules.CauseOf(r, now, null).Cause == HordeCause.Uprising)
            .Select(r => r.OwnerUserId), world, now);

        var regions = WorldRegionBlob.ReadAllRegions(world);
        var invaded = await InvadedAsync(gameInstanceId, regions);
        var letters = new List<HordeLetter>();
        bool changed = settled, holdings = false;

        // 1. The unruly stamp (row P3-1): when land lost its steward, kept while it stays so.
        foreach (var region in regions)
        {
            long stamp = HordeReturnRules.UnrulyStamp(region, now);
            if (stamp == region.UnrulySinceUtcTicks) continue;
            var node = WorldRegionBlob.FindRegion(world, region.RegionId);
            if (node == null) continue;
            WorldRegionBlob.SetUnrulySince(node, stamp);
            region.UnrulySinceUtcTicks = stamp;
            changed = true;
        }

        // 2. Live gatherings: called off, scattered by a fix, or rolled at their close.
        foreach (var region in regions.Where(HordeReturnRules.IsGathering).ToList())
        {
            var node = WorldRegionBlob.FindRegion(world, region.RegionId);
            if (node == null) continue;
            var gathering = region.Gathering!;
            string subject = gathering.StartedAtUtcTicks.ToString();
            bool forced = forceRegionId == region.RegionId;

            if (HordeReturnRules.CalledOff(region))
            {
                WorldRegionBlob.EndGathering(node);
                changed = true;
                done.Add($"The gathering at {region.RegionId} was called off: the land changed hands.");
                continue;
            }

            // Its holder is fighting it at their walls (bases B8b): how that ends decides.
            if ((UprisingRules.IsHeld(region, now) || UprisingRules.AwaitsWord(region, now)) && !forced) continue;

            // They left it without a word: lost, before anything done since could scatter it.
            if (UprisingRules.WasLeft(region, now) && !forced)
            {
                await EndLeftFightAsync(_context, gameInstanceId, UprisingRules.SiteIdOf(region.RegionId), gathering.UserId!, now);
                string how = await HordeWinsAsync(gameInstanceId, world, region, now, now, letters);
                done.Add($"{how} (its holder left the fight).");
                _sessionLog.Log("HORDE-LEFT", $"instance={gameInstanceId} region={region.RegionId} user={gathering.UserId}: {how}");
                changed = holdings = true;
                continue;
            }

            // Every warband broken on foot (phase 3b): it scatters, and the land is safe as if it held.
            if (HordeReturnRules.AllBroken(region))
            {
                WorldRegionBlob.EndGathering(node, now + HordeReturnRules.SafeAfterBeating(region));
                changed = true;
                letters.Add(new(gathering.UserId!, LetterKind.HordeScattered, region.RegionId, subject, "broken"));
                done.Add($"The horde at {region.RegionId} scattered: its warbands were broken.");
                continue;
            }

            bool stands = HordeReturnRules.CauseStands(region, invaded.ContainsKey(region.RegionId), now);
            if ((!stands && !(forced && (force == "hold" || force == "fall"))) || (forced && force == "scatter"))
            {
                WorldRegionBlob.EndGathering(node);
                changed = true;
                letters.Add(new(gathering.UserId!, LetterKind.HordeScattered, region.RegionId, subject, "fixed"));
                done.Add($"The horde at {region.RegionId} scattered: its cause was put right.");
                _sessionLog.Log("HORDE-SCATTER", $"instance={gameInstanceId} region={region.RegionId} user={gathering.UserId} cause={gathering.Cause} why=fixed");
                continue;
            }

            bool due = HordeReturnRules.StrikesAt(region) <= now || (forced && (force == "hold" || force == "fall"));
            if (!due) continue;

            var at = forced ? now : HordeReturnRules.StrikesAt(region);
            double patrol = await PatrolPowerAsync(gameInstanceId, gathering.UserId!, region.RegionId, world);
            long hold = HordeReturnRules.Hold(region, regions, patrol, at);
            double strength = HordeReturnRules.StrengthOf(region);
            var result = HordeReturnRules.Settle(strength, hold, _random.Next(1, 21));
            bool fell = forced && force == "fall" || !(forced && force == "hold") && result.Fell;

            if (fell)
            {
                string how = await HordeWinsAsync(gameInstanceId, world, region, at, now, letters);
                done.Add($"{how} (strength {strength:N0} vs hold {hold:N0}, patrol {patrol:N0}, " +
                         $"{(result.BelowGate ? "below the gate" : $"d20 {result.D20Roll}")}).");
                holdings = true;
            }
            else
            {
                WorldRegionBlob.EndGathering(node, at + HordeReturnRules.SafeAfterBeating(region));
                letters.Add(new(gathering.UserId!, LetterKind.HordeScattered, region.RegionId, subject, "held"));
                done.Add($"{region.RegionId} held against the horde (strength {strength:N0} vs hold {hold:N0}, patrol {patrol:N0}, " +
                         $"{(result.BelowGate ? "below the gate" : $"d20 {result.D20Roll}")}).");
            }
            changed = true;
            _sessionLog.Log("HORDE-ROLL", $"instance={gameInstanceId} region={region.RegionId} user={gathering.UserId} cause={gathering.Cause} " +
                                          $"strength={strength:F0} hold={hold} patrol={patrol:F0} d20={result.D20Roll} belowGate={result.BelowGate} fell={fell}");
        }

        // 3. Fallen land nobody reclaimed in three days goes back to the wild (row P3-6).
        regions = WorldRegionBlob.ReadAllRegions(world);
        foreach (var region in regions)
        {
            bool forced = forceRegionId == region.RegionId && force == "lapse";
            if (!HordeReturnRules.ShouldLapse(region, now) && !(forced && HordeRules.IsReturned(region) && HordeRules.IsOverrun(region))) continue;
            var node = WorldRegionBlob.FindRegion(world, region.RegionId);
            if (node == null) continue;
            string owner = region.OwnerUserId ?? string.Empty;
            WorldRegionBlob.Lapse(node, region.Tier);
            letters.Add(new(owner, LetterKind.RegionLapsed, region.RegionId, region.Horde!.FellAtUtcTicks.ToString(), null));
            done.Add($"{region.RegionId} went back to the wild: nobody reclaimed it.");
            _sessionLog.Log("HORDE-LAPSE", $"instance={gameInstanceId} region={region.RegionId} user={owner}");
            changed = holdings = true;
        }

        // 3c. Cleansed land nobody claimed grows a fresh horde a day on (row P3-8), quietly: no gathering, nobody holds it.
        foreach (var region in regions)
        {
            bool forced = forceRegionId == region.RegionId && force == "regrow" && StewardRules.IsWildClaim(region);
            if (!HordeReturnRules.ShouldRegrow(region, now) && !forced) continue;
            var node = WorldRegionBlob.FindRegion(world, region.RegionId);
            if (node == null) continue;
            string cleansed = region.Horde!.ReclaimedAtUtcTicks.ToString();
            foreach (var stake in region.Horde.Stakes.Where(s => s.Broken > 0 && !string.IsNullOrEmpty(s.UserId)))
                letters.Add(new(stake.UserId, LetterKind.WildRegrown, region.RegionId, cleansed, null));
            WorldRegionBlob.SetHorde(node, HordeRules.NewWildHorde(region.Tier));
            done.Add($"{region.RegionId} grew back: nobody claimed it, and a fresh horde holds it.");
            _sessionLog.Log("HORDE-REGROW", $"instance={gameInstanceId} region={region.RegionId}");
            changed = true;
        }

        // 4. New gatherings (rows P3-1, P3-9): one per player, none in the season's last day.
        regions = WorldRegionBlob.ReadAllRegions(world);
        var starts = HordeReturnRules.ToGather(regions, now, invaded, FactionSiegeRules.SeasonIsClosing(now, instance.SeasonEndsAt));
        if (force == "gather" && forceRegionId != null && starts.All(s => s.Region.RegionId != forceRegionId))
        {
            // Combat Debug: gather here now, whatever the cause and the limits, as long as the land can be struck.
            var target = regions.FirstOrDefault(r => r.RegionId == forceRegionId);
            var cause = invaded.ContainsKey(forceRegionId) && target?.IsCapital != true ? HordeCause.Invaded
                : WorldRuleSets.IsBases(target) ? HordeCause.Uprising : HordeCause.Unruly;
            if (target != null && HordeReturnRules.CanBeStruck(target, cause) && !HordeReturnRules.IsGathering(target))
            {
                starts.RemoveAll(s => s.Region.OwnerUserId == target.OwnerUserId);
                starts.Add((target, cause));
            }
        }
        // Where a faction's army musters no horde gathers (bases B11b): one enemy at the walls at a time.
        if (WorldRegionBlob.IsBasesWorld(world) && starts.Count > 0)
        {
            var besieged = await FactionService.BesiegedRegionsAsync(_context, gameInstanceId);
            starts.RemoveAll(s => besieged.Contains(s.Region.RegionId));
        }
        foreach (var (region, cause) in starts)
        {
            var node = WorldRegionBlob.FindRegion(world, region.RegionId);
            if (node == null) continue;
            var gathering = HordeReturnRules.NewGathering(region.OwnerUserId!, cause, now);
            WorldRegionBlob.StartGathering(node, gathering);
            letters.Add(new(region.OwnerUserId!, LetterKind.HordeGathers, region.RegionId, gathering.StartedAtUtcTicks.ToString(), cause.ToString()));
            done.Add($"A horde gathers at {region.RegionId} ({cause}); it strikes at {HordeReturnRules.StrikesAt(WorldRegionBlob.ReadRegion(node)):HH:mm} UTC.");
            _sessionLog.Log("HORDE-GATHER", $"instance={gameInstanceId} region={region.RegionId} user={region.OwnerUserId} cause={cause}");
            changed = true;
        }

        if (!changed)
        {
            await _context.SaveChangesAsync();
            return new Outcome(done, false);
        }

        await realm.SaveMapAsync(_hub);
        // Fallen or lapsed land changes what its holder earns (as a siege's fall does).
        if (holdings && _seasons != null) await _seasons.SettleAllAsync(gameInstanceId, world, now);

        await SendAsync(gameInstanceId, letters, now);
        foreach (var line in done) _logger.LogInformation("Horde sweep, realm {Realm}: {Line}", gameInstanceId, line);
        return new Outcome(done, true);
    }

    /// <summary>A letter the horde's doings owe, sent once the map is written.</summary>
    private sealed record HordeLetter(string UserId, LetterKind Kind, string RegionId, string Subject, string? Detail);

    private async Task SendAsync(Guid gameInstanceId, IEnumerable<HordeLetter> letters, DateTime now)
    {
        if (_letters == null) return;
        foreach (var letter in letters.Where(l => !string.IsNullOrEmpty(l.UserId)))
            await _letters.SendAsync(gameInstanceId, letter.UserId, letter.Kind, now, $"horde:{letter.Kind}:{letter.RegionId}:{letter.Subject}",
                regionId: letter.RegionId, subjectId: letter.Subject, detail: letter.Detail);
    }

    /// <summary>
    /// The horde has won at <paramref name="at"/>, by the roll or because its holder lost to it at their walls (bases B8b): in a bases realm it
    /// breaks what it breaks, then the land falls, or at a seat it goes again. The holder's land is settled already; the map is the caller's to
    /// save, and the holdings' pay to settle after it. Returns what happened, for the log.
    /// </summary>
    private async Task<string> HordeWinsAsync(Guid gameInstanceId, JsonNode world, WorldRegionData region, DateTime at, DateTime now, List<HordeLetter> letters)
    {
        var node = WorldRegionBlob.FindRegion(world, region.RegionId)!;
        string holder = region.Gathering!.UserId!, subject = region.Gathering.StartedAtUtcTicks.ToString();
        bool bases = WorldRuleSets.IsBases(region);
        int broken = bases ? await SackAsync(gameInstanceId, world, region, at, now) : 0;
        if (HordeReturnRules.NeverFalls(region))
        {
            WorldRegionBlob.EndGathering(node, at + HordeReturnRules.SafeFor);
            if (_tending != null) await _tending.CalmAsync(gameInstanceId, holder, world, region.RegionId, now);
            letters.Add(new(holder, LetterKind.SeatStruck, region.RegionId, subject, $"{broken}"));
            return $"The horde broke {broken} of what stood at the seat {region.RegionId}, and went";
        }
        int home = WorldRegionBlob.Fall(node, region.Tier, at);
        letters.Add(new(holder, LetterKind.RegionFell, region.RegionId, at.Ticks.ToString(), bases ? UprisingRules.WriteFell(home, broken) : $"{home}"));
        return $"{region.RegionId} fell to the horde: {broken} broken, {home} came home";
    }

    /// <summary>Breaks what a horde that has won breaks, on the land's row and on the map. Land with nothing built, or whose buildings a newer server wrote, loses nothing.</summary>
    private async Task<int> SackAsync(Guid gameInstanceId, JsonNode world, WorldRegionData region, DateTime at, DateTime now)
    {
        var row = _context.RegionBuilds.Local.FirstOrDefault(b => b.GameInstanceId == gameInstanceId && b.RegionId == region.RegionId)
                  ?? await _context.RegionBuilds.FirstOrDefaultAsync(b => b.GameInstanceId == gameInstanceId && b.RegionId == region.RegionId);
        if (row == null) return 0;
        RegionBuildDocument pieces;
        try { pieces = RegionBuildService.PiecesOn(region, row); }
        catch (InvalidOperationException)
        {
            _logger.LogWarning("The buildings of {Region} in realm {Realm} were written by a newer server: the horde breaks none.", region.RegionId, gameInstanceId);
            return 0;
        }
        var broken = UprisingRules.Sack(gameInstanceId.ToString(), region, pieces.Pieces, at);
        if (broken.Count > 0) RegionBuildService.WriteBroken(world, region, row, pieces, now);
        return broken.Count;
    }

    /// <summary>Closes the fight at the walls its holder left, so it can't be claimed, and Bloodies who was in it, as giving it up does.</summary>
    internal static async Task EndLeftFightAsync(ApplicationDbContext context, Guid gameInstanceId, string site, string holder, DateTime now)
    {
        var open = await context.PveRuns
            .Where(r => r.GameInstanceId == gameInstanceId && r.UserId == holder && r.LocationId == site && r.ClaimedAt == null).ToListAsync();
        foreach (var run in open)
        {
            run.ClaimedAt = now;
            await AutoFightService.BloodyAsync(context, gameInstanceId, holder, MarchingArmy.ReadIds(run.FighterIdsJson), now);
        }
    }

    /// <summary>
    /// Notes on the map that the fight begun at <paramref name="runStartedAt"/> was neither won nor lost: its time ran out, or it never loaded
    /// (<see cref="HordeGathering.FoughtOut"/>). False, and nothing noted, when that is not how it stands. The map is the caller's to save.
    /// </summary>
    internal static bool FoughtOut(JsonNode world, string siteId, string userId, DateTime runStartedAt, DateTime now)
    {
        if (UprisingRules.RegionIdOf(siteId) is not { } regionId || WorldRegionBlob.FindRegion(world, regionId) is not { } node) return false;
        var region = WorldRegionBlob.ReadRegion(node);
        if (!UprisingRules.CanHaveRunOut(region, now) || !region.IsOwnedByPlayer(userId) || region.Gathering!.StartedAtUtcTicks > runStartedAt.Ticks) return false;
        region.Gathering.FoughtOut = true;
        WorldRegionBlob.StartGathering(node, region.Gathering);
        return true;
    }

    /// <summary>
    /// Its holder lost to the horde at their own walls, or gave the fight up (bases B8b, §4.4: the horde's win). Told once the hold is over, or with
    /// <paramref name="ranOut"/> when that can be so, it was neither, and the horde strikes when it strikes, as if nobody came. Nothing happens when the land is no longer theirs or the gathering is another. Under the
    /// caller's realm lock, in one transaction with the run's end. Returns whether the horde won.
    /// </summary>
    public Task<bool> LostAtTheWallsAsync(Guid gameInstanceId, string userId, string regionId, DateTime runStartedAt, DateTime now, bool ranOut = false) =>
        RealmLock.RunAsync(_context, gameInstanceId, async realm =>
        {
            var world = await realm.LoadMapAsync();
            if (world == null) return false;
            bool settled = _tending != null && await _tending.SettleHoldersAsync(gameInstanceId, new[] { userId }, world, now);
            var region = WorldRegionBlob.FindRegion(world, regionId) is { } node ? WorldRegionBlob.ReadRegion(node) : null;
            bool noted = (ranOut || !UprisingRules.IsHeld(region!, now)) && FoughtOut(world, UprisingRules.SiteIdOf(regionId), userId, runStartedAt, now);
            if (noted || !UprisingRules.IsHeld(region!, now) || !region!.IsOwnedByPlayer(userId) || HordeReturnRules.CalledOff(region)
                || region.Gathering!.StartedAtUtcTicks > runStartedAt.Ticks)
            {
                if (settled || noted) await realm.SaveMapAsync(_hub);
                else await _context.SaveChangesAsync();
                return false;
            }
            var letters = new List<HordeLetter>();
            string how = await HordeWinsAsync(gameInstanceId, world, region, now, now, letters);
            await realm.SaveMapAsync(_hub);
            if (_seasons != null) await _seasons.SettleAllAsync(gameInstanceId, world, now);
            await SendAsync(gameInstanceId, letters, now);
            _logger.LogInformation("Horde fight lost, realm {Realm}: {Line}", gameInstanceId, how);
            _sessionLog.Log("HORDE-LOST", $"instance={gameInstanceId} region={regionId} user={userId}: {how}");
            return true;
        });

    /// <summary>
    /// The regions a Lesser rift still invades, and since when (row P3-1). Only an invasion of the land's present holder
    /// counts: a rift that invaded someone else's land before it changed hands is not this holder's neglect.
    /// </summary>
    private async Task<Dictionary<string, DateTime>> InvadedAsync(Guid gameInstanceId, IReadOnlyCollection<WorldRegionData> regions)
    {
        var rifts = await _context.Rifts.AsNoTracking()
            .Where(r => r.GameInstanceId == gameInstanceId && r.Kind == RiftKind.Lesser && r.Stage == RiftStage.Invaded && r.InvadedAt != null)
            .Select(r => new { r.RegionId, r.TargetUserId, r.InvadedAt })
            .ToListAsync();
        var byId = regions.ToDictionary(r => r.RegionId, StringComparer.Ordinal);
        var invaded = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var rift in rifts)
        {
            if (!byId.TryGetValue(rift.RegionId, out var region) || !region.IsOwnedByPlayer(rift.TargetUserId)) continue;
            var at = DateTime.SpecifyKind(rift.InvadedAt!.Value, DateTimeKind.Utc);
            if (!invaded.TryGetValue(rift.RegionId, out var earlier) || at < earlier) invaded[rift.RegionId] = at;
        }
        return invaded;
    }

    /// <summary>
    /// The power of the holder's companies patrolling the region (row P3-10), priced from the roster as a march is. A
    /// patrol that has stopped (out of provisions, outmatched) guards nothing.
    /// </summary>
    private async Task<double> PatrolPowerAsync(Guid gameInstanceId, string userId, string regionId, JsonNode? world)
    {
        // In a bases realm the company that guards the land is its garrison (bases B3d), the Bloodied among it worth a quarter less.
        if (WorldRegionBlob.FindRegion(world, regionId) is { } node
            && await MarchingArmy.GuardPowerAsync(_context, _content, _logger, gameInstanceId, WorldRegionBlob.ReadRegion(node), world) is { } guards)
            return guards;

        var patrols = await _context.PlayerParties.AsNoTracking()
            .Where(p => p.GameInstanceId == gameInstanceId && p.UserId == userId && p.AutoMode
                        && p.AutoOrder == AutoOrder.Patrol && p.AutoRegionId == regionId)
            .ToListAsync();
        var ids = patrols.Where(p => AutoFightRules.Guards(p.AutoOrder, p.AutoStatus))
            .SelectMany(p => MarchingArmy.ReadIds(p.CharacterIdsJson)).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return 0;
        var muster = await MarchingArmy.MusterAsync(_context, _content, _logger, gameInstanceId, userId, world, ids);
        return muster.Power;
    }
}
