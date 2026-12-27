using System.Collections.Concurrent;
using System.Text;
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
/// The scoreboard, and the end of a season (see <c>docs/design/seasons-and-scoring.md</c>).
///
/// <para>A realm runs for a season its creator sized, and the player with the most points when it
/// closes wins. This service owns every part of that: what a player is earning, what they have
/// banked, where they stand, and what happens when the time is up.</para>
///
/// <para><b>Nothing ticks.</b> A score is settled points plus a rate plus when that rate started, so
/// the points a player has now are arithmetic rather than the sum of ticks that may or may not have
/// run. Every path that can change what somebody holds settles everybody up at the old rate first
/// and then stores the new one. There is no scheduler to fail silently and take the scoreboard with
/// it, and a player offline for a week earns exactly what they should.</para>
///
/// <para>Season end is detected the same lazy way: the first request to arrive after the closing
/// time closes the season. Because accrual is clamped to that moment, it does not matter whether
/// that request comes a second or a day later - the standings are the same either way.</para>
/// </summary>
public class SeasonScoreService
{
    /// <summary>
    /// One closing at a time per realm. Season end is reached by whichever request happens to arrive
    /// first, and two arriving together would otherwise both close it and reset the world twice.
    ///
    /// <para>This is per-process. The close also locks the realm's row in the database, which is what stops a second API
    /// instance; this only spares the requests of one process from queueing there.</para>
    /// </summary>
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> ClosingLocks = new();

    private readonly ApplicationDbContext _context;
    private readonly GoldService _gold;
    private readonly WorldProvisioningService _worlds;
    private readonly LetterService? _letters;
    private readonly IHubContext<GameHub> _hubContext;
    private readonly ISessionLog _sessionLog;
    private readonly ILogger<SeasonScoreService> _logger;

    /// <summary>Output from workers settles with gold; optional so tests can build this without it.</summary>
    private readonly HiringService? _hiring;

    /// <summary>Faction names and the chest's item pool; optional so tests can build this without it.</summary>
    private readonly IGameContentProvider? _content;

    /// <summary>Grants the season chest's piece; optional so tests can build this without it.</summary>
    private readonly ItemLedgerService? _items;

    /// <summary>The realm's fights together, closed with its season; optional so tests can build this without it.</summary>
    private readonly CoopRooms? _coop;

    /// <summary>The players' reset; optional so tests can build this without it, and then no season resets in full.</summary>
    private readonly SeasonResetService? _reset;
    private readonly SeasonSettings _settings;
    private readonly UnderworldSettings _underworld;

    /// <summary>Debug: how the next close is done, whatever the date says. Null asks the settings.</summary>
    private bool? _inFull;

    private static readonly Random Dice = new();

    public SeasonScoreService(
        ApplicationDbContext context,
        GoldService gold,
        WorldProvisioningService worlds,
        IHubContext<GameHub> hubContext,
        ISessionLog sessionLog,
        ILogger<SeasonScoreService> logger,
        HiringService? hiring = null,
        IGameContentProvider? content = null,
        ItemLedgerService? items = null,
        LetterService? letters = null,
        CoopRooms? coop = null,
        SeasonResetService? reset = null,
        SeasonSettings? settings = null,
        UnderworldSettings? underworld = null)
    {
        _underworld = underworld ?? new UnderworldSettings();
        _reset = reset;
        _settings = settings ?? new SeasonSettings();
        _letters = letters;
        _coop = coop;
        _hiring = hiring;
        _content = content;
        _items = items;
        _context = context;
        _gold = gold;
        _worlds = worlds;
        _hubContext = hubContext;
        _sessionLog = sessionLog;
        _logger = logger;
    }

    // -----------------------------------------------------------------
    // Settling up
    // -----------------------------------------------------------------

    /// <summary>
    /// Brings every player in the realm up to date and re-rates them against the world as it stands.
    ///
    /// <para>Called after anything that could change who holds what - a capture, a seat, a reset. It
    /// is cheap enough to call on the whole realm rather than reasoning about who was affected,
    /// which is deliberate: a capture changes the loser's rate as much as the winner's, and working
    /// out the difference correctly every time is a bug waiting to happen.</para>
    /// </summary>
    public async Task SettleAllAsync(Guid gameInstanceId, JsonNode? world = null, DateTime? at = null)
    {
        // Part of a larger change: all of it lands with that change, or none of it.
        if (InTransaction)
        {
            await RealmLock.QueueAsync(_context, gameInstanceId, async () =>
            {
                // The companies on auto settle their own pay (AutoFightService), companies first: taken first here too, the two can't cross.
                await AutoFightService.HoldCompaniesAsync(_context, gameInstanceId, autoOnly: true);
                if (await SettleScoresAsync(gameInstanceId, world, at) is { } settled && _hiring != null)
                    await _hiring.SettleAllAsync(gameInstanceId, settled.Regions, settled.Until);
                return true;
            });
            return;
        }

        // On its own it waits its turn, so a map read before a capture can't write the old rates back after it. The workers
        // come after, against the map as it is by then: holding every purse while waiting for them, this could meet a
        // player's companies settling the other way round.
        var done = await RealmLock.QueueAsync(_context, gameInstanceId, () => SettleScoresAsync(gameInstanceId, world, at));
        if (done != null && _hiring != null)
            await _hiring.SettleAllAsync(gameInstanceId, world == null ? null : done.Value.Regions, done.Value.Until);
    }

    private bool InTransaction =>
        _context.HeldRealm != null || (_context.Database.IsRelational() && _context.Database.CurrentTransaction != null);

    /// <summary>Everyone's points and gold, and the rates they earn at from here. Null when there is no such realm.</summary>
    private async Task<(IReadOnlyList<WorldRegionData> Regions, DateTime Until)?> SettleScoresAsync(Guid gameInstanceId, JsonNode? world, DateTime? at)
    {
        await Concurrency.RefreshAsync<SeasonScore>(_context, s => s.GameInstanceId == gameInstanceId);
        await Concurrency.RefreshAsync<FactionSeasonScore>(_context, s => s.GameInstanceId == gameInstanceId);
        var instance = await _context.GameInstances
            .Include(g => g.PlayerGameData)
            .FirstOrDefaultAsync(g => g.Id == gameInstanceId);

        if (instance == null) return null;

        world ??= await LoadWorldAsync(gameInstanceId);
        var regions = WorldRegionBlob.ReadAllRegions(world);

        var until = SeasonScoreRules.AccrueUntil(at ?? DateTime.UtcNow, instance.SeasonEndsAt);
        var scores = await ScoresForAsync(instance, MembersOf(instance, regions), until);

        foreach (var score in scores.Values)
        {
            Settle(score, until);
            score.PointsPerHour = SeasonScoreRules.RateForHoldings(score.UserId, regions);
        }

        // The factions score their land beside the players, settled to the same instant, so a region
        // changing hands between them moves both scores at once (season-end.md §2).
        foreach (var faction in await FactionScoresForAsync(instance, WorldRegionBlob.ReadCast(world), regions, until))
        {
            SettleFaction(faction, until);
            faction.PointsPerHour = SeasonEndRules.RateForFaction(faction.Faction, regions);
        }

        await _context.SaveChangesAsync();

        // Gold accrues from exactly the same holdings, so it is settled here rather than from each
        // of the five places a holding can change. Passing the world and the instant we just used
        // means the purse and the scoreboard can never disagree about when a region changed hands -
        // and a future sixth caller cannot forget to settle one of them.
        await _gold.SettleAllAsync(gameInstanceId, regions, scores.Keys, until);

        // Workers too (by the caller): what they gathered is paid up to the same instant, and a region that just
        // changed hands sends the workers of its former holder home.
        return (regions, until);
    }

