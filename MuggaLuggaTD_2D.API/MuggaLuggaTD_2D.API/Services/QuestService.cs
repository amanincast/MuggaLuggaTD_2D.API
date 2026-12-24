using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services;

public enum QuestError
{
    None,
    WorldNotFound,
    OfferNotFound,
    TooManyActive,
    QuestNotFound,
    NotDone,
    NotEnoughToBring,
    NoEscort,
    NotThere,
    MayNotAbandon
}

public record QuestOutcome(QuestError Error, string? Message = null)
{
    public bool Succeeded => Error == QuestError.None;
}

/// <summary>
/// Quests (<c>docs/design/quests.md</c>): the board, taking a quest, counting deeds toward it and handing it
/// in for its chest. The board is worked out by <see cref="QuestRules.Board"/>; only what the player has taken
/// and seen is stored (<see cref="QuestBoardState"/>, <see cref="PlayerQuest"/>).
///
/// <para>Deeds are recorded by the service that did the thing (<see cref="WorldPveService"/>,
/// <see cref="PartyService"/>, <see cref="AutoFightService"/>), after it has paid. <b>Recording never fails
/// the action it records</b>, as with First Steps.</para>
/// </summary>
public class QuestService
{
    private static readonly Random Dice = new();

    private readonly ApplicationDbContext _context;
    private readonly IGameContentProvider _content;
    private readonly ItemLedgerService _items;
    private readonly GoldService _gold;
    private readonly MaterialWalletService _wallet;
    private readonly ISessionLog _sessionLog;
    private readonly HiringService? _hiring;
    private readonly LetterService? _letters;

    /// <summary>The clock, for tests.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    private readonly RealmGoalService? _goals;
    private readonly OtherWorldService? _worlds;
    private readonly EnvoyService? _envoy;

    public QuestService(ApplicationDbContext context, IGameContentProvider content, ItemLedgerService items,
        GoldService gold, MaterialWalletService wallet, ISessionLog sessionLog, HiringService? hiring = null,
        LetterService? letters = null, RealmGoalService? goals = null, OtherWorldService? worlds = null, EnvoyService? envoy = null)
    {
        _goals = goals;
        _worlds = worlds;
        _envoy = envoy;
        _letters = letters;
        _context = context;
        _content = content;
        _items = items;
        _gold = gold;
        _wallet = wallet;
        _sessionLog = sessionLog;
        _hiring = hiring;
    }

    public async Task<(QuestOutcome Outcome, QuestBoardResponse? Board)> BoardAsync(Guid gameInstanceId, string userId)
    {
        var regions = await RegionsAsync(gameInstanceId);
        if (regions == null) return (new QuestOutcome(QuestError.WorldNotFound, "This realm has no world yet."), null);

        // A caravan that arrived while nobody looked is delivered now, so its quest reads as done.
        await PartyService.SettleCaravansAsync(_context, gameInstanceId, userId, _sessionLog, _letters);
        // The Deep Envoy writes once she is due (earth-kingdom #2); her quest is then in the log. Never fails the read.
        if (_envoy != null) await _envoy.CheckAsync(gameInstanceId, userId);
        var state = await StateAsync(gameInstanceId, userId);
        await _context.SaveChangesAsync();
        return (new QuestOutcome(QuestError.None), await ResponseAsync(gameInstanceId, userId, state, regions));
    }

    /// <summary>Takes an offer from the board. It must be standing now, and there must be room in the quest log.</summary>
    public async Task<(QuestOutcome Outcome, QuestBoardResponse? Board)> AcceptAsync(Guid gameInstanceId, string userId, string offerId)
    {
        var regions = await RegionsAsync(gameInstanceId);
        if (regions == null) return (new QuestOutcome(QuestError.WorldNotFound, "This realm has no world yet."), null);

        var state = await StateAsync(gameInstanceId, userId);
        var offer = OffersOf(gameInstanceId, userId, state, regions).FirstOrDefault(o => o.Id == offerId);
        if (offer == null)
            return (new QuestOutcome(QuestError.OfferNotFound, "That quest is no longer offered."), null);

        int active = await CountActiveAsync(gameInstanceId, userId);
        if (active >= QuestRules.MaxActive)
            return (new QuestOutcome(QuestError.TooManyActive,
                $"You already have {QuestRules.MaxActive} quests. Finish or abandon one first."), null);

        var now = Clock();
        _context.PlayerQuests.Add(new PlayerQuest
        {
            GameInstanceId = gameInstanceId, UserId = userId, OfferId = offer.Id, Offer = offer, AcceptedAt = now
        });
        state.Taken = Join(state.TakenIds.Append(offer.Id));
        state.Seen = Join(state.SeenIds.Append(offer.GiverId));
        state.UpdatedAt = now;
        await _context.SaveChangesAsync();

        _sessionLog.Log("QUEST-ACCEPT", $"user={userId} realm={gameInstanceId} offer={offer.Id} kind={offer.Kind} target={offer.Target} count={offer.Count}");
        return (new QuestOutcome(QuestError.None), await ResponseAsync(gameInstanceId, userId, state, regions));
    }

