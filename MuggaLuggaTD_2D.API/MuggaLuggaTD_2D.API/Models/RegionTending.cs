using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// A held region's trouble as the server keeps it (bases B3c, docs/design/bases.md §4.1 and §8, Unity repo): progress towards the
/// next, what stands, the unrest so far, in <see cref="State"/> (a <see cref="MuggaLuggaTD.Shared.Gameplay.TendingState"/>). Moved on
/// lazily by <see cref="Services.RegionTendingService"/>; the map carries a copy of what stands for everyone to see. A row whose seed or
/// owner no longer matches the map is reset in place, so a row an older server left behind never brings another season's trouble.
/// </summary>
public class RegionTending : IRevisioned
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

    /// <summary>Whose land it was tended for: a row for another holder is reset.</summary>
    [Required]
    [MaxLength(450)]
    public string OwnerUserId { get; set; } = string.Empty;

    /// <summary>The region's seed: ids repeat every season.</summary>
    public int RegionSeed { get; set; }

    /// <summary>The state, <c>{"v":1,...}</c>. An unknown version reads as empty; a newer one is left alone.</summary>
    [Required]
    [Column(TypeName = "jsonb")]
    public string State { get; set; } = "{}";

    /// <summary>When the sweep should next settle it (taken at the online rate, so never late).</summary>
    public DateTime NextAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    [ConcurrencyCheck]
    public long Revision { get; set; }
}

/// <summary>
/// One player's kingdom in a realm, for trouble (bases B3c): when they were last seen (online or away sets the pace), the last hour's
/// arrivals across their land (the kingdom's limit, D27), and how far the "while you were away" letter has told. Not the realm
/// membership: <see cref="PlayerGameData"/> is that, and this row is never taken for it.
/// </summary>
public class KingdomTending : IRevisioned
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

    /// <summary>Stamped by any signed-in request naming the realm, at most once a minute, outside the request's own save.</summary>
    public DateTime? LastSeenAt { get; set; }

    /// <summary>When this stretch online began: a stamp after <see cref="MuggaLuggaTD.Shared.Gameplay.TroubleRules.OnlineFor"/> away
    /// starts a new one. Before it (and after <see cref="LastSeenAt"/> plus that) the owner is away.</summary>
    public DateTime? OnlineSince { get; set; }

    /// <summary>The last stretch away longer than <see cref="MuggaLuggaTD.Shared.Gameplay.GuardRules.PaidWhileAway"/>: last seen before it.
    /// Kept through shorter ones, since the land may not be settled before the next.</summary>
    public DateTime? UnseenFrom { get; set; }

    /// <summary>When they came back from it.</summary>
    public DateTime? UnseenUntil { get; set; }

    /// <summary>
    /// Whether guards are paid for what they do at <paramref name="at"/>: not once their player has been unseen too long. Coming back doesn't
    /// change what was true while they were away.
    /// </summary>
    public bool IsPaidAt(DateTime at)
    {
        var span = MuggaLuggaTD.Shared.Gameplay.GuardRules.PaidWhileAway;
        if (at >= (LastSeenAt ?? ReportedUpTo) + span) return false;
        return UnseenFrom is not { } left || UnseenUntil is not { } back || at < left + span || at >= back;
    }

    /// <summary>Trouble that came after this has not been told in a letter yet.</summary>
    public DateTime ReportedUpTo { get; set; } = DateTime.UtcNow;

    /// <summary>The last hour's arrival times across the kingdom (ticks), <c>{"v":1,"arrivals":[...]}</c>.</summary>
    [Required]
    [Column(TypeName = "jsonb")]
    public string Arrivals { get; set; } = "{}";

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    [ConcurrencyCheck]
    public long Revision { get; set; }
}
