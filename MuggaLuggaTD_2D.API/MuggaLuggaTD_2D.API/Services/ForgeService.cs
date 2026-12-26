using Enums;
using Items.Models;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services;

public enum ForgeError { None, NoSuchItem, Listed, Worn, Refused, NotEnough }

/// <summary>What a Forge action did: the piece as it is now (none after a salvage), what it used up, and what it gave.</summary>
public record ForgeResponse(
    ItemSaveData? Item, string? RemovedItemId, List<MaterialGrant> Spent, long GoldSpent,
    List<MaterialGrant> Gained, long GoldBalance, string Message);

/// <summary>One piece a bulk action left alone, and why (design 18e).</summary>
public record BulkRefusal(string ItemId, string Reason);

/// <summary>What breaking down many pieces did: the pieces gone, everything they gave (summed), and those refused.</summary>
public record ForgeManyResponse(
    List<string> RemovedItemIds, List<MaterialGrant> Gained, long GoldBalance, List<BulkRefusal> Refused, string Message);

public record ForgeOutcome(ForgeError Error, string? Message = null, ForgeResponse? Response = null)
{
    public bool Succeeded => Error == ForgeError.None;
}

/// <summary>
/// The Forge (Forge spec, phases 1 and 2): Temper, Ascend, Imbue, Reforge and Salvage, done by the server on the
/// ledger's copy of a piece. Each action is one transaction:
/// <list type="number">
/// <item>read the piece from the ledger;</item>
/// <item>check the rule (<see cref="ForgeRules"/>);</item>
/// <item>spend the materials, then the gold (the materials go back if the gold can't be paid);</item>
/// <item>rewrite the piece, or revoke it.</item>
/// </list>
/// The ledger writes the change into the stored save as well, so a hero wearing it is stronger at once
/// everywhere power is priced (Mike: "part of the reason for increasing the power").
///
/// <para>It shares the Bazaar's lock, so a piece can't be forged and listed in the same moment.</para>
/// </summary>
public class ForgeService
{
    private readonly ApplicationDbContext _context;
    private readonly IGameContentProvider _content;
    private readonly ItemLedgerService _items;
    private readonly MaterialWalletService _wallet;
    private readonly GoldService _gold;
    private readonly ISessionLog _sessionLog;
    private readonly ILogger<ForgeService> _logger;
    private readonly FirstStepsService? _firstSteps;

    private static readonly Random Dice = new();

    public ForgeService(ApplicationDbContext context, IGameContentProvider content, ItemLedgerService items,
        MaterialWalletService wallet, GoldService gold, ISessionLog sessionLog, ILogger<ForgeService> logger,
        FirstStepsService? firstSteps = null)
    {
        _firstSteps = firstSteps;
        _context = context;
        _content = content;
        _items = items;
        _wallet = wallet;
        _gold = gold;
        _sessionLog = sessionLog;
        _logger = logger;
    }

    /// <summary>Raises a piece one power tier, up to what the player's best hero could find.</summary>
    public Task<ForgeOutcome> TemperAsync(Guid realm, string userId, string? itemId) =>
        RunAsync(realm, userId, itemId, async item =>
        {
            int level = await MarchingArmy.HighestHeroLevelAsync(_context, realm, userId, _logger);
            if (ForgeRules.CantTemper(item, level) is { } why) return new ForgeOutcome(ForgeError.Refused, why);

            var cost = ForgeRules.TemperCost(item);
            if (await PayAsync(realm, userId, cost, $"forge-temper {item.Id}") is { } unpaid) return unpaid;

            var was = item.PowerTier;
            ForgeRules.Temper(item, Dice, PoolOf(item));
            await _items.ReplaceAsync(realm, userId, item, $"forge temper {was}->{item.PowerTier}");
            await _context.SaveChangesAsync();
            return await DoneAsync(realm, userId, item, null, cost, new List<MaterialGrant>(),
                $"Tempered: {item.ItemName} is tier {(int)item.PowerTier}.");
        });

