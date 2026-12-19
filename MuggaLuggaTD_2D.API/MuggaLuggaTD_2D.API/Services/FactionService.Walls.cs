using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// A faction's siege of a player's base (bases B11b, next-direction #47). It musters as ever (<see cref="FactionSiegeRules.MusterHours"/>), and its holder may
/// fight it once at their walls meanwhile (<see cref="WorldPveService"/> begins and pays that fight): won, the army is gone; lost or left, the land falls at
/// once; run out of time or never fought, the muster's close decides by the hold and the dice.
/// </summary>
public partial class FactionService
{
    /// <summary>The army mustering against a region, or null.</summary>
    public Task<FactionSiege?> MusteringAgainstAsync(Guid gameInstanceId, string regionId) =>
        _context.FactionSieges.FirstOrDefaultAsync(s => s.GameInstanceId == gameInstanceId && s.RegionId == regionId && s.State == SiegeState.Mustering);

    /// <summary>The siege a fight at the walls was begun against, or null when a later begin took its place.</summary>
    public Task<FactionSiege?> FoughtInAsync(Guid gameInstanceId, Guid runId) =>
        _context.FactionSieges.FirstOrDefaultAsync(s => s.GameInstanceId == gameInstanceId && s.SortieRunId == runId);

    /// <summary>Its holder goes to fight it: it is held from now. A begin sent again keeps the hold it has, and is fought
    /// for all it is worth, whatever was said of the first. Saves nothing.</summary>
    public Task MeetAsync(FactionSiege siege, Guid runId, DateTime now)
    {
        siege.SortieRunId = runId;
        siege.SortieStartedAt ??= now;
        siege.WallsHeldUntil ??= now + WallsFight.Hold;
        siege.WallsFoughtOut = false;
        return BroadcastSiegeAsync(siege);
    }

    /// <summary>The army was beaten at the walls: it loses its whole march and is Bloodied. Under the caller's realm lock.</summary>
    public async Task BrokenAtTheWallsAsync(FactionSiege siege, JsonNode world, DateTime now)
    {
        siege.SortieWon = true;
        siege.State = SiegeState.Repelled;
        siege.ResolvedAt = now;
        if (await SettledAsync(_context, siege.GameInstanceId, siege.Faction, world, now) is { } row) ChargeForLoss(row, siege, now);
        await _context.SaveChangesAsync();
        await BroadcastSiegeAsync(siege);

        _sessionLog.Log("FACTION-SIEGE-BEATEN",
            $"instance={siege.GameInstanceId} siege={siege.Id} faction={siege.Faction} defender={siege.DefenderUserId} region={siege.RegionId} march={siege.March:F0}");
        if (_warLog != null)
            await _warLog.RecordAsync(siege.GameInstanceId, WarLogKind.SiegeBroken, siege.DefenderUserId, WarLogPrefix + siege.Faction, siege.RegionId, at: now,
                subjectName: TemperamentOf(siege.Faction).Name);
        // At most once a day, as often as a player is besieged at all (FactionSiegeRules.OncePerPlayerIn).
        if (_seasons != null) await _seasons.AwardAsync(siege.GameInstanceId, siege.DefenderUserId, SeasonDeed.SiegeRepelled);
    }

    private static void ChargeForLoss(FactionState row, FactionSiege siege, DateTime at)
    {
        row.Strength = Math.Max(0, row.Strength - FactionSiegeRules.SiegeCost(siege.March, fell: false));
        row.BloodiedUntilUtc = at + FactionStrengthRules.BloodiedFor;
    }

    /// <summary>
    /// Its holder lost the fight at their walls or gave it up: the land falls now. Told once the hold is over, or with <paramref name="ranOut"/> when that can
    /// be so, it was neither, and the muster's close decides.
    /// </summary>
    public Task LostAtTheWallsAsync(Guid gameInstanceId, Guid runId, DateTime now, bool ranOut) =>
        RealmLock.RunAsync(_context, gameInstanceId, async realm =>
        {
            if (await FoughtInAsync(gameInstanceId, runId) is not { IsLive: true, SortieWon: null } siege) return false;
            if (!NotedAsFoughtOut(siege, now, ranOut) && siege.Walls.IsHeld(now)) siege.SortieWon = false;
            await _context.SaveChangesAsync();
            await BroadcastSiegeAsync(siege);
            // Lost, or its muster closed while they fought: settled now rather than at the next sweep.
            await SettleDueSiegesCoreAsync(realm, gameInstanceId, now, null);
            return true;
        });

    /// <summary>Notes that a fight was neither won nor lost, if that can be so. Saves nothing.</summary>
    internal static bool NotedAsFoughtOut(FactionSiege siege, DateTime now, bool ranOut)
    {
        if ((!ranOut && siege.Walls.IsHeld(now)) || !siege.Walls.CanHaveRunOut(now)) return false;
        return siege.WallsFoughtOut = true;
    }

