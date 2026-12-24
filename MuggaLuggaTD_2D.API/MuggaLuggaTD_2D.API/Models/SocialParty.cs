using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// Up to four players of one realm who fight together (design party §4, Unity repo). Not a <see cref="PlayerParty"/>, which is a
/// company of heroes. Changed only in the realm's turn (<c>SocialPartyService</c>).
/// </summary>
public class SocialParty
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid GameInstanceId { get; set; }

    [ForeignKey(nameof(GameInstanceId))]
    public GameInstance GameInstance { get; set; } = null!;

    [Required]
    public string LeaderId { get; set; } = string.Empty;

    [ForeignKey(nameof(LeaderId))]
    public ApplicationUser Leader { get; set; } = null!;

    public DateTime CreatedAt { get; set; }

    public List<SocialPartyMember> Members { get; set; } = new();
}

/// <summary>One player in a party, the leader too. The key is the realm and the player: one party a realm.</summary>
public class SocialPartyMember
{
    public Guid GameInstanceId { get; set; }

    [Required]
    public string UserId { get; set; } = string.Empty;

    [ForeignKey(nameof(UserId))]
    public ApplicationUser User { get; set; } = null!;

    public Guid PartyId { get; set; }

    public DateTime JoinedAt { get; set; }
}

/// <summary>
/// An invite to join its sender's party, whichever that is when it is answered. Answering or taking it back deletes it; past
/// <see cref="ExpiresAt"/> it is as good as gone.
/// </summary>
public class SocialPartyInvite
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid GameInstanceId { get; set; }

    [ForeignKey(nameof(GameInstanceId))]
    public GameInstance GameInstance { get; set; } = null!;

    [Required]
    public string FromUserId { get; set; } = string.Empty;

    [ForeignKey(nameof(FromUserId))]
    public ApplicationUser From { get; set; } = null!;

    [Required]
    public string ToUserId { get; set; } = string.Empty;

    [ForeignKey(nameof(ToUserId))]
    public ApplicationUser To { get; set; } = null!;

    public DateTime CreatedAt { get; set; }

    public DateTime ExpiresAt { get; set; }
}

/// <summary>The code a player gives out to be found by, made when they first look at it.</summary>
public class FriendCode
{
    [Key]
    public string UserId { get; set; } = string.Empty;

    [ForeignKey(nameof(UserId))]
    public ApplicationUser User { get; set; } = null!;

    [Required]
    [MaxLength(12)]
    public string Code { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; }
}
