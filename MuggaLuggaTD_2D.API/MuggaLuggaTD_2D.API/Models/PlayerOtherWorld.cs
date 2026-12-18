using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// That one player has opened one other world in one realm (design earth-kingdom §2, Unity repo): the Earth Kingdom
/// after the Deep Envoy's quest. One row per player per world per realm.
///
/// <para><b>Cleared at every season's end</b> (Mike, 2026-12-18, replacing his 2026-12-06 call to keep it): a world is
/// earned again each season. It names no region, so the new map does not orphan it. Written only by the server.</para>
/// </summary>
public class PlayerOtherWorld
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

    /// <summary>The world's key (<c>OtherWorldRules.Key</c>): "earth".</summary>
    [Required]
    [MaxLength(32)]
    public string World { get; set; } = string.Empty;

    public DateTime UnlockedAt { get; set; } = DateTime.UtcNow;
}
