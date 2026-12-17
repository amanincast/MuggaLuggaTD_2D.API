using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Data;

/// <summary>
/// A row a season's close replaces or keeps for the next one: a player's save, their companies and the realm's map
/// (season-reset.md §5, Unity repo). <see cref="Season"/> is a concurrency token raised by every close, so a request
/// that read the row before the bell and writes it after matches nothing and fails with
/// <see cref="SeasonTurnedException"/>, instead of putting last season back.
/// </summary>
public interface ISeasoned
{
    Guid GameInstanceId { get; }

    /// <summary>The season its realm's last close began, or 0 before the first. Not "the realm's season": ask the realm for that.</summary>
    int Season { get; set; }
}

/// <summary>
/// What the request read belongs to a season that has ended meanwhile. Answered as a 409 by
/// <see cref="SeasonBellFilter"/>, and the game enters the realm again. Deliberately not a
/// <see cref="DbUpdateConcurrencyException"/>: <see cref="Concurrency.RetryAsync{T}"/> would reload the row and put
/// the old answer onto the new season.
/// </summary>
public sealed class SeasonTurnedException(Guid gameInstanceId, Exception? inner = null)
    : Exception($"A new season has begun in realm {gameInstanceId}; this write belongs to the one before.", inner)
{
    public Guid GameInstanceId { get; } = gameInstanceId;
}

public static class Seasons
{
    /// <summary>
    /// Whether a map about to be saved was made in another season than the one it replaces. A request works on the map it
    /// read, then may read the row again and write over it: the row's token is then the new one, and only the map's seed
    /// still tells. A map in a format no longer played may be made anew within its season, and a close raises
    /// <see cref="ISeasoned.Season"/>. The formats are not compared with each other: a realm of bases (5) may be followed
    /// by one without (4).
    /// </summary>
    public static bool IsAnotherSeasonsMap(EntityEntry<WorldViewGameData> entry)
    {
        if (entry.State != EntityState.Modified) return false;
        if (entry.Property(w => w.Season).IsModified || !entry.Property(w => w.GameData).IsModified) return false;

        var was = Head(entry.Property(w => w.GameData).OriginalValue);
        var now = Head(entry.Property(w => w.GameData).CurrentValue);
        return was.Seed is int before && now.Seed is int after && before != after && was.Format >= WorldRegionBlob.CurrentFormatVersion;
    }

    /// <summary>A map's seed and format, read without building the whole document: it is asked at every write of one.</summary>
    internal static (int? Seed, int Format) Head(string? map)
    {
        int? seed = null;
        int format = 0;
        bool formatFound = false;
        if (string.IsNullOrEmpty(map)) return (seed, format);
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(map));
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return (seed, format);
        while ((seed == null || !formatFound) && reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            bool isSeed = reader.ValueTextEquals("WorldSeed"), isFormat = reader.ValueTextEquals("FormatVersion");
            reader.Read();
            if (isSeed && reader.TokenType == JsonTokenType.Number) seed = reader.GetInt32();
            else if (isFormat && reader.TokenType == JsonTokenType.Number) (format, formatFound) = (reader.GetInt32(), true);
            else reader.Skip();
        }
        return (seed, format);
    }

    /// <summary>
    /// Whether the realm's season turned after <paramref name="at"/>: why a run opened then is no longer there. A close
    /// removes every run, so one that loses its row to it would otherwise be told it had been claimed already.
    /// </summary>
    public static Task<bool> TurnedSinceAsync(ApplicationDbContext context, Guid realm, DateTime at) =>
        context.GameInstances.AsNoTracking().AnyAsync(g => g.Id == realm && g.SeasonNumber > 1 && g.SeasonStartedAt > at);
}
