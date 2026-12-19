using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// An attempt at the Sovereign Beyond (design riftborn-world §9.2, Unity repo; next-direction #22), begun as any fight is: a run,
/// and a rift encounter to the client. It drops nothing and is never claimed; the pool, the attempts and what they pay are
/// <see cref="SovereignService"/>'s. Under the realm's lock, in the season.
/// </summary>
public partial class WorldPveService
{
    /// <summary>What waits at the centre: the same for everyone in the realm for as long as this waking lasts, but for the pool.</summary>
    public static RiftEncounterDto SovereignEncounter(Guid gameInstanceId, RiftbornWaking waking)
    {
        string key = SovereignRules.Key(gameInstanceId.ToString(), waking.SeasonNumber, waking.Number);
        return new RiftEncounterDto(Guid.Empty, RiftKind.Great, RiftRules.HeartIndex, OtherWorldRules.Id(OtherWorld.Riftborn),
            SovereignRules.StrengthOf(waking.Number).Level, RiftbornWorldRules.WaveTier, SovereignRules.Donor(key),
            SovereignRules.Modifiers(key), Empower: 0, SiteId: SovereignRules.SiteId, Key: key, Land: SovereignRules.Land(key),
            Sovereign: new SovereignEncounterDto(waking.Number, waking.Pool, waking.Left));
    }

    /// <summary>Spends one of the player's attempts and opens it with the company the request names.</summary>
    public async Task<(PveOutcome Outcome, Guid RunId, RiftEncounterDto? Encounter)> BeginSovereignAsync(
        Guid gameInstanceId, string userId, PveBeginRequest request)
    {
        if (!ContractMatches(request.SharedContractVersion, out var mismatch))
            return (mismatch, Guid.Empty, null);
        if (request.Empower != 0)
            return (new PveOutcome(PveError.NotPveTarget, "The Sovereign can't be empowered: it is as strong as it is."), Guid.Empty, null);
        if (_sovereign == null)
            return (new PveOutcome(PveError.LocationNotFound, "There is no such place."), Guid.Empty, null);

        // Sent again because its answer was lost: the same attempt, but never once a report of it is in (§9.4).
        if (!string.IsNullOrEmpty(request.AttemptKey))
        {
            var was = await _context.PveRuns.AsNoTracking().Where(r => r.GameInstanceId == gameInstanceId && r.UserId == userId
                && r.LocationId == request.SiteId && r.AttemptKey == request.AttemptKey).Select(r => (Guid?)r.Id).FirstOrDefaultAsync();
            if (was is { } runId)
            {
                var (same, over) = await _sovereign.AgainAsync(runId);
                return same != null
                    ? (new PveOutcome(PveError.None), runId, SovereignEncounter(gameInstanceId, same))
                    : (new PveOutcome(PveError.RunAlreadyClaimed, over!), Guid.Empty, null);
            }
        }

        // The company first, so a refusal for it spends nothing and ends nothing.
        var (company, fighters, unready) = await BeyondTheGateAsync(gameInstanceId, userId, request.PartyId);
        if (company == null) return (unready!, Guid.Empty, null);
        var (waking, why) = await _sovereign.StandingForAsync(gameInstanceId, userId);
        if (waking == null) return (new PveOutcome(PveError.NotPveTarget, why!), Guid.Empty, null);

        PartyService.ClearPurpose(company);
        var encounter = SovereignEncounter(gameInstanceId, waking);
        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LocationId = request.SiteId,
            LocationType = (int)RiftRules.SiteType,
            FighterIdsJson = MarchingArmy.WriteIds(fighters),
            StartedAt = _sovereign.Clock(),
            AttemptKey = request.AttemptKey,
            FightLevel = encounter.Level,
        };
        _context.PveRuns.Add(run);
        await _sovereign.SpendAsync(waking, run);
        await _context.SaveChangesAsync();

        _logger.LogInformation("Attempt at the Sovereign opened by {User} with {Company} (run {RunId}, waking {Number}, left {Left} of {Pool}).",
            userId, company.Name, run.Id, waking.Number, waking.Left, waking.Pool);
        return (new PveOutcome(PveError.None), run.Id, encounter);
    }

    /// <summary>
    /// The player gave an attempt up without a last word: it ends with what was reported. It has no loser, so nobody is Bloodied
    /// or taken (§9.2).
    /// </summary>
    public async Task<(PveOutcome Outcome, PveAbandonResponse? Response)> EndSovereignAsync(Guid gameInstanceId, string userId, Guid runId)
    {
        var (error, _) = _sovereign == null
            ? (SovereignError.NoSuchAttempt, null)
            : await _sovereign.ReportAsync(gameInstanceId, userId, runId, 0, final: true);
        return error == SovereignError.None
            ? (new PveOutcome(PveError.None), new PveAbandonResponse(new List<BloodiedDto>()))
            : (new PveOutcome(PveError.RunNotFound, "No such run for this player."), null);
    }
}
