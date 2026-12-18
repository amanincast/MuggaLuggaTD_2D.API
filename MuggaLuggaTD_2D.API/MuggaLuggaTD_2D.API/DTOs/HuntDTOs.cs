using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.DTOs;

/// <summary>Takes or drops a hunt (bases B3b).</summary>
public record HuntOrderRequest(int Slot, string? SiteId, string SharedContractVersion);

/// <summary>
/// A player's three hunts in a region, sent only to them, or (no region) every hunt of theirs in the realm. <c>ServerNow</c> lets
/// the client count down refills.
/// </summary>
public record HuntBoardResponse(string? RegionId, List<HuntDto> Hunts, DateTime ServerNow);

/// <summary>
/// One slot. <c>State</c>: 0 refilling (no place, <c>RefillAt</c> set), 1 offered, 2 open. <c>Difficulty</c>: 0 easy, 1 at the
/// land's level, 2 hard. <c>Kind</c> is the place's <see cref="LocationType"/>.
/// </summary>
public record HuntDto(string RegionId, int Slot, int Difficulty, int State, string? SiteId, int Kind, int Level, int Tier, DateTime? RefillAt)
{
    public static HuntDto Of(RegionHunt row, SiteSpec? place) => new(
        row.RegionId, row.Slot, row.Slot, (int)row.State, row.SiteId, place == null ? -1 : (int)place.Type, row.Level, row.Tier, row.RefillAt);
}
