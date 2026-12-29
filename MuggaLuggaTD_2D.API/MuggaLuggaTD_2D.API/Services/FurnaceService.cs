using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>Whether the Furnace opens at all (<c>Furnace:Open</c>). Off until its release: shut to everyone, and not listed.</summary>
public sealed record FurnaceSettings(bool Open = false)
{
    public static FurnaceSettings From(IConfiguration configuration) => new(configuration.GetValue("Furnace:Open", false));
}

public enum FurnaceError
{
    None, ContractMismatch, Shut,

    /// <summary>The company or its heroes can't fight there now.</summary>
    NoCompany,
    NotReached, NoSuchRun, Over,

    /// <summary>The waves could not have come that fast: the same may be asked again in a while.</summary>
    TooSoon,
    NotBelieved, Refused, NotEnough
}

/// <param name="RetryAfterSeconds">With <see cref="FurnaceError.TooSoon"/>: when to ask again.</param>
public record FurnaceOutcome<T>(FurnaceError Error, string? Message = null, T? Answer = null, int? RetryAfterSeconds = null) where T : class;

/// <summary>
/// The Furnace (design furnace §5, §6, §8, §10, Unity repo): its runs, what they pay, each player's best and their Workshop. A run is paid
/// a stretch of ten waves at a time, so a crash costs little. The server doesn't see the fight: <see cref="FurnaceRules.Believed"/> holds
/// a report to what could have happened. Every write is in the realm's turn, in the season. Nothing ticks: a run left open is found to be
/// over by whoever asks next.
/// </summary>
public class FurnaceService
{
    private static readonly string World = OtherWorldRules.Key(OtherWorld.Furnace);
    private static readonly Random Dice = Random.Shared;

    /// <summary>This many uniques in one UTC day are worth a look in the log. Nothing is refused: someone may honestly be at the waves for them (Mike, 2026-12-27).</summary>
    public const int SuspectUniquesADay = 6;

    /// <summary>
    /// A run at a checkpoint past <see cref="SuspectPaceFrom"/> that took less than this a wave, from its start, is worth a look too. On the
    /// bench a run takes over 30; the least that is believed is about 10 to 15. The whole run is timed, not the stretch: after a checkpoint
    /// told late, an honest one looks short. Nothing is refused: a strong company may call its waves early.
    /// </summary>
    public const int SuspectSecondsAWave = 25, SuspectPaceFrom = 40;

    private const string UniqueSource = "furnace wave=";

    private readonly ApplicationDbContext _context;
    private readonly IGameContentProvider _content;
    private readonly MaterialWalletService _wallet;
    private readonly GoldService _gold;
    private readonly ItemLedgerService _items;
    private readonly ISessionLog _sessionLog;
    private readonly ILogger<FurnaceService> _logger;
    private readonly FurnaceSettings _settings;
    private readonly LetterService? _letters;
    private readonly WarLogService? _warLog;

    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    public FurnaceService(ApplicationDbContext context, IGameContentProvider content, MaterialWalletService wallet, GoldService gold,
        ItemLedgerService items, ISessionLog sessionLog, ILogger<FurnaceService> logger, FurnaceSettings? settings = null,
        LetterService? letters = null, WarLogService? warLog = null)
    {
        _letters = letters;
        _warLog = warLog;
        _context = context;
        _content = content;
        _wallet = wallet;
        _gold = gold;
        _items = items;
        _sessionLog = sessionLog;
        _logger = logger;
        _settings = settings ?? new FurnaceSettings();
    }

    // -----------------------------------------------------------------
    // The way in
    // -----------------------------------------------------------------