    /// <summary>Gives a quest up. It does not come back to the board: the offer stays taken for its hour.</summary>
    public async Task<(QuestOutcome Outcome, QuestBoardResponse? Board)> AbandonAsync(Guid gameInstanceId, string userId, Guid questId)
    {
        var quest = await _context.PlayerQuests.FirstOrDefaultAsync(q =>
            q.Id == questId && q.GameInstanceId == gameInstanceId && q.UserId == userId && q.HandedInAt == null);
        if (quest == null) return (new QuestOutcome(QuestError.QuestNotFound, "No such quest."), null);
        if (quest.Offer.Kind == QuestKind.Seek)
            return (new QuestOutcome(QuestError.MayNotAbandon, "The Envoy's quest stays in your log until you find her."), null);

        _context.PlayerQuests.Remove(quest);
        await _context.SaveChangesAsync();
        // Its caravan, if a company has it on the road, is let go: the company walks on alone.
        if (quest.Offer.Kind == QuestKind.Escort) await PartyService.DropCaravanAsync(_context, gameInstanceId, userId, quest.Id);
        _sessionLog.Log("QUEST-ABANDON", $"user={userId} realm={gameInstanceId} offer={quest.OfferId}");
        return await BoardAsync(gameInstanceId, userId);
    }

    /// <summary>
    /// Hands a quest in: a finished one, or a Gather quest whose goods the wallet holds (they are spent).
    /// Pays the chest, the gold and the materials. Once every offer on the board has been handed in, a fresh
    /// set is rolled at once.
    /// </summary>
    public async Task<(QuestOutcome Outcome, QuestHandInResponse? Response)> HandInAsync(Guid gameInstanceId, string userId, Guid questId)
    {
        try
        {
            // It may be the deed that reaches the realm's goal, which pays everyone: it waits its turn before it holds a thing.
            return await RealmLock.QueueAsync(_context, gameInstanceId, async () =>
            {
                await AutoFightService.HoldCompaniesAsync(_context, gameInstanceId, userId);
                return await HandInCoreAsync(gameInstanceId, userId, questId);
            }, ofThisSeason: true);
        }
        catch (DbUpdateConcurrencyException race) when (race.Entries.Any(e => e.Entity is PlayerQuest))
        {
            // Another request handed it in first (HandedInAt is a concurrency token): that one paid, this one pays nothing.
            _context.ChangeTracker.Clear();
            return (new QuestOutcome(QuestError.QuestNotFound, "That quest has already been handed in."), null);
        }
    }

    private async Task<(QuestOutcome Outcome, QuestHandInResponse? Response)> HandInCoreAsync(Guid gameInstanceId, string userId, Guid questId)
    {
        await PartyService.SettleCaravansAsync(_context, gameInstanceId, userId, _sessionLog, _letters);
        var quest = await _context.PlayerQuests.FirstOrDefaultAsync(q =>
            q.Id == questId && q.GameInstanceId == gameInstanceId && q.UserId == userId && q.HandedInAt == null);
        if (quest == null) return (new QuestOutcome(QuestError.QuestNotFound, "No such quest."), null);

        var offer = quest.Offer;
        var now = Clock();
        if (offer.Kind == QuestKind.Gather)
        {
            // Goods are gathered lazily: bring in what the workers have made since the last read first.
            if (_hiring != null) await _hiring.SettlePlayerAsync(gameInstanceId, userId);
            var spent = await _wallet.SpendAsync(gameInstanceId, userId,
                new[] { new MaterialGrant { MaterialName = offer.Target, Quantity = offer.Count } }, $"quest {quest.Id}");
            if (!spent.Succeeded) return (new QuestOutcome(QuestError.NotEnoughToBring, spent.Message), null);
            quest.Progress = offer.Count;
        }
        else if (offer.Kind == QuestKind.Escort)
        {
            // Done when its caravan arrived (PartyService.DeliverCaravansAsync), with the wagons that got through.
            if (quest.DoneAt == null || quest.Progress <= 0)
                return (new QuestOutcome(QuestError.NoEscort, "The caravan has not arrived yet."), null);
        }
        else if (offer.Kind == QuestKind.Seek)
        {
            // Talked to where she stands: a company of the player's at rest in her region, on its board (earth-kingdom #2).
            bool there = await _context.PlayerParties.AnyAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId
                && p.RegionId == offer.RegionId && p.State == CompanyState.Idle && p.WorldId == null);
            string? why = EnvoyRules.WhyNotHandIn(null, there);
            if (why != null) return (new QuestOutcome(QuestError.NotThere, why), null);
            quest.Progress = offer.Count;
        }
        else if (!QuestRules.IsDone(offer, quest.Progress))
        {
            return (new QuestOutcome(QuestError.NotDone, "That quest is not done yet."), null);
        }

