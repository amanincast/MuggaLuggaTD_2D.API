using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// Who holds a region, as the siege rows write it: a player's id, or a faction's name behind <see cref="FactionService.WarLogPrefix"/> (B11).
/// A faction is no user: it has no score, purse, companies or letters, so ask <see cref="IsPlayer"/> before giving a holder any.
/// </summary>
public static class LandHolder
{
    /// <summary>Null for land nobody holds.</summary>
    public static string? Of(WorldRegionData region) =>
        !string.IsNullOrEmpty(region.OwnerUserId) ? region.OwnerUserId
        : FactionStrengthRules.IsFaction(region.Faction) ? FactionService.WarLogPrefix + region.Faction : null;

    public static bool IsPlayer(string? holder) => !string.IsNullOrEmpty(holder) && FactionOf(holder) == FactionId.None;

    public static FactionId FactionOf(string? holder) =>
        holder?.StartsWith(FactionService.WarLogPrefix, StringComparison.Ordinal) == true
        && Enum.TryParse<FactionId>(holder[FactionService.WarLogPrefix.Length..], out var faction) && FactionCatalog.Has(faction) ? faction : FactionId.None;
}
