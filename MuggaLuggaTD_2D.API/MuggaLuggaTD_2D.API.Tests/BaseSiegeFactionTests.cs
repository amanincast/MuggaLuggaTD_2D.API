using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>A player besieges a faction's land (B11): its base is worked out and frozen, a win takes it, and a faction is never treated as a user.</summary>
public partial class BaseSiegeTests
{
    private async Task SetUpFactionAsync(FactionId faction = FactionId.Ashkin)
    {
        await SetUpAsync();
        await ChangeWorldAsync(world =>
        {
            var node = WorldRegionBlob.FindRegion(world, "r2")!;
            node["Ownership"] = (int)LocationOwnership.Enemy;
            node["OwnerUserId"] = "";
            node["OwnerDisplayName"] = FactionCatalog.Of(faction).Title;
            node["Faction"] = (int)faction;
            node["Entrenchment"] = 2;
        });
        _db.FactionStates.Add(new FactionState { GameInstanceId = _realm, Faction = faction, Strength = 1000, SettledAtUtc = _now });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task AFactionsLand_IsBesiegedWithTheBaseItBuilt()
    {
        await SetUpFactionAsync();
        var map = WorldRegionBlob.ReadAllRegions(await _db.ReadWorldAsync(_realm)).ToList();
        var land = map.Single(r => r.RegionId == "r2");
        var quote = await QuoteAsync("r2");
        Assert.Null(quote.Refusal);
        Assert.Equal(BaseSiegeRules.Strength(land, map, 0, _now), quote.Strength);

        var run = await BegunAsync("r2");
        Assert.Equal("The Ashkin", run.OwnerName);
        Assert.Equal(3, run.KeepLevel);   // deep roots
        Assert.Equal(FactionBaseRules.PiecesOf(land, map).Count(p => BuildingRules.Of(p.Kind).Fights), run.Pieces.Count);
        Assert.True(run.SoldierCount > 0);
        Assert.Empty(run.Guards);
        Assert.Equal("faction:Ashkin", (await RowAsync()).DefenderUserId);
        Assert.Empty(await _db.Letters.AsNoTracking().Where(l => l.UserId != Attacker).ToListAsync());
    }

    [Fact]
    public async Task AFactionsLandWon_IsTheirs_Bare_AndPaysPoints()
    {
        await SetUpFactionAsync();
        var run = await BegunAsync("r2");
        _now = run.WinFrom;
        Assert.Equal("Won", (await ClaimAsync(run.SiegeId, true, run.Pieces[0].Id)).State);
        var land = await RegionAsync("r2");
        Assert.True(land.IsOwnedByPlayer(Attacker));
        Assert.Equal(1, land.Entrenchment);
        Assert.Equal(0, DefenceRules.BuiltAt(land, WorldRegionBlob.ReadAllRegions(await _db.ReadWorldAsync(_realm)).ToList(), _now));
        Assert.True((await RowAsync()).AttackerPoints > 0);
        Assert.Equal("The Ashkin", (await EndingsOf(_db, _hub, () => _now).ReportAsync(_realm, Attacker, run.SiegeId))!.DefenderName);
    }

    [Fact]
    public async Task AFactionThatHolds_IsShielded_LosesALittleStrength_AndIsPaidNothing()
    {
        await SetUpFactionAsync();
        var run = await BegunAsync("r2");
        _now = _now.AddMinutes(14);
        var wall = run.Pieces.First(p => BuildingRules.Of(p.Kind).IsWall);
        var held = await ClaimAsync(run.SiegeId, false, wall.Id);
        Assert.Equal("Held", held.State);
        Assert.Equal(new[] { wall.Id }, held.BrokenPieceIds);
        Assert.Null((await RowAsync()).DefenderPoints);
        Assert.DoesNotContain(await _db.SeasonScores.AsNoTracking().ToListAsync(), s => s.UserId.StartsWith("faction:"));
        Assert.Equal(1000 * (1 - FactionBaseRules.HeldCost), (await _db.FactionStates.AsNoTracking().SingleAsync()).Strength, 3);
        Assert.Equal("r2", Assert.Single((await Service.ListAsync(_realm)).Shields).RegionId);
        Assert.Contains("held against a siege", (await QuoteAsync("r2")).Refusal);
    }

    [Fact]
    public async Task AFactionsLandLostAnotherWay_CallsTheSiegeOff()
    {
        await SetUpFactionAsync();
        var run = await BegunAsync("r2");
        await ChangeWorldAsync(w => WorldRegionBlob.FindRegion(w, "r2")!["Faction"] = (int)FactionId.Grimjaw);
        _now = run.WinFrom;
        Assert.Equal("CalledOff", (await ClaimAsync(run.SiegeId, true)).State);
        Assert.Equal(Rich, (await PurseAsync()).Timber);
    }

    [Fact]
    public async Task AFactionsKeep_IsNoOrdinaryFight_InABasesRealmOnly()
    {
        await SetUpFactionAsync();
        var land = await RegionAsync("r2");
        Assert.Equal("The Ashkin hold this Keep. Lay siege to it.", FactionBaseRules.WhyNotFought(land, LocationType.Castle));
        Assert.Null(FactionBaseRules.WhyNotFought(land, LocationType.Dungeon));
        land.RuleSet = WorldRuleSets.Today;
        Assert.Null(FactionBaseRules.WhyNotFought(land, LocationType.Castle));
    }
}
