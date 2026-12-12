using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>What reconciling a save's inventory against the ledger did.</summary>
public record ItemReconciliation(int Kept, int Corrected, int Dropped, IReadOnlyList<string> Details)
{
    public bool Changed => Corrected > 0 || Dropped > 0;
}

/// <summary>
/// The equipment ledger: every item the server hands out is recorded (<see cref="ItemGrant"/>), and
/// every save's inventory is held to the record.
///
/// <para><b>The rule, in one line:</b> the save decides <i>who wears</i> an item; the ledger decides
/// <i>what the item is and whether it exists</i>. An item the player holds a grant for is written back
/// to exactly what was granted (a save cannot raise a stat or a rarity); an item with no grant is
/// dropped (a save cannot invent one). Materials are not here - they are the wallet's
/// (<see cref="MaterialWalletService"/>) and are stripped from saves before this runs.</para>
///
/// <para><b>Grants come from</b> a claimed PvE run, a won ambush, and a marketplace purchase (which
/// moves a grant rather than making one). Nothing else in the game mints equipment: item merging is
/// not wired to anything, and the marketplace takes its items from the ledger, not from the listing
/// request.</para>
///
/// <para><b>Adoption.</b> Items held before the ledger existed have no grant. The first time the
/// ledger meets a player it takes in whatever their <i>stored</i> save holds - the one the server
/// last accepted, never the one arriving with the request - and writes an <see cref="ItemLedgerState"/>
/// so it happens once. Adopting from the incoming save would let the first post-ledger save launder
/// anything into a grant.</para>
/// </summary>
public partial class ItemLedgerService
{
    private const int MaterialItemType = (int)Enums.ItemTypes.Material;
    private const string EquippedField = "EquippedByCharacterId";

    private readonly ApplicationDbContext _context;
    private readonly ISessionLog _sessionLog;
    private readonly ILogger<ItemLedgerService> _logger;

    public ItemLedgerService(ApplicationDbContext context, ISessionLog sessionLog, ILogger<ItemLedgerService> logger)
    {
        _context = context;
        _sessionLog = sessionLog;
        _logger = logger;
    }

    // -----------------------------------------------------------------
    // Granting
    // -----------------------------------------------------------------

    /// <summary>Records items the server just rolled for this player. Call before the response goes out.</summary>
    public async Task GrantAsync(Guid gameInstanceId, string userId, IEnumerable<ItemSaveData>? items, string source)
    {
        var list = items?.Where(i => i != null && !string.IsNullOrEmpty(i.Id) && (int)i.ItemType != MaterialItemType).ToList();
        if (list == null || list.Count == 0) return;

        // Adopt first, so a player's first claim after the ledger arrives does not leave their older
        // items looking unearned at the next save.
        await EnsureAdoptedAsync(gameInstanceId, userId);

        // ITS STORY (18a): how each piece arrived, and for a fight where and by whom.
        string kind = KindOfSource(source);
        var (site, company) = kind == ItemHistoryKinds.Dropped ? await OriginOfAsync(gameInstanceId, userId, source) : (null, null);

        foreach (var item in list)
        {
            Note(gameInstanceId, item.Id, userId, kind, source, site, company);
            _context.ItemGrants.Add(new ItemGrant
            {
                GameInstanceId = gameInstanceId,
                UserId = userId,
                ItemId = item.Id,
                ItemJson = Canonical(item),
                Source = Trim(source),
                GrantedAt = DateTime.UtcNow,
            });
        }
        await _context.SaveChangesAsync();
        _sessionLog.Log("ITEM-GRANT", $"user={userId} count={list.Count} source={source}");
    }

