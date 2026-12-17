using System.Globalization;

namespace MuggaLuggaTD_2D.API.Services;

public enum LevelCheck
{
    /// <summary>A hero above what its player has been paid is put down to it.</summary>
    Enforce = 0,

    /// <summary>It is only logged. What to set if the check is ever found to be wrong: no build is needed.</summary>
    LogOnly,

    Off
}

/// <summary>
/// The season settings ("Season" in the configuration; season-reset.md §7, Unity repo).
/// </summary>
/// <param name="FullResetFrom">A season that ends on or after this moment (UTC) resets its players in full; one that ends
/// before it, or with no date set, only raises a new map.</param>
public sealed record SeasonSettings(DateTime? FullResetFrom = null, LevelCheck CheckLevels = LevelCheck.Enforce)
{
    public bool ResetsInFull(DateTime seasonEndedAt) => FullResetFrom is { } from && seasonEndedAt >= from;

    /// <summary>Throws on a date or a word it cannot read: guessing at either would clear progress, or not, against what was meant.</summary>
    public static SeasonSettings From(IConfiguration configuration)
    {
        string? date = configuration["Season:FullResetFrom"], check = configuration["Season:CheckLevels"];
        DateTime? from = null;
        if (!string.IsNullOrWhiteSpace(date))
            from = DateTime.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at)
                ? at
                : throw new InvalidOperationException($"Season:FullResetFrom is not a date: '{date}'. Use 2027-01-31 or 2027-01-31T18:00Z.");
        var level = LevelCheck.Enforce;
        if (!string.IsNullOrWhiteSpace(check) && !(Enum.TryParse(check, true, out level) && Enum.IsDefined(level)))
            throw new InvalidOperationException($"Season:CheckLevels is '{check}'. Use Enforce, LogOnly or Off.");
        return new SeasonSettings(from, level);
    }
}
