using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>The server's settings for trouble (bases B3c, D27): the kingdom's hourly limit, online and away.</summary>
public class TroubleOptions
{
    public int KingdomPerHour { get; set; } = TroubleRules.KingdomPerHour;
    public int KingdomPerHourAway { get; set; } = TroubleRules.KingdomPerHourAway;
}

/// <summary>
/// Trouble in held land (bases B3c, docs/design/bases.md §4.1, §8, Unity repo). Keeps each held region's <see cref="RegionTending"/>
/// row and each owner's <see cref="KingdomTending"/>, and moves them on with <see cref="TroubleRules.Settle"/>, a whole kingdom at a
/// time (the hourly limit is shared), under the realm's lock. What stands is stamped on the map for everyone, only when something
/// comes, is beaten or the land ends: nothing ticks. The owner's map read, the minute's sweep and a claim settle it.
/// </summary>
public class RegionTendingService
{
    private readonly ApplicationDbContext _context;
    private readonly IHubContext<GameHub>? _hub;
    private readonly LetterService? _letters;
    private readonly TroubleOptions _options;

    /// <summary>The guards, whose days are the land's too; optional so tests can settle trouble alone.</summary>
    private readonly AutoFightService? _guards;
    private readonly SeasonScoreService? _seasons;

    public RegionTendingService(ApplicationDbContext context, IHubContext<GameHub>? hub = null, LetterService? letters = null,
        Microsoft.Extensions.Options.IOptions<TroubleOptions>? options = null,
        AutoFightService? guards = null, SeasonScoreService? seasons = null)
    {
        _guards = guards;
        _seasons = seasons;
        _context = context;
        _hub = hub;
        _letters = letters;
        _options = options?.Value ?? new TroubleOptions();
    }

    /// <summary>The clock, settable by tests.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    // -----------------------------------------------------------------
    // Settling
    // -----------------------------------------------------------------

    /// <summary>
    /// Settles the caller's land when anything of theirs is due: a row's time has come, held land has no row yet, or trouble that
    /// came while they were away waits to be told. The world GET calls it, so it reads before it writes.
    /// </summary>
    public async Task SettleIfDueAsync(Guid realm, string userId)
    {
        var now = Clock();
        var rows = await _context.RegionTendings.AsNoTracking().Where(t => t.GameInstanceId == realm && t.OwnerUserId == userId)
            .Select(t => t.NextAt).ToListAsync();
        bool due = rows.Any(n => n <= now);
        int held = rows.Count;
        if (!due)
        {
            // Held land with no row yet, or a row for land no longer held: only a bases realm's map is read for it.
            var map = await _context.WorldViewGameData.AsNoTracking().Where(w => w.GameInstanceId == realm).Select(w => w.GameData).FirstOrDefaultAsync();
            if (map == null || (rows.Count == 0 && !WorldRegionBlob.IsBasesText(map))) return;
            held = TendedOf(JsonNode.Parse(map), userId).Count;
            due = rows.Count != held;
        }
        if (!due && held > 0)
        {
            var kingdom = await _context.KingdomTendings.AsNoTracking().FirstOrDefaultAsync(k => k.GameInstanceId == realm && k.UserId == userId);
            due = kingdom != null && ReadKingdom(kingdom.Arrivals)?.Untold.Count > 0;
        }
        if (!due && _guards != null) due = await AutoFightService.GuardsDueAsync(_context, realm, userId, now);
        if (!due) return;
        await RealmLock.RunAsync(_context, realm, async lockHeld =>
        {
            var world = await lockHeld.LoadMapAsync();
            if (world == null) return 0;
            // The time is read once the realm is held: another settle may have gone further while this one waited.
            bool changed = await SettleOwnerAsync(realm, userId, world, Clock());
            if (changed) await lockHeld.SaveMapAsync(_hub);
            else await _context.SaveChangesAsync();
            return 0;
        });
    }