    /// <summary>
    /// Opens the Furnace to this player if their delve has gone deep enough this season (<see cref="FurnaceRules.OpensAtDepth"/>), with its
    /// herald's letter: both are written or neither. Asked as their worlds and their letters are read, so whoever was past it already is
    /// called at the next read. The read stands if this fails; only a season's turn is passed on.
    /// </summary>
    public async Task CallAsync(Guid realm, string userId)
    {
        if (!_settings.Open || _letters == null) return;
        try
        {
            if (!await IsDueAsync(realm, userId)) return;
            Letter? letter = null;
            await InTurnAsync(realm, async () =>
            {
                letter = null;
                if (!await IsDueAsync(realm, userId)) return false;   // another read's, while this one waited its turn
                int season = await RiftbornWorldService.SeasonAsync(_context, realm);
                var now = Clock();
                _context.PlayerOtherWorlds.Add(new PlayerOtherWorld { GameInstanceId = realm, UserId = userId, World = World, UnlockedAt = now });
                letter = await _letters.AddAsync(realm, userId, LetterKind.FurnaceCalls, now, $"furnace:{season}:open",
                    actorName: FurnaceRules.Herald, detail: FurnaceRules.OpensAtDepth.ToString(System.Globalization.CultureInfo.InvariantCulture));
                await _context.SaveChangesAsync();
                bool first = !await _context.WarLog.AnyAsync(e => e.GameInstanceId == realm && e.SeasonNumber == season
                    && e.Kind == nameof(WarLogKind.FurnaceOpened));
                if (first && _warLog != null) await _warLog.RecordAsync(realm, WarLogKind.FurnaceOpened, userId, null, null, at: now);
                _sessionLog.Log("WORLD-UNLOCK", $"user={userId} realm={realm} world={World} why=herald");
                return true;
            });
            if (letter != null) await _letters.DeliverAsync(new[] { letter });
        }
        catch (Exception ex) when (ex is not SeasonTurnedException)
        {
            _context.ChangeTracker.Clear();
            _logger.LogWarning(ex, "The Furnace's herald could not write to {User} in {Realm}.", userId, realm);
        }
    }

    private async Task<bool> IsDueAsync(Guid realm, string userId) =>
        await _context.PlayerDelves.AnyAsync(d => d.GameInstanceId == realm && d.UserId == userId && d.Deepest >= FurnaceRules.OpensAtDepth)
        && !await IsOpenAsync(realm, userId);

    // -----------------------------------------------------------------
    // What a player sees
    // -----------------------------------------------------------------

    /// <summary>The player's Furnace, or null while it is shut to everyone.</summary>
    public async Task<FurnaceDto?> StateAsync(Guid realm, string userId)
    {
        if (!_settings.Open) return null;
        int season = await RiftbornWorldService.SeasonAsync(_context, realm);
        var best = await BestAsync(realm, userId, season, tracked: false);
        return new FurnaceDto(await IsOpenAsync(realm, userId), season, best?.Deepest ?? 0, UnderworldService.Utc(best?.DeepestAt), best?.Checkpoint ?? 0,
            UnderworldService.Utc(best?.SecondLookAt), await PaidRunsLeftAsync(realm, userId, Clock().Date), await RanksAsync(realm, userId, season));
    }

    private Task<bool> IsOpenAsync(Guid realm, string userId) =>
        OtherWorldService.IsOpenAsync(_context, realm, userId, OtherWorld.Furnace, furnace: _settings);

    private async Task<FurnaceBest?> BestAsync(Guid realm, string userId, int season, bool tracked = true) =>
        await (tracked ? _context.FurnaceBests : _context.FurnaceBests.AsNoTracking())
            .FirstOrDefaultAsync(b => b.GameInstanceId == realm && b.UserId == userId && b.SeasonNumber == season);

    private async Task<int> PaidRunsLeftAsync(Guid realm, string userId, DateTime day) =>
        Math.Max(0, FurnaceRules.PaidRunsADay - await _context.FurnaceRuns.CountAsync(r =>
            r.GameInstanceId == realm && r.UserId == userId && r.Day == day && r.Paid));

    private Task<List<FurnaceRankDto>> RanksAsync(Guid realm, string userId, int season) =>
        _context.WorkshopRanks.AsNoTracking()
            .Where(w => w.GameInstanceId == realm && w.UserId == userId && w.SeasonNumber == season && w.Rank > 0)
            .OrderBy(w => w.Piece).Select(w => new FurnaceRankDto(w.Piece, w.Rank)).ToListAsync();

    // -----------------------------------------------------------------
    // A run
    // -----------------------------------------------------------------