    /// <summary>
    /// Raises a piece one rarity, up to Legendary, eating <paramref name="secondId"/>. Any ascent is the Guided Path's
    /// Forge step (ClickUp 21), recorded once the transaction is over, so a lost tick never undoes the ascent.
    /// </summary>
    public async Task<ForgeOutcome> AscendAsync(Guid realm, string userId, string? itemId, string? secondId)
    {
        var outcome = await AscendOnceAsync(realm, userId, itemId, secondId);
        if (outcome.Succeeded && _firstSteps != null) await _firstSteps.RecordAsync(realm, userId, GuidedPathRules.AscendGift);
        return outcome;
    }

    private Task<ForgeOutcome> AscendOnceAsync(Guid realm, string userId, string? itemId, string? secondId) =>
        RunAsync(realm, userId, itemId, async item =>
        {
            var second = await _items.FindAsync(realm, userId, secondId);
            if (second == null) return new ForgeOutcome(ForgeError.NoSuchItem, "Choose a second piece of the same slot.");
            if (second.Value.Listed) return new ForgeOutcome(ForgeError.Listed, "The second piece is on the Bazaar.");
            if (await _items.IsEquippedAsync(realm, userId, secondId))
                return new ForgeOutcome(ForgeError.Worn, "The second piece is worn. Take it off first.");
            if (await _items.IsLockedAsync(realm, userId, secondId))
                return new ForgeOutcome(ForgeError.Refused, "The second piece is locked. Unlock it first.");
            if (ForgeRules.CantAscend(item, second.Value.Item) is { } why) return new ForgeOutcome(ForgeError.Refused, why);

            var cost = ForgeRules.AscendCost(item);
            if (await PayAsync(realm, userId, cost, $"forge-ascend {item.Id}") is { } unpaid) return unpaid;

            var was = item.Rarity;
            ForgeRules.Ascend(item, Dice, PoolOf(item));
            await _items.ReplaceAsync(realm, userId, item, $"forge ascend {was}->{item.Rarity} ate={secondId}");
            await _items.RevokeAsync(realm, userId, secondId!, $"forge ascend fed {item.Id}");
            await _context.SaveChangesAsync();
            return await DoneAsync(realm, userId, item, secondId, cost, new List<MaterialGrant>(),
                $"Ascended: {item.ItemName} is {item.Rarity}.");
        });

    /// <summary>
    /// Adds a star of <paramref name="affinity"/> to a piece, spending the lowest grade of that affinity's crystal
    /// the player holds that can give the star (Minor up to 2, Major up to 4, Perfect up to 5).
    /// </summary>
    public Task<ForgeOutcome> ImbueAsync(Guid realm, string userId, string? itemId, AffinityTypes? affinity) =>
        RunAsync(realm, userId, itemId, async item =>
        {
            if (affinity == null) return new ForgeOutcome(ForgeError.Refused, "Choose an affinity.");
            if (ForgeRules.CantImbue(item) is { } why) return new ForgeOutcome(ForgeError.Refused, why);

            int stars = ForgeRules.StarsOf(item, affinity.Value) + 1;
            var grades = ForgeRules.ImbueGrades(stars);
            var held = await _wallet.ReadAsync(realm, userId);
            string? crystal = grades.Select(g => CrystalOf(affinity.Value, g))
                .FirstOrDefault(name => name != null && held.Any(m => m.MaterialName == name && m.Quantity > 0));
            if (crystal == null)
                return new ForgeOutcome(ForgeError.NotEnough,
                    $"You need a {ForgeRules.GradeName(grades.First())} {affinity.Value} Crystal{(grades.Count > 1 ? " or better" : "")}.");

            var cost = ForgeRules.ImbueCost(item, affinity.Value, crystal);
            if (await PayAsync(realm, userId, cost, $"forge-imbue {item.Id}") is { } unpaid) return unpaid;

            ForgeRules.Imbue(item, affinity.Value, PoolOf(item));
            await _items.ReplaceAsync(realm, userId, item, $"forge imbue {affinity.Value} -> {stars}");
            await _context.SaveChangesAsync();
            return await DoneAsync(realm, userId, item, null, cost, new List<MaterialGrant>(),
                $"Imbued: {item.ItemName} carries {affinity.Value} {new string('★', stars)}.");
        });

