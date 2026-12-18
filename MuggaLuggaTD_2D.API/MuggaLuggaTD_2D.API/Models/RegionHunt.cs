using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>Where a hunt slot stands. Stored: append, never renumber.</summary>
public enum HuntState
{
    /// <summary>Emptied: <see cref="RegionHunt.SiteId"/> is null and the slot fills again at <see cref="RegionHunt.RefillAt"/>.</summary>
    Refilling = 0,

    /// <summary>The village offers it: <see cref="RegionHunt.SiteId"/> is the place it would open.</summary>
    Offered = 1,

    /// <summary>Taken: its place stands open to this player alone until cleared.</summary>
    Open = 2
}

/// <summary>
/// One of a player's three hunt slots in a region of a bases realm (bases B3b, docs/design/bases.md §4.2 and §8, Unity repo). Rolled
/// and kept by the server (<see cref="Services.HuntService"/>), sent only to its player. Offered and Open always name a place;
/// Refilling never does.
/// </summary>
public class RegionHunt : IRevisioned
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

    [Required]
    [MaxLength(32)]
    public string RegionId { get; set; } = string.Empty;

    /// <summary>
    /// The seed of the region it was rolled on. Region ids repeat every season, so a row left by a server that didn't clear it
    /// would otherwise open a place on another season's land: one that doesn't match is rolled again in place.
    /// </summary>
    public int RegionSeed { get; set; }

    /// <summary>0 easy, 1 at the land's level, 2 hard (<see cref="MuggaLuggaTD.Shared.Gameplay.HuntRules.DifficultyOf"/>).</summary>
    public int Slot { get; set; }

    public HuntState State { get; set; }

    [MaxLength(64)]
    public string? SiteId { get; set; }

    public int Tier { get; set; }
    public int Level { get; set; }

    /// <summary>How many times the slot has been rolled: it seeds the next roll, so asking again never rolls again.</summary>
    public int Rolls { get; set; }

    public DateTime RolledAt { get; set; } = DateTime.UtcNow;
    public DateTime? OpenedAt { get; set; }

    /// <summary>When an emptied slot fills again. Null while it holds a hunt.</summary>
    public DateTime? RefillAt { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    [ConcurrencyCheck]
    public long Revision { get; set; }
}
