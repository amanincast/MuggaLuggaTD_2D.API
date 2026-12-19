using MuggaLuggaTD.Shared.World;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// Which of a player's champions may actually march, and what they are worth.
///
/// <para>Raids and sieges both take a list of character ids from the client, and both must refuse to
/// believe it: a champion the player does not own, one stationed in a garrison, one held prisoner, or
/// one already committed to a siege cannot march. One implementation, so the two actions cannot come
/// to disagree about who is free.</para>
/// </summary>
public static class MarchingArmy
{
    public record Muster(List<string> CharacterIds, double Power, UserSaveData? Save);

    /// <summary>
    /// Filters <paramref name="requestedIds"/> down to the champions this player may field, and prices
    /// what is left from the persisted roster.
    /// </summary>
    public static async Task<Muster> MusterAsync(
        ApplicationDbContext context,
        IGameContentProvider content,
        ILogger logger,
        Guid gameInstanceId,
        string userId,
        JsonNode? world,
        IEnumerable<string>? requestedIds,
        bool onAGarrison = false,
        bool bloodiedToo = false)
    {
        var save = await LoadPlayerSaveAsync(context, logger, gameInstanceId, userId);

        var owned = save?.Characters?
            .Where(c => c?.Id != null).Select(c => c.Id).ToHashSet(StringComparer.Ordinal)
            ?? new HashSet<string>(StringComparer.Ordinal);

        var committed = WorldRegionBlob.CollectCommittedCharacterIds(world, userId);
        committed.UnionWith(await SiegeLockedIdsAsync(context, gameInstanceId, userId));
        // A company beyond the map is out of reach of everything at home (design earth-kingdom §2).
        committed.UnionWith(await PartyService.AbroadIdsAsync(context, gameInstanceId, userId));
        // A Bloodied champion may march on a raid or a siege the player chose, at a quarter less; nobody
        // steers a garrison, so it takes none of them (BloodiedRules). A guarding company defends with everyone it has
        // (bases B3d, bloodiedToo), at that same quarter less.
        var bloodied = (await AutoFightService.BloodiedAsync(context, gameInstanceId, userId, DateTime.UtcNow)).Keys
            .ToHashSet(StringComparer.Ordinal);
        if (onAGarrison && !bloodiedToo) committed.UnionWith(bloodied);

        var marching = (requestedIds ?? Enumerable.Empty<string>())
            .Where(id => !string.IsNullOrEmpty(id) && owned.Contains(id) && !committed.Contains(id))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        double power = marching.Count == 0
            ? 0
            : PartyPowerCalculator.CalculatePartyPower(save, marching, content.AbilityTemplates, content.Signatures, onAGarrison);

        var fit = marching.Where(id => !bloodied.Contains(id)).ToList();
        if (fit.Count < marching.Count)
        {
            double withoutThem = fit.Count == 0
                ? 0
                : PartyPowerCalculator.CalculatePartyPower(save, fit, content.AbilityTemplates, content.Signatures, onAGarrison);
            power = BloodiedRules.Weaken(power, withoutThem);
        }

        return new Muster(marching, power, save);
    }

    /// <summary>
    /// The power of the company that guards a region of a bases realm (bases B3d): its garrison, wherever in it they are, the Bloodied among
    /// them worth a quarter less. Null when nobody guards it.
    /// </summary>
    public static async Task<double?> GuardPowerAsync(ApplicationDbContext context, IGameContentProvider content, ILogger logger,
        Guid gameInstanceId, WorldRegionData region, JsonNode? world)
    {
        if (!Guid.TryParse(region.GuardId, out var guardId)) return null;
        var company = await context.PlayerParties.AsNoTracking().FirstOrDefaultAsync(p => p.Id == guardId && p.UserId == region.OwnerUserId);
        return company == null ? 0 : (await MusterAsync(context, content, logger, gameInstanceId, company.UserId, world,
            ReadIds(company.CharacterIdsJson), onAGarrison: true, bloodiedToo: true)).Power;
    }

    /// <summary>
    /// Champions locked into a live siege this player has declared. Declaring commits the army for
    /// as long as the siege runs (siege.md §3): they cannot raid, garrison or run dungeons.
    /// </summary>
    public static async Task<HashSet<string>> SiegeLockedIdsAsync(
        ApplicationDbContext context, Guid gameInstanceId, string userId)
    {
        var armies = await context.Sieges
            .Where(s => s.GameInstanceId == gameInstanceId && s.AttackerUserId == userId
                        && (s.State == SiegeState.Mustering || s.State == SiegeState.Assault))
            .Select(s => s.ArmyCharacterIdsJson)
            .ToListAsync();

        var locked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var json in armies)
            locked.UnionWith(ReadIds(json));
        // In a bases realm, while the fight is on (bases B10a).
        foreach (var json in await context.BaseSieges
                     .Where(s => s.GameInstanceId == gameInstanceId && s.AttackerUserId == userId && s.State == BaseSiegeState.Live)
                     .Select(s => s.HeroIdsJson).ToListAsync())
            locked.UnionWith(ReadIds(json));

        return locked;
    }

    public static List<string> ReadIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<string>();

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
        }
        catch (System.Text.Json.JsonException)
        {
            return new List<string>();
        }
    }

    public static string WriteIds(IEnumerable<string> ids)
        => System.Text.Json.JsonSerializer.Serialize(ids.ToList());

    /// <summary>
    /// This player's persisted roster in this realm. Public because every server-side decision about
    /// which characters a player may commit — marching, garrisoning, ransoming — has to be made against
    /// the same saved roster rather than against whatever the request claimed.
    /// </summary>
    public static async Task<UserSaveData?> LoadPlayerSaveAsync(
        ApplicationDbContext context, ILogger? logger, Guid gameInstanceId, string userId)
    {
        var row = await context.PlayerGameData
            .FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);

        return row == null ? null : ReadSave(row, logger);
    }

    /// <summary>The roster and inventory in a stored save, or null when it cannot be read.</summary>
    public static UserSaveData? ReadSave(PlayerGameData row, ILogger? logger)
    {
        try
        {
            // Parsed with Newtonsoft because the client wrote it with Newtonsoft: System.Text.Json
            // disagrees about values this format legitimately contains (e.g. `50.0` for a long field).
            return Newtonsoft.Json.JsonConvert.DeserializeObject<UserSaveData>(row.GameData);
        }
        catch (Newtonsoft.Json.JsonException ex)
        {
            logger?.LogWarning(ex, "Could not read player save for {UserId} in instance {Instance}.", row.UserId, row.GameInstanceId);
            return null;
        }
    }

    /// <summary>The level of the player's best hero in a realm, from their stored save; 1 when there is none to read.</summary>
    public static async Task<int> HighestHeroLevelAsync(ApplicationDbContext context, Guid realm, string userId, ILogger? logger = null)
    {
        var save = await LoadPlayerSaveAsync(context, logger, realm, userId);
        return save?.Characters?.Where(c => c != null).Select(c => (int)Math.Max(1, c.Level)).DefaultIfEmpty(1).Max() ?? 1;
    }
}
