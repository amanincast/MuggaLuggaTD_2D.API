using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The other worlds and who may go (design earth-kingdom §2, Unity repo). The Earth Kingdom's unlock is a record the server
/// writes (the Deep Envoy's hand-in, queue item #2; the Combat Debug window in Development) and the client only reads.
/// The Riftborn's world and the Underworld keep none: they are read from the season (<see cref="RiftbornWorldService"/>,
/// <see cref="UnderworldService"/>). The Furnace keeps one too, and is shut whatever it says while its switch is off (<see cref="FurnaceSettings"/>).
/// Sending and recalling companies is <see cref="PartyService.PortalAsync"/> / <see cref="PartyService.RecallAsync"/>.
/// </summary>
public class OtherWorldService
{
    private readonly ApplicationDbContext _context;
    private readonly ISessionLog _sessionLog;
    private readonly UnderworldSettings? _underworld;
    private readonly FurnaceSettings? _furnace;

    public OtherWorldService(ApplicationDbContext context, ISessionLog sessionLog, UnderworldSettings? underworld = null, FurnaceSettings? furnace = null)
    {
        _furnace = furnace;
        _underworld = underworld;
        _context = context;
        _sessionLog = sessionLog;
    }

    /// <summary>
    /// Every other world, and whether this player has opened it. The Underworld and the Furnace are left out until their release (<see cref="UnderworldSettings"/>, <see cref="FurnaceSettings"/>). <paramref name="envoyRegionId"/>: where the Deep Envoy waits
    /// for the Earth Kingdom (<see cref="EnvoyService.CheckAsync"/>), so the map shows it sealed with her region named.
    /// </summary>
    public async Task<OtherWorldsResponse> ListAsync(Guid gameInstanceId, string userId, string? envoyRegionId = null)
    {
        var open = await _context.PlayerOtherWorlds.AsNoTracking()
            .Where(w => w.GameInstanceId == gameInstanceId && w.UserId == userId)
            .ToDictionaryAsync(w => w.World, w => w.UnlockedAt);
        var gate = await RiftbornWorldService.GateAsync(_context, gameInstanceId, userId);
        bool graves = await UnderworldService.IsOpenAsync(_context, _underworld, gameInstanceId);
        return new OtherWorldsResponse(OtherWorldRules.All
            .Where(info => info.World != OtherWorld.Underworld || _underworld is { Open: true })
            .Where(info => info.World != OtherWorld.Furnace || _furnace is { Open: true })
            .Select(info => info.World == OtherWorld.Riftborn
                ? new OtherWorldDto(info.Key, gate.Open && RiftbornWorldRules.GatePassed(gate.Won), null, Gate: gate)
                : info.World == OtherWorld.Underworld ? new OtherWorldDto(info.Key, graves, null)
                : open.TryGetValue(info.Key, out var at)
                ? new OtherWorldDto(info.Key, true, DateTime.SpecifyKind(at, DateTimeKind.Utc))
                : new OtherWorldDto(info.Key, false, null, info.World == OtherWorld.Earth ? envoyRegionId : null))
            .ToList());
    }

    /// <summary>Whether <paramref name="world"/> is open to this player.</summary>
    public Task<bool> IsUnlockedAsync(Guid gameInstanceId, string userId, OtherWorld world) =>
        IsOpenAsync(_context, gameInstanceId, userId, world, underworld: _underworld, furnace: _furnace);

    /// <summary>The one answer to "may this player go there", for every world.</summary>
    /// <param name="regions">The realm's regions, if the caller has the map in hand.</param>
    /// <param name="underworld">Whether the Underworld may open at all; without it, it is shut.</param>
    /// <param name="furnace">The same for the Furnace.</param>
    public static Task<bool> IsOpenAsync(ApplicationDbContext context, Guid gameInstanceId, string userId, OtherWorld world,
        IReadOnlyList<WorldRegionData>? regions = null, UnderworldSettings? underworld = null, FurnaceSettings? furnace = null)
    {
        if (world == OtherWorld.Riftborn) return RiftbornWorldService.IsOpenAsync(context, gameInstanceId, userId, regions);
        if (world == OtherWorld.Underworld) return UnderworldService.IsOpenAsync(context, underworld, gameInstanceId);
        if (world == OtherWorld.Furnace && furnace is not { Open: true }) return Task.FromResult(false);
        return IsKeptAsync(context, gameInstanceId, userId, world);
    }

    /// <summary>Whether this player's way in is written down, for a world that keeps one.</summary>
    private static Task<bool> IsKeptAsync(ApplicationDbContext context, Guid gameInstanceId, string userId, OtherWorld world)
    {
        string key = OtherWorldRules.Key(world);
        return context.PlayerOtherWorlds.AnyAsync(w => w.GameInstanceId == gameInstanceId && w.UserId == userId && w.World == key);
    }

    private static string KeptKey(OtherWorld world)
    {
        var info = OtherWorldRules.Info(world);
        return info.KeepsUnlock ? info.Key : throw new InvalidOperationException($"{info.Name} keeps no unlock: it is read from the season.");
    }

    /// <summary>Opens <paramref name="world"/> to this player. Idempotent: true only when it was sealed until now. Saves.</summary>
    public async Task<bool> UnlockAsync(Guid gameInstanceId, string userId, OtherWorld world, string why)
    {
        string key = KeptKey(world);
        if (await IsKeptAsync(_context, gameInstanceId, userId, world)) return false;
        var row = new PlayerOtherWorld { GameInstanceId = gameInstanceId, UserId = userId, World = key };
        _context.PlayerOtherWorlds.Add(row);
        try
        {
            await _context.SaveChangesAsync();
        }
        catch (DbUpdateException duplicate) when (Concurrency.IsUniqueViolation(duplicate))
        {
            // Two unlocks at once: the unique index kept one, which is all that was wanted. Only this row is let go: the
            // caller has its own changes in hand. Any other failure is thrown, so a hand-in that could not open the world
            // rolls back whole rather than being kept without it (epic review, 2026-12-10). Inside the hand-in's
            // transaction the failed insert does not abort the rest: EF Core saves behind a savepoint of its own and
            // rolls back to it (pinned on Postgres by ConcurrencyTests.AnUnlockThatLosesTheRace_InsideATransaction).
            _context.Entry(row).State = EntityState.Detached;
            return false;
        }
        _sessionLog.Log("WORLD-UNLOCK", $"user={userId} realm={gameInstanceId} world={key} why={why}");
        return true;
    }

    /// <summary>
    /// The season's close: every other world in the realm locks again, to be earned again through the road and the Deep
    /// Envoy (Mike, 2026-12-18; long-road §8). Companies abroad were already brought home by the party reset.
    /// </summary>
    public static async Task ResetRealmAsync(ApplicationDbContext context, Guid realmId) =>
        context.PlayerOtherWorlds.RemoveRange(await context.PlayerOtherWorlds.Where(w => w.GameInstanceId == realmId).ToListAsync());

    /// <summary>Seals <paramref name="world"/> again (Combat Debug only). Companies there stay until recalled.</summary>
    public async Task<bool> SealAsync(Guid gameInstanceId, string userId, OtherWorld world)
    {
        string key = KeptKey(world);
        var rows = await _context.PlayerOtherWorlds
            .Where(w => w.GameInstanceId == gameInstanceId && w.UserId == userId && w.World == key).ToListAsync();
        if (rows.Count == 0) return false;
        _context.PlayerOtherWorlds.RemoveRange(rows);
        await _context.SaveChangesAsync();
        _sessionLog.Log("WORLD-SEAL", $"user={userId} realm={gameInstanceId} world={key} (debug)");
        return true;
    }
}
