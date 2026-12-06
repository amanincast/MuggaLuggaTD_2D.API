using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// How deep one player has gone in the Earth Kingdom's delve this season, in one realm (design earth-kingdom §5.2, Unity
/// repo; queue earth-kingdom #3). One row per player per realm. <see cref="Deepest"/> is the deepest checkpoint reached:
/// a leg may start from any checkpoint up to it. The leg in progress is an ordinary <see cref="PveRun"/> at
/// <c>world:earth:{depth}</c>.
///
/// <para><b>Wiped at the season's end</b> (<c>DelveService.ResetRealmAsync</c>); the unlock (<see cref="PlayerOtherWorld"/>)
/// is kept. Written only by the server.</para>
/// </summary>
public class PlayerDelve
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

    /// <summary>The deepest checkpoint reached this season (0: only the gate).</summary>
    public int Deepest { get; set; }

    /// <summary>When <see cref="Deepest"/> was reached: the board's tie-break (the first there ranks higher).</summary>
    public DateTime? DeepestAt { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
