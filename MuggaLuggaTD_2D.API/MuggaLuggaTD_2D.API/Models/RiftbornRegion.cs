using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// One region of one player's road in the Riftborn's world (design riftborn-world §6, Unity repo; next-direction #19): what
/// they have freed there in this refill, how strong it stands, and when its lord last fell. Made by the first begin there,
/// never by a read. Its refill is settled when someone looks: nothing ticks (<see cref="Services.RiftbornWorldService.Settle"/>).
/// Deleted with its traveller (season close, leaving the realm).
/// </summary>
public class RiftbornRegion : IRevisioned
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    public Guid TravellerId { get; set; }

    [ForeignKey(nameof(TravellerId))]
    public RiftbornTraveller Traveller { get; set; } = null!;

    /// <summary>1 to 6, from the rim in. The road is the traveller's.</summary>
    public int Region { get; set; }

    /// <summary>How many times it has filled again since it was first held: a run of an earlier refill pays nothing.</summary>
    public int Refill { get; set; }

    /// <summary>The places free in this refill: bit n is place n, the lord's seat bit 0.</summary>
    public int Freed { get; set; }

    /// <summary>How many steps stronger it stands (0 to <c>RiftbornWorldRules.MaxStep</c>).</summary>
    public int Step { get; set; }

    /// <summary>Losses at each place before the region was first freed, four bits a place (<c>RiftbornWorldRules.LossesAt</c>).</summary>
    public int Losses { get; set; }

    /// <summary>What each place still held will drop, rolled at its first begin in this refill and kept until it is won: place to plan.</summary>
    public string? DropsJson { get; set; }

    /// <summary>
    /// The one roll a fight for the world's own rarity (worlds-story §6.1, Unity repo): "refill:place" to the piece it gives, or to null when
    /// it missed; a friend who helped has their own, at "refill:place:user". Made at the first begin in a refill and kept through losses and a
    /// step down, which clear <see cref="DropsJson"/>: rolled again there, it could be fished for by losing.
    /// </summary>
    public string? TopDropsJson { get; set; }

    /// <summary>When its lord first fell: the next region of the road opens then, and the easing stops.</summary>
    public DateTime? FirstFreedAt { get; set; }

    /// <summary>When its lord last fell; it fills again <c>RiftbornWorldRules.RefillAfter</c> later. Null while he stands.</summary>
    public DateTime? LordFellAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Raised on every update; two racing writes cannot both land (Hardening 4).</summary>
    [ConcurrencyCheck]
    public long Revision { get; set; }
}