    /// <summary>Opens a run, and ends any the player still had open here. The start, the season and the heroes are settled now.</summary>
    public Task<FurnaceOutcome<FurnaceRunDto>> BeginAsync(Guid realm, string userId, FurnaceBeginRequest request) =>
        InTurnAsync(realm, async () =>
        {
            if (request.SharedContractVersion != SharedContract.Version) return No<FurnaceRunDto>(FurnaceError.ContractMismatch, OldRules);
            if (!await IsOpenAsync(realm, userId)) return No<FurnaceRunDto>(FurnaceError.Shut, "The way into the Furnace is sealed.");

            var (company, fighters, refusal) = await WorldPveService.AbroadCompanyAsync(_context, _logger, realm, userId, request.PartyId,
                OtherWorld.Furnace, "the ash");
            if (company == null) return No<FurnaceRunDto>(FurnaceError.NoCompany, refusal?.Message);

            int season = await RiftbornWorldService.SeasonAsync(_context, realm);
            var best = await BestAsync(realm, userId, season, tracked: false);
            if (request.From != 0 && (!FurnaceRules.IsCheckpoint(request.From) || request.From > (best?.Checkpoint ?? 0)))
                return No<FurnaceRunDto>(FurnaceError.NotReached, "You have not reached that checkpoint this season.");

            var now = Clock();
            // Saved apart: the index allows one open run, and which of two writes in one save goes first is not ours to say.
            if (await EndOpenAsync(_context, realm, userId, now)) await _context.SaveChangesAsync();
            // Runs that held nothing are not kept, or beginning again and again would fill the table.
            _context.FurnaceRuns.RemoveRange(_context.FurnaceRuns.Where(r => r.GameInstanceId == realm && r.UserId == userId && !r.Paid && r.HeldWave == r.StartWave));

            var run = new FurnaceRun
            {
                GameInstanceId = realm, UserId = userId, PartyId = company.Id, HeroesJson = MarchingArmy.WriteIds(fighters),
                SeasonNumber = season, Day = now.Date, StartWave = request.From, HeldWave = request.From, StartedAt = now,
            };
            _context.FurnaceRuns.Add(run);
            await _context.SaveChangesAsync();
            _sessionLog.Log("FURNACE-BEGIN", $"user={userId} realm={realm} run={run.Id} party={company.Id} from={run.StartWave}");
            return new FurnaceOutcome<FurnaceRunDto>(FurnaceError.None, Answer: new FurnaceRunDto(run.Id, run.StartWave,
                FurnaceRules.FieldSeed(realm.ToString(), season), season, await PaidRunsLeftAsync(realm, userId, run.Day) > 0,
                await RanksAsync(realm, userId, season)));
        });

