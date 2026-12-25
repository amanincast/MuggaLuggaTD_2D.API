using System.Text.Json;
using Enums;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Models;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>What the server believes of one attempt at the Echo, in good attempts, and of one player's week, in fair shares (riftborn-world §9.4).</summary>
public sealed record SovereignSettings(double MostGoodAttempts = SovereignRules.MostGoodAttempts, double MostShares = SovereignRules.MostShares)
{
    public static SovereignSettings From(IConfiguration configuration) =>
        new(configuration.GetValue("Sovereign:MostGoodAttempts", SovereignRules.MostGoodAttempts),
            configuration.GetValue("Sovereign:MostShares", SovereignRules.MostShares));
}

public enum SovereignError { None, NoSuchAttempt, NoChest, NothingToRoll }

/// <summary>
/// The Sovereign Beyond itself is in <c>SovereignService.First.cs</c> (worlds-story §4.4). Here is its Echo (design riftborn-world §9, Unity
/// repo; next-direction #22): the realm's one foe and its one pool. It wakes 18 hours after the realm first fells the Sovereign, and as
/// long after each fall of its own; a standing one is taken down attempt by attempt, by what each player's
/// client reports and the server believes (<see cref="SovereignRules"/>).
///
/// <para><b>Nothing ticks.</b> <see cref="SettleAsync"/> brings a realm up to now: a waking due, a week it stood through, attempts
/// whose time is up. Every write does that first, and a read only when something is due.</para>
/// <para><b>Every write is in the realm's turn</b> (<see cref="RealmLock.QueueAsync{T}"/>), so two players can't both take the last
/// of the pool, and nothing counts once the season's bell has rung: the close pays what was done by then
/// (<see cref="ScoreStandingAsync"/>).</para>
/// </summary>
public partial class SovereignService
{
    /// <summary>The hub's event: the Echo woke, was hurt, went on or fell, or the Sovereign itself was felled.</summary>
    public const string ChangedEvent = "RiftbornSovereignChanged";

    private readonly ApplicationDbContext _context;
    private readonly IGameContentProvider _content;
    private readonly ItemLedgerService _items;
    private readonly MaterialWalletService _wallet;
    private readonly ISessionLog _sessionLog;
    private readonly SovereignSettings _settings;
    private readonly LevelCapSettings _levelCap;
    private readonly RealmPresence? _presence;
    private readonly LetterService? _letters;
    private readonly WarLogService? _warLog;
    private readonly SeasonScoreService? _scores;
    private readonly IHubContext<GameHub>? _hub;

    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    public SovereignService(ApplicationDbContext context, IGameContentProvider content, ItemLedgerService items, MaterialWalletService wallet,
        ISessionLog sessionLog, SovereignSettings? settings = null, RealmPresence? presence = null, LetterService? letters = null,
        WarLogService? warLog = null, SeasonScoreService? scores = null, IHubContext<GameHub>? hub = null,
        LevelCapSettings? levelCap = null)
    {
        _levelCap = levelCap ?? new LevelCapSettings();
        _context = context;
        _content = content;
        _items = items;
        _wallet = wallet;
        _sessionLog = sessionLog;
        _settings = settings ?? new SovereignSettings();
        _presence = presence;
        _letters = letters;
        _warLog = warLog;
        _scores = scores;
        _hub = hub;
    }

    // -----------------------------------------------------------------
    // Reading
    // -----------------------------------------------------------------

    /// <summary>The Sovereign and its Echo as this member of the realm sees them.</summary>
    public async Task<RiftbornSovereignDto> ViewAsync(Guid realm, string userId)
    {
        if (await IsDueAsync(realm))
            await RealmLock.QueueAsync(_context, realm, async () => { await SettleAsync(realm); return true; });

        var instance = await _context.GameInstances.AsNoTracking().FirstAsync(g => g.Id == realm);
        var waking = await LastAsync(realm, instance.SeasonNumber, tracked: false);
        var chests = await _context.RiftbornShares.AsNoTracking()
            .Where(s => s.UserId == userId && s.ChestRarity != null && s.ChestOpenedAt == null
                        && s.Waking.GameInstanceId == realm && s.Waking.SeasonNumber == instance.SeasonNumber)
            .OrderBy(s => s.Waking.Number)
            .Select(s => new SovereignChestDto(s.Waking.Number, s.ChestRarity!.Value, s.Amount)).ToListAsync();
        var part = await PartAsync(realm, instance.SeasonNumber, userId, waking);
        var next = waking != null ? NextOf(waking, instance.SeasonEndsAt)
            : EchoWakesAt(await FirstFallAsync(_context, realm, instance.SeasonNumber), instance.SeasonEndsAt);
        return new RiftbornSovereignDto(instance.SeasonNumber, waking?.Number ?? 0, waking?.Pool ?? 0, waking?.Left ?? 0,
            Utc(waking?.WokeAt), Utc(next), Utc(waking?.FellAt), part, chests,
            await FirstViewAsync(realm, instance.SeasonNumber, userId, part.MayFight));
    }

