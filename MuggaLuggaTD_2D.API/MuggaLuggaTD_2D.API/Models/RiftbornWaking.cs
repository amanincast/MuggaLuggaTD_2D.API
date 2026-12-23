using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Enums;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// One waking of the Sovereign's Echo in a realm (design riftborn-world §9, Unity repo; next-direction #22): the one pool the
/// whole realm takes down, stamped with when it was due. The first is due 18 hours after the realm's first win over the Sovereign
/// itself (<see cref="LordFall"/>; worlds-story §4.4), each later one as long after its own last fall, and each is made when somebody looks (<see cref="Services.SovereignService"/>): nothing ticks. Written only in the realm's
/// turn. Deleted at every season's close; every read asks for the season, as a server that doesn't know this table leaves rows.
/// </summary>
public class RiftbornWaking : IRevisioned
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    public Guid GameInstanceId { get; set; }

    [ForeignKey(nameof(GameInstanceId))]
    public GameInstance GameInstance { get; set; } = null!;

    public int SeasonNumber { get; set; }

    /// <summary>1 for the season's first. Each stands stronger in its fight than the last (<c>SovereignRules.StrengthOf</c>).</summary>
    public int Number { get; set; }

    /// <summary>How many players its pool was set for. It can shrink as players leave, and never grows.</summary>
    public int PlayersCounted { get; set; }

    /// <summary>
    /// Who they were: everyone in the realm when it woke (<see cref="Services.SovereignService"/>). One of them who leaves the realm
    /// takes their part of the pool with them; one who was never counted takes nothing.
    /// </summary>
    public string CountedJson { get; set; } = "{}";

    /// <summary>The damage the realm must do it.</summary>
    public long Pool { get; set; }

    /// <summary>What is left of the pool. It never heals.</summary>
    public long Left { get; set; }

    public DateTime WokeAt { get; set; }

    /// <summary>How many times it stood a whole week and went on (§9.1): everyone's most starts again with each.</summary>
    public int Weeks { get; set; }

    public DateTime? FellAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Raised on every update; two racing writes cannot both land (Hardening 4).</summary>
    [ConcurrencyCheck]
    public long Revision { get; set; }
}

/// <summary>
/// One player's part in a waking: what they took off it, and the chest its fall gave them. Kept when they leave the realm, as
/// their damage stays done; gone with the waking at the season's close, a chest still shut too.
/// </summary>
public class RiftbornShare : IRevisioned
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    public Guid WakingId { get; set; }

    [ForeignKey(nameof(WakingId))]
    public RiftbornWaking Waking { get; set; } = null!;

    [Required]
    [MaxLength(450)]
    public string UserId { get; set; } = string.Empty;

    /// <summary>All the damage they did it, over every week it stood.</summary>
    public long Amount { get; set; }

    /// <summary>The week (<see cref="RiftbornWaking.Weeks"/>) that <see cref="WeekAmount"/> was done in: one of an earlier week counts for nothing.</summary>
    public int Week { get; set; }

    /// <summary>What counts toward the most one player can do in a week.</summary>
    public long WeekAmount { get; set; }

    public int Attempts { get; set; }

    /// <summary>Set when it falls: the best piece of their chest. Null while it stands, and for who did nothing.</summary>
    public ItemRarityTypes? ChestRarity { get; set; }

    /// <summary>Whether that chest holds the Sovereign's leg armour, decided at the fall.</summary>
    public bool HoldsInfluence { get; set; }

    public DateTime? ChestOpenedAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Raised on every update; two racing writes cannot both land (Hardening 4).</summary>
    [ConcurrencyCheck]
    public long Revision { get; set; }
}

/// <summary>
/// One attempt at the Sovereign, spent as it begins (§9.2, §9.4). The client says how far it has come and the server keeps what
/// it believes; the last report closes it, or the server does when its time is up.
/// </summary>
public class RiftbornAttempt : IRevisioned
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    public Guid WakingId { get; set; }

    [ForeignKey(nameof(WakingId))]
    public RiftbornWaking Waking { get; set; } = null!;

    /// <summary>The waking's realm. No foreign key of its own: it goes with the waking.</summary>
    public Guid GameInstanceId { get; set; }

    [Required]
    [MaxLength(450)]
    public string UserId { get; set; } = string.Empty;

    /// <summary>The run it was begun as (<see cref="PveRun"/>). No foreign key: a run may be cleaned up first.</summary>
    public Guid RunId { get; set; }

    /// <summary>By the server's clock.</summary>
    public DateTime BeganAt { get; set; }

    /// <summary>When the first report came in: from then on a begin sent again is not answered with this attempt.</summary>
    public DateTime? ReportedAt { get; set; }

    public DateTime? ClosedAt { get; set; }

    /// <summary>The damage accepted so far. It only rises.</summary>
    public long Total { get; set; }

    /// <summary>The Rift Shards it paid as it closed.</summary>
    public int Shards { get; set; }

    /// <summary>Raised on every update; two racing writes cannot both land (Hardening 4).</summary>
    [ConcurrencyCheck]
    public long Revision { get; set; }
}
