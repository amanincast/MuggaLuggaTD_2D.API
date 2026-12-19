using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// Owns the existence of a game instance's world.
///
/// <para>World generation used to be the client's job: it built the map and pushed the blob. With
/// regions that no longer works, because the server has to agree with the client about what is
/// inside a region in order to validate a claim against it. The server generates the world, and the
/// client renders what it is given.</para>
///
/// <para>The seed is derived from the instance id, so the same world is rebuilt rather than
/// remembered, and two servers handed the same instance would produce the same map.</para>
/// </summary>
public class WorldProvisioningService
{
    private readonly ApplicationDbContext _context;
    private readonly ILogger<WorldProvisioningService> _logger;

    /// <summary>
    /// Which rules a newly made world gets (<see cref="WorldRuleSets"/>). Stays 1 until bases are finished (next-direction
    /// #47), so a season's reset never ships half of them.
    /// </summary>
    public const string RuleSetSetting = "World:RuleSet";
    private readonly int _ruleSet;

    public WorldProvisioningService(ApplicationDbContext context, ILogger<WorldProvisioningService> logger, IConfiguration? configuration = null)
    {
        _context = context;
        _logger = logger;
        _ruleSet = WorldRuleSets.Read(configuration?.GetValue(RuleSetSetting, WorldRuleSets.Today) ?? WorldRuleSets.Today);
    }

    /// <summary>
    /// Returns the instance's world, generating it if it does not exist and regenerating it if its
    /// blob is older than <see cref="WorldRegionBlob.CurrentFormatVersion"/>.
    ///
    /// <para>Old worlds are regenerated rather than migrated. Format 1 is a flat list of locations
    /// with no regions to put them in; format 2 has regions, but its site overrides are keyed by ids
    /// the current generator assigns to different cells, so carrying them forward would mark the
    /// wrong sites cleared. Both are pre-release, and a migration for test realms would be code
    /// written to be used once and deleted.</para>
    /// </summary>
    /// <param name="ruleSet">The rules a world made here is played by, or null for the server's setting. A world that exists keeps its own.</param>
    public async Task<WorldViewGameData> EnsureWorldAsync(Guid gameInstanceId, int? ruleSet = null)
    {
        var ready = await _context.WorldViewGameData.FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        if (ready != null && WorldRegionBlob.IsRegionWorld(JsonNode.Parse(ready.GameData))) return ready;
        return await RealmLock.RunAsync(_context, gameInstanceId, _ => EnsureWorldCoreAsync(gameInstanceId, ruleSet));
    }

    private async Task<WorldViewGameData> EnsureWorldCoreAsync(Guid gameInstanceId, int? ruleSet)
    {
        var row = await _context.WorldViewGameData
            .FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);

        int staleVersion = 0;
        if (row != null)
        {
            var existing = JsonNode.Parse(row.GameData);
            if (WorldRegionBlob.IsRegionWorld(existing)) return row;

            staleVersion = WorldRegionBlob.GetFormatVersion(existing);
        }

        // Nothing built on an older map stands on this one.
        await RegionBuildService.ResetRealmAsync(_context, gameInstanceId);
        await HuntService.ResetRealmAsync(_context, gameInstanceId);
        await BaseSiegeService.ResetRealmAsync(_context, gameInstanceId);
        await RegionTendingService.ResetRealmAsync(_context, gameInstanceId);

        var world = await GenerateWorldAsync(gameInstanceId, ruleSet ?? _ruleSet);
        var json = world.ToJsonString();

        if (row == null)
        {
            row = new WorldViewGameData
            {
                GameInstanceId = gameInstanceId,
                GameData = json,
                Season = await SeasonOfAsync(gameInstanceId),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            _context.WorldViewGameData.Add(row);
            _logger.LogInformation("Generated a new region world for instance {Instance}.", gameInstanceId);
        }
        else
        {
            row.GameData = json;
            row.UpdatedAt = DateTime.UtcNow;
            _logger.LogWarning(
                "Instance {Instance} had a format {Stale} world; it has been regenerated at format {Current}.",
                gameInstanceId, staleVersion, WorldRegionBlob.CurrentFormatVersion);
        }

        await _context.SaveChangesAsync();
        return row;
    }

    private Task<int> SeasonOfAsync(Guid gameInstanceId) =>
        _context.GameInstances.Where(g => g.Id == gameInstanceId).Select(g => g.SeasonNumber).FirstOrDefaultAsync();

