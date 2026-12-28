using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using Result = MuggaLuggaTD_2D.API.Services.BossFightRecordService.Result;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// Keeps how whole fights went (<see cref="FightRecord"/>), for our tuning. A report only: it touches no run, reward or
/// world, and whatever is wrong with one costs the player nothing. Fights together count too, each player's by their own run.
/// </summary>
public class FightRecordService
{
    public const int MaxHeroes = CoopRules.HeroesInFight;
    public const int MaxSources = 6;
    public const int MaxText = 32;
    public const int MaxTally = 1_000_000;
    public const int MaxWaves = 1000;
    public const long MaxAmount = 1_000_000_000_000;

    private readonly ApplicationDbContext _context;

    public FightRecordService(ApplicationDbContext context) => _context = context;

    /// <summary>Records the report if its run is <paramref name="userId"/>'s own in this realm and has none yet. A settled run counts.</summary>
    public async Task<Result> RecordAsync(Guid gameInstanceId, string userId, FightReportRequest report, string? gameVersion)
    {
        if (!BossFightRecordService.Outcomes.Contains(report.Outcome) || report.Heroes is not { Count: > 0 }) return Result.Invalid;

        var run = await _context.PveRuns.AsNoTracking()
            .Where(r => r.Id == report.RunId && r.GameInstanceId == gameInstanceId && r.UserId == userId)
            .Select(r => new { r.LocationId, r.FightLevel, r.RiftEmpower, r.StartedAt, r.CoopPlayers, r.CoopHeroes, r.CoopGuest, r.GameInstance.SeasonNumber })
            .FirstOrDefaultAsync();
        if (run == null) return Result.NoSuchRun;
        if (KindOf(run.LocationId) is not string kind) return Result.Invalid;
        if (await _context.FightRecords.AnyAsync(f => f.RunId == report.RunId)) return Result.AlreadyRecorded;

        var now = DateTime.UtcNow;
        var since = now.AddDays(-1);
        if (await _context.FightRecords.CountAsync(f => f.UserId == userId && f.RecordedAt > since) >= BossFightRecordService.MostADay)
            return Result.TooMany;

        // Never longer than the run has been open.
        double seconds = Math.Clamp(Finite(report.Seconds), 0, Math.Clamp((now - run.StartedAt).TotalSeconds, 0, BossFightRecordService.MaxSeconds));
        var heroes = report.Heroes.Where(h => h != null).Take(MaxHeroes).Select(h => Clean(h, seconds)).ToList();
        if (heroes.Count == 0) return Result.Invalid;
        _context.FightRecords.Add(new FightRecord
        {
            RunId = report.RunId,
            UserId = userId,
            GameInstanceId = gameInstanceId,
            SeasonNumber = run.SeasonNumber,
            RecordedAt = now,
            FightKind = kind,
            LocationId = run.LocationId.Length <= 128 ? run.LocationId : run.LocationId[..128],
            Outcome = report.Outcome,
            Tier = Math.Clamp(report.Tier, 0, RiftbornWorldRules.HighestTier),
            Level = Math.Clamp(run.FightLevel ?? report.Level, 1, BossFightRecordService.MaxLevel),
            Empower = run.RiftEmpower ?? 0,
            Seconds = seconds,
            WavesCleared = Math.Clamp(report.WavesCleared, 0, MaxWaves),
            WavesNeeded = Math.Clamp(report.WavesNeeded, 0, MaxWaves),
            CoopPlayers = run.CoopPlayers,
            CoopHeroes = run.CoopHeroes,
            CoopGuest = run.CoopGuest,
            Dealt = heroes.Sum(h => h.Dealt),
            Taken = heroes.Sum(h => h.Taken),
            Healed = heroes.Sum(h => h.Healed),
            Overheal = heroes.Sum(h => h.Overheal),
            Mitigated = heroes.Sum(h => h.Mitigated),
            Absorbed = heroes.Sum(h => h.Absorbed),
            Downs = heroes.Sum(h => h.Downs),
            Dodges = heroes.Sum(h => h.Dodges),
            Kills = heroes.Sum(h => h.Kills),
            HeroesJson = JsonSerializer.Serialize(heroes),
            GameVersion = BossFightRecordService.VersionOf(gameVersion),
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

    /// <summary>
    /// What a run was, from where it was fought: <see cref="BossFightRecordService.PlaceKindOf"/>. Null for a warband,
    /// several of which are fought as one, each with a run of its own.
    /// </summary>
    public static string? KindOf(string locationId) =>
        BossFightRecordService.PlaceKindOf(locationId) is var kind && kind == BossFightRecordService.Warband ? null : kind;

    private static FightHeroLine Clean(FightHeroLine hero, double seconds) => new(
        Class: Text(hero.Class),
        Signature: Text(hero.Signature),
        Level: Math.Clamp(hero.Level, 1, BossFightRecordService.MaxLevel),
        MaxHealth: Amount(hero.MaxHealth),
        Dealt: Amount(hero.Dealt), Taken: Amount(hero.Taken), Healed: Amount(hero.Healed), Overheal: Amount(hero.Overheal),
        Mitigated: Amount(hero.Mitigated), Absorbed: Amount(hero.Absorbed), Biggest: Amount(hero.Biggest),
        Downs: Tally(hero.Downs), Dodges: Tally(hero.Dodges), Kills: Tally(hero.Kills),
        AliveSeconds: Math.Clamp(Finite(hero.AliveSeconds), 0, seconds),
        TakenFrom: Most(hero.TakenFrom),
        HealedBy: Most(hero.HealedBy));

    /// <summary>The largest few of what a hero was hurt or healed by.</summary>
    private static List<FightDamageSource> Most(List<FightDamageSource>? sources) =>
        (sources ?? new List<FightDamageSource>()).Where(s => s != null)
            .OrderByDescending(s => s.Amount).Take(MaxSources).Select(s => new FightDamageSource(Text(s.What), Amount(s.Amount))).ToList();

    /// <summary>Short, and with no control letters: jsonb refuses a null one.</summary>
    private static string Text(string? text) =>
        new((text ?? "").Where(c => !char.IsControl(c) && !char.IsSurrogate(c)).Take(MaxText).ToArray());

    private static long Amount(long value) => Math.Clamp(value, 0, MaxAmount);
    private static int Tally(int value) => Math.Clamp(value, 0, MaxTally);
    private static double Finite(double value) => double.IsFinite(value) ? value : 0;
}
