namespace MuggaLuggaTD_2D.API.DTOs;

/// <summary>One other world as one player sees it (design earth-kingdom §2): its key ("earth") and whether it is open to them.</summary>
public record OtherWorldDto(string World, bool Unlocked, DateTime? UnlockedAt, string? EnvoyRegionId = null);

/// <summary>Every other world, in order (<c>OtherWorldRules.All</c>).</summary>
public record OtherWorldsResponse(List<OtherWorldDto> Worlds);