    /// <summary>
    /// The sweep, a step of <see cref="SiegeScheduler"/>: every realm with a row due. One lock, one map read and one save per realm.
    /// Held land with no row yet gets one at its owner's next map read (every visit to the map reads it) or a claim there, from then
    /// on: no hours before that are counted. Returns how many owners were settled.
    /// </summary>
    public async Task<int> SettleAllDueAsync(ILogger? logger = null)
    {
        var now = Clock();
        var realms = await _context.RegionTendings.Where(t => t.NextAt <= now && t.GameInstance.DeletedAt == null)
            .Select(t => t.GameInstanceId).Distinct().ToListAsync();

        int total = 0;
        foreach (var id in realms)
        {
            try
            {
                total += await RealmLock.RunAsync(_context, id, async lockHeld =>
                {
                    var world = await lockHeld.LoadMapAsync();
                    if (world == null) return 0;
                    var owners = await _context.RegionTendings.Where(t => t.GameInstanceId == id && t.NextAt <= now)
                        .Select(t => t.OwnerUserId).Distinct().ToListAsync();
                    bool changed = false;
                    foreach (var owner in owners)
                        changed |= await SettleOwnerAsync(id, owner, world, Clock());
                    if (changed) await lockHeld.SaveMapAsync(_hub);
                    else await _context.SaveChangesAsync();
                    return owners.Count;
                });
            }
            catch (Exception ex)
            {
                // One realm failing (its season closed under this sweep, say) does not stop the rest.
                logger?.LogError(ex, "The trouble sweep failed in realm {Realm}.", id);
                _context.ChangeTracker.Clear();
            }
        }
        return total;
    }

