using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// What becomes of a company whose guarded land falls (bases B3d, docs/design/bases.md §4.3, Unity repo): its order ends, and if it was
/// there it walks to the nearest land its player still holds, Bloodied. Nobody is taken captive. <see cref="LandEndings"/> calls it for
/// every way land is lost, a horde overrunning it included.
/// </summary>
public static class GuardEndings
{
    /// <summary>Ends every guard on this land: region to who held it until now. Saves nothing itself.</summary>
    public static async Task ApplyAsync(ApplicationDbContext context, Guid realm, JsonNode world, IReadOnlyDictionary<string, string> heldBy, DateTime now)
    {
        if (heldBy.Count == 0) return;
        var ids = heldBy.Keys.ToList();
        var guards = (await context.PlayerParties
                .Where(p => p.GameInstanceId == realm && p.AutoMode && p.AutoOrder == AutoOrder.Guard && p.AutoRegionId != null && ids.Contains(p.AutoRegionId))
                .ToListAsync())
            // Asked again of the rows in hand: one just handed back is not its guard, though not saved yet.
            .Where(p => p.AutoOrder == AutoOrder.Guard && heldBy.GetValueOrDefault(p.AutoRegionId ?? "") == p.UserId).ToList();
        if (guards.Count == 0) return;

        var regions = WorldRegionBlob.ReadAllRegions(world).ToList();
        var byHex = regions.GroupBy(r => r.Hex).ToDictionary(g => g.Key, g => g.First());
        foreach (var party in guards)
        {
            var lost = party.AutoRegionId!;
            bool there = party.AutoGuardSince != null && party.RegionId == lost;
            AutoFightService.HandBack(party);
            party.UpdatedAt = now;
            // Still on its way there: it walks on, and waits for its player where it ends.
            if (!there) continue;

            await AutoFightService.BloodyAsync(context, realm, party.UserId, MarchingArmy.ReadIds(party.CharacterIdsJson), now);
            var to = WalkAway(party, regions, byHex, now);
            context.Letters.Add(LetterService.Write(realm, party.UserId, LetterKind.GuardDriven, now, $"guard-driven:{party.Id}:{now.Ticks}",
                lost, party.Id.ToString(), null, $"{party.Name}|{to}", null));
        }
    }

    /// <summary>Sets it walking to the keep of the nearest land still its player's, by the road; where there is none it stays. Returns the region.</summary>
    private static string? WalkAway(PlayerParty party, IReadOnlyList<WorldRegionData> regions, IReadOnlyDictionary<HexCoord, WorldRegionData> byHex, DateTime now)
    {
        // Caught between two places of the land, it walks from the one it set out from.
        var from = party.SiteId ?? party.FromSiteId ?? party.ToSiteId;
        var here = regions.FirstOrDefault(r => r.RegionId == SiteSpec.RegionIdOf(from));
        if (here == null || RegionGenerator.Generate(here).FindSite(from) is not { } stands) return null;

        var roads = new List<(WorldRegionData Region, SiteSpec Keep, RoutePlan Road)>();
        foreach (var region in regions.Where(r => r.IsOwnedByPlayer(party.UserId) && r.RegionId != here.RegionId && !HordeRules.IsOverrun(r)))
        {
            var keep = RegionGenerator.Generate(region).Sites.FirstOrDefault(s => s.Type == LocationType.Castle);
            if (keep == null) continue;
            if (TravelRules.PlanRoute(hex => byHex.TryGetValue(hex, out var r) ? r : null!, here, stands.Cell, region, keep.Cell) is { } road)
                roads.Add((region, keep, road));
        }
        if (roads.Count == 0)
        {
            party.State = CompanyState.Idle;
            party.RegionId = here.RegionId;
            party.SiteId = stands.SiteId;
            party.FromSiteId = party.ToSiteId = null;
            party.DepartedAt = party.ArrivesAt = null;
            party.AmbushAt = party.SecondAmbushAt = null;
            party.HaltedAt = null;
            return null;
        }

        var nearest = roads.OrderBy(r => r.Road.Duration).ThenBy(r => r.Region.RegionId, StringComparer.Ordinal).First();
        party.State = CompanyState.Travelling;
        party.RegionId = here.RegionId;
        party.FromSiteId = stands.SiteId;
        party.ToSiteId = nearest.Keep.SiteId;
        party.SiteId = null;
        party.DepartedAt = now;
        party.ArrivesAt = now + nearest.Road.Duration;
        party.RouteJson = JsonSerializer.Serialize(nearest.Road.Legs);
        party.AmbushAt = party.SecondAmbushAt = null;
        party.HaltedAt = null;
        return nearest.Region.RegionId;
    }
}
