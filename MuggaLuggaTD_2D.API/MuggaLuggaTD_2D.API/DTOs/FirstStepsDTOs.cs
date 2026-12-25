using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.DTOs;

/// <summary>
/// A player's Guided Path on one world (grown from First Steps): the steps done in order, whether the chest is open, the
/// current step (null once complete), chapter 3's named region (null until it can be named), and whether the player has
/// raided or besieged before (the path's locks never hide what they already use). Then the long road after it
/// (<see cref="MuggaLuggaTD.Shared.Gameplay.RoadRules"/>): its steps done, the current one once the path is complete, the regions
/// that count for its first, the chapters finished before this realm, and whether nothing is hidden from this player.
/// <paramref name="Bases"/>: the realm is one of bases, whose road differs (<c>RoadRules.StepsIn</c>); the Hall has no world to ask.
/// <paramref name="Seen"/>: the other worlds whose crossing they have seen this season. <paramref name="UnderworldOpen"/>: the Underworld is open in
/// the realm, so the road has its last chapter.
/// </summary>
public record FirstStepsResponse(List<string> Done, bool ChestOpened, string? Current = null, string? TargetRegionId = null,
    bool Veteran = false, bool GiftTaken = false, List<string>? Road = null, string? RoadCurrent = null, int RoadLand = 0,
    int ChaptersBefore = 0, bool KeepsAll = false, MarchesCampDto? Marches = null, bool Bases = false, List<string>? Marks = null, List<string>? Seen = null,
    bool UnderworldOpen = false);

/// <summary>A world whose crossing the player has just seen, by <c>OtherWorldRules.Key</c>.</summary>
public record FirstStepsSeenRequest(string World);

/// <summary>
/// The Warlord of the Marches' camp, while he stands on this player's land (<see cref="MuggaLuggaTD.Shared.Gameplay.MarchesRules"/>):
/// where, the tries so far (he eases after losses), and the key his kind, name and field are drawn from. Only they see it.
/// </summary>
public record MarchesCampDto(string RegionId, int Tries, string SeedKey);

/// <summary>
/// One of the steps a client may report itself (<see cref="MuggaLuggaTD.Shared.Gameplay.GuidedPathRules.ClientReported"/>).
/// <paramref name="PassOver"/>: for the debug jump alone, leaves the chapter that may be passed over open.
/// </summary>
public record FirstStepsMarkRequest(string Step, bool PassOver = false);

/// <summary>Old Hobb's gift (ClickUp 21): the pair, for the client to add to its inventory, and what was paid into the wallet and purse.</summary>
public record FirstStepsGiftResponse(List<ItemSaveData> Items, List<MuggaLuggaTD.Shared.Gameplay.MaterialGrant> Materials, long Gold,
    List<string> Done);

/// <summary>The chest's piece of gear, for the client to add to its inventory.</summary>
public record FirstStepsChestResponse(ItemSaveData Item, List<string> Done);
