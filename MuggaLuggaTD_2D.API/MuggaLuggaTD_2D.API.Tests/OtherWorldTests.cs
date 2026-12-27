using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// Other Worlds (design earth-kingdom §2-§3, Unity repo; queue earth-kingdom #1): the unlock record, the portal from
/// the capital (Mike, 2026-12-06) and RECALL, and that a company beyond the map is out of reach of everything at home.
/// </summary>
public class OtherWorldTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeGameContent _content = new();

    private GoldService Gold => new(_db, new FakeSessionLog(), NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet => new(_db, new FakeSessionLog(), NullLogger<MaterialWalletService>.Instance);
    private TavernService Tavern => new(_db, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<TavernService>.Instance);
    private ItemLedgerService Items => new(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance);

    private PartyService Parties =>
        new(_db, Tavern, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<PartyService>.Instance, Items);

    private OtherWorldService Worlds => new(_db, new FakeSessionLog());

    private WorldGarrisonService Garrison => new(
        _db, _content, Gold, new FakeSessionLog(), NullLogger<WorldGarrisonService>.Instance,
        new WarLogService(_db, new FakeHubContext(), NullLogger<WarLogService>.Instance, new FakeClock()));

    private static string Contract => SharedContract.Version;
    private static PartyPortalRequest Earth => new("earth", Contract);
    private static PartyRecallRequest Recall => new(Contract);

    public void Dispose() => _db.Dispose();

    /// <summary>A realm where the player's capital is r1, with four heroes, the first three in their company.</summary>
    private async Task<(Guid Instance, string Keep, Guid Company)> SeedAsync(bool unlocked = true)
    {
        var instance = await _db.AddInstanceAsync();
        var capital = TestWorld.OwnedBy(TestIds.Player, "r1");
        capital.IsCapital = true;
        await _db.AddWorldAsync(instance.Id, TestWorld.Blob(capital, TestWorld.OwnedBy(TestIds.Player, "r2")));

        var save = TestSave.Roster(Enumerable.Range(1, 4).Select(i => TestSave.Character($"hero-{i}")).ToArray());
        save.ActiveCharacterIds = new List<string> { "hero-1", "hero-2", "hero-3" };
        await _db.AddPlayerSaveAsync(instance.Id, TestIds.Player, TestSave.ToJson(save));

        if (unlocked) await Worlds.UnlockAsync(instance.Id, TestIds.Player, OtherWorld.Earth, "test");
        var (_, list) = await Parties.ListAsync(instance.Id, TestIds.Player);
        return (instance.Id, TestWorld.KeepIn(capital), list!.Parties.Single().Id);
    }

    // -----------------------------------------------------------------
    // The rules both sides read
    // -----------------------------------------------------------------

    [Fact]
    public void AWorldsPlacesBelongToTheWorld_AsARegionsSitesBelongToTheRegion()
    {
        // Every caller that turns a site into a region goes through RegionIdOf; a place in another world must answer
        // with the world's id, never with a region of the map.
        string place = OtherWorldRules.SiteId(OtherWorld.Earth, 3);

        Assert.Equal("world:earth:3", place);
        Assert.Equal("world:earth", SiteSpec.RegionIdOf(place));
        Assert.True(OtherWorldRules.TryParse(place, out var world));
        Assert.Equal(OtherWorld.Earth, world);
        Assert.True(OtherWorldRules.TryParse(OtherWorldRules.Id(OtherWorld.Earth), out _));
        Assert.Equal(3, OtherWorldRules.PlaceOf(place));
        Assert.Null(OtherWorldRules.PlaceOf("world:earth"));
    }

    [Theory]
    [InlineData("r1:0")]
    [InlineData("rift:12:0")]
    [InlineData("trial:7")]
    [InlineData("world:fire")]
    [InlineData("")]
    public void NothingElseIsAnOtherWorldPlace(string id) =>
        Assert.False(OtherWorldRules.TryParse(id, out _));

    [Fact]
    public void TheEarthKingdomIsAnEarthDelve()
    {
        var earth = OtherWorldRules.Info(OtherWorld.Earth);
        Assert.Equal("The Earth Kingdom", earth.Name);
        Assert.Equal(Enums.AffinityTypes.Earth, earth.Affinity);
        Assert.Equal(OtherWorldStyle.Delve, earth.Style);
    }

    // -----------------------------------------------------------------
    // The unlock
    // -----------------------------------------------------------------

    [Fact]
    public async Task AWorldIsSealedUntilThePlayerOpensIt_AndOpensOnce()
    {
        var (instance, _, _) = await SeedAsync(unlocked: false);

        Assert.False((await EarthOfAsync(instance, TestIds.Player)).Unlocked);
        Assert.True(await Worlds.UnlockAsync(instance, TestIds.Player, OtherWorld.Earth, "test"));
        Assert.False(await Worlds.UnlockAsync(instance, TestIds.Player, OtherWorld.Earth, "test"));

        Assert.True((await EarthOfAsync(instance, TestIds.Player)).Unlocked);
        Assert.Single(await _db.PlayerOtherWorlds.ToListAsync());
        // Another player in the realm has not opened it.
        Assert.False((await EarthOfAsync(instance, "someone-else")).Unlocked);
    }

    private async Task<OtherWorldDto> EarthOfAsync(Guid instance, string user) =>
        (await Worlds.ListAsync(instance, user)).Worlds.Single(w => w.World == "earth");

    // -----------------------------------------------------------------
    // The portal and RECALL
    // -----------------------------------------------------------------

    [Fact]
    public async Task ASealedWorldTakesNoCompany()
    {
        var (instance, _, company) = await SeedAsync(unlocked: false);

        var (outcome, _) = await Parties.PortalAsync(instance, TestIds.Player, company, Earth);

        Assert.Equal(PartyError.Sealed, outcome.Error);
        Assert.Null((await _db.PlayerParties.SingleAsync()).WorldId);
    }

    [Fact]
    public async Task ACompanyInTheCapitalStepsThrough_AndStandsOnNoHex()
    {
        var (instance, _, company) = await SeedAsync();

        var (outcome, response) = await Parties.PortalAsync(instance, TestIds.Player, company, Earth);

        Assert.True(outcome.Succeeded, outcome.Message);
        var abroad = Assert.Single(response!.Parties);
        Assert.Equal(CompanyState.Abroad, abroad.State);
        Assert.Equal("earth", abroad.WorldId);
        Assert.Null(abroad.RegionId);
        Assert.Null(abroad.SiteId);
        // Its heroes are not listed as committed: the company already says where they are.
        Assert.Empty(response.Commitments);
    }

    [Fact]
    public async Task ThePortalOpensOnlyInTheCapital()
    {
        // Mike, 2026-12-06: from the capital only.
        var (instance, _, company) = await SeedAsync();
        var party = await _db.PlayerParties.SingleAsync();
        party.RegionId = "r2";
        party.SiteId = "r2:0";
        await _db.SaveChangesAsync();

        var (outcome, _) = await Parties.PortalAsync(instance, TestIds.Player, company, Earth);

        Assert.Equal(PartyError.NotInCapital, outcome.Error);
        Assert.Equal(CompanyState.Idle, (await _db.PlayerParties.SingleAsync()).State);
    }

    [Fact]
    public async Task ACompanyOnTheMoveCannotStepThrough()
    {
        var (instance, _, company) = await SeedAsync();
        var party = await _db.PlayerParties.SingleAsync();
        party.State = CompanyState.InRun;
        await _db.SaveChangesAsync();

        var (outcome, _) = await Parties.PortalAsync(instance, TestIds.Player, company, Earth);

        Assert.Equal(PartyError.Busy, outcome.Error);
    }

    [Fact]
    public async Task AnUnknownWorldIsRefused()
    {
        var (instance, _, company) = await SeedAsync();

        var (outcome, _) = await Parties.PortalAsync(instance, TestIds.Player, company, new PartyPortalRequest("fire", Contract));

        Assert.Equal(PartyError.SiteNotFound, outcome.Error);
    }

    [Fact]
    public async Task RecallBringsTheCompanyHomeToTheKeep()
    {
        var (instance, keep, company) = await SeedAsync();
        await Parties.PortalAsync(instance, TestIds.Player, company, Earth);

        var (outcome, response) = await Parties.RecallAsync(instance, TestIds.Player, company, Recall);

        Assert.True(outcome.Succeeded, outcome.Message);
        var home = Assert.Single(response!.Parties);
        Assert.Equal(CompanyState.Idle, home.State);
        Assert.Null(home.WorldId);
        Assert.Equal("r1", home.RegionId);
        Assert.Equal(keep, home.SiteId);
    }

    [Fact]
    public async Task ACompanyAtHomeHasNothingToRecall()
    {
        var (instance, _, company) = await SeedAsync();

        var (outcome, _) = await Parties.RecallAsync(instance, TestIds.Player, company, Recall);

        Assert.Equal(PartyError.NotAbroad, outcome.Error);
    }

    [Fact]
    public async Task TheSeasonsEnd_LocksTheWorldAgain_AndBringsTheCompanyHome()
    {
        // Mike, 2026-12-18 (long-road §8, replacing 2026-12-06 Q1): each season a world is earned again.
        var (instance, _, company) = await SeedAsync();
        await Parties.PortalAsync(instance, TestIds.Player, company, Earth);

        await AutoFightService.ResetRealmAsync(_db, instance);
        await PartyService.ResetRealmAsync(_db, instance, 2);
        await FirstStepsService.ResetRealmAsync(_db, instance);
        await QuestService.ResetRealmAsync(_db, instance);
        await OtherWorldService.ResetRealmAsync(_db, instance);
        await _db.SaveChangesAsync();

        Assert.False(await Worlds.IsUnlockedAsync(instance, TestIds.Player, OtherWorld.Earth));
        Assert.Null((await _db.PlayerParties.SingleAsync()).WorldId);
    }

    // -----------------------------------------------------------------
    // Out of reach of everything at home
    // -----------------------------------------------------------------

    [Fact]
    public async Task HeroesAbroadFightNothingAtHome()
    {
        var (instance, _, company) = await SeedAsync();
        await Parties.PortalAsync(instance, TestIds.Player, company, Earth);

        var why = await PartyService.WhyCannotFightAsync(_db, NullLogger.Instance, await WorldAsync(instance), instance,
            TestIds.Player, new[] { "hero-1" });

        Assert.NotNull(why);
        Assert.Contains("another world", why);
    }

    [Fact]
    public async Task HeroesAbroadAreNotTakenIntoAGarrison()
    {
        var (instance, keep, company) = await SeedAsync();
        await Parties.PortalAsync(instance, TestIds.Player, company, Earth);

        await Garrison.SetAsync(instance, TestIds.Player, new GarrisonRequest(keep, new List<string> { "hero-1", "hero-4" }, Contract));

        // hero-4 was at the Hall and may stand guard; hero-1 is beyond the map and stays with the company.
        Assert.Equal(new[] { "hero-1", "hero-2", "hero-3" }, MarchingArmy.ReadIds((await _db.PlayerParties.SingleAsync()).CharacterIdsJson));
        var muster = await MarchingArmy.MusterAsync(_db, _content, NullLogger.Instance, instance, TestIds.Player,
            await WorldAsync(instance), new[] { "hero-1", "hero-4" });
        Assert.Equal(new[] { "hero-4" }, muster.CharacterIds);
    }

    [Fact]
    public async Task ACompanyAbroadCannotTakeHeroesFromTheHall()
    {
        var (instance, _, company) = await SeedAsync();
        await Parties.PortalAsync(instance, TestIds.Player, company, Earth);

        var (outcome, _) = await Parties.UpdateAsync(instance, TestIds.Player, company,
            new PartyUpdateRequest(null, null, new List<string> { "hero-1", "hero-2", "hero-3", "hero-4" }, Contract));

        Assert.Equal(PartyError.Busy, outcome.Error);
    }

    [Fact]
    public async Task ACompanyAbroadIsNotSeenByRivals()
    {
        var (instance, _, company) = await SeedAsync();
        await Parties.PortalAsync(instance, TestIds.Player, company, Earth);

        var (_, others) = await Parties.OthersAsync(instance, "someone-else");

        Assert.Empty(others!.Companies);
    }

    // -----------------------------------------------------------------
    // The second world (riftborn-world step 2; its gate is RiftbornGateTests')
    // -----------------------------------------------------------------

    [Fact]
    public void TheRiftbornsWorldIsOffered_AndKeepsNoUnlock()
    {
        Assert.True(OtherWorldRules.TryParseKey("riftborn", out var world));
        Assert.Equal(OtherWorldStyle.Road, OtherWorldRules.Info(world).Style);
        Assert.Equal(new[] { OtherWorld.Earth, OtherWorld.Riftborn, OtherWorld.Underworld, OtherWorld.Furnace }, OtherWorldRules.All.Select(w => w.World));
        Assert.Equal(new[] { OtherWorld.Earth, OtherWorld.Furnace }, OtherWorldRules.All.Where(w => w.KeepsUnlock).Select(w => w.World));
    }

    [Fact]
    public async Task TheEarthKingdomsUnlock_OpensNoOtherWorld()
    {
        var (instance, _, company) = await SeedAsync();

        var (outcome, _) = await Parties.PortalAsync(instance, TestIds.Player, company, new PartyPortalRequest("riftborn", Contract));

        Assert.Equal(PartyError.Sealed, outcome.Error);
        Assert.Null((await _db.PlayerParties.SingleAsync()).WorldId);
    }

    private async Task<System.Text.Json.Nodes.JsonNode> WorldAsync(Guid instance) =>
        System.Text.Json.Nodes.JsonNode.Parse((await _db.WorldViewGameData.SingleAsync(w => w.GameInstanceId == instance)).GameData)!;
}