    /// <summary>
    /// A checkpoint reached, or the run's end: the next stretch is taken and paid, in one transaction. A checkpoint is all or nothing; an
    /// end takes what it can believe. Asked again for the same wave, it gives the same answer and pays nothing.
    /// </summary>
    public Task<FurnaceOutcome<FurnaceHeldDto>> HeldAsync(Guid realm, string userId, Guid runId, FurnaceHeldRequest request, bool finish) =>
        InTurnAsync(realm, async () =>
        {
            if (request.SharedContractVersion != SharedContract.Version) return No<FurnaceHeldDto>(FurnaceError.ContractMismatch, OldRules);
            var run = await _context.FurnaceRuns.FirstOrDefaultAsync(r => r.Id == runId && r.GameInstanceId == realm && r.UserId == userId);
            if (run == null) return No<FurnaceHeldDto>(FurnaceError.NoSuchRun, "There is no such run.");

            string asked = $"{(finish ? "finish" : "checkpoint")}:{request.Wave}";
            if (run.LastAsked == asked && run.LastAnswerJson != null)
                return new FurnaceOutcome<FurnaceHeldDto>(FurnaceError.None, Answer: JsonSerializer.Deserialize<FurnaceHeldDto>(run.LastAnswerJson));

            var now = Clock();
            if (run.EndedAt != null) return No<FurnaceHeldDto>(FurnaceError.Over, "That run is over.");
            var since = run.LastHeldAt ?? run.StartedAt;
            int season = await RiftbornWorldService.SeasonAsync(_context, realm);
            string? over = run.SeasonNumber != season ? "The season that run began in is over."
                : now - since > FurnaceRules.OpenFor ? "That run was left too long, and is over."
                : !await _context.PlayerParties.AnyAsync(p => p.Id == run.PartyId && p.GameInstanceId == realm && p.UserId == userId && p.WorldId == World)
                    ? "The company has left the Furnace." : null;
            if (over != null)
            {
                run.EndedAt = now;
                await _context.SaveChangesAsync();
                return No<FurnaceHeldDto>(FurnaceError.Over, over);
            }

            int believed = FurnaceRules.Believed(FurnaceRules.FieldSeed(realm.ToString(), season), run.StartWave, run.HeldWave, request.Wave,
                request.Kills, (now - since).TotalSeconds, out double wait);
            if (!finish)
            {
                if (run.HeldWave >= FurnaceRules.DeepestCounted)
                    return No<FurnaceHeldDto>(FurnaceError.NotBelieved, $"No wave past {FurnaceRules.DeepestCounted} is counted.");
                if (request.Wave != FurnaceRules.NextCheckpoint(run.HeldWave))
                    return No<FurnaceHeldDto>(FurnaceError.NotBelieved, "That is not this run's next checkpoint.");
                if (believed < request.Wave)
                {
                    _sessionLog.Log("FURNACE-DOUBT", $"user={userId} run={run.Id} said={request.Wave} kills={request.Kills} after={(now - since).TotalSeconds:0}s taken={believed} wait={wait:0}");
                    // A hair over, or a wait of whole seconds is refused again for its rounding.
                    return wait > 0
                        ? new FurnaceOutcome<FurnaceHeldDto>(FurnaceError.TooSoon, "Those waves could not have come so soon.", RetryAfterSeconds: (int)Math.Ceiling(wait + 0.001))
                        : No<FurnaceHeldDto>(FurnaceError.NotBelieved, "Those waves hold more than that.");
                }
            }

            int first = run.HeldWave + 1;
            var pay = new FurnacePay();
            bool pays = false;
            if (believed >= first)
            {
                if (!run.Paid && first <= FurnaceRules.PaidTo) run.Paid = await PaidRunsLeftAsync(realm, userId, run.Day) > 0;
                pays = run.Paid;
                if (pays) pay = FurnaceRules.PayFor(_content.RunTuning, first, believed, Dice);
                run.HeldWave = believed;
                run.LastHeldAt = now;
            }
            if (finish) run.EndedAt = now;

            var (best, isBest) = await ReachAsync(realm, userId, season, run.StartWave, run.HeldWave, now);
            // A stretch that pays held a wave, so there is a best to remember the season's first one on.
            var uniques = pays
                ? FurnaceRules.UniquesFor(first, believed, best?.FirstUniqueAt != null, _content.DroppableItems.ToList(), Dice, await RealmRarities.OddsAsync(_context, realm))
                : new List<ItemSaveData>();
            if (uniques.Count > 0 && best != null) best.FirstUniqueAt ??= now;
            await _context.SaveChangesAsync();
            await _gold.AddExperienceAsync(realm, userId, pay.Experience);
            await _wallet.GrantAsync(realm, userId, pay.Materials, $"furnace {first}-{believed}");
            int uniquesToday = uniques.Count > 0 ? uniques.Count + await UniquesSinceAsync(realm, userId, now.Date) : 0;
            await _items.GrantAsync(realm, userId, uniques, $"{UniqueSource}{believed}");

            var answer = new FurnaceHeldDto(run.Id, run.HeldWave, finish, run.Paid, pay.Experience, pay.Materials, best?.Deepest ?? 0, isBest,
                best?.Checkpoint ?? 0, await PaidRunsLeftAsync(realm, userId, now.Date), await RealmLevels.CapAsync(_context, realm), uniques);
            run.LastAsked = asked;
            run.LastAnswerJson = JsonSerializer.Serialize(answer);
            await _context.SaveChangesAsync();
            _sessionLog.Log(finish ? "FURNACE-END" : "FURNACE-CHECKPOINT",
                $"user={userId} run={run.Id} said={request.Wave} held={run.HeldWave} kills={request.Kills} paid={run.Paid} xp={pay.Experience} " +
                $"goods={string.Join(",", pay.Materials.Select(m => $"{m.MaterialName}x{m.Quantity}"))} uniques={string.Join(",", uniques.Select(u => $"{u.BossInfluence}:{u.Rarity}"))}");
            if (uniquesToday >= SuspectUniquesADay)
            {
                _sessionLog.Log("FURNACE-SUSPECT", $"user={userId} realm={realm} run={run.Id} uniques today={uniquesToday} held={run.HeldWave}");
                // The server's own log too: a release may keep no session log.
                _logger.LogWarning("FURNACE-SUSPECT: {User} in {Realm} has had {Uniques} uniques today (run {Run}, wave {Wave}).", userId, realm, uniquesToday, run.Id, run.HeldWave);
            }
            double took = (now - run.StartedAt).TotalSeconds;
            if (believed >= first && believed > SuspectPaceFrom && FurnaceRules.IsCheckpoint(believed) && took < SuspectSecondsAWave * (believed - run.StartWave))
            {
                _sessionLog.Log("FURNACE-SUSPECT", $"user={userId} realm={realm} run={run.Id} waves={run.StartWave + 1}-{believed} in={took:0}s");
                _logger.LogWarning("FURNACE-SUSPECT: {User} in {Realm} held waves {First} to {Last} in {Seconds:0} s (run {Run}).", userId, realm, run.StartWave + 1, believed, took, run.Id);
            }
            return new FurnaceOutcome<FurnaceHeldDto>(FurnaceError.None, Answer: answer);
        });

