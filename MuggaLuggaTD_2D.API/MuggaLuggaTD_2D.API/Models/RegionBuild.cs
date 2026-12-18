using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// What stands in one region of a bases realm (docs/design/bases.md §8, Unity repo): one row per region that has ever been
/// built on. Written only under the realm's lock, with the map, whose <c>Built</c> is worked out from it
/// (<see cref="Services.RegionBuildService"/>).
/// </summary>
public class RegionBuild : IRevisioned
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    public Guid GameInstanceId { get; set; }

    [ForeignKey(nameof(GameInstanceId))]
    public GameInstance GameInstance { get; set; } = null!;

    [Required]
    [MaxLength(32)]
    public string RegionId { get; set; } = string.Empty;

    /// <summary>Whose pieces they are, and who paid for them. They end with that player's hold on the land.</summary>
    [Required]
    [MaxLength(450)]
    public string OwnerUserId { get; set; } = string.Empty;

    /// <summary>
    /// The seed of the region it was built on. Region ids repeat every season, so a row left by a server that doesn't know
    /// this table would otherwise stand on another season's land; one that doesn't match counts as nothing.
    /// </summary>
    public int RegionSeed { get; set; }

    /// <summary>The pieces, as a versioned document (<see cref="Services.RegionBuildDocument"/>).</summary>
    [Column(TypeName = "jsonb")]
    public string Document { get; set; } = "{}";

    /// <summary>When the sweep should next show the realm its rating: now, after a change, or when a raise is done. Null: nothing to show.</summary>
    public DateTime? ShowAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Raised on every update; two racing writes cannot both land (Hardening 4).</summary>
    [ConcurrencyCheck]
    public long Revision { get; set; }
}
