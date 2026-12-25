namespace MuggaLuggaTD_2D.API.DTOs;

/// <summary>
/// One player's line in the running table.
///
/// <para>The breakdown travels with the total on purpose: a player who is behind should be able to
/// see <i>where</i> they are behind, because the three sources are played differently. Holding is
/// earned by taking and keeping ground, clearing by fighting, raiding by contesting - and the last
/// two are the ways back for someone with little territory left.</para>
/// </summary>
public record SeasonStandingEntry(
    int Rank,
    string UserId,
    string DisplayName,
    double TotalPoints,
    double HoldingPoints,
    double ClearingPoints,
    double RaidingPoints,
    /// <summary>What their current holdings are earning per hour, right now.</summary>
    double PointsPerHour,
    int RegionsHeld,
    /// <summary>Seasons this player has won, anywhere: the crown beside their name. Factions have none.</summary>
    int Crowns = 0,
    /// <summary>Great Rifts this player sealed this season: the Rift Warden mark (Invasions row 6).</summary>
    int Wardens = 0,
    /// <summary>The chapters of the season's road this player has finished here (long road §7), by the record; 0 for factions.</summary>
    int Chapter = 0,
    /// <summary>The road's title beside the name (long road §5.3, chapter X), or null.</summary>
    string? Title = null
);

/// <summary>The table, plus the clock it is being played against.</summary>
public record SeasonStandingsResponse(
    Guid GameInstanceId,
    int SeasonNumber,
    DateTime SeasonStartedAt,
    DateTime SeasonEndsAt,
    int SeasonLengthDays,
    IReadOnlyList<SeasonStandingEntry> Standings,
    /// <summary>This season ends in a full reset: what the game says will last depends on it.</summary>
    bool FullReset = false
);

/// <summary>
/// Where a player finished a season that has already closed. The record the carry-over will be
/// built on - see <c>docs/design/seasons-and-scoring.md</c> §5.
/// </summary>
public record SeasonResultEntry(
    int SeasonNumber,
    int Rank,
    string UserId,
    string DisplayName,
    double TotalPoints,
    double HoldingPoints,
    double ClearingPoints,
    double RaidingPoints,
    int RegionsHeld,
    DateTime SeasonStartedAt,
    DateTime SeasonEndedAt,
    /// <summary>The realm's name, for a history spanning several of them.</summary>
    string? RealmName,
    /// <summary>Seasons this player has won, anywhere. Factions have none.</summary>
    int Crowns = 0
)
{
    // For the Chronicles and the leaderboards (Leaderboards spec). Zero on a faction's row.

    /// <summary>Points per hour over the season: what the rate boards rank.</summary>
    public double AverageRate { get; init; }

    /// <summary>This season was won, and contested.</summary>
    public bool Crowned { get; init; }

    /// <summary>Whether it counts on the rate boards.</summary>
    public bool Qualifies { get; init; }

    /// <summary>Why it does not count, in the player's words; null when it does (or for a season closed before this was kept).</summary>
    public string? WhyNotRanked { get; init; }

    /// <summary>How many were ranked, factions included ("3rd of 7").</summary>
    public int PlayersInSeason { get; init; }

    /// <summary>The chest the finish earned.</summary>
    public Enums.ItemRarityTypes? Chest { get; init; }

    /// <summary>The month it counts in, yyyymm.</summary>
    public int EndedMonth { get; init; }

    /// <summary>The realm, or null once it is deleted.</summary>
    public Guid? GameInstanceId { get; init; }

    /// <summary>The deepest checkpoint of the delve that season (earth-kingdom #6), kept by the Chronicles; 0 for none.</summary>
    public int DelveDepth { get; init; }

    /// <summary>How far the season's road went (long road §7): chapters finished by the close; null when not known (older rows).</summary>
    public int? RoadChapter { get; init; }

    /// <summary>Regions of their road beyond the gate freed that season, 0 to 6; null when they never stepped through, or not known.</summary>
    public int? RiftbornRoad { get; init; }

    /// <summary>The Echo's falls they had a part in that season; null when it never woke there, or not known.</summary>
    public int? SovereignFalls { get; init; }

    /// <summary>The Underworld's regions they freed that season, 0 to 6; null when they never went down, or not known.</summary>
    public int? UnderworldRoad { get; init; }

    /// <summary>The worlds whose last lord they felled or helped fell, and those whose lord fell in the realm, by <c>OtherWorldRules.Key</c>; null when not known.</summary>
    public string? LordsFelled { get; init; }
    public string? RealmLords { get; init; }

    /// <summary>The keepsake: the player's strongest hero at the close, in words. Only ever sent to that player.</summary>
    public string? BestHero { get; init; }

    /// <summary>And their best piece of gear.</summary>
    public string? BestPiece { get; init; }
}

/// <summary>
/// A season that has closed, as its end page shows it (<c>docs/design/season-end.md</c> §5): the final
/// table, players and factions together, and the asking player's own finish and chest.
/// </summary>
public record SeasonEndedResponse(
    Guid GameInstanceId,
    int SeasonNumber,
    DateTime SeasonStartedAt,
    DateTime SeasonEndedAt,
    IReadOnlyList<SeasonResultEntry> FinalTable,
    /// <summary>The asking player's row; null if they had none in that season.</summary>
    SeasonResultEntry? Mine,
    /// <summary>The chest their finish earned ("Rare"), or null for none.</summary>
    string? ChestRarity,
    bool ChestOpened,
    /// <summary>What the chest held, once opened.</summary>
    string? ChestItemName,
    /// <summary>Whether they had already seen this page before this reply.</summary>
    bool Seen,
    /// <summary>Its close reset the players: the page has a second leaf while the season it began is played.</summary>
    bool FullReset = false
);

/// <summary>A season chest, opened: the piece it held, already granted.</summary>
public record SeasonChestResponse(int SeasonNumber, string Rarity, StateManagement.Models.ItemSaveData Item);

/// <summary>
/// Broadcast when a season closes. Carries the final table, because the moment a realm resets is
/// exactly the moment a player wants to know how it went - and the world they were looking at has
/// just been replaced underneath them.
/// </summary>
public record SeasonEndedNotification(
    Guid GameInstanceId,
    int ClosedSeasonNumber,
    int NewSeasonNumber,
    DateTime ClosedAt,
    IReadOnlyList<SeasonResultEntry> FinalStandings
);
