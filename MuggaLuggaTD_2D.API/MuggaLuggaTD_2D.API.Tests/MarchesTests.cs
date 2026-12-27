using System.Security.Claims;
using Enums;
using Items.Models;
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
/// The Warlord of the Marches (docs/design/long-road.md §5.2, Unity repo): a gate that is always there to be fought, paid once,
/// that costs nothing to lose and gives nothing for starting over. Asked through the controller, as the game does.
/// </summary>
public class MarchesTests
{
    private const string Player = TestIds.Player;

    private readonly FakeGameContent _content = new()
    {
        DroppableItems = new[] { new ItemTemplate { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon } }
    };
    private readonly FakeSessionLog _log = new();
    private readonly FakeHubContext _hub = new();

    private GoldService Gold(ApplicationDbContext db) => new(db, _log, NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet(ApplicationDbContext db) => new(db, _log, NullLogger<MaterialWalletService>.Instance);
    private ItemLedgerService Items(ApplicationDbContext db) => new(db, _log, NullLogger<ItemLedgerService>.Instance);
    private TavernService Tavern(ApplicationDbContext db) => new(db, _content, Wallet(db), Gold(db), _log, NullLogger<TavernService>.Instance);
    private FirstStepsService Steps(ApplicationDbContext db) => new(db, _content, Items(db), _log, Wallet(db), Gold(db));
    private SeasonScoreService Seasons(ApplicationDbContext db) => new(db, Gold(db),
        new WorldProvisioningService(db, NullLogger<WorldProvisioningService>.Instance), _hub, _log, NullLogger<SeasonScoreService>.Instance);

    private WorldPveService Service(ApplicationDbContext db) =>
        new(db, _content, Wallet(db), Gold(db), Tavern(db), NullLogger<WorldPveService>.Instance, Items(db));

    private PveController Pve(ApplicationDbContext db) => new(db, _hub, Service(db), Seasons(db), _log, null!, null!, null!)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, Player) }, "test")) },
        },
    };

    private static WorldRegionData Mine(string id, int q, bool capital = false, bool overrun = false)
    {
        var region = TestWorld.OwnedBy(Player, id);
        region.Hex = new HexCoord(q, 0);
        region.IsCapital = capital;
        if (overrun) region.Horde = HordeRules.NewHorde(1);
        return region;
    }

    /// <summary>A realm whose player has done all of chapter V but its warlord, and a company at rest in their outermost region.</summary>
    private static async Task<(Guid Realm, Guid Company)> RealmAsync(ApplicationDbContext db, string? road = null)
    {
        var realm = (await db.AddInstanceAsync()).Id;
        db.Users.Add(new ApplicationUser { Id = Player, UserName = "Player", RoadWalked = 4 });
        await db.AddWorldAsync(realm, TestWorld.Blob(Mine("r0", 0, capital: true), Mine("r1", 1), Mine("r2", 2)));
        await db.AddPlayerSaveAsync(realm, Player, TestSave.ToJson(TestSave.Roster(TestSave.Character("hero"))));
        db.FirstStepsProgress.Add(new FirstStepsProgress
        {
            GameInstanceId = realm, UserId = Player, ChestOpenedAt = DateTime.UtcNow,
            Done = string.Join(',', GuidedPathRules.Steps.Select(s => s.Key).Concat(GuidedPathRules.RewardedChapters.Select(GuidedPathRules.RewardKey))),
            Road = road ?? string.Join(',', RoadRules.Land, RoadRules.Fortify, RoadRules.Patrol),
        });
        var company = new PlayerParty
        {
            GameInstanceId = realm, UserId = Player, Name = "The Vanguard", CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { "hero" }),
            State = CompanyState.Idle, RegionId = "r2", SiteId = "r2:1",
        };
        db.PlayerParties.Add(company);
        await db.SaveChangesAsync();
        return (realm, company.Id);
    }

    private async Task<ActionResult<PveBeginResponse>> TryAsync(ApplicationDbContext db, Guid realm, Guid company, string region = "r2", string? key = null) =>
        await Pve(db).Begin(realm, new PveBeginRequest(MarchesRules.SiteId(region), SharedContract.Version, null, company, AttemptKey: key));

    private async Task<PveBeginResponse> BeginAsync(ApplicationDbContext db, Guid realm, Guid company, string region = "r2", string? key = null) =>
        Assert.IsType<PveBeginResponse>(Assert.IsType<OkObjectResult>((await TryAsync(db, realm, company, region, key)).Result).Value);

    private async Task<ActionResult<PveClaimResponse>> ClaimAsync(ApplicationDbContext db, Guid realm, Guid run)
    {
        var row = await db.PveRuns.SingleAsync(r => r.Id == run);
        row.StartedAt = DateTime.UtcNow.AddMinutes(-3);
        await db.SaveChangesAsync();
        return await Pve(db).Claim(realm, new PveClaimRequest(run, SharedContract.Version, KillCount: 1000));
    }

    private async Task<PveClaimResponse> WinAsync(ApplicationDbContext db, Guid realm, Guid run) =>
        Assert.IsType<PveClaimResponse>(Assert.IsType<OkObjectResult>((await ClaimAsync(db, realm, run)).Result).Value);

    private static Task<FirstStepsProgress> RowAsync(ApplicationDbContext db) => db.FirstStepsProgress.AsNoTracking().SingleAsync();

    private static async Task LoseAsync(ApplicationDbContext db, Guid realm, string region)
    {
        var world = await db.WorldViewGameData.SingleAsync(w => w.GameInstanceId == realm);
        var regions = WorldRegionBlob.ReadAllRegions(System.Text.Json.Nodes.JsonNode.Parse(world.GameData)).ToList();
        var lost = regions.Single(r => r.RegionId == region);
        (lost.Ownership, lost.OwnerUserId) = (LocationOwnership.Player, "someone-else");
        world.GameData = TestWorld.Blob(regions.ToArray()).ToJsonString();
        await db.SaveChangesAsync();
    }

    // -----------------------------------------------------------------
    // The rules
    // -----------------------------------------------------------------

    [Fact]
    public void TheCampsId_NamesItsRegion()
    {
        Assert.Equal("r12", SiteSpec.RegionIdOf(MarchesRules.SiteId("r12")));
        Assert.True(MarchesRules.IsSiteId("r12:marches"));
        foreach (var other in new[] { null, "", ":marches", "r12:3", "horde:r12:3", "bounty:4" }) Assert.False(MarchesRules.IsSiteId(other));
    }

    [Fact]
    public void HeCamps_WhereTheirLandLiesFarthestOut_AndStays()
    {
        string? Pick(string? now, params WorldRegionData[] land) => MarchesRules.PickRegion(land, Player, now);
        var seat = Mine("r0", 0, capital: true);

        Assert.Equal("r2", Pick(null, seat, Mine("r1", 1), Mine("r2", 2), Mine("r3", 3, overrun: true), TestWorld.Region("r9", 9, 0)));
        Assert.Equal("r1", Pick("r1", seat, Mine("r1", 1), Mine("r2", 2)));
        Assert.Equal("r1", Pick("r1", seat, Mine("r1", 1, overrun: true), Mine("r2", 2)));   // still theirs: he stays
        Assert.Equal("r2", Pick("r1", seat, Mine("r2", 2)));
        Assert.Equal("r0", Pick("r1", seat));
        Assert.Null(Pick("r1", TestWorld.Region("r1", 1, 0)));
    }

    [Fact]
    public void HeEases_AsALairsWarlordDoes()
    {
        Assert.Equal(new[] { 11, 11, 11, 10, 9, 8, 8 }, Enumerable.Range(1, 7).Select(tries => MarchesRules.LevelAt(tries)));
        Assert.Equal(MarchesRules.LevelAt(4), MarchesRules.LevelAt(3, nextFight: true));
    }

    // -----------------------------------------------------------------
    // The camp
    // -----------------------------------------------------------------

    [Fact]
    public async Task HeComes_OnceTheRestOfTheChapterIsDone()
    {
        await using var db = TestDb.Create();
        var (realm, company) = await RealmAsync(db, road: RoadRules.Land + "," + RoadRules.Fortify);
        Assert.Null((await Steps(db).PathAsync(realm, Player)).Marches);
        Assert.IsType<BadRequestObjectResult>((await TryAsync(db, realm, company)).Result);

        (await db.FirstStepsProgress.SingleAsync()).Road += "," + RoadRules.Patrol;
        await db.SaveChangesAsync();
        var camp = (await Steps(db).PathAsync(realm, Player)).Marches;

        Assert.Equal(("r2", 0), (camp!.RegionId, camp.Tries));
        Assert.Equal("r2", (await RowAsync(db)).MarchesRegionId);
        Assert.Equal(camp.SeedKey, (await BeginAsync(db, realm, company)).Marches!.SeedKey);
    }

    [Fact]
    public async Task HeMoves_OnlyWhenThatLandIsLost()
    {
        await using var db = TestDb.Create();
        var (realm, company) = await RealmAsync(db);
        await Steps(db).PathAsync(realm, Player);

        await LoseAsync(db, realm, "r2");
        Assert.IsType<BadRequestObjectResult>((await TryAsync(db, realm, company)).Result);   // before the path is read again
        Assert.Equal("r1", (await Steps(db).PathAsync(realm, Player)).Marches!.RegionId);
        Assert.IsType<BadRequestObjectResult>((await TryAsync(db, realm, company)).Result);
        Assert.IsType<ConflictObjectResult>((await TryAsync(db, realm, company, "r1")).Result);   // nobody of theirs is there
    }

    [Fact]
    public async Task WithNoLandLeft_HeWaits_AndNothingIsWrittenOverAndOver()
    {
        await using var db = TestDb.Create();
        var (realm, _) = await RealmAsync(db);
        await Steps(db).PathAsync(realm, Player);
        foreach (var region in new[] { "r0", "r1", "r2" }) await LoseAsync(db, realm, region);

        Assert.Null((await Steps(db).PathAsync(realm, Player)).Marches);
        long revision = (await RowAsync(db)).Revision;
        Assert.Null((await Steps(db).PathAsync(realm, Player)).Marches);
        Assert.Equal(revision, (await RowAsync(db)).Revision);
    }

    // -----------------------------------------------------------------
    // The fight
    // -----------------------------------------------------------------

    [Fact]
    public async Task ATryIsCounted_OncePerAttempt_AndHeEases()
    {
        await using var db = TestDb.Create();
        var (realm, company) = await RealmAsync(db);
        await Steps(db).PathAsync(realm, Player);

        var first = await BeginAsync(db, realm, company, key: "one");
        Assert.Equal((MarchesRules.BaseLevel, 0), (first.Marches!.Level, first.Marches.Eased));
        Assert.Equal(first.RunId, (await BeginAsync(db, realm, company, key: "one")).RunId);
        Assert.Equal(1, (await RowAsync(db)).MarchesTries);

        for (int i = 2; i <= 4; i++) await BeginAsync(db, realm, company, key: $"try {i}");
        var eased = await BeginAsync(db, realm, company, key: "five");
        Assert.Equal((MarchesRules.BaseLevel - 2, 2), (eased.Marches!.Level, eased.Marches.Eased));
        Assert.Equal(1, await db.PveRuns.CountAsync());
        Assert.Equal(5, (await Steps(db).PathAsync(realm, Player)).Marches!.Tries);
    }

    [Fact]
    public async Task WhatHeDrops_IsSettledAtTheFirstTry_HoweverItIsStartedOver()
    {
        await using var db = TestDb.Create();
        var (realm, company) = await RealmAsync(db);
        await Steps(db).PathAsync(realm, Player);
        async Task<string?> PlanOf(Guid run) => (await db.PveRuns.AsNoTracking().SingleAsync(r => r.Id == run)).DropsJson;

        var first = await BeginAsync(db, realm, company);
        string? plan = await PlanOf(first.RunId);
        Assert.NotNull(plan);

        var gaveUp = await Service(db).AbandonAsync(realm, Player, new PveAbandonRequest(first.RunId, SharedContract.Version));
        Assert.True(gaveUp.Outcome.Succeeded);
        Assert.Empty(gaveUp.Response!.Bloodied);
        Assert.Empty(await db.BloodiedCharacters.ToListAsync());

        var second = await BeginAsync(db, realm, company);
        Assert.Equal(plan, await PlanOf(second.RunId));
        (await db.PveRuns.SingleAsync(r => r.Id == second.RunId)).StartedAt = DateTime.UtcNow - WorldPveService.RunExpiry * 2;
        await db.SaveChangesAsync();

        // Days later, and his camp has moved.
        await LoseAsync(db, realm, "r2");
        await Steps(db).PathAsync(realm, Player);
        (await db.PlayerParties.SingleAsync()).SiteId = "r1:1";
        (await db.PlayerParties.SingleAsync()).RegionId = "r1";
        await db.SaveChangesAsync();
        Assert.Equal(plan, await PlanOf((await BeginAsync(db, realm, company, "r1")).RunId));
    }

    /// <summary>Giving up is free, and a begin holds the realm: tries must not pile up for it to read.</summary>
    [Fact]
    public async Task StartingOver_LeavesOnlyTheLatestTriesBehind()
    {
        await using var db = TestDb.Create();
        var (realm, company) = await RealmAsync(db);
        await Steps(db).PathAsync(realm, Player);

        string? plan = null;
        for (int i = 0; i < 5; i++)
        {
            var begun = await BeginAsync(db, realm, company);
            Assert.True((await Service(db).AbandonAsync(realm, Player, new PveAbandonRequest(begun.RunId, SharedContract.Version))).Outcome.Succeeded);
            string? drops = (await db.PveRuns.AsNoTracking().SingleAsync(r => r.Id == begun.RunId)).DropsJson;
            Assert.Equal(plan ?? drops, drops);
            plan = drops;
        }
        Assert.Equal(2, await db.PveRuns.CountAsync());
    }

    [Fact]
    public async Task HisFall_IsPaidOnce_WithTheChaptersReward()
    {
        await using var db = TestDb.Create();
        var (realm, company) = await RealmAsync(db);
        await Steps(db).PathAsync(realm, Player);
        var begun = await BeginAsync(db, realm, company);

        var won = await WinAsync(db, realm, begun.RunId);

        Assert.Equal((begun.Pay!.Experience, begun.Pay.Gold), (won.Experience, won.Gold));
        var piece = Assert.Single(won.Items, i => i.Id == won.Marches!.RewardItemId);
        Assert.Equal(MarchesRules.ChestRarity, piece.Rarity);
        Assert.True(await db.ItemGrants.AnyAsync(g => g.ItemId == piece.Id));
        Assert.StartsWith("Major ", won.Marches!.Lure);
        Assert.Contains(won.Materials!, m => m.MaterialName == won.Marches.Lure);
        Assert.True(await db.PlayerMaterials.AnyAsync(m => m.MaterialName == won.Marches.Lure && m.Quantity >= 1));
        Assert.Equal(0, await db.SeasonScores.Where(s => s.UserId == Player).SumAsync(s => s.ClearingPoints));

        var path = await Steps(db).PathAsync(realm, Player);
        Assert.Contains(RoadRules.Marches, path.Road);
        Assert.Null(path.Marches);
        Assert.Equal(5, await RoadRecord.WalkedAsync(db, Player));
        Assert.True(EnvoyRules.Due((await RowAsync(db)).RoadKeys.ToList()));
        Assert.IsType<BadRequestObjectResult>((await TryAsync(db, realm, company)).Result);
    }

    [Fact]
    public async Task LandLostWhileHeIsFought_TakesNothingFromTheWin()
    {
        await using var db = TestDb.Create();
        var (realm, company) = await RealmAsync(db);
        await Steps(db).PathAsync(realm, Player);
        var begun = await BeginAsync(db, realm, company);
        await LoseAsync(db, realm, "r2");

        Assert.NotNull((await WinAsync(db, realm, begun.RunId)).Marches!.RewardItemId);
    }

    [Fact]
    public async Task ASecondWin_PaysNothing()
    {
        await using var db = TestDb.Create();
        var (realm, company) = await RealmAsync(db);
        await Steps(db).PathAsync(realm, Player);
        var begun = await BeginAsync(db, realm, company);
        // Another of his fights, however it came to be open.
        var other = new PveRun { GameInstanceId = realm, UserId = Player, LocationId = MarchesRules.SiteId("r1"), FightLevel = MarchesRules.BaseLevel };
        db.PveRuns.Add(other);
        await db.SaveChangesAsync();
        await WinAsync(db, realm, begun.RunId);
        double gold = (await db.PlayerGold.AsNoTracking().SingleAsync()).SettledGold;

        Assert.IsType<BadRequestObjectResult>((await ClaimAsync(db, realm, other.Id)).Result);
        Assert.Equal(gold, (await db.PlayerGold.AsNoTracking().SingleAsync()).SettledGold);
    }

    [Fact]
    public async Task SomeoneBackInTheRealm_FightsHimAgain_WithoutTheChaptersReward()
    {
        await using var db = TestDb.Create();
        var (realm, company) = await RealmAsync(db, string.Join(',', RoadRules.Land, RoadRules.Fortify, RoadRules.Patrol, RoadRules.RewardKey(5)));
        await Steps(db).PathAsync(realm, Player);

        var won = await WinAsync(db, realm, (await BeginAsync(db, realm, company)).RunId);

        Assert.True(won.Experience > 0);
        Assert.Equal((null, null), (won.Marches!.RewardItemId, won.Marches.Lure));
    }

    [PostgresFact]
    public async Task AWinThatFails_AtAnyStep_IsUnpaid_AndCanBeClaimedAgain()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm, run;
        await using (var db = scratch.Context())
        {
            (realm, var company) = await RealmAsync(db);
            await Steps(db).PathAsync(realm, Player);
            run = (await BeginAsync(db, realm, company)).RunId;
            (await db.PveRuns.SingleAsync()).StartedAt = DateTime.UtcNow.AddMinutes(-3);
            await db.SaveChangesAsync();
        }
        int step = 1;
        for (; ; step++)
        {
            Assert.True(step < 40, "the claim never got through");
            await using var db = scratch.Context(new FailsAt(step));
            try
            {
                var answer = await Pve(db).Claim(realm, new PveClaimRequest(run, SharedContract.Version));
                Assert.True(answer.Result is OkObjectResult, (answer.Result as ObjectResult)?.Value?.ToString());
                break;
            }
            catch (InvalidOperationException) { }

            await using var after = scratch.Context();
            Assert.Null((await after.PveRuns.SingleAsync()).ClaimedAt);
            Assert.DoesNotContain(RoadRules.Marches, (await RowAsync(after)).RoadKeys);
            Assert.Empty(await after.ItemGrants.ToListAsync());
            Assert.Empty(await after.PlayerMaterials.ToListAsync());
        }
        Assert.True(step > 3, $"only {step} steps: this no longer covers the pay");
        await using var check = scratch.Context();
        Assert.Contains(RoadRules.RewardKey(5), (await RowAsync(check)).RoadKeys);
        Assert.Single(await check.ItemGrants.ToListAsync());
    }

    [PostgresFact]
    public async Task BeginsAndReadsAtOnce_AllGetThrough_AndLeaveOneFight()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm, company;
        await using (var db = scratch.Context())
        {
            (realm, company) = await RealmAsync(db);
            await Steps(db).PathAsync(realm, Player);
        }

        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            await using var db = scratch.Context();
            if (i % 2 == 0) await BeginAsync(db, realm, company, key: $"try {i}");
            else await Steps(db).PathAsync(realm, Player);
        })));

        await using var check = scratch.Context();
        Assert.Equal(1, await check.PveRuns.CountAsync());
        Assert.Equal(4, (await RowAsync(check)).MarchesTries);
    }

    [Fact]
    public void TheRecords_KnowHisFightApart() => Assert.Equal("marches", BossFightRecordService.FightKindOf("r2:marches"));
}
