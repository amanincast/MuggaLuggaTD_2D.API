using MuggaLuggaTD.Shared.Gameplay;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.DTOs;

public record CoopHeroDto(string Id, string Name, string LinkName, long Level);

/// <summary>
/// What a win does for a player's road (<see cref="PartyDeeds"/>: counts, kept or pay), the step it is (null: none of the road's), and the step
/// they are at. <c>Chest</c>: worth no step, but this rift's chest, which they have not had.
/// </summary>
public record CoopWorthDto(string Worth, string? Step = null, string? Current = null, bool Chest = false);

/// <summary>One seat taken in a lobby or a fight. <c>Heroes</c> is empty until they pick.</summary>
public record CoopPlayerDto(string UserId, string Name, Guid? CompanyId, string? CompanyName, List<CoopHeroDto> Heroes, bool Ready, CoopWorthDto? Worth = null);

/// <summary>
/// A party member with no seat: where the call to them stands (<see cref="CoopCallState"/>), and why they can't come if they can't. <c>Door</c>:
/// the fight is in a world they have not opened.
/// </summary>
public record CoopCallDto(string UserId, string Name, string State, DateTime CalledAt, string? WhyNot, CoopWorthDto? Worth = null, bool Door = false);

public static class CoopCallState
{
    public const string Waiting = "waiting", Declined = "declined", Fighting = "fighting", Away = "away", Cannot = "cannot";
}

/// <summary>
/// The lobby of one fight, and then the fight. <c>State</c>: gathering, fighting or closed, and then <c>End</c> says why (<c>CoopRoomEnd</c>).
/// <c>Kind</c> (<see cref="CoopRules.Kinds"/>) and <c>Target</c> (its site id) say which fight; <c>Depth</c> is the delve's leg (0 otherwise).
/// <c>Glimmer</c> and <c>Crystals</c> are what the leader pays: nobody else pays. The leader sits first in <c>Seats</c>, with the heroes that would
/// go in now: whatever the guests leave of the four. <c>GuestHeroes</c> is how many a guest may bring, with everyone who can still come.
/// <c>LentBy</c>: the party's own leader, when the lobby's leads this fight only.
/// </summary>
public record CoopRoomDto(Guid Id, int Revision, string State, string? End, string Kind, string Target, string TargetName, int Depth, int Empower,
    int Level, int Glimmer, int Crystals, List<CoopPlayerDto> Seats, List<CoopCallDto> Calls, int GuestHeroes = 1, string? LentBy = null);

/// <summary>What the caller's game runs: a fight is shared only between the same rules, content and language.</summary>
public record CoopGame(string SharedContractVersion, string ContentVersion, int Protocol);

/// <summary>A leader's GO IN. <c>Target</c> is a site id; the delve's may be left out, its <c>Depth</c> says which leg.</summary>
public record CoopOpenRequest(string? Kind, string? Target, int Depth, int Empower, Guid CompanyId, List<string> HeroIds, CoopGame Game);

public record CoopPickRequest(Guid CompanyId, List<string> HeroIds);

/// <summary>READY for exactly this fight with these heroes: refused unless the fight is the room's.</summary>
public record CoopReadyRequest(string Kind, string Target, int Depth, int Empower, Guid CompanyId, List<string> HeroIds, CoopGame Game);

/// <summary>START: what the leader pays, as they read it, and whom they go without (user ids).</summary>
public record CoopStartRequest(int Glimmer, int Crystals, List<string>? Without = null);

public record CoopResultRequest(Guid FightId, bool Won, int KillCount);

/// <summary>One of another player's heroes as the fight needs them: the hero from their save, and what they wear.</summary>
public record CoopFighterDto(CharacterSaveData Hero, List<ItemSaveData> Items, bool Bloodied);

/// <summary>Another player in the fight: their seat (0 the leader's, whose PC runs it) and the heroes they bring, the one they move first.</summary>
public record CoopPartnerDto(int Seat, string Name, List<CoopFighterDto> Heroes);

/// <summary>
/// The caller's own side of a fight, never another player's run: what <c>pve/begin</c> would have sent for it
/// (<c>RunId</c>, <c>Drops</c> and <c>Pay</c> are null while co-op pays nothing), their own <c>Seat</c> and heroes (<c>HeroIds</c>: a leader's are settled as it begins), the other players and their heroes, and the way
/// to the relay. Exactly one encounter is set, the host's, the same for all: the fields <c>pve/begin</c> sends (a gate or a road
/// place comes as <c>Rift</c>; a site of the world sends only <c>FightLevel</c>, the host's, which all fight at). <c>Pay</c> is already the player's share (<see cref="CoopRules.Share"/>).
/// </summary>
public record CoopRunDto(Guid FightId, string Role, Guid? RunId, DelveEncounterDto? Delve, List<RunDrop>? Drops,
    PvePayDto? Pay, int Seat, List<string> HeroIds, List<CoopPartnerDto> Partners, string RelayPath, string Ticket,
    string Kind, string Target, RiftEncounterDto? Rift = null, BountyEncounterDto? Bounty = null, CacheEncounterDto? Cache = null,
    HordeEncounterDto? Horde = null, MarchesEncounterDto? Marches = null, int? FightLevel = null, UnderworldEncounterDto? Underworld = null);

public record CoopBegunNotification(Guid RoomId, Guid FightId);

/// <summary><c>Outcome</c>: won, lost, partnerLeft (a guest went, <c>Who</c>, and the fight goes on), youLeft, dropped or hostGone.</summary>
public record CoopEndedNotification(Guid RoomId, Guid FightId, string Outcome, int GlimmerReturned, string? Who = null);
