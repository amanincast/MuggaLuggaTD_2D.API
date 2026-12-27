using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>What happened, in the war log's vocabulary. Stored by name, so reordering is harmless.</summary>
public enum WarLogKind
{
    RaidLanded,
    RaidRepelled,
    SiegeDeclared,

    /// <summary>The defender closed the muster early.</summary>
    SiegeReady,

    /// <summary>Muster closed and the hold froze: the attacker's window to assault is open.</summary>
    SiegeMusterClosed,

    SiegeAssaultBegun,
    SiegeWon,
    SiegeRepelled,
    SiegeLapsed,
    SiegeCancelled,

    /// <summary>
    /// A player bought prisoners back. The actor paid, the subject is the captor who was paid;
    /// <c>Detail</c> is "{prisoners}:{gold}".
    /// </summary>
    RansomPaid,

    /// <summary>A region's works finished and its entrenchment rose. <c>Detail</c> is the new level.</summary>
    Fortified,

    /// <summary>
    /// A faction claimed wild land on its border (npc-factions.md phase 4). The actor is the faction;
    /// there is no subject.
    /// </summary>
    Expanded,

    /// <summary>
    /// A defender's sortie broke a faction's siege (npc-factions.md phase 3). The actor is the defender,
    /// the subject the faction.
    /// </summary>
    SiegeBroken,

    /// <summary>The realm's goal of the day passed a quarter. Detail: "25:Slay 900 Goblins".</summary>
    RealmGoalProgress,

    /// <summary>The realm reached its goal of the day; the actor struck the last blow. Detail as above.</summary>
    RealmGoalReached,

    /// <summary>A Great Rift is announced in the region (Invasions). Detail: the rift's kind.</summary>
    RiftOmen,

    /// <summary>A Great Rift has opened. Detail: the rift's kind.</summary>
    RiftOpened,

    /// <summary>A rift was sealed; the actor struck the last blow, the subject held a Lesser Rift's region. Detail: the kind.</summary>
    RiftSealed,

    /// <summary>A Great Rift was not sealed in time. Detail: the kind.</summary>
    RiftErupted,

    /// <summary>A Lesser Rift was not sealed in time: the subject's region is invaded. Detail: the kind.</summary>
    RegionInvaded,

    /// <summary>A wanted champion was brought down (Active Content A); the actor claimed it. Detail: "{name}|{title}".</summary>
    BountyClaimed,

    /// <summary>The realm's first Great Rift of the season was sealed, which opens the Riftborn's gate. The actor sealed it.</summary>
    RiftbornGateOpened,

    /// <summary>The Sovereign's Echo woke. Actor: who felled the Sovereign itself, for the first waking of a season. Detail: its number.</summary>
    SovereignWoke,

    /// <summary>The Sovereign's Echo fell. Actor: whose blow it was. Detail: its number.</summary>
    SovereignFell,

    /// <summary>The actor felled the Sovereign Beyond itself (worlds-story §4.4). Detail: "first" for the realm's first this season, else empty.</summary>
    SovereignFelled,

    /// <summary>The actor was the realm's first this season to break a Great Gate of the Underworld (underworld §6). Detail: its region, 1 to 5.</summary>
    UnderworldGateBroken,

    /// <summary>The actor felled the Lord of Death (underworld §9). Detail: "first" for the realm's first this season, else empty.</summary>
    LordOfDeathFelled,

    /// <summary>The Furnace opened to the actor, the realm's first this season (furnace §8).</summary>
    FurnaceOpened
}

/// <summary>
/// One line of a realm's war log (<c>docs/design/siege.md</c> §9).
///
/// <para>Contest in this game happens while the other side is asleep, by design: a defender never has
/// to be online for a raid or a siege. So a player coming back needs to be <i>told</i> what happened
/// while they were away - who raided them, who laid siege, what fell - rather than inferring it from
/// a number that moved or a border that changed colour.</para>
///
/// <para>Names are copied in at the time, so the log still reads correctly after someone renames
/// themselves or a region changes hands. Entries outlive the season they were written in; the read
/// path filters by season.</para>
/// </summary>
public class WarLogEntry
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    public Guid GameInstanceId { get; set; }

    [ForeignKey(nameof(GameInstanceId))]
    public GameInstance GameInstance { get; set; } = null!;

    public int SeasonNumber { get; set; }

    public DateTime OccurredAt { get; set; }

    /// <summary>
    /// Real-clock ticks when the line was written. Breaks ties between events that share an
    /// <see cref="OccurredAt"/> - a defender declaring ready closes the muster in the same instant -
    /// so the log reads in the order things were done.
    /// </summary>
    public long RecordedTicks { get; set; }

    [Required]
    [MaxLength(32)]
    public string Kind { get; set; } = string.Empty;

    /// <summary>Who did it: the raider, the besieger, or the defender who closed the muster.</summary>
    public string? ActorUserId { get; set; }

    [MaxLength(64)]
    public string? ActorName { get; set; }

    /// <summary>Who it was done to.</summary>
    public string? SubjectUserId { get; set; }

    [MaxLength(64)]
    public string? SubjectName { get; set; }

    [MaxLength(32)]
    public string? RegionId { get; set; }

    /// <summary>A short, already-worded detail - "resolve 60 → 48", "2 champions taken".</summary>
    [MaxLength(200)]
    public string? Detail { get; set; }
}