    private async Task<SovereignPartDto> PartAsync(Guid realm, int season, string userId, RiftbornWaking? waking)
    {
        bool may = await HasFinishedAsync(realm, season, userId);
        long most = SovereignRules.MostByPlayer(_settings.MostShares);
        if (waking == null) return new SovereignPartDto(may, SovereignRules.AttemptsPerWindow, null, 0, 0, most, 0);
        var share = await ShareAsync(waking.Id, userId);
        var (left, again) = await AttemptsAsync(realm, userId, Clock());
        return new SovereignPartDto(may, left, Utc(again), share?.Amount ?? 0, share != null && share.Week == waking.Weeks ? share.WeekAmount : 0,
            most, share?.Attempts ?? 0);
    }

    /// <summary>The player's own clock, so one waking's spent attempts still count when the next comes soon after (§9.2).</summary>
    private async Task<(int Left, DateTime? AllAgainAt)> AttemptsAsync(Guid realm, string userId, DateTime now) =>
        SovereignRules.Attempts(await _context.RiftbornAttempts.AsNoTracking()
            .Where(a => a.GameInstanceId == realm && a.UserId == userId).Select(a => a.BeganAt).ToListAsync(), now);

    /// <summary>The season's latest waking, or null while it has not woken.</summary>
    private Task<RiftbornWaking?> LastAsync(Guid realm, int season, bool tracked)
    {
        var query = _context.RiftbornWakings.Where(w => w.GameInstanceId == realm && w.SeasonNumber == season);
        return (tracked ? query : query.AsNoTracking()).OrderByDescending(w => w.Number).FirstOrDefaultAsync();
    }

    private Task<RiftbornShare?> ShareAsync(Guid waking, string userId) =>
        _context.RiftbornShares.FirstOrDefaultAsync(s => s.WakingId == waking && s.UserId == userId);

    private static DateTime? Utc(DateTime? at) => at is { } when ? DateTime.SpecifyKind(when, DateTimeKind.Utc) : null;

    private static DateTime? NextOf(RiftbornWaking waking, DateTime seasonEnds)
    {
        if (waking.FellAt is { } fell)
        {
            var again = SovereignRules.WakesAgain(fell);
            return SovereignRules.MayWake(again, seasonEnds) ? again : null;
        }
        var goesOn = SovereignRules.NextDay(waking.WokeAt, waking.Weeks);
        return goesOn < seasonEnds ? goesOn : null;
    }

    // -----------------------------------------------------------------
    // Who has finished their road
    // -----------------------------------------------------------------

    /// <summary>The last region of every road freed this season.</summary>
    private static IQueryable<RiftbornRegion> LastRegions(ApplicationDbContext context, Guid realm, int season) =>
        context.RiftbornRegions.AsNoTracking().Where(r => r.Region == RiftbornWorldRules.RegionsPerRoad && r.FirstFreedAt != null
            && r.Traveller.GameInstanceId == realm && r.Traveller.SeasonNumber == season);

    private Task<bool> HasFinishedAsync(Guid realm, int season, string userId) =>
        LastRegions(_context, realm, season).AnyAsync(r => r.Traveller.UserId == userId);

    /// <summary>Who a waking counts: kept on it, so that one who leaves takes their own part and nobody else's.</summary>
    public sealed record CountedPlayers(List<string> Members)
    {
        public int Count => Math.Max(1, Members.Count);
        public string Write() => JsonSerializer.Serialize(this);

        public static CountedPlayers Read(string? json)
        {
            try
            {
                var read = string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<CountedPlayers>(json);
                return new CountedPlayers(read?.Members ?? new());
            }
            catch (JsonException) { return new CountedPlayers(new List<string>()); }
        }
    }

