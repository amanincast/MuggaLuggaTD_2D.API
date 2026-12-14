using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// How one boss fight ended, won, lost or given up (Unity repo, docs/design/boss-identity.md §7): our tuning history.
///
/// <para><b>It is the client's word and may be wrong.</b> It grants nothing and settles nothing, and no reward, board or
/// easing may ever read it. What the server knows itself (the fight's kind, its empower level, the season, the time) it
/// fills in from the run and not from the report.</para>
///
/// <para>It outlives the run, a season reset and the player leaving the realm, so it is deliberately not in either clean-up.</para>
/// </summary>
public class BossFightRecord
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// The run it was fought in; one record each. Not a foreign key: the next try at a site deletes the old run, and a
    /// cascade would erase the losses and keep the wins.
    /// </summary>
    public Guid RunId { get; set; }

    [Required]
    public string UserId { get; set; } = string.Empty;

    [ForeignKey(nameof(UserId))]
    public ApplicationUser User { get; set; } = null!;

    /// <summary>The realm; null once it is deleted.</summary>
    public Guid? GameInstanceId { get; set; }

    [ForeignKey(nameof(GameInstanceId))]
    public GameInstance? GameInstance { get; set; }

    public int SeasonNumber { get; set; }

    public DateTime RecordedAt { get; set; } = DateTime.UtcNow;

    /// <summary>The boss's name in content, e.g. "Enemy_Rift_Riftmaw1".</summary>
    [Required, MaxLength(64)]
    public string BossKey { get; set; } = string.Empty;

    /// <summary>Which kind of that boss (boss-identity §6), e.g. "Bannerlord". Null until a boss has kinds.</summary>
    [MaxLength(32)]
    public string? BossKind { get; set; }

    /// <summary>What was being fought: "site", "horde", "rift", "bounty", "cache" or "delve", read from the run.</summary>
    [Required, MaxLength(16)]
    public string FightKind { get; set; } = string.Empty;

    /// <summary>"won", "lost" or "gaveup".</summary>
    [Required, MaxLength(16)]
    public string Outcome { get; set; } = string.Empty;

    public int Tier { get; set; }

    /// <summary>The boss's level.</summary>
    public int Level { get; set; }

    /// <summary>A Great Rift fight's empower level; 0 for any other.</summary>
    public int Empower { get; set; }

    /// <summary>Seconds the boss was in the fight, time stopped not counted.</summary>
    public double Seconds { get; set; }

    /// <summary>The furthest phase it reached, 1 to 3.</summary>
    public int PhaseReached { get; set; }

    /// <summary>Times a hero went down while the boss was in the fight; one who got up and fell again counts twice.</summary>
    public int HeroesDowned { get; set; }

    /// <summary>Signatures the party answered, and those it did not (boss-identity §5). Both 0 until bosses have them.</summary>
    public int SignaturesMet { get; set; }
    public int SignaturesMissed { get; set; }

    /// <summary>The party's levels, highest first: "12,11,9".</summary>
    [Required, MaxLength(64)]
    public string PartyLevels { get; set; } = string.Empty;

    /// <summary>The game build, from the X-Client-Version header: what tells one tuning from the next.</summary>
    [MaxLength(32)]
    public string? GameVersion { get; set; }

    /// <summary>The shape of the report, raised when a field changes meaning.</summary>
    public int FormatVersion { get; set; }
}
