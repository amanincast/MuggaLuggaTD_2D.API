using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>One line of an item's story, as the item card shows it (design 18a).</summary>
public record ItemStoryEntry(string Kind, DateTime At, string? SiteId, string? Company, string Detail);

/// <summary>
/// The item's story (<see cref="ItemHistory"/>) and its lock (<see cref="ItemGrant.Locked"/>), design 18a and 18e.
/// </summary>
public partial class ItemLedgerService
{
    private static readonly Regex RunIdIn = new(@"run=([0-9a-fA-F-]{36})", RegexOptions.Compiled);

    // -----------------------------------------------------------------
    // History
    // -----------------------------------------------------------------

    /// <summary>What kind of arrival a grant's source is.</summary>
    public static string KindOfSource(string? source)
    {
        var s = source ?? "";
        if (s.StartsWith("debug", StringComparison.Ordinal)) return ItemHistoryKinds.Granted;
        if (s.StartsWith("starter", StringComparison.Ordinal)) return ItemHistoryKinds.Starter;
        if (s.StartsWith("bazaar", StringComparison.Ordinal)) return ItemHistoryKinds.Bought;
        if (s.StartsWith("adopted", StringComparison.Ordinal) || s.StartsWith("forge", StringComparison.Ordinal)) return ItemHistoryKinds.Held;
        if (RunIdIn.IsMatch(s) || s.StartsWith("auto", StringComparison.Ordinal)) return ItemHistoryKinds.Dropped;
        return ItemHistoryKinds.Reward;   // quest, first-steps chest, realm-goal, rift, season, trial
    }

    /// <summary>What a Forge change is, from its ledger source ("forge temper IV->V").</summary>
    public static string KindOfForge(string? source)
    {
        var s = source ?? "";
        if (s.StartsWith("forge temper", StringComparison.Ordinal)) return ItemHistoryKinds.Tempered;
        if (s.StartsWith("forge ascend", StringComparison.Ordinal)) return ItemHistoryKinds.Ascended;
        if (s.StartsWith("forge imbue", StringComparison.Ordinal)) return ItemHistoryKinds.Imbued;
        if (s.StartsWith("forge reforge", StringComparison.Ordinal)) return ItemHistoryKinds.Reforged;
        if (s.StartsWith("forge overtemper", StringComparison.Ordinal)) return ItemHistoryKinds.Overtempered;
        if (s.StartsWith("forge rekindle", StringComparison.Ordinal)) return ItemHistoryKinds.Rekindled;
        return ItemHistoryKinds.Granted;
    }

    /// <summary>Where a grant came from: the site its run was fought at, and the company that fought it (by name now).</summary>
    private async Task<(string? SiteId, string? Company)> OriginOfAsync(Guid realm, string userId, string? source)
    {
        var match = RunIdIn.Match(source ?? "");
        if (!match.Success || !Guid.TryParse(match.Groups[1].Value, out var runId)) return (null, null);

        var run = await _context.PveRuns.Where(r => r.Id == runId)
            .Select(r => new { r.LocationId, r.FighterIdsJson }).FirstOrDefaultAsync();
        if (run == null) return (null, null);

        string? site = string.IsNullOrEmpty(run.LocationId) ? null : Trim(run.LocationId, 64);
        var fighters = ReadIds(run.FighterIdsJson);
        if (fighters.Count == 0) return (site, null);

        var parties = await _context.PlayerParties.Where(p => p.GameInstanceId == realm && p.UserId == userId)
            .Select(p => new { p.Name, p.CharacterIdsJson, p.SortOrder }).ToListAsync();
        // The company most of the fighters stand in: the one that fought it.
        var company = parties
            .Select(p => (p.Name, p.SortOrder, Count: ReadIds(p.CharacterIdsJson).Count(fighters.Contains)))
            .Where(p => p.Count > 0)
            .OrderByDescending(p => p.Count).ThenBy(p => p.SortOrder)
            .Select(p => p.Name)
            .FirstOrDefault();
        return (site, string.IsNullOrWhiteSpace(company) ? null : Trim(company, 64));
    }

