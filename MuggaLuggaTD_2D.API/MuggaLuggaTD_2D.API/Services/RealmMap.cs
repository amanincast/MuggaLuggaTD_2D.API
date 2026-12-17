using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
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
    }

    /// <summary>The realm's map as it is now, to read and change; null when it has none yet.</summary>
    public static async Task<JsonNode?> LoadMapAsync(this RealmLock realm)
    {
        if (realm.Kept is Held held) return held.World;
        var row = await realm.Context.WorldViewGameData.FirstOrDefaultAsync(w => w.GameInstanceId == realm.Realm);
        if (row == null || string.IsNullOrEmpty(row.GameData) || JsonNode.Parse(row.GameData) is not { } world) return null;
        realm.Kept = new Held(row, world);
        return world;
    }

    /// <summary>
    /// Writes the map <see cref="LoadMapAsync"/> gave, with whatever else is unsaved, and shows it to the realm after the
    /// commit: once, as it ended, however often it was written.
    /// </summary>
    public static async Task SaveMapAsync(this RealmLock realm, IHubContext<GameHub>? hub)
    {
        if (realm.Kept is not Held held) throw new InvalidOperationException("The map is read under the lock before it is written.");
        held.Row.GameData = held.World.ToJsonString();
        held.Row.UpdatedAt = DateTime.UtcNow;
        await realm.Context.SaveChangesAsync();

        if (hub == null || held.Told) return;
        held.Told = true;
        realm.After(() => hub.Clients.Group(realm.Realm.ToString()).SendAsync("WorldViewGameDataUpdated",
            new WorldViewGameDataUpdated(realm.Realm, JsonSerializer.Deserialize<object>(held.Row.GameData) ?? new { }, held.Row.UpdatedAt)));
    }

    /// <summary>Tells the game now, or after the commit while this context holds a realm.</summary>
    public static Task TellAsync(this ApplicationDbContext context, Func<Task> tell)
    {
        if (context.HeldRealm is not { } held) return tell();
        held.After(tell);
        return Task.CompletedTask;
    }
}
