using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// A faction's army fought at the walls (bases B11b, <see cref="FactionSiegeRules"/>): the land's holder fights it on their own base, once, while it musters, as
/// they would a horde (<see cref="BeginUprisingAsync"/>). What becomes of the siege is <see cref="FactionService"/>'s; begin, claim and giving up change it under the
/// realm's lock.
/// </summary>
public partial class WorldPveService
{
    /// <summary>Goes to fight it, with a company at rest in the region that is led by hand.</summary>
    public Task<(PveOutcome Outcome, Guid RunId)> BeginFactionSiegeAsync(Guid gameInstanceId, string userId, PveBeginRequest request) =>
        RealmLock.RunAsync(_context, gameInstanceId, async realm =>
        {
            if (!ContractMatches(request.SharedContractVersion, out var mismatch)) return (mismatch, Guid.Empty);
            var world = await realm.LoadMapAsync();
            if (world == null || _tending == null || _factions == null || FactionSiegeRules.RegionIdOf(request.SiteId) is not { } regionId)
                return (new PveOutcome(PveError.WorldNotFound, "World view data not found."), Guid.Empty);

            var now = _tending.Clock();
            var region = WorldRegionBlob.FindRegion(world, regionId) is { } node ? WorldRegionBlob.ReadRegion(node) : null;
            var siege = await _factions.MusteringAgainstAsync(gameInstanceId, regionId);
            if (FactionSiegeRules.WhyNotAtTheWalls(region, userId, siege?.MusterEndsAt, siege?.WallsHeldUntil, now) is { } why)
                return (new PveOutcome(PveError.SiteClosed, why), Guid.Empty);

            var (refused, company, fighters) = await CompanyForTheWallsAsync(gameInstanceId, userId, world, region!, request.PartyId);
            if (refused != null) return (refused, Guid.Empty);

            var run = await OpenAtTheWallsAsync(gameInstanceId, userId, request.SiteId, region!, company!, fighters, now, siege!.DeclaredAt);
            await _factions.MeetAsync(siege, run.Id, now);
            await _context.SaveChangesAsync();
            _logger.LogInformation("Faction siege run {RunId} opened by {User} at {Region} against {Faction} (level {Level}).", run.Id, userId, regionId, siege.Faction, run.FightLevel);
            return (new PveOutcome(PveError.None), run.Id);
        });

    /// <summary>The army was beaten at the walls: it is gone, and the fight pays a camp's clear.</summary>
    private async Task<(PveOutcome Outcome, PveClaimResponse? Response, JsonNode? World)> ClaimFactionSiegeAsync(
        RealmLock realm, Guid gameInstanceId, string userId, PveRun run, PveClaimRequest request)
    {
        var world = await realm.LoadMapAsync();
        if (world == null || _tending == null || _factions == null) return (new PveOutcome(PveError.WorldNotFound, "World view data not found."), null, null);
        // The land first, and kept whatever becomes of the claim.
        var now = _tending.Clock();
        if (await _tending.SettleOwnerAsync(gameInstanceId, userId, world, now)) await realm.SaveMapAsync(_hub);

        if ((now - run.StartedAt) < TroubleRoad.LeastFight)
            return (new PveOutcome(PveError.RunTooFast, "That fight was over sooner than an army can come to the walls."), null, null);

        var siege = await _factions.FoughtInAsync(gameInstanceId, run.Id);
        var region = WorldRegionBlob.FindRegion(world, FactionSiegeRules.RegionIdOf(run.LocationId)!) is { } node ? WorldRegionBlob.ReadRegion(node) : null;
        string? why = region?.IsOwnedByPlayer(userId) != true ? "That land is no longer yours."
            : siege is not { IsLive: true, SortieWon: null } ? "That army is gone."
            : !siege.Walls.IsHeld(now) ? "The fight went on too long: the army got past you."
            : null;
        await TakeRunAsync(run, now);
        if (why != null)
        {
            // Beaten too late is fought to the end, not left.
            if (siege is { IsLive: true, SortieWon: null } && FactionService.NotedAsFoughtOut(siege, now, ranOut: false)) await _context.SaveChangesAsync();
            return (new PveOutcome(PveError.SiteClosed, why), null, null);
        }

        await _factions.BrokenAtTheWallsAsync(siege!, world, now);
        var response = await PayAtTheWallsAsync(gameInstanceId, userId, run, request, region!, 1, "faction-siege-claim");
        _logger.LogInformation("The army of {Faction} at {Region} was beaten at the walls by {User} (run {RunId}): {Xp} XP, {Gold} gold.", siege!.Faction, region!.RegionId,
            userId, run.Id, response.Experience, response.Gold);
        return (new PveOutcome(PveError.None), response, world);
    }

    private async Task<PvePayDto?> FactionSiegePayPreviewAsync(Guid gameInstanceId, string siteId)
    {
        string regionId = FactionSiegeRules.RegionIdOf(siteId)!;
        var map = await _context.WorldViewGameData.AsNoTracking().Where(w => w.GameInstanceId == gameInstanceId).Select(w => w.GameData).FirstOrDefaultAsync();
        if (map == null || _factions == null || WorldRegionBlob.FindRegion(JsonNode.Parse(map), regionId) is not { } node
            || await _factions.MusteringAgainstAsync(gameInstanceId, regionId) is not { } siege) return null;
        var region = WorldRegionBlob.ReadRegion(node);
        var pay = PriceAtTheWalls(region, 1);
        return new PvePayDto(pay.Experience, pay.Gold, FactionSiegeRules.Bands(region, siege.March).Sum(b => b.Size));
    }
}