    /// <summary>
    /// Rift-touches a piece (design rift-fights §7): spends Rift Shards for one Dark or Arcane line larger than an ordinary
    /// one. A piece takes one.
    /// </summary>
    public Task<ForgeOutcome> RiftTouchAsync(Guid realm, string userId, string? itemId, AffinityTypes? affinity) =>
        RunAsync(realm, userId, itemId, async item =>
        {
            if (affinity == null) return new ForgeOutcome(ForgeError.Refused, "Choose Dark or Arcane.");
            if (ForgeRules.CantRiftTouch(item, affinity) is { } why) return new ForgeOutcome(ForgeError.Refused, why);

            var pool = PoolOf(item);
            var cost = ForgeRules.RiftTouchCost(item, affinity.Value, pool);
            if (await PayAsync(realm, userId, cost, $"forge-rift-touch {item.Id}") is { } unpaid) return unpaid;

            ForgeRules.RiftTouch(item, affinity.Value, Dice, pool);
            await _items.ReplaceAsync(realm, userId, item, $"forge rift-touch {affinity.Value}");
            await _context.SaveChangesAsync();
            return await DoneAsync(realm, userId, item, null, cost, new List<MaterialGrant>(),
                $"Rift-touched: {item.ItemName} carries a {affinity.Value} line from the other shore.");
        });

    /// <summary>
    /// Sets a gem in a piece's one socket (design earth-kingdom §7, 23g): spends the gem and the gold; a gem the socket held
    /// goes back to the wallet. A worn piece takes one too: the gem only adds.
    /// </summary>
    public Task<ForgeOutcome> SetGemAsync(Guid realm, string userId, string? itemId, string? gem) =>
        RunAsync(realm, userId, itemId, async item =>
        {
            if (GemRules.CantSet(item, gem) is { } why) return new ForgeOutcome(ForgeError.Refused, why);

            var cost = GemRules.SetCost(item, gem!);
            if (await PayAsync(realm, userId, cost, $"forge-set-gem {item.Id}") is { } unpaid) return unpaid;

            string? was = GemRules.Set(item, gem!);
            await _items.ReplaceAsync(realm, userId, item, $"forge set gem {gem}" + (was != null ? $" (was {was})" : ""));
            await _context.SaveChangesAsync();
            var returned = new List<MaterialGrant>();
            if (was != null)
            {
                returned.Add(new MaterialGrant { MaterialName = was, Quantity = 1 });
                await _wallet.GrantAsync(realm, userId, returned, $"forge-set-gem {item.Id} returned");
            }
            await NoteAsync(realm, userId, RoadRules.Gem);
            return await DoneAsync(realm, userId, item, null, cost, returned,
                $"Set: {item.ItemName} holds a {gem}." + (was != null ? $" The {was} is back in your Vault." : ""));
        });

    /// <summary>
    /// Cracks a geode (design earth-kingdom §7, 23g2): spends it and the gold, and grants what it held. Needs no piece, so
    /// it runs in its own transaction rather than the piece's frame.
    /// </summary>
    public Task<ForgeOutcome> CrackAsync(Guid realm, string userId, string? geode) =>
        Concurrency.AgainAsync(_context, () => Concurrency.TransactionAsync(_context, async () =>
        {
            if (string.IsNullOrEmpty(geode) || !GemRules.IsGeode(geode))
                return new ForgeOutcome(ForgeError.Refused, "Choose a Geode to crack.");

            var cost = GemRules.CrackCost(geode);
            if (await PayAsync(realm, userId, cost, $"forge-crack {geode}") is { } unpaid) return unpaid;

            var gained = GemRules.Crack(geode, Dice, CrystalOf, CrystalAffinities());
            await _wallet.GrantAsync(realm, userId, gained, $"forge-crack {geode}");
            await NoteAsync(realm, userId, RoadRules.Geode);
            string message = $"Cracked: the {geode} gave {string.Join(", ", gained.Select(g => $"{g.Quantity} {g.MaterialName}"))}.";
            _sessionLog.Log("FORGE", $"realm={realm} user={userId} {message}");
            return await DoneAsync(realm, userId, null, null, cost, gained, message);
        }));

