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
/// The Underworld on the server (design underworld §6, §7, §9, Unity repo): it opens with the realm's first win over the Sovereign and the
/// switch, takes nobody under level 25, and its places are fought from abroad, paid once a refill, and lost a step at a time.
/// </summary>
public class UnderworldTests : IDisposable
{
    private const string Hero = "hero", Friend = "friend";

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeSessionLog _log = new();
    private readonly FakeHubContext _hub = new();
    private readonly FakeGameContent _content = new()
    {
        DroppableItems = new[]
        {
            new ItemTemplate { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon },
            new ItemTemplate { ItemName = "Band", ItemType = ItemTypes.Bracelet },
            new ItemTemplate { ItemName = "Orb", ItemType = ItemTypes.Offhand },
        }
    };
    private UnderworldSettings _settings = new(true);
    private LevelCapSettings _levelCap = new(true);
    private Guid _realm, _company;

    public void Dispose() => _db.Dispose();

    private static string Contract => SharedContract.Version;

    private ItemLedgerService Items => new(_db, _log, NullLogger<ItemLedgerService>.Instance);
    private GoldService Gold => new(_db, _log, NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet => new(_db, _log, NullLogger<MaterialWalletService>.Instance);
    private TavernService Tavern => new(_db, _content, Wallet, Gold, _log, NullLogger<TavernService>.Instance);
    private UnderworldService Underworld => new(_db, _log, _settings, _levelCap, new WarLogService(_db, _hub, NullLogger<WarLogService>.Instance, TimeProvider.System), _hub,
        new LetterService(_db, _hub, NullLogger<LetterService>.Instance, TimeProvider.System));
    private FirstStepsService Steps => new(_db, _content, Items, _log, Wallet, Gold, _settings);
    private WorldPveService Pve => new(_db, _content, Wallet, Gold, Tavern, NullLogger<WorldPveService>.Instance, Items, hub: _hub, underworld: Underworld);
    private PartyService Parties => new(_db, Tavern, _content, Wallet, Gold, _log, NullLogger<PartyService>.Instance, Items, underworld: _settings);
    private OtherWorldService Worlds => new(_db, _log, _settings);

    /// <summary>A realm that has felled the Sovereign, and the player's company of one beyond the grave gates.</summary>
    private async Task RealmAsync(bool felled = true, bool abroad = true, long level = 25)
    {
        var instance = await _db.AddInstanceAsync();
        instance.WorldRaritiesFromSeason = 1;
        _realm = instance.Id;
        var capital = TestWorld.OwnedBy(TestIds.Player, "r1");
        capital.IsCapital = true;
        await _db.AddWorldAsync(_realm, TestWorld.Blob(capital, TestWorld.OwnedBy(TestIds.Rival, "r4")));
        foreach (var user in new[] { TestIds.Player, TestIds.Rival })
        {
            _db.Users.Add(new ApplicationUser { Id = user, UserName = user, DisplayName = user });
            await _db.AddPlayerSaveAsync(_realm, user, TestSave.ToJson(TestSave.Roster(TestSave.Character(Hero, level), TestSave.Character(Friend, 24))));
        }
        var company = new PlayerParty
        {
            GameInstanceId = _realm, UserId = TestIds.Player, Name = "The Vanguard", State = CompanyState.Idle, RegionId = "r1",
            SiteId = TestWorld.KeepIn(capital), CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { Hero }),
        };
        _db.PlayerParties.Add(company);
        if (felled) Fall("riftborn", TestIds.Rival);
        await _db.SaveChangesAsync();
        _company = company.Id;
        if (!abroad) return;
        var (outcome, _) = await SendAsync();
        Assert.True(outcome.Succeeded, outcome.Message);
    }

    private void Fall(string world, string user, bool givenUp = false) => _db.LordFalls.Add(new LordFall
    {
        GameInstanceId = _realm, SeasonNumber = 1, World = world, UserId = user, FellAt = DateTime.UtcNow.AddHours(-1), GivenUp = givenUp,
    });

    private Task<(PartyOutcome Outcome, PartiesResponse? Response)> SendAsync() =>
        Parties.PortalAsync(_realm, TestIds.Player, _company, new PartyPortalRequest("underworld", Contract));

    private Task<(PveOutcome Outcome, Guid RunId)> AskAsync(int region, int place, string? key = null, int empower = 0) =>
        Pve.BeginUnderworldAsync(_realm, TestIds.Player, new(UnderworldRules.PlaceId(region, place), Contract, null, _company, AttemptKey: key, Empower: empower));

