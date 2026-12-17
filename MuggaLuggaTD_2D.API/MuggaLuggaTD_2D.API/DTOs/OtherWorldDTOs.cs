namespace MuggaLuggaTD_2D.API.DTOs;

/// <summary>
/// One other world as one player sees it (design earth-kingdom §2): its key ("earth") and whether it is open to them.
/// <paramref name="Gate"/>: the Riftborn's, whether or not it is open; null for any other world.
/// </summary>
public record OtherWorldDto(string World, bool Unlocked, DateTime? UnlockedAt, string? EnvoyRegionId = null, RiftbornGateDto? Gate = null);

/// <summary>
/// The Riftborn's gate (riftborn-world §4.2, 2.34.0): whether the realm has opened it this season, who did, when and where,
/// what its trial is drawn from (<c>RiftbornWorldRules.GateKey</c>: land, people and modifiers follow from it), and which of
/// its places this player has won, as bits.
/// </summary>
public record RiftbornGateDto(bool Open, string? OpenedBy, DateTime? OpenedAt, string? RegionId, string Key, int Won);

/// <summary>Combat Debug: how many of the trial's fights this player has won at the gate.</summary>
public record RiftbornGateDebugRequest(int Won);

/// <summary>Every other world, in order (<c>OtherWorldRules.All</c>).</summary>
public record OtherWorldsResponse(List<OtherWorldDto> Worlds);

/// <summary>
/// The delve as the Shaft shows it (design earth-kingdom §5.4, queue #3): whether the land is open to this player, the
/// deepest checkpoint they have reached this season, the realm's deepest, and the season (which orders the modifiers:
/// <c>DelveRules.Modifiers</c>).
/// </summary>
/// <summary>What the Shaft shows. <paramref name="Realm"/>: the realm's deepest this season, best first (the top ten; earth-kingdom #6).</summary>
public record DelveStateDto(bool Unlocked, int Deepest, int RealmDeepest, int Season, List<DelverDto>? Realm = null);

/// <summary>One delver on the realm's list: a name, a depth, and whether it is the asker.</summary>
public record DelverDto(string Name, int Deepest, bool Mine);

/// <summary>Combat Debug: set this player's deepest checkpoint.</summary>
public record DelveDebugRequest(int Deepest);