    /// <summary>Re-rolls a piece's ordinary explicit attributes: the gamble a player asks for.</summary>
    public Task<ForgeOutcome> ReforgeAsync(Guid realm, string userId, string? itemId) =>
        RunAsync(realm, userId, itemId, async item =>
        {
            if (ForgeRules.CantReforge(item) is { } why) return new ForgeOutcome(ForgeError.Refused, why);

            var cost = ForgeRules.ReforgeCost(item);
            if (await PayAsync(realm, userId, cost, $"forge-reforge {item.Id}") is { } unpaid) return unpaid;

            ForgeRules.Reforge(item, PoolOf(item));
            await _items.ReplaceAsync(realm, userId, item, "forge reforge");
            await _context.SaveChangesAsync();
            return await DoneAsync(realm, userId, item, null, cost, new List<MaterialGrant>(),
                $"Reforged: {item.ItemName} has new attributes.");
        });

    /// <summary>
    /// Overtempers a tier 10 piece (furnace.md §7.1): spends <paramref name="embers"/> and the gold, then rolls. The answer is a
    /// success either way, since the price is paid: the piece's steps say whether it took. The request names the step, so a
    /// press repeated after a step gained or lost is refused. A failed first step leaves the piece at +0, where the same request is
    /// a fair new try: the client keeps the button shut while one is under way.
    /// </summary>
    public Task<ForgeOutcome> OvertemperAsync(Guid realm, string userId, string? itemId, int step, int embers) =>
        RunAsync(realm, userId, itemId, async item =>
        {
            if (FireTemperRules.CantOvertemper(item, step, embers) is { } why) return new ForgeOutcome(ForgeError.Refused, why);

            var cost = FireTemperRules.OvertemperCost(item, embers);
            if (await PayAsync(realm, userId, cost, $"forge-overtemper {item.Id}") is { } unpaid) return unpaid;

            int was = item.FireTemper;
            bool took = FireTemperRules.Overtemper(item, embers, Dice);
            await _items.ReplaceAsync(realm, userId, item, $"forge overtemper +{was}->+{item.FireTemper} embers={embers}");
            await _context.SaveChangesAsync();
            string message = took ? $"Overtempered: {item.ItemName} is fire-tempered +{item.FireTemper}."
                : item.FireTemper == was ? $"The fire did not take. The Embers are lost; {item.ItemName} is untouched."
                : $"The fire did not take. The Embers are lost, and {item.ItemName} drops to +{item.FireTemper}.";
            return await DoneAsync(realm, userId, item, null, cost, new List<MaterialGrant>(), message);
        });

    /// <summary>Rekindles a piece that has used its reforges (furnace.md §7.2): a Phoenix Ash and the usual price for one more, once.</summary>
    public Task<ForgeOutcome> RekindleAsync(Guid realm, string userId, string? itemId) =>
        RunAsync(realm, userId, itemId, async item =>
        {
            if (FireTemperRules.CantRekindle(item) is { } why) return new ForgeOutcome(ForgeError.Refused, why);

            var cost = FireTemperRules.RekindleCost(item);
            if (await PayAsync(realm, userId, cost, $"forge-rekindle {item.Id}") is { } unpaid) return unpaid;

            ForgeRules.Reforge(item, PoolOf(item));
            await _items.ReplaceAsync(realm, userId, item, "forge rekindle");
            await _context.SaveChangesAsync();
            return await DoneAsync(realm, userId, item, null, cost, new List<MaterialGrant>(),
                $"Rekindled: {item.ItemName} has new attributes, for the last time.");
        });

