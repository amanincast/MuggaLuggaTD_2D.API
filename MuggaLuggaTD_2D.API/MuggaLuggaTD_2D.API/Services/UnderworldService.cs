using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>Whether the Underworld opens at all (<c>Underworld:Open</c>). Off until its release: shut to everyone, and not listed.</summary>
public sealed record UnderworldSettings(bool Open = false)
{
    public static UnderworldSettings From(IConfiguration configuration) => new(configuration.GetValue("Underworld:Open", false));
}

/// <summary>
/// The Underworld (design underworld §6, §9, Unity repo): who may go, each player's way down, and the Lord of Death's fall. It opens to a
/// whole realm at its first win over the Sovereign this season. Nothing ticks: a refill is settled when someone looks. Its fights are
/// <c>WorldPveService.Underworld.cs</c>. Every write is in the realm's turn, in the season.
/// </summary>
public class UnderworldService
{
    public const string ChangedEvent = "UnderworldChanged";
    private static readonly string World = OtherWorldRules.Key(OtherWorld.Underworld);

    private readonly ApplicationDbContext _context;
    private readonly ISessionLog _sessionLog;
    private readonly UnderworldSettings _settings;
    private readonly LevelCapSettings _levelCap;
    private readonly WarLogService? _warLog;
    private readonly IHubContext<GameHub>? _hub;
    private readonly LetterService? _letters;

    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    public UnderworldService(ApplicationDbContext context, ISessionLog sessionLog, UnderworldSettings? settings = null,
        LevelCapSettings? levelCap = null, WarLogService? warLog = null, IHubContext<GameHub>? hub = null, LetterService? letters = null)
    {
        _letters = letters;
        _context = context;
        _sessionLog = sessionLog;
        _settings = settings ?? new UnderworldSettings();
        _levelCap = levelCap ?? new LevelCapSettings();
        _warLog = warLog;
        _hub = hub;
    }

    // -----------------------------------------------------------------
    // Who may go
    // -----------------------------------------------------------------

    /// <summary>What opened it here this season, or null while it is shut: the realm's first win over the Sovereign, with the switch on.</summary>
    private static async Task<LordFall?> OpenedByAsync(ApplicationDbContext context, UnderworldSettings? settings, Guid realm, int season) =>
        settings is { Open: true } ? await SovereignService.FirstFallAsync(context, realm, season) : null;

    /// <summary>Whether it is open. The same answer for everyone in the realm; a hero's level is asked at the send and at each fight.</summary>
    public static async Task<bool> IsOpenAsync(ApplicationDbContext context, UnderworldSettings? settings, Guid realm) =>
        settings is { Open: true } && await OpenedByAsync(context, settings, realm, await RiftbornWorldService.SeasonAsync(context, realm)) != null;

    public Task<bool> IsOpenAsync(Guid realm) => IsOpenAsync(_context, _settings, realm);

    /// <summary>
    /// Writes to this player that the Underworld is open, once a season, as their letters are read. The one place that does, whoever felled the
    /// Sovereign and whenever: a realm where it fell before the Underworld's release gets its lift of the level cap here too, with the first
    /// letter. Dated now, as a letter dated by an old fall could be dropped as soon as it was sent, and sent again. Nobody is told while the cap
    /// may not lift (<see cref="LevelCapSettings"/>): the letter names it, and once everyone had theirs nothing would lift it.
    /// </summary>
    public async Task TellOpenAsync(Guid realm, string userId)
    {
        if (!_settings.Open || !_levelCap.Lifts || _letters == null || await IsToldAsync(realm, userId) || !await IsOpenAsync(realm)) return;
        Letter? letter = null;
        await RealmLock.QueueAsync(_context, realm, async () =>
        {
            int season = await RiftbornWorldService.SeasonAsync(_context, realm);
            if (await IsToldAsync(realm, userId) || await OpenedByAsync(_context, _settings, realm, season) is not { } opened) return false;
            bool lifted = await RealmLevels.LiftAsync(_context, _sessionLog, _levelCap, realm, RealmLevels.Sovereign, Clock());
            await RoadRecord.NoteAsync(_context, realm, userId, RoadRecord.UnderworldToldKey);
            await _context.SaveChangesAsync();   // the cap is read below
            letter = await _letters.AddAsync(realm, userId, LetterKind.UnderworldOpen, Clock(), $"underworld:{season}:open",
                actorName: (await PlayerNames.OfAsync(_context, new[] { opened.UserId })).GetValueOrDefault(opened.UserId), detail: await CapTextAsync(realm));
            await _context.SaveChangesAsync();   // with its mark, or neither
            if (lifted) await TellAsync(realm, season);
            return true;
        }, ofThisSeason: true);
        if (letter != null) await _letters.DeliverAsync(new[] { letter });
    }