    /// <summary>
    /// Pays a player for something they did, having first brought the whole realm up to date so the
    /// lump lands on top of a settled score rather than being swept up by the next settle.
    /// </summary>
    public Task AwardAsync(Guid gameInstanceId, string userId, SeasonDeed deed, JsonNode? world = null) =>
        AwardAsync(gameInstanceId, userId, deed, SeasonScoreRules.PointsFor(deed), world);

    /// <summary>As above, for a deed whose points depend on how it was done (a share of a rift).</summary>
    public async Task AwardAsync(Guid gameInstanceId, string userId, SeasonDeed deed, double points, JsonNode? world = null)
    {
        if (points <= 0 || string.IsNullOrEmpty(userId)) return;

        // One at a time in a realm: each settles every player's row first, so two at once (a fight together claims twice in the
        // same second) could write the other's points away.
        await SettleAllAsync(gameInstanceId, world);
        await RealmLock.QueueAsync(_context, gameInstanceId, async () =>
        {
            await AwardNowAsync(gameInstanceId, userId, deed, points);
            return true;
        });
    }

    /// <summary>
    /// As above, for one deed of many players: the realm is brought up to date once, not once for each. <paramref name="at"/>: when the
    /// deed was accepted, by a caller that has held the realm since, so the bell ringing meanwhile does not lose it.
    /// </summary>
    public async Task AwardManyAsync(Guid gameInstanceId, IReadOnlyCollection<(string UserId, double Points)> awards, SeasonDeed deed, DateTime? at = null)
    {
        var due = awards.Where(a => a.Points > 0 && !string.IsNullOrEmpty(a.UserId)).ToList();
        if (due.Count == 0) return;
        await SettleAllAsync(gameInstanceId);
        await RealmLock.QueueAsync(_context, gameInstanceId, async () =>
        {
            foreach (var (user, points) in due) await AwardNowAsync(gameInstanceId, user, deed, points, at);
            return true;
        });
    }

    private async Task AwardNowAsync(Guid gameInstanceId, string userId, SeasonDeed deed, double points, DateTime? at = null)
    {
        await Concurrency.RefreshAsync<SeasonScore>(_context, s => s.GameInstanceId == gameInstanceId);
        var instance = await _context.GameInstances.FirstOrDefaultAsync(g => g.Id == gameInstanceId);
        if (instance == null) return;

        // Past the closing time nothing more is earned. Without this a deed done after the bell -
        // by a client that had not yet been told - would change a settled result.
        if (instance.SeasonHasExpired(at ?? DateTime.UtcNow)) return;

        var score = await FindOrCreateAsync(instance, userId, DateTime.UtcNow);

        score.SettledPoints += points;
        if (deed == SeasonDeed.SiteCleared || deed == SeasonDeed.RiftSealed || deed == SeasonDeed.BountyClaimed
            || deed == SeasonDeed.RealmGoalReached || deed == SeasonDeed.RegionCleansed || deed == SeasonDeed.DelveBossDefeated
            || deed == SeasonDeed.RiftbornRegionFreed || deed == SeasonDeed.SovereignHurt
            || deed == SeasonDeed.UnderworldRegionFreed)
            score.ClearingPoints += points;
        else score.RaidingPoints += points;

        await _context.SaveChangesAsync();

        _sessionLog.Log("SEASON-DEED",
            $"instance={gameInstanceId} user={userId} deed={deed} points={points:F0} total={score.SettledPoints:F0}");
    }

    // -----------------------------------------------------------------
    // Standings
    // -----------------------------------------------------------------

