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

/// <summary>
/// A player's road in the Riftborn's world (riftborn-world §5, 2.35.0): its number (0 until the first STEP THROUGH), the season,
/// and its six regions from the rim in.
/// </summary>
public record RiftbornRoadDto(int Road, int Season, List<RiftbornRoadRegionDto> Regions);

/// <summary>
/// One region of a road as this player has it: open or not, its places free this refill (bit n is place n, the seat 0), how many
/// steps stronger it stands, which refill it is in, when its lord first and last fell, when it fills again, and each place's level.
/// </summary>
public record RiftbornRoadRegionDto(int Region, string RegionId, bool Open, int Freed, int Step, int Refill, DateTime? FirstFreedAt,
    DateTime? LordFellAt, DateTime? RefillsAt, List<int> Levels);

/// <summary>Combat Debug: one region of your road: what is free, its step, and whether it fills again at the next look.</summary>
public record RiftbornRoadDebugRequest(int Region, int Freed, int Step, bool RefillNow);

/// <summary>Combat Debug: how many of the trial's fights this player has won at the gate.</summary>
public record RiftbornGateDebugRequest(int Won);

/// <summary>
/// The Riftborn's star map (riftborn-world §5, next-direction #20): who walks which road and how far, for the whole realm. Others'
/// steps, losses, drops and refills are their own and are not sent. <paramref name="MyRoad"/>: 0 until yours is given.
/// </summary>
public record RiftbornStarDto(int Season, int MyRoad, List<RiftbornStarTravellerDto> Travellers, List<RiftbornStarRegionDto> Regions);

/// <summary>
/// A player who has a road: where their banner stands (<paramref name="Reached"/>, the furthest region open to them) and which
/// regions they have freed at least once (<paramref name="FirstFreed"/>, bit n-1 for region n).
/// </summary>
public record RiftbornStarTravellerDto(string UserId, string Name, int Road, int Reached, int FirstFreed);

/// <summary>A region someone has freed: who, in the order they first freed it.</summary>
public record RiftbornStarRegionDto(int Road, int Region, List<string> FreedBy);

/// <summary>The hub's "RiftbornStarChanged": someone's banner moved (or a road was given, or a player left). Read the star again.</summary>
public record RiftbornStarChangedDto(int Season);

/// <summary>
/// The Sovereign Beyond (<paramref name="First"/>), and its Echo as the whole realm sees it (riftborn-world §9, next-direction #22).
/// <paramref name="Number"/>: the Echo's waking this season, 0 while it sleeps. <paramref name="NextAt"/>: when it next wakes, or goes on
/// if it still stands; null when the season has none left, or before the Sovereign has fallen. <paramref name="Chests"/>: yours from its
/// falls, still shut.
/// </summary>
public record RiftbornSovereignDto(int Season, int Number, long Pool, long Left, DateTime? WokeAt, DateTime? NextAt, DateTime? FellAt,
    SovereignPartDto Mine, List<SovereignChestDto> Chests, SovereignFirstDto First);

/// <summary>
/// The Sovereign itself (worlds-story §4.4). <paramref name="MayFight"/>: this player's road is finished and they have not felled it.
/// <paramref name="FelledAt"/>: when they did. <paramref name="RealmAt"/> and <paramref name="RealmBy"/>: the realm's first win.
/// </summary>
public record SovereignFirstDto(bool MayFight, DateTime? FelledAt, DateTime? RealmAt, string? RealmBy);

/// <summary>
/// A player's part in the waking. <paramref name="MayFight"/>: they have finished their road. <paramref name="AllAgainAt"/>: when
/// they have three attempts again, null while none is spent. <paramref name="WeekAmount"/> of <paramref name="WeekMost"/>: what counts
/// toward the most one player can do in a week of it.
/// </summary>
public record SovereignPartDto(bool MayFight, int AttemptsLeft, DateTime? AllAgainAt, long Amount, long WeekAmount, long WeekMost, int Attempts);

public record SovereignChestDto(int Number, Enums.ItemRarityTypes Rarity, long Amount);

/// <summary>How far an attempt has come: its damage so far. <paramref name="Final"/>: it is over.</summary>
public record SovereignReportRequest(Guid RunId, long Total, bool Final = false);

/// <summary>
/// What the server has of an attempt (<paramref name="Accepted"/>), whether it is over and the Rift Shards it paid, the realm's pool
/// now, and this player's part. <paramref name="Chest"/>: what its fall gave them, if it has fallen.
/// </summary>
public record SovereignReportResponse(long Accepted, bool Closed, int Shards, int Number, long Pool, long Left, DateTime? FellAt,
    SovereignPartDto Mine, Enums.ItemRarityTypes? Chest);

/// <summary>A chest from its fall, opened: its pieces, the leg armour among them by id when it held one.</summary>
public record SovereignChestResponse(Enums.ItemRarityTypes Rarity, List<StateManagement.Models.ItemSaveData> Items, string? InfluenceItemId);

/// <summary>The hub's "RiftbornSovereignChanged": the Echo woke, was hurt, went on or fell, or the Sovereign itself was felled (<paramref name="Felled"/>); and the realm's level cap, which that lifts.</summary>
public record RiftbornSovereignChangedDto(int Season, int Number, long Pool, long Left, DateTime? FellAt, long LevelCap, Guid Realm, bool Felled = false);

/// <summary>Debug: <paramref name="Action"/> is felled (you fell the Sovereign), unfelled (nobody has), wake, left (to <paramref name="Left"/>), attempts (all again) or week (the Echo's next day comes).</summary>
public record SovereignDebugRequest(string Action, long Left = 0);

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

/// <summary>Debug: the road tier (5 to 7) whose lords' influence to grant (riftborn-world §8).</summary>
public record RiftbornInfluenceDebugRequest(int Tier);