    /// <summary>How many members seen in the last three days have finished their road.</summary>
    private async Task<int> FinishersSeenAsync(Guid realm, int season, DateTime now)
    {
        var since = now - SovereignRules.SeenWithin;
        var members = await _context.PlayerGameData.AsNoTracking().Where(p => p.GameInstanceId == realm)
            .Select(p => new { p.UserId, p.UpdatedAt }).ToListAsync();
        var online = _presence?.SeenSince(realm, since) ?? new HashSet<string>();
        var seen = members.Where(m => m.UpdatedAt >= since || online.Contains(m.UserId)).Select(m => m.UserId).Distinct().ToList();
        var finishers = (await LastRegions(_context, realm, season).Select(r => r.Traveller.UserId).ToListAsync()).ToHashSet(StringComparer.Ordinal);
        return seen.Count(finishers.Contains);
    }

    // -----------------------------------------------------------------
    // Bringing it up to now
    // -----------------------------------------------------------------

    /// <summary>Whether a look has anything to settle, so that most reads take no lock.</summary>
    private async Task<bool> IsDueAsync(Guid realm)
    {
        var now = Clock();
        var instance = await _context.GameInstances.AsNoTracking().FirstOrDefaultAsync(g => g.Id == realm);
        if (instance == null || instance.SeasonHasExpired(now)) return false;
        var last = await LastAsync(realm, instance.SeasonNumber, tracked: false);
        if (last == null)
            return EchoWakesAt(await FirstFallAsync(_context, realm, instance.SeasonNumber), instance.SeasonEndsAt) is { } first && first <= now;
        if (NextOf(last, instance.SeasonEndsAt) is { } next && next <= now) return true;
        var over = now - SovereignRules.AttemptEndsAfter;
        return await _context.RiftbornAttempts.AnyAsync(a => a.GameInstanceId == realm && a.ClosedAt == null && a.BeganAt <= over);
    }

    /// <summary>
    /// Brings the realm's Echo up to now, in the realm's turn: wakes it when it is due, stamped with when that was, sends a
    /// standing one on into its next week, and closes attempts whose time is up. Returns the season's latest waking, or null
    /// while it sleeps. After the season's bell it changes nothing.
    /// </summary>
    public async Task<RiftbornWaking?> SettleAsync(Guid realm)
    {
        var now = Clock();
        var instance = await _context.GameInstances.AsNoTracking().FirstAsync(g => g.Id == realm);
        int season = instance.SeasonNumber;
        var waking = await LastAsync(realm, season, tracked: true);
        if (instance.SeasonHasExpired(now)) return waking;
        // Most looks and reports find nothing due, and must not hold everyone's companies.
        if (!await IsDueAsync(realm)) return waking;
        // What it pays comes after the companies, as everywhere: their own settling takes them first too.
        await AutoFightService.HoldCompaniesAsync(_context, realm);

        await CloseOverdueAsync(realm, now);

        if (waking == null)
        {
            var first = await FirstFallAsync(_context, realm, season);
            if (EchoWakesAt(first, instance.SeasonEndsAt) is not { } at || at > now) return null;
            waking = await WakeAsync(instance, 1, at, now, first!.UserId);
        }
        // As many weeks as have passed since anyone looked.
        while (NextOf(waking, instance.SeasonEndsAt) is { } next && next <= now)
        {
            if (waking.FellAt != null)
            {
                waking = await WakeAsync(instance, waking.Number + 1, next, now, null);
                continue;
            }
            int finished = await FinishersSeenAsync(realm, season, now);
            waking.Weeks++;
            (waking.Pool, waking.Left) = SovereignRules.AfterAWeek(waking.Pool, waking.Left, finished);
            await _context.SaveChangesAsync();
            _sessionLog.Log("SOVEREIGN", $"realm={realm} season={season} waking={waking.Number} goes on week={waking.Weeks + 1} left={waking.Left}/{waking.Pool}");
            await TellAsync(waking);
        }
        return waking;
    }

    private async Task<RiftbornWaking> WakeAsync(GameInstance instance, int number, DateTime at, DateTime now, string? by)
    {
        var counted = new CountedPlayers(await MembersAsync(instance.Id));
        long pool = SovereignRules.Pool(counted.Count);
        var waking = new RiftbornWaking
        {
            GameInstanceId = instance.Id, SeasonNumber = instance.SeasonNumber, Number = number, WokeAt = at,
            PlayersCounted = counted.Count, CountedJson = counted.Write(), Pool = pool, Left = pool,
        };
        _context.RiftbornWakings.Add(waking);
        await _context.SaveChangesAsync();

        _sessionLog.Log("SOVEREIGN", $"realm={instance.Id} season={instance.SeasonNumber} woke number={number} counted={counted.Count} pool={pool} by={by ?? "-"}");
        if (_warLog != null)
            await _warLog.RecordAsync(instance.Id, WarLogKind.SovereignWoke, by, null, null, number.ToString(), at);
        if (_letters != null)
        {
            string? name = by == null ? null : (await PlayerNames.OfAsync(_context, new[] { by })).GetValueOrDefault(by);
            foreach (var member in await MembersAsync(instance.Id))
                await _letters.SendAsync(instance.Id, member, LetterKind.SovereignWoke, at, $"sovereign:{waking.Id}:woke",
                    subjectId: waking.Id.ToString(), actorName: name, detail: number.ToString());
        }
        await TellAsync(waking);
        return waking;
    }

