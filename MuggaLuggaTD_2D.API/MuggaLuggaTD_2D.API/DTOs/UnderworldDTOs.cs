using MuggaLuggaTD.Shared.Gameplay;

namespace MuggaLuggaTD_2D.API.DTOs;

/// <summary>
/// The Underworld as one player sees it (design underworld §5, §6, Unity repo; 2.78.0): whether it is open to the realm, since when and by
/// whom; their own way down; and where everyone stands. Shut, the lists are empty. <paramref name="LordFelledAt"/> is the player's own
/// win over the Lord of Death, <paramref name="LordFirstFell"/> the realm's first.
/// </summary>
public record UnderworldDto(bool Open, DateTime? OpenedAt, string? OpenedBy, int Season, int Reached, DateTime? LordFelledAt,
    UnderworldLordFellDto? LordFirstFell, List<UnderworldRegionDto> Regions, List<UnderworldBannerDto> Banners);

public record UnderworldLordFellDto(string? Name, DateTime At);

/// <summary>
/// One region as this player has it: open or not, its places free this refill (bit n is place n, the Great Gate 0), its steps, which refill
/// it is in, when its Great Gate first and last broke, when it fills again, and each place's level, gates and rules.
/// </summary>
public record UnderworldRegionDto(int Region, string RegionId, bool Open, int Freed, int Step, int Refill, DateTime? FirstFreedAt,
    DateTime? GateBrokeAt, DateTime? RefillsAt, List<UnderworldPlaceDto> Places);

public record UnderworldPlaceDto(int Level, int Gates, List<GateRule> Rules);

/// <summary>A player's banner: the deepest region they have reached, and whether they have felled the Lord of Death.</summary>
public record UnderworldBannerDto(string UserId, string? Name, int Region, bool FelledLord);

/// <summary>
/// A gate fight as it was begun: the region's own level and empower at its step (eased or not), how many gates stand and what rules they
/// follow, and the key its people are drawn from. Its land follows from <see cref="RegionId"/>, the realm and <see cref="Season"/>
/// (<c>UnderworldRules.Land</c>).
/// </summary>
public record UnderworldEncounterDto(string SiteId, string RegionId, int Season, int Region, int Place, int Level, int Tier, int Empower, int Step,
    int Eased, int Gates, List<GateRule> Rules, string Key);

/// <summary>
/// A place of the Underworld won: what is free in its region now (bits), whether that was its Great Gate, whether the next region opened, and
/// when this one fills again. What else it brought: the keeper's influenced piece and the first freeing's chest (ids of pieces in the
/// claim's Items) and season points. <paramref name="LordFirst"/>: the Lord of Death fell, and whether it was the realm's first; null otherwise.
/// </summary>
public record UnderworldWinDto(int Region, int Place, int Freed, bool GateBroke, bool NextOpened, DateTime? RefillsAt,
    string? InfluenceItemId = null, List<string>? ChestItemIds = null, double FirstFreedPoints = 0, bool? LordFirst = null);

/// <summary>The realm's Underworld moved: a banner went deeper, or the Lord of Death fell. Each client reads its own view again.</summary>
public record UnderworldChangedDto(Guid GameInstanceId, int Season, long LevelCap, bool LordFell = false);

/// <summary>Combat Debug: one region of your way down: what is free, its step, and whether it fills again at the next look.</summary>
public record UnderworldDebugRequest(int Region, int Freed, int Step, bool RefillNow);
