using System.Security.Claims;
using Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Controllers;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// The run studies (bases B9b, docs/design/bases.md §5.2 and §8, Unity repo). Pinned: they are frozen as a run begins and used at its claim
/// whatever becomes of them meanwhile, a begin sent again gains nothing, experience rises after the gold, and the delve and co-op have none.
/// </summary>
public class RunStudiesTests : IDisposable
{
    private const string Player = TestIds.Player, Hero = "hero";

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeGameContent _content = new();
    private readonly FakeHubContext _hub = new();
    private readonly FakeSessionLog _log = new();
    private Guid _realm;

    public void Dispose() => _db.Dispose();

    private MaterialWalletService Wallet => new(_db, _log, NullLogger<MaterialWalletService>.Instance);
    private GoldService Gold => new(_db, _log, NullLogger<GoldService>.Instance);
    private TavernService Tavern => new(_db, _content, Wallet, Gold, _log, NullLogger<TavernService>.Instance);
    private ItemLedgerService Items => new(_db, _log, NullLogger<ItemLedgerService>.Instance);
    private WorldPveService Pve => new(_db, _content, Wallet, Gold, Tavern, NullLogger<WorldPveService>.Instance, Items);

    private PveController Controller => new(_db, _hub, Pve,
        new SeasonScoreService(_db, Gold, new WorldProvisioningService(_db, NullLogger<WorldProvisioningService>.Instance), _hub, _log,
            NullLogger<SeasonScoreService>.Instance), _log, null!, null!, null!)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, Player) }, "test")) }
        }
    };

    private static HallStamp Study(StudySubject subject, int level, int focus = 0) =>
        new() { Kind = BuildKind.Study, Subject = subject, Focus = focus, Level = level, LevelFromUtcTicks = DateTime.UtcNow.AddDays(-1).Ticks };

    private static WorldRegionData Land(string id, HexCoord hex, HallStamp? study, int ruleSet = WorldRuleSets.Bases)
    {
        var region = TestWorld.OwnedBy(Player, id, tier: 2);
        region.Hex = hex;
        region.RuleSet = ruleSet;
        if (study != null) region.Halls = new List<HallStamp> { study };
        return region;
    }

    private async Task RealmAsync(params WorldRegionData[] regions)
    {
        _realm = (await _db.AddInstanceAsync(Player, Player)).Id;
        var world = TestWorld.Blob(regions);
        foreach (var region in regions) WorldRegionBlob.SetHalls(WorldRegionBlob.FindRegion(world, region.RegionId)!, region.Halls);   // a new world has none
        await _db.AddWorldAsync(_realm, world);
        await _db.AddPlayerSaveAsync(_realm, Player, TestSave.ToJson(TestSave.Roster(TestSave.Character(Hero))));
    }

    /// <summary>The studies on the map, changed under a run already begun.</summary>
    private async Task TeachAsync(params HallStamp[] studies)
    {
        var world = await _db.ReadWorldAsync(_realm);
        WorldRegionBlob.SetHalls(WorldRegionBlob.FindRegion(world, "r1")!, studies);
        (await _db.WorldViewGameData.SingleAsync(w => w.GameInstanceId == _realm)).GameData = world!.ToJsonString();
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private async Task<PveRun> RunAsync(string site, Guid? coop = null)
    {
        var run = new PveRun
        {
            GameInstanceId = _realm, UserId = Player, LocationId = site, LocationType = (int)LocationType.Dungeon, CoopFightId = coop,
            FighterIdsJson = MarchingArmy.WriteIds(new List<string> { Hero }), StartedAt = DateTime.UtcNow.AddMinutes(-5),
        };
        _db.PveRuns.Add(run);
        await _db.SaveChangesAsync();
        return run;
    }

    private async Task<PveBeginResponse> BeginAsync(string siteId)
    {
        var party = await _db.PlayerParties.FirstOrDefaultAsync(p => p.GameInstanceId == _realm);
        if (party == null)
            _db.PlayerParties.Add(party = new PlayerParty
            {
                GameInstanceId = _realm, UserId = Player, Name = "The Vanguard", CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { Hero }),
                State = CompanyState.Idle, RegionId = "r1", SiteId = siteId,
            });
        await _db.SaveChangesAsync();
        var answer = await Controller.Begin(_realm, new PveBeginRequest(siteId, SharedContract.Version, null, party.Id));
        return Assert.IsType<PveBeginResponse>(Assert.IsType<OkObjectResult>(answer.Result).Value);
    }

    // ------------------------------------------------ the rules

    [Fact]
    public void EveryClassAndAffinityCanBeTaught_AndNothingElse()
    {
        Assert.Equal(TrialRules.Classes, HallRules.Classes);
        Assert.Equal(Enum.GetValues<AffinityTypes>().Length, HallRules.FocusesOf(StudySubject.AffinityDamage).Count);
        Assert.True(HallRules.IsTaught(StudySubject.AffinityDamage, (int)AffinityTypes.Physical));
        Assert.False(HallRules.IsTaught(StudySubject.AffinityDamage, 8));
        Assert.False(HallRules.IsTaught(StudySubject.ClassDamage, 0));
        Assert.False(HallRules.IsTaught(StudySubject.ClassDamage, 5));
        Assert.False(HallRules.IsTaught(StudySubject.ClassDamage, -1));
        Assert.True(HallRules.IsTaught(StudySubject.Luck, 3), "a focus where there is none is let go");
        Assert.True(HallRules.IsTaught(StudySubject.Strength, 0));
        Assert.False(HallRules.IsTaught(StudySubject.None, 0));
        Assert.Equal("Warriors' damage +6%", HallRules.Describe(StudySubject.ClassDamage, 3, 1));
        Assert.Equal("Fire damage +10%", HallRules.Describe(StudySubject.AffinityDamage, 5, (int)AffinityTypes.Fire));
        Assert.Equal("Workers' output +9%", HallRules.Describe(StudySubject.WorkersOutput, 3));

        var study = new BuiltPiece { Kind = BuildKind.Study, Level = 1, Subject = StudySubject.AffinityDamage, Focus = 1 };
        Assert.Null(BuildingRules.TeachRefuses(study, StudySubject.AffinityDamage, DateTime.UtcNow, 2));
        Assert.Contains("already", BuildingRules.TeachRefuses(study, StudySubject.AffinityDamage, DateTime.UtcNow, 1));
        Assert.Contains("Choose", BuildingRules.TeachRefuses(study, StudySubject.ClassDamage, DateTime.UtcNow, 0));
    }

    [Fact]
    public void TheBestOfEachSubjectAndFocusCounts()
    {
        var at = DateTime.UtcNow;
        var regions = new[]
        {
            Land("r1", new HexCoord(4, 0), Study(StudySubject.AffinityDamage, 2, 1)), Land("r2", new HexCoord(5, 0), Study(StudySubject.AffinityDamage, 5, 1)),
            Land("r3", new HexCoord(4, 1), Study(StudySubject.AffinityDamage, 1, 0)), Land("r4", new HexCoord(3, 1), Study(StudySubject.ClassDamage, 3, 3)),
            Land("r5", new HexCoord(3, 2), Study(StudySubject.Luck, 5)),
        };
        var studies = RunStudies.Of(Player, regions, at)!;
        Assert.Equal(1.10f, studies.AffinityFactor(AffinityTypes.Fire), 4);
        Assert.Equal(1.02f, studies.AffinityFactor(AffinityTypes.Physical), 4);
        Assert.Equal(1f, studies.AffinityFactor(AffinityTypes.Water));
        Assert.Equal(1.06f, studies.ClassFactor("Mage"), 4);
        Assert.Equal(1f, studies.ClassFactor("Warrior"));
        Assert.Equal(1f, studies.ClassFactor(null));
        Assert.Equal(20, studies.Luck);
        Assert.Equal(0, studies.Experience);
        Assert.Null(RunStudies.Of(TestIds.Rival, regions, at));
    }

    // ------------------------------------------------ frozen, then paid

    [Fact]
    public async Task ABegin_FreezesTheStudies_ThePreviewCountsThem_AndTheClaimPaysThemThoughTheyAreGone()
    {
        // The horde holds r1, so its places are open to fight at; the studies stand in r2.
        var land = Land("r1", new HexCoord(4, 0), null);
        land.Horde = HordeRules.NewHorde(5);
        land.Horde.ReclaimedAtUtcTicks = DateTime.UtcNow.AddSeconds(-1).Ticks;
        await RealmAsync(land, Land("r2", new HexCoord(5, 0), Study(StudySubject.Experience, 5)));
        // Not a cave or a ruin: a Plague of Rats pays more there by the hour, and the run below is made to begin minutes ago, so in
        // another hour than its preview when the hour has just turned.
        var place = HuntRules.Places(land, RegionGenerator.Generate(land)).First(p => !RegionConditionRules.IsRatsSite(p.Type));
        var hunt = new RegionHunt
        {
            GameInstanceId = _realm, UserId = Player, RegionId = "r1", RegionSeed = land.Seed, Slot = 0, SiteId = place.SiteId, Level = place.Level,
            Tier = place.Tier, State = HuntState.Open, OpenedAt = DateTime.UtcNow.AddMinutes(-6),
        };
        _db.RegionHunts.Add(hunt);
        await _db.SaveChangesAsync();

        var begun = await BeginAsync(place.SiteId);
        Assert.Equal(20, begun.Studies!.Experience);
        var run = await _db.PveRuns.SingleAsync();
        run.StartedAt = DateTime.UtcNow.AddMinutes(-5);
        await _db.SaveChangesAsync();

        // Gone meanwhile: the run keeps what it began with.
        var world = await _db.ReadWorldAsync(_realm);
        WorldRegionBlob.SetHalls(WorldRegionBlob.FindRegion(world, "r2")!, null);
        (await _db.WorldViewGameData.SingleAsync()).GameData = world!.ToJsonString();
        await _db.SaveChangesAsync();
        await _db.CountExperienceAsync(_realm);

        var (claimed, paid, _) = await Pve.ClaimAsync(_realm, Player, "p", new PveClaimRequest(begun.RunId, SharedContract.Version));
        Assert.True(claimed.Succeeded, claimed.Message);
        Assert.Equal(begun.Pay!.Experience, paid!.Experience);
        Assert.Equal(begun.Pay.Gold, paid.Gold);
        long plain = (long)Math.Round(paid.Experience / 1.2);
        Assert.Equal(GoldRules.GoldForClear(plain), paid.Gold);   // the gold of the fight without the study
        Assert.Equal(paid.Experience, (await _db.PlayerGold.AsNoTracking().SingleAsync(g => g.UserId == Player)).ExperienceEarned);
    }

    [Fact]
    public async Task ABeginSentAgain_GainsNothingThatCameUpSince()
    {
        await RealmAsync(Land("r1", new HexCoord(4, 0), null));
        var run = await RunAsync("r1:3");
        await Pve.FreezeStudiesAsync(_realm, Player, run.Id);
        Assert.Null(await Pve.StudiesOfAsync(run.Id));

        await TeachAsync(Study(StudySubject.Luck, 5));
        await Pve.FreezeStudiesAsync(_realm, Player, run.Id);
        Assert.Null(await Pve.StudiesOfAsync(run.Id));

        var next = await RunAsync("r1:4");
        await Pve.FreezeStudiesAsync(_realm, Player, next.Id);
        Assert.Equal(20, (await Pve.StudiesOfAsync(next.Id))!.Luck);
    }

    [Fact]
    public async Task TheDelveAndCoopHaveNone()
    {
        await RealmAsync(Land("r1", new HexCoord(4, 0), Study(StudySubject.Experience, 5)));
        foreach (var run in new[] { await RunAsync(DelveRules.SiteId(3)), await RunAsync("r1:3", coop: Guid.NewGuid()) })
        {
            await Pve.FreezeStudiesAsync(_realm, Player, run.Id);
            Assert.Null((await _db.PveRuns.AsNoTracking().SingleAsync(r => r.Id == run.Id)).StudiesJson);
        }
    }

    [Fact]
    public async Task ARealmOnTodaysRulesHasNone()
    {
        await RealmAsync(Land("r1", new HexCoord(4, 0), Study(StudySubject.Experience, 5), WorldRuleSets.Today));
        var today = await RunAsync("r1:3");
        await Pve.FreezeStudiesAsync(_realm, Player, today.Id);
        Assert.Null((await _db.PveRuns.AsNoTracking().SingleAsync(r => r.Id == today.Id)).StudiesJson);
    }

    [Fact]
    public void AStudyThatCannotBeRead_LendsNothing()
    {
        Assert.Null(WorldPveService.StudiesOf(new PveRun { StudiesJson = "{broken" }));
        Assert.Null(WorldPveService.StudiesOf(new PveRun { StudiesJson = "{}" }));
        Assert.Null(WorldPveService.StudiesOf(null));
    }
}
