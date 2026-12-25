using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// One region of the Underworld as one player has it this season (design underworld §6, Unity repo): what they have freed in this refill,
/// how strong it stands, and when its Great Gate last broke. The land is the same for everyone; only this is theirs. Made by the first
/// begin there, their own or beside a friend (<see cref="Services.UnderworldService.HasGone"/>), never by a read, and settled when someone looks (<see cref="Services.UnderworldService.Settle"/>).
/// </summary>
public class UnderworldRegion : IRevisioned
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    public Guid GameInstanceId { get; set; }

    [ForeignKey(nameof(GameInstanceId))]
    public GameInstance GameInstance { get; set; } = null!;

    public int SeasonNumber { get; set; }

    [Required]
    [MaxLength(450)]
    public string UserId { get; set; } = string.Empty;

    /// <summary>1 to 6, from the top down.</summary>
    public int Region { get; set; }

    /// <summary>How many times it has filled again: a run of an earlier refill pays nothing.</summary>
    public int Refill { get; set; }

    /// <summary>The places free in this refill: bit n is place n, the Great Gate bit 0.</summary>
    public int Freed { get; set; }

    /// <summary>How many steps stronger it stands (0 to <c>PathRules.MaxStep</c>).</summary>
    public int Step { get; set; }

    /// <summary>Losses at each place before the region was first freed, four bits a place (<c>PathRules.LossesAt</c>).</summary>
    public int Losses { get; set; }

    /// <summary>What each place still held will drop, rolled at a begin and kept until it is won or lost: place to plan.</summary>
    public string? DropsJson { get; set; }

    /// <summary>
    /// Each fight's one roll for a rarity above Legendary: "refill:place" to the piece, or to null when it missed; "refill:place:s5" is the same roll as a friend's fight from step 5 reads it. Kept through losses, which clear <see cref="DropsJson"/>: rolled again there, it could be fished for by losing.
    /// </summary>
    public string? TopDropsJson { get; set; }

    /// <summary>When its Great Gate first broke: the next region opens then, and the easing stops.</summary>
    public DateTime? FirstFreedAt { get; set; }

    /// <summary>When its Great Gate last broke; it fills again <c>PathRules.RefillAfter</c> later. Null while it stands.</summary>
    public DateTime? GateBrokeAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Raised on every update; two racing writes cannot both land.</summary>
    [ConcurrencyCheck]
    public long Revision { get; set; }
}
