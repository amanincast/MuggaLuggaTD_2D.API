using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace MuggaLuggaTD_2D.API.Models;

public enum GameInstanceAccessType
{
    Public,
    FriendsAndInviteOnly,
    InviteOnly
}

public class GameInstance
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    [MaxLength(100)]
    public string Name { get; set; } = string.Empty;

    [Required]
    public string OwnerId { get; set; } = string.Empty;

    [ForeignKey(nameof(OwnerId))]
    public ApplicationUser Owner { get; set; } = null!;

    public GameInstanceAccessType AccessType { get; set; } = GameInstanceAccessType.Public;

    [Range(1, int.MaxValue)]
    public int Capacity { get; set; } = 10;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// When its founder deleted it (ClickUp 33); null while it stands. Deleting is soft: the realm is hidden from every
    /// list, refused to everyone and skipped by the schedulers, but nothing is removed. See
    /// <see cref="Services.RealmDepartureService"/>.
    /// </summary>
    public DateTime? DeletedAt { get; set; }

    // -----------------------------------------------------------------
    // The season
    // -----------------------------------------------------------------

    /// <summary>
    /// How long a season runs, in days, chosen by whoever created the realm.
    ///
    /// <para>A realm's pace is a property of the group playing it: a weekend group and a month-long
    /// group want different worlds. It is also what gives a realm an ending, which is what makes
    /// winning mean anything — see <c>docs/design/seasons-and-scoring.md</c>.</para>
    /// </summary>
    [Range(MinimumSeasonDays, MaximumSeasonDays)]
    public int SeasonLengthDays { get; set; } = DefaultSeasonDays;

    public const int MinimumSeasonDays = 1;
    public const int MaximumSeasonDays = 180;
    public const int DefaultSeasonDays = 30;

    /// <summary>
    /// When the current season began. Not the instance's creation date, because a realm resets into
    /// a new season rather than ending, and the scoreboard has to start again with it.
    /// </summary>
    public DateTime SeasonStartedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Which season this is. 1 for a fresh realm, incremented on every reset.</summary>
    public int SeasonNumber { get; set; } = 1;

    /// <summary>
    /// The season the realm's last full reset began (season-reset.md, Unity repo), or 0 if it never had one. From then on
    /// its heroes are held to the experience the server paid them, and its older chests give tier 1.
    /// </summary>
    public int FullResetSeason { get; set; }

    /// <summary>
    /// The season from which this realm's drops follow the worlds' rarities (worlds-story §6.2, Unity repo): its first for a new
    /// realm, the next one for a realm whose season was running when they came (set at its close; 0 until then), so nobody's odds
    /// change halfway through a season. Read by <see cref="Services.RealmRarities"/>.
    /// </summary>
    public int WorldRaritiesFromSeason { get; set; } = 1;

    /// <summary>
    /// How many times this season the realm's level cap was lifted (<see cref="Services.RealmLevels"/>), and when each came. All
    /// begin again with a full reset; a season that only raises a new map keeps them, as its heroes keep their levels.
    /// </summary>
    public int LevelLifts { get; set; }

    public DateTime? LevelLift1At { get; set; }

    public DateTime? LevelLift2At { get; set; }

    public DateTime? LevelLift3At { get; set; }

    /// <summary>When the current season closes. Nothing scores past this moment.</summary>
    public DateTime SeasonEndsAt => SeasonStartedAt.AddDays(SeasonLengthDays);

    /// <summary>True once the closing time has passed and the season has not yet been settled.</summary>
    public bool SeasonHasExpired(DateTime utcNow) => utcNow >= SeasonEndsAt;

    // Navigation properties
    public WorldViewGameData? WorldViewGameData { get; set; }
    public ICollection<PlayerGameData> PlayerGameData { get; set; } = new List<PlayerGameData>();
    public ICollection<Alliance> Alliances { get; set; } = new List<Alliance>();
    public ICollection<MarketplaceListing> MarketplaceListings { get; set; } = new List<MarketplaceListing>();
}
