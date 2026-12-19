using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD_2D.API.DTOs;

public record BaseSiegeBeginRequest(string RegionId, Guid CompanyId, string RequestId, string SharedContractVersion);

/// <summary><c>BrokenPieceIds</c>: in the order they fell.</summary>
public record BaseSiegeClaimRequest(bool Won, List<int>? BrokenPieceIds);

public record SiegeGoodDto(string Good, int Quantity);

public record RestingHeroDto(string HeroId, DateTime Until);

/// <summary>
/// What a siege would come to. <c>Refusal</c>: why it can't begin, in words ready to show, or null. The numbers are there whenever the land itself
/// may be besieged, also when the company may not.
/// </summary>
public record BaseSiegeQuoteDto(string RegionId, string? Refusal, long Strength, long PowerNeeded, double Power, long Gold, List<SiegeGoodDto> Goods,
    RegionSide? Side, List<RestingHeroDto> Resting);

/// <summary>A piece as the fight stands it.</summary>
public record SiegePieceDto(int Id, BuildKind Kind, int X, int Y, bool Turned, int Level);

/// <summary>The fight, as the server froze it: the attacker's game builds it from this and from nothing it knows itself.</summary>
public record BaseSiegeRunDto(Guid SiegeId, string RegionId, string? OwnerName, RegionSide Side, int Level, int KeepLevel, int StrengthPercent,
    List<SiegePieceDto> Pieces, string? GuardName, List<CoopFighterDto> Guards, int SoldierCount, double SoldierStrength, bool SoldierCaptain,
    RunStudies? Studies, DateTime BeganAt, DateTime HoldEndsAt, DateTime WinFrom);

/// <summary>How it ended. <c>AskAgainAt</c>: a win told too soon, which still stands open; tell it again then.</summary>
public record BaseSiegeResultDto(Guid SiegeId, string RegionId, string State, List<int> BrokenPieceIds, DateTime? ShieldUntil, DateTime? AskAgainAt);

/// <summary>A siege being fought, as everyone may know it.</summary>
public record LiveBaseSiegeDto(Guid SiegeId, string RegionId, string AttackerUserId, string? AttackerName, string DefenderUserId, DateTime BeganAt,
    DateTime HoldEndsAt);

public record ShieldedRegionDto(string RegionId, DateTime Until);

public record BaseSiegesDto(List<LiveBaseSiegeDto> Live, List<ShieldedRegionDto> Shields);