    private Task<List<string>> MembersAsync(Guid realm) => MembersAsync(_context, realm);

    /// <summary>Everyone in the realm, for what is told to all of them.</summary>
    internal static async Task<List<string>> MembersAsync(ApplicationDbContext context, Guid realm) =>
        await context.PlayerGameData.AsNoTracking().Where(p => p.GameInstanceId == realm).Select(p => p.UserId).Distinct().ToListAsync();

    private Task TellAsync(RiftbornWaking waking) => TellAsync(_context, _hub, waking);

    /// <summary>Tells the realm how it stands, once what changed is saved.</summary>
    private static async Task TellAsync(ApplicationDbContext context, IHubContext<GameHub>? hub, RiftbornWaking waking)
    {
        if (hub == null) return;
        var told = new RiftbornSovereignChangedDto(waking.SeasonNumber, waking.Number, waking.Pool, waking.Left, Utc(waking.FellAt),
            await RealmLevels.CapAsync(context, waking.GameInstanceId), waking.GameInstanceId);
        await context.TellAsync(() => hub.Clients.Group(waking.GameInstanceId.ToString()).SendAsync(ChangedEvent, told));
    }

    // -----------------------------------------------------------------
    // An attempt (§9.2, §9.4)
    // -----------------------------------------------------------------

    /// <summary>
    /// The waking of an attempt already begun as <paramref name="runId"/>, for a begin sent again, or why it can't be had again:
    /// never once a report is in, so nobody quits a bad start and goes again.
    /// </summary>
    public async Task<(RiftbornWaking? Waking, string? Why)> AgainAsync(Guid runId)
    {
        var attempt = await _context.RiftbornAttempts.AsNoTracking().Include(a => a.Waking).FirstOrDefaultAsync(a => a.RunId == runId);
        return attempt == null || attempt.ReportedAt != null || attempt.ClosedAt != null
            ? (null, "That attempt has been fought already.")
            : (attempt.Waking, null);
    }

    /// <summary>The standing Echo this player may try now, or why not. Their attempt still open, if any, ends here with what it has.</summary>
    public async Task<(RiftbornWaking? Waking, string? Why)> StandingForAsync(Guid realm, string userId)
    {
        var now = Clock();
        var waking = await SettleAsync(realm);
        var instance = await _context.GameInstances.AsNoTracking().FirstAsync(g => g.Id == realm);
        if (instance.SeasonHasExpired(now)) return (null, "The season is over.");
        if (!await HasFinishedAsync(realm, instance.SeasonNumber, userId))
            return (null, "Only those who have freed the last region of their road may stand against it.");
        if (waking == null) return (null, "The Echo sleeps.");
        if (waking.FellAt != null) return (null, "The Echo has fallen. It will wake again.");

        var unfinished = await _context.RiftbornAttempts
            .Where(a => a.GameInstanceId == realm && a.UserId == userId && a.ClosedAt == null).ToListAsync();
        if (unfinished.Count > 0) await AutoFightService.HoldCompaniesAsync(_context, realm);   // before what closing one pays
        foreach (var open in unfinished) await CloseAsync(open, now);

        var (left, again) = await AttemptsAsync(realm, userId, now);
        if (left > 0) return (waking, null);
        var wait = again!.Value - now;
        return (null, $"All {SovereignRules.AttemptsPerWindow} attempts are spent. You have them again in " +
                      (wait.TotalHours >= 1 ? $"{(int)wait.TotalHours} h {wait.Minutes} min." : $"{Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes))} min."));
    }

    /// <summary>Spends an attempt on <paramref name="run"/>. The caller saves it with the run.</summary>
    public async Task SpendAsync(RiftbornWaking waking, PveRun run)
    {
        var share = await ShareAsync(waking.Id, run.UserId);
        if (share == null)
            _context.RiftbornShares.Add(share = new RiftbornShare { WakingId = waking.Id, UserId = run.UserId, Week = waking.Weeks });
        share.Attempts++;
        _context.RiftbornAttempts.Add(new RiftbornAttempt
        {
            WakingId = waking.Id, GameInstanceId = run.GameInstanceId, UserId = run.UserId, RunId = run.Id, BeganAt = run.StartedAt,
        });
    }

