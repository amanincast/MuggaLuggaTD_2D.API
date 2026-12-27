using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// How a whole fight went for one player, won, lost or given up: what their heroes dealt, took and healed. Beside
/// <see cref="BossFightRecord"/>, which knows the boss's part alone (a tester's party walked through harder waves and nothing
/// on the server could say what the waves had done to it, 2026-12-27).
///
/// <para><b>It is the client's word and may be wrong.</b> It grants nothing and settles nothing, and no reward, board or
/// easing may ever read it. What the server knows itself (where, the kind, the empower level, co-op, the season) comes from the run.</para>
///
/// <para>It outlives the run, a season reset and the player leaving the realm, as the boss's record does.</para>
/// </summary>
public class FightRecord
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The run it was; one record each. Not a foreign key: the next try at a site deletes the old run.</summary>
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

    /// <summary>What was being fought (<c>FightRecordService.KindOf</c>).</summary>
    [Required, MaxLength(16)]
    public string FightKind { get; set; } = string.Empty;

    [Required, MaxLength(128)]
    public string LocationId { get; set; } = string.Empty;

    /// <summary>"won", "lost" or "gaveup". An attempt at the Sovereign's Echo is most often "lost" by design.</summary>
    [Required, MaxLength(16)]
    public string Outcome { get; set; } = string.Empty;

    public int Tier { get; set; }

    /// <summary>The fight's enemy level: the run's own where it was fixed, else the client's word.</summary>
    public int Level { get; set; }

    /// <summary>A Great Rift fight's empower level; 0 for any other.</summary>
    public int Empower { get; set; }

    public double Seconds { get; set; }

    public int WavesCleared { get; set; }
    public int WavesNeeded { get; set; }

    /// <summary>The players and heroes in a fight taken together; null alone. The numbers below are this player's own heroes'.</summary>
    public int? CoopPlayers { get; set; }
    public int? CoopHeroes { get; set; }
    public bool? CoopGuest { get; set; }

    public long Dealt { get; set; }
    public long Taken { get; set; }
    public long Healed { get; set; }

    /// <summary>Healing on heroes already at full health: the room their healing had left.</summary>
    public long Overheal { get; set; }

    /// <summary>What defense, resistance, wards and talents took off the blows.</summary>
    public long Mitigated { get; set; }

    /// <summary>What shields soaked before health.</summary>
    public long Absorbed { get; set; }

    public int Downs { get; set; }
    public int Dodges { get; set; }
    public int Kills { get; set; }

    /// <summary>Hero by hero: <c>FightHeroLine</c>s as JSON, clamped and written by the server, never the body as it came.</summary>
    [Required, Column(TypeName = "jsonb")]
    public string HeroesJson { get; set; } = "[]";

    /// <summary>The game build, from the X-Client-Version header: what tells one tuning from the next.</summary>
    [MaxLength(32)]
    public string? GameVersion { get; set; }

    /// <summary>The shape of the report, raised when a field changes meaning.</summary>
    public int FormatVersion { get; set; }
}
