using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// Barracks soldiers and the strength study (bases B9c, docs/design/bases.md §4.3, §5.2-5.3, Unity repo). What is pinned: who a barracks
/// sends at each level and none while it is broken; what they add to their region's rating; that the study lifts towers and walls, in
/// every region of its holder and nobody else's, from the moment it is done; and that no order has to be given for it to count.
/// </summary>
public class SoldiersTests : IDisposable
{
    private const string Player = TestIds.Player;
    private static readonly DateTime Now = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

    private readonly ApplicationDbContext _db = TestDb.Create();

    public void Dispose() => _db.Dispose();

    private static BuiltPiece Piece(BuildKind kind, int level = 1) => new() { Id = 1, Kind = kind, Level = level };
    private static HallStamp Barracks(int level) => new() { Kind = BuildKind.Barracks, Level = level };
    private static HallStamp Study(int level) => new() { Kind = BuildKind.Study, Subject = StudySubject.Strength, Level = level };

    private static WorldRegionData Land(string id, string owner = Player, params HallStamp[] halls)
    {
        var region = TestWorld.OwnedBy(owner, id, tier: 1);
        region.RuleSet = WorldRuleSets.Bases;
        region.Halls = halls.ToList();
        return region;
    }

    // ------------------------------------------------ the soldiers

    [Fact]
    public void ABarracks_SendsMoreAndStrongerSoldiers_WithItsLevel_AndACaptainAtTheTop()
    {
        Assert.Equal(0, SoldierRules.At(0).Count);
        for (int level = 1; level <= HallRules.MostLevel; level++)
        {
            var (before, now) = (SoldierRules.At(level - 1), SoldierRules.At(level));
            Assert.True(now.Count > before.Count && now.Strength > before.Strength, $"level {level}");
            Assert.True(SoldierRules.Defence(level) > SoldierRules.Defence(level - 1), $"level {level}");
            Assert.Equal(level == HallRules.MostLevel, now.Captain);
        }
        Assert.Equal("2 soldiers", SoldierRules.Describe(SoldierRules.At(1)));
        Assert.Equal("6 soldiers, one of them a captain", SoldierRules.Describe(SoldierRules.At(5)));
        Assert.Null(SoldierRules.Describe(SoldierRules.At(0)));
    }

    [Fact]
    public void NoneCome_WhileItIsBrokenOrGoingUp_AndARaiseCountsWhenDone()
    {
        var hall = Barracks(3);
        Assert.Equal(4, SoldierRules.Of(new[] { hall }, Now).Count);
        hall.LevelFromUtcTicks = Now.AddHours(1).Ticks;
        Assert.Equal(3, SoldierRules.Of(new[] { hall }, Now).Count);
        hall.BrokenAtUtcTicks = Now.Ticks;
        Assert.Equal(0, SoldierRules.Of(new[] { hall }, Now).Count);
        Assert.Equal(3, SoldierRules.Of(new[] { hall }, Now.AddMinutes(-1)).Count);   // before it broke

        var rising = Barracks(1);
        rising.LevelFromUtcTicks = Now.AddMinutes(5).Ticks;
        Assert.Equal(0, SoldierRules.Of(new[] { rising }, Now).Count);
        Assert.Equal(0, SoldierRules.Of(null, Now).Count);
        Assert.Equal(0, SoldierRules.Of(new[] { Study(5) }, Now).Count);
    }

    // ------------------------------------------------ the rating

    [Fact]
    public void Soldiers_CountInTheRating_AndStandBehindTheWalls()
    {
        var barracks = Piece(BuildKind.Barracks, 2);
        Assert.Equal(110, DefenceRules.Built(new[] { barracks }, 1, Now));
        Assert.Equal(220, DefenceRules.Built(new[] { barracks }, 2, Now));
        var walled = Enumerable.Range(0, 100).Select(_ => Piece(BuildKind.Palisade)).Append(barracks).ToList();
        Assert.Equal(220, DefenceRules.Built(walled, 1, Now));
        barracks.BrokenAtUtcTicks = Now.Ticks;
        Assert.Equal(0, DefenceRules.Built(walled, 1, Now));
    }

    [Fact]
    public void AStudyLifts_TheTowersAndTheWallsThatCount_NotTrapsOrSoldiers()
    {
        var tower = Piece(BuildKind.ArcherTower);
        var others = new[] { Piece(BuildKind.Spikes), Piece(BuildKind.FireTrap), Piece(BuildKind.Barracks, 3) };
        Assert.Equal(0, DefenceRules.Toughened(others, 1, Now));
        Assert.Equal(75, DefenceRules.Toughened(others.Append(tower), 1, Now));
        Assert.Equal(85, DefenceRules.Toughened(others.Append(tower).Append(Piece(BuildKind.Gate)), 1, Now));
        Assert.Equal(110, DefenceRules.Lifted(100, 100, 10));
        // Walls held to what stands behind them are lifted past it, by the study's share at most.
        var walled = Enumerable.Range(0, 100).Select(_ => Piece(BuildKind.Palisade)).Append(Piece(BuildKind.Spikes)).ToList();
        Assert.Equal(42, DefenceRules.Lifted(DefenceRules.Built(walled, 1, Now), DefenceRules.Toughened(walled, 1, Now), 10));
    }

