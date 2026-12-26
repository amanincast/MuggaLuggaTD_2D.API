using Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// A mage tower's element (bases B13, docs/design/bases.md §5.4, Unity repo). What is pinned: only the elements that hurt, a tower from
/// before there was a choice throws Fire, and changing it is paid like teaching a study.
/// </summary>
public class TowerElementTests : IDisposable
{
    private const string Player = TestIds.Player, Rival = TestIds.Rival;
    private const int Dark = (int)AffinityTypes.Dark, Fire = (int)AffinityTypes.Fire;

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeSessionLog _log = new();
    private DateTime _now = DateTime.UtcNow;
    private Guid _realm;
    private GridCell _at, _beside;

    public void Dispose() => _db.Dispose();

    private MaterialWalletService Wallet => new(_db, _log, NullLogger<MaterialWalletService>.Instance);
    private RegionBuildService Builds => new(_db, Wallet, new FakeHubContext(), _log) { Clock = () => _now };

    private async Task RealmAsync(int goods = 1000)
    {
        var region = TestWorld.OwnedBy(Player, "r1", tier: 1);
        region.RuleSet = WorldRuleSets.Bases;
        region.Entrenchment = 3;
        _realm = (await _db.AddInstanceAsync("owner-" + Guid.NewGuid().ToString("N"), "Owner")).Id;
        await _db.AddWorldAsync(_realm, TestWorld.Blob(region));
        var grid = BuildGrid.For(region, hex => hex.Equals(region.Hex));
        var open = (from y in Enumerable.Range(0, BuildGrid.Height) from x in Enumerable.Range(0, BuildGrid.Width)
                    where grid.GroundAt(x, y) == BuildGround.Open select new GridCell(x, y)).Take(2).ToList();
        (_at, _beside) = (open[0], open[1]);
        await Wallet.GrantAsync(_realm, Player, new[] { ResourceNodeRules.Timber, ResourceNodeRules.Stone, ResourceNodeRules.Ore }
            .Select(g => new MaterialGrant { MaterialName = g, Quantity = goods }).ToList(), "test");
    }

    private PlacePiece Tower(int element, BuildKind kind = BuildKind.MageTower) => new(kind, _at.X, _at.Y, Focus: element);
    private Task<RegionBuildOutcome> PlaceAsync(params PlacePiece[] pieces) => Builds.PlaceAsync(_realm, Player, "r1", pieces);
    private Task<RegionBuildOutcome> AttuneAsync(int id, int element, string by = Player) => Builds.AttuneAsync(_realm, by, "r1", id, element);

    [Fact]
    public void OnlyTheElementsThatHurt_AndNoneMeansFire()
    {
        Assert.Equal(new[] { AffinityTypes.Fire, AffinityTypes.Air, AffinityTypes.Dark, AffinityTypes.Arcane, AffinityTypes.Light }, TowerElementRules.Elements);
        foreach (var no in new[] { AffinityTypes.Water, AffinityTypes.Earth }) Assert.False(TowerElementRules.IsElement((int)no));
        Assert.False(TowerElementRules.IsElement(99));
        Assert.Equal(AffinityTypes.Fire, TowerElementRules.ElementOf(0));
        Assert.All(TowerElementRules.Elements, e => Assert.Equal(e, TowerElementRules.ElementOf((int)e)));
        Assert.All(TowerElementRules.Elements, e => Assert.NotEmpty(TowerElementRules.Describe(e)));
        Assert.Equal(0, BuildingRules.FocusKept(BuildKind.ArcherTower, StudySubject.None, Dark));
        Assert.Equal(3, BuildingRules.FocusKept(BuildKind.Study, StudySubject.ClassDamage, 3));
    }

