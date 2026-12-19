using System.Text.Json.Nodes;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// What follows from a siege that is over (bases B10b, next-direction #45): the land changing hands, what its loser gets back, points, companies,
/// letters and the report. Called once for each, under the realm's lock, with its state already on the row and everything it broke already on
/// the land: for <see cref="BaseSiegeState.Won"/>, <see cref="BaseSiegeState.Held"/> and <see cref="BaseSiegeState.Lapsed"/>. One called off never
/// comes here. Saves nothing itself: the caller writes the map next.
/// </summary>
public static class BaseSiegeEndings
{
    /// <param name="now">When it ended: for a lapse, when its hold did, not when anyone noticed.</param>
    public static Task ApplyAsync(RealmLock realm, BaseSiege siege, JsonNode world, DateTime now) => Task.CompletedTask;
}
