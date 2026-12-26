using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// How high one player's Workshop has raised one piece of the Furnace (design furnace §5, Unity repo), for Cinders. Of one season: a row
/// from another counts as rank 0 and is written over.
/// </summary>
public class WorkshopRank : IRevisioned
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

    public FurnacePiece Piece { get; set; }

    public int Rank { get; set; }

    public int SeasonNumber { get; set; }

    /// <summary>Raised on every update; two racing writes cannot both land.</summary>
    [ConcurrencyCheck]
    public long Revision { get; set; }
}