    /// <summary>The uniques the waves left this player since then. Read from the items' stories: a ledger row goes when its piece is salvaged or sold.</summary>
    private Task<int> UniquesSinceAsync(Guid realm, string userId, DateTime since) =>
        _context.ItemHistories.CountAsync(h => h.GameInstanceId == realm && h.UserId == userId && h.At >= since && h.Detail.StartsWith(UniqueSource));

    /// <summary>The season's best, now that <paramref name="held"/> is held. Only waves fought count: a run that held none makes no row.</summary>
    private async Task<(FurnaceBest? Best, bool IsBest)> ReachAsync(Guid realm, string userId, int season, int start, int held, DateTime now)
    {
        var best = await BestAsync(realm, userId, season);
        if (held <= start) return (best, false);
        if (best == null)
        {
            string? name = await _context.GameInstances.AsNoTracking().Where(g => g.Id == realm).Select(g => g.Name).FirstOrDefaultAsync();
            best = new FurnaceBest { GameInstanceId = realm, UserId = userId, SeasonNumber = season, RealmName = name?[..Math.Min(64, name.Length)] };
            _context.FurnaceBests.Add(best);
        }
        best.Checkpoint = Math.Max(best.Checkpoint, FurnaceRules.CheckpointIn(held));
        if (held >= FurnaceRules.SecondLookWave) best.SecondLookAt ??= now;
        if (held <= best.Deepest) return (best, false);
        (best.Deepest, best.DeepestAt) = (held, now);
        return (best, true);
    }

    /// <summary>Ends the player's open run here, or only <paramref name="partyId"/>'s; it keeps what it was paid. The caller saves.</summary>
    public static async Task<bool> EndOpenAsync(ApplicationDbContext context, Guid realm, string userId, DateTime now, Guid? partyId = null)
    {
        var open = await context.FurnaceRuns.Where(r => r.GameInstanceId == realm && r.UserId == userId && r.EndedAt == null
                                                        && (partyId == null || r.PartyId == partyId)).ToListAsync();
        foreach (var run in open) run.EndedAt = now;
        return open.Count > 0;
    }

    // -----------------------------------------------------------------
    // The Workshop
    // -----------------------------------------------------------------

    /// <summary>Raises one piece to the rank named, for Cinders. The charge and the rank are one transaction.</summary>
    public Task<FurnaceOutcome<FurnaceDto>> RaiseAsync(Guid realm, string userId, WorkshopRaiseRequest request) =>
        InTurnAsync(realm, async () =>
        {
            if (request.SharedContractVersion != SharedContract.Version) return No<FurnaceDto>(FurnaceError.ContractMismatch, OldRules);
            if (!await IsOpenAsync(realm, userId)) return No<FurnaceDto>(FurnaceError.Shut, "The way into the Furnace is sealed.");

            int season = await RiftbornWorldService.SeasonAsync(_context, realm);
            var row = await _context.WorkshopRanks.FirstOrDefaultAsync(w => w.GameInstanceId == realm && w.UserId == userId && w.Piece == request.Piece);
            int has = row != null && row.SeasonNumber == season ? row.Rank : 0;
            if (FurnaceRules.WhyNotRaise(request.Piece, has, request.Rank) is { } why) return No<FurnaceDto>(FurnaceError.Refused, why);

            int cost = FurnaceRules.RankCost(request.Piece, request.Rank);
            var spent = await _wallet.SpendAsync(realm, userId,
                new[] { new MaterialGrant { MaterialName = FireTemperRules.Cinder, Quantity = cost } }, $"workshop {request.Piece} {request.Rank}");
            if (!spent.Succeeded) return No<FurnaceDto>(FurnaceError.NotEnough, $"That takes {cost:N0} Cinders.");

            if (row == null) _context.WorkshopRanks.Add(row = new WorkshopRank { GameInstanceId = realm, UserId = userId, Piece = request.Piece });
            (row.Rank, row.SeasonNumber) = (request.Rank, season);
            await _context.SaveChangesAsync();
            _sessionLog.Log("FURNACE-RAISE", $"user={userId} realm={realm} piece={request.Piece} rank={request.Rank} cinders={cost}");
            return new FurnaceOutcome<FurnaceDto>(FurnaceError.None, Answer: await StateAsync(realm, userId));
        });