    /// <summary>
    /// The table as it stands right now, projected forward from each player's settled score without
    /// writing anything. Reading the scoreboard must never be what makes it correct.
    /// </summary>
    public async Task<SeasonStandingsResponse> StandingsAsync(Guid gameInstanceId)
    {
        var instance = await _context.GameInstances
            .Include(g => g.PlayerGameData)
            .FirstOrDefaultAsync(g => g.Id == gameInstanceId);

        if (instance == null)
        {
            return new SeasonStandingsResponse(
                gameInstanceId, 0, DateTime.UtcNow, DateTime.UtcNow, 0, new List<SeasonStandingEntry>());
        }

        var world = await LoadWorldAsync(gameInstanceId);
        var regions = WorldRegionBlob.ReadAllRegions(world);
        var until = SeasonScoreRules.AccrueUntil(DateTime.UtcNow, instance.SeasonEndsAt);

        var scores = await _context.SeasonScores
            .Where(s => s.GameInstanceId == gameInstanceId && s.SeasonNumber == instance.SeasonNumber)
            .ToListAsync();

        var members = MembersOf(instance, regions);
        var names = await DisplayNamesAsync(members);
        var crowns = await CrownsAsync(members);
        var wardens = await RiftService.WardensAsync(_context, gameInstanceId, instance.SeasonNumber);
        // The road (long road §7): how far each player has come here this season, and last season for the title.
        var chapters = await RoadRecord.RecordedAsync(_context, gameInstanceId, members);
        int lastSeason = instance.SeasonNumber - 1;
        var lastRoad = await _context.SeasonResults.AsNoTracking()
            .Where(r => r.GameInstanceId == gameInstanceId && r.SeasonNumber == lastSeason && r.RoadChapter != null)
            .GroupBy(r => r.UserId).Select(g => new { g.Key, Chapter = g.Max(r => r.RoadChapter) })
            .ToDictionaryAsync(g => g.Key, g => g.Chapter);

        var rows = new List<StandingRow>();

        foreach (var userId in members)
        {
            var score = scores.FirstOrDefault(s => s.UserId == userId)
                        ?? new SeasonScore { UserId = userId, LastSettledAt = until };

            // Projected, not stored: what they would have if they were settled this instant.
            double pending = SeasonScoreRules.Accrued(score.PointsPerHour, score.LastSettledAt, until);

            rows.Add(new StandingRow(
                userId,
                score.SettledPoints + pending,
                score.HoldingPoints + pending,
                score.ClearingPoints,
                score.RaidingPoints,
                SeasonScoreRules.RateForHoldings(userId, regions),
                regions.Count(r => r.IsOwnedByPlayer(userId))));
        }

        // The factions race too, on their land alone.
        var factionScores = await _context.FactionSeasonScores.AsNoTracking()
            .Where(f => f.GameInstanceId == gameInstanceId && f.SeasonNumber == instance.SeasonNumber)
            .ToListAsync();
        // The world's cast, and any other faction holding land; the Riftborn hold land but are not scored (Invasions R8).
        // A faction of the cast that has lost every region stays, at 0/hr: the client reads it as BROKEN.
        foreach (var faction in FactionCatalog.InPlay(WorldRegionBlob.ReadCast(world), regions).Where(FactionCatalog.IsScored))
        {
            var score = factionScores.FirstOrDefault(f => f.Faction == faction);
            double total = score == null
                ? 0
                : score.SettledPoints + SeasonScoreRules.Accrued(score.PointsPerHour, score.LastSettledAt, until);
            string id = SeasonEndRules.FactionScoreId(faction);
            names[id] = FactionName(faction);
            rows.Add(new StandingRow(id, total, total, 0, 0,
                SeasonEndRules.RateForFaction(faction, regions), FactionStrengthRules.RegionsHeld(faction, regions)));
        }

        var ordered = rows.OrderByDescending(r => r.Total).ToList();
        var entries = new List<SeasonStandingEntry>();

        for (int i = 0; i < ordered.Count; i++)
        {
            var row = ordered[i];

            // A tie shares a rank, as it does in any table.
            int rank = i > 0 && Math.Abs(ordered[i - 1].Total - row.Total) < 0.0001
                ? entries[i - 1].Rank
                : i + 1;

            entries.Add(new SeasonStandingEntry(
                rank,
                row.UserId,
                names.TryGetValue(row.UserId, out var name) ? name : "Unknown",
                Math.Round(row.Total, 1),
                Math.Round(row.Holding, 1),
                Math.Round(row.Clearing, 1),
                Math.Round(row.Raiding, 1),
                Math.Round(row.Rate, 1),
                row.RegionsHeld,
                crowns.TryGetValue(row.UserId, out var won) ? won : 0,
                wardens.TryGetValue(row.UserId, out var warden) ? warden : 0,
                chapters.GetValueOrDefault(row.UserId),
                RoadRules.TitleFor(chapters.GetValueOrDefault(row.UserId), lastRoad.TryGetValue(row.UserId, out var last) ? last : null)));
        }

        return new SeasonStandingsResponse(
            gameInstanceId,
            instance.SeasonNumber,
            instance.SeasonStartedAt,
            instance.SeasonEndsAt,
            instance.SeasonLengthDays,
            entries,
            EndsInFull(instance.SeasonEndsAt));
    }

    private record StandingRow(
        string UserId, double Total, double Holding, double Clearing, double Raiding, double Rate, int RegionsHeld);

    /// <summary>What a player has already won, anywhere. The carry-over's data, waiting for a use.</summary>
    public async Task<IReadOnlyList<SeasonResultEntry>> HistoryForUserAsync(string userId, int limit = 20, int skip = 0)
    {
        var results = await _context.SeasonResults
            .Include(r => r.User)
            .Include(r => r.GameInstance)
            .Where(r => r.UserId == userId)
            .OrderByDescending(r => r.SeasonEndedAt)
            .Skip(Math.Max(0, skip))
            .Take(limit)
            .ToListAsync();

        return results.Select(r => WithKeepsake(ToEntry(r), r)).ToList();
    }

    /// <summary>The final table of a season that has already closed.</summary>
    public async Task<IReadOnlyList<SeasonResultEntry>> ResultsAsync(Guid gameInstanceId, int seasonNumber)
    {
        var results = await _context.SeasonResults
            .Include(r => r.User)
            .Where(r => r.GameInstanceId == gameInstanceId && r.SeasonNumber == seasonNumber)
            .OrderBy(r => r.Rank)
            .ToListAsync();

        var crowns = await CrownsAsync(results.Select(r => r.UserId).ToList());
        var table = results.Select(r => ToEntry(r) with { Crowns = crowns.TryGetValue(r.UserId, out var won) ? won : 0 }).ToList();

        // The factions finished somewhere too. A season closed before they were scored has none.
        var factions = await _context.FactionSeasonScores.AsNoTracking()
            .Where(f => f.GameInstanceId == gameInstanceId && f.SeasonNumber == seasonNumber && f.Rank != null)
            .ToListAsync();
        var first = results.FirstOrDefault();
        foreach (var faction in factions)
        {
            double points = Math.Round(faction.SettledPoints, 1);
            table.Add(new SeasonResultEntry(
                seasonNumber, faction.Rank!.Value, SeasonEndRules.FactionScoreId(faction.Faction), FactionName(faction.Faction),
                points, points, 0, 0, faction.RegionsHeld,
                first?.SeasonStartedAt ?? default, first?.SeasonEndedAt ?? default, null));
        }

        return table.OrderBy(e => e.Rank).ToList();
    }

    // -----------------------------------------------------------------
    // Ending, and beginning again
    // -----------------------------------------------------------------