    /// <summary>
    /// Throws the current world away and generates the next season's, keeping the same instance and
    /// the same players. Used only by a season reset.
    ///
    /// <para>Everyone who belongs to the instance is seated afresh, because the map is new — which
    /// is the point of a reset. Rosters, inventories and progression are untouched; they live in
    /// player data, not in the world.</para>
    /// </summary>
    public async Task<WorldViewGameData> RegenerateWorldAsync(Guid gameInstanceId)
    {
        await RegionBuildService.ResetRealmAsync(_context, gameInstanceId);
        await HuntService.ResetRealmAsync(_context, gameInstanceId);
        await BaseSiegeService.ResetRealmAsync(_context, gameInstanceId);
        await RegionTendingService.ResetRealmAsync(_context, gameInstanceId);
        var world = await GenerateWorldAsync(gameInstanceId, _ruleSet);
        var json = world.ToJsonString();
        int season = await SeasonOfAsync(gameInstanceId);

        var row = await _context.WorldViewGameData
            .FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);

        if (row == null)
        {
            row = new WorldViewGameData
            {
                GameInstanceId = gameInstanceId,
                GameData = json,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            _context.WorldViewGameData.Add(row);
        }
        else
        {
            row.GameData = json;
            row.UpdatedAt = DateTime.UtcNow;
        }
        // Anyone still holding last season's map can no longer write it (Data/Seasons.cs).
        row.Season = season;

        await _context.SaveChangesAsync();
        _logger.LogInformation("Regenerated the world for instance {Instance} for a new season.", gameInstanceId);
        return row;
    }

    /// <summary>
    /// Gives a player a capital if they do not have one, for someone who joins a world that was
    /// generated before they arrived. Without this a late joiner would open the map with nowhere to
    /// stand and no supply line to anywhere.
    /// </summary>
    public async Task<bool> EnsureSeatAsync(Guid gameInstanceId, string userId, string? displayName)
    {
        // Asked on every read of the map, and nearly always seated already: only a newcomer holds the realm.
        var row = await EnsureWorldAsync(gameInstanceId);
        var seen = WorldRegionBlob.GetRegions(JsonNode.Parse(row.GameData));
        if (seen == null || IsSeated(seen, userId)) return false;
        return await RealmLock.RunAsync(_context, gameInstanceId, realm => SeatAsync(realm, gameInstanceId, userId, displayName));
    }

    private static bool IsSeated(JsonArray regions, string userId) =>
        regions.Any(region => region?["OwnerUserId"]?.GetValue<string>() == userId);

    private async Task<bool> SeatAsync(RealmLock realm, Guid gameInstanceId, string userId, string? displayName)
    {
        var regions = WorldRegionBlob.GetRegions(await realm.LoadMapAsync());
        if (regions == null || IsSeated(regions, userId)) return false;

        var seat = ChooseSeat(regions);
        if (seat == null)
        {
            _logger.LogWarning("No unclaimed region left to seat {User} in instance {Instance}.", userId, gameInstanceId);
            return false;
        }

        WorldRegionBlob.CaptureRegion(seat, userId, displayName);
        seat["IsCapital"] = true;
        seat["Entrenchment"] = StartingEntrenchment;
        seat["Tier"] = 1;
        seat["Biome"] = (int)BiomeType.Grassland;
        // A new seat starts overrun (Reclaiming, Mike 2026-11-10): the land is taken back before the game opens.
        WorldRegionBlob.SetHorde(seat, HordeRules.NewHorde(await RealmGoalService.RosterLevelAsync(_context, _logger, gameInstanceId, userId)));

        await realm.SaveMapAsync(hub: null);

        _logger.LogInformation("Seated {User} at {Region} in instance {Instance}.",
            userId, seat["RegionId"], gameInstanceId);
        return true;
    }

    private const int StartingEntrenchment = 2;

    /// <summary>
    /// Picks the unclaimed region furthest from every seat already taken, so a late joiner is not
    /// dropped on a neighbour's doorstep. Drawn from the generator's settlement band like the first
    /// seats (Reclaiming 2b), so a late joiner is not pushed out to the tier-4 rim just because it is
    /// furthest from everyone; the whole map only when the band has no free region left.
    /// </summary>
    private static JsonNode? ChooseSeat(JsonArray regions)
        => ChooseSeat(regions, inBandOnly: true) ?? ChooseSeat(regions, inBandOnly: false);