        // Marked handed in before the chest is granted, so a second request cannot open it again meanwhile.
        quest.DoneAt ??= now;
        quest.HandedInAt = now;
        await _context.SaveChangesAsync();

        string source = $"quest {quest.Id}";
        // An escort pays its gold and goods by the share of the cargo that got through, the gold more for a perfect
        // defence (CaravanRules); the chest comes whole.
        bool escort = offer.Kind == QuestKind.Escort;
        long gold = escort ? CaravanRules.DeliveredGold(offer.Gold, quest.Progress, quest.Perfect) : offer.Gold;
        var materials = escort ? CaravanRules.DeliveredMaterials(offer.Materials, quest.Progress) : offer.Materials;
        var pieces = QuestRules.RollChest(_content.DroppableItems.ToList(), Dice, offer.Level, offer.ChestTier);
        await _items.GrantAsync(gameInstanceId, userId, pieces, source);
        await _wallet.GrantAsync(gameInstanceId, userId, materials, source);
        long balance = await _gold.GrantAsync(gameInstanceId, userId, gold, source);
        // The Envoy's hand-in opens her world until the season ends (long-road §8).
        if (offer.Kind == QuestKind.Seek && _worlds != null && OtherWorldRules.TryParseKey(offer.Target, out var world)
            && OtherWorldRules.Info(world).KeepsUnlock)
            await _worlds.UnlockAsync(gameInstanceId, userId, world, $"envoy {quest.Id}");

        _sessionLog.Log("QUEST-HANDIN",
            $"user={userId} realm={gameInstanceId} offer={offer.Id} chest={offer.ChestTier} pieces={string.Join(",", pieces.Select(p => p.Rarity))} gold={gold}" +
            (escort ? $" escort wagons={quest.Progress} perfect={quest.Perfect}" : ""));

        var regions = await RegionsAsync(gameInstanceId) ?? new List<WorldRegionData>();
        var state = await StateAsync(gameInstanceId, userId);
        await FreshSetIfAllDoneAsync(gameInstanceId, userId, state, regions);
        await _context.SaveChangesAsync();

