using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The Guided Path (spec "Guided Path - One clear next step", 2026-11-29), grown from First Steps (design 12c): the
/// steps a player takes on a world, in order, and the Rare chest at the end. See <see cref="FirstStepsProgress"/>,
/// <see cref="GuidedPathRules"/> and <see cref="FirstStepsRules"/>.
///
/// <para><b>A step is done when recorded or when the realm shows it</b> (<see cref="PathAsync"/>): reading the path
/// works out what the state already says (a reclaimed seat, a second region, a Bazaar trade) and writes it down, so a
/// player who was past a step before the path existed is never asked to do it (row 8), and a step stays done when the
/// state moves on.</para>
///
/// <para>Steps are recorded by the service that did the thing (<see cref="TavernService"/>,
/// <see cref="PartyService"/>, <see cref="WorldPveService"/>, <see cref="WorldGarrisonService"/>),
/// after it has saved. <b>Recording never fails the action it records</b>, like the war log: a hire
/// that went through is not undone because its tick could not be written.</para>
/// </summary>
public class FirstStepsService
{
    private static readonly Random Dice = new();

    private readonly ApplicationDbContext _context;
    private readonly IGameContentProvider _content;
    private readonly ItemLedgerService _items;
    private readonly ISessionLog _sessionLog;
    private readonly MaterialWalletService? _wallet;
    private readonly GoldService? _gold;

    /// <summary>Whether the Underworld opens at all: the road's last chapter is there only while it is open.</summary>
    private readonly UnderworldSettings _underworld;

    public FirstStepsService(ApplicationDbContext context, IGameContentProvider content, ItemLedgerService items,
        ISessionLog sessionLog, MaterialWalletService? wallet = null, GoldService? gold = null, UnderworldSettings? underworld = null)
    {
        _underworld = underworld ?? new UnderworldSettings();
        _wallet = wallet;
        _gold = gold;
        _context = context;
        _content = content;
        _items = items;
        _sessionLog = sessionLog;
    }