    /// <summary>
    /// A client's word on its attempt: the damage so far, and whether it is over. What is believed only rises, is bounded by how
    /// long the attempt has gone on, by the player's most for the week and by what is left, and is nothing once the Sovereign has
    /// fallen or the season's bell has rung. The same report twice adds nothing, and one after the end answers with what it was.
    /// </summary>
    public async Task<(SovereignError Error, SovereignReportResponse? Response)> ReportAsync(Guid realm, string userId, Guid runId, long total, bool final)
    {
        // Asked before the queue: a made-up run must not hold the realm.
        var known = await _context.RiftbornAttempts.AsNoTracking().Include(a => a.Waking)
            .FirstOrDefaultAsync(a => a.RunId == runId && a.GameInstanceId == realm && a.UserId == userId);
        if (known == null) return (SovereignError.NoSuchAttempt, null);
        if (known.ClosedAt != null) return (SovereignError.None, await AnswerAsync(known));
        return await RealmLock.QueueAsync(_context, realm, async () =>
        {
            await SettleAsync(realm);
            var attempt = await _context.RiftbornAttempts.Include(a => a.Waking)
                .FirstOrDefaultAsync(a => a.RunId == runId && a.GameInstanceId == realm && a.UserId == userId);
            if (attempt == null) return (SovereignError.NoSuchAttempt, (SovereignReportResponse?)null);

            var now = Clock();
            var waking = attempt.Waking;
            var instance = await _context.GameInstances.AsNoTracking().FirstAsync(g => g.Id == realm);
            if (attempt.ClosedAt == null)
            {
                bool first = attempt.ReportedAt == null;
                attempt.ReportedAt ??= now;
                if (waking.FellAt == null && !instance.SeasonHasExpired(now)) await TakeAsync(waking, attempt, total, now, first);
                if (final) await CloseAsync(attempt, now);
                await _context.SaveChangesAsync();
            }

            return (SovereignError.None, (SovereignReportResponse?)await AnswerAsync(attempt));
        }, ofThisSeason: true);
    }

    /// <summary>How an attempt stands: all of it about its own waking.</summary>
    private async Task<SovereignReportResponse> AnswerAsync(RiftbornAttempt attempt)
    {
        var waking = attempt.Waking;
        var share = await ShareAsync(waking.Id, attempt.UserId);
        return new SovereignReportResponse(attempt.Total, attempt.ClosedAt != null, attempt.Shards, waking.Number, waking.Pool, waking.Left,
            Utc(waking.FellAt), await PartAsync(attempt.GameInstanceId, waking.SeasonNumber, attempt.UserId, waking), share?.ChestRarity);
    }

    /// <summary>Takes what is believed of <paramref name="total"/> off the pool, and fells the Echo with the last of it.</summary>
    private async Task TakeAsync(RiftbornWaking waking, RiftbornAttempt attempt, long total, DateTime now, bool first)
    {
        double seconds = (now - attempt.BeganAt).TotalSeconds;
        long most = SovereignRules.MostBy(seconds, _settings.MostGoodAttempts);
        // Held to what can be believed before anything is taken from it: long.MinValue less the total so far would wrap round to a fortune.
        long asked = Math.Max(0, Math.Clamp(total, 0, most) - attempt.Total);
        // A cap is told of when it is met, not each time it is asked again.
        if (total > most && (asked > 0 || first))
            _sessionLog.Log("SOVEREIGN-CAP", $"realm={waking.GameInstanceId} user={attempt.UserId} run={attempt.RunId} attempt reported={total} " +
                $"most={most} after={seconds:F0}s");

        var share = await ShareAsync(waking.Id, attempt.UserId);
        if (share == null) _context.RiftbornShares.Add(share = new RiftbornShare { WakingId = waking.Id, UserId = attempt.UserId });
        if (share.Week != waking.Weeks) (share.Week, share.WeekAmount) = (waking.Weeks, 0);
        long room = Math.Max(0, SovereignRules.MostByPlayer(_settings.MostShares) - share.WeekAmount);
        if (asked > room && (room > 0 || first))
            _sessionLog.Log("SOVEREIGN-CAP", $"realm={waking.GameInstanceId} user={attempt.UserId} run={attempt.RunId} week={share.WeekAmount} asked={asked} room={room}");

        long taken = Math.Min(asked, Math.Min(room, waking.Left));
        if (taken <= 0) return;
        attempt.Total += taken;
        share.Amount += taken;
        share.WeekAmount += taken;
        waking.Left -= taken;
        if (waking.Left == 0) waking.FellAt = now;
        await _context.SaveChangesAsync();
        if (waking.FellAt != null) await FallAsync(waking, attempt.UserId);
        await TellAsync(waking);
    }

