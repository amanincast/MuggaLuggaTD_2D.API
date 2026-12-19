using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD_2D.API.Data;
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
        // What it regrew in the meantime counts before the share is taken.
        double cap = FactionStrengthRules.Cap(FactionId.Ashkin, WorldRegionBlob.ReadAllRegions(await _db.ReadWorldAsync(_realm)));
        double settled = FactionStrengthRules.Settle(1000, _now.AddMinutes(-14), _now, cap, null);
        Assert.Equal(settled * (1 - FactionBaseRules.HeldCost), (await _db.FactionStates.AsNoTracking().SingleAsync()).Strength, 3);
        Assert.Contains(await _db.WarLog.AsNoTracking().ToListAsync(), e => e.Kind == WarLogKind.SiegeRepelled.ToString() && e.SubjectName == "The Ashkin");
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
    public async Task AnAttackerWhoLeavesTheRealm_WritesNoLetterToAFaction()
    {
        await SetUpFactionAsync();
        await BegunAsync("r2");
        await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            Assert.True(await BaseSiegeService.LeaveAsync(realm, Attacker, await realm.LoadMapAsync(), _now, _hub));
            await _db.SaveChangesAsync();
            return 0;
        });
        Assert.DoesNotContain(await _db.Letters.AsNoTracking().ToListAsync(), l => l.UserId.StartsWith("faction:"));
    }

    [Fact]
    public async Task EachOfAFactionsRegions_PaysPointsOnceADay()
    {
        await SetUpFactionAsync();
        var run = await BegunAsync("r2");
        _now = run.WinFrom;
        await ClaimAsync(run.SiegeId, true);
        int first = (await RowAsync()).AttackerPoints!.Value;
        Assert.True(first > 0);

        // Another region of theirs pays too; the same one, lost and taken again the same day, doesn't.
        async Task<int> AgainAsync(string id, string request)
        {
            await ChangeWorldAsync(w =>
            {
                var node = WorldRegionBlob.FindRegion(w, id)!;
                node["Ownership"] = (int)LocationOwnership.Enemy;
                node["OwnerUserId"] = "";
                node["Faction"] = (int)FactionId.Ashkin;
                node["ClaimedAtUtcTicks"] = 0L;
            });
            await Service.RestedAsync(_realm, Attacker);
            var company = await _db.PlayerParties.SingleAsync(p => p.Id == _company);
            (company.State, company.RegionId, company.SiteId) = (CompanyState.Idle, "r0", TestWorld.KeepIn(await RegionAsync("r0")));
            await _db.SaveChangesAsync();
            _db.ChangeTracker.Clear();
            var next = await BegunAsync(id, request);
            _now = next.WinFrom;
            await ClaimAsync(next.SiegeId, true);
            return (await RowAsync()).AttackerPoints!.Value;
        }
        Assert.Equal(0, await AgainAsync("r2", "two"));
        Assert.Equal(first, await AgainAsync("r1", "three"));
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
