using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// A faction's raid on a player in a bases realm (B11b): it comes as trouble in the faction's colours, through the land's own settle, in place of the
/// land's next trouble. The faction pays a little as it sets out and the rest when it is beaten on the way. Its signature acts follow.
/// </summary>
public class FactionRaidTroubleTests : IDisposable
{
    private const string Player = TestIds.Player;
    private readonly ApplicationDbContext _db = TestDb.Create();
    private DateTime _now = DateTime.UtcNow;
    private Guid _realm;
    private FactionId _faction;

    public void Dispose() => _db.Dispose();

    /// <summary>Always the first choice.</summary>
    private sealed class FirstPick : Random
    {
        public override double NextDouble() => 0;
        public override int Next(int minValue, int maxValue) => minValue;
        public override int Next() => 0;
    }

    private LetterService Letters => new(_db, new FakeHubContext(), NullLogger<LetterService>.Instance, new FakeClock(_now));
    private RegionTendingService Tending => new(_db, null, Letters) { Clock = () => _now };
    private FactionService Factions => new(_db, new FakeSessionLog(), new FakeGameContent(), null, null, null, new FirstPick(), tending: Tending);

    private static WorldRegionData Land(string id, int q, int r, FactionId faction = FactionId.None)
    {
        var region = faction == FactionId.None ? TestWorld.OwnedBy(Player, id, tier: 2) : TestWorld.Region(id, q, r, LocationOwnership.Enemy, tier: 2);
        region.Hex = new HexCoord(q, r);
        region.RuleSet = WorldRuleSets.Bases;
        region.ClaimedAtUtcTicks = 0;
        if (faction != FactionId.None) region.Faction = faction;
        return region;
    }

    /// <summary>The player's r1 and r2 side by side, and a faction's land touching r1 alone.</summary>
    private async Task RealmAsync(FactionId faction)
    {
        _faction = faction;
        _realm = (await _db.AddInstanceAsync(TestIds.Owner, TestIds.Owner)).Id;
        await _db.AddWorldAsync(_realm, TestWorld.Blob(new[] { Land("r1", 4, 0), Land("r2", 4, -1), Land("f1", 3, 1, faction), Land("f2", 2, 2, faction) }));
        await _db.AddPlayerSaveAsync(_realm, Player, TestSave.ToJson(TestSave.Roster(TestSave.Character("hero"))));
        _db.FactionStates.Add(new FactionState { GameInstanceId = _realm, Faction = faction, Strength = 1000, SettledAtUtc = _now });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        Assert.Equal(1, HexCoord.Distance(new HexCoord(4, 0), new HexCoord(3, 1)));
        Assert.True(HexCoord.Distance(new HexCoord(4, -1), new HexCoord(3, 1)) > 1);
    }

    private async Task<List<string>> ActAsync(FactionId faction, FactionAction action = FactionAction.Raid, bool past = false)
    {
        var done = await Factions.ActAsync(_realm, _now, faction, action, past);
        _db.ChangeTracker.Clear();
        return done;
    }

    private async Task<WorldRegionData> RegionAsync(string id) => TestWorld.ReadRegion(await _db.ReadWorldAsync(_realm), id);
    private async Task<FactionState> StateAsync() => await _db.FactionStates.AsNoTracking().SingleAsync(f => f.Faction == _faction);