    /// <summary>
    /// Settles one owner's land to <paramref name="now"/> on a map already held: their rows (made when missing, reset when another
    /// season's or holder's), the kingdom's limit, the map's stamps. Saves nothing itself. Returns whether the map changed.
    /// </summary>
    public async Task<bool> SettleOwnerAsync(Guid realm, string ownerId, JsonNode world, DateTime now)
    {
        var regions = WorldRegionBlob.ReadAllRegions(world).ToDictionary(r => r.RegionId);
        var tended = TendedOf(world, ownerId);
        var tendedIds = tended.Select(t => t.RegionId).ToList();
        // Their rows, and any row (an older holder's an ending missed) on land they now tend: one row per region, reset below.
        var rows = await _context.RegionTendings
            .Where(t => t.GameInstanceId == realm && (t.OwnerUserId == ownerId || tendedIds.Contains(t.RegionId))).ToListAsync();
        // Settled twice in one unit of work (a forced trouble, a claim): what the first added is not in the database yet.
        rows = rows.Concat(_context.RegionTendings.Local.Where(t => t.GameInstanceId == realm
                && (t.OwnerUserId == ownerId || tendedIds.Contains(t.RegionId))))
            .Distinct()
            .Where(t => _context.Entry(t).State != EntityState.Deleted)
            .ToList();
        var kingdom = await KingdomAsync(realm, ownerId, now);
        bool mapChanged = false;

        // A row of theirs for land no longer their tended land goes; its stamp with it.
        foreach (var row in rows.Where(r => r.OwnerUserId == ownerId && !tendedIds.Contains(r.RegionId)).ToList())
        {
            if (WorldRegionBlob.FindRegion(world, row.RegionId) is { } node && regions.TryGetValue(row.RegionId, out var gone)
                && (gone.Troubles != null || gone.Unrest != null) && (gone.OwnerUserId == ownerId || !TroubleRules.IsTended(gone, RegionGenerator.Generate(gone))))
            {
                WorldRegionBlob.SetTending(node, null, null);
                mapChanged = true;
            }
            _context.RegionTendings.Remove(row);
            rows.Remove(row);
        }

        var inUse = await InUseAsync(realm, ownerId, now);
        var list = new List<(RegionTending Row, TendedRegion Tended)>();
        foreach (var region in tended)
        {
            var row = rows.FirstOrDefault(r => r.RegionId == region.RegionId);
            if (row == null)
            {
                row = new RegionTending { GameInstanceId = realm, RegionId = region.RegionId, OwnerUserId = ownerId, RegionSeed = region.Seed };
                // Begun from now (or the claim, if later): held land never brings the hours before the row was made.
                var fresh = new TendingState { SettledToUtcTicks = now.Ticks, Unrest = new UnrestAnchor { AtUtcTicks = now.Ticks } };
                row.State = WriteState(fresh);
                _context.RegionTendings.Add(row);
                rows.Add(row);
            }
            var state = ReadState(row.State);
            if (state == null) continue; // written by a newer server: left alone
            if (row.RegionSeed != region.Seed || row.OwnerUserId != ownerId)
            {
                TroubleRules.Reset(state, now);
                row.RegionSeed = region.Seed;
                row.OwnerUserId = ownerId;
            }
            var layout = RegionGenerator.Generate(region);
            inUse.TryGetValue(region.RegionId, out var mine);
            list.Add((row, new TendedRegion { Region = region, Layout = layout, State = state, InUse = mine ?? new List<string>() }));
        }

        // A kingdom a newer server wrote is settled against nothing and never written back.
        var read = ReadKingdom(kingdom.Arrivals);
        var arrivals = read ?? new KingdomDocument();
        var onlineUntil = (kingdom.LastSeenAt ?? DateTime.MinValue) + TroubleRules.OnlineFor;
        var onlineFrom = kingdom.OnlineSince ?? kingdom.LastSeenAt ?? DateTime.MinValue;
        // Trouble and the companies that guard against it, in one order of time (§8).
        var timeline = new TroubleTimeline(realm.ToString(), list.Select(l => l.Tended).ToList(), arrivals.Recent, onlineFrom, onlineUntil, now,
            Math.Max(1, _options.KingdomPerHour), Math.Max(1, _options.KingdomPerHourAway));
        AutoFightService.GuardDay? played = null;
        var came = new List<(TendedRegion Region, TroubleStanding Trouble)>();
        if (_guards != null && WorldRegionBlob.IsBasesWorld(world))
        {
            played = await _guards.PlayGuardsAsync(realm, ownerId, world, regions.Values.ToList(), list.Select(l => l.Tended), timeline, now, kingdom);
            came = played.Came;
            mapChanged |= played.StampsChanged;
        }
        else
        {
            while (timeline.Advance(now) is { } arrival) came.Add((arrival.Region, arrival.Trouble));
        }
        foreach (var (region, trouble) in came)
            if (trouble.CameAt < onlineFrom || trouble.CameAt >= onlineUntil) arrivals.Untold.Add(new Untold { RegionId = region.Region.RegionId, Id = trouble.Id });

        foreach (var (row, t) in list)
        {
            row.State = WriteState(t.State);
            row.NextAt = TroubleRules.NextAt(t.State, now);
            // Settled as its guard arrives: from then the land is kept, its steward serves and it earns.
            if (played?.Guards.Where(g => g.AutoRegionId == row.RegionId && g.AutoGuardSince == null && g.AutoStepEndsAt > now)
                    .Min(g => g.AutoStepEndsAt) is { } reaches && reaches < row.NextAt) row.NextAt = reaches;
            row.UpdatedAt = now;
            mapChanged |= Stamp(world, t.Region, t.State);
        }

        // The letter: on their return, what came while they were away and still stands.
        bool online = onlineUntil > now;
        if (read != null && online && played?.Guards.Count > 0)
        {
            if (kingdom.ReportedUpTo < onlineFrom) Deliver(await _guards!.AwayLettersAsync(realm, ownerId, kingdom.ReportedUpTo, onlineFrom));
            if (arrivals.Untold.Count == 0) kingdom.ReportedUpTo = now;
        }
        if (_letters != null && played != null)
        {
            foreach (var above in played.Above.Where(a => list.Any(l => l.Tended.State.Troubles.Contains(a.Trouble))))
                if (await _letters.AddAsync(realm, ownerId, LetterKind.TroubleAbove, above.Trouble.CameAt,
                        $"trouble:above:{above.RegionId}:{above.Trouble.Id}:{above.Trouble.ArrivesAtUtcTicks}", above.Trouble.SiteId,
                        $"{(int)above.Trouble.Kind}:{above.Trouble.Level}:{above.Level}:{above.Company}", above.RegionId) is { } told)
                    Deliver(new[] { told });
        }
        if (read != null && online && arrivals.Untold.Count > 0)
        {
            var standing = list.SelectMany(l => l.Tended.State.Troubles.Select(t => (l.Tended.Region, Trouble: t)))
                .Where(x => arrivals.Untold.Any(u => u.RegionId == x.Region.RegionId && u.Id == x.Trouble.Id)).ToList();
            int cameCount = arrivals.Untold.Count;
            var key = $"trouble:return:{kingdom.ReportedUpTo.Ticks}";
            arrivals.Untold.Clear();
            kingdom.ReportedUpTo = now;
            if (_letters != null && standing.Count > 0)
            {
                var first = standing[0];
                var detail = $"{cameCount}:{standing.Count}:" + string.Join("|", standing.Take(5).Select(s =>
                    s.Region.RegionId + "," + (int)s.Trouble.Kind + "," + s.Trouble.SiteId));
                // Written with the settle, or not at all; shown to the player once that is committed.
                var letter = await _letters.AddAsync(realm, ownerId, LetterKind.TroubleCame, now, key, first.Trouble.SiteId, detail, first.Region.RegionId);
                if (letter != null) Deliver(new[] { letter });
            }
        }
        if (read != null)
        {
            kingdom.Arrivals = WriteKingdom(arrivals);
            kingdom.UpdatedAt = now;
        }
        // What land earns changes with who keeps it (a steward gone or come): everyone is paid to now and rated again by the map as it is.
        if (played?.StampsChanged == true && _seasons != null) await _seasons.SettleAllAsync(realm, world, now);
        return mapChanged;
    }