    private static JsonNode? ChooseSeat(JsonArray regions, bool inBandOnly)
    {
        var taken = new List<HexCoord>();
        foreach (var region in regions)
        {
            if (region?["IsCapital"]?.GetValue<bool>() == true)
            {
                taken.Add(new HexCoord(
                    region["Hex"]?["Q"]?.GetValue<int>() ?? 0,
                    region["Hex"]?["R"]?.GetValue<int>() ?? 0));
            }
        }

        JsonNode? best = null;
        int bestScore = -1;

        foreach (var region in regions)
        {
            if (region == null) continue;
            // Never in the wild middle of a bases world, even when the band is full (bases §3).
            if (!WorldRuleSets.IsInhabitable(WorldRegionBlob.ReadRegion(region))) continue;
            if ((LocationOwnership)(region["Ownership"]?.GetValue<int>() ?? 0) != LocationOwnership.Neutral) continue;

            var hex = new HexCoord(
                region["Hex"]?["Q"]?.GetValue<int>() ?? 0,
                region["Hex"]?["R"]?.GetValue<int>() ?? 0);
            if (inBandOnly && !WorldMapGenerator.InSettlementBand(hex)) continue;

            int score = taken.Count == 0 ? 0 : taken.Min(t => HexCoord.Distance(hex, t));
            if (score <= bestScore) continue;

            bestScore = score;
            best = region;
        }

        return best;
    }

    private async Task<JsonObject> GenerateWorldAsync(Guid gameInstanceId, int ruleSet)
    {
        var instance = await _context.GameInstances
            .Include(g => g.Owner)
            .Include(g => g.PlayerGameData)
            .FirstOrDefaultAsync(g => g.Id == gameInstanceId);

        var seats = new List<WorldMapGenerator.PlayerSeat>();

        if (instance != null)
        {
            seats.Add(new WorldMapGenerator.PlayerSeat(instance.OwnerId, instance.Owner?.UserName));

            // Everyone who already has a foothold in this instance is seated with the owner, so a
            // world generated for a group does not hand the first caller the only capital.
            foreach (var player in instance.PlayerGameData)
            {
                if (player.UserId == instance.OwnerId) continue;
                if (seats.Any(s => s.UserId == player.UserId)) continue;
                seats.Add(new WorldMapGenerator.PlayerSeat(player.UserId, null));
            }
        }

        // The season is folded into the seed so a realm that resets gets a genuinely new map
        // rather than the same one it just finished, which would make a reset a memory wipe.
        int seed = SeedFor(gameInstanceId, instance?.SeasonNumber ?? 1);
        // The rule set goes in, not on afterwards: a bases world lays out its tiers, seats and factions its own way (bases §3).
        var regions = WorldMapGenerator.Generate(seed, seats, ruleSet: ruleSet);
        // Every seat starts overrun, in every season (Reclaiming, Mike 2026-11-10: "the same even when a new season
        // starts"). The ramp starts at the player's level, so a returning roster still has a fight on its hands.
        foreach (var capital in regions.Where(r => r.IsCapital && !string.IsNullOrEmpty(r.OwnerUserId)))
            capital.Horde = HordeRules.NewHorde(await RealmGoalService.RosterLevelAsync(_context, _logger, gameInstanceId, capital.OwnerUserId));
        // So does all the wild land between them (Reclaiming phase 2, row P2-1): a horde by its tier, which anyone may
        // cleanse. A late joiner seated on wild land gets a seat's horde in its place (EnsureSeatAsync).
        foreach (var wild in regions.Where(HordeRules.IsWildLand))
            wild.Horde = HordeRules.NewWildHorde(wild.Tier);
        // The cast the generator seated (Factions 2): three drawn from the seed, recorded so every reader agrees.
        return WorldRegionBlob.BuildWorld(seed, regions, WorldMapGenerator.CastFor(seed, regions));
    }

    /// <summary>
    /// A stable seed for an instance. Derived from the id rather than stored so the same world can
    /// always be rebuilt from nothing but the instance itself.
    /// </summary>
    public static int SeedFor(Guid gameInstanceId) => SeedFor(gameInstanceId, 1);

    /// <summary>
    /// The seed for one season of an instance. Season 1 is the instance seed unchanged, so a realm
    /// that has never reset keeps the world it already has.
    /// </summary>
    public static int SeedFor(Guid gameInstanceId, int seasonNumber)
    {
        var bytes = gameInstanceId.ToByteArray();
        ulong folded = 0;
        for (int i = 0; i < bytes.Length; i++)
            folded = (folded * 31) + bytes[i];

        // Season 1 folds nothing in, so a realm that has never reset keeps the world it has.
        if (seasonNumber > 1)
            folded = (folded * 31) + (ulong)seasonNumber;

        return (int)(uint)new DeterministicRandom(folded).NextUInt64();
    }
}
