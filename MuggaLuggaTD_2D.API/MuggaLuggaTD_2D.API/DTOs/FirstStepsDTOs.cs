using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.DTOs;

/// <summary>
/// A player's Guided Path on one world (grown from First Steps): the steps done in order, whether the chest is open, the
/// current step (null once complete), chapter 3's named region (null until it can be named), and whether the player has
/// raided or besieged before (the path's locks never hide what they already use).
/// </summary>
public record FirstStepsResponse(List<string> Done, bool ChestOpened, string? Current = null, string? TargetRegionId = null,
    bool Veteran = false, bool GiftTaken = false);

/// <summary>One of the steps a client may report itself (<see cref="MuggaLuggaTD.Shared.Gameplay.GuidedPathRules.ClientReported"/>).</summary>
public record FirstStepsMarkRequest(string Step);

/// <summary>Old Hobb's gift (ClickUp 21): the pair, for the client to add to its inventory, and what was paid into the wallet and purse.</summary>
public record FirstStepsGiftResponse(List<ItemSaveData> Items, List<MuggaLuggaTD.Shared.Gameplay.MaterialGrant> Materials, long Gold,
    List<string> Done);

/// <summary>The chest's piece of gear, for the client to add to its inventory.</summary>
public record FirstStepsChestResponse(ItemSaveData Item, List<string> Done);
