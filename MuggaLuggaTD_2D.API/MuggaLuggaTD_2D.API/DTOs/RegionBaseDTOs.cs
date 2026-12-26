using MuggaLuggaTD.Shared.Gameplay;

namespace MuggaLuggaTD_2D.API.DTOs;

/// <summary>Where one new piece goes: its bottom-left square, and whether a gate stands in a wall that runs up and down.</summary>
/// <param name="Subject">What a study teaches (B9a): chosen when it is put up. 0 on every other piece.</param>
/// <param name="Focus">What it teaches that of (B9b), or a mage tower's element (B13; 0 is Fire).</param>
public record PlacePiece(BuildKind Kind, int X, int Y, bool Turned = false, StudySubject Subject = StudySubject.None, int Focus = 0);

/// <summary>A study takes up another subject, for half of what its level is worth (bases §5.2).</summary>
public record TeachStudyRequest(int PieceId, StudySubject Subject, int Focus, string SharedContractVersion);

/// <summary>A mage tower takes another element, for half of what its level is worth (bases B13).</summary>
public record AttuneTowerRequest(int PieceId, int Element, string SharedContractVersion);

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
/// <param name="Level">0 for a hall still going up, done at <paramref name="DoneAt"/>.</param>
public record BuiltPieceView(int Id, BuildKind Kind, int X, int Y, bool Turned, int Level, bool Broken,
    int RaisingTo, DateTime? DoneAt, Dictionary<string, int>? Paid, StudySubject Subject = StudySubject.None, int Focus = 0);

/// <summary>A region's base after an order, or as read.</summary>
/// <param name="Built">What it adds to the region's defence, as <c>WorldRegionData.Built</c>: newer than the map's, which follows within a minute.</param>
/// <param name="Spent">The goods this order cost, and <paramref name="Returned"/> what it gave back. Empty on a read.</param>
/// <param name="Works">The works founded there, as <c>WorldRegionData.Works</c>: newer than the map's, like <paramref name="Built"/>.</param>
/// <param name="Gold">The gold the order cost (founding works).</param>
/// <param name="GoldReturned">The gold taking works down gave back.</param>
/// <param name="Halls">The halls as the map carries them (<c>WorldRegionData.Halls</c>), newer than the map's, like <paramref name="Works"/>.</param>
/// <param name="Toughened">The part of <paramref name="Built"/> a strength study lifts, as <c>WorldRegionData.Toughened</c>.</param>
public record RegionBaseResponse(string RegionId, int KeepLevel, int Built, List<BuiltPieceView> Pieces,
    Dictionary<string, int> Spent, Dictionary<string, int> Returned, List<FoundedWorkView> Works, long Gold = 0, long GoldReturned = 0,
    List<HallStampView>? Halls = null, int Toughened = 0);

/// <summary>A hall as the map carries it (<see cref="HallStamp"/>, whose fields the API's JSON would not write).</summary>
public record HallStampView(BuildKind Kind, StudySubject Subject, int Focus, int Level, long LevelFromUtcTicks, long BrokenAtUtcTicks)
{
    public static HallStampView Of(HallStamp h) => new(h.Kind, h.Subject, h.Focus, h.Level, h.LevelFromUtcTicks, h.BrokenAtUtcTicks);
}

/// <summary>A founded work as the map carries it (<see cref="FoundedWork"/>, whose fields the API's JSON would not write).</summary>
public record FoundedWorkView(string Id, BuildKind Kind, int X, int Y, int Level, long LevelFromUtcTicks, long BrokenAtUtcTicks)
{
    public static FoundedWorkView Of(FoundedWork w) => new(w.Id, w.Kind, w.X, w.Y, w.Level, w.LevelFromUtcTicks, w.BrokenAtUtcTicks);
}