        return (new QuestOutcome(QuestError.None), new QuestHandInResponse(
            pieces, gold, balance, materials, await ResponseAsync(gameInstanceId, userId, state, regions)));
    }

    /// <summary>Marks givers as looked at, which takes their gold "?" off the map.</summary>
    public async Task<(QuestOutcome Outcome, QuestBoardResponse? Board)> SeenAsync(Guid gameInstanceId, string userId, IEnumerable<string> giverIds)
    {
        var regions = await RegionsAsync(gameInstanceId);
        if (regions == null) return (new QuestOutcome(QuestError.WorldNotFound, "This realm has no world yet."), null);

        var state = await StateAsync(gameInstanceId, userId);
        state.Seen = Join(state.SeenIds.Concat((giverIds ?? Enumerable.Empty<string>()).Where(g => !string.IsNullOrWhiteSpace(g)).Take(50)));
        state.UpdatedAt = Clock();
        await _context.SaveChangesAsync();
        return (new QuestOutcome(QuestError.None), await ResponseAsync(gameInstanceId, userId, state, regions));
    }

    /// <summary>Counts a deed toward every quest it serves. Idempotent per deed, and never throws.</summary>
    /// <param name="guest">A fight together, led by another: the realm's goal counts a party's kills once, by its leader's claim
    /// (Mike, 2026-12-23); a guest's own share of the day still grows, or helping would cost them its chest.</param>
    public async Task RecordAsync(Guid gameInstanceId, string userId, QuestDeed deed, bool guest = false)
    {
        if (string.IsNullOrEmpty(userId) || deed == null) return;

        // The Slayers board counts the same kills, already clamped to the fight (Leaderboards L1). It never throws.
        await LeaderboardService.TallyKillsAsync(_context, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
            gameInstanceId, userId, deed.Kills, Clock());

        // The realm's goal of the day counts the same deeds (Active Content B). It throws only to have the whole claim run again.
        if (_goals != null) await _goals.RecordAsync(gameInstanceId, userId, deed, guest);
        try
        {
            var quests = await _context.PlayerQuests
                .Where(q => q.GameInstanceId == gameInstanceId && q.UserId == userId && q.HandedInAt == null && q.DoneAt == null)
                .ToListAsync();
            if (quests.Count == 0) return;

            var now = Clock();
            bool changed = false;
            var ready = new List<PlayerQuest>();
            foreach (var quest in quests)
            {
                var offer = quest.Offer;
                int after = QuestRules.Advance(offer, quest.Progress, deed);
                if (after == quest.Progress) continue;
                quest.Progress = after;
                if (QuestRules.IsDone(offer, after))
                {
                    quest.DoneAt = now;
                    ready.Add(quest);
                }
                changed = true;
                _sessionLog.Log("QUEST-PROGRESS", $"user={userId} realm={gameInstanceId} offer={offer.Id} {after}/{offer.Count}");
            }
            if (changed) await _context.SaveChangesAsync();

            // Ready to hand in (the inbox). A Gather quest is done only at the hand-in, so it never gets here.
            if (_letters != null)
            {
                foreach (var quest in ready)
                {
                    var offer = quest.Offer;
                    await _letters.SendAsync(gameInstanceId, userId, LetterKind.QuestReady, now, $"quest:{quest.Id}:ready",
                        offer.RegionId, quest.Id.ToString(), detail: $"{offer.Kind}|{offer.Target}|{offer.Count}");
                }
            }
        }
        catch (Exception ex) when (!Concurrency.UndoesTheWhole(_context, ex))
        {
            // A deed that can't be recorded is a deed done again; the action itself stands.
            foreach (var entry in _context.ChangeTracker.Entries<PlayerQuest>().ToList())
                entry.State = EntityState.Detached;
            _sessionLog.Log("QUEST-PROGRESS", $"user={userId} realm={gameInstanceId} not recorded: {ex.Message}");
        }
    }

    /// <summary>
    /// The kills a claim reports, held to the fight's peoples and plan (<see cref="QuestRules.ClampKills"/>): the biome's,
    /// or in a faction's land its own (<paramref name="faction"/>, Factions 2 §3.3).
    /// </summary>
    public IReadOnlyDictionary<string, int> ClampKills(IDictionary<string, int>? reported, BiomeType biome, int tier, LocationType? site,
        FactionId faction = FactionId.None)
    {
        if (reported == null || reported.Count == 0) return new Dictionary<string, int>();
        var peoples = QuestRules.PeoplesOf(biome, _content.EnemyPeoples, faction);
        return QuestRules.ClampKills(reported, peoples, RunRewardCalculator.PlannedEnemies(Math.Max(1, tier), _content.RunTuning, site));
    }

    /// <summary>The same for a fight with one foe: one kill at most, with no slack.</summary>
    public IReadOnlyDictionary<string, int> ClampKillsOfOne(IDictionary<string, int>? reported, BiomeType biome) =>
        QuestRules.ClampKills(reported ?? new Dictionary<string, int>(), QuestRules.PeoplesOf(biome, _content.EnemyPeoples, FactionId.None), 1)
            .Take(1).ToDictionary(k => k.Key, _ => 1);

    /// <summary>A fight auto mode fought: its kills estimated from the plan at auto mode's share.</summary>
    public IReadOnlyDictionary<string, int> EstimatedKills(BiomeType biome, int tier, LocationType? site, double share,
        FactionId faction = FactionId.None) =>
        QuestRules.EstimatedKills(QuestRules.PeoplesOf(biome, _content.EnemyPeoples, faction),
            RunRewardCalculator.PlannedEnemies(Math.Max(1, tier), _content.RunTuning, site), share);

    /// <summary>Debug, Development only: a fresh set now, as if every quest on the board had been handed in.</summary>
    public async Task DebugFreshSetAsync(Guid gameInstanceId, string userId)
    {
        var state = await StateAsync(gameInstanceId, userId);
        NextSet(state);
        await _context.SaveChangesAsync();
    }

    /// <summary>
    /// Debug, Development only: an Escort quest in the log, from the village nearest the player's first company (or
    /// any village they can see) to one nearby. Null when there is no room or no such pair of villages.
    /// </summary>
    public async Task<string?> DebugEscortAsync(Guid gameInstanceId, string userId)
    {
        var regions = await RegionsAsync(gameInstanceId);
        if (regions == null) return null;
        if (await CountActiveAsync(gameInstanceId, userId) >= QuestRules.MaxActive) return null;

        var party = await _context.PlayerParties.AsNoTracking()
            .Where(p => p.GameInstanceId == gameInstanceId && p.UserId == userId).OrderBy(p => p.SortOrder).FirstOrDefaultAsync();
        var lit = RegionSight.Lit(regions, userId);
        var order = regions.Where(r => lit.Contains(r.RegionId))
            .OrderBy(r => r.RegionId == party?.RegionId ? 0 : 1).ThenBy(r => r.RegionId, StringComparer.Ordinal);
        long hour = QuestRules.HourOf(Clock());
        foreach (var region in order)
        {
            var offer = QuestRules.EscortOffer($"{hour}.debug.{Guid.NewGuid():N}", region, regions, userId, _content.RunTuning);
            if (offer == null) continue;
            _context.PlayerQuests.Add(new PlayerQuest
            {
                GameInstanceId = gameInstanceId, UserId = userId, OfferId = offer.Id, Offer = offer, AcceptedAt = Clock()
            });
            await _context.SaveChangesAsync();
            _sessionLog.Log("QUEST-ACCEPT", $"user={userId} realm={gameInstanceId} offer={offer.Id} kind=Escort (debug) from={offer.GiverId} to={offer.DestinationSiteId}");
            return $"{offer.Count} {offer.Target} from {offer.GiverId} to {offer.DestinationSiteId}";
        }
        return null;
    }

    /// <summary>Debug, Development only: every quest taken is done (a Gather quest still needs its goods).</summary>
    public async Task<int> DebugFinishAsync(Guid gameInstanceId, string userId)
    {
        var quests = await _context.PlayerQuests
            .Where(q => q.GameInstanceId == gameInstanceId && q.UserId == userId && q.HandedInAt == null && q.DoneAt == null)
            .ToListAsync();
        int finished = 0;
        foreach (var quest in quests)
        {
            var offer = quest.Offer;
            if (offer.Kind == QuestKind.Gather || offer.Kind == QuestKind.Seek) continue;
            // An escort is done as if its caravan arrived whole.
            quest.Progress = offer.Kind == QuestKind.Escort ? CaravanRules.Wagons : offer.Count;
            quest.DoneAt = Clock();
            finished++;
        }
        await _context.SaveChangesAsync();
        return finished;
    }

    /// <summary>A season reset starts the world over, so the boards and the quests go with it.</summary>
    public static async Task ResetRealmAsync(ApplicationDbContext context, Guid realmId)
    {
        context.QuestBoardStates.RemoveRange(await context.QuestBoardStates.Where(b => b.GameInstanceId == realmId).ToListAsync());
        context.PlayerQuests.RemoveRange(await context.PlayerQuests.Where(q => q.GameInstanceId == realmId).ToListAsync());
    }

    // -----------------------------------------------------------------

    /// <summary>The player's board row, created on first ask and moved on to this hour (the lists start empty in a new hour).</summary>
    private async Task<QuestBoardState> StateAsync(Guid gameInstanceId, string userId)
    {
        var state = await _context.QuestBoardStates.FirstOrDefaultAsync(b => b.GameInstanceId == gameInstanceId && b.UserId == userId);
        long hour = QuestRules.HourOf(Clock());
        if (state == null)
        {
            state = new QuestBoardState { GameInstanceId = gameInstanceId, UserId = userId, Hour = hour };
            _context.QuestBoardStates.Add(state);
        }
        else if (state.Hour != hour)
        {
            state.Hour = hour;
            state.Taken = string.Empty;
            state.Seen = string.Empty;
            state.UpdatedAt = Clock();
        }
        return state;
    }

    /// <summary>
    /// The board for its hour, with that hour's fairs and storms (a Pilgrimage's givers, a fair's Gather gold). The
    /// board counts hours from the epoch (<see cref="QuestRules.HourOf"/>), the conditions by ticks, so the hour is
    /// turned into an instant first.
    /// </summary>
    private List<QuestOffer> BoardOf(Guid gameInstanceId, string userId, QuestBoardState state, List<WorldRegionData> regions)
    {
        string realm = gameInstanceId.ToString();
        var conditions = RegionConditionRules.For(realm, HarassmentRules.HourOf(DateTime.UnixEpoch.AddHours(state.Hour)), regions);
        return QuestRules.Board(realm, userId, state.Hour, state.Set, regions, _content.EnemyPeoples, _content.RunTuning, conditions);
    }

    /// <summary>The offers still standing: the board less what has been taken from it.</summary>
    private List<QuestOffer> OffersOf(Guid gameInstanceId, string userId, QuestBoardState state, List<WorldRegionData> regions)
    {
        var taken = state.TakenIds.ToHashSet(StringComparer.Ordinal);
        return BoardOf(gameInstanceId, userId, state, regions).Where(o => !taken.Contains(o.Id)).ToList();
    }

    /// <summary>Every offer on the board handed in: a fresh set at once, not at the hour (Mike).</summary>
    private async Task FreshSetIfAllDoneAsync(Guid gameInstanceId, string userId, QuestBoardState state, List<WorldRegionData> regions)
    {
        var board = BoardOf(gameInstanceId, userId, state, regions).Select(o => o.Id).ToList();
        if (board.Count == 0) return;
        var handedIn = await _context.PlayerQuests
            .Where(q => q.GameInstanceId == gameInstanceId && q.UserId == userId && q.HandedInAt != null && board.Contains(q.OfferId))
            .CountAsync();
        if (handedIn < board.Count) return;
        NextSet(state);
        _sessionLog.Log("QUEST-FRESH-SET", $"user={userId} realm={gameInstanceId} set={state.Set}");
    }

    private void NextSet(QuestBoardState state)
    {
        state.Set++;
        state.Taken = string.Empty;
        state.Seen = string.Empty;
        state.UpdatedAt = Clock();
    }

    /// <summary>How many handed-in quests the board carries for the book's DONE ribbon, newest first.</summary>
    public const int DoneShown = 12;

    private async Task<QuestBoardResponse> ResponseAsync(Guid gameInstanceId, string userId, QuestBoardState state, List<WorldRegionData> regions)
    {
        var active = await _context.PlayerQuests.AsNoTracking()
            .Where(q => q.GameInstanceId == gameInstanceId && q.UserId == userId && q.HandedInAt == null)
            .OrderBy(q => q.AcceptedAt)
            .ToListAsync();
        var done = await _context.PlayerQuests.AsNoTracking()
            .Where(q => q.GameInstanceId == gameInstanceId && q.UserId == userId && q.HandedInAt != null)
            .OrderByDescending(q => q.HandedInAt)
            .Take(DoneShown)
            .ToListAsync();

        return new QuestBoardResponse(
            state.Hour,
            QuestRules.TurnsOverAt(state.Hour),
            state.Set,
            OffersOf(gameInstanceId, userId, state, regions),
            active.Select(q => new QuestEntry(q.Id, q.Offer, q.Progress, q.DoneAt != null, DateTime.SpecifyKind(q.AcceptedAt, DateTimeKind.Utc))).ToList(),
            state.SeenIds.ToList(),
            QuestRules.MaxActive,
            done.Select(q => new QuestDoneEntry(q.Id, q.Offer, DateTime.SpecifyKind(q.HandedInAt!.Value, DateTimeKind.Utc))).ToList());
    }

    private async Task<List<WorldRegionData>?> RegionsAsync(Guid gameInstanceId)
    {
        var row = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        if (row == null) return null;
        return WorldRegionBlob.ReadAllRegions(JsonNode.Parse(row.GameData));
    }

    /// <summary>The quests that count against <see cref="QuestRules.MaxActive"/>: taken and not handed in, less the Envoy's (Seek).</summary>
    private Task<int> CountActiveAsync(Guid gameInstanceId, string userId) =>
        _context.PlayerQuests.CountAsync(q => q.GameInstanceId == gameInstanceId && q.UserId == userId && q.HandedInAt == null
            && !q.OfferId.StartsWith("envoy."));

    private static string Join(IEnumerable<string> ids) => string.Join(',', ids.Distinct(StringComparer.Ordinal));
}