    private Task<bool> IsToldAsync(Guid realm, string userId) => _context.FirstStepsProgress.AsNoTracking()
        .AnyAsync(p => p.GameInstanceId == realm && p.UserId == userId && p.Road != null && p.Road.Contains(RoadRecord.UnderworldToldKey));

    private async Task<string> CapTextAsync(Guid realm) =>
        (await RealmLevels.CapAsync(_context, realm)).ToString(System.Globalization.CultureInfo.InvariantCulture);

    // -----------------------------------------------------------------
    // A player's way down
    // -----------------------------------------------------------------

    /// <summary>A player's regions by number, as stored: one never begun has none.</summary>
    public static async Task<Dictionary<int, UnderworldRegion>> RegionsOfAsync(ApplicationDbContext context, Guid realm, int season, string userId, bool tracked)
    {
        var query = context.UnderworldRegions.Where(r => r.GameInstanceId == realm && r.SeasonNumber == season && r.UserId == userId);
        if (!tracked) query = query.AsNoTracking();
        return (await query.ToListAsync()).ToDictionary(r => r.Region);
    }

    /// <summary>A region's row among <paramref name="rows"/>, made if there is none. Only by what will write it.</summary>
    public static UnderworldRegion RowOf(ApplicationDbContext context, Dictionary<int, UnderworldRegion> rows, Guid realm, int season,
        string userId, int region, int seasonLengthDays)
    {
        if (rows.TryGetValue(region, out var row)) return row;
        row = new UnderworldRegion
        {
            GameInstanceId = realm, SeasonNumber = season, UserId = userId, Region = region, Freed = PathRules.StartFreed(seasonLengthDays),
        };
        context.UnderworldRegions.Add(row);
        return rows[region] = row;
    }

    /// <summary>
    /// Whether the player has gone there themselves. A row can also be made by helping a friend, to keep the one roll they have there
    /// (<see cref="UnderworldRegion.TopDropsJson"/>): that alone is not their way down. A fight begun leaves its plan, and won or lost the place freed or the loss.
    /// </summary>
    public static bool HasGone(UnderworldRegion row, int seasonLengthDays) =>
        row.FirstFreedAt != null || row.DropsJson != null || row.Losses != 0 || row.Step != 0 || row.Freed != PathRules.StartFreed(seasonLengthDays);

    /// <summary>
    /// Fills a freed region again if it is time: held again, a step stronger, its drops to be rolled anew. Refills that came while the player
    /// was away are one. True when it changed.
    /// </summary>
    public static bool Settle(UnderworldRegion row, int seasonLengthDays, DateTime now)
    {
        if (!PathRules.RefillDue(row.GateBrokeAt, now)) return false;
        row.Refill++;
        row.Freed = PathRules.StartFreed(seasonLengthDays);
        row.Step = PathRules.StepAfterRefill(row.Step);
        row.GateBrokeAt = null;
        row.DropsJson = null;
        row.TopDropsJson = null;
        return true;
    }

    /// <summary>Bit n-1 for each region n freed once: what opens the next.</summary>
    public static int FirstFreedMask(IEnumerable<UnderworldRegion> regions) => MaskOf(regions.Where(r => r.FirstFreedAt != null).Select(r => r.Region));

    private static int MaskOf(IEnumerable<int> freed) =>
        freed.Where(n => n >= 1 && n <= UnderworldRules.Regions).Aggregate(0, (mask, n) => mask | (1 << (n - 1)));

    /// <summary>The levels a place is eased for a player stuck there: only until its region is first freed, and never the Lord of Death's.</summary>
    public static int EasedAt(UnderworldRegion? row, int region, int place) =>
        row == null || row.FirstFreedAt != null || UnderworldRules.IsLord(region, place) ? 0
            : PathRules.EasedLevels(PathRules.LossesAt(row.Losses, place));

    // -----------------------------------------------------------------
    // The view
    // -----------------------------------------------------------------

