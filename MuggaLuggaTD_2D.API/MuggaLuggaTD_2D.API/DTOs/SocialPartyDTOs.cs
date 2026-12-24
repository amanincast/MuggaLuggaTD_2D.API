namespace MuggaLuggaTD_2D.API.DTOs;

/// <summary>
/// One player in the caller's party. <c>Place</c> (<see cref="MuggaLuggaTD.Shared.Gameplay.PlayerPlaces"/>) is null while they are away or
/// have not said. <c>FriendsSince</c> is null for a member who is not the caller's friend.
/// </summary>
public record SocialMemberDto(string UserId, string Name, bool Leader, bool Online, string? Place, DateTime? LastSeen, DateTime JoinedAt,
    DateTime? FriendsSince);

/// <summary>
/// The leader first, then as they joined. <c>LentTo</c>: the member who leads the party's next fight, handed over with LEAD THIS; the lead comes
/// back after it. All else stays the leader's meanwhile.
/// </summary>
public record SocialPartyDto(Guid Id, string LeaderId, List<SocialMemberDto> Members, string? LentTo = null);

/// <summary>A member's next step (the opening chapters' or THE ROAD's; null at its end) and their strongest company's level (0: none).</summary>
public record SocialRoadMemberDto(string UserId, string? Step, int BestLevel);

/// <summary>
/// The fight that counts for the most of the party, of those its leader can take it to: a kind and target as the lobby takes them, the step it is, and
/// for whom it counts at once (<c>Now</c>) or is kept (<c>Later</c>), by user id. <c>RegionId</c> and <c>ClosesAt</c>: a rift's.
/// </summary>
public record SocialNextFightDto(string Kind, string Target, string Step, int Level, string? RegionId, DateTime? ClosesAt, List<string> Now, List<string> Later);

public record SocialRoadDto(List<SocialRoadMemberDto> Members, SocialNextFightDto? Next);

/// <summary><c>Members</c>: how many are in the sender's party now, the sender included.</summary>
public record SocialInviteDto(Guid Id, string FromUserId, string FromName, string ToUserId, string ToName, int Members, DateTime ExpiresAt);

/// <summary>The caller's party (null for none) and the invites waiting, to them and from them.</summary>
public record SocialStateDto(SocialPartyDto? Party, List<SocialInviteDto> ForYou, List<SocialInviteDto> FromYou, bool Together = false);

/// <summary>
/// One of the caller's friends, wherever they play. <c>Here</c>: they are a player of this realm. <c>Online</c>: connected to it now;
/// <c>Elsewhere</c>: the realm they are in instead.
/// </summary>
public record SocialFriendDto(string UserId, string Name, bool Here, bool Online, string? Place, string? Elsewhere, DateTime? LastSeen,
    bool InYourParty, DateTime FriendsSince);

public record SocialUserRequest(string UserId);

public record SocialFindRequest(string Text);

/// <summary>Someone found by name or code, to ask to be friends.</summary>
public record SocialFoundDto(string UserId, string Name);

public record FriendCodeDto(string Code);