    /// <summary>
    /// Takes in what the player's stored save already holds, once. A player with no stored save
    /// (new) adopts nothing and is under the ledger from their first item.
    /// </summary>
    public async Task EnsureAdoptedAsync(Guid gameInstanceId, string userId)
    {
        if (await _context.ItemLedgerStates.AnyAsync(s => s.GameInstanceId == gameInstanceId && s.UserId == userId))
            return;

        var stored = await _context.PlayerGameData
            .Where(p => p.GameInstanceId == gameInstanceId && p.UserId == userId)
            .Select(p => p.GameData)
            .FirstOrDefaultAsync();

        var known = await _context.ItemGrants
            .Where(g => g.GameInstanceId == gameInstanceId)
            .Select(g => g.ItemId)
            .ToListAsync();
        var seen = new HashSet<string>(known);

        int adopted = 0;
        foreach (var item in EquipmentIn(ParseOrNull(stored)))
        {
            string? id = ReadString(item["Id"]);
            if (string.IsNullOrEmpty(id) || !seen.Add(id)) continue;   // no id, or someone's already
            _context.ItemGrants.Add(new ItemGrant
            {
                GameInstanceId = gameInstanceId,
                UserId = userId,
                ItemId = id,
                ItemJson = Canonical(item),
                Source = "adopted",
                GrantedAt = DateTime.UtcNow,
            });
            adopted++;
        }

        _context.ItemLedgerStates.Add(new ItemLedgerState
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            AdoptedAt = DateTime.UtcNow,
            AdoptedCount = adopted,
        });
        await _context.SaveChangesAsync();