    private async Task WorldAsync(Func<JsonNode, Task> change)
    {
        await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            await change((await realm.LoadMapAsync())!);
            await realm.SaveMapAsync(null);
            return 0;
        });
        _db.ChangeTracker.Clear();
    }

    private Task ForceAsync(string region, string what) => WorldAsync(world => Tending.ForceAsync(_realm, Player, world, region, what, _now));

    [Fact]
    public async Task ARaid_ComesAsTrouble_FromItsOwnBorder_AndIsPaidFor()
    {
        await RealmAsync(FactionId.HornedKin);
        await ActAsync(FactionId.HornedKin);

        var land = await RegionAsync("r1");
        var raid = Assert.Single(land.Troubles);
        Assert.Equal((FactionId.HornedKin, TroubleKind.Raiders, 1.0, false), (raid.Faction, raid.Kind, raid.Share, raid.Judged));
        Assert.Equal(new HexCoord(3, 1), land.Hex.Neighbour(raid.From));
        Assert.Equal((_now + TroubleRules.MarchTime).Ticks, raid.ArrivesAtUtcTicks);
        Assert.Equal(0, raid.March);   // never on the map
        Assert.Equal(100, land.Resolve);
        Assert.Null((await RegionAsync("r2")).Troubles);

        double march = FactionDecisionRules.RaidMarch(1000);
        Assert.Equal(1000 - FactionDecisionRules.RaidCost(march, true), (await StateAsync()).Strength, 3);
        Assert.Equal("r1", (await _db.FactionRaids.AsNoTracking().SingleAsync()).RegionId);

        // Four hours before the same land again, as ever.
        await ActAsync(FactionId.Grimjaw);
        Assert.Single((await RegionAsync("r1")).Troubles);
    }

    [Fact]
    public async Task ARaid_TakesThePlaceOfTheLandsNextTrouble()
    {
        await RealmAsync(FactionId.HornedKin);
        await WorldAsync(world => Tending.SettleOwnerAsync(_realm, Player, world, _now));
        // Away they gain a half an hour: an hour and a half on, the next would be half an hour off.
        _now = _now.AddHours(1.5);
        await ActAsync(FactionId.HornedKin);
        Assert.Single((await RegionAsync("r1")).Troubles);
        _now = _now.AddHours(1);
        await WorldAsync(world => Tending.SettleOwnerAsync(_realm, Player, world, _now));
        Assert.Single((await RegionAsync("r1")).Troubles);
        Assert.Single((await RegionAsync("r2")).Troubles);   // its own came in its time
    }

    [Fact]
    public async Task AFullRegion_TakesNoRaid_AndNothingIsPaid()
    {
        await RealmAsync(FactionId.HornedKin);
        for (int i = 0; i < TroubleRules.MostInRegion; i++) await ForceAsync("r1", "arrive");
        await ActAsync(FactionId.HornedKin);
        Assert.All((await RegionAsync("r1")).Troubles, t => Assert.Equal(FactionId.None, t.Faction));
        Assert.Empty(await _db.FactionRaids.AsNoTracking().ToListAsync());
        Assert.Null((await StateAsync()).BloodiedUntilUtc);
    }

    [Fact]
    public async Task ATurnPlayedForThePast_SendsNone()
    {
        await RealmAsync(FactionId.HornedKin);
        await ActAsync(FactionId.HornedKin, past: true);
        Assert.Null((await RegionAsync("r1")).Troubles);
        Assert.Equal(100, (await RegionAsync("r1")).Resolve);
    }

    [Fact]
    public async Task OnceItGotThrough_BeatingIt_CostsTheFactionNothingMore()
    {
        await RealmAsync(FactionId.HornedKin);
        await ActAsync(FactionId.HornedKin);
        double left = (await StateAsync()).Strength;
        await ForceAsync("r1", "settle");
        var raid = (await RegionAsync("r1")).Troubles.Single();
        Assert.True(raid.Judged);
        _now = _now.AddMinutes(1);
        await WorldAsync(async world => Assert.NotNull(await Tending.BeatenAsync(_realm, Player, world, "r1", raid.SiteId, _now, _now)));
        Assert.Equal((left, null), ((await StateAsync()).Strength, (await StateAsync()).BloodiedUntilUtc));
    }

    [Fact]
    public async Task TheWalls_ThatStopARaid_ChargeTheFaction()
    {
        await RealmAsync(FactionId.HornedKin);
        _db.RegionBuilds.Add(new RegionBuild
        {
            GameInstanceId = _realm, RegionId = "r1", OwnerUserId = Player, RegionSeed = (await RegionAsync("r1")).Seed, CreatedAt = _now, UpdatedAt = _now,
            Document = new RegionBuildDocument
            {
                NextId = 100,
                Pieces = Enumerable.Range(1, 40).Select(i => new BuiltPiece { Id = i, Kind = BuildKind.ArcherTower, X = 40 + i, Y = 60, Level = 5, PlacedAtUtcTicks = _now.AddDays(-9).Ticks }).ToList()
            }.Write()
        });
        await _db.SaveChangesAsync();
        bool stopped = false;
        // Walls are never certain, so a few raids: each stopped one leaves them Bloodied.
        for (int i = 0; i < 6 && !stopped; i++)
        {
            Assert.Contains(await ActAsync(FactionId.HornedKin), line => line.Contains("sent raiders"));
            // One that got through earlier may still stand: this one's own number says how it went.
            int raid = (await RegionAsync("r1")).Troubles!.Where(t => t.Faction != FactionId.None).Max(t => t.Id);
            _now += TroubleRules.MarchTime + TimeSpan.FromMinutes(1);
            await WorldAsync(world => Tending.SettleOwnerAsync(_realm, Player, world, _now));
            stopped = (await RegionAsync("r1")).Troubles?.Any(t => t.Id == raid) != true;
            Assert.Equal(stopped, (await StateAsync()).BloodiedUntilUtc != null);
            _now += FactionDecisionRules.RaidCooldown;
        }
        Assert.True(stopped);
    }

    [Fact]
    public async Task TheWarband_RidesOnOnce_FromARaidLeftStanding_WeakerAndIntoOtherLand()
    {
        await RealmAsync(FactionId.Grimjaw);
        await ActAsync(FactionId.Grimjaw);
        await ActAsync(FactionId.Grimjaw, FactionAction.None);
        Assert.Null((await RegionAsync("r2")).Troubles);   // still on its way

        await ForceAsync("r1", "settle");
        await ActAsync(FactionId.Grimjaw, FactionAction.None);
        var on = Assert.Single((await RegionAsync("r2")).Troubles);
        Assert.Equal((FactionId.Grimjaw, FactionSignatureRules.WarbandMarchShare, true), (on.Faction, on.Share, on.RodeOn));
        Assert.Equal(new HexCoord(4, 0), new HexCoord(4, -1).Neighbour(on.From));
        Assert.True(TroubleStrikes.StrengthOf(on) < TroubleStrikes.StrengthOf(on.Kind, on.Tier));
        Assert.True((await RegionAsync("r1")).Troubles.Single().RodeOn);

        // Neither goes on again.
        await ForceAsync("r2", "settle");
        await ActAsync(FactionId.Grimjaw, FactionAction.None);
        Assert.Single((await RegionAsync("r1")).Troubles);
        Assert.Single((await RegionAsync("r2")).Troubles);
    }

    [Fact]
    public async Task ARaidClearedInTime_SendsNoWarbandOn()
    {
        await RealmAsync(FactionId.Grimjaw);
        await ActAsync(FactionId.Grimjaw);
        await ForceAsync("r1", "settle");
        var raid = (await RegionAsync("r1")).Troubles.Single();
        _now = _now.AddMinutes(1);
        await WorldAsync(async world => Assert.NotNull(await Tending.BeatenAsync(_realm, Player, world, "r1", raid.SiteId, _now, _now)));
        await ActAsync(FactionId.Grimjaw, FactionAction.None);
        Assert.Null((await RegionAsync("r2")).Troubles);
    }

    [Fact]
    public async Task TheDead_WaitOutTheTruce_ThenGoForWhoTookTheLand_Once()
    {
        await RealmAsync(FactionId.BoneSynod);
        await WorldAsync(world =>
        {
            WorldRegionBlob.CaptureRegion(WorldRegionBlob.FindRegion(world, "f1")!, Player, "Mike", _now);
            return Task.CompletedTask;
        });
        _now = _now.AddMinutes(1);
        await ActAsync(FactionId.BoneSynod, FactionAction.None);
        Assert.Null((await RegionAsync("f1")).Troubles);
        Assert.Single(WorldRegionBlob.Risen(await _db.ReadWorldAsync(_realm)));

        _now = SiegeRules.TruceEndsAt(await RegionAsync("f1"))!.Value.AddMinutes(1);
        await ActAsync(FactionId.BoneSynod, FactionAction.None);
        Assert.Single((await RegionAsync("f1")).Troubles, t => t.Faction == FactionId.BoneSynod);
        Assert.Empty(WorldRegionBlob.Risen(await _db.ReadWorldAsync(_realm)));
    }

    [Fact]
    public async Task TheDead_DoNotFollowTheLand_ToWhoTookItAfter()
    {
        await RealmAsync(FactionId.BoneSynod);
        await WorldAsync(world =>
        {
            var node = WorldRegionBlob.FindRegion(world, "f1")!;
            WorldRegionBlob.CaptureRegion(node, TestIds.Rival, "Rival", _now);
            WorldRegionBlob.CaptureRegion(node, Player, "Mike", _now);
            Assert.Empty(WorldRegionBlob.Risen(world));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void SettledInPieces_ARaidComesAsItDoesAtOnce()
    {
        List<string> Run(int pieces)
        {
            var region = Land("r1", 4, 0);
            var from = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
            var tended = new TendedRegion
            {
                Region = region, Layout = RegionGenerator.Generate(region), InUse = new List<string>(),
                State = new TendingState { SettledToUtcTicks = from.Ticks, Progress = 0.4, Raid = new RaidOrder { Faction = FactionId.Ashkin, From = 2, March = 50 } }
            };
            var arrivals = new List<long> { from.AddMinutes(-5).Ticks, from.AddMinutes(-4).Ticks, from.AddMinutes(-3).Ticks };
            for (int i = 1; i <= pieces; i++)
                TroubleRules.Settle("realm", new[] { tended }, arrivals, DateTime.MinValue, DateTime.MinValue, from.AddHours(5.0 * i / pieces));
            return tended.State.Troubles.Select(t => $"{t.Id} {t.Faction} {t.From} {t.SiteId} {t.ArrivesAtUtcTicks} {t.Judged}").Append($"{tended.State.Progress:F6} {tended.State.Arrivals}").ToList();
        }
        var once = Run(1);
        Assert.Contains("Ashkin 2", once[0]);
        Assert.Equal(once, Run(7));
        Assert.Equal(once, Run(60));
    }

    [Fact]
    public void TheMapKeepsWhatEveryoneMaySee()
    {
        var node = WorldRegionBlob.FindRegion(TestWorld.Blob(new[] { Land("r1", 4, 0) }), "r1")!;
        var raid = new TroubleStanding { Id = 3, SiteId = "r1:s1", Faction = FactionId.Thornwood, From = 0, Share = 0.5, RodeOn = true, March = 77 };
        WorldRegionBlob.SetTending(node, new[] { raid, new TroubleStanding { Id = 4, SiteId = "r1:s2" } }, null);
        var read = WorldRegionBlob.ReadRegion(node).Troubles;
        Assert.Equal((FactionId.Thornwood, 0, 0.5, true, 0.0), (read[0].Faction, read[0].From, read[0].Share, read[0].RodeOn, read[0].March));
        Assert.Equal((FactionId.None, -1, 1.0, false), (read[1].Faction, read[1].From, read[1].Share, read[1].RodeOn));
        Assert.DoesNotContain("77", node["Troubles"]!.ToJsonString());
    }
}
