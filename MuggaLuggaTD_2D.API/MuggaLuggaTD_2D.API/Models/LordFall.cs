using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// A world's last lord felled by a player in their own fight, once a season (design worlds-story §4.1, §4.4, Unity repo). The realm's
/// earliest row for a world is what opened the world after it, so whatever asks "has it fallen here" asks these rows and never an
/// Echo's wakings. Written only in the realm's turn; deleted at every season's close.
/// </summary>
public class LordFall
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    public Guid GameInstanceId { get; set; }

    [ForeignKey(nameof(GameInstanceId))]
    public GameInstance GameInstance { get; set; } = null!;

    public int SeasonNumber { get; set; }

    /// <summary>The world whose lord it was (<c>OtherWorldRules.Key</c>): "riftborn" is the Sovereign Beyond.</summary>
    [Required]
    [MaxLength(32)]
    public string World { get; set; } = string.Empty;

    [Required]
    [MaxLength(450)]
    public string UserId { get; set; } = string.Empty;

    public DateTime FellAt { get; set; }

    /// <summary>
    /// The player has left the realm since, and gave this up with everything else they had there: joining again, they may fell the lord
    /// anew. The row stays, because what the realm won stays won.
    /// </summary>
    public bool GivenUp { get; set; }
}
