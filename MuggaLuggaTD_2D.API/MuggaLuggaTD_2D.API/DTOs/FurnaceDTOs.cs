using System.ComponentModel.DataAnnotations;
using MuggaLuggaTD.Shared.Gameplay;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.DTOs;

public record FurnaceRankDto(FurnacePiece Piece, int Rank);

/// <summary>
/// The Furnace as one player has it this season: their deepest wave, the checkpoints they may begin at (each tenth up to
/// <paramref name="Checkpoint"/>), when wave 50 was held, how many of today's paid runs are left, and the Workshop's ranks (those above 0).
/// </summary>
public record FurnaceDto(bool Unlocked, int Season, int Deepest, DateTime? DeepestAt, int Checkpoint, DateTime? SecondLookAt,
    int PaidRunsLeft, List<FurnaceRankDto> Ranks);

/// <summary>Begins a run with a company in the Furnace, from the beginning (0) or a checkpoint reached this season.</summary>
public record FurnaceBeginRequest([Required] Guid PartyId, [Required] string SharedContractVersion, int From = 0);

/// <summary>A run begun: the field it is fought on, and whether its waves will be paid.</summary>
public record FurnaceRunDto(Guid RunId, int From, int Seed, int Season, bool Pays, List<FurnaceRankDto> Ranks);

/// <summary>The last wave held, and everything slain in the run so far.</summary>
public record FurnaceHeldRequest(int Wave, int Kills, [Required] string SharedContractVersion);

/// <summary>
/// What a stretch paid. <paramref name="Wave"/>: the last one the server takes, which may be less than was reported.
/// <paramref name="Uniques"/>: the pieces its boss waves left, already the player's.
/// <paramref name="Paid"/>: this is one of the day's paid runs. <paramref name="LevelCap"/>: the realm's, for the experience.
/// </summary>
public record FurnaceHeldDto(Guid RunId, int Wave, bool Finished, bool Paid, long Experience, List<MaterialGrant> Materials,
    int Deepest, bool IsBest, int Checkpoint, int PaidRunsLeft, long LevelCap, List<ItemSaveData> Uniques);

public record WorkshopRaiseRequest(FurnacePiece Piece, int Rank, [Required] string SharedContractVersion);

/// <summary>Combat Debug: sets this season's deepest wave (and its checkpoints), and gives today's paid runs back.</summary>
public record FurnaceDebugRequest(int Deepest);

/// <summary>Combat Debug: a Furnace unique as boss wave <paramref name="Wave"/> would leave it; <paramref name="Id"/> names one, or any.</summary>
public record FurnaceUniqueDebugRequest(int Wave, string? Id = null);
