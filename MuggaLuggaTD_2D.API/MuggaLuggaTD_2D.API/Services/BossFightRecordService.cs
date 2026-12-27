using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// Keeps how boss fights end (<see cref="BossFightRecord"/>). A report only: it touches no run, reward or world, and
/// whatever is wrong with one costs the player nothing.
/// </summary>
public class BossFightRecordService
{
    public const int MaxSeconds = 3600;
    public const int MaxLevel = 1000;
    public const int MaxDowns = 1000;
    public const int MaxSignatures = 100;
    public const int MaxParty = 8;

    /// <summary>
    /// Records kept per player in 24 hours, far past any evening's play. The table is never pruned, and a run costs
    /// nothing to open, so without this a script could fill it and drown the real fights.
    /// </summary>
    public const int MostADay = 300;

    /// <summary>How a fight may end, as the client says it.</summary>
    public static readonly IReadOnlySet<string> Outcomes = new HashSet<string>(StringComparer.Ordinal) { "won", "lost", "gaveup" };

    private readonly ApplicationDbContext _context;
    private readonly IGameContentProvider _content;

    public BossFightRecordService(ApplicationDbContext context, IGameContentProvider content)
    {
        _context = context;
        _content = content;
    }

    /// <summary>What became of a report. Only <see cref="Invalid"/> is an error to the client.</summary>
    public enum Result { Recorded, AlreadyRecorded, NoSuchRun, TooMany, Invalid }

    /// <summary>
    /// Records the report if its run is <paramref name="userId"/>'s own in this realm and has none yet. A settled run
    /// counts: a win or a give-up has usually settled it before the report arrives.
    /// </summary>
    public async Task<Result> RecordAsync(Guid gameInstanceId, string userId, BossFightReportRequest report, string? gameVersion)
    {
        if (!Outcomes.Contains(report.Outcome) || !_content.FoeKeys.Contains(report.BossKey)) return Result.Invalid;

        var run = await _context.PveRuns.AsNoTracking()
            .Where(r => r.Id == report.RunId && r.GameInstanceId == gameInstanceId && r.UserId == userId
                        && r.CoopFightId == null)   // heroes of several players: not the fight the records tune
            .Select(r => new { r.LocationId, r.RiftEmpower, r.StartedAt, r.GameInstance.SeasonNumber })
            .FirstOrDefaultAsync();
        if (run == null) return Result.NoSuchRun;
        if (FightKindOf(run.LocationId) is not string fightKind) return Result.Invalid;
        if (await _context.BossFightRecords.AnyAsync(b => b.RunId == report.RunId)) return Result.AlreadyRecorded;

        var now = DateTime.UtcNow;
        var since = now.AddDays(-1);
        if (await _context.BossFightRecords.CountAsync(b => b.UserId == userId && b.RecordedAt > since) >= MostADay)
            return Result.TooMany;

        _context.BossFightRecords.Add(new BossFightRecord
        {
            RunId = report.RunId,
            UserId = userId,
            GameInstanceId = gameInstanceId,
            SeasonNumber = run.SeasonNumber,
            BossKey = report.BossKey,
            BossKind = KindOf(report.BossKind),
            RecordedAt = now,
            FightKind = fightKind,
            Outcome = report.Outcome,
            Tier = Math.Clamp(report.Tier, 1, RiftbornWorldRules.HighestTier),
            Level = Math.Clamp(report.Level, 1, MaxLevel),
            Empower = run.RiftEmpower ?? 0,
            // Never longer than the run has been open.
            Seconds = Math.Clamp(report.Seconds, 0, Math.Clamp((now - run.StartedAt).TotalSeconds, 0, MaxSeconds)),
            PhaseReached = Math.Clamp(report.PhaseReached, 1, BossRules.PhaseCount),
            HeroesDowned = Math.Clamp(report.HeroesDowned, 0, MaxDowns),
            SignaturesMet = Math.Clamp(report.SignaturesMet, 0, MaxSignatures),
            SignaturesMissed = Math.Clamp(report.SignaturesMissed, 0, MaxSignatures),
            PartyLevels = string.Join(",", (report.PartyLevels ?? new List<int>())
                .Take(MaxParty).Select(l => Math.Clamp(l, 1, MaxLevel)).OrderByDescending(l => l)),
            GameVersion = VersionOf(gameVersion),
            FormatVersion = Math.Max(0, report.FormatVersion),
        });
        try
        {
            await _context.SaveChangesAsync();
        }
        catch (DbUpdateException duplicate) when (Concurrency.IsUniqueViolation(duplicate))
        {
            return Result.AlreadyRecorded;   // the same report twice at once
        }
        return Result.Recorded;
    }

    /// <summary>What a run was, from where it was fought; null for a kind that has no boss (a road ambush, a warband, trouble on the road, a horde or an army at the walls).</summary>
    public static string? FightKindOf(string locationId) =>
        PlaceKindOf(locationId) is var kind && Bossless.Contains(kind) ? null : kind;

    public const string Warband = "warband";
    private static readonly HashSet<string> Bossless = new() { "other", Warband, "trouble", "uprising", "faction-siege", "ambush" };

    /// <summary>A name for every place a run is fought at, whether or not it has a boss.</summary>
    public static string PlaceKindOf(string locationId) =>
        RiftRules.IsSiteId(locationId) ? "rift"
        : BountyRules.IsSiteId(locationId) ? "bounty"
        : TreasureMapRules.IsSiteId(locationId) ? "cache"
        : HordeRules.IsSiteId(locationId) ? "horde"
        : MarchesRules.IsSiteId(locationId) ? "marches"
        : RiftbornWorldRules.IsGateSite(locationId) ? "gate"
        : DelveRules.IsSiteId(locationId) ? "delve"
        : RiftbornWorldRules.IsRoadPlace(locationId) ? "road"
        : UnderworldRules.IsPlace(locationId) ? "underworld"
        : SovereignRules.IsSite(locationId) ? "sovereign"
        : SovereignRules.IsFirstSite(locationId) ? "sovereign-first"
        : OtherWorldRules.IsOtherWorld(locationId) ? "other"
        : HordeRules.IsPackSiteId(locationId) ? Warband
        : TroubleRoad.IsSiteId(locationId) ? "trouble"
        : UprisingRules.IsSiteId(locationId) ? "uprising"
        : FactionSiegeRules.IsSiteId(locationId) ? "faction-siege"
        : locationId.StartsWith("ambush:", StringComparison.Ordinal) ? "ambush"
        : "site";

    /// <summary>A kind is a plain name; anything else is dropped rather than refused.</summary>
    private static string? KindOf(string? kind) =>
        !string.IsNullOrEmpty(kind) && kind.Length <= 32 && kind.All(char.IsAsciiLetterOrDigit) ? kind : null;

    /// <summary>The header is whatever the caller sent (<see cref="ClientVersionGate"/> lets odd ones through): a version, or nothing.</summary>
    public static string? VersionOf(string? version) =>
        !string.IsNullOrEmpty(version) && version.Length <= 32 && version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+')
            ? version : null;
}