    private static HashSet<string> ReadIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new HashSet<string>();
        try
        {
            return new HashSet<string>(JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>(), StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new HashSet<string>();
        }
    }

    /// <summary>Adds a line to an item's story. Leaves it for the caller to commit.</summary>
    private void Note(Guid realm, string itemId, string userId, string kind, string? detail,
        string? siteId = null, string? company = null, DateTime? at = null)
    {
        _context.ItemHistories.Add(new ItemHistory
        {
            GameInstanceId = realm,
            ItemId = itemId,
            UserId = userId,
            At = at ?? DateTime.UtcNow,
            Kind = kind,
            SiteId = siteId,
            Company = company,
            Detail = Trim(detail ?? ""),
        });
    }

    /// <summary>
    /// An item's story, oldest first, for the player who holds it (null when they don't). Rows written since the history
    /// began; when none records how it arrived, its ledger row stands in ("dropped at … on …", or "held since …").
    /// </summary>
    public async Task<List<ItemStoryEntry>?> StoryAsync(Guid realm, string userId, string itemId)
    {
        var grant = await _context.ItemGrants.AsNoTracking()
            .FirstOrDefaultAsync(g => g.GameInstanceId == realm && g.UserId == userId && g.ItemId == itemId);
        if (grant == null) return null;

        var rows = await _context.ItemHistories.AsNoTracking()
            .Where(h => h.GameInstanceId == realm && h.ItemId == itemId)
            .OrderBy(h => h.At)
            .ToListAsync();
        var story = rows.Select(h => new ItemStoryEntry(h.Kind, h.At, h.SiteId, h.Company, h.Detail)).ToList();

        bool arrival = rows.Any(h => IsArrival(h.Kind));
        if (!arrival)
        {
            string kind = KindOfSource(grant.Source);
            var (site, _) = kind == ItemHistoryKinds.Dropped ? await OriginOfAsync(realm, userId, grant.Source) : (null, null);
            // The company is not named for an old drop: who stands in which company has moved on since.
            story.Insert(0, new ItemStoryEntry(kind, grant.GrantedAt, site, null, grant.Source));
        }
        return story;
    }

    private static bool IsArrival(string kind) =>
        kind is ItemHistoryKinds.Dropped or ItemHistoryKinds.Reward or ItemHistoryKinds.Starter
            or ItemHistoryKinds.Bought or ItemHistoryKinds.Granted or ItemHistoryKinds.Held;

    // -----------------------------------------------------------------
    // Lock
    // -----------------------------------------------------------------

    /// <summary>The ids of the pieces this player has locked.</summary>
    public Task<List<string>> LockedIdsAsync(Guid realm, string userId) =>
        _context.ItemGrants.Where(g => g.GameInstanceId == realm && g.UserId == userId && g.Locked && g.ListingId == null)
            .Select(g => g.ItemId).ToListAsync();

    /// <summary>Whether this player's piece is locked.</summary>
    public Task<bool> IsLockedAsync(Guid realm, string userId, string? itemId) =>
        string.IsNullOrEmpty(itemId)
            ? Task.FromResult(false)
            : _context.ItemGrants.AnyAsync(g => g.GameInstanceId == realm && g.UserId == userId && g.ItemId == itemId && g.Locked);

    /// <summary>Locks or unlocks a piece the player holds. False when they don't hold it (or it is on the Bazaar).</summary>
    public async Task<bool> SetLockedAsync(Guid realm, string userId, string itemId, bool locked)
    {
        await EnsureAdoptedAsync(realm, userId);
        var grants = await _context.ItemGrants.Where(g =>
            g.GameInstanceId == realm && g.UserId == userId && g.ItemId == itemId && g.ListingId == null).ToListAsync();
        if (grants.Count == 0) return false;
        foreach (var grant in grants) grant.Locked = locked;
        await _context.SaveChangesAsync();
        _sessionLog.Log("ITEM-LOCK", $"user={userId} item={itemId} realm={realm} locked={locked}");
        return true;
    }

    /// <summary>The refusal every action that would spend a locked piece gives.</summary>
    public const string LockedRefusal = "It is locked. Unlock it first.";
}