    /// <summary>Breaks a piece down into materials.</summary>
    public Task<ForgeOutcome> SalvageAsync(Guid realm, string userId, string? itemId) =>
        RunAsync(realm, userId, itemId, async item =>
        {
            if (!ForgeRules.IsForgeable(item)) return new ForgeOutcome(ForgeError.Refused, "Only gear can be broken down.");
            if (await _items.IsEquippedAsync(realm, userId, itemId))
                return new ForgeOutcome(ForgeError.Worn, "It is worn. Take it off first.");
            if (await _items.IsLockedAsync(realm, userId, itemId))
                return new ForgeOutcome(ForgeError.Refused, ItemLedgerService.LockedRefusal);

            var gained = ForgeRules.RollSalvage(ForgeRules.SalvageTable(item, MinorCrystalOf), Dice);
            await _items.RevokeAsync(realm, userId, item.Id, "forge salvage");
            await _context.SaveChangesAsync();
            await _wallet.GrantAsync(realm, userId, gained, $"forge-salvage {item.Id}");
            return await DoneAsync(realm, userId, null, item.Id, new ForgeCost(), gained,
                $"Broken down: {item.ItemName} gave {string.Join(", ", gained.Select(g => $"{g.Quantity} {g.MaterialName}"))}.");
        });

    /// <summary>The most pieces one bulk action takes.</summary>
    public const int MostInOneGo = 200;

    /// <summary>
    /// Breaks many pieces down (design 18e): each one exactly as <see cref="SalvageAsync"/> would, in its own
    /// transaction, so a locked, worn or listed piece is refused alone and the rest still go.
    /// </summary>
    public async Task<ForgeManyResponse> SalvageManyAsync(Guid realm, string userId, IEnumerable<string>? itemIds)
    {
        var removed = new List<string>();
        var gained = new List<MaterialGrant>();
        var refused = new List<BulkRefusal>();
        foreach (var id in Distinct(itemIds))
        {
            var outcome = await SalvageAsync(realm, userId, id);
            if (outcome.Succeeded && outcome.Response != null)
            {
                removed.Add(id);
                gained.AddRange(outcome.Response.Gained);
            }
            else refused.Add(new BulkRefusal(id, outcome.Message ?? "The Forge refused."));
        }

        var summed = gained.GroupBy(g => g.MaterialName)
            .Select(g => new MaterialGrant { MaterialName = g.Key, Quantity = g.Sum(x => x.Quantity) })
            .OrderBy(g => g.MaterialName).ToList();
        string message = removed.Count == 0
            ? "Nothing was broken down."
            : $"Broke down {removed.Count} piece{(removed.Count == 1 ? "" : "s")}: {string.Join(", ", summed.Select(g => $"{g.Quantity} {g.MaterialName}"))}."
              + (refused.Count > 0 ? $" {refused.Count} refused." : "");
        return new ForgeManyResponse(removed, summed, await _gold.BalanceAsync(realm, userId), refused, message);
    }

    /// <summary>The ids named, once each, blanks dropped, at most <see cref="MostInOneGo"/>.</summary>
    public static List<string> Distinct(IEnumerable<string>? ids) =>
        (ids ?? Enumerable.Empty<string>()).Where(i => !string.IsNullOrWhiteSpace(i)).Distinct().Take(MostInOneGo).ToList();

    // -----------------------------------------------------------------

