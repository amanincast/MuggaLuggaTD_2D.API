using Enums;
using Items.Models;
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
/// The Earth Kingdom's delve (design earth-kingdom §5, queue earth-kingdom #3): what each depth is (Mike's Q7 curve), and
/// legs begun by a company abroad from any checkpoint reached, won to the next checkpoint, lost for nothing, and reset
/// with the season.
/// </summary>
public class DelveTests : IDisposable
{
    /// <summary>The store's name: a second context on it is a second request at the same time.</summary>
    private readonly string _store = $"delve-{Guid.NewGuid()}";
    private readonly ApplicationDbContext _db;
    private readonly FakeGameContent _content = new()
    {
        DroppableItems = new[] { new ItemTemplate { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon } }
    };

    public DelveTests() => _db = TestDb.Create(_store);

    public void Dispose() => _db.Dispose();

    private GoldService Gold => new(_db, new FakeSessionLog(), NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet => new(_db, new FakeSessionLog(), NullLogger<MaterialWalletService>.Instance);
    private ItemLedgerService Items => new(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance);
    private TavernService Tavern => new(_db, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<TavernService>.Instance);
    private PartyService Parties => new(_db, Tavern, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<PartyService>.Instance, Items);
    private OtherWorldService Worlds => new(_db, new FakeSessionLog());
    private WorldPveService Pve => PveOn(_db);

    /// <summary>The delve's service on <paramref name="db"/>: another context is another request.</summary>
    private WorldPveService PveOn(ApplicationDbContext db)
    {
        var gold = new GoldService(db, new FakeSessionLog(), NullLogger<GoldService>.Instance);
        var wallet = new MaterialWalletService(db, new FakeSessionLog(), NullLogger<MaterialWalletService>.Instance);
        var tavern = new TavernService(db, _content, wallet, gold, new FakeSessionLog(), NullLogger<TavernService>.Instance);
        return new(db, _content, wallet, gold, tavern, NullLogger<WorldPveService>.Instance,
            new ItemLedgerService(db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance));
    }
    private DelveService Delve => new(_db);

    /// <summary>A realm with the player's capital; the Earth Kingdom open (or not), and their company abroad there (or at home).</summary>
    private async Task<(Guid Instance, Guid Company)> SeedAsync(bool unlocked = true, bool abroad = true, int glimmer = 20)
    {
        var instance = await _db.AddInstanceAsync();
        var capital = TestWorld.OwnedBy(TestIds.Player, "r0");
        capital.IsCapital = true;
        await _db.AddWorldAsync(instance.Id, TestWorld.Blob(capital));
        var save = TestSave.Roster(TestSave.Character("hero-1", 20), TestSave.Character("hero-2", 20));
        save.ActiveCharacterIds = new List<string> { "hero-1", "hero-2" };
        await _db.AddPlayerSaveAsync(instance.Id, TestIds.Player, TestSave.ToJson(save));

        if (unlocked) await Worlds.UnlockAsync(instance.Id, TestIds.Player, OtherWorld.Earth, "test");
        var (_, list) = await Parties.ListAsync(instance.Id, TestIds.Player);
        var id = list!.Parties.Single().Id;
        if (abroad)
        {
            var party = await _db.PlayerParties.SingleAsync(p => p.Id == id);
            party.WorldId = OtherWorldRules.Key(OtherWorld.Earth);
            party.State = CompanyState.Abroad;
            party.SiteId = null;
            await _db.SaveChangesAsync();
        }
        if (glimmer > 0)
            await Wallet.GrantAsync(instance.Id, TestIds.Player,
                new List<MaterialGrant> { new MaterialGrant { MaterialName = GlimmerRules.Name, Quantity = glimmer } }, "test");
        return (instance.Id, id);
    }

    private async Task<int> GlimmerAsync(Guid instance) =>
        (await Wallet.ReadAsync(instance, TestIds.Player)).Where(m => m.MaterialName == GlimmerRules.Name).Sum(m => m.Quantity);

    private Task<(PveOutcome Outcome, Guid RunId, DelveEncounterDto? Encounter)> BeginAsync(Guid instance, Guid company, int depth) =>
        Pve.BeginDelveAsync(instance, TestIds.Player, new PveBeginRequest(DelveRules.SiteId(depth), SharedContract.Version, PartyId: company));

    private async Task<PveClaimResponse> WinAsync(Guid instance, Guid runId)
    {
        var run = await _db.PveRuns.SingleAsync(r => r.Id == runId);
        run.StartedAt = DateTime.UtcNow.AddMinutes(-3);
        await _db.SaveChangesAsync();
        var (claimed, response, world) = await Pve.ClaimAsync(instance, TestIds.Player, "Mira", new PveClaimRequest(runId, SharedContract.Version));
        Assert.True(claimed.Succeeded, claimed.Message);
        Assert.Null(world);
        return response!;
    }

    // -----------------------------------------------------------------
    // The rules
    // -----------------------------------------------------------------

    [Theory]
    [InlineData(1, 10, 2, false, 2, 0)]
    [InlineData(5, 12, 2, true, 2, 0)]
    [InlineData(6, 13, 2, false, 2, 1)]
    [InlineData(10, 15, 2, true, 2, 1)]
    [InlineData(11, 15, 3, false, 3, 1)]
    [InlineData(20, 20, 3, true, 3, 1)]
    [InlineData(21, 20, 4, false, 4, 2)]
    [InlineData(40, 30, 4, true, 4, 2)]       // Mike: a well-geared party at the cap (30) pushes past 40
    [InlineData(41, 30, 4, false, 5, 3)]
    [InlineData(60, 40, 4, true, 5, 3)]
    [InlineData(61, 40, 4, false, 6, 3)]
    [InlineData(81, 50, 4, false, 7, 4)]
    [InlineData(200, 110, 4, true, 8, 4)]
    public void EachDepth_FollowsTheCurve(int depth, int level, int tier, bool boss, int elites, int modifiers)
    {
        Assert.Equal(level, DelveRules.Level(depth));
        Assert.Equal(tier, DelveRules.Tier(depth));
        Assert.Equal(boss, DelveRules.IsBoss(depth));
        Assert.Equal(elites, DelveRules.ChamberElites(depth));
        Assert.Equal(modifiers, DelveRules.ModifierCount(depth));
    }

    [Fact]
    public void Strata_ComeRoundDeeper_AndTheirBossesOlder()
    {
        Assert.Equal(1, DelveRules.Stratum(10));
        Assert.Equal(2, DelveRules.Stratum(11));
        Assert.Equal("The Upper Workings", DelveRules.StratumName(1));
        Assert.Equal("The Glimmer Deeps", DelveRules.StratumName(2));
        Assert.Equal("The Molten Root", DelveRules.StratumName(4));
        Assert.Equal("The Upper Workings, Deeper", DelveRules.StratumName(5));
        Assert.Equal("The Upper Workings, Deepest", DelveRules.StratumName(9));
        Assert.Equal("the Elder Foreman", DelveRules.StratumBossName(5));
        Assert.Equal("the Ancient Foreman", DelveRules.StratumBossName(9));
        Assert.Equal((41, 50), (DelveRules.FirstOf(5), DelveRules.LastOf(5)));
        Assert.Equal("IX", DelveRules.Numeral(9));
        Assert.Equal(15, DelveRules.NextBoss(11));
        Assert.Equal(15, DelveRules.NextBoss(15));
    }

    [Fact]
    public void Modifiers_StackAsTheDelveGoesDown_TheSameForTheWholeRealmThisSeason()
    {
        const string realm = "8d5b0c1e-0000-0000-0000-000000000001";
        Assert.Empty(DelveRules.Modifiers(realm, 1, 5));
        var six = DelveRules.Modifiers(realm, 1, 6);
        var deep = DelveRules.Modifiers(realm, 1, 21);
        Assert.Single(six);
        Assert.Equal(2, deep.Count);
        Assert.Equal(six[0], deep[0]);
        Assert.Equal(deep, DelveRules.Modifiers(realm, 1, 21));
        Assert.Equal(DelveRules.Modifiers(realm, 1, 90).Take(3), DelveRules.Modifiers(realm, 1, 50));
        Assert.Equal(4, DelveRules.Modifiers(realm, 1, 90).Distinct().Count());
    }

    [Fact]
    public void Modifiers_KeepToTheirDepths_AStatFirst_OneHazardAtMost_PitchDarkOnlyPast40()
    {
        var everyRealm = Enumerable.Range(0, 300).Select(n => $"realm-{n}").ToList();
        var deepest = everyRealm.SelectMany(r => Enumerable.Range(1, 3).Select(s => DelveRules.Modifiers(r, s, 100))).ToList();
        Assert.All(deepest, m => Assert.Contains(m[0], DelveRules.StatModifiers));
        Assert.All(deepest, m => Assert.True(m.Count(DelveRules.ReactModifiers.Contains) <= 1));
        Assert.All(deepest, m => Assert.DoesNotContain(RiftMutator.Grasping, m));
        Assert.All(deepest, m => Assert.DoesNotContain(RiftMutator.Fractured, m));
        Assert.All(deepest, m => Assert.DoesNotContain(RiftMutator.Starless, m));
        Assert.All(everyRealm, r => Assert.DoesNotContain(RiftMutator.PitchDark, DelveRules.Modifiers(r, 1, 40)));
        // Every one of them turns up somewhere, so none is dead weight.
        var seen = deepest.SelectMany(m => m).ToHashSet();
        foreach (var m in DelveRules.StatModifiers.Concat(DelveRules.ReactModifiers).Concat(DelveRules.ControlModifiers))
            Assert.Contains(m, seen);
    }

    [Fact]
    public void LegSites_AreThePlacesOfTheEarthKingdom()
    {
        Assert.Equal("world:earth:14", DelveRules.SiteId(14));
        Assert.True(DelveRules.TryParseSiteId("world:earth:14", out int depth));
        Assert.Equal(14, depth);
        Assert.False(DelveRules.IsSiteId("world:earth"));
        Assert.False(DelveRules.IsSiteId("world:earth:0"));
        Assert.False(DelveRules.IsSiteId("r12:3"));
    }

    // -----------------------------------------------------------------
    // Legs
    // -----------------------------------------------------------------

    [Fact]
    public async Task TheFirstLeg_OpensFromTheGate_WithWhatTheRulesSay()
    {
        var (instance, company) = await SeedAsync();

        var (began, runId, encounter) = await BeginAsync(instance, company, 1);

        Assert.True(began.Succeeded, began.Message);
        Assert.NotEqual(Guid.Empty, runId);
        Assert.Equal(new[] { 1, 10, 2, 2, 1 }, new[] { encounter!.Depth, encounter.Level, encounter.Tier, encounter.Elites, encounter.Stratum });
        Assert.False(encounter.Boss);
        var run = await _db.PveRuns.SingleAsync(r => r.Id == runId);
        Assert.Equal("world:earth:1", run.LocationId);
        Assert.Equal((int)LocationType.Dungeon, run.LocationType);
        Assert.NotNull(run.DropsJson);
    }

    /// <summary>No fight can be begun on the Riftborn's roads before their server exists (riftborn-world step 3b).</summary>
    [Theory]
    [InlineData("world:riftborn:r1-3:0")]
    [InlineData("world:riftborn:r1-3:1")]
    [InlineData("world:riftborn:sovereign")]
    public async Task APlaceInTheRiftbornsWorld_CannotBeFought(string siteId)
    {
        var (instance, company) = await SeedAsync();
        var request = new PveBeginRequest(siteId, SharedContract.Version, PartyId: company);

        Assert.False(DelveRules.IsSiteId(siteId));
        Assert.False((await Pve.BeginDelveAsync(instance, TestIds.Player, request)).Outcome.Succeeded);
        Assert.Equal(PveError.LocationNotFound, (await Pve.BeginAsync(instance, TestIds.Player, request)).Outcome.Error);
        Assert.Empty(_db.PveRuns);
    }

    [Fact]
    public async Task ALeg_BurnsItsGlimmer_AndWithoutEnoughItIsRefused()
    {
        var (instance, company) = await SeedAsync(glimmer: 1);
        var (outcome, _, _) = await BeginAsync(instance, company, 1);
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(0, await GlimmerAsync(instance));

        var (refused, runId, _) = await BeginAsync(instance, company, 1);
        Assert.Equal(PveError.NotEnoughMaterials, refused.Error);
        Assert.Equal(Guid.Empty, runId);
        Assert.Contains("burns 1 Glimmer", refused.Message);
    }

    [Fact]
    public async Task ABossChamber_GivesGlimmerBack_AnOrdinaryOneNone()
    {
        var (instance, company) = await SeedAsync();
        await Delve.DebugSetDeepestAsync(instance, TestIds.Player, 4);
        var (_, boss, _) = await BeginAsync(instance, company, 5);
        var bossDrops = WorldPveService.DropsOf(await _db.PveRuns.SingleAsync(r => r.Id == boss))!;
        Assert.Equal(1, bossDrops.Where(d => d.Material == GlimmerRules.Name).Sum(d => d.Quantity));

        var (_, plain, _) = await BeginAsync(instance, company, 4);
        var plainDrops = WorldPveService.DropsOf(await _db.PveRuns.SingleAsync(r => r.Id == plain))!;
        Assert.DoesNotContain(plainDrops, d => d.Material == GlimmerRules.Name);

        // Every chamber holds a geode: a Deep Geode at the boss, a plain one otherwise (§7).
        Assert.Equal(1, bossDrops.Where(d => d.Material == GemRules.DeepGeode).Sum(d => d.Quantity));
        Assert.DoesNotContain(bossDrops, d => d.Material == GemRules.Geode);
        Assert.Equal(1, plainDrops.Where(d => d.Material == GemRules.Geode).Sum(d => d.Quantity));
    }

    [Fact]
    public async Task ABoss_GivesGlimmerBack_OnlyUntilItFirstFalls()
    {
        var (instance, company) = await SeedAsync();
        await Delve.DebugSetDeepestAsync(instance, TestIds.Player, 9);
        async Task<int> GlimmerPlannedAsync(Guid run) =>
            WorldPveService.DropsOf(await _db.PveRuns.SingleAsync(r => r.Id == run))!
                .Where(d => d.Material == GlimmerRules.Name).Sum(d => d.Quantity);

        // Not beaten yet: the stratum boss gives 2 back (it burns 1), and still does on a second try after a loss.
        var (_, tried, _) = await BeginAsync(instance, company, 10);
        Assert.Equal(2, await GlimmerPlannedAsync(tried));
        var (_, triedAgain, _) = await BeginAsync(instance, company, 10);
        Assert.Equal(2, await GlimmerPlannedAsync(triedAgain));
        await WinAsync(instance, triedAgain);

        // Beaten: replaying it gives none back, so the leg never pays for itself (Mike, 2026-12-10). Its geodes stay.
        var (_, replay, _) = await BeginAsync(instance, company, 10);
        Assert.Equal(0, await GlimmerPlannedAsync(replay));
        Assert.Contains(WorldPveService.DropsOf(await _db.PveRuns.SingleAsync(r => r.Id == replay))!, d => d.Material == GemRules.DeepGeode);
        var (_, earlierBoss, _) = await BeginAsync(instance, company, 5);
        Assert.Equal(0, await GlimmerPlannedAsync(earlierBoss));
    }

    [Fact]
    public async Task TwoClaimsOfOneLeg_SentAtOnce_PayOnce()
    {
        var (instance, company) = await SeedAsync();
        await Delve.DebugSetDeepestAsync(instance, TestIds.Player, 9);
        var (_, runId, _) = await BeginAsync(instance, company, 10);
        var run = await _db.PveRuns.SingleAsync(r => r.Id == runId);
        run.StartedAt = DateTime.UtcNow.AddMinutes(-3);
        await _db.SaveChangesAsync();
        int glimmerBefore = await GlimmerAsync(instance);

        // The second request has read the open run before the first one claims it.
        await using var second = TestDb.Create(_store);
        await second.PveRuns.SingleAsync(r => r.Id == runId);

        var (won, paid, _) = await Pve.ClaimAsync(instance, TestIds.Player, "Mira", new PveClaimRequest(runId, SharedContract.Version, KillCount: 999));
        var (late, twice, _) = await PveOn(second).ClaimAsync(instance, TestIds.Player, "Mira", new PveClaimRequest(runId, SharedContract.Version, KillCount: 999));

        Assert.True(won.Succeeded, won.Message);
        Assert.True(paid!.Delve!.NewDeepest);
        Assert.Equal(PveError.RunAlreadyClaimed, late.Error);
        Assert.Null(twice);
        // The boss's Glimmer came once.
        Assert.Equal(glimmerBefore + 2, await GlimmerAsync(instance));
    }

    [Fact]
    public async Task ALeg_PastTheDeepestCheckpoint_IsRefused()
    {
        var (instance, company) = await SeedAsync();

        var (began, _, _) = await BeginAsync(instance, company, 3);

        Assert.False(began.Succeeded);
        Assert.Contains("checkpoint 2", began.Message);
    }

    [Fact]
    public async Task TheSealedLand_IsRefused()
    {
        var (sealedRealm, sealedCompany) = await SeedAsync(unlocked: false);
        Assert.Equal("The way below is sealed.", (await BeginAsync(sealedRealm, sealedCompany, 1)).Outcome.Message);
    }

    [Fact]
    public async Task ACompanyAtHome_IsRefused()
    {
        var (home, atHome) = await SeedAsync(abroad: false);
        var (began, _, _) = await BeginAsync(home, atHome, 1);
        Assert.False(began.Succeeded);
        Assert.Contains("not in the Earth Kingdom", began.Message);
    }

    [Fact]
    public void APay_ClimbsFromAThirdAtLegOne_ToAllOfItAtForty()
    {
        Assert.Equal(0.35, DelveRules.PayShare(1), 6);
        Assert.Equal(0.35, DelveRules.PayShare(0), 6);
        Assert.Equal(1.0, DelveRules.PayShare(DelveRules.FullPayDepth), 6);
        Assert.Equal(1.0, DelveRules.PayShare(120), 6);
        Assert.InRange(DelveRules.PayShare(20), 0.66, 0.68);
        for (int d = 1; d < DelveRules.FullPayDepth; d++) Assert.True(DelveRules.PayShare(d + 1) > DelveRules.PayShare(d));
    }

    [Fact]
    public async Task LegOne_PaysItsShareOfARunAtItsLevel_InExperienceGoldAndGear()
    {
        var (instance, company) = await SeedAsync();
        var full = RunRewardCalculator.Calculate(DelveRules.Level(1), DelveRules.Tier(1), _content.RunTuning, null, null,
            site: DelveRules.SiteType);

        var (_, runId, _) = await BeginAsync(instance, company, 1);
        var won = await WinAsync(instance, runId);

        Assert.Equal(DelveRules.PaidExperience(full.Experience, 1), won.Experience);
        Assert.Equal((long)Math.Round(full.Experience * 0.35), won.Experience);
        Assert.Equal(GoldRules.GoldForClear(won.Experience), won.Gold);
    }

    [Fact]
    public async Task ThePayShownBeforeALeg_IsWhatItsClaimPays()
    {
        var (instance, company) = await SeedAsync();
        var (_, runId, encounter) = await BeginAsync(instance, company, 1);
        var shown = await Pve.PayOfAsync(instance, DelveRules.SiteId(1), null, null, null, null, encounter);
        var won = await WinAsync(instance, runId);

        Assert.NotNull(shown);
        Assert.Equal(shown!.Experience, won.Experience);
        Assert.Equal(shown.Gold, won.Gold);
    }

    [Fact]
    public async Task LegOne_KeepsAboutItsShareOfTheGear_AndEveryGeode()
    {
        var (instance, company) = await SeedAsync(glimmer: 200);
        int legs = 60, kept = 0;
        var geodes = GemRules.Drops(1, 100).Select(d => d.Material).ToHashSet();
        for (int i = 0; i < legs; i++)
        {
            var (began, runId, _) = await BeginAsync(instance, company, 1);
            Assert.True(began.Succeeded, began.Message);
            var json = (await _db.PveRuns.AsNoTracking().SingleAsync(r => r.Id == runId)).DropsJson;
            var plan = System.Text.Json.JsonSerializer.Deserialize<List<RunDrop>>(json!,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            kept += plan.Count(d => d.Item != null);
            Assert.Superset(geodes, plan.Where(d => d.Material != null).Select(d => d.Material).ToHashSet());
        }

        var dice = new Random(11);
        double whole = Enumerable.Range(0, 400).Average(_ => RunDropPlan.Roll(DelveRules.Level(1), DelveRules.Tier(1), _content.RunTuning,
            _content.DroppableItems, null, dice, DelveRules.SiteType).Count(d => d.Item != null));
        double share = kept / (double)legs / whole;
        Assert.InRange(share, 0.22, 0.48);
    }

    [Fact]
    public async Task AWin_ReachesTheCheckpoint_AndPays_AndOnlyANewDepthCountsAsNew()
    {
        var (instance, company) = await SeedAsync();
        await _db.CountExperienceAsync(instance);

        var (_, first, _) = await BeginAsync(instance, company, 1);
        var won = await WinAsync(instance, first);
        Assert.Equal(new DelveWinDto(1, 1, true), won.Delve);
        Assert.Equal(won.Experience, (await _db.PlayerGold.AsNoTracking().SingleAsync(g => g.GameInstanceId == instance && g.UserId == TestIds.Player)).ExperienceEarned);
        Assert.True(won.Experience > 0);
        Assert.True(won.Gold > 0);

        var (_, second, _) = await BeginAsync(instance, company, 2);
        Assert.Equal(new DelveWinDto(2, 2, true), (await WinAsync(instance, second)).Delve);

        // Back from the gate: checkpoint 1 again is no new deepest.
        var (_, again, _) = await BeginAsync(instance, company, 1);
        Assert.Equal(new DelveWinDto(1, 2, false), (await WinAsync(instance, again)).Delve);

        var state = await Delve.StateAsync(instance, TestIds.Player);
        Assert.Equal(2, state.Deepest);
        Assert.Equal(2, state.RealmDeepest);
        Assert.True(state.Unlocked);
    }

    [Fact]
    public async Task ALostLeg_KeepsNothing_AndTheDepthStays()
    {
        var (instance, company) = await SeedAsync();
        await Delve.DebugSetDeepestAsync(instance, TestIds.Player, 13);
        var (_, runId, encounter) = await BeginAsync(instance, company, 14);
        Assert.Single(encounter!.Mutators);   // 1 to depth 20 (#12)

        var (gaveUp, _) = await Pve.AbandonAsync(instance, TestIds.Player, new PveAbandonRequest(runId, SharedContract.Version));

        Assert.True(gaveUp.Succeeded, gaveUp.Message);
        Assert.Equal(13, (await Delve.StateAsync(instance, TestIds.Player)).Deepest);
        var (claimed, _, _) = await Pve.ClaimAsync(instance, TestIds.Player, "Mira", new PveClaimRequest(runId, SharedContract.Version));
        Assert.False(claimed.Succeeded);
    }

    [Fact]
    public async Task ANewLeg_ClosesALegLeftOpen()
    {
        var (instance, company) = await SeedAsync();
        var (_, left, _) = await BeginAsync(instance, company, 1);

        var (_, next, _) = await BeginAsync(instance, company, 1);

        Assert.NotEqual(left, next);
        Assert.False(await _db.PveRuns.AnyAsync(r => r.Id == left));
    }

    private LeaderboardService Boards => new(_db, _content, NullLogger<LeaderboardService>.Instance);

    [Fact]
    public async Task TheShaft_ListsTheRealmsDeepest_BestFirst_AndMarksYou()
    {
        var (instance, _) = await SeedAsync();
        await Delve.DebugSetDeepestAsync(instance, TestIds.Player, 6);
        _db.PlayerDelves.Add(new PlayerDelve { GameInstanceId = instance, UserId = TestIds.Rival, Deepest = 9, DeepestAt = DateTime.UtcNow });
        await _db.SaveChangesAsync();

        var realm = (await Delve.StateAsync(instance, TestIds.Player)).Realm!;
        Assert.Equal(new[] { 9, 6 }, realm.Select(r => r.Deepest));
        Assert.False(realm[0].Mine);
        Assert.True(realm[1].Mine);
    }

    [Fact]
    public async Task TheDelversBoard_TakesEachPlayersDeepestAnywhere_AndTheEarlierFirstOnATie()
    {
        var a = await _db.AddInstanceAsync();
        var b = await _db.AddInstanceAsync(ownerId: "user-owner-2");
        b.Name = "Second Realm";
        var early = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        _db.PlayerDelves.AddRange(
            new PlayerDelve { GameInstanceId = a.Id, UserId = TestIds.Player, Deepest = 4, DeepestAt = early },
            new PlayerDelve { GameInstanceId = b.Id, UserId = TestIds.Player, Deepest = 12, DeepestAt = early.AddHours(5) },
            new PlayerDelve { GameInstanceId = a.Id, UserId = TestIds.Rival, Deepest = 12, DeepestAt = early.AddHours(1) });
        await _db.SaveChangesAsync();

        var page = await Boards.DelversAsync(TestIds.Player);

        Assert.Equal(2, page.Total);
        Assert.Equal(TestIds.Rival, page.Rows[0].UserId);
        Assert.Equal(1, page.Rows[0].Rank);
        Assert.Equal(TestIds.Player, page.Rows[1].UserId);
        Assert.Equal(2, page.Rows[1].Rank);
        Assert.Equal(12, page.Me!.Value);
        Assert.Equal(b.Name, page.Me.RealmName);
    }

    [Fact]
    public async Task TheDelversAllTime_TakesTheDeepestOfEverySeason_AndTheSeasonViewOnlyThisOne()
    {
        var a = await _db.AddInstanceAsync();
        var now = new DateTime(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc);
        // The player went to 34 last season; this season only to 8. The rival: 12 now, never deeper before.
        _db.PlayerDelves.AddRange(
            new PlayerDelve { GameInstanceId = a.Id, UserId = TestIds.Player, Deepest = 8, DeepestAt = now },
            new PlayerDelve { GameInstanceId = a.Id, UserId = TestIds.Rival, Deepest = 12, DeepestAt = now });
        _db.SeasonResults.AddRange(
            new SeasonResult { GameInstanceId = a.Id, UserId = TestIds.Player, SeasonNumber = 1, DelveDepth = 34,
                RealmName = "Old Realm", SeasonEndedAt = now.AddDays(-10) },
            new SeasonResult { GameInstanceId = a.Id, UserId = TestIds.Rival, SeasonNumber = 1, DelveDepth = 5,
                RealmName = "Old Realm", SeasonEndedAt = now.AddDays(-10) },
            // Someone who delved only in a past season, and a season with no delve at all.
            new SeasonResult { GameInstanceId = a.Id, UserId = "user-ghost", SeasonNumber = 1, DelveDepth = 20,
                RealmName = "Old Realm", SeasonEndedAt = now.AddDays(-10) },
            new SeasonResult { GameInstanceId = a.Id, UserId = "user-idle", SeasonNumber = 1, DelveDepth = 0,
                RealmName = "Old Realm", SeasonEndedAt = now.AddDays(-10) });
        await _db.SaveChangesAsync();

        var season = await Boards.DelversAsync(TestIds.Player);
        Assert.Equal(new[] { TestIds.Rival, TestIds.Player }, season.Rows.Select(r => r.UserId));
        Assert.All(season.Rows, r => Assert.Null(r.Detail));

        var ever = await Boards.DelversAsync(TestIds.Player, allTime: true);
        Assert.Equal(3, ever.Total);
        Assert.Equal(new[] { TestIds.Player, "user-ghost", TestIds.Rival }, ever.Rows.Select(r => r.UserId));
        Assert.Equal(34, ever.Me!.Value);
        Assert.Equal("Old Realm", ever.Me.RealmName);
        Assert.Equal(LeaderboardService.DelversPastSeason, ever.Me.Detail);
        // The rival's best is this season's 12, not last season's 5.
        Assert.Equal(12, ever.Rows[2].Value);
        Assert.Null(ever.Rows[2].Detail);
    }

    [Fact]
    public async Task TheSeasonsEnd_SendsEveryoneBackToTheGate_ButTheLandStaysOpen()
    {
        var (instance, _) = await SeedAsync();
        await Delve.DebugSetDeepestAsync(instance, TestIds.Player, 23);

        await DelveService.ResetRealmAsync(_db, instance);
        await _db.SaveChangesAsync();

        var state = await Delve.StateAsync(instance, TestIds.Player);
        Assert.Equal(0, state.Deepest);
        Assert.True(state.Unlocked);
    }
}
