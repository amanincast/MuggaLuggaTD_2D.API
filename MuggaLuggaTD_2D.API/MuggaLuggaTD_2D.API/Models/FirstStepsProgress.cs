using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// One player's First Steps on one world (design 12c): which of the six they have done, and whether
/// they have opened the Rare chest for doing all of them.
///
/// <para>Per world, not per account (Mike, 2026-10-01): a veteran starting a new world earns the
/// same chest a newcomer does. The steps are recorded where they happen (a hire, a march, a cleared
/// dungeon, a garrison), so the chest cannot be talked out of the server.</para>
/// </summary>
public class FirstStepsProgress : IRevisioned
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

    /// <summary>
    /// The steps done, comma-separated: the Guided Path's (<see cref="GuidedPathRules.Steps"/>) and First Steps' older
    /// keys. Widened from 200 for the path's eighteen.
    /// </summary>
    [MaxLength(500)]
    public string Done { get; set; } = string.Empty;

    /// <summary>When the chest was opened; null until then. One chest per player per world.</summary>
    public DateTime? ChestOpenedAt { get; set; }

    /// <summary>
    /// Chapter 3's named region (<see cref="GuidedPathRules.PickTarget"/>): chosen once and kept while it stays wild and
    /// unclaimed by anyone else. Null until chapter 3 can name one.
    /// </summary>
    [MaxLength(64)]
    public string? TargetRegionId { get; set; }

    /// <summary>
    /// The long road's record, comma-separated (<see cref="RoadRules"/>): steps done, chapters paid, and the regions that count
    /// though they are lost. As long as it needs to be, since a column too short would lose a step without a word.
    /// </summary>
    public string Road { get; set; } = string.Empty;

    /// <summary>The chapters finished before this player began here (<see cref="GuidedPathRules.Facts.ChaptersBefore"/>), settled when the row is made.</summary>
    public int ChaptersBefore { get; set; }

    /// <summary>
    /// They played before the long road came: nothing is hidden from them (<see cref="RoadRules.IsHidden"/>). The database's own
    /// default is true, for the rows that stood then and those an older server makes; this code always writes it.
    /// </summary>
    public bool KeepsAll { get; set; }

    /// <summary>Where the Warlord of the Marches is camped (<see cref="MarchesRules"/>); null before he comes and once he has fallen.</summary>
    [MaxLength(64)]
    public string? MarchesRegionId { get; set; }

    /// <summary>The fights begun against him. Every one before the win was lost or given up, and from the third he eases.</summary>
    public int MarchesTries { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Raised on every save (<see cref="IRevisioned"/>): a chapter's reward is written down before it is granted, so of
    /// two reads racing to grant it, the second finds the row changed and grants nothing.
    /// </summary>
    [ConcurrencyCheck]
    public long Revision { get; set; }

    [NotMapped]
    public IReadOnlyList<string> DoneSteps =>
        Done.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    [NotMapped]
    public IReadOnlyList<string> RoadKeys =>
        Road.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