    /// <summary>The common frame: a trade (its turn, then one transaction), the piece read from the ledger.</summary>
    private Task<ForgeOutcome> RunAsync(Guid realm, string userId, string? itemId, Func<ItemSaveData, Task<ForgeOutcome>> act) =>
        Concurrency.AgainAsync(_context, () => BazaarService.TradeAsync(_context, async () =>
        {
            var held = await _items.FindAsync(realm, userId, itemId);
            if (held == null) return new ForgeOutcome(ForgeError.NoSuchItem, "You do not hold that piece.");
            if (held.Value.Listed) return new ForgeOutcome(ForgeError.Listed, "That piece is on the Bazaar. Take it down first.");

            var outcome = await act(held.Value.Item);
            if (outcome.Succeeded) _sessionLog.Log("FORGE", $"realm={realm} user={userId} item={itemId} {outcome.Response?.Message}");
            return outcome;
        }));

    /// <summary>
    /// A step of the long road, kept with the work that did it. Last, once it is paid for. It takes the player's progress after
    /// their purse, where a read of the path takes them the other way round: whichever is undone for it runs again.
    /// </summary>
    private async Task NoteAsync(Guid realm, string userId, string step)
    {
        await RoadRecord.NoteAsync(_context, realm, userId, step);
        await _context.SaveChangesAsync();
    }

    /// <summary>Takes the cost, all or none. Null when paid; the refusal otherwise.</summary>
    private async Task<ForgeOutcome?> PayAsync(Guid realm, string userId, ForgeCost cost, string reason)
    {
        if (cost.Gold > 0 && await _gold.BalanceAsync(realm, userId) < cost.Gold)
            return new ForgeOutcome(ForgeError.NotEnough, $"You need {cost.Gold:N0} gold.");

        if (cost.Materials.Count > 0)
        {
            var spent = await _wallet.SpendAsync(realm, userId, cost.Materials, reason);
            if (!spent.Succeeded)
                return new ForgeOutcome(ForgeError.NotEnough,
                    $"You need {string.Join(" and ", cost.Materials.Select(m => $"{m.Quantity} {m.MaterialName}"))}.");
        }
        if (cost.Gold > 0)
        {
            var paid = await _gold.SpendAsync(realm, userId, cost.Gold, reason);
            if (!paid.Succeeded)
            {
                await _wallet.GrantAsync(realm, userId, cost.Materials, reason + " refund");
                return new ForgeOutcome(ForgeError.NotEnough, paid.Message ?? $"You need {cost.Gold:N0} gold.");
            }
        }
        return null;
    }

    private async Task<ForgeOutcome> DoneAsync(Guid realm, string userId, ItemSaveData? item, string? removed,
        ForgeCost cost, List<MaterialGrant> gained, string message)
    {
        long balance = await _gold.BalanceAsync(realm, userId);
        return new ForgeOutcome(ForgeError.None, message,
            new ForgeResponse(item, removed, cost.Materials, cost.Gold, gained, balance, message));
    }

    /// <summary>The explicit pool of the piece's kind, from content, so a new slot rolls what a drop of it could.</summary>
    private List<ItemExplicitTypes>? PoolOf(IItemData item) =>
        _content.DroppableItems.FirstOrDefault(t => t.ItemName == item.ItemName && t.ItemType == item.ItemType)?.ExplicitPool;

    /// <summary>The Minor crystal of an affinity, from content.</summary>
    private string? MinorCrystalOf(AffinityTypes affinity) => CrystalOf(affinity, MaterialTier.Tier1);

    /// <summary>An affinity's crystal of a grade, from content.</summary>
    private string? CrystalOf(AffinityTypes affinity, MaterialTier grade) =>
        _content.Materials.FirstOrDefault(m => m.Category == MaterialCategory.AffinityCrystal &&
                                               m.Tier == grade && m.AffinityType == affinity)?.MaterialName;

    /// <summary>The affinities a crystal is made in, from content.</summary>
    private List<AffinityTypes> CrystalAffinities() =>
        _content.Materials.Where(m => m.Category == MaterialCategory.AffinityCrystal && m.AffinityType.HasValue)
            .Select(m => m.AffinityType!.Value).Distinct().OrderBy(a => a).ToList();

