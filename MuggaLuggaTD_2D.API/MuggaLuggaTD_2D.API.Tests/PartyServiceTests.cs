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
/// Companies (<c>docs/design/parties-and-travel.md</c>, Unity repo, phase 1): how many a player may
/// lead, who may join one, and what wins over membership.
///
/// <para>What is pinned is that a company is a standing arrangement and never a way round a
/// commitment: a garrisoned, captive or sieging character is in no company and fights no run.</para>
/// </summary>
public class PartyServiceTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeGameContent _content = new();

    private GoldService Gold => new(_db, new FakeSessionLog(), NullLogger<GoldService>.Instance);

    private MaterialWalletService Wallet =>
        new(_db, new FakeSessionLog(), NullLogger<MaterialWalletService>.Instance);

    private TavernService Tavern =>
        new(_db, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<TavernService>.Instance);

    private PartyService Service =>
        new(_db, Tavern, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<PartyService>.Instance, Items) { Dice = _dice };

    private ItemLedgerService Items => new(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance);

    private WorldGarrisonService Garrison => new(
        _db, _content, Gold, new FakeSessionLog(), NullLogger<WorldGarrisonService>.Instance,
        new WarLogService(_db, new FakeHubContext(), NullLogger<WarLogService>.Instance, new FakeClock()));

    private WorldPveService Pve =>
        new(_db, _content, Wallet, Gold, Tavern, NullLogger<WorldPveService>.Instance, Items);

    private static string Contract => SharedContract.Version;

    public void Dispose() => _db.Dispose();

    /// <summary>
    /// A realm where the player holds one region (their capital) and has six characters, the first
    /// three of them in the save's active party.
    /// </summary>
    private async Task<(Guid Instance, string Keep)> SeedAsync(int purchasedSlots = 0)
    {
        var instance = await _db.AddInstanceAsync();
        var region = TestWorld.OwnedBy(TestIds.Player, "r1");
        region.IsCapital = true;
        await _db.AddWorldAsync(instance.Id, TestWorld.Blob(region));

        var save = TestSave.Roster(Enumerable.Range(1, 6).Select(i => TestSave.Character($"hero-{i}")).ToArray());
        save.ActiveCharacterIds = new List<string> { "hero-1", "hero-2", "hero-3" };
        await _db.AddPlayerSaveAsync(instance.Id, TestIds.Player, TestSave.ToJson(save));

        if (purchasedSlots > 0)
        {
            _db.TavernStates.Add(new TavernState
            {
                GameInstanceId = instance.Id, UserId = TestIds.Player, PurchasedRosterSlots = purchasedSlots
            });
            await _db.SaveChangesAsync();
        }

        return (instance.Id, TestWorld.KeepIn(region));
    }

    [Fact]
    public async Task TwoFirstReadsAtOnce_FormOneCompany()
    {
        // The Hall's opening reads (companies, the letters' catch-up) once each formed a Vanguard.
        string store = $"race-{Guid.NewGuid()}";
        Guid instance;
        await using (var seed = TestDb.Create(store))
        {
            instance = (await seed.AddInstanceAsync()).Id;
            var region = TestWorld.OwnedBy(TestIds.Player, "r1");
            region.IsCapital = true;
            await seed.AddWorldAsync(instance, TestWorld.Blob(region));
            var save = TestSave.Roster(TestSave.Character("hero-1"), TestSave.Character("hero-2"));
            save.ActiveCharacterIds = new List<string> { "hero-1", "hero-2" };
            await seed.AddPlayerSaveAsync(instance, TestIds.Player, TestSave.ToJson(save));
        }

        var contexts = Enumerable.Range(0, 4).Select(_ => TestDb.Create(store)).ToList();
        try
        {
            await Task.WhenAll(contexts.Select(db => Task.Run(() =>
            {
                var gold = new GoldService(db, new FakeSessionLog(), NullLogger<GoldService>.Instance);
                var wallet = new MaterialWalletService(db, new FakeSessionLog(), NullLogger<MaterialWalletService>.Instance);
                var tavern = new TavernService(db, _content, wallet, gold, new FakeSessionLog(), NullLogger<TavernService>.Instance);
                var items = new ItemLedgerService(db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance);
                return new PartyService(db, tavern, _content, wallet, gold, new FakeSessionLog(), NullLogger<PartyService>.Instance, items)
                    .ListAsync(instance, TestIds.Player);
            })));

            await using var check = TestDb.Create(store);
            Assert.Single(await check.PlayerParties.ToListAsync());
        }
        finally
        {
            foreach (var db in contexts) await db.DisposeAsync();
        }
    }

    private static PartyCreateRequest Form(params string[] ids) => new(null, null, ids.ToList(), Contract);

    private static PartyUpdateRequest Man(params string[] ids) => new(null, null, ids.ToList(), Contract);

    // -----------------------------------------------------------------
    // The first company
    // -----------------------------------------------------------------

    [Fact]
    public async Task TheFirstCompanyIsThePartyThePlayerAlreadyHad()
    {
        // Nothing changes for a player who never forms a second: their active party is their company.
        var (instance, keep) = await SeedAsync();

        var (outcome, response) = await Service.ListAsync(instance, TestIds.Player);

        Assert.True(outcome.Succeeded, outcome.Message);
        var first = Assert.Single(response!.Parties);
        Assert.Equal(CompanyRules.DefaultName(1), first.Name);
        Assert.Equal(new[] { "hero-1", "hero-2", "hero-3" }, first.CharacterIds);
        Assert.Equal(CompanyState.Idle, first.State);
        Assert.Equal("r1", first.RegionId);
        Assert.Equal(keep, first.SiteId);
    }

    [Fact]
    public async Task AFirstCompanyFormedBeforeTheSeat_StandsAtTheKeepOnceThereIsOne()
    {
        // A newcomer's save loads before the world seats them, so their first company was formed nowhere and could
        // neither walk nor march: Reclaiming's intro never started (2026-11-12).
        var (instance, keep) = await SeedAsync();
        await Service.ListAsync(instance, TestIds.Player);
        var stray = await _db.PlayerParties.SingleAsync();
        stray.RegionId = null;
        stray.SiteId = null;
        await _db.SaveChangesAsync();

        var (_, response) = await Service.ListAsync(instance, TestIds.Player);

        var first = Assert.Single(response!.Parties);
        Assert.Equal("r1", first.RegionId);
        Assert.Equal(keep, first.SiteId);
    }

    [Fact]
    public async Task TheFirstCompanyIsFormedOnce()
    {
        var (instance, _) = await SeedAsync();

        await Service.ListAsync(instance, TestIds.Player);
        await Service.ListAsync(instance, TestIds.Player);

        Assert.Single(await _db.PlayerParties.ToListAsync());
    }

    [Fact]
    public async Task TheFirstCompanyLeavesOutAnyoneAlreadyGarrisoned()
    {
        var (instance, keep) = await SeedAsync();
        var (_, _, world) = await Garrison.SetAsync(instance, TestIds.Player,
            new GarrisonRequest(keep, new List<string> { "hero-2" }, Contract));
        await PersistAsync(instance, world);

        var (_, response) = await Service.ListAsync(instance, TestIds.Player);

        Assert.Equal(new[] { "hero-1", "hero-3" }, response!.Parties[0].CharacterIds);
        Assert.Contains(response.Commitments, c => c.CharacterId == "hero-2" && c.Reason == "garrisoned");
    }

    // -----------------------------------------------------------------
    // How many
    // -----------------------------------------------------------------

    [Fact]
    public async Task APlayerLeadsOneCompanyForEveryFourRosterSlots()
    {
        // One region held: a cap of 11, so two companies. The third is refused.
        var (instance, _) = await SeedAsync();

        var (second, response) = await Service.CreateAsync(instance, TestIds.Player, Form("hero-4"));
        Assert.True(second.Succeeded, second.Message);
        Assert.Equal(2, response!.MaxParties);

        var (third, _) = await Service.CreateAsync(instance, TestIds.Player, Form("hero-5"));
        Assert.Equal(PartyError.TooManyCompanies, third.Error);
        Assert.Equal(2, await _db.PlayerParties.CountAsync());
    }

    [Fact]
    public async Task BoughtRosterSlotsBuyCompaniesToo()
    {
        // 11 + 6 bought = 17, so four.
        var (instance, _) = await SeedAsync(purchasedSlots: 6);

        var (_, response) = await Service.ListAsync(instance, TestIds.Player);

        Assert.Equal(4, response!.MaxParties);
    }

    // -----------------------------------------------------------------
    // Who may join
    // -----------------------------------------------------------------

    [Fact]
    public async Task ACharacterMarchesWithOneCompanyAtATime()
    {
        var (instance, _) = await SeedAsync();

        var (outcome, _) = await Service.CreateAsync(instance, TestIds.Player, Form("hero-1"));

        Assert.Equal(PartyError.InAnotherCompany, outcome.Error);
        Assert.Single(await _db.PlayerParties.ToListAsync());
    }

    // -----------------------------------------------------------------
    // Changing companies: only in the same region (world roster, Mike 2026-12-05)
    // -----------------------------------------------------------------

    /// <summary>Forms a second company of hero-4 and hero-5 at the capital, and stands it in <paramref name="regionId"/>.</summary>
    private async Task<(Guid Instance, PlayerParty First, PlayerParty Second)> TwoCompaniesAsync(string regionId = "r1")
    {
        var (instance, _) = await SeedAsync(purchasedSlots: 6);
        var (made, formed) = await Service.CreateAsync(instance, TestIds.Player, Form("hero-4", "hero-5"));
        Assert.True(made.Succeeded, made.Message);
        var first = await _db.PlayerParties.SingleAsync(p => p.Id == formed!.Parties[0].Id);
        var second = await _db.PlayerParties.SingleAsync(p => p.Id == formed!.Parties[1].Id);
        second.RegionId = regionId;
        await _db.SaveChangesAsync();
        return (instance, first, second);
    }

    [Fact]
    public async Task AHeroMovesStraightFromACompanyAtRestInTheSameRegion()
    {
        var (instance, first, second) = await TwoCompaniesAsync();

        var (outcome, response) = await Service.UpdateAsync(instance, TestIds.Player, first.Id, Man("hero-1", "hero-2", "hero-3", "hero-4"));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(new[] { "hero-1", "hero-2", "hero-3", "hero-4" }, response!.Parties.Single(p => p.Id == first.Id).CharacterIds);
        Assert.Equal(new[] { "hero-5" }, response.Parties.Single(p => p.Id == second.Id).CharacterIds);
    }

    [Fact]
    public async Task AHeroInAnotherRegion_CannotJoin()
    {
        var (instance, first, _) = await TwoCompaniesAsync("r2");

        var (outcome, _) = await Service.UpdateAsync(instance, TestIds.Player, first.Id, Man("hero-1", "hero-4"));

        Assert.Equal(PartyError.NotHere, outcome.Error);
    }

    [Fact]
    public async Task AHeroAtTheHall_JoinsOnlyACompanyInTheCapitalRegion()
    {
        var (instance, _, second) = await TwoCompaniesAsync("r2");

        var (far, _) = await Service.UpdateAsync(instance, TestIds.Player, second.Id, Man("hero-4", "hero-5", "hero-6"));
        Assert.Equal(PartyError.NotHere, far.Error);

        // Those already with it stay, wherever it is.
        var (keep, _) = await Service.UpdateAsync(instance, TestIds.Player, second.Id, Man("hero-5", "hero-4"));
        Assert.True(keep.Succeeded, keep.Message);
    }

    [Fact]
    public async Task AHeroInACompanyThatIsAway_CannotBeTaken()
    {
        var (instance, first, second) = await TwoCompaniesAsync();
        second.State = CompanyState.Travelling;
        await _db.SaveChangesAsync();

        var (outcome, _) = await Service.UpdateAsync(instance, TestIds.Player, first.Id, Man("hero-1", "hero-4"));

        Assert.Equal(PartyError.InAnotherCompany, outcome.Error);
    }

    [Fact]
    public async Task TakingACompanysLastHero_IsRefused()
    {
        var (instance, first, _) = await TwoCompaniesAsync();

        var (outcome, _) = await Service.UpdateAsync(instance, TestIds.Player, first.Id, Man("hero-1", "hero-4", "hero-5"));

        Assert.Equal(PartyError.InAnotherCompany, outcome.Error);
    }

    [Fact]
    public async Task OnlyThePlayersOwnCharactersCanJoin()
    {
        var (instance, _) = await SeedAsync();
        var (_, list) = await Service.ListAsync(instance, TestIds.Player);

        var (outcome, _) = await Service.UpdateAsync(instance, TestIds.Player, list!.Parties[0].Id, Man("someone-else"));

        Assert.Equal(PartyError.NotYourCharacter, outcome.Error);
    }

    [Fact]
    public async Task ACompanyIsAtMostFour()
    {
        var (instance, _) = await SeedAsync();
        var (_, list) = await Service.ListAsync(instance, TestIds.Player);

        var (outcome, _) = await Service.UpdateAsync(instance, TestIds.Player, list!.Parties[0].Id,
            Man("hero-1", "hero-2", "hero-3", "hero-4", "hero-5"));

        Assert.Equal(PartyError.TooManyMembers, outcome.Error);
    }

    [Fact]
    public async Task AGarrisonedCharacterCannotJoinACompany()
    {
        var (instance, keep) = await SeedAsync();
        var (_, _, world) = await Garrison.SetAsync(instance, TestIds.Player,
            new GarrisonRequest(keep, new List<string> { "hero-4" }, Contract));
        await PersistAsync(instance, world);

        var (outcome, _) = await Service.CreateAsync(instance, TestIds.Player, Form("hero-4"));

        Assert.Equal(PartyError.CharacterCommitted, outcome.Error);
    }

    [Fact]
    public async Task StationingAGarrisonTakesItsMembersOutOfTheirCompany()
    {
        // A company can be what's assigned to a garrison's defence; the garrison wins, and the company
        // is left with whoever was not stationed.
        var (instance, keep) = await SeedAsync();
        await Service.ListAsync(instance, TestIds.Player);

        await Garrison.SetAsync(instance, TestIds.Player,
            new GarrisonRequest(keep, new List<string> { "hero-1", "hero-2" }, Contract));

        var party = await _db.PlayerParties.SingleAsync();
        Assert.Equal(new[] { "hero-3" }, MarchingArmy.ReadIds(party.CharacterIdsJson));
    }

    [Fact]
    public async Task ACompanyCanBeRenamedAndRecoloured()
    {
        var (instance, _) = await SeedAsync();
        var (_, list) = await Service.ListAsync(instance, TestIds.Player);

        var (outcome, response) = await Service.UpdateAsync(instance, TestIds.Player, list!.Parties[0].Id,
            new PartyUpdateRequest("  The Iron Oath ", "#AA3322", null, Contract));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal("The Iron Oath", response!.Parties[0].Name);
        Assert.Equal("#aa3322", response.Parties[0].Banner);
        Assert.Equal(3, response.Parties[0].CharacterIds.Count);
    }

    [Fact]
    public async Task ABannerMustBeAColour()
    {
        var (instance, _) = await SeedAsync();
        var (_, list) = await Service.ListAsync(instance, TestIds.Player);

        var (outcome, _) = await Service.UpdateAsync(instance, TestIds.Player, list!.Parties[0].Id,
            new PartyUpdateRequest(null, "red; drop table", null, Contract));

        Assert.Equal(PartyError.BadBanner, outcome.Error);
    }

    // -----------------------------------------------------------------
    // Disbanding
    // -----------------------------------------------------------------

    [Fact]
    public async Task APlayerAlwaysKeepsOneCompany()
    {
        var (instance, _) = await SeedAsync();
        var (_, list) = await Service.ListAsync(instance, TestIds.Player);

        var (outcome, _) = await Service.DisbandAsync(instance, TestIds.Player, list!.Parties[0].Id);

        Assert.Equal(PartyError.LastCompany, outcome.Error);
    }

    [Fact]
    public async Task ACompanyAwayFromHomeCannotBeDisbanded()
    {
        var (instance, _) = await SeedAsync();
        var (_, formed) = await Service.CreateAsync(instance, TestIds.Player, Form("hero-4"));
        var second = await _db.PlayerParties.SingleAsync(p => p.Id == formed!.Parties[1].Id);
        second.State = CompanyState.Travelling;
        await _db.SaveChangesAsync();

        var (outcome, _) = await Service.DisbandAsync(instance, TestIds.Player, second.Id);

        Assert.Equal(PartyError.Busy, outcome.Error);
    }

    [Fact]
    public async Task DisbandingFreesItsMembers()
    {
        var (instance, _) = await SeedAsync();
        var (_, formed) = await Service.CreateAsync(instance, TestIds.Player, Form("hero-4"));

        var (outcome, response) = await Service.DisbandAsync(instance, TestIds.Player, formed!.Parties[1].Id);
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Single(response!.Parties);

        var (again, _) = await Service.CreateAsync(instance, TestIds.Player, Form("hero-4"));
        Assert.True(again.Succeeded, again.Message);
    }

    // -----------------------------------------------------------------
    // Travel (1.33.0)
    // -----------------------------------------------------------------

    [Fact]
    public async Task SendingACompanyOutIsAFirstStep()
    {
        var (instance, _) = await SeedWithDungeonAsync();
        var first = await FirstAsync(instance);
        var parties = new PartyService(_db, Tavern, _content, Wallet, Gold, new FakeSessionLog(),
            NullLogger<PartyService>.Instance, Items, new FirstStepsService(_db, _content, new ItemLedgerService(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance), new FakeSessionLog())) { Dice = _dice };

        var (outcome, _) = await parties.TravelAsync(instance, TestIds.Player, first.Id, Travel(DungeonId));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Contains(FirstStepsRules.March, (await new FirstStepsService(_db, _content, new ItemLedgerService(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance), new FakeSessionLog()).ReadAsync(instance, TestIds.Player))!.DoneSteps);
    }

    [Fact]
    public async Task StationingAGarrisonIsAFirstStep_EmptyingOneIsNot()
    {
        var (instance, keep) = await SeedAsync();
        var garrison = new WorldGarrisonService(_db, _content, Gold, new FakeSessionLog(), NullLogger<WorldGarrisonService>.Instance,
            new WarLogService(_db, new FakeHubContext(), NullLogger<WarLogService>.Instance, new FakeClock()), new FirstStepsService(_db, _content, new ItemLedgerService(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance), new FakeSessionLog()));

        await garrison.SetAsync(instance, TestIds.Player, new GarrisonRequest(keep, new List<string>(), Contract));
        Assert.Null(await new FirstStepsService(_db, _content, new ItemLedgerService(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance), new FakeSessionLog()).ReadAsync(instance, TestIds.Player));

        await garrison.SetAsync(instance, TestIds.Player, new GarrisonRequest(keep, new List<string> { "hero-1" }, Contract));
        Assert.Contains(FirstStepsRules.Garrison, (await new FirstStepsService(_db, _content, new ItemLedgerService(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance), new FakeSessionLog()).ReadAsync(instance, TestIds.Player))!.DoneSteps);
    }

    [Fact]
    public async Task ACompanyIsSentDownTheRoad_AtTheMarchsPace()
    {
        var (instance, keep) = await SeedWithDungeonAsync();
        var first = await FirstAsync(instance);

        var (outcome, response) = await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(DungeonId));

        Assert.True(outcome.Succeeded, outcome.Message);
        var dto = response!.Parties[0];
        Assert.Equal(CompanyState.Travelling, dto.State);
        Assert.Null(dto.SiteId);
        Assert.NotNull(dto.Journey);
        Assert.Equal(keep, dto.Journey!.FromSiteId);
        Assert.Equal(DungeonId, dto.Journey.ToSiteId);

        var took = dto.Journey.ArrivesAt - dto.Journey.DepartedAt;
        Assert.InRange(took.TotalSeconds, TravelRules.MinimumJourney.TotalSeconds / TravelRules.PaceFactor - 1,
            TravelRules.MaximumJourney.TotalSeconds / TravelRules.PaceFactor + 1);

        // The route runs from the keep's cell to the dungeon's, and its clock reads the same total.
        var region = TestWorld.ReadRegion(await _db.ReadWorldAsync(instance), "r1");
        var layout = RegionGenerator.Generate(region);
        var from = layout.FindSite(keep)!.Cell;
        var to = layout.FindSite(DungeonId)!.Cell;
        var leg = Assert.Single(dto.Journey.Legs);
        Assert.Equal("r1", leg.RegionId);
        Assert.Equal(new[] { from.X, from.Y }, leg.Cells[0]);
        Assert.Equal(new[] { to.X, to.Y }, leg.Cells[^1]);
        Assert.Equal(leg.Cells.Count, leg.Seconds.Count);
        Assert.InRange(leg.Seconds[^1], took.TotalSeconds - 1, took.TotalSeconds + 1);
    }

    [Fact]
    public async Task ACompanyArrivesWhenItsTimeIsUp_NoticedByTheNextRead()
    {
        var (instance, _) = await SeedWithDungeonAsync();
        var first = await FirstAsync(instance);
        await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(DungeonId));
        await BackdateJourneyAsync(first.Id);

        var (_, response) = await Service.ListAsync(instance, TestIds.Player);

        var dto = response!.Parties[0];
        Assert.Equal(CompanyState.Idle, dto.State);
        Assert.Equal(DungeonId, dto.SiteId);
        Assert.Null(dto.Journey);
    }

    private readonly FakeHubContext _letterHub = new();

    private PartyService Lettered =>
        new(_db, Tavern, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<PartyService>.Instance, Items,
            letters: new LetterService(_db, _letterHub, NullLogger<LetterService>.Instance, new FakeClock())) { Dice = _dice };

    [Fact]
    public async Task AnArrival_IsOneLetter_DatedWhenItArrived_NotWhenItWasNoticed()
    {
        var (instance, _) = await SeedWithDungeonAsync();
        var first = await FirstAsync(instance);
        await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(DungeonId));
        await BackdateJourneyAsync(first.Id);
        var arrived = (await _db.PlayerParties.AsNoTracking().SingleAsync(p => p.Id == first.Id)).ArrivesAt!.Value;

        await Lettered.ListAsync(instance, TestIds.Player);
        await Lettered.ListAsync(instance, TestIds.Player);

        var letter = Assert.Single(await _db.Letters.ToListAsync());
        Assert.Equal(nameof(LetterKind.CompanyArrived), letter.Kind);
        Assert.Equal(arrived, letter.OccurredAt);
        Assert.Equal(first.Id.ToString(), letter.SubjectId);
        Assert.Equal(first.Name, letter.Detail);
    }

    [Fact]
    public async Task AnAmbush_IsAFlaggedLetter_UntilTheCompanyMovesOn()
    {
        var (instance, regions) = await SeedRowAsync(0, 1, 2);
        var first = await FirstAsync(instance);
        _dice = new FixedDice(0.0);
        var (_, sent) = await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(TestWorld.DungeonIn(regions[2])));
        var party = await _db.PlayerParties.SingleAsync(p => p.Id == first.Id);
        var total = party.ArrivesAt!.Value - party.DepartedAt!.Value;
        party.AmbushAt = 0.5;
        party.DepartedAt = DateTime.UtcNow - total * 0.6;
        party.ArrivesAt = party.DepartedAt + total;
        await _db.SaveChangesAsync();

        await Lettered.ListAsync(instance, TestIds.Player);
        var letters = new LetterService(_db, _letterHub, NullLogger<LetterService>.Instance, new FakeClock());
        var halted = Assert.Single((await letters.PageAsync(instance, TestIds.Player)).Letters);
        Assert.Equal(nameof(LetterKind.CompanyAmbushed), halted.Kind);
        Assert.True(halted.Flagged);

        var (fled, _) = await Lettered.FleeAmbushAsync(instance, TestIds.Player, first.Id, Order);
        Assert.True(fled.Succeeded, fled.Message);
        Assert.False((await letters.PageAsync(instance, TestIds.Player)).Letters.Single(l => l.Kind == nameof(LetterKind.CompanyAmbushed)).Flagged);
    }

    [Fact]
    public async Task ACompanyOnTheRoadCannotBeSentAgainOrRemanned()
    {
        var (instance, _) = await SeedWithDungeonAsync();
        var first = await FirstAsync(instance);
        await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(DungeonId));

        var (again, _) = await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(DungeonId));
        var (reman, _) = await Service.UpdateAsync(instance, TestIds.Player, first.Id, Man("hero-1"));
        var (rename, _) = await Service.UpdateAsync(instance, TestIds.Player, first.Id,
            new PartyUpdateRequest("On The Road", null, null, Contract));

        Assert.Equal(PartyError.Busy, again.Error);
        Assert.Equal(PartyError.Busy, reman.Error);
        Assert.True(rename.Succeeded, rename.Message);
    }

    /// <summary>A realm of regions in a row, west to east from the player's capital at (0, 0).</summary>
    private Task<(Guid Instance, List<WorldRegionData> Regions)> SeedRowAsync(params int[] qs) => SeedRowAsync(false, qs);

    /// <summary>As above; <paramref name="wild"/> overruns every region but the capital (wild land, Reclaiming phase 2).</summary>
    private async Task<(Guid Instance, List<WorldRegionData> Regions)> SeedRowAsync(bool wild, params int[] qs)
    {
        var instance = await _db.AddInstanceAsync();
        var regions = new List<WorldRegionData>();
        foreach (int q in qs)
        {
            var region = q == 0 ? TestWorld.OwnedBy(TestIds.Player, "r" + q) : TestWorld.Region("r" + q, q: q, r: 0);
            if (q == 0) region.IsCapital = true;
            else if (wild) region.Horde = HordeRules.NewWildHorde(region.Tier);
            regions.Add(region);
        }
        await _db.AddWorldAsync(instance.Id, TestWorld.Blob(regions.ToArray()));
        var save = TestSave.Roster(TestSave.Character("hero-1"));
        save.ActiveCharacterIds = new List<string> { "hero-1" };
        await _db.AddPlayerSaveAsync(instance.Id, TestIds.Player, TestSave.ToJson(save));
        return (instance.Id, regions);
    }

    [Fact]
    public async Task ACompanyMarchesAcrossTheMap_RegionByRegion()
    {
        var (instance, regions) = await SeedRowAsync(0, 1, 2);
        var first = await FirstAsync(instance);
        var target = TestWorld.DungeonIn(regions[2]);

        var (outcome, response) = await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(target));

        Assert.True(outcome.Succeeded, outcome.Message);
        var dto = response!.Parties[0];
        Assert.Equal("r0", dto.RegionId);   // it sets out from home
        var legs = dto.Journey!.Legs;
        Assert.Equal(new[] { "r0", "r1", "r2" }, legs.Select(l => l.RegionId));

        // Out by the east road, in by the west one, a crossing between; the whole of it within the longest march.
        for (int i = 1; i < legs.Count; i++)
            Assert.InRange(legs[i].Seconds[0] - legs[i - 1].Seconds[^1], 1, TravelRules.CrossingSeconds / TravelRules.PaceFactor + 0.02);
        Assert.Equal(RegionGenerator.Width - 1, legs[0].Cells[^1][0]);
        Assert.Equal(0, legs[1].Cells[0][0]);
        Assert.Equal(RegionGenerator.Width - 1, legs[1].Cells[^1][0]);
        Assert.Equal(0, legs[2].Cells[0][0]);
        foreach (var leg in legs) Assert.True(leg.Seconds[^1] > leg.Seconds[0]);
        Assert.InRange(legs[^1].Seconds[^1], 1, TravelRules.LongestMarch.TotalSeconds + 0.01);

        // Half-way, it is in the middle region; at the end, at the dungeon three regions east.
        var party = await _db.PlayerParties.SingleAsync(p => p.Id == first.Id);
        double middle = (legs[1].Seconds[0] + legs[1].Seconds[^1]) / 2;
        party.DepartedAt = DateTime.UtcNow - TimeSpan.FromSeconds(middle);
        party.ArrivesAt = party.DepartedAt + (dto.Journey.ArrivesAt - dto.Journey.DepartedAt);
        await _db.SaveChangesAsync();
        var (_, midway) = await Service.ListAsync(instance, TestIds.Player);
        Assert.Equal("r1", midway!.Parties[0].RegionId);

        await BackdateJourneyAsync(first.Id);
        var (_, after) = await Service.ListAsync(instance, TestIds.Player);
        Assert.Equal(CompanyState.Idle, after!.Parties[0].State);
        Assert.Equal("r2", after.Parties[0].RegionId);
        Assert.Equal(target, after.Parties[0].SiteId);
    }

    // -----------------------------------------------------------------
    // What a march is for (company command, part B)
    // -----------------------------------------------------------------

    private async Task<Rift> RiftInAsync(Guid instance, string regionId)
    {
        var now = DateTime.UtcNow;
        var rift = new Rift
        {
            GameInstanceId = instance, SeasonNumber = 1, Kind = RiftKind.Great, EventNumber = 1, RegionId = regionId, Stage = RiftStage.Open,
            OmenAt = now.AddMinutes(-30), OpensAt = now.AddMinutes(-10), ClosesAt = now.AddHours(1), BreachMax = 9, Breach = 9,
        };
        _db.Rifts.Add(rift);
        await _db.SaveChangesAsync();
        return rift;
    }

    private static PartyTravelRequest For(string siteId, string purpose) => new(siteId, Contract, purpose);

    [Fact]
    public async Task WhatAMarchIsFor_IsKeptOnArrival_UntilTheCompanyIsSentElsewhere()
    {
        var (instance, regions) = await SeedRowAsync(0, 1);
        var first = await FirstAsync(instance);
        var rift = await RiftInAsync(instance, "r1");
        string site = RiftRules.SiteId(rift.Id.ToString(), 0);

        var (sent, marching) = await Service.TravelAsync(instance, TestIds.Player, first.Id, For(TestWorld.DungeonIn(regions[1]), site));
        Assert.True(sent.Succeeded, sent.Message);
        Assert.Equal(site, marching!.Parties[0].PurposeSiteId);
        var at = marching.Parties[0].PurposeAt;
        Assert.NotNull(at);

        await BackdateJourneyAsync(first.Id);
        var (_, landed) = await Service.ListAsync(instance, TestIds.Player);
        Assert.Equal(CompanyState.Idle, landed!.Parties[0].State);
        Assert.Equal(site, landed.Parties[0].PurposeSiteId);
        Assert.Equal(at, landed.Parties[0].PurposeAt);

        var (_, on) = await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(TestWorld.KeepIn(regions[1])));
        Assert.Null(on!.Parties[0].PurposeSiteId);
        Assert.Null(on.Parties[0].PurposeAt);
    }

    [Fact]
    public async Task AMarch_IsForSomethingAtItsEnd_OrItIsRefusedAndNobodyMoves()
    {
        var (instance, regions) = await SeedRowAsync(0, 1, 2);
        var first = await FirstAsync(instance);
        var elsewhere = await RiftInAsync(instance, "r2");
        var there = await RiftInAsync(instance, "r1");
        var theirs = new TreasureMap { GameInstanceId = instance, SeasonNumber = 1, UserId = TestIds.Rival, RegionId = "r1" };
        var mine = new TreasureMap { GameInstanceId = instance, SeasonNumber = 1, UserId = TestIds.Player, RegionId = "r1" };
        _db.TreasureMaps.AddRange(theirs, mine);
        // A warlord of the Marches is camped where the march ends, for this player alone.
        _db.FirstStepsProgress.Add(new FirstStepsProgress { GameInstanceId = instance, UserId = TestIds.Player, MarchesRegionId = "r1" });
        _db.FirstStepsProgress.Add(new FirstStepsProgress { GameInstanceId = instance, UserId = TestIds.Rival, MarchesRegionId = "r2" });
        await _db.SaveChangesAsync();
        string to = TestWorld.DungeonIn(regions[1]);

        foreach (string wrong in new[]
                 {
                     RiftRules.SiteId(elsewhere.Id.ToString(), 0), RiftRules.SiteId(Guid.NewGuid().ToString(), 0), "rift:nonsense:0",
                     // Real, but not as the game writes them.
                     $"rift:{there.Id.ToString().ToUpperInvariant()}:0", $"rift:{there.Id}: +0", $"rift:{there.Id}:0\0", $"rift:{there.Id}:99",
                     TreasureMapRules.SiteId(mine.Id).Replace(mine.Id.ToString("N"), mine.Id.ToString("N").ToUpperInvariant()),
                     TreasureMapRules.SiteId(theirs.Id), "bounty:-1", "bounty:+5", "bounty:x", HordeRules.SiteId(to),
                     TestWorld.DungeonIn(regions[2]), MarchesRules.SiteId("r2"), "anything", new string('x', 500),
                 })
        {
            var (refused, _) = await Service.TravelAsync(instance, TestIds.Player, first.Id, For(to, wrong));
            Assert.Equal(PartyError.BadPurpose, refused.Error);
        }
        Assert.Equal(CompanyState.Idle, (await _db.PlayerParties.AsNoTracking().SingleAsync(p => p.Id == first.Id)).State);

        foreach (string right in new[] { to, TreasureMapRules.SiteId(mine.Id), BountyRules.SiteId(5), MarchesRules.SiteId("r1") })
        {
            var (sent, response) = await Service.TravelAsync(instance, TestIds.Player, first.Id, For(to, right));
            Assert.True(sent.Succeeded, sent.Message);
            Assert.Equal(right, response!.Parties[0].PurposeSiteId);

            // HALT forgets it, and the next order sets its own.
            var row = await _db.PlayerParties.SingleAsync(p => p.Id == first.Id);
            row.AmbushAt = null;
            await _db.SaveChangesAsync();
            var (halted, after) = await Service.HaltAsync(instance, TestIds.Player, first.Id, Order);
            Assert.True(halted.Succeeded, halted.Message);
            Assert.Null(after!.Parties[0].PurposeSiteId);
        }
    }

    [Fact]
    public async Task FleeingAnAmbush_ForgetsWhatTheMarchWasFor()
    {
        var (instance, regions) = await SeedRowAsync(0, 1);
        var first = await FirstAsync(instance);
        string to = TestWorld.DungeonIn(regions[1]);
        await Service.TravelAsync(instance, TestIds.Player, first.Id, For(to, to));
        var party = await _db.PlayerParties.SingleAsync(p => p.Id == first.Id);
        var total = party.ArrivesAt!.Value - party.DepartedAt!.Value;
        party.AmbushAt = 0.5;
        party.DepartedAt = DateTime.UtcNow - total * 0.6;
        party.ArrivesAt = party.DepartedAt + total;
        await _db.SaveChangesAsync();

        var (_, halted) = await Service.ListAsync(instance, TestIds.Player);
        Assert.Equal(CompanyState.Ambushed, halted!.Parties[0].State);
        Assert.Equal(to, halted.Parties[0].PurposeSiteId);

        var (_, fled) = await Service.FleeAmbushAsync(instance, TestIds.Player, first.Id, Order);
        Assert.Null(fled!.Parties[0].PurposeSiteId);
    }

    // ---- JOIN WHICH COMPANY? (company command, part C) ----

    private async Task HireAsync(Guid instance, params string[] ids)
    {
        foreach (var id in ids)
            _db.HiredCharacters.Add(new HiredCharacter { GameInstanceId = instance, UserId = TestIds.Player, CharacterId = id, Name = "Tamsin " + id });
        await _db.SaveChangesAsync();
    }

    private Task<(PartyOutcome Outcome, PartiesResponse? Response)> JoinAsync(Guid instance, Guid party, string hero) =>
        Service.JoinAsync(instance, TestIds.Player, party, new PartyJoinRequest(hero, Contract));

    /// <summary>The first company resting in r1, and someone just hired (not in the save yet).</summary>
    private async Task<(Guid Instance, List<WorldRegionData> Regions, PartyDto First)> AwayAsync()
    {
        var (instance, regions) = await SeedRowAsync(0, 1, 2);
        var first = await FirstAsync(instance);
        await HireAsync(instance, "tam", "bo");
        _dice = new FixedDice(0.999);
        var (sent, _) = await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(TestWorld.DungeonIn(regions[1])));
        Assert.True(sent.Succeeded, sent.Message);
        await BackdateJourneyAsync(first.Id);
        var (_, there) = await Service.ListAsync(instance, TestIds.Player);
        Assert.Equal("r1", there!.Parties[0].RegionId);
        return (instance, regions, first);
    }

    [Fact]
    public async Task AFreshHire_JoinsACompanyAtHomeAtOnce()
    {
        var (instance, _) = await SeedRowAsync(0, 1);
        var first = await FirstAsync(instance);
        await HireAsync(instance, "tam");
        var before = (await _db.PlayerParties.AsNoTracking().SingleAsync()).UpdatedAt;

        for (int press = 0; press < 2; press++)
        {
            var (joined, response) = await JoinAsync(instance, first.Id, "tam");
            Assert.True(joined.Succeeded, joined.Message);
            Assert.Equal(new[] { "hero-1", "tam" }, response!.Parties[0].CharacterIds);
            Assert.Empty(response.Parties[0].PledgedIds!);
        }
        Assert.Equal(before, (await _db.PlayerParties.AsNoTracking().SingleAsync()).UpdatedAt);
    }

    [Fact]
    public async Task ACompanyAway_IsCalledHome_AndTheHeroJoinsWhenItLands()
    {
        var (instance, _, first) = await AwayAsync();

        var (joined, response) = await JoinAsync(instance, first.Id, "tam");
        Assert.True(joined.Succeeded, joined.Message);
        var company = response!.Parties[0];
        Assert.Equal(CompanyState.Travelling, company.State);
        Assert.Equal("r0", SiteSpec.RegionIdOf(company.Journey!.ToSiteId!));
        Assert.Equal(new[] { "tam" }, company.PledgedIds);
        Assert.Equal(new[] { "hero-1" }, company.CharacterIds);

        // On its way already: another only waits for it.
        var (second, both) = await JoinAsync(instance, first.Id, "bo");
        Assert.True(second.Succeeded, second.Message);
        Assert.Equal(new[] { "tam", "bo" }, both!.Parties[0].PledgedIds);
        var (dropped, one) = await Service.UnpledgeAsync(instance, TestIds.Player, first.Id, "bo");
        Assert.True(dropped.Succeeded);
        Assert.Equal(new[] { "tam" }, one!.Parties[0].PledgedIds);

        await BackdateJourneyAsync(first.Id);
        var (_, home) = await Service.ListAsync(instance, TestIds.Player);
        Assert.Equal(new[] { "hero-1", "tam" }, home!.Parties[0].CharacterIds);
        Assert.Empty(home.Parties[0].PledgedIds!);
    }

    [Fact]
    public async Task TakenBackAsItLands_TheyStayAtTheHall()
    {
        var (instance, _, first) = await AwayAsync();
        await JoinAsync(instance, first.Id, "tam");
        await BackdateJourneyAsync(first.Id);

        var (dropped, home) = await Service.UnpledgeAsync(instance, TestIds.Player, first.Id, "tam");
        Assert.True(dropped.Succeeded, dropped.Message);
        Assert.Equal(CompanyState.Idle, home!.Parties[0].State);
        Assert.Equal(new[] { "hero-1" }, home.Parties[0].CharacterIds);
    }

    [Fact]
    public async Task APlaceGivenAwayByHand_IsGoneForTheLastToAsk()
    {
        var (instance, _, first) = await AwayAsync();
        await JoinAsync(instance, first.Id, "tam");
        await JoinAsync(instance, first.Id, "bo");
        await Service.HaltAsync(instance, TestIds.Player, first.Id, Order);
        // Halted beside another company, two of whose heroes are then taken into it by hand.
        await HireAsync(instance, "x", "y", "z");
        var halted = await _db.PlayerParties.AsNoTracking().SingleAsync(p => p.Id == first.Id);
        _db.PlayerParties.Add(new PlayerParty
        {
            GameInstanceId = instance, UserId = TestIds.Player, Name = "Beside", Banner = "#aa3322", SortOrder = 1,
            CharacterIdsJson = "[\"x\",\"y\",\"z\"]", RegionId = halted.RegionId, SiteId = halted.SiteId,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var (placed, after) = await Service.UpdateAsync(instance, TestIds.Player, first.Id,
            new PartyUpdateRequest(null, null, new List<string> { "hero-1", "x", "y" }, Contract));
        Assert.True(placed.Succeeded, placed.Message);
        Assert.Equal(new[] { "tam" }, after!.Parties.Single(p => p.Id == first.Id).PledgedIds);
    }

    [Fact]
    public async Task HaltedOnTheWay_ItIsStillWaitedFor()
    {
        var (instance, _, first) = await AwayAsync();
        await JoinAsync(instance, first.Id, "tam");
        var (halted, after) = await Service.HaltAsync(instance, TestIds.Player, first.Id, Order);
        Assert.True(halted.Succeeded, halted.Message);
        Assert.Equal("r1", after!.Parties[0].RegionId);
        Assert.Equal(new[] { "tam" }, after.Parties[0].PledgedIds);
    }

    [Fact]
    public async Task APledge_GoesToTheLastCompanyAsked_AndIsDroppedWhenTheHeroIsPlacedOrStationed()
    {
        var (instance, regions, first) = await AwayAsync();
        await JoinAsync(instance, first.Id, "tam");
        await JoinAsync(instance, first.Id, "bo");

        // Formed into a company of their own by hand: the first waits for them no more.
        var (formed, two) = await Service.CreateAsync(instance, TestIds.Player, Form("tam"));
        Assert.True(formed.Succeeded, formed.Message);
        Assert.Equal(new[] { "bo" }, two!.Parties[0].PledgedIds);

        // Asked of the one at home, they join it and leave the other's list.
        var (moved, last) = await JoinAsync(instance, two.Parties[1].Id, "bo");
        Assert.True(moved.Succeeded, moved.Message);
        Assert.Empty(last!.Parties[0].PledgedIds!);
        Assert.Equal(new[] { "tam", "bo" }, last.Parties[1].CharacterIds);

        await HireAsync(instance, "wren");
        Assert.True((await JoinAsync(instance, first.Id, "wren")).Outcome.Succeeded);
        await PartyService.ReleaseAsync(_db, instance, TestIds.Player, new[] { "wren" });
        Assert.Equal("[]", (await _db.PlayerParties.AsNoTracking().SingleAsync(p => p.Id == first.Id)).PledgedIdsJson);
    }

    [Fact]
    public async Task AHeroCommittedSince_DoesNotJoinAsItLands()
    {
        var (instance, regions, first) = await AwayAsync();
        await JoinAsync(instance, first.Id, "tam");
        _db.HiredCharacters.Remove(await _db.HiredCharacters.SingleAsync(h => h.CharacterId == "tam"));   // dismissed
        await _db.SaveChangesAsync();
        await BackdateJourneyAsync(first.Id);

        var (_, home) = await Service.ListAsync(instance, TestIds.Player);
        Assert.Equal(new[] { "hero-1" }, home!.Parties[0].CharacterIds);
        Assert.Empty(home.Parties[0].PledgedIds!);
    }

    [Fact]
    public async Task ACompanyThatCannotCome_IsRefused_AndNobodyWaits()
    {
        var (instance, regions, first) = await AwayAsync();
        async Task RefusedAsync(PartyError error, Action<PlayerParty> set, string hero = "tam")
        {
            var row = await _db.PlayerParties.SingleAsync(p => p.Id == first.Id);
            var was = _db.Entry(row).CurrentValues.Clone();
            set(row);
            await _db.SaveChangesAsync();
            var (refused, _) = await JoinAsync(instance, first.Id, hero);
            Assert.Equal(error, refused.Error);
            Assert.DoesNotContain("tam", (await _db.PlayerParties.AsNoTracking().SingleAsync(p => p.Id == first.Id)).PledgedIdsJson);
            _db.Entry(row).CurrentValues.SetValues(was);
            await _db.SaveChangesAsync();
        }

        await RefusedAsync(PartyError.Busy, p => p.AutoMode = true);
        await RefusedAsync(PartyError.Busy, p =>
        {
            (p.State, p.ToSiteId, p.CaravanQuestId, p.CaravanWagons) = (CompanyState.Travelling, TestWorld.KeepIn(regions[0]), Guid.NewGuid(), 3);
            (p.DepartedAt, p.ArrivesAt) = (DateTime.UtcNow, DateTime.UtcNow.AddHours(1));
        });
        await RefusedAsync(PartyError.Busy, p => p.State = CompanyState.Ambushed);
        await RefusedAsync(PartyError.Busy, p => { p.State = CompanyState.Abroad; p.WorldId = "earth"; p.RegionId = p.SiteId = null; });
        await RefusedAsync(PartyError.TooManyMembers, p => p.PledgedIdsJson = "[\"a\",\"b\",\"c\"]");
        await RefusedAsync(PartyError.Empty, p => p.CharacterIdsJson = "[]");
        await RefusedAsync(PartyError.NotYourCharacter, _ => { }, "a-stranger");

        // Marching somewhere else.
        await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(TestWorld.DungeonIn(regions[2])));
        Assert.Equal(PartyError.Busy, (await JoinAsync(instance, first.Id, "tam")).Outcome.Error);

        var (wrong, _) = await Service.JoinAsync(instance, TestIds.Player, first.Id, new PartyJoinRequest("tam", "0.0.1"));
        Assert.Equal(PartyError.ContractMismatch, wrong.Error);
        var (theirs, _) = await Service.JoinAsync(instance, TestIds.Rival, first.Id, new PartyJoinRequest("tam", Contract));
        Assert.Equal(PartyError.PartyNotFound, theirs.Error);
    }

    [Fact]
    public async Task TheHordeHoldingTheRoadsOut_NoMarchHome_SoNoPledge()
    {
        var (instance, regions, first) = await AwayAsync();
        var row = await _db.WorldViewGameData.SingleAsync();
        regions[1].Horde = HordeRules.NewHorde(regions[1].Tier);
        row.GameData = TestWorld.Blob(regions.ToArray()).ToJsonString();
        await _db.SaveChangesAsync();
        Assert.True(HordeRules.HoldsRoadsOut(regions[1]));

        var (refused, _) = await JoinAsync(instance, first.Id, "tam");
        Assert.Equal(PartyError.NoRoute, refused.Error);
        Assert.Equal("[]", (await _db.PlayerParties.AsNoTracking().SingleAsync()).PledgedIdsJson);
    }

    [Fact]
    public async Task GoingIn_ForgetsWhatTheMarchWasFor_AndARefusalDoesNot()
    {
        var (instance, _) = await SeedWithDungeonAsync();
        var first = await FirstAsync(instance);
        await Service.TravelAsync(instance, TestIds.Player, first.Id, For(DungeonId, DungeonId));
        await BackdateJourneyAsync(first.Id);

        var (refused, _) = await Pve.BeginAsync(instance, TestIds.Player, new PveBeginRequest(DungeonId, "0.0.1", PartyId: first.Id));
        Assert.False(refused.Succeeded);
        Assert.Equal(DungeonId, (await _db.PlayerParties.AsNoTracking().SingleAsync(p => p.Id == first.Id)).PurposeSiteId);

        var (begun, _) = await Pve.BeginAsync(instance, TestIds.Player, new PveBeginRequest(DungeonId, Contract, PartyId: first.Id));
        Assert.True(begun.Succeeded, begun.Message);
        Assert.Null((await _db.PlayerParties.AsNoTracking().SingleAsync(p => p.Id == first.Id)).PurposeSiteId);
    }

    [Fact]
    public async Task AHaltedCompany_StopsAtTheNearestSiteOfTheRegionItReached_AtRest()
    {
        var (instance, regions) = await SeedRowAsync(0, 1, 2);
        var first = await FirstAsync(instance);
        var target = TestWorld.DungeonIn(regions[2]);
        var (_, response) = await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(target));
        var journey = response!.Parties[0].Journey!;

        // Half-way across the middle region, with no ambush waiting on the road.
        var party = await _db.PlayerParties.SingleAsync(p => p.Id == first.Id);
        var middle = journey.Legs[1];
        int cell = middle.Cells.Count / 2;
        party.DepartedAt = DateTime.UtcNow - TimeSpan.FromSeconds(middle.Seconds[cell]);
        party.ArrivesAt = party.DepartedAt + (journey.ArrivesAt - journey.DepartedAt);
        party.AmbushAt = null;
        await _db.SaveChangesAsync();

        var (outcome, halted) = await Service.HaltAsync(instance, TestIds.Player, first.Id, new AmbushOrderRequest(Contract));

        Assert.True(outcome.Succeeded, outcome.Message);
        var dto = halted!.Parties[0];
        Assert.Equal(CompanyState.Idle, dto.State);
        Assert.Null(dto.Journey);
        Assert.Equal("r1", dto.RegionId);
        var expected = TravelRules.HaltSite(RegionGenerator.Generate(regions[1]),
            new GridCell(middle.Cells[cell][0], middle.Cells[cell][1]), target);
        Assert.Equal(expected!.SiteId, dto.SiteId);

        // From there it can be sent anywhere; a company at rest has nothing to halt.
        var (again, _) = await Service.HaltAsync(instance, TestIds.Player, first.Id, new AmbushOrderRequest(Contract));
        Assert.Equal(PartyError.NotMarching, again.Error);
        var (sent, _) = await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(target));
        Assert.True(sent.Succeeded, sent.Message);
    }

    [Fact]
    public void AHalt_NeverStopsAtTheSiteItWasBoundFor()
    {
        var layout = RegionGenerator.Generate(TestWorld.Region("r9", q: 3, r: 0));
        var bound = layout.Sites[0];
        var stop = TravelRules.HaltSite(layout, bound.Cell, bound.SiteId);
        Assert.NotNull(stop);
        Assert.NotEqual(bound.SiteId, stop!.SiteId);
    }

    /// <summary>
    /// Testers 2026-12-06: the Guided Path stood still for about three minutes while chapter 3's march walked two regions'
    /// roads. The march out to the named region now takes at most <see cref="GuidedPathRules.MarchSeconds"/> and is never
    /// ambushed; any other march keeps its pace.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheGuidedPathsMarchOut_IsQuickAndSafe_OnlyWhileItIsTheStep(bool onTheStep)
    {
        var (instance, regions) = await SeedRowAsync(wild: true, 0, 1);

        var steps = new FirstStepsService(_db, _content, Items, new FakeSessionLog(), Wallet, Gold);
        if (onTheStep)
            foreach (var step in GuidedPathRules.StepsOf(2)) await steps.RecordAsync(instance, TestIds.Player, step);
        var path = await steps.PathAsync(instance, TestIds.Player);
        Assert.Equal("r1", path.TargetRegionId);
        Assert.Equal(onTheStep, path.Current == GuidedPathRules.MarchOut);

        _dice = new FixedDice(0.0); // an ambush, were one rolled
        var parties = new PartyService(_db, Tavern, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<PartyService>.Instance,
            Items, steps) { Dice = _dice };
        var first = await FirstAsync(instance);
        var (outcome, response) = await parties.TravelAsync(instance, TestIds.Player, first.Id, Travel(TestWorld.DungeonIn(regions[1])));

        Assert.True(outcome.Succeeded, outcome.Message);
        var journey = response!.Parties[0].Journey!;
        double seconds = (journey.ArrivesAt - journey.DepartedAt).TotalSeconds;
        var party = await _db.PlayerParties.SingleAsync(p => p.Id == first.Id);
        if (onTheStep)
        {
            Assert.InRange(seconds, 1, GuidedPathRules.MarchSeconds.TotalSeconds + 0.01);
            Assert.Equal(seconds, journey.Legs[^1].Seconds[^1], 3);
            Assert.Equal(new[] { "r0", "r1" }, journey.Legs.Select(l => l.RegionId));
            Assert.Null(party.AmbushAt);
        }
        else
        {
            Assert.True(seconds > GuidedPathRules.MarchSeconds.TotalSeconds, $"{seconds}s");
        }
    }

    // -----------------------------------------------------------------
    // Other players' companies (phase 5)
    // -----------------------------------------------------------------

    /// <summary>
    /// Five regions in a row: the player's capital at the west end (r0), a rival's at the east (r4),
    /// open land between. Each has one character; the rival's wears <c>sheet/foe</c>.
    /// </summary>
    private async Task<(Guid Instance, List<WorldRegionData> Regions)> SeedRivalsAsync()
    {
        var (instance, regions) = await SeedRowAsync(0, 1, 2, 3);
        var rivalSeat = TestWorld.Region("r4", q: 4, r: 0, ownership: LocationOwnership.Player, ownerUserId: TestIds.Rival);
        rivalSeat.IsCapital = true;
        regions.Add(rivalSeat);
        var row = await _db.WorldViewGameData.SingleAsync(w => w.GameInstanceId == instance);
        row.GameData = TestWorld.Blob(regions.ToArray()).ToJsonString();
        await _db.SaveChangesAsync();

        var foe = TestSave.Character("foe-1");
        foe.SpriteLibraryAssetLocation = "sheet/foe";
        var save = TestSave.Roster(foe);
        save.ActiveCharacterIds = new List<string> { "foe-1" };
        await _db.AddPlayerSaveAsync(instance, TestIds.Rival, TestSave.ToJson(save));
        return (instance, regions);
    }

    /// <summary>Puts a company <paramref name="secondsIn"/> into its journey.</summary>
    private async Task WalkedAsync(Guid partyId, double secondsIn)
    {
        var party = await _db.PlayerParties.SingleAsync(p => p.Id == partyId);
        var took = party.ArrivesAt!.Value - party.DepartedAt!.Value;
        party.DepartedAt = DateTime.UtcNow - TimeSpan.FromSeconds(secondsIn);
        party.ArrivesAt = party.DepartedAt + took;
        await _db.SaveChangesAsync();
    }

    /// <summary>
    /// Every site of a generated world has an open way from its keep, and the march takes it without fording anything.
    /// Until shared 2.58.0 a few sites stood in pockets of water or rock; the generator now cuts a pass to them.
    /// </summary>
    [Fact]
    public void EverySite_IsMarchedTo_OverOpenGround()
    {
        foreach (var region in WorldMapGenerator.Generate(7919, new List<WorldMapGenerator.PlayerSeat>()))
        {
            var roads = RegionRoadNetwork.For(region, _ => true);
            var keep = roads.Layout.Sites.First(s => s.Type == LocationType.Castle);
            foreach (var site in roads.Layout.Sites.Where(s => s.Cell != keep.Cell))
            {
                var open = roads.Search(keep.Cell, c => c == site.Cell,
                    (x, y) => new GridCell(x, y) == site.Cell ? 1f : (float)TravelRules.SecondsFor(roads.Layout, roads, new GridCell(x, y)));
                Assert.True(open != null, $"{region.RegionId}: {site.SiteId} is walled off");
                var road = TravelRules.Plan(roads, keep.Cell, site.Cell);
                Assert.NotNull(road);
                // Never a short cut: with an open way, nothing is forded.
                Assert.All(road!.Cells.Skip(1).SkipLast(1), c => Assert.True(TravelRules.SecondsFor(roads.Layout, roads, c) > 0));
            }
        }
    }

    /// <summary>
    /// A site in a pocket of water or rock is marched to and from all the same (far-marches, 2026-12-12). The generator no
    /// longer makes one, so the pocket is laid by hand: a dungeon inside a ring of rock.
    /// </summary>
    [Fact]
    public void ASiteRingedByWaterOrRock_IsStillReached_AndLeft()
    {
        int width = RegionGenerator.Width, height = RegionGenerator.Height;
        var terrain = new TerrainClass[width * height];
        var keep = new GridCell(5, 9);
        var dungeon = new GridCell(25, 9);
        for (int y = dungeon.Y - 2; y <= dungeon.Y + 2; y++)
            for (int x = dungeon.X - 2; x <= dungeon.X + 2; x++)
                if (Math.Max(Math.Abs(x - dungeon.X), Math.Abs(y - dungeon.Y)) == 2)
                    terrain[(y * width) + x] = (y + x) % 2 == 0 ? TerrainClass.Mountain : TerrainClass.Water;
        var sites = new List<SiteSpec>
        {
            new() { SiteId = "r1:0", Type = LocationType.Castle, Cell = keep },
            new() { SiteId = "r1:1", Type = LocationType.Dungeon, Cell = dungeon }
        };
        var roads = RegionRoadNetwork.Build(new RegionLayout(width, height, terrain, sites), 7919);

        var open = roads.Search(keep, c => c == dungeon,
            (x, y) => new GridCell(x, y) == dungeon ? 1f : (float)TravelRules.SecondsFor(roads.Layout, roads, new GridCell(x, y)));
        Assert.Null(open);
        var road = TravelRules.Plan(roads, keep, dungeon);
        Assert.NotNull(road);
        Assert.NotNull(TravelRules.Plan(roads, dungeon, keep));
        Assert.InRange(road!.CumulativeSeconds[^1], 1, TravelRules.MaximumJourney.TotalSeconds + 0.01);
    }

    [Fact]
    public async Task ARivalsCompany_IsSeenOnlyInTheLandTheViewerCanSee()
    {
        var (instance, regions) = await SeedRivalsAsync();
        await FirstAsync(instance);
        var (_, theirs) = await Service.ListAsync(instance, TestIds.Rival);
        var foe = theirs!.Parties[0];

        // At home four regions away, it is out of sight.
        var (_, before) = await Service.OthersAsync(instance, TestIds.Player);
        Assert.Empty(before!.Companies);

        // Marching west to a dungeon on the player's border.
        var target = TestWorld.DungeonIn(regions[1]);
        var (sent, response) = await Service.TravelAsync(instance, TestIds.Rival, foe.Id, Travel(target));
        Assert.True(sent.Succeeded, sent.Message);
        var legs = response!.Parties[0].Journey!.Legs;
        Assert.Equal(new[] { "r4", "r3", "r2", "r1" }, legs.Select(l => l.RegionId));

        // Still in r2, it is not news yet.
        await WalkedAsync(foe.Id, (legs[2].Seconds[0] + legs[2].Seconds[^1]) / 2);
        var (_, far) = await Service.OthersAsync(instance, TestIds.Player);
        Assert.Empty(far!.Companies);

        // Over the border into r1, it is: its leader's look, and only the road in sight.
        await WalkedAsync(foe.Id, legs[3].Seconds[0] + 5);
        var (_, near) = await Service.OthersAsync(instance, TestIds.Player);
        var seen = Assert.Single(near!.Companies);
        Assert.Equal(TestIds.Rival, seen.OwnerUserId);
        Assert.Equal("r1", seen.RegionId);
        Assert.Equal(new[] { "sheet/foe" }, seen.Sheets);
        Assert.Equal(new[] { "r1" }, seen.Journey!.Legs.Select(l => l.RegionId));
        Assert.Null(seen.Journey.FromSiteId);          // its home keep is in the fog
        Assert.Equal(target, seen.Journey.ToSiteId);   // where it is bound is in plain view
    }

    [Fact]
    public async Task ACompanyOutInTheField_SeesWhoElseIsThere()
    {
        var (instance, regions) = await SeedRivalsAsync();
        var mine = await FirstAsync(instance);
        var (_, theirs) = await Service.ListAsync(instance, TestIds.Rival);
        var foe = theirs!.Parties[0];

        // Both march to r2: two regions from the player's land, two from the rival's.
        var dungeon = TestWorld.DungeonIn(regions[2]);
        Assert.True((await Service.TravelAsync(instance, TestIds.Player, mine.Id, Travel(dungeon))).Outcome.Succeeded);
        Assert.True((await Service.TravelAsync(instance, TestIds.Rival, foe.Id, Travel(dungeon))).Outcome.Succeeded);
        await BackdateJourneyAsync(mine.Id);
        await BackdateJourneyAsync(foe.Id);

        var (_, seenByMe) = await Service.OthersAsync(instance, TestIds.Player);
        var theirCompany = Assert.Single(seenByMe!.Companies);
        Assert.Equal(CompanyState.Idle, theirCompany.State);
        Assert.Equal(dungeon, theirCompany.SiteId);
        // Its strength, rounded (the world roster's band): never the exact sum.
        Assert.True(theirCompany.ApproxPower > 0);
        Assert.Equal(0, theirCompany.ApproxPower % 100);

        var (_, seenByThem) = await Service.OthersAsync(instance, TestIds.Rival);
        Assert.Equal(mine.Id, Assert.Single(seenByThem!.Companies).Id);
    }

    [Theory]
    [InlineData(0f, 0)]
    [InlineData(12f, 100)]
    [InlineData(1549f, 1500)]
    [InlineData(1551f, 1600)]
    public void ARivalsPower_IsSentToTheNearestHundred(float power, int sent)
    {
        Assert.Equal(sent, PartyService.ApproxPower(power));
    }

    [Fact]
    public async Task ARivalsAmbush_IsNotTheViewersBusiness()
    {
        var (instance, regions) = await SeedRivalsAsync();
        await FirstAsync(instance);
        var (_, theirs) = await Service.ListAsync(instance, TestIds.Rival);
        var foe = theirs!.Parties[0];

        _dice = new FixedDice(0.0);
        var (sent, response) = await Service.TravelAsync(instance, TestIds.Rival, foe.Id, Travel(TestWorld.DungeonIn(regions[1])));
        Assert.True(sent.Succeeded, sent.Message);
        await BackdateJourneyAsync(foe.Id);

        var (_, owner) = await Service.ListAsync(instance, TestIds.Rival);
        Assert.Equal(CompanyState.Ambushed, owner!.Parties[0].State);
        Assert.NotNull(owner.Parties[0].Ambush);

        // Seen, halted - and nothing about the warband, which the DTO has no room for.
        var (_, seen) = await Service.OthersAsync(instance, TestIds.Player);
        var halted = seen!.Companies.SingleOrDefault();
        if (halted != null) Assert.Equal(CompanyState.Ambushed, halted.State);
        Assert.DoesNotContain(typeof(RivalCompanyDto).GetProperties(), p => p.Name.Contains("Ambush"));
    }

    [Fact]
    public async Task AnAmbushOnTheWayThrough_IsFoughtInThatLand_AndFleeingCrossesBackHome()
    {
        var (instance, regions) = await SeedRowAsync(0, 1, 2);
        var first = await FirstAsync(instance);
        var keep = first.SiteId;
        _dice = new FixedDice(0.0);
        var (_, sent) = await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(TestWorld.DungeonIn(regions[2])));
        var legs = sent!.Parties[0].Journey!.Legs;

        // Strike in the middle of the middle region.
        var party = await _db.PlayerParties.SingleAsync(p => p.Id == first.Id);
        var total = party.ArrivesAt!.Value - party.DepartedAt!.Value;
        double middle = (legs[1].Seconds[0] + legs[1].Seconds[^1]) / 2;
        party.AmbushAt = middle / total.TotalSeconds;
        party.DepartedAt = DateTime.UtcNow - TimeSpan.FromSeconds(middle + 1);
        party.ArrivesAt = party.DepartedAt + total;
        await _db.SaveChangesAsync();

        var (_, list) = await Service.ListAsync(instance, TestIds.Player);
        var halted = list!.Parties[0];
        Assert.Equal(CompanyState.Ambushed, halted.State);
        Assert.Equal("r1", halted.RegionId);
        Assert.Equal("r1", SiteSpec.RegionIdOf(halted.Ambush!.SiteId));

        var (fled, response) = await Service.FleeAmbushAsync(instance, TestIds.Player, first.Id, Order);
        Assert.True(fled.Succeeded, fled.Message);
        var back = response!.Parties[0].Journey!.Legs;
        Assert.Equal(new[] { "r1", "r0" }, back.Select(l => l.RegionId));
        Assert.Equal(keep, response.Parties[0].Journey!.ToSiteId);

        await BackdateJourneyAsync(first.Id);
        var (_, home) = await Service.ListAsync(instance, TestIds.Player);
        Assert.Equal("r0", home!.Parties[0].RegionId);
        Assert.Equal(keep, home.Parties[0].SiteId);
    }

    [Fact]
    public async Task TheMarchHome_TakesAMinuteAtMost_AndTheMarchOutThreeAtMost()
    {
        var (instance, regions) = await SeedRowAsync(0, 1, 2, 3, 4, 5, 6, 7, 8);
        var first = await FirstAsync(instance);
        var keep = first.SiteId!;

        var (outcome, sent) = await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(TestWorld.DungeonIn(regions[^1])));
        Assert.True(outcome.Succeeded, outcome.Message);
        var journey = sent!.Parties[0].Journey!;
        Assert.Equal(TravelRules.LongestMarch.TotalSeconds, (journey.ArrivesAt - journey.DepartedAt).TotalSeconds, 1);

        await BackdateJourneyAsync(first.Id);
        await Service.ListAsync(instance, TestIds.Player);
        var (homeward, home) = await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(keep));
        Assert.True(homeward.Succeeded, homeward.Message);
        journey = home!.Parties[0].Journey!;
        Assert.Equal(TravelRules.LongestMarchHome.TotalSeconds, (journey.ArrivesAt - journey.DepartedAt).TotalSeconds, 1);
    }

    [Fact]
    public async Task FleeingALongMarchOutOfHome_IsHomeWithinAMinute()
    {
        var (instance, regions) = await SeedRowAsync(0, 1, 2, 3, 4, 5, 6, 7, 8);
        var first = await FirstAsync(instance);
        _dice = new FixedDice(0.0);
        await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(TestWorld.DungeonIn(regions[^1])));
        var party = await _db.PlayerParties.SingleAsync(p => p.Id == first.Id);
        var total = party.ArrivesAt!.Value - party.DepartedAt!.Value;
        party.AmbushAt = AmbushRules.LatestStrike;
        party.DepartedAt = DateTime.UtcNow - total * 0.8;
        party.ArrivesAt = party.DepartedAt + total;
        await _db.SaveChangesAsync();
        await Service.ListAsync(instance, TestIds.Player);

        var (fled, response) = await Service.FleeAmbushAsync(instance, TestIds.Player, first.Id, Order);

        Assert.True(fled.Succeeded, fled.Message);
        var back = response!.Parties[0].Journey!;
        Assert.Equal("r0", SiteSpec.RegionIdOf(back.ToSiteId));
        Assert.InRange((back.ArrivesAt - back.DepartedAt).TotalSeconds, 5, TravelRules.LongestMarchHome.TotalSeconds + 0.1);
    }

    [Fact]
    public void TheMarch_IsAQuarterOfTheRoad_UpToItsCaps_AndLeavesTheRoadAlone()
    {
        static RoutePlan Road(double seconds) => new(new List<RouteLeg>
        {
            new() { RegionId = "a", Cells = { new[] { 0, 0 }, new[] { 1, 0 } }, Seconds = { 0, seconds } },
        });
        double Out(double s) => TravelRules.Marched(Road(s), home: false).Duration.TotalSeconds;
        double Home(double s) => TravelRules.Marched(Road(s), home: true).Duration.TotalSeconds;

        Assert.Equal(60, Out(240), 2);
        Assert.Equal(180, Out(720), 2);
        Assert.Equal(180, Out(3000), 2);
        Assert.Equal(30, Home(120), 2);
        Assert.Equal(60, Home(3000), 2);
        Assert.Equal(Out(240) * 1.5, Out(360), 2);   // a storm or a caravan's pace shows until the cap

        var road = Road(600);
        TravelRules.Marched(road, home: false);
        Assert.Equal(600, road.Duration.TotalSeconds);   // what the ambush odds are read from
        Assert.Null(TravelRules.Marched(null!, home: false));

        var capital = TestWorld.OwnedBy(TestIds.Player, "r0");
        Assert.False(TravelRules.IsHome(capital, TestIds.Player));   // held land is not home
        capital.IsCapital = true;
        Assert.True(TravelRules.IsHome(capital, TestIds.Player));
        Assert.False(TravelRules.IsHome(capital, "someone-else"));
        Assert.False(TravelRules.IsHome(capital, null!));
    }

    /// <summary>The odds are read from the road: a roll only the road's own time allows still strikes the quicker march.</summary>
    [Fact]
    public async Task MarchingFaster_IsNoSafer()
    {
        var (instance, regions) = await SeedRowAsync(0, 1);
        var first = await FirstAsync(instance);
        var dungeon = TestWorld.DungeonIn(regions[1]);
        var byHex = regions.ToDictionary(r => r.Hex);
        var road = TravelRules.PlanRoute(h => byHex.GetValueOrDefault(h)!, regions[0],
            RegionGenerator.Generate(regions[0]).FindSite(first.SiteId!)!.Cell, regions[1], RegionGenerator.Generate(regions[1]).FindSite(dungeon)!.Cell);
        double Odds(RoutePlan plan) => AmbushRules.ChanceForRoute(plan.Legs.Select(l =>
        {
            var land = regions.Single(r => r.RegionId == l.RegionId);
            return (land.Tier, land.IsOwnedByPlayer(TestIds.Player), TimeSpan.FromSeconds(l.Seconds[^1] - l.Seconds[0]));
        }));
        double byRoad = Odds(road), byMarch = Odds(TravelRules.Marched(road, home: false));
        Assert.True(byRoad > byMarch, $"road {byRoad} march {byMarch}");

        _dice = new FixedDice((byRoad + byMarch) / 2);
        await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(dungeon));

        Assert.NotNull((await _db.PlayerParties.SingleAsync(p => p.Id == first.Id)).AmbushAt);
    }

    [Fact]
    public async Task AGapInTheMapCannotBeMarchedAcross()
    {
        var (instance, regions) = await SeedRowAsync(0, 2);
        var first = await FirstAsync(instance);

        var (outcome, _) = await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(TestWorld.DungeonIn(regions[1])));

        Assert.Equal(PartyError.NoRoute, outcome.Error);
    }

    [Fact]
    public void EveryRoadOutFacesItsNeighbour()
    {
        for (int i = 0; i < 30; i++)
        {
            var region = TestWorld.Region($"region-{i * 37}");
            var roads = RegionRoadNetwork.For(region, _ => true);
            var layout = roads.Layout;
            Assert.True(roads.Exits.Count >= 3, $"seed {region.Seed}: only {roads.Exits.Count} roads out");
            foreach (var exit in roads.Exits)
            {
                var gate = exit.Path[0];
                switch (exit.Direction)
                {
                    case 0: Assert.Equal(layout.Width - 1, gate.X); break;
                    case 3: Assert.Equal(0, gate.X); break;
                    case 1: Assert.Equal(layout.Height - 1, gate.Y); Assert.True(gate.X >= layout.Width / 2); break;
                    case 2: Assert.Equal(layout.Height - 1, gate.Y); Assert.True(gate.X < layout.Width / 2); break;
                    case 4: Assert.Equal(0, gate.Y); Assert.True(gate.X < layout.Width / 2); break;
                    default: Assert.Equal(0, gate.Y); Assert.True(gate.X >= layout.Width / 2); break;
                }
            }

            // Only toward regions that are there.
            var west = RegionRoadNetwork.For(region, hex => hex == region.Hex.Neighbour(3));
            Assert.All(west.Exits, e => Assert.Equal(3, e.Direction));
        }
    }

    [Fact]
    public async Task ACompanyIsAlreadyWhereItStands()
    {
        var (instance, keep) = await SeedWithDungeonAsync();
        var first = await FirstAsync(instance);

        var (outcome, _) = await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(keep));

        Assert.Equal(PartyError.AlreadyThere, outcome.Error);
    }

    // -----------------------------------------------------------------
    // Who fights a run: the company standing there
    // -----------------------------------------------------------------

    [Fact]
    public async Task YouFightWhereYouStand()
    {
        // The company stands at the keep; the dungeon is down the road.
        var (instance, _) = await SeedWithDungeonAsync();
        var first = await FirstAsync(instance);

        var (outcome, _) = await Pve.BeginAsync(instance, TestIds.Player, Enter(first.Id));

        Assert.Equal(PveError.NoCompanyThere, outcome.Error);
        Assert.Empty(await _db.PveRuns.ToListAsync());
    }

    [Fact]
    public async Task ACompanyStillOnTheRoadCannotFight()
    {
        var (instance, _) = await SeedWithDungeonAsync();
        var first = await FirstAsync(instance);
        await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(DungeonId));

        var (outcome, _) = await Pve.BeginAsync(instance, TestIds.Player, Enter(first.Id));

        Assert.Equal(PveError.NoCompanyThere, outcome.Error);
    }

    [Fact]
    public async Task ACompanyThatHasArrivedFights_AndTheRunRecordsWhoWentIn()
    {
        var (instance, _) = await SeedWithDungeonAsync();
        var first = await FirstAsync(instance);
        await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(DungeonId));
        await BackdateJourneyAsync(first.Id);

        var (outcome, _) = await Pve.BeginAsync(instance, TestIds.Player, Enter(first.Id));

        Assert.True(outcome.Succeeded, outcome.Message);
        var run = await _db.PveRuns.SingleAsync();
        Assert.Equal(new[] { "hero-1", "hero-2", "hero-3" }, MarchingArmy.ReadIds(run.FighterIdsJson));
    }

    [Fact]
    public async Task ARunNeedsACompany()
    {
        var (instance, _) = await SeedWithDungeonAsync();

        var (outcome, _) = await Pve.BeginAsync(instance, TestIds.Player,
            new PveBeginRequest(DungeonId, Contract, new List<string> { "hero-1" }));

        Assert.Equal(PveError.NoCompanyThere, outcome.Error);
    }

    [Fact]
    public async Task ASiegeArmyCannotSlipOffToRunADungeon()
    {
        // Before 1.32.0 a run asked nothing about who was in it, so an army locked into a siege could
        // clear dungeons in the meantime - and a company is no way round that.
        var (instance, _) = await SeedWithDungeonAsync();
        var first = await StandAtDungeonAsync(instance);
        _db.Sieges.Add(new Siege
        {
            GameInstanceId = instance, AttackerUserId = TestIds.Player, DefenderUserId = TestIds.Rival,
            RegionId = "r9", ArmyCharacterIdsJson = MarchingArmy.WriteIds(new[] { "hero-1" }),
            State = SiegeState.Mustering, MusterEndsAt = DateTime.UtcNow.AddHours(8),
        });
        await _db.SaveChangesAsync();

        var (outcome, _) = await Pve.BeginAsync(instance, TestIds.Player, Enter(first.Id));

        Assert.Equal(PveError.FightersUnavailable, outcome.Error);
        Assert.Empty(await _db.PveRuns.ToListAsync());
    }

    [Fact]
    public async Task AGarrisonedHeroStaysBehindWhenTheirCompanyFights()
    {
        // Stationing takes a hero out of their company, so the company fights without them.
        var (instance, keep) = await SeedWithDungeonAsync();
        var (_, _, world) = await Garrison.SetAsync(instance, TestIds.Player,
            new GarrisonRequest(keep, new List<string> { "hero-2" }, Contract));
        await PersistAsync(instance, world);
        var first = await StandAtDungeonAsync(instance);

        var (outcome, _) = await Pve.BeginAsync(instance, TestIds.Player, Enter(first.Id));

        Assert.True(outcome.Succeeded, outcome.Message);
        var run = await _db.PveRuns.SingleAsync();
        Assert.Equal(new[] { "hero-1", "hero-3" }, MarchingArmy.ReadIds(run.FighterIdsJson));
    }

    // -----------------------------------------------------------------
    // Ambushes (1.34.0)
    // -----------------------------------------------------------------

    /// <summary>A Random that always rolls the same: 0 ambushes every road (at its earliest), 0.999 none.</summary>
    private sealed class FixedDice : Random
    {
        private readonly double _value;
        public FixedDice(double value) => _value = value;
        public override double NextDouble() => _value;
        protected override double Sample() => _value;
        public override int Next(int maxValue) => 0;
        public override int Next(int minValue, int maxValue) => minValue;
    }

    private Random _dice = new FixedDice(0.999);

    private async Task<(Guid Instance, string Keep, PartyDto Company)> AmbushedAsync()
    {
        _dice = new FixedDice(0.0);
        var (instance, keep) = await SeedWithDungeonAsync();
        var first = await FirstAsync(instance);
        await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(DungeonId));

        // Half-way along: past the ambush, which strikes a quarter of the way.
        var party = await _db.PlayerParties.SingleAsync(p => p.Id == first.Id);
        var took = party.ArrivesAt!.Value - party.DepartedAt!.Value;
        party.DepartedAt = DateTime.UtcNow - took / 2;
        party.ArrivesAt = party.DepartedAt + took;
        await _db.SaveChangesAsync();

        var (_, response) = await Service.ListAsync(instance, TestIds.Player);
        return (instance, keep, response!.Parties[0]);
    }

    private static AmbushOrderRequest Order => new(Contract);

    private async Task BackdateAmbushRunAsync(Guid runId)
    {
        var run = await _db.PveRuns.SingleAsync(r => r.Id == runId);
        run.StartedAt = DateTime.UtcNow - TimeSpan.FromMinutes(2);
        await _db.SaveChangesAsync();
    }

    [Fact]
    public async Task AnAmbushHaltsTheCompanyPartWayAlongItsRoad()
    {
        var (_, _, company) = await AmbushedAsync();

        Assert.Equal(CompanyState.Ambushed, company.State);
        Assert.NotNull(company.Journey);
        Assert.NotNull(company.Journey!.HaltedAt);
        Assert.NotNull(company.Ambush);
        Assert.Equal(AmbushRules.SkirmishTier, company.Ambush!.Tier);
        Assert.Equal(3, company.Ambush.Waves);   // Mike 2026-12-13: a quick skirmish
    }

    [Fact]
    public async Task AnAmbushIsRolledOnDeparture_AndNobodyIsToldAheadOfTime()
    {
        var (instance, _) = await SeedWithDungeonAsync();
        var first = await FirstAsync(instance);
        _dice = new FixedDice(0.0);

        var (_, response) = await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(DungeonId));

        // Rolled, stored - and not sent: the client learns of an ambush when it strikes.
        var stored = await _db.PlayerParties.SingleAsync(p => p.Id == first.Id);
        Assert.NotNull(stored.AmbushAt);
        var dto = response!.Parties[0];
        Assert.Equal(CompanyState.Travelling, dto.State);
        Assert.Null(dto.Journey!.HaltedAt);
        Assert.Null(dto.Ambush);
    }

    [Fact]
    public async Task AQuietRollLeavesTheRoadQuiet()
    {
        var (instance, _) = await SeedWithDungeonAsync();
        var first = await FirstAsync(instance);

        await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(DungeonId));

        Assert.Null((await _db.PlayerParties.SingleAsync(p => p.Id == first.Id)).AmbushAt);
    }

    [Fact]
    public async Task AnAmbushedCompanyCannotBeSentOnOrFightAtASite()
    {
        var (instance, _, company) = await AmbushedAsync();

        var (sent, _) = await Service.TravelAsync(instance, TestIds.Player, company.Id, Travel(DungeonId));
        var (entered, _) = await Pve.BeginAsync(instance, TestIds.Player, Enter(company.Id));

        Assert.Equal(PartyError.Busy, sent.Error);
        Assert.Equal(PveError.NoCompanyThere, entered.Error);
    }

    [Fact]
    public async Task FleeingWalksTheCompanyBackToWhereItSetOut()
    {
        var (instance, keep, company) = await AmbushedAsync();

        var (outcome, response) = await Service.FleeAmbushAsync(instance, TestIds.Player, company.Id, Order);

        Assert.True(outcome.Succeeded, outcome.Message);
        var dto = response!.Parties[0];
        Assert.Equal(CompanyState.Returning, dto.State);
        Assert.Equal(keep, dto.Journey!.ToSiteId);
        Assert.Equal(0, dto.Journey.Legs[0].Seconds[0]);
        Assert.True(dto.Journey.ArrivesAt > DateTime.UtcNow);

        await BackdateJourneyAsync(company.Id);
        var (_, after) = await Service.ListAsync(instance, TestIds.Player);
        Assert.Equal(CompanyState.Idle, after!.Parties[0].State);
        Assert.Equal(keep, after.Parties[0].SiteId);
    }

    [Fact]
    public async Task AnAmbushStruckInAnInvadedRegion_IsRiftborn_ATierUp()
    {
        var (instance, _, company) = await AmbushedAsync();
        Assert.Null(company.Ambush!.Riftborn);

        string struck = SiteSpec.RegionIdOf(company.Ambush.SiteId)!;
        var now = DateTime.UtcNow;
        _db.Rifts.Add(new Rift
        {
            GameInstanceId = instance, SeasonNumber = 1, Kind = RiftKind.Lesser, EventNumber = 1, RegionId = struck,
            TargetUserId = TestIds.Player, Stage = RiftStage.Invaded, OmenAt = now.AddHours(-3), OpensAt = now.AddHours(-2.5),
            ClosesAt = now.AddHours(-1), InvadedAt = now.AddHours(-1), BreachMax = 1, Breach = 1,
        });
        await _db.SaveChangesAsync();

        var (_, listed) = await Service.ListAsync(instance, TestIds.Player);
        var riftborn = listed!.Parties[0].Ambush!.Riftborn;
        Assert.NotNull(riftborn);
        Assert.Single(riftborn!.Mutators);
        // A tier up (rift-fights §3): the land's level plus RiftRules.LevelsPerTier, read by the prompt, plan and claim.
        Assert.Equal(RiftRules.SteppedLevel(company.Ambush.Level), listed.Parties[0].Ambush!.Level);

        var (fought, opened) = await Service.FightAmbushAsync(instance, TestIds.Player, company.Id, Order);
        Assert.True(fought.Succeeded, fought.Message);
        Assert.Equal(riftborn.DonorBiome, opened!.Ambush.Riftborn!.DonorBiome);
    }

    [Fact]
    public async Task WinningAnAmbushPays_AndTheCompanyMarchesOnWithoutBeingStoppedTwice()
    {
        var (instance, _, company) = await AmbushedAsync();
        await _db.CountExperienceAsync(instance);
        await RealmLevels.LiftAsync(_db, new FakeSessionLog(), new LevelCapSettings(true), instance, RealmLevels.Sovereign, DateTime.UtcNow);
        var (fought, opened) = await Service.FightAmbushAsync(instance, TestIds.Player, company.Id, Order);
        Assert.True(fought.Succeeded, fought.Message);
        await BackdateAmbushRunAsync(opened!.RunId);

        var (outcome, claim) = await Service.ClaimAmbushAsync(instance, TestIds.Player, company.Id,
            new AmbushClaimRequest(opened.RunId, true, Contract));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.True(claim!.Won);
        Assert.Equal(35, claim.LevelCap);
        Assert.True(claim.Experience > 0);
        Assert.Equal(GoldRules.GoldForClear(claim.Experience), claim.Gold);
        Assert.Equal(claim.Experience, (await _db.PlayerGold.SingleAsync(g => g.UserId == TestIds.Player)).ExperienceEarned);
        Assert.Equal(CompanyState.Travelling, claim.Parties.Parties[0].State);

        var stored = await _db.PlayerParties.SingleAsync(p => p.Id == company.Id);
        Assert.Null(stored.AmbushAt);
        Assert.True(stored.ArrivesAt > DateTime.UtcNow, "the halt is added to the journey");

        await BackdateJourneyAsync(company.Id);
        var (_, after) = await Service.ListAsync(instance, TestIds.Player);
        Assert.Equal(CompanyState.Idle, after!.Parties[0].State);
        Assert.Equal(DungeonId, after.Parties[0].SiteId);

        // The run is spent.
        var (again, _) = await Service.ClaimAmbushAsync(instance, TestIds.Player, company.Id,
            new AmbushClaimRequest(opened.RunId, true, Contract));
        Assert.False(again.Succeeded);
    }

    [Fact]
    public async Task AnAmbushFreezesTheStudies_AndPaysMoreExperience_ButTheSameGold()
    {
        var (instance, _, company) = await AmbushedAsync();
        var world = await _db.ReadWorldAsync(instance);
        var held = WorldRegionBlob.ReadAllRegions(world).First(r => r.IsOwnedByPlayer(TestIds.Player));
        WorldRegionBlob.SetHalls(WorldRegionBlob.FindRegion(world, held.RegionId)!, new List<HallStamp>
        {
            new() { Kind = BuildKind.Study, Subject = StudySubject.Experience, Level = 5, LevelFromUtcTicks = DateTime.UtcNow.AddDays(-1).Ticks }
        });
        (await _db.WorldViewGameData.SingleAsync(w => w.GameInstanceId == instance)).GameData = world!.ToJsonString();
        await _db.SaveChangesAsync();
        await _db.CountExperienceAsync(instance);

        var (_, opened) = await Service.FightAmbushAsync(instance, TestIds.Player, company.Id, Order);
        Assert.Equal(20, opened!.Studies!.Experience);
        await BackdateAmbushRunAsync(opened.RunId);
        var (outcome, claim) = await Service.ClaimAmbushAsync(instance, TestIds.Player, company.Id, new AmbushClaimRequest(opened.RunId, true, Contract));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(GoldRules.GoldForClear((long)Math.Round(claim!.Experience / 1.2)), claim.Gold);
        Assert.Equal(claim.Experience, (await _db.PlayerGold.SingleAsync(g => g.UserId == TestIds.Player)).ExperienceEarned);
    }

    [Fact]
    public async Task LosingAnAmbushPaysNothing_AndTurnsTheCompanyBack()
    {
        var (instance, keep, company) = await AmbushedAsync();
        // Heroes below level 5 are never Bloodied (BloodiedRules): these are seasoned.
        var row = await _db.PlayerGameData.SingleAsync(p => p.GameInstanceId == instance && p.UserId == TestIds.Player);
        var save = Newtonsoft.Json.JsonConvert.DeserializeObject<StateManagement.Models.UserSaveData>(row.GameData)!;
        foreach (var hero in save.Characters) hero.Level = 10;
        row.GameData = TestSave.ToJson(save);
        await _db.SaveChangesAsync();
        var (_, opened) = await Service.FightAmbushAsync(instance, TestIds.Player, company.Id, Order);

        var (outcome, claim) = await Service.ClaimAmbushAsync(instance, TestIds.Player, company.Id,
            new AmbushClaimRequest(opened!.RunId, false, Contract));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.False(claim!.Won);
        Assert.Equal(0, claim.Experience);
        Assert.Equal(0, claim.Gold);
        Assert.Equal(CompanyState.Returning, claim.Parties.Parties[0].State);
        Assert.Equal(keep, claim.Parties.Parties[0].Journey!.ToSiteId);

        // Its fighters come home Bloodied.
        var wounded = await AutoFightService.BloodiedAsync(_db, instance, TestIds.Player, DateTime.UtcNow);
        Assert.Equal(company.CharacterIds.OrderBy(i => i), wounded.Keys.OrderBy(i => i));
        Assert.NotEmpty(claim.Parties.Bloodied!);
    }

    [Fact]
    public async Task AnAmbushWonImplausiblyFastIsRefused()
    {
        var (instance, _, company) = await AmbushedAsync();
        var (_, opened) = await Service.FightAmbushAsync(instance, TestIds.Player, company.Id, Order);

        var (outcome, _) = await Service.ClaimAmbushAsync(instance, TestIds.Player, company.Id,
            new AmbushClaimRequest(opened!.RunId, true, Contract));

        Assert.Equal(PartyError.RunTooFast, outcome.Error);
        Assert.Equal(CompanyState.Ambushed, (await _db.PlayerParties.SingleAsync(p => p.Id == company.Id)).State);
    }

    [Fact]
    public async Task OnlyAnAmbushedCompanyCanFightOrFlee()
    {
        var (instance, _) = await SeedWithDungeonAsync();
        var first = await FirstAsync(instance);

        var (fight, _) = await Service.FightAmbushAsync(instance, TestIds.Player, first.Id, Order);
        var (flee, _) = await Service.FleeAmbushAsync(instance, TestIds.Player, first.Id, Order);

        Assert.Equal(PartyError.NotAmbushed, fight.Error);
        Assert.Equal(PartyError.NotAmbushed, flee.Error);
    }

    [Fact]
    public void AmbushOddsRiseWithTierUnheldLandAndLength_AndAreCapped()
    {
        var minute = TimeSpan.FromMinutes(1);
        double home = AmbushRules.ChanceFor(1, true, minute);
        Assert.True(AmbushRules.ChanceFor(3, true, minute) > home);
        Assert.True(AmbushRules.ChanceFor(1, false, minute) > home);
        Assert.True(AmbushRules.ChanceFor(1, true, TimeSpan.FromMinutes(5)) > home);
        Assert.Equal(AmbushRules.MaximumChance, AmbushRules.ChanceFor(4, false, TimeSpan.FromMinutes(5)));
        Assert.Equal(AmbushRisk.Low, AmbushRules.RiskOf(home));
        Assert.Equal(AmbushRisk.High, AmbushRules.RiskOf(AmbushRules.MaximumChance));
    }

    [Fact]
    public void TheRoadBackIsTheRoadWalked_Reversed_AcrossTheBorder()
    {
        var legs = new List<RouteLeg>
        {
            new() { RegionId = "a", Cells = { new[] { 0, 0 }, new[] { 1, 0 } }, Seconds = { 0, 10 } },
            new() { RegionId = "b", Cells = { new[] { 5, 5 }, new[] { 6, 5 }, new[] { 7, 5 } }, Seconds = { 30, 45, 60 } },
        };

        var back = AmbushRules.RouteBack(legs, 50);

        Assert.Equal(new[] { "b", "a" }, back.Select(l => l.RegionId));
        Assert.Equal(new[] { 6, 5 }, back[0].Cells.Select(c => c[0]));
        Assert.Equal(new double[] { 0, 15 }, back[0].Seconds);
        Assert.Equal(new double[] { 35, 45 }, back[1].Seconds);   // the crossing is walked again
        Assert.Equal(new[] { 1, 0 }, back[1].Cells.Select(c => c[0]));
    }

    // -----------------------------------------------------------------
    // The rules on their own
    // -----------------------------------------------------------------

    [Fact]
    public void ARouteKeepsToTheRoads_AndProgressFollowsTheClock()
    {
        var region = TestWorld.OwnedBy(TestIds.Player, "r1");
        var layout = RegionGenerator.Generate(region);
        var roads = RegionRoadNetwork.Build(layout, region.Seed);
        var keep = layout.FindSite(TestWorld.KeepIn(region))!.Cell;
        var dungeon = layout.FindSite(TestWorld.DungeonIn(region))!.Cell;

        var journey = TravelRules.Plan(roads, keep, dungeon);

        Assert.NotNull(journey);
        int onRoad = journey!.Cells.Count(roads.IsRoad);
        Assert.True(onRoad >= journey.Cells.Count * 0.6, $"only {onRoad} of {journey.Cells.Count} cells on the road");

        var departed = new DateTime(2026, 9, 27, 12, 0, 0, DateTimeKind.Utc);
        double last = journey.Cells.Count - 1;
        Assert.Equal(0, TravelRules.Progress(journey.CumulativeSeconds, departed, departed));
        Assert.Equal(last, TravelRules.Progress(journey.CumulativeSeconds, departed, departed + journey.Duration), 3);
        double mid = TravelRules.Progress(journey.CumulativeSeconds, departed, departed + journey.Duration / 2);
        Assert.InRange(mid, 0.5, last - 0.5);
    }

    [Fact]
    public void EverySiteIsJoinedToTheRoads_AcrossManyRegions()
    {
        for (int i = 0; i < 40; i++)
        {
            var region = TestWorld.Region($"r{i}", tier: 1 + i % 4);
            var layout = RegionGenerator.Generate(region);
            var roads = RegionRoadNetwork.Build(layout, region.Seed);
            foreach (var site in layout.Sites)
                Assert.True(roads.IsRoad(site.Cell) || layout.Sites.Count == 1,
                    $"{site.SiteId} ({site.Type}) is not on a road in region {region.RegionId}");
        }
    }

    // -----------------------------------------------------------------

    private static PartyTravelRequest Travel(string siteId) => new(siteId, Contract);

    private PveBeginRequest Enter(Guid partyId) => new(DungeonId, Contract, null, partyId);

    private async Task<PartyDto> FirstAsync(Guid instance)
    {
        var (_, response) = await Service.ListAsync(instance, TestIds.Player);
        return response!.Parties[0];
    }

    /// <summary>Puts the journey in the past, as if its minutes had been walked.</summary>
    private async Task BackdateJourneyAsync(Guid partyId)
    {
        var party = await _db.PlayerParties.SingleAsync(p => p.Id == partyId);
        var took = party.ArrivesAt!.Value - party.DepartedAt!.Value;
        party.DepartedAt = DateTime.UtcNow - took - TimeSpan.FromSeconds(1);
        party.ArrivesAt = DateTime.UtcNow - TimeSpan.FromSeconds(1);
        await _db.SaveChangesAsync();
    }

    /// <summary>Sends the first company to the dungeon and lets it arrive.</summary>
    private async Task<PartyDto> StandAtDungeonAsync(Guid instance)
    {
        var first = await FirstAsync(instance);
        var (sent, _) = await Service.TravelAsync(instance, TestIds.Player, first.Id, Travel(DungeonId));
        Assert.True(sent.Succeeded, sent.Message);
        await BackdateJourneyAsync(first.Id);
        return first;
    }

    // -----------------------------------------------------------------

    private string DungeonId = string.Empty;

    /// <summary><see cref="SeedAsync"/>, remembering a dungeon in the player's region to fight in.</summary>
    private async Task<(Guid Instance, string Keep)> SeedWithDungeonAsync()
    {
        var seeded = await SeedAsync();
        var region = TestWorld.ReadRegion(await _db.ReadWorldAsync(seeded.Instance), "r1");
        DungeonId = TestWorld.DungeonIn(region);
        return seeded;
    }

    /// <summary>Writes back the world a service returned, as its controller does.</summary>
    private async Task PersistAsync(Guid instance, System.Text.Json.Nodes.JsonNode? world)
    {
        Assert.NotNull(world);
        var row = await _db.WorldViewGameData.FirstAsync(w => w.GameInstanceId == instance);
        row.GameData = world!.ToJsonString();
        await _db.SaveChangesAsync();
    }

    // -----------------------------------------------------------------
    // Run drops, phase 2 (ClickUp 32): an ambush drops what it planned
    // -----------------------------------------------------------------

    [Fact]
    public async Task AnAmbushFight_SendsItsPlan_AndTheClaimGrantsItUpToTheKills()
    {
        TestDrops.Droppable(_content);
        var (instance, _, company) = await AmbushedAsync();
        var (fought, opened) = await Service.FightAmbushAsync(instance, TestIds.Player, company.Id, Order);
        Assert.True(fought.Succeeded, fought.Message);
        // Sent, and the same as stored: the fight drops exactly these.
        var stored = await TestDrops.StoredAsync(_db, opened!.RunId);
        Assert.NotNull(opened.Drops);
        Assert.Equal(stored!.Select(d => (d.Kill, d.Item?.Id, d.Material)), opened.Drops!.Select(d => (d.Kill, d.Item?.Id, d.Material)));
        int planned = RunDropPlan.OpenFieldEnemies(_content.RunTuning, AmbushRules.SkirmishTier, company.Ambush!.Waves);
        Assert.All(opened.Drops!, d => Assert.InRange(d.Kill, 1, planned));

        await TestDrops.PlanAsync(_db, opened.RunId, TestDrops.Gear(1, "first"), TestDrops.Gear(planned + 1, "past"));
        await BackdateAmbushRunAsync(opened.RunId);
        var (outcome, claim) = await Service.ClaimAmbushAsync(instance, TestIds.Player, company.Id,
            new AmbushClaimRequest(opened.RunId, true, Contract, KillCount: 999));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(new[] { "first" }, claim!.Items.Select(i => i.Id));
        Assert.NotNull(await Items.FindAsync(instance, TestIds.Player, "first"));
    }

    [Fact]
    public async Task AnAmbushOpenedWithoutAPlan_IsStillPaid_AsBefore()
    {
        TestDrops.Droppable(_content);
        var (instance, _, company) = await AmbushedAsync();
        var (_, opened) = await Service.FightAmbushAsync(instance, TestIds.Player, company.Id, Order);
        var run = await _db.PveRuns.SingleAsync(r => r.Id == opened!.RunId);
        run.DropsJson = null;
        await _db.SaveChangesAsync();
        await BackdateAmbushRunAsync(opened!.RunId);

        var (outcome, claim) = await Service.ClaimAmbushAsync(instance, TestIds.Player, company.Id,
            new AmbushClaimRequest(opened.RunId, true, Contract));

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.True(claim!.Won);
        Assert.True(claim.Experience > 0);
    }

}
