using System.Text.Json.Nodes;
using Enums;
using StateManagement.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// A rift as one player sees it. A Great Rift with <c>SealedAt</c> set is safe, and still open to fight while its stage is
/// Open. <c>Places</c> is how many of its places this player may enter, the first ones (<see cref="RiftRules.PlacesOpen"/>).
/// </summary>
public record RiftView(
    Guid Id, RiftKind Kind, RiftStage Stage, string RegionId, string? TargetUserId, string? TargetName,
    DateTime OmenAt, DateTime OpensAt, DateTime ClosesAt, DateTime? InvadedAt,
    DateTime? SealedAt, string? SealedByName,
    ItemRarityTypes? MyChest, bool MyChestOpened, int Places,
    RiftContractView? Contract = null, RiftEruption Eruption = RiftEruption.None);

/// <summary>
/// The rifts a realm's map shows: every live one, and the recently ended ones. <c>Scars</c> are the regions where a Great
/// Rift was sealed this season: the hex keeps a faint mark until the season ends (§2.3, phase 7). <c>ScarNames</c> says who
/// sealed the latest one in each.
/// </summary>
public record RiftsResponse(List<RiftView> Live, List<RiftView> Recent, List<string>? Scars = null,
    Dictionary<string, string>? ScarNames = null);

/// <summary>What a won rift fight did (<see cref="RiftService.RecordWinAsync"/>): whether it sealed the rift, and the chest it gave or raised.</summary>
public record RiftWinResult(bool Sealed = false, ItemRarityTypes? Chest = null);

/// <summary>What the hub sends when a rift changes stage; the client asks for the rest.</summary>
public record RiftUpdatedNotification(Guid RiftId, RiftKind Kind, RiftStage Stage, string RegionId);

public record RiftChestResponse(ItemRarityTypes Rarity, List<ItemSaveData> Items);

public enum RiftChestError { None, NoSuchRift, NoChest, AlreadyOpened, NothingToRoll }

/// <summary>
/// Rifts from other realms (Invasions spec, revision R1–R7; phase 1, "the rift's life"). Announces
/// each rift when <see cref="RiftRules"/> says it is due, opens it, and when its time runs out erupts an unsealed
/// Great Rift or invades a Lesser Rift's region. Wins are <see cref="RecordWinAsync"/>'s: one seals a Lesser Rift, and the
/// first at a Great Rift's Heart seals it for the realm. It stays open to fight until its time is up (long-road §4.4).
///
/// <para>Advanced once a minute by the <see cref="SiegeScheduler"/>, and by every read of a realm's
/// rifts first, so a restart never skips one. An erupting Great Rift hands its region to the Riftborn faction
/// (<see cref="FactionService.EruptAsync"/>, phase 6): wild land seized, held land besieged, or past the cap a surge.</para>
/// </summary>
public partial class RiftService
{
    private static readonly TimeSpan RecentFor = TimeSpan.FromHours(24);

    private readonly ApplicationDbContext _context;
    private readonly IGameContentProvider _content;
    private readonly ItemLedgerService _items;
    private readonly ISessionLog _sessionLog;
    private readonly ILogger<RiftService> _logger;
    private readonly IHubContext<GameHub> _hub;
    private readonly RealmPresence _presence;
    private readonly WarLogService? _warLog;
    private readonly LetterService? _letters;
    private readonly SeasonScoreService? _scores;
    private readonly GoldService? _gold;
    private readonly FactionService? _factions;

    private static readonly Random Dice = new();

    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    public RiftService(ApplicationDbContext context, IGameContentProvider content, ItemLedgerService items,
        ISessionLog sessionLog, ILogger<RiftService> logger, IHubContext<GameHub> hub, RealmPresence presence,
        WarLogService? warLog = null, LetterService? letters = null, SeasonScoreService? scores = null, GoldService? gold = null,
        FactionService? factions = null)
    {
        _factions = factions;
        _context = context;
        _content = content;
        _items = items;
        _sessionLog = sessionLog;
        _logger = logger;
        _hub = hub;
        _presence = presence;
        _warLog = warLog;
        _letters = letters;
        _scores = scores;
        _gold = gold;
    }

    // -----------------------------------------------------------------
    // The rift's life
    // -----------------------------------------------------------------

    /// <summary>Advances every realm with a world. Returns how many rifts were announced or moved on.</summary>
    public async Task<int> AdvanceAllAsync()
    {
        var realms = await _context.WorldViewGameData.AsNoTracking().Select(w => w.GameInstanceId)
            .Where(id => _context.GameInstances.Any(g => g.Id == id && g.DeletedAt == null)).ToListAsync();
        int changed = 0;
        foreach (var realm in realms)
        {
            try
            {
                changed += await AdvanceAsync(realm);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not advance the rifts of {Instance}.", realm);
                _context.ChangeTracker.Clear();
            }
        }
        return changed;
    }

    /// <summary>
    /// Moves this realm's rifts on to where the clock says they are, then announces the next of each
    /// kind if it is due. Returns how many rifts changed.
    /// </summary>
    public async Task<int> AdvanceAsync(Guid gameInstanceId)
    {
        var now = Clock();
        var instance = await _context.GameInstances.AsNoTracking().FirstOrDefaultAsync(g => g.Id == gameInstanceId);
        if (instance == null || instance.SeasonHasExpired(now)) return 0;

        int changed = 0;
        var due = await _context.Rifts.AsNoTracking()
            .Where(r => r.GameInstanceId == gameInstanceId && r.SeasonNumber == instance.SeasonNumber &&
                        ((r.Stage == RiftStage.Omen && r.OpensAt <= now) ||
                         ((r.Stage == RiftStage.Omen || r.Stage == RiftStage.Open) && r.ClosesAt <= now)))
            .Select(r => r.Id).ToListAsync();
        foreach (var rift in due)
        {
            // One that fails is undone whole and tried again by the next sweep; it does not hold the others up.
            try { if (await MoveOnAsync(gameInstanceId, rift, now)) changed++; }
            catch (Exception ex) when (ex is not SeasonTurnedException) { _logger.LogError(ex, "Rift {Rift} could not move on; it stays as it was until it can.", rift); }
        }
        changed += await LapseHoldsAsync(gameInstanceId, now);

        var world = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        if (world == null) return changed;
        var regions = WorldRegionBlob.ReadAllRegions(JsonNode.Parse(world.GameData));

        changed += await FollowTheLandAsync(gameInstanceId, instance.SeasonNumber, regions);

        if (await ActivePlayersAsync(gameInstanceId, now) == 0) return changed;

        foreach (var kind in new[] { RiftKind.Great, RiftKind.Lesser })
            if (await AnnounceIfDueAsync(instance, kind, regions, now) != null) changed++;
        return changed;
    }