    [Fact]
    public void Attuning_CostsHalfOfWhatItsLevelIsWorth()
    {
        // Stone 60 and Ore 30 at I; III is worth 1 + 1 + 2 of them.
        var tower = new BuiltPiece { Kind = BuildKind.MageTower };
        Assert.Equal(new Dictionary<string, int> { ["Stone"] = 30, ["Ore"] = 15 }, BuildingRules.CostToAttune(tower, _now));
        tower.Level = 3;
        Assert.Equal(new Dictionary<string, int> { ["Stone"] = 108, ["Ore"] = 54 }, BuildingRules.CostToAttune(tower, _now, 0.1));
    }

    [Fact]
    public async Task ATowerIsBuiltWithItsElement_WhichEveryoneMaySee()
    {
        await RealmAsync();
        foreach (var no in new[] { (int)AffinityTypes.Water, (int)AffinityTypes.Earth, 99, -1 })
            Assert.Equal(RegionBuildError.Refused, (await PlaceAsync(Tower(no))).Error);

        var placed = await PlaceAsync(Tower(Dark), new PlacePiece(BuildKind.ArcherTower, _beside.X, _beside.Y, Focus: Dark));
        Assert.True(placed.Succeeded, placed.Message);
        Assert.Equal(new[] { Dark, 0 }, placed.Response!.Pieces.Select(p => p.Focus));
        _db.PlayerParties.Add(new PlayerParty { GameInstanceId = _realm, UserId = Rival, RegionId = "r1" });   // out of the fog
        await _db.SaveChangesAsync();
        Assert.Equal(Dark, (await Builds.ReadAsync(_realm, Rival, "r1")).Response!.Pieces.Single(p => p.Kind == BuildKind.MageTower).Focus);
    }

    [Fact]
    public async Task ATowerWithNoneNamed_IsFire()
    {
        await RealmAsync();
        var placed = await PlaceAsync(Tower(0));
        Assert.Equal(Fire, placed.Response!.Pieces.Single().Focus);
        Assert.False((await AttuneAsync(1, Fire)).Succeeded);
    }

    [Fact]
    public async Task AnotherElement_IsPaid_AndNotGivenBack()
    {
        await RealmAsync();
        var placed = await PlaceAsync(Tower(0));
        int built = placed.Response!.Built;
        var paid = placed.Response.Pieces.Single().Paid;

        Assert.Equal(RegionBuildError.Refused, (await AttuneAsync(1, (int)AffinityTypes.Water)).Error);
        Assert.Equal(RegionBuildError.Refused, (await AttuneAsync(1, 0)).Error);
        Assert.False((await AttuneAsync(1, Dark, Rival)).Succeeded);
        Assert.False((await AttuneAsync(7, Dark)).Succeeded);

        var changed = await AttuneAsync(1, Dark);
        Assert.True(changed.Succeeded, changed.Message);
        Assert.Equal(new Dictionary<string, int> { ["Stone"] = 30, ["Ore"] = 15 }, changed.Response!.Spent);
        var tower = changed.Response.Pieces.Single();
        Assert.Equal((Dark, built), (tower.Focus, changed.Response.Built));
        Assert.Equal(paid, tower.Paid);
        Assert.Equal(RegionBuildError.Refused, (await AttuneAsync(1, Dark)).Error);
    }

    [Fact]
    public async Task ItIsNotChanged_BrokenOrUnpaid()
    {
        await RealmAsync(goods: 70);
        await PlaceAsync(Tower(0));
        Assert.Equal(RegionBuildError.CannotAfford, (await AttuneAsync(1, Dark)).Error);
        Assert.Equal(Fire, (await Builds.ReadAsync(_realm, Player, "r1")).Response!.Pieces.Single().Focus);

        Assert.Contains("Mend", BuildingRules.AttuneRefuses(new BuiltPiece { Kind = BuildKind.MageTower, BrokenAtUtcTicks = 1 }, Dark));
        Assert.Contains("Only a mage tower", BuildingRules.AttuneRefuses(new BuiltPiece { Kind = BuildKind.Ballista }, Dark));
    }
}