        if (adopted > 0)
        {
            _sessionLog.Log("ITEM-ADOPT", $"user={userId} adopted={adopted}");
            _logger.LogInformation("Item ledger adopted {Count} item(s) for {User} in {Realm}.", adopted, userId, gameInstanceId);
        }
    }

    // -----------------------------------------------------------------
    // Saves
    // -----------------------------------------------------------------

    /// <summary>Holds an arriving save's inventory to the ledger. Edits <paramref name="save"/> in place.</summary>
    public async Task<ItemReconciliation> ReconcileSaveAsync(Guid gameInstanceId, string userId, JsonNode? save)
    {
        await EnsureAdoptedAsync(gameInstanceId, userId);
        var held = await _context.ItemGrants
            .Where(g => g.GameInstanceId == gameInstanceId && g.UserId == userId && g.ListingId == null)
            .ToListAsync();
        return Reconcile(save, held);
    }

    /// <summary>
    /// The reconciliation itself, with no database: every equipment item in the save either matches
    /// a held grant (and is rewritten to it, keeping only who wears it) or is dropped. An id that
    /// appears twice keeps its first copy. Materials are left alone.
    /// </summary>
    public static ItemReconciliation Reconcile(JsonNode? save, IReadOnlyCollection<ItemGrant> held)
    {
        if (SaveItems(save) is not JsonArray items)
            return new ItemReconciliation(0, 0, 0, Array.Empty<string>());

        var grants = held.GroupBy(g => g.ItemId).ToDictionary(g => g.Key, g => g.First());
        var used = new HashSet<string>();
        var details = new List<string>();
        int kept = 0, corrected = 0, dropped = 0;

        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is not JsonObject item || IsMaterial(item)) continue;

            string? id = ReadString(item["Id"]);
            if (string.IsNullOrEmpty(id) || !grants.TryGetValue(id, out var grant) || !used.Add(id))
            {
                details.Add($"dropped {ReadString(item["ItemName"]) ?? "?"} ({id ?? "no id"})");
                items.RemoveAt(i--);
                dropped++;
                continue;
            }

            var truth = JsonNode.Parse(grant.ItemJson) as JsonObject ?? new JsonObject();
            // The grant in the same form as the item: a migration writes its JSON spaced and with its keys in another
            // order, and against that text every save read as a correction for ever.
            string granted = Canonical(truth);
            var wearer = item[EquippedField]?.DeepClone();
            if (wearer != null) truth[EquippedField] = wearer;

            // Compared in one form: the client writes Newtonsoft (5.0), the ledger System.Text.Json (5).
            if (Canonical(item) == granted)
            {
                kept++;
                continue;
            }

            details.Add($"corrected {ReadString(truth["ItemName"]) ?? "?"} ({id})");
            items[i] = truth;
            corrected++;
        }

        return new ItemReconciliation(kept, corrected, dropped, details);
    }

    // -----------------------------------------------------------------
    // Marketplace
    // -----------------------------------------------------------------

    /// <summary>
    /// Puts a held item up for sale: it leaves the seller's inventory (the next save drops it) and the
    /// listing carries the ledger's copy, not whatever the request said the item was. Null when the
    /// seller holds no such item, or it is already listed.
    /// </summary>
    public async Task<string?> EscrowAsync(Guid gameInstanceId, string sellerId, string? itemId, Guid listingId)
    {
        if (string.IsNullOrEmpty(itemId)) return null;
        await EnsureAdoptedAsync(gameInstanceId, sellerId);
        var grant = await _context.ItemGrants.FirstOrDefaultAsync(g =>
            g.GameInstanceId == gameInstanceId && g.UserId == sellerId && g.ItemId == itemId && g.ListingId == null);
        if (grant == null) return null;

        grant.ListingId = listingId;
        // Hardening 7: it leaves the seller's stored save now, not at their next save, so server-side
        // power (garrisons, raids, sieges) stops counting it the moment it is on the Bazaar.
        await RemoveFromStoredSaveAsync(gameInstanceId, sellerId, itemId);
        await _context.SaveChangesAsync();
        return grant.ItemJson;
    }

    /// <summary>
    /// Whether the player's stored save has this item on a character (Hardening 5). Only the client
    /// refused to list a worn piece, so a hand-made request could sell gear off a hero's back.
    /// </summary>
    public async Task<bool> IsEquippedAsync(Guid gameInstanceId, string userId, string? itemId)
    {
        if (string.IsNullOrEmpty(itemId)) return false;
        var stored = await _context.PlayerGameData
            .Where(p => p.GameInstanceId == gameInstanceId && p.UserId == userId)
            .Select(p => p.GameData)
            .FirstOrDefaultAsync();

        foreach (var item in EquipmentIn(ParseOrNull(stored)))
            if (ReadString(item["Id"]) == itemId && !string.IsNullOrEmpty(ReadString(item[EquippedField])))
                return true;
        return false;
    }

    /// <summary>
    /// Takes an item out of the player's stored save, as a targeted edit of that one array (the rest
    /// of the save is written back as it was read). Leaves the save for the caller to commit.
    /// </summary>
    private async Task RemoveFromStoredSaveAsync(Guid gameInstanceId, string userId, string itemId)
    {
        var row = await _context.PlayerGameData
            .FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
        var save = ParseOrNull(row?.GameData);
        if (row == null || SaveItems(save) is not JsonArray items) return;

        bool removed = false;
        for (int i = items.Count - 1; i >= 0; i--)
        {
            if (items[i] is JsonObject item && !IsMaterial(item) && ReadString(item["Id"]) == itemId)
            {
                items.RemoveAt(i);
                removed = true;
            }
        }
        if (!removed) return;

        row.GameData = save!.ToJsonString();
        _sessionLog.Log("ITEM-UNSAVED", $"user={userId} item={itemId} realm={gameInstanceId}");
    }

    // -----------------------------------------------------------------
    // The Forge
    // -----------------------------------------------------------------

    /// <summary>
    /// The item as the player holds it, from the ledger (never the client's copy), and whether it is on the
    /// Bazaar. Null when the player holds no such item.
    /// </summary>
    public async Task<(ItemSaveData Item, bool Listed)?> FindAsync(Guid gameInstanceId, string userId, string? itemId)
    {
        if (string.IsNullOrEmpty(itemId)) return null;
        await EnsureAdoptedAsync(gameInstanceId, userId);
        var grant = await _context.ItemGrants.FirstOrDefaultAsync(g =>
            g.GameInstanceId == gameInstanceId && g.UserId == userId && g.ItemId == itemId);
        var item = grant == null ? null : JsonSerializer.Deserialize<ItemSaveData>(grant.ItemJson);
        return item == null ? null : (item, grant!.ListingId != null);
    }

    /// <summary>
    /// A forged item: the grant becomes what it is now, and so does the stored save's copy (whoever wears it
    /// keeps it on), so server-side power counts the change at once. Leaves both for the caller to commit.
    /// </summary>
    public async Task ReplaceAsync(Guid gameInstanceId, string userId, ItemSaveData item, string source)
    {
        var grants = await _context.ItemGrants.Where(g =>
            g.GameInstanceId == gameInstanceId && g.UserId == userId && g.ItemId == item.Id && g.ListingId == null).ToListAsync();
        string json = Canonical(item);
        foreach (var grant in grants)
        {
            grant.ItemJson = json;
            grant.Source = Trim(source);
        }
        if (grants.Count > 0) Note(gameInstanceId, item.Id, userId, KindOfForge(source), source);

        var row = await _context.PlayerGameData.FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
        var save = ParseOrNull(row?.GameData);
        if (row != null && SaveItems(save) is JsonArray items)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] is not JsonObject old || IsMaterial(old) || ReadString(old["Id"]) != item.Id) continue;
                var now = JsonNode.Parse(json) as JsonObject ?? new JsonObject();
                if (old[EquippedField] is { } wearer) now[EquippedField] = wearer.DeepClone();
                items[i] = now;
            }
            row.GameData = save!.ToJsonString();
        }
        _sessionLog.Log("ITEM-FORGED", $"user={userId} item={item.Id} realm={gameInstanceId} {source}");
    }

    /// <summary>An item the Forge used up: its grant goes, and it leaves the stored save. Leaves both for the caller to commit.</summary>
    public async Task RevokeAsync(Guid gameInstanceId, string userId, string itemId, string reason)
    {
        // Every grant of it: an adopted item can, rarely, have been recorded twice.
        _context.ItemGrants.RemoveRange(await _context.ItemGrants.Where(g =>
            g.GameInstanceId == gameInstanceId && g.UserId == userId && g.ItemId == itemId && g.ListingId == null).ToListAsync());
        await RemoveFromStoredSaveAsync(gameInstanceId, userId, itemId);
        _sessionLog.Log("ITEM-REVOKED", $"user={userId} item={itemId} realm={gameInstanceId} {reason}");
    }

    /// <summary>A cancelled listing gives the item back to its seller.</summary>
    public async Task ReleaseAsync(Guid gameInstanceId, Guid listingId)
    {
        var grant = await _context.ItemGrants.FirstOrDefaultAsync(g => g.GameInstanceId == gameInstanceId && g.ListingId == listingId);
        if (grant == null) return;
        grant.ListingId = null;
        await _context.SaveChangesAsync();
    }

    /// <summary>
    /// A sale moves the grant to the buyer, whose next save may then carry the item. The Bazaar is
    /// cross-world, so the grant also moves into the realm the buyer paid from
    /// (<paramref name="buyerRealm"/>; the seller's own realm when null). An item id is unique only
    /// within a realm, so one that is already taken there is given a fresh id. Returns the item as
    /// the buyer now holds it, or null when the listing holds nothing.
    /// </summary>
    public async Task<string?> TransferAsync(Guid gameInstanceId, Guid listingId, string buyerId, Guid? buyerRealm = null)
    {
        var grant = await _context.ItemGrants.FirstOrDefaultAsync(g => g.GameInstanceId == gameInstanceId && g.ListingId == listingId);
        if (grant == null) return null;

        Guid destination = buyerRealm ?? gameInstanceId;
        await EnsureAdoptedAsync(destination, buyerId);

        if (destination != gameInstanceId &&
            await _context.ItemGrants.AnyAsync(g => g.GameInstanceId == destination && g.ItemId == grant.ItemId))
        {
            string fresh = Guid.NewGuid().ToString();
            if (JsonNode.Parse(grant.ItemJson) is JsonObject item)
            {
                item["Id"] = fresh;
                grant.ItemJson = item.ToJsonString();
            }
            // Its story goes with it, under the id it has now.
            foreach (var row in await _context.ItemHistories.Where(h => h.GameInstanceId == gameInstanceId && h.ItemId == grant.ItemId).ToListAsync())
            {
                row.ItemId = fresh;
                row.GameInstanceId = destination;
            }
            grant.ItemId = fresh;
        }
        else if (destination != gameInstanceId)
        {
            foreach (var row in await _context.ItemHistories.Where(h => h.GameInstanceId == gameInstanceId && h.ItemId == grant.ItemId).ToListAsync())
                row.GameInstanceId = destination;
        }

        string seller = grant.UserId;
        _sessionLog.Log("ITEM-SOLD", $"item={grant.ItemId} from={grant.UserId} to={buyerId} listing={listingId} realm={destination}");
        grant.GameInstanceId = destination;
        grant.UserId = buyerId;
        grant.ListingId = null;
        grant.Locked = false;
        Note(destination, grant.ItemId, seller, ItemHistoryKinds.Sold, $"bazaar listing={listingId}");
        Note(destination, grant.ItemId, buyerId, ItemHistoryKinds.Bought, $"bazaar listing={listingId}", at: DateTime.UtcNow.AddMilliseconds(1));
        grant.Source = Trim($"bazaar listing={listingId}");
        await _context.SaveChangesAsync();
        return grant.ItemJson;
    }

    /// <summary>What a player holds, for a client that wants to rebuild its inventory from the truth.</summary>
    public async Task<List<ItemGrant>> HeldAsync(Guid gameInstanceId, string userId) =>
        await _context.ItemGrants
            .Where(g => g.GameInstanceId == gameInstanceId && g.UserId == userId && g.ListingId == null)
            .ToListAsync();

    // -----------------------------------------------------------------
    // JSON
    // -----------------------------------------------------------------

    /// <summary>
    /// The save's inventory. The client writes it as a top-level <c>InventoryItems</c> array
    /// (<c>UserSaveData</c>); <c>ItemInventory.Items</c> is read too, as an older shape.
    /// </summary>
    public static JsonArray? SaveItems(JsonNode? save)
    {
        if (save is not JsonObject root) return null;
        if (root["InventoryItems"] is JsonArray items) return items;
        return root["ItemInventory"] is JsonObject inventory ? inventory["Items"] as JsonArray : null;
    }

    private static IEnumerable<JsonObject> EquipmentIn(JsonNode? save)
    {
        if (SaveItems(save) is not JsonArray items)
            yield break;
        foreach (var node in items)
            if (node is JsonObject item && !IsMaterial(item))
                yield return item;
    }

    /// <summary>The item as the ledger keeps it: everything but who wears it.</summary>
    public static string Canonical(ItemSaveData item) =>
        Without(JsonSerializer.SerializeToNode(item) as JsonObject ?? new JsonObject(), EquippedField).ToJsonString();

    /// <summary>
    /// A saved item in the ledger's one form: read as <c>ItemSaveData</c> and written back, so the
    /// same item compares equal whichever serializer wrote it. Falls back to the raw JSON for an item
    /// that does not read as one.
    /// </summary>
    private static string Canonical(JsonObject item)
    {
        try
        {
            var data = item.Deserialize<ItemSaveData>();
            if (data != null) return Canonical(data);
        }
        catch (JsonException) { }
        catch (InvalidOperationException) { }
        return Without(item, EquippedField).ToJsonString();
    }

    private static JsonObject Without(JsonObject item, string field)
    {
        var copy = (JsonObject)item.DeepClone();
        copy.Remove(field);
        return copy;
    }

    private static bool IsMaterial(JsonObject item)
    {
        var type = item["ItemType"];
        return type is JsonValue value && value.TryGetValue<int>(out var t) && t == MaterialItemType;
    }

    private static string? ReadString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;

    private static JsonNode? ParseOrNull(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonNode.Parse(json); }
        catch (JsonException) { return null; }
    }

    private static string Trim(string? s, int max = 200) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s.Substring(0, max);
}
