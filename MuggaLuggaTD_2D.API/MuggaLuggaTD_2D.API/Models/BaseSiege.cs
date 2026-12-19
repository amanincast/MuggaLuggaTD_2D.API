using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>How a siege in a bases realm stands. The numbers are stored and the live one is in the indexes' filters: never renumber.</summary>
public enum BaseSiegeState
{
    /// <summary>Being fought. The only one that isn't over.</summary>
    Live = 0,

    /// <summary>The Keep fell.</summary>
    Won = 1,

    /// <summary>The attackers fell, left or ran out of time.</summary>
    Held = 2,

    /// <summary>Nobody said how it went: held, and nothing broke.</summary>
    Lapsed = 3,

    /// <summary>The land was lost another way meanwhile: nobody's doing, and paid back.</summary>
    CalledOff = 4
}

/// <summary>
/// One siege between players in a bases realm (bases B10a, docs/design/bases.md §6 and §8, Unity repo): who, what it cost, what was frozen as it
/// began, and how it ended. Written only under the realm's lock (<see cref="Services.BaseSiegeService"/>). A row that is over is kept for the
/// season: the land's shield and "one region in 8 hours" are read from it. Today's sieges are <see cref="Siege"/>.
/// </summary>
public class BaseSiege : IRevisioned
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    public Guid GameInstanceId { get; set; }

    [ForeignKey(nameof(GameInstanceId))]
    public GameInstance GameInstance { get; set; } = null!;

    public int SeasonNumber { get; set; }

    [Required]
    [MaxLength(32)]
    public string RegionId { get; set; } = string.Empty;

    /// <summary>The region's seed: ids repeat every season.</summary>
    public int RegionSeed { get; set; }

    /// <summary>No foreign keys: one player's account going must not take the other's shield with it.</summary>
    [Required]
    [MaxLength(450)]
    public string AttackerUserId { get; set; } = string.Empty;

    [Required]
    [MaxLength(450)]
    public string DefenderUserId { get; set; } = string.Empty;

    public Guid CompanyId { get; set; }

    /// <summary>The heroes who went, a JSON list of ids.</summary>
    [Required]
    public string HeroIdsJson { get; set; } = "[]";

    public BaseSiegeState State { get; set; } = BaseSiegeState.Live;

    public DateTime BeganAt { get; set; }

    /// <summary>Unheard of by then, it has lapsed.</summary>
    public DateTime HoldEndsAt { get; set; }

    public DateTime? ResolvedAt { get; set; }

    /// <summary>The land's defence and the attackers' power as it began, worked out by the server.</summary>
    public long Strength { get; set; }
    public double Power { get; set; }

    /// <summary>What was really paid.</summary>
    public long PriceGold { get; set; }

    [Required]
    [Column(TypeName = "jsonb")]
    public string PriceGoods { get; set; } = "{}";

    /// <summary>Called off and not paid back yet. Cleared as it is paid.</summary>
    public bool RefundDue { get; set; }

    /// <summary>The begin's own number, from the game: sent again, it is the same siege.</summary>
    [MaxLength(64)]
    public string? RequestId { get; set; }

    /// <summary>What the fight stands on (<see cref="Services.FrozenBase"/>). Only its attacker is ever sent it.</summary>
    [Required]
    [Column(TypeName = "jsonb")]
    public string Frozen { get; set; } = "{}";

    /// <summary>The pieces believed broken, in the order they fell: a JSON list of ids.</summary>
    [Required]
    public string BrokenPieceIds { get; set; } = "[]";

    /// <summary>The report both sides read, filled by bases B10b.</summary>
    [Column(TypeName = "jsonb")]
    public string? ReportJson { get; set; }

    /// <summary>The season points it paid, filled by bases B10b: once a day for the same two players.</summary>
    public int? AttackerPoints { get; set; }
    public int? DefenderPoints { get; set; }

    /// <summary>Until when the land is left alone for having held; null when it got no shield.</summary>
    public DateTime? ShieldUntil { get; set; }

    [ConcurrencyCheck]
    public long Revision { get; set; }
}

/// <summary>A hero who besieged, and until when they besiege no more: kept by hero, so regrouping a company changes nothing.</summary>
public class BaseSiegeHero : IRevisioned
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    public Guid GameInstanceId { get; set; }

    [ForeignKey(nameof(GameInstanceId))]
    public GameInstance GameInstance { get; set; } = null!;

    [Required]
    [MaxLength(450)]
    public string UserId { get; set; } = string.Empty;

    [Required]
    [MaxLength(64)]
    public string HeroId { get; set; } = string.Empty;

    /// <summary>The siege they rest from: called off, their rest goes with it.</summary>
    public Guid SiegeId { get; set; }

    [ForeignKey(nameof(SiegeId))]
    public BaseSiege Siege { get; set; } = null!;

    public DateTime RestsUntil { get; set; }

    [ConcurrencyCheck]
    public long Revision { get; set; }
}