    // -----------------------------------------------------------------
    // Debug (Development only; Combat Debug → Forge)
    // -----------------------------------------------------------------

    /// <summary>Fills the wallet for trying the Forge: every essence and shard, crystals of every grade (3 Minor,
    /// 2 Major, 1 Perfect of each affinity), two rift-touches' Rift Shards, 3 of each geode, one of every gem, Embers and Phoenix Ash, and gold.</summary>
    public async Task DebugStockAsync(Guid realm, string userId)
    {
        var grants = _content.Materials
            .Where(m => m.Category == MaterialCategory.Essence || m.Category == MaterialCategory.RarityShard ||
                        m.Category == MaterialCategory.AffinityCrystal || m.Category == MaterialCategory.RiftShard ||
                        m.Category == MaterialCategory.Geode || m.Category == MaterialCategory.Gem ||
                        m.Category == MaterialCategory.Ember || m.Category == MaterialCategory.Ash)
            .Select(m => new MaterialGrant
            {
                MaterialName = m.MaterialName,
                Quantity = m.Category == MaterialCategory.Essence ? 20 : m.Category == MaterialCategory.RarityShard ? 5
                    : m.Category == MaterialCategory.RiftShard ? 2 * ForgeRules.RiftTouchShards
                    : m.Category == MaterialCategory.Geode ? 3
                    : m.Category == MaterialCategory.Gem ? 1
                    : m.Category == MaterialCategory.Ember ? 100
                    : m.Category == MaterialCategory.Ash ? 3
                    : m.Tier == MaterialTier.Tier1 ? 3 : m.Tier == MaterialTier.Tier2 ? 2 : 1,
            })
            .ToList();
        await _wallet.GrantAsync(realm, userId, grants, "debug forge stock");
        await _gold.GrantAsync(realm, userId, 5000, "debug forge stock");
    }

    /// <summary>Two Common tier-1 pieces of one kind: one to forge, one to feed it.</summary>
    public async Task<List<ItemSaveData>> DebugPiecesAsync(Guid realm, string userId)
    {
        var template = _content.DroppableItems.FirstOrDefault(t => t.ItemType == ItemTypes.Weapon) ?? _content.DroppableItems.First();
        var pieces = Enumerable.Range(0, 2).Select(_ =>
        {
            var item = new ItemSaveData { Id = Guid.NewGuid().ToString(), ItemName = template.ItemName, ItemType = template.ItemType, ItemCount = 1 };
            Items.Utilities.ItemDropCalculator.ApplyDropProperties(item, 1, template.ImplicitPool, template.ExplicitPool, ItemRarityTypes.Common);
            item.PowerTier = ItemPowerTier.Tier1;
            return item;
        }).ToList();
        await _items.GrantAsync(realm, userId, pieces, "debug forge pieces");
        return pieces;
    }

    /// <summary>One Legendary tier 10 weapon with its reforges used up, for Overtemper and Rekindle, and the gold to try them.</summary>
    public async Task<List<ItemSaveData>> DebugTopPieceAsync(Guid realm, string userId)
    {
        var template = _content.DroppableItems.FirstOrDefault(t => t.ItemType == ItemTypes.Weapon) ?? _content.DroppableItems.First();
        var item = new ItemSaveData { Id = Guid.NewGuid().ToString(), ItemName = template.ItemName, ItemType = template.ItemType, ItemCount = 1 };
        Items.Utilities.ItemDropCalculator.ApplyDropProperties(item, 30, template.ImplicitPool, template.ExplicitPool, ItemRarityTypes.Legendary);
        ForgeRules.Raise(item, ItemPowerTier.Tier10, ItemRarityTypes.Legendary, Dice, template.ExplicitPool);
        item.Reforges = ForgeRules.MostReforges;
        await _items.GrantAsync(realm, userId, new[] { item }, "debug forge top piece");
        await _gold.GrantAsync(realm, userId, 50_000, "debug forge top piece");
        return new List<ItemSaveData> { item };
    }
}
