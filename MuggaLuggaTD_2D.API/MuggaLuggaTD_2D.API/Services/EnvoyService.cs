using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The Deep Envoy (design earth-kingdom §4, queue earth-kingdom #2): once the Guided Path is done and a hero has reached
/// <see cref="EnvoyRules.HeroLevel"/>, she writes (<see cref="LetterKind.EnvoyCalls"/>) and her <see cref="QuestKind.Seek"/>
/// quest goes in the log, waiting in a region at least <see cref="EnvoyRules.MinHexes"/> hexes from the capital. It is
/// handed in through <see cref="QuestService.HandInAsync"/> (a company at rest in her region), which writes the unlock.
///
/// <para>Nothing ticks: she is checked lazily when the player reads their worlds (the map) or their quests (the Hall, the
/// map, a region). The quest's id is fixed per world (<see cref="EnvoyRules.QuestId"/>) and the quest table is unique on it,
/// so two checks at once add one quest. A season's end wipes the quest with the rest; the next check, with the new map,
/// picks her region again. <b>A check never throws</b>: the read it rides on stands.</para>
/// </summary>
public class EnvoyService
{
    private readonly ApplicationDbContext _context;
    private readonly IGameContentProvider _content;
    private readonly OtherWorldService _worlds;
    private readonly ISessionLog _sessionLog;
    private readonly ILogger<EnvoyService> _logger;
    private readonly LetterService? _letters;

    /// <summary>The clock, for tests.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    public EnvoyService(ApplicationDbContext context, IGameContentProvider content, OtherWorldService worlds, ISessionLog sessionLog,
        ILogger<EnvoyService> logger, LetterService? letters = null)
    {
        _context = context;
        _content = content;
        _worlds = worlds;
        _sessionLog = sessionLog;
        _logger = logger;
        _letters = letters;
    }

    /// <summary>
    /// Where the Envoy waits for this player, writing her letter and quest first if she is due now. Null when the Earth
    /// Kingdom is already open, she is not due yet, or there is nowhere for her to wait. <paramref name="force"/> skips the
    /// Path and level (Combat Debug, Development only).
    /// </summary>
    public async Task<string?> CheckAsync(Guid gameInstanceId, string userId, bool force = false)
    {
        if (string.IsNullOrEmpty(userId)) return null;
        try
        {
            const OtherWorld world = OtherWorld.Earth;
            if (await _worlds.IsUnlockedAsync(gameInstanceId, userId, world)) return null;

            string questId = EnvoyRules.QuestId(world);
            var taken = await _context.PlayerQuests.AsNoTracking()
                .FirstOrDefaultAsync(q => q.GameInstanceId == gameInstanceId && q.UserId == userId && q.OfferId == questId);
            if (taken != null && taken.HandedInAt != null)
            {
                // Handed in, yet the world is still sealed: an unlock that failed before the hand-in rolled back with it
                // (epic review, 2026-12-10). The quest is paid and gone from the log, so she can never be found again:
                // open the world now rather than leave the player shut out for good.
                if (await _worlds.UnlockAsync(gameInstanceId, userId, world, $"envoy {taken.Id} (repaired)"))
                    _logger.LogWarning("Envoy quest {Quest} was handed in by {User} in {Realm} without opening the world; opened it now.",
                        taken.Id, userId, gameInstanceId);
                return null;
            }
            if (taken != null) return taken.Offer.RegionId;

            // The Path first: it is a cheap read, and reading the heroes' levels parses the whole save, which every
            // worlds or quests read would otherwise do until the Path is walked.
            if (!force && !await PathDoneAsync(gameInstanceId, userId)) return null;
            int level = await TopHeroLevelAsync(gameInstanceId, userId);
            if (!force && !EnvoyRules.Due(pathDone: true, level)) return null;

            var row = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
            if (row == null) return null;
            var blob = JsonNode.Parse(row.GameData);
            var regions = WorldRegionBlob.ReadAllRegions(blob);
            int seed = blob?["WorldSeed"]?.GetValue<int>() ?? 0;
            var region = EnvoyRules.PickRegion(regions, userId, gameInstanceId.ToString(), seed);
            if (region == null) return null;

            long gold = Math.Max(10, RunRewardCalculator.Calculate(level, 1, _content.RunTuning, null, null).Gold);
            var offer = EnvoyRules.Offer(world, region.RegionId, level, gold);
            var now = Clock();
            var quest = new PlayerQuest { GameInstanceId = gameInstanceId, UserId = userId, OfferId = offer.Id, Offer = offer, AcceptedAt = now };
            _context.PlayerQuests.Add(quest);
            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                // Another read wrote her first (the unique index): that one is the quest.
                _context.Entry(quest).State = EntityState.Detached;
                return region.RegionId;
            }

            _sessionLog.Log("ENVOY-CALLS", $"user={userId} realm={gameInstanceId} region={region.RegionId} level={level}{(force ? " (debug)" : "")}");
            if (_letters != null)
                await _letters.SendAsync(gameInstanceId, userId, LetterKind.EnvoyCalls, now, $"envoy:{OtherWorldRules.Key(world)}:{quest.Id}",
                    region.RegionId, quest.Id.ToString(), detail: OtherWorldRules.Key(world));
            return region.RegionId;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Envoy check failed for {User} in {Realm}", userId, gameInstanceId);
            return null;
        }
    }

    /// <summary>Debug, Development only: forgets her quest (taken or handed in), so the next check writes again.</summary>
    public async Task<bool> DebugForgetAsync(Guid gameInstanceId, string userId)
    {
        string questId = EnvoyRules.QuestId(OtherWorld.Earth);
        var rows = await _context.PlayerQuests.Where(q => q.GameInstanceId == gameInstanceId && q.UserId == userId && q.OfferId == questId).ToListAsync();
        if (rows.Count == 0) return false;
        _context.PlayerQuests.RemoveRange(rows);
        await _context.SaveChangesAsync();
        return true;
    }

    /// <summary>Whether the Guided Path is done: every step recorded (the client's read of the path writes what it shows).</summary>
    private async Task<bool> PathDoneAsync(Guid gameInstanceId, string userId)
    {
        var progress = await _context.FirstStepsProgress.AsNoTracking()
            .FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
        return progress != null && GuidedPathRules.Current(progress.DoneSteps.ToList()) == null;
    }

    private async Task<int> TopHeroLevelAsync(Guid gameInstanceId, string userId)
    {
        var save = await MarchingArmy.LoadPlayerSaveAsync(_context, _logger, gameInstanceId, userId);
        var levels = save?.Characters?.Where(c => c != null).Select(c => (int)Math.Max(1, c.Level)).ToList();
        return levels == null || levels.Count == 0 ? 1 : levels.Max();
    }
}
