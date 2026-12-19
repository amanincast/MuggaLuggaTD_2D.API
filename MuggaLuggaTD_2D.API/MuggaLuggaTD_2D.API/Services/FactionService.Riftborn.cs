using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.SignalR;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The Riftborn (Invasions spec R8, phase 6).
///
/// <para><b>Seated by an eruption.</b> No world is generated with them: a Great Rift that nobody seals hands them its
/// region (<see cref="EruptAsync"/>). Wild land becomes theirs at once; held land, a player's or a faction's, gets a
/// Riftborn siege at once, through the same muster and settlement as any faction siege, its army half
/// again a normal siege's. Eruptions hand them land <see cref="RiftRules.EruptionLandCap"/> times a season; past that, an eruption is a
/// <b>surge</b>, raising their cap by a quarter for the rest of the season.</para>
///
/// <para><b>From then on</b> they are a faction like the others (<c>FactionData.json</c>), leaning hard toward
/// expanding into wild land of any tier: a plague, with no cap on their own spreading. Expanding costs them strength,
/// so fighting them back slows it. They are not scored, and a season's reset takes them with the map.</para>
/// </summary>
public partial class FactionService
{
    /// <summary>
    /// Erupts a Great Rift in <paramref name="regionId"/>: seizes, besieges or surges (<see cref="RiftRules.EruptionFor"/>).
    /// <paramref name="landErupted"/> is how many eruptions this season already handed the Riftborn land. Saves,
    /// broadcasts and records what it did; returns it.
    /// </summary>
    public Task<RiftEruption> EruptAsync(Guid gameInstanceId, string regionId, int landErupted, DateTime at) =>
        RealmLock.RunAsync(_context, gameInstanceId, realm => EruptCoreAsync(realm, gameInstanceId, regionId, landErupted, at));

    private async Task<RiftEruption> EruptCoreAsync(RealmLock realm, Guid gameInstanceId, string regionId, int landErupted, DateTime at)
    {
        var instance = await _context.GameInstances.FirstOrDefaultAsync(g => g.Id == gameInstanceId);
        var world = await realm.LoadMapAsync();
        if (instance == null || world == null) return RiftEruption.None;

        _cast = WorldRegionBlob.ReadCast(world);
        var regions = WorldRegionBlob.ReadAllRegions(world);
        var region = regions.FirstOrDefault(r => r.RegionId == regionId);
        var node = region == null ? null : WorldRegionBlob.FindRegion(world, regionId);
        if (region == null || node == null) return RiftEruption.None;

        var besieged = await BesiegedRegionsAsync(gameInstanceId);
        bool besiegeable = !besieged.Contains(regionId) && !SiegeRules.IsUnderTruce(region, at) &&
                           !FactionSiegeRules.SeasonIsClosing(at, instance.SeasonEndsAt) &&
                           (!IsPlayersBase(region) || await MayBesiegeAsync(instance, FactionId.Riftborn, region, regions, at, forced: false));
        var eruption = RiftRules.EruptionFor(region, landErupted, besiegeable);
        if (eruption == RiftEruption.None) return eruption;

        var rows = await SettleAsync(gameInstanceId, regions, at);
        var row = rows.FirstOrDefault(r => r.Faction == FactionId.Riftborn);
        if (row == null)
        {
            // The Riftborn's row is made by the eruption that brings them, empty: what they have comes with the land.
            row = new FactionState { GameInstanceId = gameInstanceId, Faction = FactionId.Riftborn, Strength = 0, SettledAtUtc = at };
            _context.FactionStates.Add(row);
            rows.Add(row);
        }

        string name = TemperamentOf(FactionId.Riftborn).Name;
        string? previousHolder = string.IsNullOrEmpty(region.OwnerUserId)
            ? (FactionStrengthRules.IsFaction(region.Faction) ? WarLogPrefix + region.Faction : null)
            : region.OwnerUserId;
        FactionSiege? siege = null;
        bool worldChanged = false;

        switch (eruption)
        {
            case RiftEruption.Seized:
            {
                WorldRegionBlob.ClaimForFaction(node, FactionId.Riftborn, name, at);
                region.Ownership = LocationOwnership.Enemy;
                region.OwnerUserId = string.Empty;
                region.OwnerDisplayName = name;
                region.Faction = FactionId.Riftborn;
                // They come through in force: the land arrives with the strength it supports.
                row.Strength = Math.Min(CapOf(row, regions), row.Strength + FactionStrengthRules.CapOf(region));
                row.SettledAtUtc = at;
                worldChanged = true;
                break;
            }
            case RiftEruption.Besieged:
            {
                // Everyone is told the march, and it is a fixed share of this: the company on guard is left out of it, and is met at the close.
                long hold = await HoldAgainstAsync(gameInstanceId, region, regions, rows, 0, world, at, withGuard: false);
                double march = RiftRules.EruptionMarch(hold);
                siege = new FactionSiege
                {
                    GameInstanceId = gameInstanceId,
                    SeasonNumber = instance.SeasonNumber,
                    Faction = FactionId.Riftborn,
                    RegionId = regionId,
                    DefenderUserId = previousHolder!,
                    March = Math.Round(march),
                    State = SiegeState.Mustering,
                    DeclaredAt = at,
                    MusterEndsAt = at + FactionSiegeRules.Muster
                };
                _context.FactionSieges.Add(siege);
                row.LastActedAtUtc = at;
                break;
            }
            case RiftEruption.Surged:
            {
                row.Surges++;
                row.Strength = Math.Min(CapOf(row, regions),
                    row.Strength + FactionStrengthRules.Cap(FactionId.Riftborn, regions) * FactionStrengthRules.SurgeBonus);
                row.SettledAtUtc = at;
                break;
            }
        }

        if (worldChanged) await realm.SaveMapAsync(_hub);
        else await _context.SaveChangesAsync();

        // Land changed hands: settle what everyone earned at the old rates first (see ActAsync).
        if (worldChanged && _seasons != null) await _seasons.SettleAllAsync(gameInstanceId, world, at);
        if (siege != null) await AnnounceDeclaredAsync(siege);

        _sessionLog.Log("RIFTBORN-ERUPT",
            $"instance={gameInstanceId} region={regionId} eruption={eruption} " +
            $"landErupted={landErupted} strength={row.Strength:F0} surges={row.Surges} march={siege?.March:F0}");
        return eruption;
    }
}