    /// <summary>
    /// Settles a siege of a player's base at <paramref name="at"/>, or now when its holder lost the fight at the walls. The map is the caller's to save, though
    /// land that falls has been written.
    /// </summary>
    private async Task SettleAtTheWallsAsync(RealmLock realm, FactionSiege siege, WorldRegionData region, List<WorldRegionData> regions, FactionState row,
        List<FactionState> rows, JsonNode world, int season, DateTime now, DateTime at, List<(FactionSiege Siege, string? Detail, int ResolveBefore)> settled, List<string> done, bool past)
    {
        string name = TemperamentOf(siege.Faction).Name, holder = siege.DefenderUserId;
        bool lost = siege.IsLostAtTheWalls(now);
        if (lost)
        {
            at = now;
            // Left without a word: nobody told the fight's own row.
            if (siege.SortieWon == null)
                await HordeReturnService.EndLeftFightAsync(_context, siege.GameInstanceId, FactionSiegeRules.SiteIdOf(siege.RegionId), holder, now);
            siege.SortieWon = false;
        }
        // Asked again at the close: while the army gathered its holder may have lost other land, and gone to sleep.
        else if (await BaseSiegeService.IsSparedAsync(_context, _presence, siege.GameInstanceId, season, holder, regions, at))
        {
            siege.State = SiegeState.Cancelled;
            siege.ResolvedAt = at;
            settled.Add((siege, null, region.Resolve));
            done.Add($"{name}'s siege of {siege.RegionId} was called off: its holder is away and lost other land.");
            return;
        }

        long hold = await HoldAgainstAsync(siege.GameInstanceId, region, regions, rows, siege.March, world, at);
        var result = lost ? new FactionSiegeResult { Fell = true } : FactionSiegeRules.Settle(siege.March, hold, _random.Next(1, 21));
        siege.FrozenHold = hold;
        siege.HoldIsSecret = true;
        siege.D20Roll = result.D20Roll;
        siege.ResolvedAt = at;
        string how = lost ? "its holder lost at the walls" : $"march {siege.March:N0} vs hold {hold:N0}{(result.BelowGate ? ", below the gate" : $", d20 {result.D20Roll}")}";
        if (!result.Fell)
        {
            siege.State = SiegeState.Repelled;
            ChargeForLoss(row, siege, at);
            settled.Add((siege, null, region.Resolve));
            done.Add($"{name}'s siege of {siege.RegionId} failed ({how}).");
            return;
        }

        siege.State = SiegeState.Won;
        row.Strength = Math.Max(0, row.Strength - FactionSiegeRules.SiegeCost(siege.March, fell: true));
        var loss = await LandTransfer.TakeAsync(_context, _seasons, _wallet, _hub, realm, world, siege.RegionId, holder, at, (node, _) =>
        {
            WorldRegionBlob.CaptureWreckedForFaction(node, siege.Faction, name, at);
            return Task.CompletedTask;
        }, $"faction siege={siege.Id}");
        if (_letters != null)
        {
            var letter = await _letters.AddAsync(siege.GameInstanceId, holder, LetterKind.SiegeResultOnYou, at, $"faction-siege:{siege.Id}:holder", null,
                SiegeLetter.Write(SiegeLetter.Lost, loss.Returned, loss.Walked), siege.RegionId, name);
            if (letter != null) realm.After(() => _letters.DeliverAsync(new[] { letter }));
            siege.LetterWritten = true;
        }
        settled.Add((siege, null, region.Resolve));
        done.Add($"{name} took {siege.RegionId} ({how}).");
        await SendTheTideAsync(siege, row, region, world, done, now, past);
    }

    /// <summary>The Drowned Court's tide in a bases realm: from land their siege has just taken, a raid goes on into a player's land beside it.</summary>
    private async Task SendTheTideAsync(FactionSiege siege, FactionState row, WorldRegionData taken, JsonNode world, List<string> done, DateTime now, bool past)
    {
        // A simulated turn sends no raids (Combat Debug): they would march today.
        if (past || _tending == null || !FactionSignatureRules.Has(siege.Faction, FactionSignature.TheTide)) return;
        var regions = WorldRegionBlob.ReadAllRegions(world);
        if (FactionSignatureRules.PickTide(siege.Faction, taken, regions, now, _random.NextDouble()) is not { } next) return;
        await SendRaidAsync(siege.GameInstanceId, row, next, FactionDecisionRules.SideOf(next, siege.Faction, regions), 1, world, new List<FactionRaid>(), done, now, "the tide");
    }
}