    /// <summary>
    /// Settles the holders of land about to be judged (a strike, an assault), on the map given: what their guards did until now counts first.
    /// Nothing to do in a realm on today's rules. Saves nothing itself; returns whether the map changed.
    /// </summary>
    public async Task<bool> SettleHoldersAsync(Guid realm, IEnumerable<string?> holders, JsonNode? world, DateTime now)
    {
        if (world == null || !WorldRegionBlob.IsBasesWorld(world)) return false;
        bool changed = false;
        foreach (var holder in holders.Where(h => !string.IsNullOrEmpty(h)).Distinct().ToList())
            changed |= await SettleOwnerAsync(realm, holder!, world, now);
        return changed;
    }

    /// <summary>Letters written with the settle are shown to the player once it is committed.</summary>
    private void Deliver(IReadOnlyCollection<Letter> letters)
    {
        if (letters.Count > 0 && _letters is { } post && _context.HeldRealm is { } held) held.After(() => post.DeliverAsync(letters));
    }

    /// <summary>The hub, for what saves a map through this service (the Development controller).</summary>
    public IHubContext<GameHub>? Hub => _hub;

    /// <summary>
    /// Development only (<see cref="Controllers.TroubleController"/>): makes a region's next trouble due now (<c>arrive</c>), ends every
    /// march in it (<c>settle</c>), or fills its unrest (<c>fill</c>), then settles. Says what it did.
    /// </summary>
    public async Task<string> ForceAsync(Guid realm, string userId, JsonNode world, string regionId, string what, DateTime now)
    {
        await SettleOwnerAsync(realm, userId, world, now);
        var row = _context.RegionTendings.Local.FirstOrDefault(t => t.GameInstanceId == realm && t.RegionId == regionId && t.OwnerUserId == userId);
        var state = row == null ? null : ReadState(row.State);
        if (row == null || state == null) return "That region gets no trouble: hold it, cleansed, in a bases realm.";
        switch (what)
        {
            case "arrive":
                state.Progress = 1;
                state.DueSinceUtcTicks = 0;
                state.SettledToUtcTicks = now.Ticks;
                // The kingdom's limit stands aside for a forced one.
                var kingdom = await KingdomAsync(realm, userId, now);
                var doc = ReadKingdom(kingdom.Arrivals) ?? new KingdomDocument();
                doc.Recent.Clear();
                kingdom.Arrivals = WriteKingdom(doc);
                break;
            case "settle":
                foreach (var t in state.Troubles) t.ArrivesAtUtcTicks = Math.Min(t.ArrivesAtUtcTicks, now.Ticks);
                break;
            case "fill":
                state.Unrest = new UnrestAnchor { Value = TroubleRules.Full, AtUtcTicks = now.Ticks };
                break;
            default:
                return "arrive, settle or fill.";
        }
        row.State = WriteState(state);
        row.NextAt = now;
        await SettleOwnerAsync(realm, userId, world, now);
        var after = ReadState(row.State)!;
        if (WorldRegionBlob.FindRegion(world, regionId) is { } node) WorldRegionBlob.SetTending(node, after.Troubles, after.Unrest);
        return $"{what}: {after.Troubles.Count} standing, unrest {TroubleRules.UnrestAt(after.Unrest, after.Troubles, now):0}.";
    }

