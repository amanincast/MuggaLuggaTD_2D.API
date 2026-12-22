using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The Sovereign itself, before its Echo (design worlds-story §4.4, Unity repo): who may fight it, and what the realm gets from a win.
/// The fight is an ordinary run (<c>WorldPveService.SovereignFirst.cs</c>).
/// </summary>
public partial class SovereignService
{
    private static readonly string World = OtherWorldRules.Key(OtherWorld.Riftborn);

    private static IQueryable<LordFall> Falls(ApplicationDbContext context, Guid realm, int season) =>
        context.LordFalls.Where(f => f.GameInstanceId == realm && f.SeasonNumber == season && f.World == World);

    /// <summary>The realm's first win over the Sovereign this season, or null. It stands whatever became of whoever won it.</summary>
    public static Task<LordFall?> FirstFallAsync(ApplicationDbContext context, Guid realm, int season) =>
        Falls(context, realm, season).AsNoTracking().OrderBy(f => f.FellAt).ThenBy(f => f.UserId).FirstOrDefaultAsync();

    /// <summary>When this player felled the Sovereign itself this season, or null.</summary>
    public static Task<DateTime?> FelledAtAsync(ApplicationDbContext context, Guid realm, int season, string userId) =>
        Falls(context, realm, season).Where(f => f.UserId == userId && !f.GivenUp).Select(f => (DateTime?)f.FellAt).FirstOrDefaultAsync();

    /// <summary>When the Echo first wakes: 18 hours after the realm's first win. Null before that, or when the season ends too soon.</summary>
    private static DateTime? EchoWakesAt(LordFall? first, DateTime seasonEnds) =>
        first != null && SovereignRules.EchoWakes(first.FellAt) is var at && SovereignRules.MayWake(at, seasonEnds) ? at : null;

    private async Task<SovereignFirstDto> FirstViewAsync(Guid realm, int season, string userId, bool finished)
    {
        var first = await FirstFallAsync(_context, realm, season);
        var mine = await FelledAtAsync(_context, realm, season, userId);
        string? by = first == null ? null : (await PlayerNames.OfAsync(_context, new[] { first.UserId })).GetValueOrDefault(first.UserId);
        return new SovereignFirstDto(finished && mine == null, Utc(mine), Utc(first?.FellAt), by);
    }

    /// <summary>Why this player can't fight the Sovereign itself, or null.</summary>
    public async Task<string?> WhyNotFirstAsync(Guid realm, string userId)
    {
        var instance = await _context.GameInstances.AsNoTracking().FirstAsync(g => g.Id == realm);
        if (instance.SeasonHasExpired(Clock())) return "The season is over.";
        if (!await HasFinishedAsync(realm, instance.SeasonNumber, userId))
            return "Only those who have freed the last region of their road may stand against it.";
        return await FelledAtAsync(_context, realm, instance.SeasonNumber, userId) != null
            ? "You have felled the Sovereign this season. Its Echo is the realm's to fight." : null;
    }

    /// <summary>
    /// Writes down that this player felled the Sovereign, in the realm's turn. The realm's first win lifts its level cap, sets when the
    /// Echo wakes, and is told to everyone. Call it before the win is paid: what is won after the lift counts past the old cap.
    /// </summary>
    /// <returns>Whether it was the realm's first this season, and when the Echo first wakes; null when this player had felled it already.</returns>
    public async Task<(bool First, DateTime? EchoAt)?> FellAsync(Guid realm, string userId)
    {
        var now = Clock();
        var instance = await _context.GameInstances.AsNoTracking().FirstAsync(g => g.Id == realm);
        int season = instance.SeasonNumber;
        var mine = await Falls(_context, realm, season).FirstOrDefaultAsync(f => f.UserId == userId);
        if (mine is { GivenUp: false }) return null;

        bool first = !await Falls(_context, realm, season).AnyAsync();
        if (mine != null) mine.GivenUp = false;   // left and came back: when the realm first saw it fall does not move
        else _context.LordFalls.Add(mine = new LordFall { GameInstanceId = realm, SeasonNumber = season, World = World, UserId = userId, FellAt = now });
        await _context.SaveChangesAsync();
        var opened = first ? mine : (await FirstFallAsync(_context, realm, season))!;
        // An Echo can be there already: a realm whose first waking came before 2.75.0.
        var waking = await LastAsync(realm, season, tracked: false);
        var echoAt = Utc(waking == null ? EchoWakesAt(opened, instance.SeasonEndsAt)
            : waking.FellAt == null ? waking.WokeAt : NextOf(waking, instance.SeasonEndsAt));

        // Asked at each win, as it lifts once: a realm whose first win came before the setting was on gets its lift with the next.
        bool lifted = await RealmLevels.LiftAsync(_context, _sessionLog, _levelCap, realm, RealmLevels.Sovereign, now);
        _sessionLog.Log("SOVEREIGN-FELLED", $"realm={realm} season={season} user={userId} first={first} lifted={lifted} echo={echoAt:o}");

        if (_warLog != null)
            await _warLog.RecordAsync(realm, WarLogKind.SovereignFelled, userId, null, null, first ? "first" : "", now);
        if (first && _letters != null)
        {
            string? name = (await PlayerNames.OfAsync(_context, new[] { userId })).GetValueOrDefault(userId);
            foreach (var member in await MembersAsync(realm))
                await _letters.SendAsync(realm, member, LetterKind.SovereignFelled, now, $"sovereign:{season}:felled", actorName: name,
                    detail: echoAt?.ToString("o") ?? "");
        }
        if (first || lifted) await TellFelledAsync(realm, season);
        return (first, echoAt);
    }

    /// <summary>Tells the realm that the Sovereign itself has fallen here. What each client shows of it is its own to read again.</summary>
    private async Task TellFelledAsync(Guid realm, int season)
    {
        if (_hub == null) return;
        var waking = await LastAsync(realm, season, tracked: false);
        var told = new RiftbornSovereignChangedDto(season, waking?.Number ?? 0, waking?.Pool ?? 0, waking?.Left ?? 0, Utc(waking?.FellAt),
            await RealmLevels.CapAsync(_context, realm), realm, Felled: true);
        await _context.TellAsync(() => _hub.Clients.Group(realm.ToString()).SendAsync(ChangedEvent, told));
    }
}