    /// <summary>Ends an attempt with what it has, and pays its Rift Shards: once, whoever ends it.</summary>
    private async Task CloseAsync(RiftbornAttempt attempt, DateTime now)
    {
        if (attempt.ClosedAt != null) return;
        attempt.ClosedAt = now;
        attempt.Shards = SovereignRules.Shards(attempt.Total);
        var run = await _context.PveRuns.FirstOrDefaultAsync(r => r.Id == attempt.RunId);
        if (run != null) run.ClaimedAt ??= now;
        await _context.SaveChangesAsync();
        if (attempt.Shards > 0)
            await _wallet.GrantAsync(attempt.GameInstanceId, attempt.UserId, ShardsOf(attempt.Shards), $"sovereign run={attempt.RunId}");
        _sessionLog.Log("SOVEREIGN-ATTEMPT", $"realm={attempt.GameInstanceId} user={attempt.UserId} run={attempt.RunId} total={attempt.Total} " +
            $"seconds={(now - attempt.BeganAt).TotalSeconds:F0} shards={attempt.Shards}");
    }

    private static List<MaterialGrant> ShardsOf(int count) => new() { new MaterialGrant { MaterialName = RiftLoot.ShardName, Quantity = count } };

    private async Task CloseOverdueAsync(Guid realm, DateTime now)
    {
        var over = now - SovereignRules.AttemptEndsAfter;
        foreach (var attempt in await _context.RiftbornAttempts
                     .Where(a => a.GameInstanceId == realm && a.ClosedAt == null && a.BeganAt <= over).ToListAsync())
            await CloseAsync(attempt, now);
    }

    // -----------------------------------------------------------------
    // Its fall (§9.3)
    // -----------------------------------------------------------------

    /// <summary>It fell: everyone who hurt it has a chest by their part, and those still in the realm their points and a letter.</summary>
    private async Task FallAsync(RiftbornWaking waking, string by)
    {
        var shares = await _context.RiftbornShares.Where(s => s.WakingId == waking.Id && s.Amount > 0).ToListAsync();
        var had = (await _context.RiftbornShares.AsNoTracking()
            .Where(s => s.HoldsInfluence && s.Waking.GameInstanceId == waking.GameInstanceId && s.Waking.SeasonNumber == waking.SeasonNumber)
            .Select(s => s.UserId).ToListAsync()).ToHashSet(StringComparer.Ordinal);
        foreach (var share in shares)
        {
            share.ChestRarity = SovereignRules.ChestRarity(share.Amount);
            share.HoldsInfluence = SovereignRules.HoldsInfluence(share.Amount, had.Contains(share.UserId), Random.Shared.NextDouble());
        }
        await _context.SaveChangesAsync();

        var members = (await MembersAsync(waking.GameInstanceId)).ToHashSet(StringComparer.Ordinal);
        var here = shares.Where(s => members.Contains(s.UserId)).ToList();
        if (_scores != null)
            await _scores.AwardManyAsync(waking.GameInstanceId, here.Select(s => (s.UserId, SovereignRules.Points(s.Amount))).ToList(), SeasonDeed.SovereignHurt, waking.FellAt);
        // The Sovereign's own first fall lifts the cap (FellAsync). This is for a realm felled while the setting was off, whose winners can't win again.
        if (await FirstFallAsync(_context, waking.GameInstanceId, waking.SeasonNumber) != null)
            await RealmLevels.LiftAsync(_context, _sessionLog, _levelCap, waking.GameInstanceId, RealmLevels.Sovereign, waking.FellAt ?? Clock());
        if (_warLog != null)
            await _warLog.RecordAsync(waking.GameInstanceId, WarLogKind.SovereignFell, by, null, null, waking.Number.ToString(), waking.FellAt);
        if (_letters != null)
            foreach (var share in here)
                await _letters.SendAsync(waking.GameInstanceId, share.UserId, LetterKind.SovereignFell, waking.FellAt!.Value, FellKey(waking.Id),
                    subjectId: waking.Id.ToString(),
                    detail: FormattableString.Invariant($"{waking.Number}:{share.Amount}:{share.ChestRarity}:{SovereignRules.Points(share.Amount):0}"));
        _sessionLog.Log("SOVEREIGN", $"realm={waking.GameInstanceId} season={waking.SeasonNumber} waking={waking.Number} fell by={by} shares={shares.Count}");
    }

