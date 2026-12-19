using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Hubs;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// Land in a bases realm taken by a siege, a player's (<see cref="BaseSiegeEndings"/>) or a faction's (<see cref="FactionService"/>): what its loser is
/// paid and given back, in the one order that is right. The realm is settled while the land is still the loser's, or their workers, purse and points
/// would be paid by a map where nothing of theirs stands; and what they are owed is read before the map is written, which clears it away
/// (<see cref="LandEndings"/>).
/// </summary>
public static class LandTransfer
{
    /// <param name="Returned">The goods a player was given back for what stood there.</param>
    /// <param name="Walked">Their companies that walked off unhurt.</param>
    public sealed record Loss(Dictionary<string, int> Returned, List<string> Walked);

    /// <summary>Takes the land from its holder and writes the map. What its new holder earns by it is the caller's to settle.</summary>
    /// <param name="capture">Hands the land over on the map, given its node and the land as it was.</param>
    /// <param name="because">Names the siege, for the goods' ledger.</param>
    public static async Task<Loss> TakeAsync(ApplicationDbContext context, SeasonScoreService? seasons, MaterialWalletService? wallet, IHubContext<GameHub>? hub,
        RealmLock realm, JsonNode world, string regionId, string loser, DateTime now, Func<JsonNode, WorldRegionData, Task> capture, string because)
    {
        var node = WorldRegionBlob.FindRegion(world, regionId)!;
        if (seasons != null) await seasons.SettleAllAsync(realm.Realm, world, now);

        var land = WorldRegionBlob.ReadRegion(node);
        var row = await context.RegionBuilds.FirstOrDefaultAsync(b => b.GameInstanceId == realm.Realm && b.RegionId == regionId);
        var returned = row == null ? new Dictionary<string, int>() : BuildingRules.OwedForLoss(RegionBuildService.PiecesOn(land, row).Pieces);

        await capture(node, land);
        await realm.SaveMapAsync(hub);

        var walked = !LandHolder.IsPlayer(loser) ? new List<string>()
            : await GuardEndings.WalkOffAsync(context, realm.Realm, world, regionId, loser, now);
        if (returned.Count > 0 && wallet != null)
            await wallet.GrantAsync(realm.Realm, loser, BaseSiegeService.Goods(returned), $"land lost region={regionId} {because}");
        return new Loss(returned, walked);
    }
}