    private async Task<Guid> BeginAsync(int region, int place, double secondsAgo = 600)
    {
        var (outcome, run) = await AskAsync(region, place);
        Assert.True(outcome.Succeeded, outcome.Message);
        (await _db.PveRuns.SingleAsync(r => r.Id == run)).StartedAt = DateTime.UtcNow.AddSeconds(-secondsAgo);
        await _db.SaveChangesAsync();
        return run;
    }

    private async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimAsync(Guid run, int? kills = null, Dictionary<string, int>? killed = null)
    {
        var (outcome, response, world) = await Pve.ClaimAsync(_realm, TestIds.Player, TestIds.Player, new PveClaimRequest(run, Contract, KillCount: kills, Kills: killed));
        Assert.Null(world);   // nothing there changes the realm's map
        return (outcome, response);
    }

    private async Task<PveClaimResponse> WinAsync(int region, int place)
    {
        var (outcome, response) = await ClaimAsync(await BeginAsync(region, place));
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.NotNull(response!.Underworld);
        return response;
    }

    /// <summary>The player at region <paramref name="region"/>, what is free there and its step.</summary>
    private Task<UnderworldDto> SetAsync(int region, int freed = 0, int step = 0, bool refillNow = false) =>
        Underworld.DebugSetRegionAsync(_realm, TestIds.Player, new UnderworldDebugRequest(region, freed, step, refillNow));

    private Task<UnderworldRegion> RowAsync(int region) =>
        _db.UnderworldRegions.AsNoTracking().SingleAsync(r => r.Region == region && r.UserId == TestIds.Player);

    // -----------------------------------------------------------------
    // Opening, and who may go
    // -----------------------------------------------------------------

    [Fact]
    public async Task WithTheSwitchOff_ItIsShutToEveryone_AndNotListed()
    {
        _settings = new UnderworldSettings();
        await RealmAsync(abroad: false);
        Assert.DoesNotContain((await Worlds.ListAsync(_realm, TestIds.Player)).Worlds, w => w.World == "underworld");
        Assert.False((await Underworld.ViewAsync(_realm, TestIds.Player)).Open);
        Assert.Equal(PartyError.Sealed, (await SendAsync()).Outcome.Error);
        Assert.Equal(PveError.NotPveTarget, (await AskAsync(1, 1)).Outcome.Error);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]   // whoever won it has left since: what the realm won stays won
    public async Task ItOpens_ToTheWholeRealm_WithItsFirstWinOverTheSovereign(bool felled, bool givenUp, bool open)
    {
        await RealmAsync(felled: false, abroad: false);
        if (felled) Fall("riftborn", TestIds.Rival, givenUp);
        else Fall("underworld", TestIds.Rival);   // another world's lord opens nothing here
        await _db.SaveChangesAsync();

        Assert.Equal(open, (await Worlds.ListAsync(_realm, TestIds.Player)).Worlds.Single(w => w.World == "underworld").Unlocked);
        var seen = await Underworld.ViewAsync(_realm, TestIds.Player);
        Assert.Equal((open, open ? TestIds.Rival : null, open ? 6 : 0), (seen.Open, seen.OpenedBy, seen.Regions.Count));
        Assert.Equal(open, (await SendAsync()).Outcome.Succeeded);
    }

    [Fact]
    public async Task NobodyUnder25_IsSent_NorFightsThere()
    {
        await RealmAsync(abroad: false, level: 24);
        var (outcome, _) = await SendAsync();
        Assert.Equal((PartyError.TooLow, "HERO IS LEVEL 24 · THE DEAD TAKE NO ONE UNDER 25"), (outcome.Error, outcome.Message));

        // Abroad there already, whatever let them: refused at the fight too.
        var company = await _db.PlayerParties.SingleAsync();
        (company.State, company.WorldId, company.RegionId, company.SiteId) = (CompanyState.Abroad, "underworld", null, null);
        await _db.SaveChangesAsync();
        var (fight, _) = await AskAsync(1, 1);
        Assert.Equal(PveError.FightersUnavailable, fight.Error);
        Assert.Contains("UNDER 25", fight.Message);
        Assert.Empty(_db.PveRuns);
        Assert.Empty(_db.UnderworldRegions);
    }

    [Fact]
    public async Task ACompanyBeyondAnotherGate_CantFightHere()
    {
        await RealmAsync();
        (await _db.PlayerParties.SingleAsync()).WorldId = "riftborn";
        await _db.SaveChangesAsync();
        Assert.Equal(PveError.NoCompanyThere, (await AskAsync(1, 1)).Outcome.Error);
    }

