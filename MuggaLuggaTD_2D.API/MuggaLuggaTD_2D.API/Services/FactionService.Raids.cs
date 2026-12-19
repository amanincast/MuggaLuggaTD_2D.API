using System.Text.Json.Nodes;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// A faction's raids in a bases realm (bases B11b, next-direction #47): against a player they go as trouble in the faction's colours, through
/// <see cref="RegionTendingService.SendRaidAsync"/>, and the land's own rules say how they fare. A raid pays what one that lands costs as it sets
/// out, and the rest if it is beaten (<see cref="RaidBeatenAsync"/>).
/// </summary>
public partial class FactionService
{
    /// <summary>
    /// Sends a raid into a player's region, pays for it and puts it on record: the cooldown and the stampede read the row, and nothing in a bases
    /// realm may read whether it won. Settles the owner's land, so read the regions again after it. Says whether it went.
    /// </summary>
    private async Task<bool> SendRaidAsync(Guid gameInstanceId, FactionState row, WorldRegionData land, int from, double share, JsonNode world,
        List<FactionRaid> recent, List<string> done, DateTime now, string? how)
    {
        string name = TemperamentOf(row.Faction).Name;
        double march = FactionDecisionRules.RaidMarch(row.Strength) * share;
        if (!await _tending!.SendRaidAsync(gameInstanceId, land.OwnerUserId, world, land.RegionId,
                new RaidOrder { Faction = row.Faction, From = from, Share = share, March = march }))
        {
            done.Add($"{name} found no way into {land.RegionId}.");
            return false;
        }

        row.Strength = Math.Max(0, row.Strength - FactionDecisionRules.RaidCost(march, true));
        var raid = new FactionRaid
        {
            GameInstanceId = gameInstanceId, Faction = row.Faction, RegionId = land.RegionId, DefenderUserId = land.OwnerUserId,
            DefenderFaction = FactionId.None, RaidedAt = now, March = Math.Round(march), ResolveAfter = land.Resolve
        };
        recent.Add(raid);
        _context.FactionRaids.Add(raid);
        done.Add($"{name} sent raiders into {land.RegionId} (march {march:F0}{(how == null ? "" : ", " + how)}).");
        _sessionLog.Log("FACTION-RAID-SENT",
            $"instance={gameInstanceId} faction={row.Faction} region={land.RegionId} defender={land.OwnerUserId} march={march:F0} from={from} how={how}");
        return true;
    }

    /// <summary>
    /// The Grimjaw's warband: from a raid of theirs that got through and still stands at their turn, a second goes into another region of the same
    /// player's. Once, whether or not there was anywhere to go. Returns whether the map changed.
    /// </summary>
    private async Task<bool> RideOnAsync(Guid gameInstanceId, List<FactionState> rows, JsonNode world, List<string> done, DateTime now)
    {
        var riders = rows.FirstOrDefault(r => FactionSignatureRules.Has(r.Faction, FactionSignature.Warband));
        if (riders == null) return false;

        bool changed = false;
        var struck = WorldRegionBlob.ReadAllRegions(world).Where(r => r.Troubles?.Any(FactionSignatureRules.MayRideOn) == true)
            .Select(r => r.RegionId).OrderBy(id => id, StringComparer.Ordinal).ToList();
        foreach (var id in struck)
        {
            // What its owner's guards did until now counts first.
            var owner = WorldRegionBlob.ReadRegion(WorldRegionBlob.FindRegion(world, id)!).OwnerUserId;
            changed |= await _tending!.SettleHoldersAsync(gameInstanceId, new[] { owner }, world, _tending.Clock());
            var regions = WorldRegionBlob.ReadAllRegions(world);
            var land = regions.First(r => r.RegionId == id);
            if (land.Troubles?.FirstOrDefault(FactionSignatureRules.MayRideOn) is not { } raid) continue;

            changed |= await _tending.ChangeTroubleAsync(gameInstanceId, owner, world, id, raid.Id, _tending.Clock(), (_, t) => t.RodeOn = true);
            if (FactionSignatureRules.PickRideOn(riders.Faction, land, regions, now) is not { } next) continue;
            int from = Enumerable.Range(0, 6).Where(side => next.Hex.Neighbour(side).Equals(land.Hex)).DefaultIfEmpty(-1).First();
            // On record, but not for this turn's cooldowns: the faction's own raid is another.
            await SendRaidAsync(gameInstanceId, riders, next, from, FactionSignatureRules.WarbandMarchShare, world, new List<FactionRaid>(), done, now,
                "the warband rode on");
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// The Bone Synod's dead in a bases realm: they wait out the truce of whoever took the land from them, then go for it once, as trouble. Land
    /// another faction took is raided as ever. Returns whether the map changed.
    /// </summary>
    private async Task<bool> RaiseTheDeadAsTroubleAsync(Guid gameInstanceId, List<FactionState> rows, List<WorldRegionData> regions, JsonNode world,
        List<FactionRaid> recent, List<(WarLogKind Kind, FactionRaid Raid, string Detail)> lines, List<string> done, DateTime now)
    {
        bool changed = false;
        var dead = rows.FirstOrDefault(r => FactionSignatureRules.Has(r.Faction, FactionSignature.TheDeadRise));
        foreach (var (regionId, node, lostAt) in WorldRegionBlob.Risen(world))
        {
            var region = regions.FirstOrDefault(r => r.RegionId == regionId);
            bool may = dead != null && region != null && FactionSignatureRules.MayRise(lostAt, now) && FactionSignatureRules.MayRaidBack(dead.Faction, region);
            if (may && region!.Ownership == LocationOwnership.Player)
            {
                // Under truce, or no room for them: they wait, as long as they may.
                if (SiegeRules.IsUnderTruce(region, now) || !FactionDecisionRules.TakesTrouble(region)) continue;
                changed = true;
                if (!await SendRaidAsync(gameInstanceId, dead!, region, FactionDecisionRules.SideOf(region, dead!.Faction, regions), 1, world, recent, done, now,
                        "the dead rose"))
                    continue;
            }
            else if (may)
            {
                double march = FactionDecisionRules.RaidMarch(dead!.Strength);
                Record(Strike(gameInstanceId, dead, region!, DefendingHold(region!, regions, rows, march, now), march, world, now, charged: true),
                    TemperamentOf(dead.Faction), "the dead rose", recent, lines, done);
            }
            WorldRegionBlob.ClearRisen(node);
            changed = true;
        }
        return changed;
    }
}
