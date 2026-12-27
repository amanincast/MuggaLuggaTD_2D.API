using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// How far one player has held the Ash Line in one season of a realm (design furnace §8, §10, Unity repo). Past seasons are kept for the
/// all-time board, so whatever is about this season asks for the realm's season number. Leaving a realm takes this season's.
/// </summary>
public class FurnaceBest
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The realm; null once it is deleted, as its boards outlive it. <see cref="RealmName"/> keeps what it was called.</summary>
    public Guid? GameInstanceId { get; set; }

    [ForeignKey(nameof(GameInstanceId))]
    public GameInstance? GameInstance { get; set; }

    [MaxLength(64)]
    public string? RealmName { get; set; }

    [Required]
    public string UserId { get; set; } = string.Empty;

    [ForeignKey(nameof(UserId))]
    public ApplicationUser User { get; set; } = null!;

    public int SeasonNumber { get; set; }

    /// <summary>The deepest wave held, and when: the earlier ranks higher on a tie.</summary>
    public int Deepest { get; set; }
    public DateTime? DeepestAt { get; set; }

    /// <summary>The highest checkpoint reached: a run may begin at any up to it.</summary>
    public int Checkpoint { get; set; }

    /// <summary>When <c>FurnaceRules.SecondLookWave</c> was first held: the Furnace looks different on this player's map from then on.</summary>
    public DateTime? SecondLookAt { get; set; }

    /// <summary>When the season's first Furnace unique fell (furnace F9): until then it is certain.</summary>
    public DateTime? FirstUniqueAt { get; set; }
}
