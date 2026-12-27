using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// One run of the Furnace (design furnace §6, Unity repo): paid a stretch of ten waves at a time, as each is held. A player has one open in
/// a realm. Written only by <see cref="Services.FurnaceService"/>, in the realm's turn. Gone at the season's end.
/// </summary>
public class FurnaceRun : IRevisioned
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

    /// <summary>The company that fights it. No foreign key: it may be disbanded since.</summary>
    public Guid PartyId { get; set; }

    /// <summary>Who went in, as <c>MarchingArmy.WriteIds</c>.</summary>
    public string HeroesJson { get; set; } = "[]";

    public int SeasonNumber { get; set; }

    /// <summary>The UTC day it began: which day's paid runs it counts to.</summary>
    public DateTime Day { get; set; }

    /// <summary>The checkpoint it began at; 0 for the beginning.</summary>
    public int StartWave { get; set; }

    /// <summary>The last wave taken so far: the start, until the first stretch.</summary>
    public int HeldWave { get; set; }

    /// <summary>Whether it is one of the day's paid runs: settled when its first wave is taken.</summary>
    public bool Paid { get; set; }

    /// <summary>What was last asked of it ("checkpoint:20") and the answer given, for a reply that was lost.</summary>
    [MaxLength(32)]
    public string? LastAsked { get; set; }
    public string? LastAnswerJson { get; set; }

    public DateTime StartedAt { get; set; } = DateTime.UtcNow;

    /// <summary>When a wave was last taken: the next stretch is timed from here, and so is the silence that ends a run.</summary>
    public DateTime? LastHeldAt { get; set; }

    public DateTime? EndedAt { get; set; }

    /// <summary>Raised on every update; two racing writes cannot both land.</summary>
    [ConcurrencyCheck]
    public long Revision { get; set; }
}