    /// <summary>
    /// A Lesser Rift and its invasion go with the land (R4): when its region has a new player lord, the rift is
    /// theirs to close. Land no player holds keeps the rift's last lord.
    /// </summary>
    private async Task<int> FollowTheLandAsync(Guid gameInstanceId, int season, IReadOnlyList<WorldRegionData> regions)
    {
        var lesser = await _context.Rifts
            .Where(r => r.GameInstanceId == gameInstanceId && r.SeasonNumber == season && r.Kind == RiftKind.Lesser &&
                        (r.Stage == RiftStage.Omen || r.Stage == RiftStage.Open || r.Stage == RiftStage.Invaded))
            .ToListAsync();
        int moved = 0;
        foreach (var rift in lesser)
        {
            var region = regions.FirstOrDefault(r => r.RegionId == rift.RegionId);
            if (region == null || region.Ownership != LocationOwnership.Player || string.IsNullOrEmpty(region.OwnerUserId)) continue;
            if (string.Equals(region.OwnerUserId, rift.TargetUserId, StringComparison.Ordinal)) continue;

            string? was = rift.TargetUserId;
            rift.TargetUserId = region.OwnerUserId;
            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                await _context.Entry(rift).ReloadAsync();
                continue;
            }
            moved++;
            _sessionLog.Log("RIFT", $"realm={gameInstanceId} rift={rift.Id} region={rift.RegionId} lord {was} -> {rift.TargetUserId}");
            // The old lord's contract was theirs to make (R7): it ends, and its gold goes back.
            await VoidForNewLordAsync(rift);
            await BroadcastAsync(rift);
        }
        return moved;
    }

    /// <summary>
    /// The realm's invasions (R4), ongoing and ended, for the rules that ask whether a region was invaded at a
    /// moment: its roads' ambushes and its diggings. A season's reset deletes its rifts, so these are this season's.
    /// </summary>
    public static async Task<List<Invasion>> InvasionsAsync(ApplicationDbContext context, Guid gameInstanceId)
    {
        var rows = await context.Rifts.AsNoTracking()
            .Where(r => r.GameInstanceId == gameInstanceId && r.Kind == RiftKind.Lesser && r.InvadedAt != null)
            .Select(r => new { r.Id, r.RegionId, r.InvadedAt, r.Stage, r.SealedAt })
            .ToListAsync();
        return rows.Select(r => new Invasion
        {
            RiftId = r.Id.ToString(),
            RegionId = r.RegionId,
            From = Utc(r.InvadedAt!.Value),
            Until = r.Stage == RiftStage.Invaded ? null : Utc(r.SealedAt) ?? Utc(r.InvadedAt!.Value),
        }).ToList();
    }

    /// <summary>One rift's stage, brought up to <paramref name="now"/>. False if nothing was due, or another request moved it first.</summary>
    private Task<bool> MoveOnAsync(Guid gameInstanceId, Guid riftId, DateTime now) =>
        // Its stage, what its eruption does to the land and the season's count of that are one change.
        RealmLock.RunAsync(_context, gameInstanceId, async _ =>
            await _context.Rifts.FirstOrDefaultAsync(r => r.Id == riftId && r.GameInstanceId == gameInstanceId) is { } rift
            && await MoveOnCoreAsync(rift, now));

    private async Task<bool> MoveOnCoreAsync(Rift rift, DateTime now)
    {
        var was = rift.Stage;
        if (rift.Stage == RiftStage.Omen && now >= rift.OpensAt) rift.Stage = RiftStage.Open;
        if (rift.Stage == RiftStage.Open && now >= rift.ClosesAt)
        {
            if (rift.Kind == RiftKind.Great)
            {
                // Sealed while it was open: the land is safe, and only now is the tear gone.
                rift.Stage = rift.SealedAt != null ? RiftStage.Sealed : RiftStage.Erupted;
            }
            else
            {
                rift.Stage = RiftStage.Invaded;
                rift.InvadedAt = rift.ClosesAt;
            }
        }
        if (rift.Stage == was) return false;

        await _context.SaveChangesAsync();
        if (rift.Stage == RiftStage.Erupted) await EruptAsync(rift);
        await AnnounceStageAsync(rift, was);
        return true;
    }

    /// <summary>
    /// What an erupted Great Rift does to its region (R8): wild land becomes the Riftborn's, held land gets a Riftborn
    /// siege, and past the season's cap on land from eruptions the Riftborn surge instead.
    /// Only the request that moved the rift to Erupted gets here, so it happens once.
    /// </summary>
    private async Task EruptAsync(Rift rift)
    {
        if (_factions == null) return;
        int landErupted = await _context.Rifts.AsNoTracking().CountAsync(r =>
            r.GameInstanceId == rift.GameInstanceId && r.SeasonNumber == rift.SeasonNumber && r.Id != rift.Id &&
            (r.Eruption == RiftEruption.Seized || r.Eruption == RiftEruption.Besieged));
        rift.Eruption = await _factions.EruptAsync(rift.GameInstanceId, rift.RegionId, landErupted, rift.ClosesAt);
        await _context.SaveChangesAsync();
    }

    /// <summary>The war log, letters and broadcast for a rift that has just moved from <paramref name="was"/>.</summary>
    private async Task AnnounceStageAsync(Rift rift, RiftStage was)
    {
        var at = rift.Stage switch
        {
            RiftStage.Open => rift.OpensAt,
            RiftStage.Erupted or RiftStage.Invaded => rift.ClosesAt,
            _ => Clock(),
        };

        if (_warLog != null)
        {
            // A Great Rift is the realm's news at every turn; a Lesser Rift only when it goes wrong.
            if (rift.Kind == RiftKind.Great && rift.Stage == RiftStage.Open && was == RiftStage.Omen)
                await _warLog.RecordAsync(rift.GameInstanceId, WarLogKind.RiftOpened, null, null, rift.RegionId, "Great", at);
            if (rift.Stage == RiftStage.Erupted)
                await _warLog.RecordAsync(rift.GameInstanceId, WarLogKind.RiftErupted, null, null, rift.RegionId,
                    rift.Eruption == RiftEruption.None ? "Great" : rift.Eruption.ToString(), at);
            if (rift.Stage == RiftStage.Invaded)
                await _warLog.RecordAsync(rift.GameInstanceId, WarLogKind.RegionInvaded, null, rift.TargetUserId, rift.RegionId, "Lesser", at);
        }

        if (_letters != null && rift.Stage == RiftStage.Invaded && rift.TargetUserId != null)
            await _letters.SendAsync(rift.GameInstanceId, rift.TargetUserId, LetterKind.RegionInvaded, at,
                $"rift:{rift.Id}:invaded", rift.RegionId, rift.Id.ToString());

        // Those told it was coming hear what it did (a besieged lord also has the siege's own letter).
        if (_letters != null && rift.Stage == RiftStage.Erupted && rift.Eruption != RiftEruption.None)
        {
            var world = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == rift.GameInstanceId);
            if (world != null)
                foreach (var neighbour in NeighboursOf(rift.RegionId, WorldRegionBlob.ReadAllRegions(JsonNode.Parse(world.GameData))))
                    await _letters.SendAsync(rift.GameInstanceId, neighbour, LetterKind.RiftErupted, at,
                        $"rift:{rift.Id}:erupted", rift.RegionId, rift.Id.ToString(), detail: rift.Eruption.ToString());
        }

        _sessionLog.Log("RIFT", $"realm={rift.GameInstanceId} rift={rift.Id} kind={rift.Kind} region={rift.RegionId} {was}->{rift.Stage}");
        await BroadcastAsync(rift);
    }

    /// <summary>
    /// Announces the next rift of <paramref name="kind"/> if its omen is due: a Great Rift once the last
    /// is over, a Lesser Rift in an online player's region. Null if none was announced.
    /// </summary>
    private async Task<Rift?> AnnounceIfDueAsync(GameInstance instance, RiftKind kind, IReadOnlyList<WorldRegionData> regions, DateTime now)
    {
        var mine = await _context.Rifts.AsNoTracking()
            .Where(r => r.GameInstanceId == instance.Id && r.SeasonNumber == instance.SeasonNumber && r.Kind == kind)
            .ToListAsync();

        // Only one Great Rift at a time.
        if (kind == RiftKind.Great && mine.Any(r => RiftRules.IsLive(r.Stage))) return null;

        var last = mine.OrderByDescending(r => r.EventNumber).FirstOrDefault();
        int number = (last?.EventNumber ?? 0) + 1;
        string realmId = instance.Id.ToString();

        var due = RiftRules.DueToOpen(kind, realmId, number, instance.SeasonStartedAt, last?.OpensAt, last?.ClosesAt);
        if (now < due - RiftRules.OmenLeadOf(kind)) return null;

        var opens = RiftRules.OpensAt(kind, due, now);
        if (!RiftRules.InSeason(kind, opens, instance.SeasonStartedAt, instance.SeasonEndsAt)) return null;

        WorldRegionData? region;
        if (kind == RiftKind.Great)
        {
            region = RiftRules.PickGreat(regions, realmId, number);
        }
        else
        {
            var online = _presence.SeenSince(instance.Id, now - RiftRules.OnlineWithin);
            var withRift = mine.Where(r => RiftRules.IsLive(r.Stage) && r.TargetUserId != null)
                .Select(r => r.TargetUserId!).ToHashSet();
            var candidates = RiftRules.LesserCandidates(regions, online, withRift);
            var spared = await SparedNewcomersAsync(instance, candidates, regions, now);
            if (spared.Count > 0) candidates = RiftRules.LesserCandidates(regions, online, withRift, spared);
            region = RiftRules.PickLesser(candidates, realmId, number);
        }
        if (region == null) return null;

        // The season's first Great Rift waits for a hero strong enough to fight one (riftborn-world D8). Asked last: it reads saves.
        if (kind == RiftKind.Great && mine.Count == 0 && !await HeroIsReadyAsync(instance)) return null;

        var rift = new Rift
        {
            GameInstanceId = instance.Id,
            SeasonNumber = instance.SeasonNumber,
            Kind = kind,
            EventNumber = number,
            RegionId = region.RegionId,
            TargetUserId = kind == RiftKind.Lesser ? region.OwnerUserId : null,
            Stage = RiftStage.Omen,
            OmenAt = now,
            OpensAt = opens,
            ClosesAt = opens + RiftRules.OpenForOf(kind),
            BreachMax = 1,
            Breach = 1,
        };
        if (!await TryAddAsync(rift)) return null;

        await AnnounceOmenAsync(rift, regions);
        return rift;
    }

    /// <summary>
    /// Who among the owners of <paramref name="candidates"/> a Lesser Rift passes over (long road §6,
    /// <see cref="RiftRules.SparesNewcomer"/>). Asked only once a rift is due, and only reads: never through
    /// <c>RoadRecord.RowAsync</c>, which would make a row. A player with no row yet is not spared.
    /// </summary>
    private async Task<HashSet<string>> SparedNewcomersAsync(GameInstance instance, List<WorldRegionData> candidates,
        IReadOnlyList<WorldRegionData> regions, DateTime now)
    {
        var spared = new HashSet<string>();
        var owners = candidates.Select(r => r.OwnerUserId!).Distinct().ToList();
        if (owners.Count == 0) return spared;

        var rows = await _context.FirstStepsProgress.AsNoTracking()
            .Where(p => p.GameInstanceId == instance.Id && owners.Contains(p.UserId))
            .ToListAsync();
        if (rows.Count == 0) return spared;

        // A week from their first arrival in the realm, in any season: a new season does not spare anyone again.
        var ids = rows.Select(r => r.UserId).ToList();
        var arrived = await _context.SeasonScores.AsNoTracking()
            .Where(s => s.GameInstanceId == instance.Id && ids.Contains(s.UserId) && s.JoinedAt != null)
            .GroupBy(s => s.UserId)
            .Select(g => new { UserId = g.Key, First = g.Min(s => s.JoinedAt) })
            .ToDictionaryAsync(a => a.UserId, a => a.First);

        foreach (var row in rows)
        {
            int held = regions.Count(r => RiftRules.IsPlayerHeld(r) && r.OwnerUserId == row.UserId);
            if (RiftRules.SparesNewcomer(row.KeepsAll, row.ChaptersBefore, row.RoadKeys.Contains(RoadRules.Marches), held,
                    arrived.TryGetValue(row.UserId, out var first) ? first : null, now))
                spared.Add(row.UserId);
        }
        return spared;
    }

    /// <summary>
    /// For a realm and season where nobody had a hero of <see cref="RiftRules.GreatHeroLevel"/>: the newest save read when
    /// that was found. Rifts advance every minute and on every read, so only saves written since are read again.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Realm, int Season), DateTime> NoHeroUpTo = new();

    /// <summary>Whether any member of the realm has a hero of <see cref="RiftRules.GreatHeroLevel"/>. Who met the mark is logged.</summary>
    private async Task<bool> HeroIsReadyAsync(GameInstance instance)
    {
        var key = (instance.Id, instance.SeasonNumber);
        var saves = _context.PlayerGameData.AsNoTracking().Where(p => p.GameInstanceId == instance.Id);
        if (NoHeroUpTo.TryGetValue(key, out var upTo))
        {
            // A minute's overlap, for a save stamped before that read and committed after it.
            var since = upTo.AddMinutes(-1);
            saves = saves.Where(p => p.UpdatedAt >= since);
        }

        var newest = upTo;
        foreach (var row in await saves.Select(p => new { p.UserId, p.UpdatedAt }).ToListAsync())
        {
            var save = await MarchingArmy.LoadPlayerSaveAsync(_context, _logger, instance.Id, row.UserId);
            long highest = save?.Characters?.Where(c => c != null).Select(c => c.Level).DefaultIfEmpty(0).Max() ?? 0;
            if (RiftRules.GreatMayOpen(highest))
            {
                _sessionLog.Log("RIFT", $"realm={instance.Id} season={instance.SeasonNumber} Great Rifts may open: " +
                    $"user={row.UserId} has a hero of level {highest}");
                return true;
            }
            if (row.UpdatedAt > newest) newest = row.UpdatedAt;
        }
        // Only once every save was read and none qualified: a hero found above is found again if the rift could not be added.
        if (newest > DateTime.MinValue) NoHeroUpTo[key] = newest;
        return false;
    }

    /// <summary>Adds a new rift; false if another request announced the same one first (the unique number).</summary>
    private async Task<bool> TryAddAsync(Rift rift)
    {
        _context.Rifts.Add(rift);
        try
        {
            await _context.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException)
        {
            _context.Entry(rift).State = EntityState.Detached;
            return false;
        }
    }

    /// <summary>The war log and letters for a newly announced rift: its holder for a Lesser Rift, its neighbours for a Great one.</summary>
    private async Task AnnounceOmenAsync(Rift rift, IReadOnlyList<WorldRegionData> regions)
    {
        if (rift.Kind == RiftKind.Great)
        {
            if (_warLog != null)
                await _warLog.RecordAsync(rift.GameInstanceId, WarLogKind.RiftOmen, null, null, rift.RegionId, "Great", rift.OmenAt);

            if (_letters != null)
                foreach (var neighbour in NeighboursOf(rift.RegionId, regions))
                    await _letters.SendAsync(rift.GameInstanceId, neighbour, LetterKind.RiftNear, rift.OmenAt,
                        $"rift:{rift.Id}:near", rift.RegionId, rift.Id.ToString());
        }
        else if (_letters != null && rift.TargetUserId != null)
        {
            await _letters.SendAsync(rift.GameInstanceId, rift.TargetUserId, LetterKind.RiftOmen, rift.OmenAt,
                $"rift:{rift.Id}:omen", rift.RegionId, rift.Id.ToString());
        }

        _sessionLog.Log("RIFT", $"realm={rift.GameInstanceId} rift={rift.Id} kind={rift.Kind} #{rift.EventNumber} " +
            $"region={rift.RegionId} omen opens={rift.OpensAt:O} target={rift.TargetUserId}");
        await BroadcastAsync(rift);
    }

    /// <summary>The players who hold the rift's region or one next to it.</summary>
    private static HashSet<string> NeighboursOf(string regionId, IReadOnlyList<WorldRegionData> regions)
    {
        var at = regions.FirstOrDefault(r => r.RegionId == regionId);
        var players = new HashSet<string>(StringComparer.Ordinal);
        if (at == null) return players;
        foreach (var r in regions)
            if (r.Ownership == LocationOwnership.Player && !string.IsNullOrEmpty(r.OwnerUserId) &&
                HexCoord.Distance(r.Hex, at.Hex) <= 1)
                players.Add(r.OwnerUserId);
        return players;
    }

    /// <summary>The realm's players seen in the last day: by a save, or by being connected.</summary>
    private async Task<int> ActivePlayersAsync(Guid gameInstanceId, DateTime now)
    {
        var since = now - RiftRules.DeadRealmAfter;
        var saved = await _context.PlayerGameData.AsNoTracking()
            .Where(p => p.GameInstanceId == gameInstanceId && p.UpdatedAt >= since)
            .Select(p => p.UserId).ToListAsync();
        var seen = _presence.SeenSince(gameInstanceId, since);
        seen.UnionWith(saved);
        return seen.Count;
    }

    // -----------------------------------------------------------------
    // Winning at it, and sealing it
    // -----------------------------------------------------------------

    /// <summary>
    /// A win at one of the rift's places. One win seals a Lesser Rift and gives its closer the chest. A Great Rift's
    /// <b>Heart</b> gives its winner a chest of their own, once a rift, and the first one while it is open seals it for the
    /// realm; a later win at a higher empower raises a chest still unopened. A Great Rift that closed mid-fight still gives
    /// the chest, since the fight was begun in time, but is not sealed by it. Who may fight it is the caller's to check,
    /// and the caller tells the realm with <see cref="AnnounceAsync"/> once the win is committed: everyone reads the rifts
    /// again at that word, and must not read them as they were.
    /// </summary>
    /// <param name="seals">False for a guest's win in a fight together: the chest and its points are theirs, sealing the rift is the leader's.</param>
    public async Task<RiftWinResult> RecordWinAsync(Guid riftId, string userId, int index, int empower = 0, bool seals = true)
    {
        bool sealedNow = false, firstChest = false;
        ItemRarityTypes? chest = null;
        Rift? rift = null;

        await Concurrency.RetryAsync(_context, async () =>
        {
            // Both rows afresh on every try. A lost race reloads only the row that lost it, and this player's still carrying the
            // last try's chest would read as "already had one": no points and no letter.
            foreach (var tracked in _context.ChangeTracker.Entries<RiftContribution>()
                         .Where(e => e.Entity.RiftId == riftId && e.Entity.UserId == userId).ToList())
                tracked.State = EntityState.Detached;
            await Concurrency.RefreshAsync<Rift>(_context, r => r.Id == riftId);
            rift = await _context.Rifts.FirstOrDefaultAsync(r => r.Id == riftId);
            (sealedNow, firstChest, chest) = (false, false, null);
            if (rift == null) return;

            var now = Clock();
            bool great = rift.Kind == RiftKind.Great;
            // By the clock, not the stage alone: the stage moves on a sweep, up to a minute late.
            bool open = RiftRules.CanFight(rift.Stage) && (!great || now < rift.ClosesAt);
            if (!great && !open) return;

            var mine = await _context.RiftContributions.FirstOrDefaultAsync(c => c.RiftId == riftId && c.UserId == userId);
            if (mine == null)
            {
                mine = new RiftContribution { RiftId = riftId, UserId = userId };
                _context.RiftContributions.Add(mine);
            }
            mine.Wins++;
            mine.LastWinAt = now;

            if (!great || index == RiftRules.HeartIndex)
            {
                var earned = great ? RiftRules.GreatChest(empower) : RiftRules.LesserChest;
                firstChest = mine.ChestRarity == null;
                if (firstChest || (mine.ChestOpenedAt == null && earned > mine.ChestRarity)) mine.ChestRarity = chest = earned;

                if (seals && open && rift.SealedAt == null)
                {
                    sealedNow = true;
                    rift.SealedAt = now;
                    rift.SealedByUserId = userId;
                    // A Great Rift stays open to the rest of the realm until its time is up (long-road §4.4).
                    if (!great) rift.Stage = RiftStage.Sealed;
                }
            }
            await _context.SaveChangesAsync();
        });
        if (rift == null) return new RiftWinResult();

        if (sealedNow && rift.Kind == RiftKind.Lesser) await SettleContractAsync(rift, userId);
        await PayAsync(rift, userId, sealedNow, firstChest, chest);
        return new RiftWinResult(sealedNow, chest);
    }

    /// <summary>What a win brought beyond its run: season points, the letter with its chest, and the war log line if it sealed the rift.</summary>
    private async Task PayAsync(Rift rift, string userId, bool sealedNow, bool firstChest, ItemRarityTypes? chest)
    {
        bool great = rift.Kind == RiftKind.Great;
        double points = great
            ? (firstChest ? RiftRules.GreatHeartPoints : 0) + (sealedNow ? RiftRules.GreatSealPoints : 0)
            : sealedNow ? RiftRules.LesserSealPoints : 0;
        if (_scores != null && points > 0) await _scores.AwardAsync(rift.GameInstanceId, userId, SeasonDeed.RiftSealed, points);

        if (_letters != null && chest != null)
        {
            string key = $"rift:{rift.Id}:sealed";
            string detail = $"{rift.Kind}:{chest}:{(rift.SealedByUserId == userId ? "sealed" : "won")}";
            if (firstChest)
                await _letters.SendAsync(rift.GameInstanceId, userId, LetterKind.RiftSealed, Clock(), key, rift.RegionId, rift.Id.ToString(), detail: detail);
            else
                await _letters.AmendAsync(rift.GameInstanceId, userId, key, detail);
        }

        if (sealedNow)
        {
            if (_warLog != null)
                await _warLog.RecordAsync(rift.GameInstanceId, WarLogKind.RiftSealed, userId,
                    great ? null : rift.TargetUserId, rift.RegionId, rift.Kind.ToString(), rift.SealedAt);
            if (great) await TellOfTheGateAsync(rift, userId);
            _sessionLog.Log("RIFT", $"realm={rift.GameInstanceId} rift={rift.Id} kind={rift.Kind} region={rift.RegionId} sealed by={userId}");
        }
    }

    /// <summary>The season's first Great Rift sealed opens the Riftborn's gate (riftborn-world §4.2): a war log line, and a letter to everyone.</summary>
    private async Task TellOfTheGateAsync(Rift rift, string userId)
    {
        var first = await RiftbornWorldService.OpenedByAsync(_context, rift.GameInstanceId, rift.SeasonNumber);
        if (first?.Id != rift.Id) return;
        if (_warLog != null)
            await _warLog.RecordAsync(rift.GameInstanceId, WarLogKind.RiftbornGateOpened, userId, null, rift.RegionId, null, rift.SealedAt);
        if (_letters != null)
        {
            string by = await NameOfAsync(userId);
            foreach (var member in await MembersAsync(rift.GameInstanceId))
                await _letters.SendAsync(rift.GameInstanceId, member, LetterKind.RiftbornGate, rift.SealedAt ?? Clock(),
                    $"riftborn-gate:{rift.SeasonNumber}", rift.RegionId, actorName: by);
        }
        _sessionLog.Log("RIFTBORN-GATE", $"realm={rift.GameInstanceId} season={rift.SeasonNumber} opened by={userId} rift={rift.Id}");
    }

    /// <summary>Tells the realm a rift has changed, so every client reads the rifts again.</summary>
    public async Task AnnounceAsync(Guid riftId)
    {
        try
        {
            var rift = await _context.Rifts.AsNoTracking().FirstOrDefaultAsync(r => r.Id == riftId);
            if (rift != null) await BroadcastAsync(rift);
        }
        catch (Exception ex)
        {
            // The win is already paid: not being able to tell the realm must not fail its claim.
            _logger.LogWarning(ex, "Could not announce rift {Rift}.", riftId);
        }
    }

    /// <summary>
    /// The places this player has won at the season's Great Rifts, fight by fight: 0 the Breach, 1 the Hollow, 2 the Heart.
    /// Only land of <see cref="RiftRules.GreatLeastTier"/> or higher counts (a season begun before 2.25.0 has wins in tier II
    /// land). Read from the player's site clears, which the season's end and leaving the realm delete. A Lesser Rift never counts.
    /// </summary>
    /// <param name="andRift">A rift whose own wins count too, whatever its land: going on at the rift one stands in.</param>
    public static async Task<HashSet<int>> GreatPlacesWonAsync(ApplicationDbContext context, Guid gameInstanceId, int season,
        string userId, IReadOnlyList<WorldRegionData> regions, Guid? andRift = null)
    {
        var rifts = await context.Rifts.AsNoTracking()
            .Where(r => r.GameInstanceId == gameInstanceId && r.SeasonNumber == season && r.Kind == RiftKind.Great)
            .Select(r => new { r.Id, r.RegionId }).ToListAsync();
        var hard = regions.Where(IsRoadLand).Select(r => r.RegionId).ToHashSet(StringComparer.Ordinal);
        var counted = rifts.Where(r => hard.Contains(r.RegionId) || r.Id == andRift).Select(r => r.Id).ToHashSet();
        var won = new HashSet<int>();
        if (counted.Count == 0) return won;

        var clears = await context.PlayerSiteClears.AsNoTracking()
            .Where(c => c.GameInstanceId == gameInstanceId && c.UserId == userId && c.SiteId.StartsWith(RiftRules.SitePrefix))
            .Select(c => c.SiteId).ToListAsync();
        foreach (var site in clears)
            if (RiftRules.TryParseSiteId(site, out var id, out int index) && Guid.TryParse(id, out var riftId) && counted.Contains(riftId))
                won.Add(index);
        return won;
    }

    /// <summary>Land whose Great Rifts count for the road and the trial.</summary>
    internal static bool IsRoadLand(WorldRegionData region) => region.Tier >= RiftRules.GreatLeastTier;

    /// <summary>Whether a win at this rift is a place won for the road and the trial (<see cref="GreatPlacesWonAsync"/>).</summary>
    public static async Task<bool> CountsAsync(ApplicationDbContext context, Rift rift) =>
        rift.Kind == RiftKind.Great && (await RegionsAsync(context, rift.GameInstanceId)).Any(r => r.RegionId == rift.RegionId && IsRoadLand(r));

    /// <summary>Opens this player's chest from a rift, as soon as they have it: rolled now, at their roster's level, as a quest chest is.</summary>
    public async Task<(RiftChestError Error, RiftChestResponse? Chest)> OpenChestAsync(Guid gameInstanceId, string userId, Guid riftId)
    {
        var rift = await _context.Rifts.AsNoTracking().FirstOrDefaultAsync(r => r.Id == riftId && r.GameInstanceId == gameInstanceId);
        if (rift == null) return (RiftChestError.NoSuchRift, null);

        RiftContribution? mine = null;
        var opened = await Concurrency.RetryAsync(_context, async () =>
        {
            await Concurrency.RefreshAsync<RiftContribution>(_context, c => c.RiftId == riftId && c.UserId == userId);
            mine = await _context.RiftContributions.FirstOrDefaultAsync(c => c.RiftId == riftId && c.UserId == userId);
            if (mine?.ChestRarity == null) return RiftChestError.NoChest;
            if (mine.ChestOpenedAt != null) return RiftChestError.AlreadyOpened;
            mine.ChestOpenedAt = Clock();
            await _context.SaveChangesAsync();
            return RiftChestError.None;
        });
        if (opened != RiftChestError.None) return (opened, null);

        var rarity = mine!.ChestRarity!.Value;
        int level = await RealmGoalService.RosterLevelAsync(_context, _logger, gameInstanceId, userId);
        var pieces = QuestRules.RollChest(_content.DroppableItems.ToList(), Dice, level, rarity);
        if (pieces.Count == 0) return (RiftChestError.NothingToRoll, null);

        await _items.GrantAsync(gameInstanceId, userId, pieces, $"rift {riftId}");
        if (_letters != null) await _letters.AttachPiecesAsync(gameInstanceId, userId, $"rift:{riftId}:sealed", pieces.Select(p => p.Id));
        _sessionLog.Log("RIFT-CHEST", $"realm={gameInstanceId} rift={riftId} user={userId} rarity={rarity} items={pieces.Count}");
        return (RiftChestError.None, new RiftChestResponse(rarity, pieces));
    }

    // -----------------------------------------------------------------
    // Reading
    // -----------------------------------------------------------------

    /// <summary>The realm's live rifts and those ended in the last day, with this player's part in each.</summary>
    public async Task<RiftsResponse> ViewAsync(Guid gameInstanceId, string userId)
    {
        await AdvanceAsync(gameInstanceId);

        var now = Clock();
        var season = await _context.GameInstances.AsNoTracking()
            .Where(g => g.Id == gameInstanceId).Select(g => g.SeasonNumber).FirstOrDefaultAsync();
        var rifts = await _context.Rifts.AsNoTracking()
            .Where(r => r.GameInstanceId == gameInstanceId && r.SeasonNumber == season)
            .ToListAsync();

        var recentSince = now - RecentFor;
        var live = rifts.Where(r => RiftRules.IsLive(r.Stage)).OrderBy(r => r.OpensAt).ToList();
        var recent = rifts.Where(r => !RiftRules.IsLive(r.Stage) && EndedAt(r) >= recentSince)
            .OrderByDescending(EndedAt).ToList();

        var ids = live.Concat(recent).Select(r => r.Id).ToList();
        var shares = await _context.RiftContributions.AsNoTracking()
            .Where(c => c.UserId == userId && ids.Contains(c.RiftId)).ToListAsync();
        var contracts = await _context.RiftContracts.AsNoTracking()
            .Where(c => ids.Contains(c.RiftId) && (c.Status == RiftContractStatus.Posted || c.Status == RiftContractStatus.Taken))
            .ToListAsync();

        // Who sealed each scar: the latest, where two were sealed in one region.
        var scars = rifts.Where(r => r.Kind == RiftKind.Great && r.SealedAt != null)
            .GroupBy(r => r.RegionId).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.SealedAt).First().SealedByUserId);

        var people = live.Concat(recent).SelectMany(r => new[] { r.TargetUserId, r.SealedByUserId })
            .Concat(scars.Values)
            .Concat(contracts.SelectMany(c => new[] { c.OwnerUserId, c.HolderUserId }))
            .Where(id => id != null).Distinct().ToList();
        var names = await _context.Users.AsNoTracking()
            .Where(u => people.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName ?? u.UserName ?? "A herald");
        string? NameOf(string? id) => id == null ? null : names.TryGetValue(id, out var n) ? n : "A herald";

        // Only one Great Rift is live at a time; an ended one's places are nobody's to enter.
        var great = live.FirstOrDefault(r => r.Kind == RiftKind.Great);
        int places = great == null ? 0 : RiftRules.PlacesOpen(RiftKind.Great,
            await GreatPlacesWonAsync(_context, gameInstanceId, season, userId, await RegionsAsync(gameInstanceId), great.Id));

        RiftView View(Rift r)
        {
            var me = shares.FirstOrDefault(s => s.RiftId == r.Id);
            return new RiftView(r.Id, r.Kind, r.Stage, r.RegionId, r.TargetUserId, NameOf(r.TargetUserId),
                Utc(r.OmenAt), Utc(r.OpensAt), Utc(r.ClosesAt), Utc(r.InvadedAt),
                Utc(r.SealedAt), NameOf(r.SealedByUserId), me?.ChestRarity, me?.ChestOpenedAt != null,
                r.Id == great?.Id ? places : RiftRules.SiteCount(r.Kind), ContractOf(r), r.Eruption);
        }

        RiftContractView? ContractOf(Rift r)
        {
            var c = contracts.Where(x => x.RiftId == r.Id).OrderByDescending(x => x.PostedAt).FirstOrDefault();
            if (c == null) return null;
            return new RiftContractView(c.Kind, c.Status, c.Price, NameOf(c.OwnerUserId)!, NameOf(c.HolderUserId),
                Utc(c.PostedAt), Utc(c.HeldUntil), c.OwnerUserId == userId, c.HolderUserId == userId);
        }

        return new RiftsResponse(live.Select(View).ToList(), recent.Select(View).ToList(), scars.Keys.ToList(),
            scars.Where(s => s.Value != null).ToDictionary(s => s.Key, s => NameOf(s.Value)!));
    }

    /// <summary>When a rift left the map: a Great Rift at the end of its time, sealed or not; a Lesser Rift when it was sealed.</summary>
    private static DateTime EndedAt(Rift rift) => rift.Kind == RiftKind.Great ? rift.ClosesAt : rift.SealedAt ?? rift.ClosesAt;

    private Task<List<WorldRegionData>> RegionsAsync(Guid gameInstanceId) => RegionsAsync(_context, gameInstanceId);

    internal static async Task<List<WorldRegionData>> RegionsAsync(ApplicationDbContext context, Guid gameInstanceId)
    {
        var world = await context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        return world == null ? new List<WorldRegionData>() : WorldRegionBlob.ReadAllRegions(JsonNode.Parse(world.GameData)).ToList();
    }

    /// <summary>The Wardens of a Great Rift fought before 2.25.0: the top three by the Breach they wore away.</summary>
    private const int OldWardenPlaces = 3;

    /// <summary>
    /// How many Great Rifts each player was a Warden of this season (row 6): the one who sealed it, while they are still in the
    /// realm (leaving deletes their part in it). A rift with Breach worn before 2.25.0 keeps its top three too.
    /// </summary>
    public static async Task<Dictionary<string, int>> WardensAsync(ApplicationDbContext context, Guid gameInstanceId, int season)
    {
        var sealedBy = await context.Rifts.AsNoTracking()
            .Where(r => r.GameInstanceId == gameInstanceId && r.SeasonNumber == season &&
                        r.Kind == RiftKind.Great && r.SealedAt != null)
            .ToDictionaryAsync(r => r.Id, r => r.SealedByUserId);
        var ids = sealedBy.Keys.ToList();
        var shares = await context.RiftContributions.AsNoTracking()
            .Where(c => ids.Contains(c.RiftId))
            .Select(c => new { c.RiftId, c.UserId, c.Breach }).ToListAsync();

        return shares.GroupBy(s => s.RiftId)
            .SelectMany(rift => rift.Where(s => s.UserId == sealedBy[rift.Key])
                .Concat(rift.Where(s => s.Breach > 0).OrderByDescending(s => s.Breach).Take(OldWardenPlaces))
                .Select(s => s.UserId).Distinct())
            .GroupBy(user => user).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
    }

    private static DateTime Utc(DateTime at) => DateTime.SpecifyKind(at, DateTimeKind.Utc);
    private static DateTime? Utc(DateTime? at) => at == null ? null : Utc(at.Value);

    private Task BroadcastAsync(Rift rift) => _context.TellAsync(() => BroadcastNowAsync(rift));

    private async Task BroadcastNowAsync(Rift rift)
    {
        try
        {
            await _hub.Clients.Group(rift.GameInstanceId.ToString())
                .SendAsync("RiftUpdated", new RiftUpdatedNotification(rift.Id, rift.Kind, rift.Stage, rift.RegionId));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not broadcast rift {Rift}.", rift.Id);
        }
    }

    /// <summary>A new season's map has new regions: last season's rifts go with the old one.</summary>
    public static async Task ResetRealmAsync(ApplicationDbContext context, Guid gameInstanceId)
    {
        var rifts = context.Rifts.Where(r => r.GameInstanceId == gameInstanceId);
        context.RiftContributions.RemoveRange(context.RiftContributions.Where(c => rifts.Any(r => r.Id == c.RiftId)));
        context.Rifts.RemoveRange(rifts);
        await Task.CompletedTask;
    }

    // -----------------------------------------------------------------
    // Debug (Development only; Combat Debug → Rifts)
    // -----------------------------------------------------------------

    /// <summary>
    /// Opens a rift now, with no omen: a Lesser Rift in one of this player's regions (or the one named),
    /// or a Great Rift where the rules would put it (or the one named). Null with a reason if it cannot.
    /// </summary>
    public async Task<(Rift? Rift, string? Error)> DebugOpenAsync(Guid gameInstanceId, string userId, RiftKind kind, string? regionId)
    {
        var now = Clock();
        var instance = await _context.GameInstances.AsNoTracking().FirstOrDefaultAsync(g => g.Id == gameInstanceId);
        var world = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        if (instance == null || world == null) return (null, "This realm has no world yet.");
        var regions = WorldRegionBlob.ReadAllRegions(JsonNode.Parse(world.GameData));

        var mine = await _context.Rifts.AsNoTracking()
            .Where(r => r.GameInstanceId == gameInstanceId && r.SeasonNumber == instance.SeasonNumber && r.Kind == kind)
            .ToListAsync();
        if (kind == RiftKind.Great && mine.Any(r => RiftRules.IsLive(r.Stage)))
            return (null, "A Great Rift is already live. Run it out first.");

        WorldRegionData? region = regionId != null ? regions.FirstOrDefault(r => r.RegionId == regionId) : null;
        if (region == null)
        {
            region = kind == RiftKind.Great
                ? RiftRules.PickGreat(regions, gameInstanceId.ToString(), mine.Count + 1)
                : regions.Where(r => r.IsOwnedByPlayer(userId)).OrderBy(r => r.IsCapital).FirstOrDefault();
        }
        if (region == null) return (null, kind == RiftKind.Lesser ? "You hold no region." : "No region qualifies.");

        var rift = new Rift
        {
            GameInstanceId = gameInstanceId,
            SeasonNumber = instance.SeasonNumber,
            Kind = kind,
            EventNumber = (mine.Count == 0 ? 0 : mine.Max(r => r.EventNumber)) + 1,
            RegionId = region.RegionId,
            TargetUserId = kind == RiftKind.Lesser ? region.OwnerUserId : null,
            Stage = RiftStage.Open,
            OmenAt = now,
            OpensAt = now,
            ClosesAt = now + RiftRules.OpenForOf(kind),
            BreachMax = 1,
            Breach = 1,
        };
        if (!await TryAddAsync(rift)) return (null, "Another rift was announced at the same moment; try again.");

        await AnnounceOmenAsync(rift, regions);
        await AnnounceStageAsync(rift, RiftStage.Omen);
        return (rift, null);
    }

    /// <summary>The newest live rift of a kind (a Lesser Rift of this player's first, if they have one).</summary>
    public async Task<Rift?> DebugNewestAsync(Guid gameInstanceId, string userId, RiftKind kind)
    {
        var live = await _context.Rifts
            .Where(r => r.GameInstanceId == gameInstanceId && r.Kind == kind &&
                        (r.Stage == RiftStage.Omen || r.Stage == RiftStage.Open || r.Stage == RiftStage.Invaded))
            .OrderByDescending(r => r.OmenAt)
            .ToListAsync();
        return live.FirstOrDefault(r => r.TargetUserId == userId) ?? live.FirstOrDefault();
    }

    /// <summary>Runs the rift's clock out now: a Great Rift erupts, or closes if it was sealed; a Lesser Rift's region is invaded.</summary>
    public async Task DebugTimeOutAsync(Rift rift)
    {
        var now = Clock();
        if (rift.Stage == RiftStage.Omen) rift.OpensAt = now;
        rift.ClosesAt = now;
        await _context.SaveChangesAsync();
        await MoveOnAsync(rift.GameInstanceId, rift.Id, now);
    }

    /// <summary>
    /// Makes the first <paramref name="count"/> places of a live Great Rift this player's only Great wins this season, long
    /// enough ago that none is resting.
    /// </summary>
    public async Task DebugSetPlacesWonAsync(Rift rift, string userId, int count)
    {
        var great = (await _context.Rifts.AsNoTracking()
                .Where(r => r.GameInstanceId == rift.GameInstanceId && r.Kind == RiftKind.Great).Select(r => r.Id).ToListAsync())
            .SelectMany(id => Enumerable.Range(0, RiftRules.SiteCount(RiftKind.Great)).Select(i => RiftRules.SiteId(id.ToString(), i))).ToList();
        _context.PlayerSiteClears.RemoveRange(_context.PlayerSiteClears.Where(c =>
            c.GameInstanceId == rift.GameInstanceId && c.UserId == userId && great.Contains(c.SiteId)));
        await _context.SaveChangesAsync();
        for (int i = 0; i < Math.Min(count, RiftRules.SiteCount(RiftKind.Great)); i++)
            _context.PlayerSiteClears.Add(new PlayerSiteClear
            {
                GameInstanceId = rift.GameInstanceId, UserId = userId, SiteId = RiftRules.SiteId(rift.Id.ToString(), i),
                LastClearedAt = DateTime.UtcNow - RiftRules.SiteLockout,
            });
        await _context.SaveChangesAsync();
    }
}