    private static string FellKey(Guid waking) => $"sovereign:{waking}:fell";

    /// <summary>
    /// Opens this player's chest from a fall: rolled now, granted in the same change that marks it open. Asked again (its answer was
    /// lost), it gives the same pieces back rather than new ones.
    /// </summary>
    public Task<(SovereignError Error, SovereignChestResponse? Chest)> OpenChestAsync(Guid realm, string userId, int number) =>
        RealmLock.QueueAsync(_context, realm, async () =>
        {
            int season = await RiftbornWorldService.SeasonAsync(_context, realm);
            var share = await _context.RiftbornShares.FirstOrDefaultAsync(s => s.UserId == userId
                && s.Waking.GameInstanceId == realm && s.Waking.SeasonNumber == season && s.Waking.Number == number);
            if (share?.ChestRarity is not { } rarity) return (SovereignError.NoChest, (SovereignChestResponse?)null);

            string source = $"sovereign chest={share.Id}";
            if (share.ChestOpenedAt != null)
            {
                var had = (await _items.HeldAsync(realm, userId)).Where(g => g.Source == source)
                    .Select(g => JsonSerializer.Deserialize<ItemSaveData>(g.ItemJson)).OfType<ItemSaveData>().ToList();
                return (SovereignError.None, ChestOf(rarity, had));
            }

            var templates = _content.DroppableItems.ToList();
            var pieces = QuestRules.RollChest(templates, Random.Shared, RiftbornWorldRules.PrizeLevel, rarity, SovereignRules.LowestGearTier);
            if (share.HoldsInfluence && SovereignRules.Piece(templates, Random.Shared, await RealmRarities.OddsAsync(_context, realm)) is { } legs) pieces.Add(legs);
            if (pieces.Count == 0) return (SovereignError.NothingToRoll, null);
            share.ChestOpenedAt = Clock();
            await _context.SaveChangesAsync();
            await _items.GrantAsync(realm, userId, pieces, source);
            if (_letters != null) await _letters.AttachPiecesAsync(realm, userId, FellKey(share.WakingId), pieces.Select(p => p.Id));
            _sessionLog.Log("SOVEREIGN-CHEST", $"realm={realm} user={userId} waking={number} rarity={rarity} items={pieces.Count} influence={share.HoldsInfluence}");
            return (SovereignError.None, ChestOf(rarity, pieces));
        }, ofThisSeason: true);

    private static SovereignChestResponse ChestOf(ItemRarityTypes rarity, List<ItemSaveData> pieces) =>
        new(rarity, pieces, pieces.FirstOrDefault(p => p.BossInfluence == BossInfluenceRules.LongVigil)?.Id);

    // -----------------------------------------------------------------
    // The season's end, and leaving
    // -----------------------------------------------------------------

    /// <summary>
    /// The season closes with it standing: what was done to it scores (§9.3), straight onto the rows about to be ranked. No chest.
    /// Inside the close, which saves; the tables go later in the same save (<see cref="RiftbornWorldService.ResetRealm"/>).
    /// </summary>
    public static async Task ScoreStandingAsync(ApplicationDbContext context, ISessionLog log, Guid realm, int season, IReadOnlyList<SeasonScore> scores)
    {
        var shares = await context.RiftbornShares.AsNoTracking()
            .Where(s => s.Amount > 0 && s.Waking.GameInstanceId == realm && s.Waking.SeasonNumber == season && s.Waking.FellAt == null)
            .Select(s => new { s.UserId, s.Amount }).ToListAsync();
        foreach (var share in shares)
        {
            var score = scores.FirstOrDefault(s => s.UserId == share.UserId);
            if (score == null) continue;   // left the realm
            double points = SovereignRules.Points(share.Amount);
            score.SettledPoints += points;
            score.ClearingPoints += points;
            log.Log("SEASON-DEED", $"instance={realm} user={share.UserId} deed={SeasonDeed.SovereignHurt} points={points:F0} (at the close)");
        }
    }

    /// <summary>
    /// The shards of attempts still open as the season closes: goods outlive an ordinary close, so they are owed. Straight onto the
    /// rows, in the close's own save.
    /// </summary>
    public static async Task PayOpenAsync(ApplicationDbContext context, ISessionLog log, Guid realm)
    {
        var open = await context.RiftbornAttempts.AsNoTracking().Where(a => a.GameInstanceId == realm && a.ClosedAt == null && a.Total > 0)
            .Select(a => new { a.UserId, a.RunId, a.Total }).ToListAsync();
        var wallet = new MaterialWalletService(context, log, Microsoft.Extensions.Logging.Abstractions.NullLogger<MaterialWalletService>.Instance);
        foreach (var attempt in open)
        {
            int shards = SovereignRules.Shards(attempt.Total);
            if (shards == 0) continue;
            await wallet.GrantAsync(realm, attempt.UserId, ShardsOf(shards), $"sovereign run={attempt.RunId} (season closed)");
        }
    }