    // -----------------------------------------------------------------
    // Fights
    // -----------------------------------------------------------------

    [Fact]
    public async Task ABegin_SaysWhatWaits_AndTheSameAskAgain_IsTheSameFight()
    {
        await RealmAsync();
        await SetAsync(3, step: 4);
        var (_, run) = await AskAsync(3, 2, key: "k1");
        Assert.Equal(run, (await AskAsync(3, 2, key: "k1")).RunId);
        Assert.Single(_db.PveRuns);

        var fight = (await Pve.UnderworldEncounterOfAsync(run))!;
        Assert.Equal((3, 2, 31, 7, 4, 3), (fight.Region, fight.Place, fight.Level, fight.Empower, fight.Step, fight.Gates));
        Assert.Equal(new[] { GateRule.River }, fight.Rules);
        Assert.Equal("world:underworld:r3", fight.RegionId);
        var row = await _db.PveRuns.SingleAsync();
        Assert.Equal((31, (int)LocationType.Camp), (row.FightLevel, row.LocationType));
        Assert.Equal(PveError.NotPveTarget, (await AskAsync(3, 1, empower: 1)).Outcome.Error);
        Assert.Null(await Pve.UnderworldEncounterOfAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task TheGreatGate_OpensLast_AndItsFall_OpensTheNextLand()
    {
        await RealmAsync();
        Assert.Equal(PveError.NotPveTarget, (await AskAsync(1, 0)).Outcome.Error);
        Assert.Equal(PveError.NotPveTarget, (await AskAsync(2, 1)).Outcome.Error);
        for (int place = 1; place <= 3; place++) await WinAsync(1, place);
        Assert.Equal(PveError.NotPveTarget, (await AskAsync(1, 1)).Outcome.Error);   // shut in this refill

        var won = await WinAsync(1, 0);
        var gate = won.Underworld!;
        Assert.Equal((true, true, 20.0, 0b1111, (bool?)null), (gate.GateBroke, gate.NextOpened, gate.FirstFreedPoints, gate.Freed, gate.LordFirst));
        Assert.NotNull(gate.RefillsAt);
        Assert.Equal(ItemRarityTypes.Legendary, won.Items.Single(i => i.Id == gate.ChestItemIds![0]).Rarity);
        Assert.Equal(BossInfluenceRules.RisenServant, won.Items.Single(i => i.Id == gate.InfluenceItemId).BossInfluence);   // the first Warden's, for certain
        Assert.True((await AskAsync(2, 1)).Outcome.Succeeded);

        // The realm hears of its first at each gate, once.
        Assert.Equal((nameof(WarLogKind.UnderworldGateBroken), "1"), (await _db.WarLog.ToListAsync()).Select(w => (w.Kind, w.Detail)).Single());
        await Underworld.GateBrokenAsync(_realm, 1, TestIds.Rival, 1);
        Assert.Single(_db.WarLog);
        Assert.Contains(UnderworldService.ChangedEvent, _hub.MethodsSentTo(_realm));
        var banner = (await Underworld.ViewAsync(_realm, TestIds.Rival)).Banners.Single();
        Assert.Equal((TestIds.Player, 2, false), (banner.UserId, banner.Region, banner.FelledLord));
    }

    /// <summary>The price is the server's at the level fought, and a won fight pays its whole plan whatever the client says fell.</summary>
    [Fact]
    public async Task AWin_PaysWhatItShowed_AndTheWholePlan_WhateverTheClientSaysFell()
    {
        await RealmAsync();
        await SetAsync(2, step: 3);
        var run = await BeginAsync(2, 1);
        var plan = (await Pve.DropsOfAsync(run))!;
        var fight = await Pve.UnderworldEncounterOfAsync(run);
        var shown = (await Pve.PayOfAsync(_realm, fight!.SiteId, null, null, null, null, null, underworld: fight))!;

        var (outcome, won) = await ClaimAsync(run, kills: 0);
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal((shown.Experience, shown.Gold), (won!.Experience, won.Gold));
        long open = RunRewardCalculator.Calculate(28, UnderworldRules.WaveTier, _content.RunTuning, null, new Random(1), site: LocationType.Camp).Experience;
        Assert.Equal(UnderworldRules.Paid(open, 3), won.Experience);
        Assert.Equal(plan.Where(d => d.Item != null).Select(d => d.Item.Id).Order(), won.Items.Select(i => i.Id).Order());
        Assert.All(won.Items, i => Assert.True((int)i.PowerTier >= 5));
        Assert.Equal((false, null, 0.0), (won.Underworld!.GateBroke, won.Underworld.ChestItemIds, won.Underworld.FirstFreedPoints));

        // Once: neither the same run nor another begun before it pays again.
        Assert.Equal(PveError.RunAlreadyClaimed, (await ClaimAsync(run)).Outcome.Error);
    }

    private PveController Controller => new(_db, _hub, Pve,
        new SeasonScoreService(_db, Gold, new WorldProvisioningService(_db, NullLogger<WorldProvisioningService>.Instance), _hub, _log,
            NullLogger<SeasonScoreService>.Instance), _log, null!, null!, null!)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, TestIds.Player) }, "test"))
            }
        }
    };

    private static T Ok<T>(ActionResult<T> result) => Assert.IsType<T>(Assert.IsType<OkObjectResult>(result.Result).Value);

    [Fact]
    public async Task ThroughTheEndpoints_AFightSaysWhatItPays_ALossIsCounted_AndAFreedLandGivesItsPoints()
    {
        await RealmAsync();
        var request = new PveBeginRequest(UnderworldRules.PlaceId(1, 1), Contract, null, _company);
        var begun = Ok(await Controller.Begin(_realm, request));
        Assert.NotNull(begun.Underworld);
        Assert.NotNull(begun.Drops);
        Assert.True(begun.Pay!.Experience > 0);

        (await _db.PveRuns.SingleAsync(r => r.Id == begun.RunId)).StartedAt = DateTime.UtcNow.AddMinutes(-10);
        await _db.SaveChangesAsync();
        Assert.Empty(Ok(await Controller.Abandon(_realm, new PveAbandonRequest(begun.RunId, Contract))).Bloodied);
        Assert.Equal(1, PathRules.LossesAt((await _db.UnderworldRegions.SingleAsync()).Losses, 1));

        for (int place = 1; place <= 3; place++) await WinAsync(1, place);
        var gate = await BeginAsync(1, UnderworldRules.GreatGate);
        var won = Ok(await Controller.Claim(_realm, new PveClaimRequest(gate, Contract)));
        Assert.Equal(UnderworldRules.FirstFreedPoints(1), won.Underworld!.FirstFreedPoints);
        Assert.Equal(UnderworldRules.FirstFreedPoints(1), (await _db.SeasonScores.SingleAsync(s => s.UserId == TestIds.Player)).ClearingPoints);
    }

    [Fact]
    public async Task AFightUnderWay_WhenTheSwitchIsShut_PaysNothing()
    {
        await RealmAsync();
        var run = await BeginAsync(1, 1);
        _settings = new UnderworldSettings();
        var (outcome, response) = await ClaimAsync(run);
        Assert.Equal(PveError.NotPveTarget, outcome.Error);
        Assert.Null(response);
    }

    [Fact]
    public async Task AWinSoonerThanItsGatesCanBreak_IsNotCounted()
    {
        await RealmAsync();
        await SetAsync(2);
        var run = await BeginAsync(2, 1, secondsAgo: 55);   // three gates: a minute
        Assert.Equal(PveError.RunTooFast, (await ClaimAsync(run)).Outcome.Error);
        Assert.Null((await _db.PveRuns.AsNoTracking().SingleAsync()).ClaimedAt);
        Assert.Equal(0, (await RowAsync(2)).Freed);
    }

    [Fact]
    public async Task ALoss_CostsAStep_AndEasesAPlaceFromTheThird_UntilItsLandIsFreed()
    {
        await RealmAsync();
        await SetAsync(2, step: 2);
        async Task<UnderworldPlaceDto> PlaceAsync() => (await Underworld.ViewAsync(_realm, TestIds.Player)).Regions[1].Places[1];

        // Given up at once is no loss; given up or found open after a minute is one.
        var (quit, _) = await Pve.LoseUnderworldAsync(_realm, TestIds.Player, await BeginAsync(2, 1, secondsAgo: 30));
        Assert.True(quit.Succeeded);
        Assert.Equal((2, 0), ((await RowAsync(2)).Step, (await RowAsync(2)).Losses));

        var lost = await BeginAsync(2, 1);
        Assert.True((await Pve.LoseUnderworldAsync(_realm, TestIds.Player, lost)).Outcome.Succeeded);
        Assert.Equal(PveError.RunAlreadyClaimed, (await Pve.LoseUnderworldAsync(_realm, TestIds.Player, lost)).Outcome.Error);
        Assert.Equal(PveError.RunAlreadyClaimed, (await ClaimAsync(lost)).Outcome.Error);
        await BeginAsync(2, 1);
        await BeginAsync(2, 1);   // the one before was left open
        Assert.Equal((0, 2), ((await RowAsync(2)).Step, PathRules.LossesAt((await RowAsync(2)).Losses, 1)));
        Assert.Equal(28, (await PlaceAsync()).Level);
        await BeginAsync(2, 1);
        Assert.Equal(27, (await PlaceAsync()).Level);
        var run = await BeginAsync(2, 1);
        Assert.Equal((26, 2), ((await Pve.UnderworldEncounterOfAsync(run))!.Level, (await Pve.UnderworldEncounterOfAsync(run))!.Eased));

        (await _db.UnderworldRegions.SingleAsync(r => r.Region == 2)).FirstFreedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        Assert.Equal(28, (await PlaceAsync()).Level);
    }

    [Fact]
    public async Task WhatAPlaceHolds_IsRolledAnewByEachLoss_ButItsOneTopRollIsKept()
    {
        await RealmAsync();
        await SetAsync(2);
        async Task<List<string?>> HeldAsync(int place, double secondsAgo) =>
            (await Pve.DropsOfAsync(await BeginAsync(2, place, secondsAgo)))!
                // Not the roll above Legendary, which a loss keeps.
                .Where(d => d.Item != null && d.Item.Rarity < ItemRarityTypes.Riftforged).Select(d => (string?)d.Item!.Id).ToList();
        var other = await HeldAsync(2, 5);
        var first = await HeldAsync(1, 5);
        Assert.NotEmpty(first);
        Assert.Equal(first, await HeldAsync(1, 600));      // given up before it was fought: no loss, so the same
        Assert.Empty(first.Intersect(await HeldAsync(1, 5)));   // lost at step 0: rolled anew
        Assert.Equal(other, await HeldAsync(2, 600));      // the other places keep theirs

        var row = await _db.UnderworldRegions.SingleAsync(r => r.Region == 2);
        row.Step = 1;
        var top = new RunDrop { Kill = 5, Quantity = 1, Item = FirstStepsRules.RollPiece(_content.DroppableItems, new Random(1), 28, ItemRarityTypes.Deathless, 5) };
        row.TopDropsJson = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, RunDrop?> { [$"{row.Refill}:1"] = top }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        await _db.SaveChangesAsync();
        var after = (await Pve.DropsOfAsync(await BeginAsync(2, 1)))!;   // the one left open cost the step
        Assert.Equal(0, (await RowAsync(2)).Step);
        Assert.Contains(after, d => d.Item?.Id == top.Item.Id);
    }

    [Theory]
    [InlineData(60, 60, true)]
    [InlineData(74, 60, true)]
    [InlineData(75, 60, false)]
    [InlineData(86, 60, false)]   // the fastest three-gate win on the bench
    [InlineData(73, 40, false)]   // and the fastest of two
    public void AWinNearTheLeast_IsLogged(double fought, double least, bool quick) =>
        Assert.Equal(quick, WorldPveService.IsQuickWin(fought, least));

    [Fact]
    public async Task AFreedLand_FillsAgainAnHourLater_AStepStronger_AndAWinFromBefore_PaysNothing()
    {
        await RealmAsync();
        await SetAsync(2);
        var old = await BeginAsync(2, 1);
        await SetAsync(2, freed: 0b1111, step: 3, refillNow: true);
        var seen = (await Underworld.ViewAsync(_realm, TestIds.Player)).Regions[1];
        Assert.Equal((0, 4, 1), (seen.Freed, seen.Step, seen.Refill));
        Assert.Equal((0b1111, 3), ((await RowAsync(2)).Freed, (await RowAsync(2)).Step));   // a look writes nothing

        Assert.Equal(PveError.RunAlreadyClaimed, (await ClaimAsync(old)).Outcome.Error);
        await SetAsync(2, freed: 0b1110);
        var again = (await WinAsync(2, 0)).Underworld!;
        Assert.Equal((0.0, false, null), (again.FirstFreedPoints, again.NextOpened, again.ChestItemIds));
    }

    [Fact]
    public void KillsCount_OnlyTheDead_AndNoMoreThanAnOpenFields()
    {
        int most = UnderworldRules.MostKills(_content.RunTuning, 1);
        var kills = QuestRules.ClampKills(new Dictionary<string, int> { ["Zombie"] = 100000, ["Goblin"] = 50 }, UnderworldRules.Peoples, most);
        Assert.Equal(new[] { "Zombie" }, kills.Keys);
        Assert.True(kills["Zombie"] < most * 2);
    }

    // -----------------------------------------------------------------
    // The Lord of Death
    // -----------------------------------------------------------------

    [Fact]
    public async Task HisFirstFall_LiftsTheRealmsCap_BeforeItPays_AndIsWrittenOnce()
    {
        await RealmAsync();
        await RealmLevels.LiftAsync(_db, _log, _levelCap, _realm, RealmLevels.Sovereign, DateTime.UtcNow);
        await SetAsync(6, freed: 0b1110);
        var won = await WinAsync(6, 0);

        Assert.Equal((true, 100.0, false), (won.Underworld!.LordFirst, won.Underworld.FirstFreedPoints, won.Underworld.NextOpened));
        Assert.Equal(40, won.LevelCap);
        Assert.Contains(won.Items, i => won.Underworld.ChestItemIds!.Contains(i.Id) && i.Rarity == ItemRarityTypes.Deathless);
        Assert.Equal(BossInfluenceRules.SoulRing, won.Items.Single(i => i.Id == won.Underworld.InfluenceItemId).BossInfluence);
        Assert.Equal((nameof(WarLogKind.LordOfDeathFelled), "first"), (await _db.WarLog.ToListAsync()).Select(w => (w.Kind, w.Detail)).Single());
        var seen = await Underworld.ViewAsync(_realm, TestIds.Player);
        Assert.Equal((TestIds.Player, true), (seen.LordFirstFell!.Name, seen.LordFelledAt != null));
        Assert.True(seen.Banners.Single().FelledLord);
        // The Sovereign's first fall, and what it opened, are not his.
        Assert.Equal(TestIds.Rival, (await SovereignService.FirstFallAsync(_db, _realm, 1))!.UserId);

        await SetAsync(6, freed: 0b1110);
        var again = await WinAsync(6, 0);
        Assert.Equal((null, 0.0), (again.Underworld!.LordFirst, again.Underworld.FirstFreedPoints));
        Assert.Equal(2, await _db.LordFalls.CountAsync());
        Assert.False(await Underworld.FellAsync(_realm, TestIds.Rival));   // another player's first is not the realm's
        Assert.Equal(40, await RealmLevels.CapAsync(_db, _realm));
    }

    [Fact]
    public async Task HeIsNotReached_NorCounted_WhileAGateAboveStands()
    {
        await RealmAsync();
        await SetAsync(6, freed: 0b1110);
        var run = await BeginAsync(6, 0);
        (await _db.UnderworldRegions.SingleAsync(r => r.Region == 4)).FirstFreedAt = null;
        await _db.SaveChangesAsync();
        Assert.False((await ClaimAsync(run)).Outcome.Succeeded);
        Assert.Single(_db.LordFalls);
        Assert.Equal(PveError.NotPveTarget, (await AskAsync(6, 0)).Outcome.Error);
    }

    [Fact]
    public async Task OnceTheSeasonIsOver_HisFallLiftsNothing()
    {
        await RealmAsync();
        await SetAsync(6, freed: 0b1110);
        var run = await BeginAsync(6, 0);
        var instance = await _db.GameInstances.SingleAsync();
        instance.SeasonStartedAt = DateTime.UtcNow.AddDays(-instance.SeasonLengthDays - 1);
        await _db.SaveChangesAsync();
        Assert.Equal(PveError.NotPveTarget, (await ClaimAsync(run)).Outcome.Error);
        Assert.Single(_db.LordFalls);
        Assert.Equal(30, await RealmLevels.CapAsync(_db, _realm));
    }

    // -----------------------------------------------------------------
    // Chapter XI, and what the realm is written (underworld #12)
    // -----------------------------------------------------------------

    /// <summary>The player's path walked, and their road to the end of a chapter, paid.</summary>
    private async Task RoadAsync(int chapter)
    {
        _db.FirstStepsProgress.Add(new FirstStepsProgress
        {
            GameInstanceId = _realm, UserId = TestIds.Player, ChestOpenedAt = DateTime.UtcNow,
            Done = string.Join(',', GuidedPathRules.Steps.Select(s => s.Key).Concat(GuidedPathRules.RewardedChapters.Select(GuidedPathRules.RewardKey))),
            Road = string.Join(',', RoadRules.StepsIn(false).Where(s => s.Chapter <= chapter).Select(s => s.Key)
                .Concat(RoadRules.RewardedChapters.Where(c => c <= chapter).Select(RoadRules.RewardKey))),
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private async Task<int> HeldAsync(string material) =>
        await _db.PlayerMaterials.AsNoTracking().Where(m => m.UserId == TestIds.Player && m.MaterialName == material).SumAsync(m => m.Quantity);

    [Fact]
    public async Task TheChapter_FollowsTheWayDown_AndPaysOnce_AtHisFall()
    {
        await RealmAsync();
        await RoadAsync(7);
        var path = await Steps.PathAsync(_realm, TestIds.Player);
        Assert.True(path.UnderworldOpen);
        Assert.Equal((RoadRules.Threshold, true), (path.RoadCurrent, path.Road.Contains(RoadRules.Gates)));   // a company there is enough

        for (int region = 1; region <= UnderworldRules.Regions; region++) await SetAsync(region, freed: (1 << UnderworldRules.Places) - 1);
        _db.ChangeTracker.Clear();
        Assert.Equal(RoadRules.Lord, (await Steps.PathAsync(_realm, TestIds.Player)).RoadCurrent);
        Assert.Equal(0, await HeldAsync(RiftLoot.ShardName));

        Fall("underworld", TestIds.Player);
        await _db.SaveChangesAsync();
        for (int i = 0; i < 2; i++)
        {
            _db.ChangeTracker.Clear();
            Assert.Equal(RoadRules.Matriarch, (await Steps.PathAsync(_realm, TestIds.Player)).RoadCurrent);   // back to what was left
            Assert.Equal((RoadRules.ChapterElevenShards, 1), (await HeldAsync(RiftLoot.ShardName), await HeldAsync(GemRules.DeepGeode)));
        }
    }

    [Theory]
    [InlineData(false, true)]   // the switch off
    [InlineData(true, false)]   // the Sovereign still standing
    public async Task WhileItIsShut_TheRoadEndsAtChapterX_AndNobodyIsWritten(bool open, bool felled)
    {
        _settings = new UnderworldSettings(open);
        await RealmAsync(felled, abroad: false);
        await RoadAsync(10);
        var path = await Steps.PathAsync(_realm, TestIds.Player);
        Assert.Equal((null, false), (path.RoadCurrent, path.UnderworldOpen));
        await Underworld.TellOpenAsync(_realm, TestIds.Player);
        Assert.Empty(await _db.Letters.ToListAsync());
        Assert.Equal(30, await RealmLevels.CapAsync(_db, _realm));
    }

    [Fact]
    public async Task ARealmOpenBeforeItsRelease_GetsItsCap_AndEachPlayerOneLetter()
    {
        await RealmAsync(abroad: false);
        Assert.Equal(30, await RealmLevels.CapAsync(_db, _realm));   // the Sovereign fell before the lift was on
        for (int i = 0; i < 3; i++)
        {
            await Underworld.TellOpenAsync(_realm, TestIds.Player);
            _db.ChangeTracker.Clear();
            if (i != 1) continue;
            _db.Letters.RemoveRange(_db.Letters);   // kept no longer, and still not sent again
            await _db.SaveChangesAsync();
        }
        Assert.Empty(_db.Letters);
        Assert.Equal(35, await RealmLevels.CapAsync(_db, _realm));

        await Underworld.TellOpenAsync(_realm, TestIds.Rival);
        var letter = await _db.Letters.SingleAsync();
        Assert.Equal((nameof(LetterKind.UnderworldOpen), TestIds.Rival, TestIds.Rival, "35"), (letter.Kind, letter.UserId, letter.ActorName, letter.Detail));
        Assert.Empty(RoadRecord.SeenIn(await _db.FirstStepsProgress.SingleAsync(p => p.UserId == TestIds.Player)));   // no crossing seen by it
    }

    [Fact]
    public async Task WhileTheCapMayNotLift_NobodyIsTold_SoTheFirstLetterLiftsItLater()
    {
        _levelCap = new LevelCapSettings(false);
        await RealmAsync(abroad: false);
        await Underworld.TellOpenAsync(_realm, TestIds.Player);
        Assert.Empty(await _db.Letters.ToListAsync());

        _levelCap = new LevelCapSettings(true);
        await Underworld.TellOpenAsync(_realm, TestIds.Player);
        Assert.Equal("35", (await _db.Letters.SingleAsync()).Detail);
        Assert.Equal(35, await RealmLevels.CapAsync(_db, _realm));
    }

    [Fact]
    public async Task ARollKeptBesideAFriend_IsNotTheirWayDown_ButAFightOfTheirOwnIs()
    {
        await RealmAsync(abroad: false);
        await RoadAsync(7);
        int days = (await _db.GameInstances.SingleAsync(g => g.Id == _realm)).SeasonLengthDays;
        var row = UnderworldService.RowOf(_db, new Dictionary<int, UnderworldRegion>(), _realm, 1, TestIds.Player, 1, days);
        row.TopDropsJson = "{\"0:1\":null}";
        await _db.SaveChangesAsync();
        Assert.DoesNotContain(RoadRules.Gates, (await Steps.PathAsync(_realm, TestIds.Player)).Road);
        Assert.Null((await UnderworldService.ChronicleAsync(_db, _realm, 1))(TestIds.Player).Road);

        row.Losses = 1;
        await _db.SaveChangesAsync();
        Assert.Contains(RoadRules.Gates, (await Steps.PathAsync(_realm, TestIds.Player)).Road);
        Assert.Equal(0, (await UnderworldService.ChronicleAsync(_db, _realm, 1))(TestIds.Player).Road);
    }

    [Fact]
    public async Task HisFirstFall_IsWrittenToEveryone_AndALaterOneToNobody()
    {
        await RealmAsync();
        await _db.AddPlayerSaveAsync(_realm, TestIds.Owner, "{}");
        await SetAsync(6, freed: 0b1110);
        Assert.True((await WinAsync(6, UnderworldRules.GreatGate)).Underworld != null);
        var letters = await _db.Letters.AsNoTracking().Where(l => l.Kind == nameof(LetterKind.LordOfDeathFelled)).ToListAsync();
        Assert.Equal(3, letters.Select(l => l.UserId).Distinct().Count());
        Assert.All(letters, l => Assert.Equal((TestIds.Player, "40"), (l.ActorName, l.Detail)));

        await Underworld.FellAsync(_realm, TestIds.Rival);
        Assert.Equal(3, await _db.Letters.CountAsync(l => l.Kind == nameof(LetterKind.LordOfDeathFelled)));
    }

    [Fact]
    public async Task TheChronicles_KeepTheWayDown_AndTheLordsFelledOrHelpedFall()
    {
        await RealmAsync(abroad: false);
        await SetAsync(2, freed: (1 << UnderworldRules.Places) - 1);
        Fall("underworld", TestIds.Player, givenUp: true);
        _db.PveRuns.Add(new PveRun
        {
            GameInstanceId = _realm, UserId = TestIds.Player, LocationId = SovereignRules.FirstSiteId, StartedAt = DateTime.UtcNow.AddMinutes(1), CoopGuest = true,
            CoopOutcome = CoopOutcome.Won, FighterIdsJson = "[]",
        });
        await _db.SaveChangesAsync();
        var kept = await UnderworldService.ChronicleAsync(_db, _realm, 1);
        Assert.Equal((2, "riftborn", "riftborn,underworld"), kept(TestIds.Player));   // helped one fall; gave the other up by leaving, but the realm's stands
        Assert.Equal((null, "riftborn", "riftborn,underworld"), kept(TestIds.Rival));
        Assert.Equal((null, "", "riftborn,underworld"), kept(TestIds.Owner));
    }

    // -----------------------------------------------------------------
    // The season, and leaving
    // -----------------------------------------------------------------

    [Fact]
    public async Task EveryWayDown_GoesWithTheSeason_AndWithAPlayerWhoLeaves()
    {
        await RealmAsync();
        await SetAsync(2);
        UnderworldService.ResetRealm(_db, _realm);
        await _db.SaveChangesAsync();
        Assert.Empty(_db.UnderworldRegions);

        await SetAsync(3);
        await Underworld.DebugSetRegionAsync(_realm, TestIds.Rival, new UnderworldDebugRequest(1, 0, 0, false));
        Fall("underworld", TestIds.Player);
        await _db.SaveChangesAsync();
        Assert.Equal(RealmLeaveOutcome.Left, await new RealmDepartureService(_db, _log, Gold, _hub).LeaveAsync(_realm, TestIds.Player));
        _db.ChangeTracker.Clear();
        Assert.Equal(TestIds.Rival, (await _db.UnderworldRegions.SingleAsync()).UserId);
        Assert.True((await _db.LordFalls.SingleAsync(f => f.World == "underworld")).GivenUp);   // the realm's win stands
    }
}
