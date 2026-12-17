using MuggaLuggaTD.Shared.Gameplay;

namespace MuggaLuggaTD_2D.API.DTOs;

/// <summary>Where one new piece goes: its bottom-left square, and whether a gate stands in a wall that runs up and down.</summary>
public record PlacePiece(BuildKind Kind, int X, int Y, bool Turned = false);

/// <summary>Everything in one order is built, or nothing: a dragged wall is one order.</summary>
public record PlacePiecesRequest(List<PlacePiece> Pieces, string SharedContractVersion);

public record MovePieceRequest(int PieceId, int X, int Y, bool Turned, string SharedContractVersion);

public record RaisePieceRequest(int PieceId, string SharedContractVersion);

public record TakeDownPiecesRequest(List<int> PieceIds, string SharedContractVersion);

/// <summary>Mends the pieces named, or everything broken when none are.</summary>
public record MendPiecesRequest(List<int>? PieceIds, string SharedContractVersion);

/// <summary>
/// A piece as it stands now. Anyone but the holder sees no traps and is told only what can be seen: <see cref="Id"/> is 0 and
/// there is nothing about raising or pay.
/// </summary>
/// <param name="RaisingTo">The level under way, done at <paramref name="DoneAt"/>; 0 with none.</param>
/// <param name="Paid">What taking it down gives half of.</param>
public record BuiltPieceView(int Id, BuildKind Kind, int X, int Y, bool Turned, int Level, bool Broken,
    int RaisingTo, DateTime? DoneAt, Dictionary<string, int>? Paid);

/// <summary>A region's base after an order, or as read.</summary>
/// <param name="Built">What it adds to the region's defence, as <c>WorldRegionData.Built</c>: newer than the map's, which follows within a minute.</param>
/// <param name="Spent">The goods this order cost, and <paramref name="Returned"/> what it gave back. Empty on a read.</param>
public record RegionBaseResponse(string RegionId, int KeepLevel, int Built, List<BuiltPieceView> Pieces,
    Dictionary<string, int> Spent, Dictionary<string, int> Returned);