    // -----------------------------------------------------------------
    // The season's end, leaving, and Combat Debug
    // -----------------------------------------------------------------

    /// <summary>The season's end: runs, ranks and the Cinders that buy them go. The bests stay, for the all-time board. The caller saves.</summary>
    public static void ResetRealm(ApplicationDbContext context, Guid realm)
    {
        context.FurnaceRuns.RemoveRange(context.FurnaceRuns.Where(r => r.GameInstanceId == realm));
        context.WorkshopRanks.RemoveRange(context.WorkshopRanks.Where(r => r.GameInstanceId == realm));
        context.PlayerMaterials.RemoveRange(context.PlayerMaterials.Where(m => m.GameInstanceId == realm && m.MaterialName == FireTemperRules.Cinder));
    }

    /// <summary>
    /// A player leaves the realm: this season's best goes too, or they would come back to its checkpoints. That its certain unique has been
    /// had stays, or leaving and joining again would earn another. The caller saves.
    /// </summary>
    public static async Task LeaveAsync(ApplicationDbContext context, Guid realm, string userId)
    {
        int season = await RiftbornWorldService.SeasonAsync(context, realm);
        context.FurnaceRuns.RemoveRange(context.FurnaceRuns.Where(r => r.GameInstanceId == realm && r.UserId == userId));
        context.WorkshopRanks.RemoveRange(context.WorkshopRanks.Where(r => r.GameInstanceId == realm && r.UserId == userId));
        var best = await context.FurnaceBests.FirstOrDefaultAsync(b => b.GameInstanceId == realm && b.UserId == userId && b.SeasonNumber == season);
        if (best?.FirstUniqueAt == null)
        {
            if (best != null) context.FurnaceBests.Remove(best);
            return;
        }
        (best.Deepest, best.Checkpoint, best.DeepestAt, best.SecondLookAt) = (0, 0, null, null);
    }

    /// <summary>Combat Debug: this season's deepest wave (0 forgets it), and none of today's paid runs used.</summary>
    public Task<FurnaceDto?> DebugSetAsync(Guid realm, string userId, int deepest) => InTurnAsync(realm, async () =>
    {
        int season = await RiftbornWorldService.SeasonAsync(_context, realm);
        _context.FurnaceRuns.RemoveRange(_context.FurnaceRuns.Where(r => r.GameInstanceId == realm && r.UserId == userId));
        if (await BestAsync(realm, userId, season) is { } old) _context.FurnaceBests.Remove(old);
        await _context.SaveChangesAsync();
        await ReachAsync(realm, userId, season, 0, Math.Clamp(deepest, 0, 1000), Clock());
        await _context.SaveChangesAsync();
        return await StateAsync(realm, userId);
    });

    /// <summary>Combat Debug: a unique as that boss wave would leave it. Null when no piece fits.</summary>
    public async Task<ItemSaveData?> DebugUniqueAsync(Guid realm, string userId, int wave, string? id)
    {
        wave = Math.Clamp(wave, FurnaceRules.UniqueFrom, FurnaceRules.PaidTo);
        if (id != null && BossInfluenceRules.Find(id)?.World != OtherWorld.Furnace) return null;
        var piece = FurnaceRules.MakeUnique(wave, _content.DroppableItems.ToList(), Dice, await RealmRarities.OddsAsync(_context, realm), id);
        if (piece != null) await _items.GrantAsync(realm, userId, new[] { piece }, $"debug furnace unique wave={wave}");
        return piece;
    }

    private const string OldRules = "Your game is running different rules from the server.";

    private static FurnaceOutcome<T> No<T>(FurnaceError error, string? why) where T : class => new(error, why);

    private Task<T> InTurnAsync<T>(Guid realm, Func<Task<T>> work) => RealmLock.QueueAsync(_context, realm, work, ofThisSeason: true);
}
