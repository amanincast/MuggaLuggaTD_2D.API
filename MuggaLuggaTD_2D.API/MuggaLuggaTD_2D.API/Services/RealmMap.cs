using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The one way to change a realm's map: read and written under <see cref="RealmLock"/>, and shown to the realm once it is
/// committed. Everything inside one lock works on the same parsed map, or an outer save would undo a nested one.
/// </summary>
public static class RealmMap
{
    private sealed class Held(WorldViewGameData row, JsonNode world)
    {
        public WorldViewGameData Row { get; } = row;
        public JsonNode World { get; } = world;
        public bool Told { get; set; }

        /// <summary>The players' land as it was when last read or written.</summary>
        public IReadOnlyDictionary<string, LandEndings.Holding> Land { get; set; } = LandEndings.PlayersLand(world);
        public IReadOnlySet<string> Overrun { get; set; } = LandEndings.Overrun(world);

        /// <summary>The regions with halls then, as they were (bases B9a).</summary>
        public IReadOnlyList<WorldRegionData> Halls { get; set; } = WithHalls(world);
    }

    /// <summary>
    /// The realm's map as it is now, to read and change; null when it has none yet. A tower raised since it was last written
    /// counts in it already, so nothing under the lock judges a region by an old rating.
    /// </summary>
    public static async Task<JsonNode?> LoadMapAsync(this RealmLock realm)
    {
        if (realm.Kept is Held held) return held.World;
        var row = await realm.Context.WorldViewGameData.FirstOrDefaultAsync(w => w.GameInstanceId == realm.Realm);
        if (row == null || string.IsNullOrEmpty(row.GameData) || JsonNode.Parse(row.GameData) is not { } world) return null;
        await RegionBuildService.BringUpToDateAsync(realm.Context, realm.Realm, world);
        realm.Kept = new Held(row, world);
        return world;
    }

    /// <summary>
    /// Writes the map <see cref="LoadMapAsync"/> gave, with whatever else is unsaved and what ends with any land a player
    /// lost (<see cref="LandEndings"/>), and shows it to the realm after the
    /// commit: once, as it ended, however often it was written.
    /// </summary>
    public static async Task SaveMapAsync(this RealmLock realm, IHubContext<GameHub>? hub)
    {
        if (realm.Kept is not Held held) throw new InvalidOperationException("The map is read under the lock before it is written.");
        await LandEndings.ApplyAsync(realm.Context, realm.Realm, held.Land, held.World, held.Overrun);
        held.Land = LandEndings.PlayersLand(held.World);
        held.Overrun = LandEndings.Overrun(held.World);
        KeepStudies(realm, held);
        held.Row.GameData = held.World.ToJsonString();
        held.Row.UpdatedAt = DateTime.UtcNow;
        await realm.Context.SaveChangesAsync();

        if (hub == null || held.Told) return;
        held.Told = true;
        realm.After(() => ShowAsync(hub, held.Row));
    }

    private static IReadOnlyList<WorldRegionData> WithHalls(JsonNode world) =>
        WorldRegionBlob.IsBasesWorld(world) ? WorldRegionBlob.ReadAllRegions(world).Where(r => r.Halls != null).ToList() : Array.Empty<WorldRegionData>();

    /// <summary>
    /// Land with halls changed hands, or a horde took or lost it: every path settles the workers after writing the map, so the
    /// studies they worked under until now are kept for that settle (<see cref="ApplicationDbContext.StudiesBefore"/>).
    /// </summary>
    private static void KeepStudies(RealmLock realm, Held held)
    {
        var now = WithHalls(held.World);
        bool moved = held.Halls.Any(before => WorldRegionBlob.FindRegion(held.World, before.RegionId) is not { } node
            || WorldRegionBlob.ReadRegion(node) is var after && (after.OwnerUserId != before.OwnerUserId || HordeRules.IsOverrun(after) != HordeRules.IsOverrun(before)));
        // The first change since the last settle: what stood before it is what was worked under.
        if (moved && realm.Context.StudiesBefore?.Realm != realm.Realm) realm.Context.StudiesBefore = (realm.Realm, held.Halls);
        held.Halls = now;
    }

    private sealed class Shown { public DateTime At { get; set; } }
    private static readonly ConcurrentDictionary<Guid, Shown> LastShown = new();

    /// <summary>
    /// Shows a committed map to the realm, unless a later one has been shown already: telling comes after the lock is let
    /// go, so a quicker change may have passed this one, and a game keeps whichever map it heard last.
    /// </summary>
    public static Task ShowAsync(IHubContext<GameHub> hub, WorldViewGameData row)
    {
        var map = new WorldViewGameDataUpdated(row.GameInstanceId, JsonSerializer.Deserialize<object>(row.GameData) ?? new { }, row.UpdatedAt);
        var shown = LastShown.GetOrAdd(row.GameInstanceId, _ => new Shown());
        // Sent off inside, so they leave in order; waited for outside, so a slow line holds up nobody.
        lock (shown)
        {
            if (row.UpdatedAt < shown.At) return Task.CompletedTask;
            shown.At = row.UpdatedAt;
            return hub.Clients.Group(row.GameInstanceId.ToString()).SendAsync("WorldViewGameDataUpdated", map);
        }
    }

    /// <summary>Tells the game now, or after the commit while this context holds a realm or waits its turn in it.</summary>
    public static Task TellAsync(this ApplicationDbContext context, Func<Task> tell)
    {
        if (context.HeldRealm is not { } held) return tell();
        held.After(tell);
        return Task.CompletedTask;
    }
}
