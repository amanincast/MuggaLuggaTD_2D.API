using MuggaLuggaTD.Shared.Gameplay;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.DTOs;

/// <summary>A friend who plays in this realm, and whether they could come along: <c>WhyNot</c> for the fight asked about (null = they may).</summary>
public record CoopFriendDto(string UserId, string Name, bool Online, bool Unlocked, int Deepest, string? WhyNot = null);

/// <summary>
/// Another player in this realm, and what they are to the caller. <c>Relation</c>: friend, asksYou (their request waits for the
/// caller: <c>RequestId</c> answers it), asked (the caller's request waits, or was turned down: they are not told which), or none.
/// Whether they are here and how deep they have gone is told of friends only; null for anyone else. <c>WhyNot</c>: why a friend can't
/// help in the fight asked about (<c>?kind=&amp;target=</c>), or null.
/// </summary>
public record CoopPersonDto(string UserId, string Name, string Relation, Guid? RequestId, bool? Online, bool? Unlocked, int? Deepest,
    string? WhyNot = null);

public static class CoopRelation
{
    public const string Friend = "friend", AsksYou = "asksYou", Asked = "asked", None = "none";
}

public record CoopHeroDto(string Id, string Name, string LinkName, long Level);

public record CoopPlayerDto(string UserId, string Name, Guid? CompanyId, string? CompanyName, List<CoopHeroDto> Heroes,
    bool Ready, int Deepest);

/// <summary>
/// Two players getting ready for a fight, or in it. <c>State</c>: invited, gathering, fighting or closed. <c>Kind</c> (<see cref="CoopRules.Kinds"/>) and
/// <c>Target</c> (its site id) say which fight; <c>Depth</c> is the delve's leg (0 otherwise). <c>Glimmer</c> is what each burns,
/// <c>Crystals</c> what the host pays to empower a rift.
/// </summary>
public record CoopRoomDto(Guid Id, int Revision, int Depth, int Glimmer, string State, DateTime ExpiresAt,
    CoopPlayerDto Host, CoopPlayerDto Guest, string Kind, string Target, string TargetName, int Empower, int Crystals);

/// <summary>No <c>Kind</c> is the delve, at <c>Depth</c>; any other kind names its <c>Target</c> (a site id).</summary>
public record CoopInviteRequest(string FriendUserId, int Depth, Guid CompanyId, List<string> HeroIds,
    string? Kind = null, string? Target = null, int Empower = 0);

public record CoopAcceptRequest(Guid CompanyId, List<string> HeroIds);

/// <summary>The kind and target are the room's and stay so: only the depth and empowerment (the host's) and the caller's own heroes move.</summary>
public record CoopTermsRequest(int Depth, Guid CompanyId, List<string> HeroIds, int Empower = 0);

/// <summary>READY, for exactly these terms: refused unless every one of them is the room's.</summary>
public record CoopReadyRequest(int Revision, int Depth, int Glimmer, Guid CompanyId, List<string> HeroIds,
    string SharedContractVersion, string ContentVersion, int Protocol,
    string? Kind = null, string? Target = null, int Empower = 0, int Crystals = 0);

public record CoopBeginRequest(int Revision);

public record CoopResultRequest(Guid FightId, bool Won, int KillCount);

/// <summary>One of the other player's heroes as the fight needs them: the hero from their save, and what they wear.</summary>
public record CoopFighterDto(CharacterSaveData Hero, List<ItemSaveData> Items, bool Bloodied);

/// <summary>
/// The caller's own side of a fight, never the other player's run: what <c>pve/begin</c> would have sent for it
/// (<c>RunId</c>, <c>Drops</c> and <c>Pay</c> are null while co-op pays nothing), the other player's heroes, and the way
/// to the relay. Exactly one encounter is set, the host's, the same for both: the fields <c>pve/begin</c> sends (a gate or a road
/// place comes as <c>Rift</c>; a site of the world sends only <c>FightLevel</c>, the host's, which both fight at). <c>Pay</c> is already the player's share (<see cref="CoopRules.Share"/>).
/// </summary>
public record CoopRunDto(Guid FightId, string Role, Guid? RunId, DelveEncounterDto? Delve, List<RunDrop>? Drops,
    PvePayDto? Pay, List<CoopFighterDto> Partner, string PartnerName, string RelayPath, string Ticket,
    string Kind, string Target, RiftEncounterDto? Rift = null, BountyEncounterDto? Bounty = null, CacheEncounterDto? Cache = null,
    HordeEncounterDto? Horde = null, MarchesEncounterDto? Marches = null, int? FightLevel = null);

public record CoopBegunNotification(Guid RoomId, Guid FightId);

/// <summary><c>Outcome</c>: won, lost, partnerLeft, youLeft, dropped or hostGone.</summary>
public record CoopEndedNotification(Guid RoomId, Guid FightId, string Outcome, int GlimmerReturned);
