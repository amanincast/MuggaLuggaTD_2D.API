using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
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

    public FirstStepsService(ApplicationDbContext context, IGameContentProvider content, ItemLedgerService items,
        ISessionLog sessionLog, MaterialWalletService? wallet = null, GoldService? gold = null)
    {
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
    /// player has raided or besieged before (so the path never hides what they already use: row 8).
    /// </summary>
    public record PathState(List<string> Done, string? Current, string? TargetRegionId, bool ChestOpened, bool Veteran = false,
        bool GiftTaken = false);

    /// <summary>
    /// The path: the steps recorded, those the realm's state shows (<see cref="GuidedPathRules.Derived"/>), and those
    /// a later step implies. What the state shows and the named region are written down, so they stay. The write never
    /// fails the read: a lost write is worked out again next time.
    /// </summary>
    public async Task<PathState> PathAsync(Guid gameInstanceId, string userId)
    {
        var progress = await _context.FirstStepsProgress
            .FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
        var facts = await FactsAsync(gameInstanceId, userId, progress);
        var done = GuidedPathRules.Done(progress?.DoneSteps, facts);
        string? target = facts.Target?.RegionId;
        bool current = progress != null;

        try
        {
            var recorded = progress?.DoneSteps.ToList() ?? new List<string>();
            var fresh = GuidedPathRules.Steps.Select(s => s.Key).Where(k => done.Contains(k) && !recorded.Contains(k)).ToList();
            if (fresh.Count > 0 || (progress?.TargetRegionId != target && target != null))
            {
                if (progress == null)
                {
                    progress = new FirstStepsProgress { GameInstanceId = gameInstanceId, UserId = userId };
                    _context.FirstStepsProgress.Add(progress);
                }
                progress.Done = string.Join(',', recorded.Concat(fresh).Distinct());
                if (target != null) progress.TargetRegionId = target;
                progress.UpdatedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync();
                current = true;
                if (fresh.Count > 0)
                    _sessionLog.Log("PATH-STEP", $"user={userId} realm={gameInstanceId} seen={string.Join(",", fresh)}");
            }
        }
        catch (Exception ex)
        {
            current = false;
            foreach (var entry in _context.ChangeTracker.Entries<FirstStepsProgress>().ToList())
                entry.State = EntityState.Detached;
            _sessionLog.Log("PATH-STEP", $"user={userId} realm={gameInstanceId} not written: {ex.Message}");
        }

        // Only from a row this read holds as the database does. A lost save leaves it detached: writing a reward's key on it
        // saves nothing and raises no conflict, so it would be paid beside the read that won. The next read pays it.
        if (current && progress != null) await GrantChapterRewardsAsync(gameInstanceId, userId, progress, done);

        bool veteran = await _context.RegionRaids.AnyAsync(r => r.GameInstanceId == gameInstanceId && r.UserId == userId)
                       || await _context.Sieges.AnyAsync(s => s.GameInstanceId == gameInstanceId && s.AttackerUserId == userId);
        var ordered = GuidedPathRules.Steps.Select(s => s.Key).Where(done.Contains).ToList();
        return new PathState(ordered, GuidedPathRules.Current(done), target, progress?.ChestOpenedAt != null, veteran,
            progress?.DoneSteps.Contains(GuidedPathRules.GiftKey) == true);
    }

    /// <summary>
    /// A chapter done pays its reward once (row 6): chapter II 30 Grain, chapter III a Minor lure crystal. The reward is
    /// written down first and granted after, so a read that loses the race (<see cref="FirstStepsProgress.Revision"/>)
    /// grants nothing. Never fails the read.
    /// </summary>
    private async Task GrantChapterRewardsAsync(Guid gameInstanceId, string userId, FirstStepsProgress progress, ICollection<string> done)
    {
        if (_wallet == null) return;
        foreach (int chapter in GuidedPathRules.RewardedChapters)
        {
            string key = GuidedPathRules.RewardKey(chapter);
            if (!GuidedPathRules.ChapterDone(chapter, done) || progress.DoneSteps.Contains(key)) continue;
            try
            {
                progress.Done = string.Join(',', progress.DoneSteps.Append(key).Distinct());
                progress.UpdatedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                // Another read wrote it first: that one grants.
                _context.Entry(progress).State = EntityState.Detached;
                return;
            }

            var grant = ChapterReward(chapter, gameInstanceId, userId);
            await _wallet.GrantAsync(gameInstanceId, userId, new[] { grant }, $"guided path chapter {chapter}");
            _sessionLog.Log("PATH-REWARD", $"user={userId} realm={gameInstanceId} chapter={chapter} {grant.MaterialName}x{grant.Quantity}");
        }
    }

    /// <summary>What a chapter pays (<see cref="GuidedPathRules.RewardedChapters"/>).</summary>
    public static MaterialGrant ChapterReward(int chapter, Guid gameInstanceId, string userId) => chapter == 2
        ? new MaterialGrant { MaterialName = ResourceNodeRules.Grain, Quantity = GuidedPathRules.ChapterTwoGrain }
        : new MaterialGrant
        {
            MaterialName = TavernRules.CrystalName(GuidedPathRules.LureAffinity(userId, gameInstanceId.ToString()), GuidedPathRules.ChapterThreeLure),
            Quantity = 1
        };

    /// <summary>What the realm shows of this player's path. Each read is one query; the world is parsed once.</summary>
    private async Task<GuidedPathRules.Facts> FactsAsync(Guid gameInstanceId, string userId, FirstStepsProgress? progress)
    {
        var facts = new GuidedPathRules.Facts { UserId = userId, ChestOpened = progress?.ChestOpenedAt != null };

        var row = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        var regions = row == null ? new List<WorldRegionData>() : WorldRegionBlob.ReadAllRegions(JsonNode.Parse(row.GameData)).ToList();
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
            var progress = await _context.FirstStepsProgress
                .FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
            if (progress == null)
            {
                progress = new FirstStepsProgress { GameInstanceId = gameInstanceId, UserId = userId };
                _context.FirstStepsProgress.Add(progress);
            }
            else if (progress.DoneSteps.Contains(step))
            {
                return;
            }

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

    /// <summary>Opens the chest: every step of the path before it done, not yet opened. Grants one Rare piece of gear.</summary>
    public async Task<(FirstStepsError Error, ItemSaveData? Item)> OpenChestAsync(Guid gameInstanceId, string userId)
    {
        var path = await PathAsync(gameInstanceId, userId);
        var progress = await _context.FirstStepsProgress
            .FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
        if (progress == null || !GuidedPathRules.ReadyForChest(path.Done))
            return (FirstStepsError.NotFinished, null);
        if (progress.ChestOpenedAt != null)
            return (FirstStepsError.AlreadyOpened, null);

        var item = FirstStepsRules.RollChest(_content.DroppableItems.ToList(), Dice);
        if (item == null) return (FirstStepsError.NothingToGive, null);

        // Marked opened before the grant, so a second request cannot open it again meanwhile.
        progress.ChestOpenedAt = DateTime.UtcNow;
        progress.UpdatedAt = progress.ChestOpenedAt.Value;
        await _context.SaveChangesAsync();
        await _items.GrantAsync(gameInstanceId, userId, new[] { item }, "first-steps chest");

        _sessionLog.Log("FIRST-STEPS-CHEST", $"user={userId} realm={gameInstanceId} item={item.ItemName} rarity={item.Rarity}");
        return (FirstStepsError.None, item);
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

        var progress = await _context.FirstStepsProgress
            .FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
        if (progress == null) return (FirstStepsError.NotFinished, new List<ItemSaveData>(), null);
        // Asked again of the row itself: the path above may have been read before another request took the gift.
        if (progress.DoneSteps.Contains(GuidedPathRules.GiftKey)) return (FirstStepsError.AlreadyOpened, new List<ItemSaveData>(), null);
        try
        {
            progress.Done = string.Join(',', progress.DoneSteps.Append(GuidedPathRules.GiftKey).Distinct());
            progress.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            _context.Entry(progress).State = EntityState.Detached;
            return (FirstStepsError.AlreadyOpened, new List<ItemSaveData>(), null);
        }

        var (pieces, cost) = GuidedPathRules.Gift(template, Dice);
        await _items.GrantAsync(gameInstanceId, userId, pieces, "guided path forge gift");
        if (cost.Materials.Count > 0) await _wallet.GrantAsync(gameInstanceId, userId, cost.Materials, "guided path forge gift");
        if (cost.Gold > 0) await _gold.GrantAsync(gameInstanceId, userId, cost.Gold, "guided path forge gift");

        _sessionLog.Log("PATH-GIFT", $"user={userId} realm={gameInstanceId} item={template.ItemName}x2 gold={cost.Gold} " +
                                     string.Join(" ", cost.Materials.Select(m => $"{m.MaterialName}x{m.Quantity}")));
        return (FirstStepsError.None, pieces, cost);
    }

    /// <summary>Debug: records every step up to and including <paramref name="step"/> (the Combat Debug window's jump).</summary>
    public async Task<int> DebugCompleteToAsync(Guid gameInstanceId, string userId, string step)
    {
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

    /// <summary>Debug: forgets this player's path on this world, chest and named region included.</summary>
    public async Task DebugResetAsync(Guid gameInstanceId, string userId)
    {
        var rows = await _context.FirstStepsProgress.Where(p => p.GameInstanceId == gameInstanceId && p.UserId == userId).ToListAsync();
        _context.FirstStepsProgress.RemoveRange(rows);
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