    /// <summary>
    /// A player leaves the realm: their attempts go, and the part of a standing pool that was theirs, if they were counted in it.
    /// What they did to it stays done, and their share is kept, so coming back starts nothing afresh. The caller saves.
    /// </summary>
    /// <returns>Tells the realm of a pool that shrank, once the leaving is saved; null when none did.</returns>
    public static async Task<Func<Task>?> LeaveAsync(ApplicationDbContext context, IHubContext<GameHub>? hub, Guid realm, string userId)
    {
        context.RiftbornAttempts.RemoveRange(context.RiftbornAttempts.Where(a => a.GameInstanceId == realm && a.UserId == userId));
        // Their own win goes with them; that the lord has fallen in this realm does not.
        foreach (var fall in await context.LordFalls.Where(f => f.GameInstanceId == realm && f.UserId == userId).ToListAsync()) fall.GivenUp = true;

        int season = await RiftbornWorldService.SeasonAsync(context, realm);
        var waking = await context.RiftbornWakings.Where(w => w.GameInstanceId == realm && w.SeasonNumber == season)
            .OrderByDescending(w => w.Number).FirstOrDefaultAsync();
        if (waking == null || waking.FellAt != null) return null;
        var counted = CountedPlayers.Read(waking.CountedJson);
        if (!counted.Members.Remove(userId)) return null;
        waking.CountedJson = counted.Write();
        if (counted.Count >= waking.PlayersCounted) return null;
        waking.PlayersCounted = counted.Count;
        (waking.Pool, waking.Left) = SovereignRules.Shrunk(waking.Pool, waking.Left, counted.Count);
        return () => TellAsync(context, hub, waking);
    }

    // -----------------------------------------------------------------
    // Debug (Development only; Combat Debug, Other Worlds)
    // -----------------------------------------------------------------

    /// <summary>Fells the Sovereign for this player or for nobody; wakes the Echo, sets what is left, gives this player's attempts back, or brings its next day.</summary>
    public Task DebugAsync(Guid realm, string userId, SovereignDebugRequest request) =>
        RealmLock.QueueAsync(_context, realm, async () =>
        {
            var instance = await _context.GameInstances.AsNoTracking().FirstAsync(g => g.Id == realm);
            var waking = await LastAsync(realm, instance.SeasonNumber, tracked: true);
            var now = Clock();
            switch (request.Action)
            {
                case "felled":
                    await FellAsync(realm, userId);
                    break;
                case "unfelled":
                    _context.LordFalls.RemoveRange(await Falls(_context, realm, instance.SeasonNumber).ToListAsync());
                    await _context.SaveChangesAsync();
                    await TellFelledAsync(realm, instance.SeasonNumber);
                    break;
                case "wake" when waking == null || waking.FellAt != null:
                    await WakeAsync(instance, (waking?.Number ?? 0) + 1, now, now, userId);
                    break;
                case "left" when waking is { FellAt: null }:
                    waking.Left = Math.Clamp(request.Left, 1, waking.Pool);
                    await _context.SaveChangesAsync();
                    await TellAsync(waking);
                    break;
                case "attempts" when waking != null:
                    foreach (var spent in await _context.RiftbornAttempts.Where(a => a.GameInstanceId == realm && a.UserId == userId).ToListAsync())
                    {
                        await CloseAsync(spent, now);
                        spent.BeganAt = now - SovereignRules.Window - TimeSpan.FromMinutes(1);
                    }
                    await _context.SaveChangesAsync();
                    break;
                case "week" when waking == null:
                    foreach (var fall in await Falls(_context, realm, instance.SeasonNumber).ToListAsync()) fall.FellAt -= SovereignRules.LiesFor;
                    await _context.SaveChangesAsync();
                    await SettleAsync(realm);
                    break;
                case "week":
                    if (waking.FellAt != null) waking.FellAt -= SovereignRules.LiesFor;
                    else waking.WokeAt -= SovereignRules.Week;
                    await _context.SaveChangesAsync();
                    await SettleAsync(realm);
                    break;
            }
            _sessionLog.Log("SOVEREIGN", $"realm={realm} user={userId} debug {request.Action} {request.Left}");
            return true;
        });
}
