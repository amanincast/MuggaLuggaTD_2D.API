using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// What ends with a player's hold on a region, however it was lost: to a siege, a faction, the wild, or by leaving the
/// realm (docs/design/bases.md §8, Unity repo). <see cref="RealmMap.SaveMapAsync"/> finds it by comparing the map with what
/// it was, so no path can forget it, and it is written with the map. What a holder has standing in a region (its
/// buildings, a siege of it) is to be cleared here.
///
/// <para>Not here: what everyone earns, and the workers, whom <see cref="SeasonScoreService.SettleAllAsync"/> pays and sends
/// home by the new map. A season's end clears the realm whole. Land a horde overruns is still its holder's, but its works stop.</para>
/// </summary>
public static class LandEndings
{
    /// <summary>A player's region: whose it is, and the level its works are raising it to (0: none).</summary>
    public readonly record struct Holding(string UserId, int FortifyingTo);

    /// <summary>The land no player can count on just now: a horde has overrun it (<see cref="WorldRegionBlob.Fall"/> leaves its holder).</summary>
    public static HashSet<string> Overrun(JsonNode world) =>
        WorldRegionBlob.ReadAllRegions(world).Where(r => !string.IsNullOrEmpty(r.OwnerUserId) && HordeRules.IsOverrun(r)).Select(r => r.RegionId).ToHashSet(StringComparer.Ordinal);

    public static Dictionary<string, Holding> PlayersLand(JsonNode world)
    {
        var land = new Dictionary<string, Holding>(StringComparer.Ordinal);
        if (world["Regions"] is not JsonArray regions) return land;
        foreach (var node in regions)
            if (node?["RegionId"]?.GetValue<string>() is { Length: > 0 } id && node["OwnerUserId"]?.GetValue<string>() is { Length: > 0 } owner)
                land[id] = new Holding(owner, node["FortifyingTo"]?.GetValue<int>() ?? 0);
        return land;
    }

    /// <summary>Ends what stood on the land as it was <paramref name="before"/> and no longer does. Saves nothing itself.</summary>
    public static async Task ApplyAsync(ApplicationDbContext context, Guid realm, IReadOnlyDictionary<string, Holding> before, JsonNode world,
        IReadOnlySet<string>? overrunBefore = null)
    {
        var now = PlayersLand(world);

        var lost = before.Where(b => now.GetValueOrDefault(b.Key).UserId != b.Value.UserId).Select(b => b.Key).ToList();
        foreach (var regionId in lost)
            if (WorldRegionBlob.FindRegion(world, regionId) is { } node) WorldRegionBlob.ClearFortifying(node);
        await RegionBuildService.ChangeHandsAsync(context, realm, world, lost);
        // Hunts are the holder's, from its village: none survive the land changing hands (bases B3b).
        await HuntService.ChangeHandsAsync(context, realm, lost);
        // So is its trouble, from the row and the map (bases B3c).
        await RegionTendingService.ChangeHandsAsync(context, realm, world, lost);

        // Whoever guarded it is driven off, from land a horde overran too, though that is still its holder's (bases B3d).
        var fallen = Overrun(world).Where(id => overrunBefore != null && !overrunBefore.Contains(id) && before.ContainsKey(id)).ToList();
        // Nobody besieges what its holder no longer has (bases B10a); the siege that took it is over by now.
        await BaseSiegeService.LandLostAsync(context, realm, world, lost.Concat(fallen).Distinct().ToList(), DateTime.UtcNow);
        await GuardEndings.ApplyAsync(context, realm, world, lost.Concat(fallen).Distinct().ToDictionary(id => id, id => before[id].UserId), DateTime.UtcNow);

        // Land held this season counts on the long road however it was lost.
        foreach (var theirs in lost.GroupBy(id => before[id].UserId, RoadRules.LandKey))
            await RoadRecord.NoteAsync(context, realm, theirs.Key, theirs.ToArray());

        // Works stopped on the map are over, and nothing is given back. Left to run until they were due, they would finish
        // works begun anew there meanwhile, which have their own time to take.
        var stopped = before.Where(b => b.Value.FortifyingTo > 0 && now.GetValueOrDefault(b.Key) != b.Value).Select(b => b.Key).ToList();
        if (stopped.Count == 0) return;
        var works = await context.RegionFortifications
            .Where(f => f.GameInstanceId == realm && f.State == FortificationState.UnderWay && stopped.Contains(f.RegionId))
            .ToListAsync();
        // Asked again of the rows in hand: the ones that just finished are done, though not saved yet.
        foreach (var work in works.Where(w => w.State == FortificationState.UnderWay && before[w.RegionId] == new Holding(w.UserId, w.ToLevel)))
        {
            work.State = FortificationState.Cancelled;
            work.ResolvedAt = DateTime.UtcNow;
        }
    }
}
