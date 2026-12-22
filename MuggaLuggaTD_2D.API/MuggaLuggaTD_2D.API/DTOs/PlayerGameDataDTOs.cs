using System.ComponentModel.DataAnnotations;

namespace MuggaLuggaTD_2D.API.DTOs;

public record SavePlayerGameDataRequest(
    [Required] object GameData
);

public record PlayerGameDataResponse(
    Guid Id,
    Guid GameInstanceId,
    string UserId,
    object GameData,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    /// <summary>The realm's season, which the game names in every request it makes after this (SeasonBellFilter).</summary>
    int Season,
    /// <summary>The highest level a hero may reach in the realm now (RealmLevels).</summary>
    long LevelCap
);

public record PlayerGameDataListResponse(
    IEnumerable<PlayerGameDataSummary> PlayerData
);

public record PlayerGameDataSummary(
    Guid Id,
    Guid GameInstanceId,
    string UserId,
    DateTime CreatedAt,
    DateTime UpdatedAt
);