    /// <summary>
    /// Closes the season if its time is up, and starts the next one. Returns true if it did.
    ///
    /// <para>Cheap on the common path - one instance read and a date comparison - because every
    /// world request calls it. That is the point: without a scheduler, arriving traffic is what
    /// notices the bell, and the arithmetic is clamped to the closing time so a late arrival gets
    /// the same answer an on-time one would have.</para>
    ///
    /// <para><b>Call it first.</b> A close starts from a clean context, so whatever the caller had read or changed is let go.
    /// Never call it holding a transaction or within a trade.</para>
    /// </summary>
    public async Task<bool> EnsureSeasonCurrentAsync(Guid gameInstanceId)
    {
        var realm = await _context.GameInstances.AsNoTracking().FirstOrDefaultAsync(g => g.Id == gameInstanceId);
        if (realm == null || !HasExpired(realm))
        {
            if (realm is { DeletedAt: null }) await WarnOfResetAsync(realm);
            return false;
        }

        var gate = ClosingLocks.GetOrAdd(gameInstanceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();

        try
        {
            // Asked again inside the gate: another request may have closed it while we waited.
            if (!await HasExpiredAsync(gameInstanceId)) return false;

            var closed = await CloseWholeAsync(gameInstanceId);
            if (closed == null) return false;

            await TellAsync(closed);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// For an order about the map: one that meets the bell is refused, since the map it names is gone. Either it closes the
    /// season itself, or somebody else's request did while this one waited.
    /// </summary>
    /// <exception cref="SeasonTurnedException">The season this order was given in is over.</exception>
    public async Task RefuseAfterTheBellAsync(Guid gameInstanceId)
    {
        if (await EnsureSeasonCurrentAsync(gameInstanceId)) throw new SeasonTurnedException(gameInstanceId);
        if (_context.AskedIn is { } asked && asked.Realm == gameInstanceId
            && !await _context.GameInstances.AnyAsync(g => g.Id == gameInstanceId && g.SeasonNumber == asked.Season))
            throw new SeasonTurnedException(gameInstanceId);
    }

    private async Task<bool> HasExpiredAsync(Guid gameInstanceId) =>
        await _context.GameInstances.AsNoTracking().FirstOrDefaultAsync(g => g.Id == gameInstanceId) is { } instance && HasExpired(instance);

    private static bool HasExpired(GameInstance instance) => instance.DeletedAt == null && instance.SeasonHasExpired(DateTime.UtcNow);

    /// <summary>Whether a season that ends at <paramref name="endsAt"/> resets its players too.</summary>
    private bool EndsInFull(DateTime endsAt) => _reset != null && _settings.ResetsInFull(endsAt);

    /// <summary>When each realm's members are next looked through for whoever has not been told.</summary>
    private static readonly ConcurrentDictionary<Guid, DateTime> NextNotice = new();
    private static readonly TimeSpan NoticeEvery = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The letter three days before a season that ends in a full reset (season-reset.md D15), sent by whichever request comes
    /// first in those days; a letter's key makes it one each. Looked at again every ten minutes rather than once: someone may
    /// join in the last days, and a letter that could not be written is tried again.
    /// </summary>
    private async Task WarnOfResetAsync(GameInstance realm)
    {
        var now = DateTime.UtcNow;
        if (_letters == null || !EndsInFull(realm.SeasonEndsAt) || realm.SeasonEndsAt - now > SeasonResetRules.Notice) return;
        // One request of those that arrive together does it.
        if (NextNotice.TryGetValue(realm.Id, out var next)
                ? now < next || !NextNotice.TryUpdate(realm.Id, now + NoticeEvery, next)
                : !NextNotice.TryAdd(realm.Id, now + NoticeEvery)) return;

        string key = NoticeKey(realm.SeasonNumber);
        var untold = await _context.PlayerGameData.Where(p => p.GameInstanceId == realm.Id).Select(p => p.UserId)
            .Except(_context.Letters.Where(l => l.GameInstanceId == realm.Id && l.DedupKey == key).Select(l => l.UserId))
            .ToListAsync();
        foreach (var user in untold)
            await _letters.SendAsync(realm.Id, user, LetterKind.SeasonEnding, now, key,
                subjectId: realm.SeasonNumber.ToString(), detail: realm.SeasonEndsAt.ToUniversalTime().ToString("O"));
    }

    public static string NoticeKey(int season) => $"season:{season}:ending";

    /// <summary>What a close did, for those to be told once it is committed.</summary>
    private sealed record Closed(GameInstance Instance, int Season, WorldViewGameData World, List<Letter> Letters);

    /// <summary>
    /// The close in one transaction (season-reset.md §5.4): it happens whole, or the old season stands and the next request
    /// starts it again. One that loses a race starts over, up to <see cref="Concurrency.Tries"/> times.
    ///
    /// <para>It is a trade, waited for before the transaction like any other. Waited for inside it, this would hold every
    /// purse in the realm while waiting for a trade that waits for one of them, and the database could not see that neither
    /// will move. It also means one realm closes at a time, so many overdue at once cannot use up the database.</para>
    /// </summary>
    private Task<Closed?> CloseWholeAsync(Guid gameInstanceId) => BazaarService.OneTradeAtATimeAsync(async () =>
    {
        var since = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                _context.ChangeTracker.Clear();
                try
                {
                    return await Concurrency.TransactionAsync(_context, async () =>
                    {
                        if (_context.Database.IsRelational())
                        {
                            // Another server closing this realm waits here, then finds it closed. So does any change to its map.
                            await RealmLock.HoldRowPatientlyAsync(_context, gameInstanceId);
                            // An order under way reaches its company before it is read, or finds the season turned after.
                            // Written between the two, a march would keep whatever of it the reset saw no need to clear.
                            await AutoFightService.HoldCompaniesAsync(_context, gameInstanceId);
                            // A save landing between the read and the write of one would be lost, as a full reset edits what it read.
                            await _context.Database.ExecuteSqlInterpolatedAsync(
                                $"SELECT 1 FROM \"PlayerGameData\" WHERE \"GameInstanceId\" = {gameInstanceId} ORDER BY \"Id\" FOR UPDATE");
                        }
                        var instance = await _context.GameInstances.FirstOrDefaultAsync(g => g.Id == gameInstanceId);
                        return instance == null || !instance.SeasonHasExpired(DateTime.UtcNow) ? null : await CloseSeasonAsync(instance);
                    });
                }
                catch (Exception lost) when (attempt < Concurrency.Tries && _context.Database.IsRelational() && Concurrency.IsLostRace(lost))
                {
                    _logger.LogWarning(lost, "Closing the season of {Instance} lost a race (try {Attempt}); starting it again.", gameInstanceId, attempt);
                }
            }
        }
        catch
        {
            // Nothing of a close that failed may be written by whatever this request does next.
            _context.ChangeTracker.Clear();
            throw;
        }
        finally
        {
            // Every trade waited this long.
            _logger.LogInformation("Closing the season of {Instance} took {Milliseconds} ms.", gameInstanceId, since.ElapsedMilliseconds);
        }
    });

    /// <summary>Tells everyone about a close that is committed. Nothing here can undo it, so nothing here fails the request.</summary>
    private async Task TellAsync(Closed closed)
    {
        var realm = closed.Instance.Id;
        try
        {
            await BroadcastSeasonEndedAsync(closed.Instance, closed.Season, closed.World);
            // The rooms live in memory, with last season's heroes in them, and a fight's runs are gone.
            foreach (var (room, fight) in _coop?.CloseRealm(realm) ?? new())
            {
                _sessionLog.Log("COOP-SEASON-END", $"room={room.Id} realm={realm} fight={fight?.ToString() ?? "none"}");
                var (to, over) = CoopService.LastWord(room);
                foreach (var id in to) await _hubContext.Clients.User(id).SendAsync("CoopRoomChanged", over);
                if (fight is not { } on) continue;
                foreach (var seat in room.Seats.Where(s => !s.Out))
                    await _hubContext.Clients.User(seat.UserId).SendAsync("CoopEnded", new CoopEndedNotification(room.Id, on, "gone", 0));
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Season {Season} of {Instance} closed, but not everyone could be told.", closed.Season, realm);
        }
        if (_letters != null) await _letters.DeliverAsync(closed.Letters);
    }

    /// <summary>The close itself, inside <see cref="CloseWholeAsync"/>'s transaction. It tells nobody.</summary>
    private async Task<Closed> CloseSeasonAsync(GameInstance instance)
    {
        int closing = instance.SeasonNumber;
        var startedAt = instance.SeasonStartedAt;
        var endedAt = instance.SeasonEndsAt;
        // By when this season ended: below, the realm's dates are already the next one's.
        bool inFull = _inFull is { } chosen ? chosen && _reset != null : EndsInFull(endedAt);

        // Settle everyone to the exact closing moment, so the final table is the one anybody would
        // have computed at the bell rather than the one whoever happened to arrive first sees.
        var world = await LoadWorldAsync(instance.Id);
        await SettleAllAsync(instance.Id, world, endedAt);

        var regions = WorldRegionBlob.ReadAllRegions(world);

        var scores = await _context.SeasonScores
            .Where(s => s.GameInstanceId == instance.Id && s.SeasonNumber == closing)
            .ToListAsync();

        var written = new List<SeasonResult>();
        bool alreadyRecorded = await _context.SeasonResults
            .AnyAsync(r => r.GameInstanceId == instance.Id && r.SeasonNumber == closing);

        if (!alreadyRecorded)
        {
            // A Sovereign still standing pays for what was done to it before anyone is ranked: the usual award refuses anything
            // after the bell (riftborn-world §9.3).
            await SovereignService.ScoreStandingAsync(_context, _sessionLog, instance.Id, closing, scores);

            // Players and factions are ranked in one table (season-end.md §2): a faction that out-held
            // everyone takes the realm, and nobody is crowned that season.
            var factions = await _context.FactionSeasonScores
                .Where(f => f.GameInstanceId == instance.Id && f.SeasonNumber == closing)
                .ToListAsync();
            var table = scores.Select(s => (Points: s.SettledPoints, Player: s, Faction: (FactionSeasonScore?)null))
                .Concat(factions.Select(f => (Points: f.SettledPoints, Player: (SeasonScore?)null, Faction: (FactionSeasonScore?)f)))
                .OrderByDescending(e => e.Points)
                .ToList();
            var names = await DisplayNamesAsync(scores.Select(s => s.UserId).ToList());
            // The delve's depths, read before the reset sends everyone back to the gate (earth-kingdom #6).
            var depths = await _context.PlayerDelves.AsNoTracking()
                .Where(d => d.GameInstanceId == instance.Id)
                .ToDictionaryAsync(d => d.UserId, d => d.Deepest);
            // So are the roads beyond the gate and the Echo's falls (riftborn-world §10).
            var beyond = await RiftbornWorldService.ChronicleAsync(_context, instance.Id, closing);
            var below = await UnderworldService.ChronicleAsync(_context, instance.Id, closing);
            var chapters = await RoadRecord.FinishedAsync(_context, instance.Id, closing, regions.ToList(),
                await UnderworldService.IsOpenAsync(_context, _underworld, instance.Id));
            // Read first: nearly everyone's number was raised when they finished the chapter.
            var walkers = chapters.Keys.ToList();
            var walked = await _context.Users.AsNoTracking().Where(u => walkers.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.RoadWalked);
            foreach (var (user, chapter) in chapters)
                if (chapter.Learned > walked.GetValueOrDefault(user)) await RoadRecord.RaiseAsync(_context, user, chapter.Learned);
            // What each player is remembered by is read before a full reset takes it (D13).
            var saves = await _context.PlayerGameData.Where(p => p.GameInstanceId == instance.Id).ToDictionaryAsync(p => p.UserId);
            // Everyone ranked, factions too: the rank counts them, so "3rd of 3" must as well.
            int ranked = scores.Count + factions.Count;
            // Contested: anyone else in the table, player or faction. A lone first is not a crown.
            bool contested = table.Count > 1;
            var ranks = new int[table.Count];
            for (int i = 0; i < table.Count; i++)
            {
                ranks[i] = i > 0 && Math.Abs(table[i - 1].Points - table[i].Points) < 0.0001 ? ranks[i - 1] : i + 1;
            }

            for (int i = 0; i < table.Count; i++)
            {
                int rank = ranks[i];

                if (table[i].Faction is { } faction)
                {
                    faction.Rank = rank;
                    faction.RegionsHeld = FactionStrengthRules.RegionsHeld(faction.Faction, regions);
                    _sessionLog.Log("SEASON-END",
                        $"instance={instance.Id} season={closing} rank={rank} faction={faction.Faction} " +
                        $"points={faction.SettledPoints:F0} regions={faction.RegionsHeld}");
                    continue;
                }

                var score = table[i].Player!;
                var result = new SeasonResult
                {
                    GameInstanceId = instance.Id,
                    UserId = score.UserId,
                    SeasonNumber = closing,
                    Rank = rank,
                    TotalPoints = Math.Round(score.SettledPoints, 1),
                    HoldingPoints = Math.Round(score.HoldingPoints, 1),
                    ClearingPoints = Math.Round(score.ClearingPoints, 1),
                    RaidingPoints = Math.Round(score.RaidingPoints, 1),
                    RegionsHeld = regions.Count(r => r.IsOwnedByPlayer(score.UserId)),
                    SeasonStartedAt = startedAt,
                    SeasonEndedAt = endedAt,
                    ChestRarity = SeasonEndRules.ChestFor(score.SettledPoints, startedAt, endedAt),
                };
                // For the leaderboards (Leaderboards spec §4.1), fixed at the close.
                result.RealmName = Trim64(instance.Name);
                result.PlayerName = Trim64(names.TryGetValue(score.UserId, out var named) ? named : null);
                result.SeasonLengthDays = instance.SeasonLengthDays;
                result.PlayersInSeason = ranked;
                result.AverageRate = Math.Round(SeasonEndRules.AverageRate(score.SettledPoints, startedAt, endedAt), 2);
                result.Crowned = rank == 1 && contested;
                result.HoursInSeason = Math.Round(LeaderboardRules.HoursIn(score.JoinedAt, startedAt, endedAt), 2);
                result.Qualifies = LeaderboardRules.Qualifies(result.SeasonLengthDays, result.HoursInSeason, result.RegionsHeld);
                result.EndedMonth = LeaderboardRules.MonthOf(endedAt);
                result.FullReset = inFull;
                (result.BestHero, result.BestPiece) = Keepsake(saves.GetValueOrDefault(score.UserId));
                result.DelveDepth = depths.TryGetValue(score.UserId, out var depth) ? depth : 0;
                result.RoadChapter = chapters.GetValueOrDefault(score.UserId).Finished;
                (result.RiftbornRoad, result.SovereignFalls) = beyond(score.UserId);
                (result.UnderworldRoad, result.LordsFelled, result.RealmLords) = below(score.UserId);

                written.Add(result);
                _context.SeasonResults.Add(result);

                _sessionLog.Log("SEASON-END",
                    $"instance={instance.Id} season={closing} rank={rank} user={score.UserId} " +
                    $"points={result.TotalPoints:F0} (hold={result.HoldingPoints:F0} " +
                    $"clear={result.ClearingPoints:F0} raid={result.RaidingPoints:F0}) " +
                    $"regions={result.RegionsHeld} chest={result.ChestRarity?.ToString() ?? "none"}");
            }

            _logger.LogInformation("Season {Season} of instance {Instance} closed with {Count} standing(s).",
                closing, instance.Id, written.Count);
        }

        // The realm begins again rather than stopping: same players, same rosters, new map. Runs, raid
        // cooldowns and sieges referred to the world that just ended, so they go with it.
        instance.SeasonNumber = closing + 1;
        // A realm from before the worlds' rarities changes over with its new season (worlds-story §6.2).
        if (instance.WorldRaritiesFromSeason == 0) instance.WorldRaritiesFromSeason = instance.SeasonNumber;
        instance.SeasonStartedAt = DateTime.UtcNow;
        instance.UpdatedAt = DateTime.UtcNow;

        // Attempts at the Echo still open are owed their shards (their rows go with ResetRealm below).
        await SovereignService.PayOpenAsync(_context, _sessionLog, instance.Id);
        _context.PveRuns.RemoveRange(_context.PveRuns.Where(r => r.GameInstanceId == instance.Id));
        _context.RegionRaids.RemoveRange(_context.RegionRaids.Where(r => r.GameInstanceId == instance.Id));
        // The new world's site ids would otherwise inherit last season's lockouts and reward windows.
        _context.PlayerSiteClears.RemoveRange(_context.PlayerSiteClears.Where(c => c.GameInstanceId == instance.Id));
        // Every company comes out of auto mode (its orders named the old map's regions) and every wound heals.
        await AutoFightService.ResetRealmAsync(_context, instance.Id);
        // And home, from the road, an ambush or another world.
        await PartyService.ResetRealmAsync(_context, instance.Id, instance.SeasonNumber);
        _context.Sieges.RemoveRange(_context.Sieges.Where(s => s.GameInstanceId == instance.Id));

        // A new map is a new world, so everyone walks its First Steps (and earns its chest) again.
        await FirstStepsService.ResetRealmAsync(_context, instance.Id);

        // Quests name the old map's sites and regions, so they go with it.
        await QuestService.ResetRealmAsync(_context, instance.Id);

        // Workers, the board and the goods go with the map (Mike, 2026-10-01): hire again.
        await HiringService.ResetRealmAsync(_context, instance.Id, inFull);
        await FortifyService.ResetRealmAsync(_context, instance.Id);
        // Hunts open places of the old map (bases B3b).
        await HuntService.ResetRealmAsync(_context, instance.Id);
        await BaseSiegeService.ResetRealmAsync(_context, instance.Id);
        await RegionTendingService.ResetRealmAsync(_context, instance.Id);
        // The new map seats its factions anew, at full strength.
        await FactionService.ResetRealmAsync(_context, instance.Id);
        // Rifts open in the old map's regions; an invasion lasts until the season ends (Invasions Q6).
        await RiftService.ResetRealmAsync(_context, instance.Id);
        // The delve goes back to the gate (earth-kingdom §5.2), and the other worlds lock again: each season they are earned
        // again (Mike, 2026-12-18, long-road §8). The road's facts above have already read who had one open.
        await DelveService.ResetRealmAsync(_context, instance.Id);
        await OtherWorldService.ResetRealmAsync(_context, instance.Id);
        RiftbornWorldService.ResetRealm(_context, instance.Id);
        UnderworldService.ResetRealm(_context, instance.Id);
        FurnaceService.ResetRealm(_context, instance.Id);

        // A request that read a save before this can no longer write it (Data/Seasons.cs); the map's is raised with the map.
        foreach (var save in await _context.PlayerGameData.Where(p => p.GameInstanceId == instance.Id).ToListAsync())
            save.Season = instance.SeasonNumber;

        await _context.SaveChangesAsync();

        // Its goods on the Bazaar go with the world (Mike, 2026-10-01); gold already earned is paid.
        await BazaarService.ExpireRealmAsync(_context, _gold, _sessionLog, instance.Id);
        // So does a Rift contract: the gold the server held for it goes back (Invasions R7).
        await RiftService.ExpireContractsAsync(_context, _gold, _sessionLog, instance.Id);

        // Everything owed is paid: now the players begin again too. Before the map, which reads their heroes' levels.
        if (inFull) await _reset!.ResetPlayersAsync(instance);

        var fresh = await _worlds.RegenerateWorldAsync(instance.Id);

        // Everyone starts the new season at zero, rated against the map they were just seated in.
        await SettleAllAsync(instance.Id, JsonNode.Parse(fresh.GameData), DateTime.UtcNow);

        // Every ranked player's letter (the inbox), kept through the reset: letters age out instead.
        var letters = new List<Letter>();
        if (_letters != null)
        {
            foreach (var result in written)
                if (await _letters.AddAsync(instance.Id, result.UserId, LetterKind.SeasonEnded, endedAt, $"season:{closing}:ended",
                        subjectId: closing.ToString(), detail: $"{closing}|{result.Rank}|{result.ChestRarity?.ToString() ?? ""}") is { } letter)
                    letters.Add(letter);
            await _context.SaveChangesAsync();
        }
        return new Closed(instance, closing, fresh, letters);
    }

    /// <summary>
    /// What the player is remembered by: their strongest hero, by the name the game shows, and their strongest piece. A save
    /// that cannot be read leaves none: words must not keep a season from closing.
    /// </summary>
    private (string? Hero, string? Piece) Keepsake(PlayerGameData? row)
    {
        if (row == null) return (null, null);
        try
        {
            var save = MarchingArmy.ReadSave(row, _logger);
            var hero = save?.Characters?.Where(c => c != null)
                .MaxBy(c => PartyPowerCalculator.CalculateCharacterPower(c, save.InventoryItems, _content?.AbilityTemplates, _content?.Signatures));
            var piece = save?.InventoryItems?.Where(i => i != null && ForgeRules.IsForgeable(i) && !string.IsNullOrWhiteSpace(i.ItemName))
                .MaxBy(PartyPowerCalculator.CalculateItemPower);
            var name = hero == null ? null : Naming.ForCharacter(hero.CharacterName, hero.LinkName, hero.Id, hero.TypeName);
            return (name == null ? null : Named(name, $", level {hero!.Level}"),
                piece == null ? null : Named($"{piece.Rarity} {piece.ItemName}", $", tier {(int)piece.PowerTier}"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No keepsake for {User} in {Realm}: their save could not be read.", row.UserId, row.GameInstanceId);
            return (null, null);
        }
    }

    /// <summary>A long name is cut, never the level or tier after it.</summary>
    private static string Named(string name, string after) => Cut(name, 64 - after.Length) + after;

    /// <summary>
    /// At most <paramref name="room"/> characters of a name a player typed, cut between whole characters: the database refuses
    /// half an emoji, and one refused name would keep the whole realm's season from closing.
    /// </summary>
    internal static string Cut(string text, int room)
    {
        var kept = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsControl(rune)) continue;
            if (kept.Length + rune.Utf16SequenceLength > room) break;
            kept.Append(rune.ToString());
        }
        return kept.ToString();
    }

    private async Task BroadcastSeasonEndedAsync(GameInstance instance, int closedSeason, WorldViewGameData world)
    {
        var finalTable = await ResultsAsync(instance.Id, closedSeason);

        await _hubContext.Clients.Group(instance.Id.ToString())
            .SendAsync("SeasonEnded", new SeasonEndedNotification(
                instance.Id, closedSeason, instance.SeasonNumber, instance.SeasonEndsAt, finalTable));

        // And the map itself changed under everyone, so the ordinary world broadcast follows.
        await RealmMap.ShowAsync(_hubContext, world);
    }

    // -----------------------------------------------------------------
    // The season's end page (season-end.md §5)
    // -----------------------------------------------------------------

    /// <summary>
    /// A closed season as its end page shows it, for <paramref name="userId"/>. With
    /// <paramref name="unseenOnly"/>, only the latest one they have not seen yet (the page shown on their
    /// return); otherwise the one numbered <paramref name="seasonNumber"/>, or their latest. Null: nothing
    /// to show.
    /// </summary>
    public async Task<SeasonEndedResponse?> EndedForAsync(Guid gameInstanceId, string userId, bool unseenOnly, int? seasonNumber = null)
    {
        var query = _context.SeasonResults.AsNoTracking()
            .Where(r => r.GameInstanceId == gameInstanceId && r.UserId == userId);
        if (unseenOnly) query = query.Where(r => r.SeenAt == null);
        if (seasonNumber != null) query = query.Where(r => r.SeasonNumber == seasonNumber);

        var mine = await query.OrderByDescending(r => r.SeasonNumber).FirstOrDefaultAsync();
        if (mine == null) return null;

        var table = await ResultsAsync(gameInstanceId, mine.SeasonNumber);
        return new SeasonEndedResponse(
            gameInstanceId,
            mine.SeasonNumber,
            mine.SeasonStartedAt,
            mine.SeasonEndedAt,
            table,
            table.FirstOrDefault(e => e.UserId == userId) is { } row ? WithKeepsake(row, mine) : null,
            mine.ChestRarity?.ToString(),
            mine.ChestOpenedAt != null,
            mine.ChestItemName,
            mine.SeenAt != null,
            mine.FullReset);
    }

    /// <summary>Records that the player has seen a season's end page, so it is not shown on return again.</summary>
    public async Task<bool> MarkSeenAsync(Guid gameInstanceId, string userId, int seasonNumber)
    {
        var mine = await _context.SeasonResults.FirstOrDefaultAsync(r =>
            r.GameInstanceId == gameInstanceId && r.UserId == userId && r.SeasonNumber == seasonNumber);
        if (mine == null) return false;

        if (mine.SeenAt == null)
        {
            mine.SeenAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
        }
        return true;
    }

    public enum ChestError { None, NoSuchSeason, NoChest, AlreadyOpened, NothingToRoll }

    /// <summary>
    /// Opens a season's chest: one piece of its rarity, rolled and granted through the item ledger. Marked
    /// opened before the grant, so a second request cannot open it again meanwhile.
    /// </summary>
    public async Task<(ChestError Error, SeasonChestResponse? Chest)> OpenChestAsync(Guid gameInstanceId, string userId, int seasonNumber)
    {
        var mine = await _context.SeasonResults.FirstOrDefaultAsync(r =>
            r.GameInstanceId == gameInstanceId && r.UserId == userId && r.SeasonNumber == seasonNumber);
        if (mine == null) return (ChestError.NoSuchSeason, null);
        if (mine.ChestRarity == null) return (ChestError.NoChest, null);
        if (mine.ChestOpenedAt != null) return (ChestError.AlreadyOpened, null);
        if (_content == null || _items == null) return (ChestError.NothingToRoll, null);

        var rarity = mine.ChestRarity.Value;
        // Older seasons' chests too: they never expire, and a pile of them would carry gear over a reset.
        bool reset = await _context.GameInstances.AnyAsync(g => g.Id == gameInstanceId && g.FullResetSeason > 0);
        var item = FirstStepsRules.RollPiece(_content.DroppableItems.ToList(), Dice,
            reset ? SeasonResetRules.ChestLevel : SeasonEndRules.ChestLevel, rarity);
        if (item == null) return (ChestError.NothingToRoll, null);

        mine.ChestOpenedAt = DateTime.UtcNow;
        mine.ChestItemName = item.ItemName;
        mine.SeenAt ??= mine.ChestOpenedAt;
        await _context.SaveChangesAsync();

        await _items.GrantAsync(gameInstanceId, userId, new[] { item }, $"season {seasonNumber} chest");
        if (_letters != null) await _letters.AttachPiecesAsync(gameInstanceId, userId, $"season:{seasonNumber}:ended", new[] { item.Id });
        _sessionLog.Log("SEASON-CHEST",
            $"instance={gameInstanceId} season={seasonNumber} user={userId} rarity={rarity} item={item.ItemName}");

        return (ChestError.None, new SeasonChestResponse(seasonNumber, rarity.ToString(), item));
    }

    /// <summary>
    /// Debug (Development only): rings the bell now. The season is made to have started its full length
    /// ago, and then closed exactly as the first request after a real bell closes it. <paramref name="inFull"/> says
    /// whether the players are reset with the map; null leaves it to the settings.
    /// </summary>
    public async Task<bool> DebugRingBellAsync(Guid gameInstanceId, bool? inFull = null)
    {
        _inFull = inFull;
        var instance = await _context.GameInstances.FirstOrDefaultAsync(g => g.Id == gameInstanceId);
        if (instance == null) return false;

        // Everyone is settled to now first, so the points earned so far are kept rather than clipped by
        // the earlier bell.
        await SettleAllAsync(gameInstanceId);

        instance.SeasonStartedAt = DateTime.UtcNow.AddDays(-instance.SeasonLengthDays).AddSeconds(-1);
        await _context.SaveChangesAsync();

        _sessionLog.Log("SEASON-DEBUG-BELL", $"instance={gameInstanceId} season={instance.SeasonNumber}");
        return await EnsureSeasonCurrentAsync(gameInstanceId);
    }

    // -----------------------------------------------------------------
    // Plumbing
    // -----------------------------------------------------------------

    /// <summary>
    /// Each faction's running score this season, made if missing. A new row starts earning from now: its
    /// land was not being counted before.
    /// </summary>
    private async Task<List<FactionSeasonScore>> FactionScoresForAsync(
        GameInstance instance, IReadOnlyList<FactionId> cast, IReadOnlyCollection<WorldRegionData> regions, DateTime until)
    {
        var rows = await _context.FactionSeasonScores
            .Where(f => f.GameInstanceId == instance.Id && f.SeasonNumber == instance.SeasonNumber)
            .ToListAsync();

        foreach (var faction in FactionCatalog.InPlay(cast, regions).Where(FactionCatalog.IsScored))
        {
            if (rows.Any(r => r.Faction == faction)) continue;

            var row = new FactionSeasonScore
            {
                GameInstanceId = instance.Id,
                SeasonNumber = instance.SeasonNumber,
                Faction = faction,
                LastSettledAt = until
            };
            _context.FactionSeasonScores.Add(row);
            rows.Add(row);
        }

        return rows;
    }

    private static void SettleFaction(FactionSeasonScore score, DateTime until)
    {
        if (until <= score.LastSettledAt) return;
        score.SettledPoints += SeasonScoreRules.Accrued(score.PointsPerHour, score.LastSettledAt, until);
        score.LastSettledAt = until;
    }

    /// <summary>A faction's name as the war log gives it: "The Grimjaw".</summary>
    private string FactionName(FactionId faction) =>
        _content?.Factions?.FirstOrDefault(f => f.Id == faction)?.Name ?? faction.ToString();

    /// <summary>
    /// Seasons each player has won, anywhere: the crown beside their name (season-end.md §4). Derived from
    /// the results, never stored. A first place counts only when someone else was in the table: a lone
    /// player in a realm scored before the factions were is not a victor.
    /// </summary>
    private async Task<Dictionary<string, int>> CrownsAsync(IReadOnlyList<string> userIds)
    {
        var crowns = new Dictionary<string, int>(StringComparer.Ordinal);
        if (userIds.Count == 0) return crowns;

        // Crowned is decided at the close (and backfilled by the Leaderboards migration), so this is one query.
        var counts = await _context.SeasonResults.AsNoTracking()
            .Where(r => userIds.Contains(r.UserId) && r.Crowned)
            .GroupBy(r => r.UserId)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            .ToListAsync();
        foreach (var row in counts) crowns[row.UserId] = row.Count;
        return crowns;
    }

    private static void Settle(SeasonScore score, DateTime until)
    {
        if (until <= score.LastSettledAt) return;

        double accrued = SeasonScoreRules.Accrued(score.PointsPerHour, score.LastSettledAt, until);
        score.SettledPoints += accrued;
        score.HoldingPoints += accrued;
        score.LastSettledAt = until;
    }

    /// <summary>
    /// Everyone the scoreboard should have a row for: the realm's members, plus anybody holding
    /// ground in it. The second half matters because a world is generated with its members seated,
    /// which can happen before their player data row exists.
    /// </summary>
    private static List<string> MembersOf(GameInstance instance, IEnumerable<WorldRegionData> regions)
    {
        var members = new List<string>();

        void Add(string? userId)
        {
            if (!string.IsNullOrEmpty(userId) && !members.Contains(userId, StringComparer.Ordinal))
                members.Add(userId);
        }

        Add(instance.OwnerId);

        foreach (var player in instance.PlayerGameData ?? Enumerable.Empty<PlayerGameData>())
            Add(player.UserId);

        foreach (var region in regions)
        {
            if (region.Ownership == LocationOwnership.Player)
                Add(region.OwnerUserId);
        }

        return members;
    }

    private async Task<Dictionary<string, SeasonScore>> ScoresForAsync(
        GameInstance instance, IReadOnlyList<string> userIds, DateTime createdAt)
    {
        var existing = await _context.SeasonScores
            .Where(s => s.GameInstanceId == instance.Id && s.SeasonNumber == instance.SeasonNumber)
            .ToListAsync();

        var byUser = existing.ToDictionary(s => s.UserId, StringComparer.Ordinal);

        foreach (var userId in userIds)
        {
            if (byUser.ContainsKey(userId)) continue;

            var score = NewScore(instance, userId, createdAt);
            _context.SeasonScores.Add(score);
            byUser[userId] = score;
        }

        return byUser;
    }

    private async Task<SeasonScore> FindOrCreateAsync(GameInstance instance, string userId, DateTime createdAt)
    {
        var score = await _context.SeasonScores.FirstOrDefaultAsync(s =>
            s.GameInstanceId == instance.Id && s.UserId == userId && s.SeasonNumber == instance.SeasonNumber);

        if (score != null) return score;

        score = NewScore(instance, userId, createdAt);
        _context.SeasonScores.Add(score);
        return score;
    }

    private static SeasonScore NewScore(GameInstance instance, string userId, DateTime createdAt)
    {
        // A player joining mid-season starts earning from when they arrived, not from the season's
        // opening - they did not hold anything before that.
        var from = createdAt < instance.SeasonStartedAt ? instance.SeasonStartedAt : createdAt;

        return new SeasonScore
        {
            GameInstanceId = instance.Id,
            UserId = userId,
            SeasonNumber = instance.SeasonNumber,
            LastSettledAt = from,
            JoinedAt = from,
        };
    }

    private async Task<JsonNode?> LoadWorldAsync(Guid gameInstanceId)
    {
        var row = await _context.WorldViewGameData
            .AsNoTracking()
            .FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);

        return row == null ? null : JsonNode.Parse(row.GameData);
    }

    private Task<Dictionary<string, string>> DisplayNamesAsync(IReadOnlyList<string> userIds) => PlayerNames.OfAsync(_context, userIds);

    private static string? Trim64(string? text) => text == null ? null : Cut(text, 64);

    /// <summary>For the player's own eyes: the final table everyone gets names nobody's heroes or gear.</summary>
    private static SeasonResultEntry WithKeepsake(SeasonResultEntry entry, SeasonResult result) =>
        entry with { BestHero = result.BestHero, BestPiece = result.BestPiece };

    private static SeasonResultEntry ToEntry(SeasonResult result) => new(
        result.SeasonNumber,
        result.Rank,
        result.UserId,
        PlayerNames.Of(result.User?.DisplayName, result.User?.UserName ?? result.PlayerName),
        result.TotalPoints,
        result.HoldingPoints,
        result.ClearingPoints,
        result.RaidingPoints,
        result.RegionsHeld,
        result.SeasonStartedAt,
        result.SeasonEndedAt,
        result.GameInstance?.Name ?? result.RealmName)
    {
        AverageRate = result.AverageRate,
        Crowned = result.Crowned,
        Qualifies = result.Qualifies,
        WhyNotRanked = result.SeasonLengthDays == 0 ? null
            : LeaderboardRules.WhyNot(result.SeasonLengthDays, result.HoursInSeason, result.RegionsHeld),
        PlayersInSeason = result.PlayersInSeason,
        Chest = result.ChestRarity,
        EndedMonth = result.EndedMonth,
        GameInstanceId = result.GameInstanceId,
        DelveDepth = result.DelveDepth,
        RoadChapter = result.RoadChapter,
        RiftbornRoad = result.RiftbornRoad,
        SovereignFalls = result.SovereignFalls,
        UnderworldRoad = result.UnderworldRoad,
        LordsFelled = result.LordsFelled,
        RealmLords = result.RealmLords,
    };
}
