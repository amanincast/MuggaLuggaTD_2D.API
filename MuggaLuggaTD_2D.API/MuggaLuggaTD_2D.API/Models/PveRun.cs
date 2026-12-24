using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>How a co-op fight ended for one of its players. Stored by number: add at the end only.</summary>
public enum CoopOutcome
{
    /// <summary>Won: the only ending a claim is paid for.</summary>
    Won = 1,
    Lost = 2,
    /// <summary>This player quit.</summary>
    YouLeft = 3,
    /// <summary>This player's connection went: their Glimmer is spent (Mike, 2026-12-14), unless they never reached the fight.</summary>
    YouDropped = 4,
    /// <summary>The host, whose PC ran the fight, quit or dropped: the Glimmer came back.</summary>
    HostGone = 5,
    /// <summary>The server stopped under it: the Glimmer came back.</summary>
    ServerRestart = 6,
    /// <summary>Won sooner than its waves can arrive, so not counted: nothing is paid or handed back, and nothing lost beyond that, as alone.</summary>
    TooFast = 7,
}

/// <summary>
/// A player's attempt at a PvE location, opened when they enter combat and closed when they claim
/// the conquest.
///
/// The server cannot verify a real-time bullet-hell fight it does not simulate, so it cannot decide
/// whether the player won. What it can do is refuse to apply a conquest that has no corresponding
/// attempt: the claim must reference a run this player opened, at this location, that is still open
/// and not implausibly fast. That removes conquest-without-playing and conquest-replay, which were
/// both trivial when the client simply wrote the world blob itself.
/// </summary>
public class PveRun
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    public Guid GameInstanceId { get; set; }

    [ForeignKey(nameof(GameInstanceId))]
    public GameInstance GameInstance { get; set; } = null!;

    [Required]
    public string UserId { get; set; } = string.Empty;

    [ForeignKey(nameof(UserId))]
    public ApplicationUser User { get; set; } = null!;

    /// <summary>The world location this run was opened against.</summary>
    [Required]
    public string LocationId { get; set; } = string.Empty;

    /// <summary>
    /// The location's type when the run started. The claim re-reads the live world rather than
    /// trusting this, but it is kept for auditing what the player actually entered.
    /// </summary>
    public int LocationType { get; set; }

    public DateTime StartedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// The characters who fought it, as a JSON array, checked when the run opened: none garrisoned,
    /// held prisoner or locked into a siege. Null on runs opened before 1.32.0.
    /// </summary>
    public string? FighterIdsJson { get; set; }

    /// <summary>
    /// What the run drops (RunDropPlan, ClickUp 32), rolled when it opened, as a JSON array: the fight shows these and a
    /// won claim grants those up to the kills made. Null on a run opened before 1.94.0, or of a kind that still rolls at
    /// the claim (rifts, bounties, caches).
    /// </summary>
    public string? DropsJson { get; set; }

    /// <summary>
    /// The level a site's run is fought at, fixed when it opened (one tier up in Riftborn land, <c>FightLevel</c>), so the
    /// claim prices XP and gold at the level the drops were planned at even if the Riftborn take or lose the region
    /// mid-fight. A re-begin that carries the plan carries its level too. Null on other run kinds and on runs opened
    /// before it was kept: the claim reads the level again then.
    /// </summary>
    public int? FightLevel { get; set; }

    /// <summary>A Great Rift fight's empower level (RiftEmpowerRules, 2.19.0); null for a plain fight.</summary>
    public int? RiftEmpower { get; set; }

    /// <summary>The Dark crystals paid for it, as a JSON array of material grants: handed back if the rift closed mid-fight.</summary>
    public string? RiftEmpowerPaidJson { get; set; }

    /// <summary>
    /// A fight on a road of the Riftborn's world (next-direction #19): its road, region, place, and the refill, step and easing it
    /// was begun at (<c>RiftbornRunJson</c>, versioned). Null for any other run; one that can't be read pays nothing.
    /// </summary>
    public string? RiftbornJson { get; set; }

    /// <summary>A gate fight of the Underworld: what it was begun at (<c>WorldPveService.UnderworldRunData</c>). Null for any other run.</summary>
    public string? UnderworldJson { get; set; }

    /// <summary>
    /// What the player's studies lend this run (bases B9b), as <c>RunStudies</c> JSON: worked out when it began and used at its
    /// claim, whatever happens to the studies meanwhile. Empty when they lend nothing;
    /// null outside a bases realm, and always for the delve and co-op.
    /// </summary>
    public string? StudiesJson { get; set; }

    /// <summary>
    /// The client's key for this attempt at a rift. A begin whose answer was lost is sent again with the same key and gets
    /// this run back, rather than paying its crystals twice.
    /// </summary>
    [MaxLength(64)]
    public string? AttemptKey { get; set; }

    /// <summary>
    /// The fight players took together (design co-op §4): the same id on all their runs, null on a run taken alone.
    /// Each player's run is their own, paid by their own claim.
    /// </summary>
    public Guid? CoopFightId { get; set; }

    /// <summary>
    /// The players in it as it began, and the heroes they brought together (design party §6): the pay is split by them, hours after the room
    /// is gone. Null alone, and on a run opened when a fight was always of two, whose plan was already cut to its half.
    /// </summary>
    public int? CoopPlayers { get; set; }
    public int? CoopHeroes { get; set; }

    /// <summary>The Glimmer this run burned in a co-op fight: exactly what is handed back if the other player is why it ended.</summary>
    public int? GlimmerPaid { get; set; }

    /// <summary>How the co-op fight ended for this player; null while it is on, and on a run taken alone.</summary>
    public CoopOutcome? CoopOutcome { get; set; }

    public DateTime? CoopEndedAt { get; set; }

    /// <summary>
    /// Whose run of a fight together this is (coop-fights #2): true a guest's, false the host's. The room is in memory and a won run
    /// waits hours for its claim, so it is stored. Null on a solo run, and on a co-op run opened before the column, which is read
    /// as a guest's: those are all delve legs, whose claim is the same either way.
    /// </summary>
    public bool? CoopGuest { get; set; }

    /// <summary>
    /// When the player gave this run up (abandon, or a fight lost). Giving up costs nothing since no-capture (Mike, 2026-12-21), so
    /// a run given up still hands its drop plan to the next try at the site (<see cref="Services.WorldPveService"/>'s
    /// ReplaceOpenRunsCarryingAsync): starting over must not reroll it. Null for a run won, or still open.
    /// </summary>
    public DateTime? GivenUpAt { get; set; }

    /// <summary>Null while the run is open. Set once a conquest has been claimed against it.</summary>
    public DateTime? ClaimedAt { get; set; }
}