    /// <summary>The world as this player sees it. Writes nothing: a refill that is due is shown as the next fight there will find it.</summary>
    public async Task<UnderworldDto> ViewAsync(Guid realm, string userId)
    {
        var instance = await _context.GameInstances.AsNoTracking().FirstAsync(g => g.Id == realm);
        int season = instance.SeasonNumber, days = instance.SeasonLengthDays;
        var opened = await OpenedByAsync(_context, _settings, realm, season);
        if (opened == null)
            return new UnderworldDto(false, null, null, season, 0, null, null, new List<UnderworldRegionDto>(), new List<UnderworldBannerDto>());

        var rows = await RegionsOfAsync(_context, realm, season, userId, tracked: false);
        var now = Clock();
        foreach (var row in rows.Values) Settle(row, days, now);
        int firstFreed = FirstFreedMask(rows.Values);

        var regions = new List<UnderworldRegionDto>();
        for (int n = 1; n <= UnderworldRules.Regions; n++)
        {
            rows.TryGetValue(n, out var row);
            var places = Enumerable.Range(0, UnderworldRules.Places).Select(place =>
            {
                var rules = UnderworldRules.RulesOf(realm.ToString(), season, n, place);
                return new UnderworldPlaceDto(UnderworldRules.FightLevel(n, place, EasedAt(row, n, place)),
                    UnderworldRules.GatesIn(n, place, rules), rules.ToList());
            }).ToList();
            regions.Add(new UnderworldRegionDto(n, UnderworldRules.RegionId(n), UnderworldRules.IsRegionOpen(n, firstFreed),
                row?.Freed ?? PathRules.StartFreed(days), row?.Step ?? 0, row?.Refill ?? 0, Utc(row?.FirstFreedAt), Utc(row?.GateBrokeAt),
                Utc(PathRules.RefillsAt(row?.GateBrokeAt)), places));
        }

        var falls = await Falls(realm, season).AsNoTracking().OrderBy(f => f.FellAt).ThenBy(f => f.UserId).ToListAsync();
        var freed = (await _context.UnderworldRegions.AsNoTracking()
            .Where(r => r.GameInstanceId == realm && r.SeasonNumber == season).ToListAsync()).Where(r => HasGone(r, days)).ToList();
        var names = await PlayerNames.OfAsync(_context,
            freed.Select(r => r.UserId).Concat(falls.Select(f => f.UserId)).Append(opened.UserId).Distinct().ToArray());
        var banners = freed.GroupBy(r => r.UserId).Select(g => new UnderworldBannerDto(g.Key, names.GetValueOrDefault(g.Key),
                PathRules.ReachedRegion(MaskOf(g.Where(r => r.FirstFreedAt != null).Select(r => r.Region)), UnderworldRules.Regions),
                falls.Any(f => f.UserId == g.Key && !f.GivenUp)))
            .OrderByDescending(b => b.Region).ThenBy(b => b.UserId, StringComparer.Ordinal).ToList();

        var first = falls.FirstOrDefault();
        return new UnderworldDto(true, Utc(opened.FellAt), names.GetValueOrDefault(opened.UserId), season,
            PathRules.ReachedRegion(firstFreed, UnderworldRules.Regions), Utc(falls.FirstOrDefault(f => f.UserId == userId && !f.GivenUp)?.FellAt),
            first == null ? null : new UnderworldLordFellDto(names.GetValueOrDefault(first.UserId), Utc(first.FellAt)!.Value), regions, banners);
    }

    internal static DateTime? Utc(DateTime? at) => at is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : null;

    // -----------------------------------------------------------------
    // What the realm hears
    // -----------------------------------------------------------------

    /// <summary>Whether this player has felled the Lord of Death this season. A win given up by leaving is not theirs.</summary>
    public static Task<bool> FelledAsync(ApplicationDbContext context, Guid realm, int season, string userId) =>
        Falls(context, realm, season).AnyAsync(f => f.UserId == userId && !f.GivenUp);

    private IQueryable<LordFall> Falls(Guid realm, int season) => Falls(_context, realm, season);

    private static IQueryable<LordFall> Falls(ApplicationDbContext context, Guid realm, int season) =>
        context.LordFalls.Where(f => f.GameInstanceId == realm && f.SeasonNumber == season && f.World == World);