    // -----------------------------------------------------------------
    // Beaten
    // -----------------------------------------------------------------

    /// <summary>
    /// A won claim at a settled trouble's place, under the claim's realm lock and on its map: the owner's land is settled first, then
    /// the same trouble, if it still stands and had settled before the run began, is taken away (row and map, saved with the claim).
    /// Returns the trouble beaten, or null.
    /// </summary>
    public async Task<TroubleStanding?> BeatenAsync(Guid realm, string userId, JsonNode world, string regionId, string siteId, DateTime runStartedAt, DateTime now)
    {
        await SettleOwnerAsync(realm, userId, world, now);
        var row = _context.RegionTendings.Local.FirstOrDefault(t => t.GameInstanceId == realm && t.RegionId == regionId && t.OwnerUserId == userId);
        var state = row == null ? null : ReadState(row.State);
        var trouble = state?.Troubles.FirstOrDefault(t => t.SiteId == siteId && t.ArrivesAtUtcTicks <= runStartedAt.Ticks);
        if (row == null || state == null || trouble == null) return null;
        TroubleRules.Clear(state, trouble.Id, now);
        row.State = WriteState(state);
        row.NextAt = TroubleRules.NextAt(state, now);
        if (WorldRegionBlob.FindRegion(world, regionId) is { } node) WorldRegionBlob.SetTending(node, state.Troubles, state.Unrest);
        return trouble;
    }

    // -----------------------------------------------------------------
    // Where it ends
    // -----------------------------------------------------------------

    /// <summary>The land has a new holder, or none (<see cref="LandEndings"/>): its trouble goes, from the row and the map. Saves nothing.</summary>
    public static async Task ChangeHandsAsync(ApplicationDbContext context, Guid realm, JsonNode? world, IReadOnlyCollection<string> regionIds)
    {
        if (regionIds.Count == 0) return;
        context.RegionTendings.RemoveRange(await context.RegionTendings
            .Where(t => t.GameInstanceId == realm && regionIds.Contains(t.RegionId)).ToListAsync());
        foreach (var id in regionIds)
            if (WorldRegionBlob.FindRegion(world, id) is { } node) WorldRegionBlob.SetTending(node, null, null);
    }

    /// <summary>The realm's map starts over (a season's end, a new world): every row goes. Saves nothing itself.</summary>
    public static async Task ResetRealmAsync(ApplicationDbContext context, Guid realm)
    {
        context.RegionTendings.RemoveRange(await context.RegionTendings.Where(t => t.GameInstanceId == realm).ToListAsync());
        context.KingdomTendings.RemoveRange(await context.KingdomTendings.Where(k => k.GameInstanceId == realm).ToListAsync());
    }

    /// <summary>A player leaves the realm: their rows go, whatever an older server left behind. Saves nothing itself.</summary>
    public static async Task DepartAsync(ApplicationDbContext context, Guid realm, string userId)
    {
        context.RegionTendings.RemoveRange(await context.RegionTendings.Where(t => t.GameInstanceId == realm && t.OwnerUserId == userId).ToListAsync());
        context.KingdomTendings.RemoveRange(await context.KingdomTendings.Where(k => k.GameInstanceId == realm && k.UserId == userId).ToListAsync());
    }

    // -----------------------------------------------------------------
    // Presence
    // -----------------------------------------------------------------

