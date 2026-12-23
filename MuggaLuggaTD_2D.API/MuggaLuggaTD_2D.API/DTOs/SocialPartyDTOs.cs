namespace MuggaLuggaTD_2D.API.DTOs;

/// <summary>
/// One player in the caller's party. <c>Place</c> (<see cref="MuggaLuggaTD.Shared.Gameplay.PlayerPlaces"/>) is null while they are away or
/// have not said. <c>FriendsSince</c> is null for a member who is not the caller's friend.
/// </summary>
public record SocialMemberDto(string UserId, string Name, bool Leader, bool Online, string? Place, DateTime? LastSeen, DateTime JoinedAt,
    DateTime? FriendsSince);

/// <summary>The leader first, then as they joined.</summary>
public record SocialPartyDto(Guid Id, string LeaderId, List<SocialMemberDto> Members);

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
