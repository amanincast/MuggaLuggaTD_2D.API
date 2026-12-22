using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// How much gold a player holds in one realm, and what their land is paying them per hour.
///
/// <para><b>Why this is not a count like a material.</b> Materials only ever change when something
/// happens — a run is claimed, a recruit is hired. Gold also accrues from ground held, which means
/// the balance is a function of time as well as of events. So it is stored the way a season score
/// is: what has been settled, the rate at settlement, and when that was. What the player has
/// <i>now</i> is <c>SettledGold + elapsed x GoldPerHour</c>, computed on the spot.</para>
///
/// <para><b>Nothing ticks.</b> There is no scheduler and no per-hour job. Whenever something changes
/// what a player holds, everyone in the realm is settled at their old rate and re-rated — the same
/// machinery, and in fact the same call, that keeps season scores correct.</para>
///
/// <para>Per realm rather than per account, like materials, because a realm is the unit everything
/// contested is scoped to. An ordinary season's end leaves it alone; a full reset empties it
/// (<see cref="Services.SeasonResetService"/>).</para>
/// </summary>
public class PlayerGold : IRevisioned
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

    /// <summary>Gold banked up to <see cref="LastSettledAt"/>, from both clears and holdings.</summary>
    public double SettledGold { get; set; }

    /// <summary>What their holdings were paying per hour as of <see cref="LastSettledAt"/>.</summary>
    public double GoldPerHour { get; set; }

    /// <summary>When the purse was last brought up to date.</summary>
    public DateTime LastSettledAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Total gold ever earned from holding ground, kept apart from the balance so spending can
    /// never make it look as though the land paid less than it did.
    /// </summary>
    public double LifetimeFromHoldings { get; set; }

    /// <summary>Total gold ever earned by clearing sites, kept apart for the same reason.</summary>
    public double LifetimeFromClears { get; set; }

    /// <summary>
    /// All the hero experience the server has paid this player since the realm's last full reset, or null where none has
    /// happened and the level cap was never lifted either (<see cref="Services.RealmLevels.CountsAsync"/>): nothing is counted there, and nothing checked. No hero may hold more than this
    /// (<see cref="Services.HeroLevels"/>). Here because every fight that pays experience pays this purse too.
    /// </summary>
    public long? ExperienceEarned { get; set; }

    /// <summary>
    /// What <see cref="ExperienceEarned"/> was as each lift of the realm's level cap came, or null: no such lift yet, nothing
    /// counted, or a purse made since. Levels past the old cap are bought only with what was paid after.
    /// </summary>
    public long? EarnedAtLift1 { get; set; }

    public long? EarnedAtLift2 { get; set; }

    public long? EarnedAtLift3 { get; set; }

    /// <summary>The notes of the realm's first <paramref name="lifts"/> lifts, oldest first.</summary>
    public IReadOnlyList<long> EarnedAtLifts(int lifts) =>
        new[] { EarnedAtLift1, EarnedAtLift2, EarnedAtLift3 }.Take(Math.Max(0, lifts)).Select(note => note ?? 0).ToList();

    public void NoteLift(int lift, long? earned)
    {
        if (lift == 1) EarnedAtLift1 = earned;
        else if (lift == 2) EarnedAtLift2 = earned;
        else if (lift == 3) EarnedAtLift3 = earned;
    }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Raised on every update; two racing writes cannot both land (Hardening 4).</summary>
    [ConcurrencyCheck]
    public long Revision { get; set; }
}