    [Fact]
    public void TheStudy_CountsInEveryRegionOfItsHolder_TheBestOne_AndNobodyElses()
    {
        var far = Land("far", Player, Study(5));
        var second = Land("second", Player, Study(2));
        var near = Land("near");
        var rival = Land("rival", "rival");
        foreach (var r in new[] { near, rival }) (r.Built, r.Toughened) = (400, 300);
        var all = new[] { far, second, near, rival };

        Assert.Equal(430, DefenceRules.BuiltAt(near, all, Now));
        Assert.Equal(400, DefenceRules.BuiltAt(rival, all, Now));
        Assert.Equal(430, RegionHoldCalculator.AssessRegion(near, all, 0, Now).Built);
        Assert.Equal(430, RegionHoldCalculator.DefencePowerOf(near, all, Now));

        far.Halls[0].BrokenAtUtcTicks = Now.Ticks;
        Assert.Equal(412, DefenceRules.BuiltAt(near, all, Now));   // the second study's 4%
        Assert.Equal(430, DefenceRules.BuiltAt(near, all, Now.AddMinutes(-1)));
        second.Halls.Clear();
        Assert.Equal(400, DefenceRules.BuiltAt(near, all, Now));
    }

    [Fact]
    public void TheStudy_CountsFromTheMomentItIsDone_InTheHoldJudgedThen()
    {
        var study = Study(1);
        study.LevelFromUtcTicks = Now.Ticks;
        var land = Land("r1", Player, study);
        (land.Built, land.Toughened) = (5000, 5000);
        var all = new[] { land };
        Assert.True(RegionHoldCalculator.AssessRegion(land, all, 0, Now).Hold > RegionHoldCalculator.AssessRegion(land, all, 0, Now.AddSeconds(-1)).Hold);
        Assert.True(HordeReturnRules.Hold(land, all, 0, Now) > HordeReturnRules.Hold(land, all, 0, Now.AddSeconds(-1)));
    }

    // ------------------------------------------------ the server

    [Fact]
    public async Task AnOrder_WritesBothNumbers_AndLandLostHasNeither()
    {
        var region = Land("r1");
        region.Entrenchment = 3;
        var realm = (await _db.AddInstanceAsync("owner-soldiers", "Owner")).Id;
        await _db.AddWorldAsync(realm, TestWorld.Blob(region));
        var log = new FakeSessionLog();
        var wallet = new MaterialWalletService(_db, log, NullLogger<MaterialWalletService>.Instance);
        await wallet.GrantAsync(realm, Player, new[] { ResourceNodeRules.Timber, ResourceNodeRules.Stone }
            .Select(g => new MaterialGrant { MaterialName = g, Quantity = 5000 }).ToList(), "test");
        var now = DateTime.UtcNow;
        var builds = new RegionBuildService(_db, wallet, new FakeHubContext(), log) { Clock = () => now };
        var grid = BuildGrid.For(region, hex => hex.Equals(region.Hex));
        var open = (from y in Enumerable.Range(0, BuildGrid.Height / 4)
                    from x in Enumerable.Range(0, BuildGrid.Width / 4)
                    where grid.GroundAt(x * 4, y * 4) == BuildGround.Open
                    select new GridCell(x * 4, y * 4)).ToList();

        var outcome = await builds.PlaceAsync(realm, Player, "r1", new PlacePiece[]
        {
            new(BuildKind.ArcherTower, open[0].X, open[0].Y), new(BuildKind.Barracks, open[1].X, open[1].Y)
        });
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal((75, 75), (outcome.Response!.Built, outcome.Response.Toughened));

        // The barracks comes up with nobody asking: the sweep writes its soldiers down.
        now += HallRules.PutUp + TimeSpan.FromSeconds(1);
        await builds.ShowAllDueAsync();
        var stored = TestWorld.ReadRegion(await _db.ReadWorldAsync(realm), "r1");
        Assert.Equal((135, 75), (stored.Built, stored.Toughened));

        await RealmLock.RunAsync(_db, realm, async held =>
        {
            var world = await held.LoadMapAsync();
            await RegionBuildService.ChangeHandsAsync(_db, realm, world!, new[] { "r1" });
            var bare = TestWorld.ReadRegion(world!, "r1");
            Assert.Equal((0, 0), (bare.Built, bare.Toughened));
            return 0;
        });
    }
}