    public async Task<FirstStepsProgress?> ReadAsync(Guid gameInstanceId, string userId)
        => await _context.FirstStepsProgress.AsNoTracking()
            .FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);

    /// <summary>
    /// The path as it stands: the steps done (in order), the current one, chapter 3's region, the chest, and whether the
    /// player has raided or besieged before (so the path never hides what they already use: row 8). <paramref name="Road"/>: the
    /// long road after it (<see cref="RoadRules"/>), its steps done in order, the current one (null until the path is done, and at
    /// the road's end) and the regions that count for its first.
    /// </summary>
    public record PathState(List<string> Done, string? Current, string? TargetRegionId, bool ChestOpened, bool Veteran,
        bool GiftTaken, List<string> Road, string? RoadCurrent, int RoadLand, int ChaptersBefore, bool KeepsAll,
        MarchesCampDto? Marches, bool Bases, List<string>? Marks = null, List<string>? Seen = null, bool UnderworldOpen = false);

    /// <summary>What a read of the path finds: the row as it is, and what the realm shows beyond it.</summary>
    private sealed record Found(FirstStepsProgress? Row, string? Target, HashSet<string> Path, HashSet<string> Road, int RoadLand,
        int ChaptersBefore, int Walked, int Season, string? Camp, bool Bases, bool UnderworldOpen)
    {
        /// <summary>The road's current step, which means nothing before the path is done.</summary>
        public string? RoadCurrent => RoadRules.Current(Road, Bases, UnderworldOpen);

        public int Learned => RoadRules.Learned(Path, Road);

        public List<string> FreshPath => GuidedPathRules.Steps.Select(s => s.Key)
            .Where(k => Path.Contains(k) && Row?.DoneSteps.Contains(k) != true).ToList();
        public List<string> FreshRoad => RoadRules.StepsIn(Bases).Select(s => s.Key)
            .Where(k => Road.Contains(k) && Row?.RoadKeys.Contains(k) != true).ToList();

        /// <summary>The chapters to pay. Each in its turn, once every chapter before it is done too (<see cref="RoadRules.Closed"/>).</summary>
        public List<int> Due => GuidedPathRules.RewardedChapters.Where(c => Row?.DoneSteps.Contains(GuidedPathRules.RewardKey(c)) != true)
            .Concat(RoadRules.RewardedChapters.Where(c => Row?.RoadKeys.Contains(RoadRules.RewardKey(c)) != true))
            .Where(c => RoadRules.Closed(c, Path, Road)).ToList();

        public bool NamesAnotherTarget => Target != null && Row?.TargetRegionId != Target;

        /// <summary>The Warlord of the Marches is all that is left of his chapter, so he is camped on the player's land.</summary>
        public bool MarchesDue => GuidedPathRules.Current(Path) == null && RoadCurrent == RoadRules.Marches;
        public bool CampMoves => MarchesDue && Row?.MarchesRegionId != Camp;

        /// <summary>The tower is the player's current step, and the goods for it (<see cref="WallsGoods"/>) not yet given.</summary>
        public bool WallsGoodsDue => Bases && GuidedPathRules.Current(Path) == null && RoadCurrent == RoadRules.Walls
                                     && Row?.RoadKeys.Contains(WallsGoodsKey) != true;
    }

    /// <summary>
    /// The path: the steps recorded, those the realm's state shows (<see cref="GuidedPathRules.Derived"/>,
    /// <see cref="RoadRules.Derived"/>), and those a later step implies. What is new is written down, so it stays, and a
    /// chapter finished is paid. A write that fails never fails the read: it is all worked out again next time.
    /// </summary>
    /// <exception cref="SeasonTurnedException">The season ended while this waited to write.</exception>
    public async Task<PathState> PathAsync(Guid gameInstanceId, string userId)
    {
        var found = await FindAsync(gameInstanceId, userId);
        if (AnythingNew(found))
        {
            try
            {
                // Among the realm's changes, in one transaction, and of this season: the facts are read again inside, so a
                // step of last season's map can't be written into the next one, nor a chapter paid by two reads at once.
                await RealmLock.QueueAsync(_context, gameInstanceId, async () =>
                {
                    var now = await FindAsync(gameInstanceId, userId);
                    if (AnythingNew(now)) await WriteAsync(gameInstanceId, userId, now);
                    return true;
                }, ofThisSeason: true);
                found = await FindAsync(gameInstanceId, userId);
            }
            catch (Exception ex) when (ex is not SeasonTurnedException)
            {
                // Undone whole, and nothing of it may be saved by whatever this request does next.
                _context.ChangeTracker.Clear();
                _sessionLog.Log("PATH-STEP", $"user={userId} realm={gameInstanceId} not written: {ex.Message}");
            }
        }

        bool veteran = await _context.RegionRaids.AnyAsync(r => r.GameInstanceId == gameInstanceId && r.UserId == userId)
                       || await _context.Sieges.AnyAsync(s => s.GameInstanceId == gameInstanceId && s.AttackerUserId == userId);
        string? current = GuidedPathRules.Current(found.Path);
        return new PathState(
            GuidedPathRules.Steps.Select(s => s.Key).Where(found.Path.Contains).ToList(), current, found.Target,
            found.Row?.ChestOpenedAt != null, veteran, found.Row?.DoneSteps.Contains(GuidedPathRules.GiftKey) == true,
            RoadRules.StepsIn(found.Bases).Select(s => s.Key).Where(found.Road.Contains).ToList(),
            current != null ? null : found.RoadCurrent,
            found.RoadLand, found.ChaptersBefore, found.Row?.KeepsAll == true,
            // As it is written down, which is what a fight's begin goes by.
            found.MarchesDue && found.Row?.MarchesRegionId is { } camp && camp == found.Camp
                ? new MarchesCampDto(camp, found.Row.MarchesTries, MarchesRules.SeedKey(gameInstanceId.ToString(), found.Season, userId))
                : null,
            found.Bases,
            // The once-only gifts had (FirstStepsRules.IsMark), so BUILD shows which works still come free.
            (found.Row?.DoneSteps ?? Array.Empty<string>()).Where(FirstStepsRules.IsMark).ToList(),
            RoadRecord.SeenIn(found.Row), found.UnderworldOpen);
    }

    /// <summary>
    /// Whether a march to <paramref name="regionId"/> is chapter 3's march out. A march asks inside its own transaction, so this
    /// only reads: nothing is written down or paid here.
    /// </summary>
    public async Task<bool> IsMarchOutAsync(Guid gameInstanceId, string userId, string? regionId)
    {
        var found = await FindAsync(gameInstanceId, userId, road: false);
        return GuidedPathRules.IsMarchOut(GuidedPathRules.Current(found.Path), found.Target, regionId);
    }

    private bool AnythingNew(Found found) =>
        found.FreshPath.Count > 0 || found.FreshRoad.Count > 0 || found.NamesAnotherTarget || found.CampMoves || found.Learned > found.Walked
        || (_wallet != null && (found.Due.Count > 0 || found.WallsGoodsDue));

    private async Task<Found> FindAsync(Guid gameInstanceId, string userId, bool road = true)
    {
        var row = await ReadAsync(gameInstanceId, userId);
        int walked = await RoadRecord.WalkedAsync(_context, userId);
        // As the row will say once it is made (RoadRecord.RowAsync).
        int before = row?.ChaptersBefore ?? walked;
        var world = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        var regions = world == null ? new List<WorldRegionData>() : WorldRegionBlob.ReadAllRegions(JsonNode.Parse(world.GameData)).ToList();
        bool bases = WorldRuleSets.IsBases(regions.FirstOrDefault());

        var facts = await FactsAsync(gameInstanceId, userId, row, before, regions);
        var path = GuidedPathRules.Done(row?.DoneSteps, facts);
        // The road begins at the path's end. What was recorded of it before then is kept, and counts when its turn comes.
        RoadRules.Facts? shown = null;
        int season = 0;
        bool below = road && await UnderworldService.IsOpenAsync(_context, _underworld, gameInstanceId);
        if (road && GuidedPathRules.Current(path) == null && RoadRules.Current(row?.RoadKeys.ToList(), bases, below) != null)
        {
            season = await _context.GameInstances.Where(g => g.Id == gameInstanceId).Select(g => g.SeasonNumber).FirstOrDefaultAsync();
            shown = await RoadRecord.FactsAsync(_context, gameInstanceId, userId, season, row?.RoadKeys ?? Array.Empty<string>(), regions, below);
        }
        var done = RoadRules.Done(row?.RoadKeys, shown);
        return new Found(row, facts.Target?.RegionId, path, done, done.Contains(RoadRules.Land) ? RoadRules.LandNeeded : shown?.Land.Count ?? 0,
            before, walked, season, MarchesRules.PickRegion(regions, userId, row?.MarchesRegionId), bases, below);
    }

    /// <summary>
    /// Writes down what is new, then pays what is due. The steps and the rewards' keys are saved first and alone: a grant that
    /// ran again (<see cref="Concurrency.RetryAsync{T}"/>) would otherwise lose them and pay twice.
    /// </summary>
    private async Task WriteAsync(Guid gameInstanceId, string userId, Found found)
    {
        var due = _wallet == null ? new List<int>() : found.Due;
        var path = found.FreshPath.Concat(due.Where(GuidedPathRules.RewardedChapters.Contains).Select(GuidedPathRules.RewardKey)).ToList();
        bool wallsGoods = _wallet != null && found.WallsGoodsDue;
        var road = found.FreshRoad.Concat(due.Where(RoadRules.RewardedChapters.Contains).Select(RoadRules.RewardKey))
            .Concat(wallsGoods ? new[] { WallsGoodsKey } : Array.Empty<string>()).ToArray();

        var row = await RoadRecord.RowAsync(_context, gameInstanceId, userId);
        row.Done = string.Join(',', row.DoneSteps.Concat(path).Distinct());
        if (found.Target != null) row.TargetRegionId = found.Target;
        if (found.MarchesDue) row.MarchesRegionId = found.Camp;
        row.UpdatedAt = DateTime.UtcNow;
        await RoadRecord.NoteAsync(_context, gameInstanceId, userId, road);
        await _context.SaveChangesAsync();
        if (path.Count + road.Length > 0)
            _sessionLog.Log("PATH-STEP", $"user={userId} realm={gameInstanceId} seen={string.Join(",", path.Concat(road))}");

        foreach (int chapter in due)
        {
            var grants = ChapterReward(chapter, gameInstanceId, userId);
            await _wallet!.GrantAsync(gameInstanceId, userId, grants, $"guided path chapter {chapter}");
            _sessionLog.Log("PATH-REWARD", $"user={userId} realm={gameInstanceId} chapter={chapter} " +
                                           string.Join(" ", grants.Select(g => $"{g.MaterialName}x{g.Quantity}")));
        }
        if (wallsGoods)
        {
            await _wallet!.GrantAsync(gameInstanceId, userId, WallsGoods, "long road walls goods");
            _sessionLog.Log("PATH-REWARD", $"user={userId} realm={gameInstanceId} step={RoadRules.Walls} " +
                                           string.Join(" ", WallsGoods.Select(g => $"{g.MaterialName}x{g.Quantity}")));
        }
        if (found.Learned > found.Walked) await RoadRecord.RaiseAsync(_context, userId, found.Learned);
    }

    /// <summary>
    /// The key written once <see cref="WallsGoods"/> are given. A reward key (<see cref="RoadRules.IsRewardKey"/>), so it outlives
    /// leaving the realm and nobody is given them twice in a season.
    /// </summary>
    public const string WallsGoodsKey = "r-reward-walls";

    /// <summary>
    /// The goods for chapter V's tower, given once as the step comes up (Mike, 2026-12-19). The works founded just before have brought
    /// in little yet. An archer tower costs 40 Timber and 20 Stone; BUILD allows nothing else meanwhile (RoadRules.BuildLock, 2.68.0),
    /// so the rest is there when the step is done.
    /// </summary>
    public static List<MaterialGrant> WallsGoods => new()
    {
        new MaterialGrant { MaterialName = ResourceNodeRules.Timber, Quantity = 100 },
        new MaterialGrant { MaterialName = ResourceNodeRules.Stone, Quantity = 40 },
    };

    /// <summary>What a chapter pays: <see cref="GuidedPathRules.RewardedChapters"/>, then <see cref="RoadRules.RewardedChapters"/>.</summary>
    public static List<MaterialGrant> ChapterReward(int chapter, Guid gameInstanceId, string userId) => chapter switch
    {
        2 => new() { new MaterialGrant { MaterialName = ResourceNodeRules.Grain, Quantity = GuidedPathRules.ChapterTwoGrain } },
        3 => new()
        {
            new MaterialGrant
            {
                MaterialName = TavernRules.CrystalName(GuidedPathRules.LureAffinity(userId, gameInstanceId.ToString()), GuidedPathRules.ChapterThreeLure),
                Quantity = 1
            }
        },
        _ => RoadRules.Reward(chapter)
    };

    /// <summary>What the realm shows of this player's path. Each read is one query.</summary>
    private async Task<GuidedPathRules.Facts> FactsAsync(Guid gameInstanceId, string userId, FirstStepsProgress? progress, int chaptersBefore,
        List<WorldRegionData> regions)
    {
        var facts = new GuidedPathRules.Facts { UserId = userId, ChestOpened = progress?.ChestOpenedAt != null, ChaptersBefore = chaptersBefore };

        facts.Seat = regions.FirstOrDefault(r => r.IsCapital && r.IsOwnedByPlayer(userId));
        facts.SeatLayout = facts.Seat == null ? null : RegionGenerator.Generate(facts.Seat);
        facts.RegionsHeld = RosterCapRules.RegionsHeldBy(userId, regions);
        // Chapter 3's region is named once the seat is taken back: until then, neighbours may still change.
        if (facts.Seat != null && !HordeRules.IsOverrun(facts.Seat))
            facts.Target = GuidedPathRules.PickTarget(regions, facts.Seat, userId, progress?.TargetRegionId);

        // A new player's four starters are hire records too (ClaimStartersAsync): a hire beyond them is a Tavern hire.
        facts.Hired = await _context.HiredCharacters.CountAsync(h => h.GameInstanceId == gameInstanceId && h.UserId == userId)
                      > CompanyRules.MaxSize;

        var save = await _context.PlayerGameData.AsNoTracking()
            .FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
        facts.TalentLearned = save != null && AnyTalent(save.GameData);

        string? targetId = facts.Target?.RegionId;
        facts.CompanyInTarget = targetId != null && await _context.PlayerParties.AnyAsync(p =>
            p.GameInstanceId == gameInstanceId && p.UserId == userId && p.RegionId == targetId);
        facts.QuestTaken = await _context.PlayerQuests.AnyAsync(q => q.GameInstanceId == gameInstanceId && q.UserId == userId);
        facts.Traded =
            await _context.MarketplaceListings.AnyAsync(l => l.GameInstanceId == gameInstanceId && l.SellerId == userId)
            || await _context.MarketOrders.AnyAsync(o => o.GameInstanceId == gameInstanceId && o.BuyerId == userId)
            || await _context.MarketSales.AnyAsync(s => (s.SellerId == userId && s.SellerRealm == gameInstanceId)
                                                        || (s.BuyerId == userId && s.BuyerRealm == gameInstanceId));
        facts.AutoUsed =
            await _context.PlayerParties.AnyAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId && p.AutoMode)
            || await _context.AutoFightReports.AnyAsync(a => a.GameInstanceId == gameInstanceId && a.UserId == userId);
        return facts;
    }

    private static bool AnyTalent(string gameData)
    {
        try
        {
            if (JsonNode.Parse(gameData) is not JsonObject root || root["Characters"] is not JsonArray characters) return false;
            return characters.OfType<JsonObject>().Any(c => TalentService.ReadTalents(c).Count > 0);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Ticks a step: the path's, or one of First Steps' older keys. Idempotent, and never throws.</summary>
    public async Task RecordAsync(Guid gameInstanceId, string userId, string step)
    {
        if (!(GuidedPathRules.IsStep(step) || FirstStepsRules.IsStep(step)) || string.IsNullOrEmpty(userId)) return;
        try
        {
            var progress = await RoadRecord.RowAsync(_context, gameInstanceId, userId);
            if (progress.DoneSteps.Contains(step)) return;

            progress.Done = string.Join(',', progress.DoneSteps.Append(step).Distinct());
            progress.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            _sessionLog.Log("FIRST-STEP", $"user={userId} realm={gameInstanceId} step={step}");
        }
        catch (Exception ex) when (!Concurrency.UndoesTheWhole(_context, ex))
        {
            // A step lost to a race is a step the player takes again; the action itself stands.
            foreach (var entry in _context.ChangeTracker.Entries<FirstStepsProgress>().ToList())
                entry.State = EntityState.Detached;
            _sessionLog.Log("FIRST-STEP", $"user={userId} realm={gameInstanceId} step={step} not recorded: {ex.Message}");
        }
    }

    /// <summary>Keeps that this player has seen a world's crossing (<see cref="RoadRecord.SeenKey"/>). It opens and pays nothing.</summary>
    public Task SawAsync(Guid gameInstanceId, string userId, OtherWorld world) => RealmLock.QueueAsync(_context, gameInstanceId, async () =>
    {
        await RoadRecord.NoteAsync(_context, gameInstanceId, userId, RoadRecord.SeenKey(world));
        await _context.SaveChangesAsync();
        return true;
    }, ofThisSeason: true);   // a season that closed meanwhile must not get last season's key

    /// <summary>Opens the chest: every step of the path before it done, not yet opened. Grants one Rare piece of gear.</summary>
    public async Task<(FirstStepsError Error, ItemSaveData? Item)> OpenChestAsync(Guid gameInstanceId, string userId)
    {
        var path = await PathAsync(gameInstanceId, userId);
        return await RealmLock.QueueAsync<(FirstStepsError, ItemSaveData?)>(_context, gameInstanceId, async () =>
        {
            var progress = await _context.FirstStepsProgress
                .FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
            if (progress == null || !GuidedPathRules.ReadyForChest(path.Done))
                return (FirstStepsError.NotFinished, null);
            if (progress.ChestOpenedAt != null)
                return (FirstStepsError.AlreadyOpened, null);

            var item = FirstStepsRules.RollChest(_content.DroppableItems.ToList(), Dice);
            if (item == null) return (FirstStepsError.NothingToGive, null);

            // Marked opened before the grant, in one transaction with it.
            progress.ChestOpenedAt = DateTime.UtcNow;
            progress.UpdatedAt = progress.ChestOpenedAt.Value;
            await _context.SaveChangesAsync();
            await _items.GrantAsync(gameInstanceId, userId, new[] { item }, "first-steps chest");

            _sessionLog.Log("FIRST-STEPS-CHEST", $"user={userId} realm={gameInstanceId} item={item.ItemName} rarity={item.Rarity}");
            return (FirstStepsError.None, item);
        }, ofThisSeason: true);
    }

    /// <summary>
    /// Old Hobb's gift for the Forge step (ClickUp 21): two Common pieces of one kind and just what ascending one costs
    /// (<see cref="GuidedPathRules.Gift"/>). Given once, and only while that step is the current one. The key is written
    /// first, so a racing second request (<see cref="FirstStepsProgress.Revision"/>) gives nothing.
    /// </summary>
    public async Task<(FirstStepsError Error, List<ItemSaveData> Items, ForgeCost? Cost)> TakeGiftAsync(Guid gameInstanceId, string userId)
    {
        var path = await PathAsync(gameInstanceId, userId);
        if (path.GiftTaken) return (FirstStepsError.AlreadyOpened, new List<ItemSaveData>(), null);
        if (!GuidedPathRules.GiftDue(path.Done)) return (FirstStepsError.NotFinished, new List<ItemSaveData>(), null);

        var template = GuidedPathRules.GiftTemplate(_content.DroppableItems.ToList(), userId, gameInstanceId.ToString());
        if (template == null || _wallet == null || _gold == null) return (FirstStepsError.NothingToGive, new List<ItemSaveData>(), null);

        return await RealmLock.QueueAsync<(FirstStepsError, List<ItemSaveData>, ForgeCost?)>(_context, gameInstanceId, async () =>
        {
            var progress = await _context.FirstStepsProgress
                .FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
            if (progress == null) return (FirstStepsError.NotFinished, new List<ItemSaveData>(), null);
            // Asked again of the row itself: the path above may have been read before another request took the gift.
            if (progress.DoneSteps.Contains(GuidedPathRules.GiftKey)) return (FirstStepsError.AlreadyOpened, new List<ItemSaveData>(), null);
            progress.Done = string.Join(',', progress.DoneSteps.Append(GuidedPathRules.GiftKey).Distinct());
            progress.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            var (pieces, cost) = GuidedPathRules.Gift(template, Dice);
            await _items.GrantAsync(gameInstanceId, userId, pieces, "guided path forge gift");
            if (cost.Materials.Count > 0) await _wallet.GrantAsync(gameInstanceId, userId, cost.Materials, "guided path forge gift");
            if (cost.Gold > 0) await _gold.GrantAsync(gameInstanceId, userId, cost.Gold, "guided path forge gift");

            _sessionLog.Log("PATH-GIFT", $"user={userId} realm={gameInstanceId} item={template.ItemName}x2 gold={cost.Gold} " +
                                         string.Join(" ", cost.Materials.Select(m => $"{m.MaterialName}x{m.Quantity}")));
            return (FirstStepsError.None, pieces, cost);
        }, ofThisSeason: true);
    }

    private static bool LeftOpen(int chapter, int goal) =>
        chapter == RoadRules.PassedOver || goal == RoadRules.UnderworldChapter && chapter > RoadRules.PassedOver && chapter < goal;

    /// <summary>
    /// Debug: records every step up to and including <paramref name="step"/> (the Combat Debug window's jump). A step of the long
    /// road takes the whole path with it, the chest opened and its piece not given. <paramref name="passOver"/>: for a step after the
    /// chapter that may be passed over (<see cref="RoadRules.PassedOver"/>), leaves that one open; for one of the Underworld's, all of VIII to X.
    /// </summary>
    public async Task<int> DebugCompleteToAsync(Guid gameInstanceId, string userId, string step, bool passOver = false)
    {
        if (RoadRules.IsStep(step))
        {
            // This realm's road: a step of the other kind of realm is not on it, and would take everything after it along.
            var steps = RoadRules.StepsIn((await FindAsync(gameInstanceId, userId, road: false)).Bases).Select(s => s.Key).ToList();
            if (!steps.Contains(step)) return 0;
            var row = await RoadRecord.RowAsync(_context, gameInstanceId, userId);
            row.Done = string.Join(',', row.DoneSteps.Concat(GuidedPathRules.Steps.Select(s => s.Key)).Distinct());
            row.ChestOpenedAt ??= DateTime.UtcNow;
            var road = steps.TakeWhile(k => k != step).Append(step)
                .Where(k => !passOver || k == step || !LeftOpen(RoadRules.ChapterOf(k), RoadRules.ChapterOf(step))).ToArray();
            await RoadRecord.NoteAsync(_context, gameInstanceId, userId, road);
            await _context.SaveChangesAsync();
            return road.Length;
        }
        if (!GuidedPathRules.IsStep(step) || step == GuidedPathRules.Chest) return 0;
        int count = 0;
        foreach (var (key, _) in GuidedPathRules.Steps)
        {
            await RecordAsync(gameInstanceId, userId, key);
            count++;
            if (key == step) break;
        }
        return count;
    }

    /// <summary>
    /// Debug: forgets this player's path on this world, chest and named region included, and begins it as someone who has
    /// finished <paramref name="chaptersBefore"/> chapters elsewhere (0: a newcomer).
    /// </summary>
    public async Task DebugResetAsync(Guid gameInstanceId, string userId, int chaptersBefore = 0)
    {
        if (_context.Database.IsRelational())
            await _context.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(set => set.SetProperty(u => u.RoadWalked, chaptersBefore));
        var rows = await _context.FirstStepsProgress.Where(p => p.GameInstanceId == gameInstanceId && p.UserId == userId).ToListAsync();
        _context.FirstStepsProgress.RemoveRange(rows);
        // His drops are kept in his tries (WorldPveService.ReplaceMarchesRunsAsync): another warlord settles his own.
        _context.PveRuns.RemoveRange(_context.PveRuns.Where(r => r.GameInstanceId == gameInstanceId && r.UserId == userId
                                                                 && r.LocationId.EndsWith(MarchesRules.Suffix)));
        await _context.SaveChangesAsync();
    }

    /// <summary>A season reset starts the world over, so everyone's First Steps start over with it.</summary>
    public static async Task ResetRealmAsync(ApplicationDbContext context, Guid realmId)
    {
        var rows = await context.FirstStepsProgress.Where(p => p.GameInstanceId == realmId).ToListAsync();
        context.FirstStepsProgress.RemoveRange(rows);
    }
}

public enum FirstStepsError
{
    None,
    NotFinished,
    AlreadyOpened,
    NothingToGive
}
