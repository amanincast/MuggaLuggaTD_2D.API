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
        // Who guards each is asked before any order ends: a second company under the same order only hunted there.
        var keepers = ids.Select(id => AutoFightService.GuardOf(guards, id)?.Id).OfType<Guid>().ToHashSet();
        foreach (var party in guards)
        {
            var lost = party.AutoRegionId!;
            bool there = party.AutoGuardSince != null && party.RegionId == lost;
            AutoFightService.HandBack(party);
            party.UpdatedAt = now;
            // Still on its way there: it walks on, and waits for its player where it ends.
            if (!there) continue;

            bool drivenOff = keepers.Contains(party.Id);
            if (drivenOff) await AutoFightService.BloodyAsync(context, realm, party.UserId, MarchingArmy.ReadIds(party.CharacterIdsJson), now);
            var to = WalkAway(party, regions, byHex, now);
            context.Letters.Add(LetterService.Write(realm, party.UserId, LetterKind.GuardDriven, now, $"guard-driven:{party.Id}:{now.Ticks}",
                lost, party.Id.ToString(), null, $"{party.Name}|{to}{(drivenOff ? "" : "|" + Unhurt)}", null));
        }
    }

    /// <summary>The third part of the letter's detail for a company that only hunted there.</summary>
    private const string Unhurt = "unhurt";

    /// <summary>
    /// Land taken by siege (bases B10b): the loser's other companies in it walk to the nearest land still theirs, unhurt. One only crossing it walks on;
    /// one out with a caravan keeps to its road; one besieging from there stays until that siege is over (<see cref="BaseSiegeEndings"/>). Returns their
    /// names. Saves nothing itself.
    /// </summary>
    public static async Task<List<string>> WalkOffAsync(ApplicationDbContext context, Guid realm, JsonNode world, string regionId, string userId, DateTime now)
    {
        var besieging = await context.BaseSieges.Where(s => s.GameInstanceId == realm && s.AttackerUserId == userId && s.State == BaseSiegeState.Live)
            .Select(s => s.CompanyId).ToListAsync();
        var theirs = await context.PlayerParties.Where(p => p.GameInstanceId == realm && p.UserId == userId && p.WorldId == null).OrderBy(p => p.SortOrder).ToListAsync();
        var walked = new List<string>();
        foreach (var party in theirs.Where(p => p.CaravanQuestId == null && !besieging.Contains(p.Id)))
        {
            bool there = party.State switch
            {
                CompanyState.Idle => party.RegionId == regionId,
                CompanyState.Travelling or CompanyState.Returning =>
                    SiteSpec.RegionIdOf(party.FromSiteId) == regionId && SiteSpec.RegionIdOf(party.ToSiteId) == regionId,
                _ => false
            };
            if (!there) continue;
            WalkAway(party, world, now);
            party.UpdatedAt = now;
            walked.Add(party.Name);
        }
        return walked;
    }

    internal static string? WalkAway(PlayerParty party, JsonNode world, DateTime now)
    {
        var regions = WorldRegionBlob.ReadAllRegions(world).ToList();
        return WalkAway(party, regions, regions.GroupBy(r => r.Hex).ToDictionary(g => g.Key, g => g.First()), now);
    }

    /// <summary>Sets it walking to the keep of the nearest land still its player's, by the road; where there is none it stays. Returns the region.</summary>
    private static string? WalkAway(PlayerParty party, IReadOnlyList<WorldRegionData> regions, IReadOnlyDictionary<HexCoord, WorldRegionData> byHex, DateTime now)
    {
        // Caught between two places of the land, it walks from the one it set out from.
        var from = party.SiteId ?? party.FromSiteId ?? party.ToSiteId;
        var here = regions.FirstOrDefault(r => r.RegionId == SiteSpec.RegionIdOf(from));
        if (here == null) return null;
        // The works are cleared before this: one that stood at a farm sets out from the Keep.
        var layout = RegionGenerator.Generate(here);
        if ((layout.FindSite(from) ?? layout.Sites.FirstOrDefault(s => s.Type == LocationType.Castle)) is not { } stands) return null;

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
