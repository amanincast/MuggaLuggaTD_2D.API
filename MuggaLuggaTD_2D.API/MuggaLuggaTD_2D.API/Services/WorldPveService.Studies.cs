using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The run studies (bases B9b, docs/design/bases.md §5.2 and §8, Unity repo): what the player's studies lend a fight is worked out when
/// its run begins, stored on the run, sent to the fight, and used at the claim. Never read from the map again for that run.
/// </summary>
public partial class WorldPveService
{
    /// <summary>Stores what the studies lend on a run (before it is saved).</summary>
    public static void StoreStudies(PveRun run, RunStudies? studies) =>
        run.StudiesJson = studies == null ? null : JsonSerializer.Serialize(studies);

    /// <summary>What the studies lend this run; null with none, or for one that can't be read.</summary>
    public static RunStudies? StudiesOf(PveRun? run)
    {
        if (string.IsNullOrEmpty(run?.StudiesJson)) return null;
        try { return JsonSerializer.Deserialize<RunStudies>(run.StudiesJson) is { } studies && studies.Any() ? studies : null; }
        catch (JsonException) { return null; }
    }

    public async Task<RunStudies?> StudiesOfAsync(Guid runId) =>
        StudiesOf(await _context.PveRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId));

    /// <summary>
    /// Freezes the player's studies on a run just opened, in the begin's own transaction, as they stood at its start. Not on a leg of the
    /// delve: its boards rank every realm together (Mike, 2026-12-18). A rift's begin sent again answers with its first run, which keeps
    /// what it has.
    /// </summary>
    public async Task FreezeStudiesAsync(Guid gameInstanceId, string userId, Guid runId)
    {
        var run = await _context.PveRuns.FirstOrDefaultAsync(r => r.Id == runId && r.GameInstanceId == gameInstanceId && r.UserId == userId);
        if (run == null || run.StudiesJson != null || run.CoopFightId != null || DelveRules.IsSiteId(run.LocationId)) return;

        var map = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        var world = map == null ? null : JsonNode.Parse(map.GameData);
        if (world == null || !WorldRegionBlob.IsBasesWorld(world)) return;   // only a bases realm has halls

        // Nothing at work is written down too, or the same begin sent again would freeze what has come up since.
        var studies = RunStudies.Of(userId, WorldRegionBlob.ReadAllRegions(world).ToList(), run.StartedAt) ?? new RunStudies();
        StoreStudies(run, studies);
        await _context.SaveChangesAsync();
        if (studies.Any()) _logger.LogInformation("Run {RunId} begins with studies: {Studies}.", run.Id, string.Join(", ", studies.Lines()));
    }

    /// <summary>
    /// A claim's experience raised by its run's experience study. Its gold was worked out already, so that and the season's points never
    /// change with a study (§5.2).
    /// </summary>
    private async Task<PveClaimResponse?> LiftByStudiesAsync(Guid gameInstanceId, string userId, Guid runId, PveClaimResponse? paid)
    {
        if (paid is not { Experience: > 0 }) return paid;
        var run = await _context.PveRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId && r.GameInstanceId == gameInstanceId && r.UserId == userId);
        int percent = StudiesOf(run)?.Experience ?? 0;
        return percent <= 0 ? paid : paid with { Experience = RunStudies.Lift(paid.Experience, percent) };
    }
}
