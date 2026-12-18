using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// One player's season at the Riftborn's world (design riftborn-world, Unity repo; next-direction #18): the trial at its gate.
/// Made by the first begin there, never by a read: no row means nothing won. Written only under the realm's lock, deleted at
/// every season's close and on leaving the realm (<see cref="Services.RiftbornWorldService"/>).
/// </summary>
public class RiftbornTraveller : IRevisioned
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    public Guid GameInstanceId { get; set; }

    [ForeignKey(nameof(GameInstanceId))]
    public GameInstance GameInstance { get; set; } = null!;

    /// <summary>Every read asks for it: a row left by a server that doesn't know this table must not count in a later season.</summary>
    public int SeasonNumber { get; set; }

    [Required]
    [MaxLength(450)]
    public string UserId { get; set; } = string.Empty;

    /// <summary>The trial's fights won at the gate itself: bit n is place n. Wins at a Great Rift are read from its site clears.</summary>
    public int GateWon { get; set; }

    /// <summary>
    /// What each place not yet won will drop, rolled at the first try and kept, so starting over can't fish for better
    /// (§6.4): place to plan. One that can't be read is rolled again.
    /// </summary>
    public string? GateDropsJson { get; set; }

    /// <summary>The road (1 to 6) given at the first STEP THROUGH, the one fewest had; 0 until then (next-direction #19).</summary>
    public int Road { get; set; }

    public DateTime? RoadGivenAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Raised on every update; two racing writes cannot both land (Hardening 4).</summary>
    [ConcurrencyCheck]
    public long Revision { get; set; }
}