    /// <summary>
    /// A player broke a Great Gate for the first time: their banner goes deeper, and the realm's first at each gate is named in the war log.
    /// The Lord of Death's fall is told by <see cref="FellAsync"/>.
    /// </summary>
    public async Task GateBrokenAsync(Guid realm, int season, string userId, int region)
    {
        string detail = region.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // Asked of the log and not of the rows: a player who left took theirs, and the gate was still broken before.
        bool first = !await _context.WarLog.AnyAsync(e => e.GameInstanceId == realm && e.SeasonNumber == season
            && e.Kind == nameof(WarLogKind.UnderworldGateBroken) && e.Detail == detail);
        if (first && _warLog != null)
            await _warLog.RecordAsync(realm, WarLogKind.UnderworldGateBroken, userId, null, null, detail, Clock());
        await TellAsync(realm, season);
    }

    /// <summary>
    /// Writes down that this player felled the Lord of Death, in the realm's turn. The realm's first win lifts its level cap and is told to
    /// everyone. Call it before the win is paid: what is won after the lift counts past the old cap.
    /// </summary>
    /// <returns>Whether it was the realm's first this season; null when this player had felled him already.</returns>
    public async Task<bool?> FellAsync(Guid realm, string userId)
    {
        var now = Clock();
        int season = await RiftbornWorldService.SeasonAsync(_context, realm);
        var mine = await Falls(realm, season).FirstOrDefaultAsync(f => f.UserId == userId);
        if (mine is { GivenUp: false }) return null;

        bool first = !await Falls(realm, season).AnyAsync();
        if (mine != null) mine.GivenUp = false;   // left and came back: when the realm first saw him fall does not move
        else _context.LordFalls.Add(new LordFall { GameInstanceId = realm, SeasonNumber = season, World = World, UserId = userId, FellAt = now });
        await _context.SaveChangesAsync();

        // Asked at each win, as it lifts once: a realm whose first win came before the setting was on gets its lift with the next.
        bool lifted = await RealmLevels.LiftAsync(_context, _sessionLog, _levelCap, realm, RealmLevels.LordOfDeath, now);
        _sessionLog.Log("LORD-OF-DEATH-FELLED", $"realm={realm} season={season} user={userId} first={first} lifted={lifted}");
        if (_warLog != null)
            await _warLog.RecordAsync(realm, WarLogKind.LordOfDeathFelled, userId, null, null, first ? "first" : "", now);
        if (first && _letters != null)
        {
            string? name = (await PlayerNames.OfAsync(_context, new[] { userId })).GetValueOrDefault(userId);
            string cap = await CapTextAsync(realm);
            foreach (var member in await SovereignService.MembersAsync(_context, realm))
                await _letters.SendAsync(realm, member, LetterKind.LordOfDeathFelled, now, $"underworld:{season}:lord", actorName: name, detail: cap);
        }
        await TellAsync(realm, season, lordFell: true);
        return first;
    }

    private async Task TellAsync(Guid realm, int season, bool lordFell = false)
    {
        if (_hub == null) return;
        var told = new UnderworldChangedDto(realm, season, await RealmLevels.CapAsync(_context, realm), lordFell);
        await _context.TellAsync(() => _hub.Clients.Group(realm.ToString()).SendAsync(ChangedEvent, told));
    }

    // -----------------------------------------------------------------
    // Season close, leaving, debug
    // -----------------------------------------------------------------

