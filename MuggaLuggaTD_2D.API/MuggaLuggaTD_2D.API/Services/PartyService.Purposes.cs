using System.Globalization;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// What a company was sent for (company command, part B): the fight its march is for, kept until it goes in or is
/// given another order, so the client can say "it has reached the rift" however long after, and on whatever screen.
///
/// <para><b>A purpose allows nothing.</b> Every check a fight's begin makes is made again when the company goes in.
/// What is checked here is only that it names something at the march's end, so a note can't be stored that
/// means nothing.</para>
/// </summary>
public partial class PartyService
{
    /// <summary>The longest purpose kept: room for any of the ids it may be.</summary>
    public const int MaxPurposeLength = 96;

    /// <summary>
    /// Why a march to <paramref name="toSiteId"/> can't be for <paramref name="purpose"/>, or null if it can (or there is
    /// none). Allowed: the destination itself; a rift in its region; a map of this player's that points into it; a wanted
    /// champion. A champion walks from region to region, so where it stands now says nothing of where it will be on
    /// arrival: the client offers the fight only if it is there. A horde fight is its site's, and so goes by the site.
    /// </summary>
    private async Task<string?> WhyNotPurposeAsync(Guid gameInstanceId, string userId, string? purpose, string toSiteId)
    {
        const string nothing = "What that company was sent for is not there.";
        if (string.IsNullOrEmpty(purpose)) return null;
        if (purpose.Length > MaxPurposeLength) return nothing;
        if (string.Equals(purpose, toSiteId, StringComparison.Ordinal)) return null;

        string? regionId = SiteSpec.RegionIdOf(toSiteId);
        if (RiftRules.TryParseSiteId(purpose, out var rift, out _))
            return Guid.TryParse(rift, out var riftId)
                   && await _context.Rifts.AsNoTracking().AnyAsync(r => r.Id == riftId && r.GameInstanceId == gameInstanceId && r.RegionId == regionId)
                ? null : nothing;
        if (TreasureMapRules.TryParseSiteId(purpose, out var mapId))
            return await _context.TreasureMaps.AsNoTracking().AnyAsync(m =>
                m.Id == mapId && m.GameInstanceId == gameInstanceId && m.UserId == userId && m.OpenedAt == null && m.RegionId == regionId)
                ? null : nothing;
        // Only the id the game itself writes: "bounty:+5" would parse, and match nothing afterwards.
        if (BountyRules.TryParseSiteId(purpose, out var slot) && slot >= 0
            && string.Equals(purpose, BountyRules.SitePrefix + slot.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
            return null;
        return nothing;
    }

    private static void SetPurpose(PlayerParty party, string purpose, DateTime now)
    {
        party.PurposeSiteId = purpose;
        party.PurposeAt = now;
    }

    /// <summary>Forgets what it was sent for: it has gone in, or been told otherwise. Saving is the caller's.</summary>
    internal static void ClearPurpose(PlayerParty party)
    {
        party.PurposeSiteId = null;
        party.PurposeAt = null;
    }
}