    /// <summary>
    /// Stamps when a realm member was last seen (online or away sets trouble's pace). Given a context of its own (the presence
    /// middleware makes one), never the request's, so nothing of the request is saved with it. A row is made only for a member of the
    /// realm. Never throws.
    /// </summary>
    public static async Task SeenAsync(ApplicationDbContext context, Guid realm, string userId, DateTime now, ILogger? logger = null)
    {
        try
        {
            var stale = now.AddSeconds(-30);
            // Back after being away: a new stretch online begins now.
            var away = now - TroubleRules.OnlineFor;
            // And after too long, for what guards are paid: the stretch is kept (KingdomTending.IsPaidAt).
            var unseen = now - GuardRules.PaidWhileAway;
            if (context.Database.IsRelational())
            {
                int done = await context.KingdomTendings
                    .Where(k => k.GameInstanceId == realm && k.UserId == userId && (k.LastSeenAt == null || k.LastSeenAt < stale))
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(k => k.UnseenFrom, k => k.LastSeenAt < unseen ? k.LastSeenAt : k.UnseenFrom)
                        .SetProperty(k => k.UnseenUntil, k => k.LastSeenAt < unseen ? now : k.UnseenUntil)
                        .SetProperty(k => k.OnlineSince, k => k.LastSeenAt == null || k.LastSeenAt < away ? now : k.OnlineSince)
                        .SetProperty(k => k.LastSeenAt, now));
                if (done > 0) return;
            }
            var row = await context.KingdomTendings.FirstOrDefaultAsync(k => k.GameInstanceId == realm && k.UserId == userId);
            if (row != null)
            {
                // Only the in-memory database of the tests gets here with a row to stamp.
                if (row.LastSeenAt == null || row.LastSeenAt < stale)
                {
                    if (row.LastSeenAt < unseen) (row.UnseenFrom, row.UnseenUntil) = (row.LastSeenAt, now);
                    if (row.LastSeenAt == null || row.LastSeenAt < away) row.OnlineSince = now;
                    row.LastSeenAt = now;
                    await context.SaveChangesAsync();
                }
                return;
            }
            if (!await context.PlayerGameData.AnyAsync(p => p.GameInstanceId == realm && p.UserId == userId)) return;
            context.KingdomTendings.Add(new KingdomTending { GameInstanceId = realm, UserId = userId, LastSeenAt = now, OnlineSince = now, ReportedUpTo = now });
            await context.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            // Two requests at once both made the row, or the realm went: the stamp is only a pace, so it is let go.
            logger?.LogDebug(ex, "Presence stamp skipped for {User} in {Realm}.", userId, realm);
        }
    }

    // -----------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------

    /// <summary>The regions of the map trouble comes to for this owner.</summary>
    private static List<WorldRegionData> TendedOf(JsonNode? world, string ownerId) =>
        WorldRegionBlob.ReadAllRegions(world)
            .Where(r => r.OwnerUserId == ownerId && WorldRuleSets.IsBases(r) && TroubleRules.IsTended(r, RegionGenerator.Generate(r)))
            .ToList();

    /// <summary>The owner's places held otherwise, by region: their hunts (offered or open) and places they cleared within the lockout.</summary>
    private async Task<Dictionary<string, List<string>>> InUseAsync(Guid realm, string userId, DateTime now)
    {
        var hunts = await _context.RegionHunts.AsNoTracking()
            .Where(h => h.GameInstanceId == realm && h.UserId == userId && h.State != HuntState.Refilling && h.SiteId != null)
            .Select(h => h.SiteId!).ToListAsync();
        var since = now - SiteRotationRules.Lockout;
        var locked = await _context.PlayerSiteClears.AsNoTracking()
            .Where(c => c.GameInstanceId == realm && c.UserId == userId && c.LastClearedAt > since)
            .Select(c => c.SiteId).ToListAsync();
        return hunts.Concat(locked).Distinct().GroupBy(SiteSpec.RegionIdOf).ToDictionary(g => g.Key, g => g.ToList());
    }

    private async Task<KingdomTending> KingdomAsync(Guid realm, string userId, DateTime now)
    {
        var row = _context.KingdomTendings.Local.FirstOrDefault(k => k.GameInstanceId == realm && k.UserId == userId)
                  ?? await _context.KingdomTendings.FirstOrDefaultAsync(k => k.GameInstanceId == realm && k.UserId == userId);
        if (row != null) return row;
        row = new KingdomTending { GameInstanceId = realm, UserId = userId, ReportedUpTo = now };
        _context.KingdomTendings.Add(row);
        return row;
    }

    /// <summary>Writes the map's copy of a region's trouble when it differs. Returns whether it changed.</summary>
    private static bool Stamp(JsonNode world, WorldRegionData region, TendingState state)
    {
        bool same = Same(region.Troubles, state.Troubles)
                    && (region.Unrest?.AtUtcTicks ?? 0) == (state.Troubles.Count == 0 && state.Unrest.Value <= 0 ? 0 : state.Unrest.AtUtcTicks)
                    && Math.Abs((region.Unrest?.Value ?? 0) - (state.Troubles.Count == 0 && state.Unrest.Value <= 0 ? 0 : state.Unrest.Value)) < 1e-9;
        if (same) return false;
        if (WorldRegionBlob.FindRegion(world, region.RegionId) is not { } node) return false;
        WorldRegionBlob.SetTending(node, state.Troubles, state.Unrest);
        region.Troubles = state.Troubles.Count == 0 ? null : state.Troubles.ToList();
        region.Unrest = state.Unrest;
        return true;
    }

    private static bool Same(List<TroubleStanding>? a, List<TroubleStanding> b)
    {
        if ((a?.Count ?? 0) != b.Count) return false;
        if (a == null) return true;
        return a.Zip(b).All(p => p.First.Id == p.Second.Id && p.First.SiteId == p.Second.SiteId && p.First.ArrivesAtUtcTicks == p.Second.ArrivesAtUtcTicks);
    }

    // -----------------------------------------------------------------
    // The documents
    // -----------------------------------------------------------------

    private const int StateVersion = 1;
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };

    private sealed class StateDocument
    {
        public int v { get; set; }
        public TendingState? s { get; set; }
    }

    /// <summary>The version a document says it is (0 when it says nothing), read before its shape is trusted.</summary>
    private static int VersionOf(string json)
    {
        try { return JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json)?["v"]?.GetValue<int>() ?? 0; }
        catch (Exception) { return 0; }
    }

    /// <summary>The row's state; empty for a missing or older document, null for one written by a newer server (left alone).</summary>
    public static TendingState? ReadState(string json)
    {
        if (VersionOf(json) > StateVersion) return null;
        try
        {
            var doc = JsonSerializer.Deserialize<StateDocument>(string.IsNullOrWhiteSpace(json) ? "{}" : json, Json);
            if (doc == null || doc.v == 0 || doc.s == null) return new TendingState();
            if (doc.v > StateVersion) return null;
            doc.s.Troubles ??= new List<TroubleStanding>();
            doc.s.Unrest ??= new UnrestAnchor();
            return doc.s;
        }
        catch (JsonException)
        {
            return new TendingState();
        }
    }

    internal static string WriteState(TendingState state) =>
        JsonSerializer.Serialize(new StateDocument { v = StateVersion, s = state }, Json);

    internal sealed class Untold
    {
        public string RegionId { get; set; } = string.Empty;
        public int Id { get; set; }
    }

    internal sealed class KingdomDocument
    {
        public int v { get; set; } = StateVersion;
        public List<long> Recent { get; set; } = new();
        public List<Untold> Untold { get; set; } = new();
    }

    /// <summary>The kingdom's document, empty for a missing or older one; null for one a newer server wrote, which is left alone.</summary>
    internal static KingdomDocument? ReadKingdom(string json)
    {
        if (VersionOf(json) > StateVersion) return null;
        try
        {
            var doc = JsonSerializer.Deserialize<KingdomDocument>(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            if (doc == null || doc.v != StateVersion) return new KingdomDocument();
            return doc;
        }
        catch (JsonException)
        {
            return new KingdomDocument();
        }
    }

    internal static string WriteKingdom(KingdomDocument doc) => JsonSerializer.Serialize(doc);
}