    /// <summary>
    /// What the Chronicles keep of a season's core worlds, by player: the Underworld's regions they freed (null: they never went down), the worlds
    /// whose last lord they felled or helped a friend fell, and those whose lord fell in the realm, as <see cref="OtherWorldRules.Key"/>s in the
    /// worlds' order. Read before anything is cleared, and whatever the switch says.
    /// </summary>
    public static async Task<Func<string, (int? Road, string Lords, string Realm)>> ChronicleAsync(ApplicationDbContext context, Guid realm, int season)
    {
        var instance = await context.GameInstances.AsNoTracking().Where(g => g.Id == realm).Select(g => new { g.SeasonStartedAt, g.SeasonLengthDays }).FirstAsync();
        var roads = (await context.UnderworldRegions.AsNoTracking().Where(r => r.GameInstanceId == realm && r.SeasonNumber == season).ToListAsync())
            .Where(r => HasGone(r, instance.SeasonLengthDays))
            .GroupBy(r => r.UserId).ToDictionary(g => g.Key, g => g.Count(r => r.FirstFreedAt != null));
        var falls = await context.LordFalls.AsNoTracking().Where(f => f.GameInstanceId == realm && f.SeasonNumber == season)
            .Select(f => new { f.World, f.UserId, f.GivenUp }).ToListAsync();
        var began = instance.SeasonStartedAt;
        string lord = UnderworldRules.PlaceId(UnderworldRules.Regions, UnderworldRules.GreatGate);
        var helped = await context.PveRuns.AsNoTracking()
            .Where(r => r.GameInstanceId == realm && r.CoopGuest == true && r.CoopOutcome == CoopOutcome.Won && r.StartedAt >= began
                        && (r.LocationId == lord || r.LocationId == SovereignRules.FirstSiteId))
            .Select(r => new { r.UserId, r.LocationId }).ToListAsync();
        string riftborn = OtherWorldRules.Key(OtherWorld.Riftborn);
        string Keys(IEnumerable<string> worlds)
        {
            var had = worlds.ToHashSet(StringComparer.Ordinal);
            return string.Join(',', new[] { riftborn, World }.Where(had.Contains));
        }
        string all = Keys(falls.Select(f => f.World));
        return user => (roads.TryGetValue(user, out int freed) ? freed : null,
            Keys(falls.Where(f => f.UserId == user && !f.GivenUp).Select(f => f.World)
                .Concat(helped.Where(h => h.UserId == user).Select(h => h.LocationId == lord ? World : riftborn)
                    .Where(w => falls.Any(f => f.World == w)))), all);   // a win its host never claimed felled nobody
    }

    /// <summary>The season's close: every way down begins at the top. The falls go with the Riftborn's (<see cref="RiftbornWorldService.ResetRealm"/>).</summary>
    public static void ResetRealm(ApplicationDbContext context, Guid realm) =>
        context.UnderworldRegions.RemoveRange(context.UnderworldRegions.Where(r => r.GameInstanceId == realm));

    /// <summary>A player leaves the realm: their way down goes with them. The caller saves.</summary>
    /// <returns>Takes their banner off the realm's map, once the leaving is saved; null when they had none.</returns>
    public static async Task<Func<Task>?> LeaveAsync(ApplicationDbContext context, IHubContext<GameHub>? hub, Guid realm, string userId)
    {
        var rows = await context.UnderworldRegions.Where(r => r.GameInstanceId == realm && r.UserId == userId).ToListAsync();
        if (rows.Count == 0) return null;
        context.UnderworldRegions.RemoveRange(rows);
        if (hub == null) return null;
        var told = new UnderworldChangedDto(realm, rows[0].SeasonNumber, await RealmLevels.CapAsync(context, realm));
        return () => context.TellAsync(() => hub.Clients.Group(realm.ToString()).SendAsync(ChangedEvent, told));
    }

    /// <summary>
    /// Combat Debug: sets one region of the player's way down: what is free, its step, and whether its Great Gate broke long enough ago that it
    /// fills at the next look. The regions above count as freed, so it is open. Drops are rolled anew.
    /// </summary>
    public Task<UnderworldDto> DebugSetRegionAsync(Guid realm, string userId, UnderworldDebugRequest request) =>
        RealmLock.QueueAsync(_context, realm, async () =>
        {
            var instance = await _context.GameInstances.AsNoTracking().FirstAsync(g => g.Id == realm);
            int season = instance.SeasonNumber, days = instance.SeasonLengthDays;
            var rows = await RegionsOfAsync(_context, realm, season, userId, tracked: true);
            int region = Math.Clamp(request.Region, 1, UnderworldRules.Regions);
            var row = RowOf(_context, rows, realm, season, userId, region, days);
            var now = Clock();
            row.Freed = request.Freed & ((1 << UnderworldRules.Places) - 1);
            row.Step = PathRules.Step(request.Step);
            row.DropsJson = null;
            row.TopDropsJson = null;
            if (PathRules.IsHeld(row.Freed, UnderworldRules.GreatGate)) row.GateBrokeAt = null;
            else
            {
                row.FirstFreedAt ??= now;
                row.GateBrokeAt = request.RefillNow ? now - PathRules.RefillAfter : now;
            }
            for (int above = 1; above < region; above++) RowOf(_context, rows, realm, season, userId, above, days).FirstFreedAt ??= now;
            await _context.SaveChangesAsync();
            await TellAsync(realm, season);
            _sessionLog.Log("UNDERWORLD", $"user={userId} realm={realm} region={region} freed={row.Freed} step={row.Step} refillNow={request.RefillNow} (debug)");
            return await ViewAsync(realm, userId);
        }, ofThisSeason: true);
}
