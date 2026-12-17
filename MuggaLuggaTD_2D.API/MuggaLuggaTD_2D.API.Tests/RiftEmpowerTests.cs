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
/// Empowered Great Rift fights (Mike, 2026-12-12): Dark crystals spent going in buy tougher enemies, more pay and, from
/// level 5, the Heart's better chest. Paid on every entry and lost with the fight; handed back only when the rift is gone from the realm.
/// </summary>
public class RiftEmpowerTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeSessionLog _log = new();
    private readonly FakeHubContext _hub = new();
    private readonly FakeGameContent _content = new()
    {
        DroppableItems = new[] { new ItemTemplate { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon } }
    };
    private Guid _realm;
    private Guid _company;

    public void Dispose() => _db.Dispose();

    private MaterialWalletService Wallet => new(_db, _log, NullLogger<MaterialWalletService>.Instance);

    private WorldPveService Pve
    {
        get
        {
            var gold = new GoldService(_db, _log, NullLogger<GoldService>.Instance);
            var items = new ItemLedgerService(_db, _log, NullLogger<ItemLedgerService>.Instance);
            var rifts = new RiftService(_db, _content, items, _log, NullLogger<RiftService>.Instance, _hub, new RealmPresence());
            return new WorldPveService(_db, _content, Wallet, gold,
                new TavernService(_db, _content, Wallet, gold, _log, NullLogger<TavernService>.Instance),
                NullLogger<WorldPveService>.Instance, items, rifts: rifts);
        }
    }

    private async Task<Rift> RealmWithRiftAsync(RiftKind kind = RiftKind.Great)
    {
        _realm = (await _db.AddInstanceAsync()).Id;
        await _db.AddWorldAsync(_realm, TestWorld.Blob(
            TestWorld.Region("r1", 0, 0, LocationOwnership.Player, TestIds.Player, tier: 2, biome: BiomeType.Forest),
            TestWorld.Region("r2", 1, 0, tier: 4)));
        _db.Users.Add(new ApplicationUser { Id = TestIds.Player, UserName = TestIds.Player, DisplayName = TestIds.Player });
        await _db.AddPlayerSaveAsync(_realm, TestIds.Player, TestSave.ToJson(TestSave.Roster(TestSave.Character("hero"))));
        string region = kind == RiftKind.Great ? "r2" : "r1";
        var company = new PlayerParty
        {
            GameInstanceId = _realm, UserId = TestIds.Player, Name = "The Vanguard", State = CompanyState.Idle,
            CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { "hero" }), RegionId = region, SiteId = region + ":0",
        };
        _db.PlayerParties.Add(company);
        _company = company.Id;

        var now = DateTime.UtcNow;
        var rift = new Rift
        {
            GameInstanceId = _realm, SeasonNumber = 1, Kind = kind, EventNumber = 1, RegionId = region, Stage = RiftStage.Open,
            TargetUserId = kind == RiftKind.Lesser ? TestIds.Player : null,
            OmenAt = now.AddMinutes(-30), OpensAt = now.AddMinutes(-10), ClosesAt = now.AddHours(1),
            BreachMax = 1, Breach = 1,
        };
        _db.Rifts.Add(rift);
        await _db.SaveChangesAsync();
        // Its places are won in order: theirs are all open.
        if (kind == RiftKind.Great)
        {
            for (int i = 0; i < RiftRules.HeartIndex; i++)
                _db.PlayerSiteClears.Add(new PlayerSiteClear
                {
                    GameInstanceId = _realm, UserId = TestIds.Player, SiteId = RiftRules.SiteId(rift.Id.ToString(), i), LastClearedAt = now.AddHours(-2),
                });
            await _db.SaveChangesAsync();
        }
        return rift;
    }

    private Task GiveAsync(int minor, int major = 0, int perfect = 0) => Wallet.GrantAsync(_realm, TestIds.Player,
        new[] { (RiftEmpowerRules.MinorCrystal, minor), (RiftEmpowerRules.MajorCrystal, major), (RiftEmpowerRules.PerfectCrystal, perfect) }
            .Where(c => c.Item2 > 0).Select(c => new MaterialGrant { MaterialName = c.Item1, Quantity = c.Item2 }).ToList(), "test");

    private async Task<(int Minor, int Major, int Perfect)> HeldAsync()
    {
        var rows = await _db.PlayerMaterials.AsNoTracking().Where(m => m.UserId == TestIds.Player).ToListAsync();
        int Of(string name) => rows.Where(m => m.MaterialName == name).Sum(m => (int)m.Quantity);
        return (Of(RiftEmpowerRules.MinorCrystal), Of(RiftEmpowerRules.MajorCrystal), Of(RiftEmpowerRules.PerfectCrystal));
    }

    private Task<(PveOutcome Outcome, Guid RunId, RiftEncounterDto? Encounter)> BeginAsync(Rift rift, int index, int empower, string? key = null) =>
        Pve.BeginRiftAsync(_realm, TestIds.Player, new PveBeginRequest(RiftRules.SiteId(rift.Id.ToString(), index),
            SharedContract.Version, null, _company, empower, key));

    private async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimAsync(Guid runId, int kills = 0)
    {
        (await _db.PveRuns.SingleAsync(r => r.Id == runId)).StartedAt = DateTime.UtcNow.AddMinutes(-3);
        await _db.SaveChangesAsync();
        var (outcome, response, _) = await Pve.ClaimAsync(_realm, TestIds.Player, "p", new PveClaimRequest(runId, SharedContract.Version, KillCount: kills));
        return (outcome, response);
    }

    [Fact]
    public async Task AnEmpoweredWinTooFastToCount_HandsNoCrystalsBack()
    {
        var rift = await RealmWithRiftAsync();
        await GiveAsync(minor: 1);
        var (began, runId, _) = await BeginAsync(rift, 2, empower: 1);
        Assert.True(began.Succeeded, began.Message);
        (await _db.PveRuns.SingleAsync(r => r.Id == runId)).StartedAt = DateTime.UtcNow.AddSeconds(-30);
        await _db.SaveChangesAsync();

        var (outcome, _, _) = await Pve.ClaimAsync(_realm, TestIds.Player, "p", new PveClaimRequest(runId, SharedContract.Version));

        Assert.Equal(PveError.RunTooFast, outcome.Error);
        Assert.Equal((0, 0, 0), await HeldAsync());
    }

    // -----------------------------------------------------------------
    // The dial
    // -----------------------------------------------------------------

    [Theory]
    [InlineData(0, 0, 1.0, 1.0, 1.0)]
    [InlineData(1, 1, 1.2, 1.12, 1.1)]
    [InlineData(5, 15, 2.0, 1.6, 1.5)]
    [InlineData(10, 55, 3.0, 2.2, 2.0)]
    public void TheDial_IsTheOneMikeChose(int level, int cost, double health, double damage, double pay)
    {
        Assert.Equal(cost, RiftEmpowerRules.Cost(level));
        Assert.Equal(health, RiftEmpowerRules.HealthFactor(level), 6);
        Assert.Equal(damage, RiftEmpowerRules.DamageFactor(level), 6);
        Assert.Equal(pay, RiftEmpowerRules.PayFactor(level), 6);
        Assert.Equal(level / 2, RiftEmpowerRules.Shards(level));
        Assert.Equal(RiftRules.Boosted(1000), RiftEmpowerRules.Paid(1000, 0));
    }

    [Fact]
    public void EachLevel_CostsMoreThanTheLast()
    {
        for (int n = 1; n <= RiftEmpowerRules.MaxLevel; n++)
            Assert.Equal(n, RiftEmpowerRules.Cost(n) - RiftEmpowerRules.Cost(n - 1));
    }

    [Theory]
    // level, held (minor, major, perfect) -> paid
    [InlineData(5, 20, 5, 2, 15, 0, 0)]    // exact three ways: the small ones go first
    [InlineData(5, 3, 3, 2, 3, 3, 0)]
    [InlineData(5, 0, 1, 1, 0, 0, 1)]
    [InlineData(3, 1, 0, 1, 0, 0, 1)]      // only a Perfect covers it, at a waste
    [InlineData(3, 1, 2, 1, 0, 2, 0)]      // two Majors waste 2; a Perfect would waste 9
    [InlineData(10, 2, 2, 3, 2, 2, 3)]
    public void APayment_WastesLeast_ThenKeepsTheBetterCrystals(int level, int minor, int major, int perfect, int payMinor, int payMajor, int payPerfect)
    {
        var paid = RiftEmpowerRules.Payment(level, minor, major, perfect)!;
        int Of(string name) => paid.Where(p => p.MaterialName == name).Sum(p => p.Quantity);
        Assert.Equal((payMinor, payMajor, payPerfect),
            (Of(RiftEmpowerRules.MinorCrystal), Of(RiftEmpowerRules.MajorCrystal), Of(RiftEmpowerRules.PerfectCrystal)));
        Assert.Null(RiftEmpowerRules.WhyShort(level, minor, major, perfect));
    }

    [Fact]
    public void APayment_IsFoundExactlyWhenTheyHoldEnough()
    {
        for (int level = 0; level <= RiftEmpowerRules.MaxLevel; level++)
            for (int minor = 0; minor < 8; minor++)
                for (int major = 0; major < 6; major++)
                    for (int perfect = 0; perfect < 5; perfect++)
                        Assert.Equal(RiftEmpowerRules.Power(minor, major, perfect) >= RiftEmpowerRules.Cost(level),
                            RiftEmpowerRules.Payment(level, minor, major, perfect) != null);
    }

    [Fact]
    public void EachLevel_IsATenthOfAChanceAtOneMorePiece_AndAShardEveryTwo()
    {
        int atThree = 0;
        for (int seed = 0; seed < 2000; seed++)
        {
            var all = RiftLoot.RollEmpowered(30, 60, _content.DroppableItems, new Random(seed));
            Assert.All(all, d => Assert.InRange(d.Kill, 1, 59));
            var full = RunDropPlan.AtEmpower(all, 10);
            Assert.Equal((1, 5), (full.Count(d => d.Item != null), full.Count(d => d.Material == RiftLoot.ShardName)));
            Assert.Empty(RunDropPlan.AtEmpower(all, 0));
            var three = RunDropPlan.AtEmpower(all, 3);
            Assert.Equal(1, three.Count(d => d.Material != null));
            atThree += three.Count(d => d.Item != null);
        }
        Assert.InRange(atThree / 2000.0, 0.26, 0.34);
    }

    // -----------------------------------------------------------------
    // Going in
    // -----------------------------------------------------------------

    [Fact]
    public async Task GoingIn_SpendsTheCrystals_AndTellsTheFight()
    {
        var rift = await RealmWithRiftAsync();
        await GiveAsync(2, 2, 3);

        var (outcome, runId, encounter) = await BeginAsync(rift, 2, 5);

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(5, encounter!.Empower);
        Assert.Equal(RiftRules.SiteLevel(RiftKind.Great, 4, 2), encounter.Level);   // harder by its own factors, not its level
        Assert.Equal((2, 2, 2), await HeldAsync());
        Assert.Equal(5, (await _db.PveRuns.AsNoTracking().SingleAsync(r => r.Id == runId)).RiftEmpower);
    }

    [Fact]
    public async Task WithTooFewCrystals_OrALevelThatIsNotThere_NothingOpensAndNothingIsSpent()
    {
        var rift = await RealmWithRiftAsync();
        await GiveAsync(5);

        var (plain, open, _) = await BeginAsync(rift, 0, 0);
        Assert.True(plain.Succeeded, plain.Message);
        foreach (var (level, error) in new[] { (3, PveError.NotEnoughMaterials), (11, PveError.NotPveTarget), (-1, PveError.NotPveTarget) })
        {
            var (refused, _, _) = await BeginAsync(rift, 0, level);
            Assert.Equal(error, refused.Error);
        }
        Assert.Equal((5, 0, 0), await HeldAsync());
        Assert.Equal(open, (await _db.PveRuns.AsNoTracking().SingleAsync()).Id);   // and the fight already open still stands
    }

    [Fact]
    public async Task ALesserRift_CannotBeEmpowered()
    {
        var rift = await RealmWithRiftAsync(RiftKind.Lesser);
        await GiveAsync(50);
        var (refused, _, _) = await BeginAsync(rift, 0, 1);
        Assert.Equal(PveError.NotPveTarget, refused.Error);
        Assert.Equal((50, 0, 0), await HeldAsync());
    }

    [Fact]
    public async Task ARestingSite_TakesNoCrystals()
    {
        var rift = await RealmWithRiftAsync();
        await GiveAsync(10);
        var (_, run, _) = await BeginAsync(rift, 0, 1);
        Assert.True((await ClaimAsync(run)).Outcome.Succeeded);
        var (resting, _, _) = await BeginAsync(rift, 0, 1);
        Assert.Equal(PveError.SiteLocked, resting.Error);
        Assert.Equal((9, 0, 0), await HeldAsync());
    }

    [Fact]
    public async Task StartingAgain_PaysAgain_ButNeverReRollsWhatItDrops()
    {
        var rift = await RealmWithRiftAsync();
        TestDrops.Droppable(_content);
        await GiveAsync(100);

        var (_, first, _) = await BeginAsync(rift, 1, 4);
        string stored = (await _db.PveRuns.AsNoTracking().SingleAsync(r => r.Id == first)).DropsJson!;
        var atFour = (await Pve.DropsOfAsync(first))!;
        Assert.DoesNotContain(atFour, d => d.Empower > 4);

        // Plain in between: turning the dial down and up shows nothing new.
        var (_, plain, _) = await BeginAsync(rift, 1, 0);
        Assert.DoesNotContain((await Pve.DropsOfAsync(plain))!, d => d.Empower > 0);
        var (_, again, _) = await BeginAsync(rift, 1, 4);

        Assert.Equal(stored, (await _db.PveRuns.AsNoTracking().SingleAsync(r => r.Id == again)).DropsJson);
        Assert.Equal((80, 0, 0), await HeldAsync());   // ten, twice
        Assert.Equal(again, (await _db.PveRuns.AsNoTracking().SingleAsync()).Id);
    }

    [Fact]
    public async Task TheSameAttemptSentTwice_PaysOnce()
    {
        var rift = await RealmWithRiftAsync();
        await GiveAsync(20);

        var (_, first, _) = await BeginAsync(rift, 0, 3, "try-1");
        var (resent, second, encounter) = await BeginAsync(rift, 0, 3, "try-1");   // its answer never arrived
        Assert.True(resent.Succeeded, resent.Message);
        Assert.Equal((first, 3), (second, encounter!.Empower));
        Assert.Equal((14, 0, 0), await HeldAsync());

        var (_, third, _) = await BeginAsync(rift, 0, 3, "try-2");
        Assert.NotEqual(first, third);
        Assert.Equal((8, 0, 0), await HeldAsync());

        // Even if the rift closed before they asked again: the paid run is theirs to finish.
        (await _db.Rifts.SingleAsync()).Stage = RiftStage.Erupted;
        await _db.SaveChangesAsync();
        var (late, same, _) = await BeginAsync(rift, 0, 3, "try-2");
        Assert.True(late.Succeeded, late.Message);
        Assert.Equal(third, same);
        Assert.Equal(PveError.NotPveTarget, (await BeginAsync(rift, 0, 3, "try-3")).Outcome.Error);
        Assert.Equal((8, 0, 0), await HeldAsync());
    }

    [Fact]
    public async Task ASiteSpelledAnotherWay_IsTheSameSite()
    {
        var rift = await RealmWithRiftAsync();
        Task<(PveOutcome Outcome, Guid RunId, RiftEncounterDto? Encounter)> Begin(string site) =>
            Pve.BeginRiftAsync(_realm, TestIds.Player, new PveBeginRequest(site, SharedContract.Version, null, _company));

        // One run between them all, under the site's own id.
        var spellings = new[] { $"rift:{rift.Id}:0", $"rift:{rift.Id.ToString().ToUpperInvariant()}:0", $"rift:{rift.Id}:00", $"rift:{rift.Id:N}:+0" };
        Guid last = Guid.Empty;
        foreach (var site in spellings)
        {
            var (outcome, run, _) = await Begin(site);
            Assert.True(outcome.Succeeded, outcome.Message);
            last = run;
        }
        var open = await _db.PveRuns.AsNoTracking().SingleAsync();
        Assert.Equal((last, RiftRules.SiteId(rift.Id.ToString(), 0)), (open.Id, open.LocationId));

        // And one rest.
        Assert.True((await ClaimAsync(last)).Outcome.Succeeded);
        foreach (var site in spellings)
            Assert.Equal(PveError.SiteLocked, (await Begin(site)).Outcome.Error);
    }

    // -----------------------------------------------------------------
    // Winning, and not
    // -----------------------------------------------------------------

    [Fact]
    public async Task AHeartWonAtTen_PaysMore_AndItsChestIsLegendary()
    {
        var rift = await RealmWithRiftAsync();
        await _db.CountExperienceAsync(_realm);
        await GiveAsync(0, 0, 4);
        var (_, run, _) = await BeginAsync(rift, 2, 10);
        await TestDrops.PlanAsync(_db, run, TestDrops.Stuff(1), TestDrops.Stuff(1));
        var preview = await Pve.PayOfAsync(_realm, RiftRules.SiteId(rift.Id.ToString(), 2),
            WorldPveService.EncounterOf(rift, 2, TestWorld.Region("r2", 1, 0, tier: 4)) with { Empower = 10 }, null, null, null, null);

        var (outcome, won) = await ClaimAsync(run, kills: 1);

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal((true, ItemRarityTypes.Legendary, 10), (won!.Rift!.SealedByMe, won.Rift.Chest, won.Rift.Empower));
        Assert.Equal(ItemRarityTypes.Legendary, (await _db.RiftContributions.AsNoTracking().SingleAsync()).ChestRarity);
        var plain = RunRewardCalculator.Calculate(RiftRules.SiteLevel(RiftKind.Great, 4, 2), RiftRules.SiteTier(RiftKind.Great, 4, 2),
            _content.RunTuning, null, new Random(1), site: RiftRules.SiteType);
        Assert.Equal(RiftEmpowerRules.Paid(plain.Experience, 10), won.Experience);
        Assert.Equal(won.Experience, (await _db.PlayerGold.AsNoTracking().SingleAsync(g => g.GameInstanceId == _realm && g.UserId == TestIds.Player)).ExperienceEarned);
        Assert.Equal(RiftEmpowerRules.Paid(plain.Gold, 10), won.Gold);
        Assert.Equal((won.Experience, won.Gold), (preview!.Experience, preview.Gold));
        Assert.Equal((int)RiftEmpowerRules.Paid(2, 10), Assert.Single(won.Materials!).Quantity);
        Assert.Equal((0, 0, 0), await HeldAsync());
    }

    [Fact]
    public async Task GivingUp_LosesTheCrystals_AndSealsNothing()
    {
        var rift = await RealmWithRiftAsync();
        await GiveAsync(10);
        var (_, run, _) = await BeginAsync(rift, 2, 4);
        var (gaveUp, _) = await Pve.AbandonAsync(_realm, TestIds.Player, new PveAbandonRequest(run, SharedContract.Version));
        Assert.True(gaveUp.Succeeded, gaveUp.Message);
        Assert.Equal((0, 0, 0), await HeldAsync());
        Assert.Null((await _db.Rifts.AsNoTracking().SingleAsync()).SealedAt);
        Assert.Empty(await _db.RiftContributions.AsNoTracking().ToListAsync());
        Assert.Equal(PveError.RunAlreadyClaimed, (await ClaimAsync(run)).Outcome.Error);
    }

    [Theory]
    [InlineData(RiftStage.Erupted)]
    [InlineData(RiftStage.Sealed)]
    public async Task ARiftThatClosedMidFight_StillPaysTheEmpoweredWin(RiftStage closed)
    {
        var rift = await RealmWithRiftAsync();
        await GiveAsync(1, 1, 1);
        var (_, run, _) = await BeginAsync(rift, 0, 5);
        await TestDrops.PlanAsync(_db, run,
            new RunDrop { Kill = 1, Material = RiftLoot.ShardName, Quantity = 1, Empower = 2 },
            new RunDrop { Kill = 1, Item = TestDrops.Gear(1, "extra").Item, Quantity = 1, Empower = 3 });
        (await _db.Rifts.SingleAsync()).Stage = closed;
        await _db.SaveChangesAsync();

        var (outcome, won) = await ClaimAsync(run, kills: 1);

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal((true, 5, false), (won!.Rift!.Late, won.Rift.Empower, won.Rift.SealedByMe));
        var plain = RunRewardCalculator.Calculate(RiftRules.SiteLevel(RiftKind.Great, 4, 0), RiftRules.SiteTier(RiftKind.Great, 4, 0),
            _content.RunTuning, null, new Random(1), site: RiftRules.SiteType);
        Assert.Equal((RiftEmpowerRules.Paid(plain.Experience, 5), RiftEmpowerRules.Paid(plain.Gold, 5)), (won.Experience, won.Gold));
        Assert.Single(won.Items);
        Assert.Contains(won.Materials!, m => m.MaterialName == RiftLoot.ShardName);
        // The crystals bought it: they stay spent, the rift stays as it ended, and its Breach gives no chest.
        Assert.Equal((1, 1, 0), await HeldAsync());
        Assert.Equal(closed, (await _db.Rifts.AsNoTracking().SingleAsync()).Stage);
        Assert.Null((await _db.RiftContributions.AsNoTracking().SingleAsync()).ChestRarity);
        Assert.Equal(PveError.RunAlreadyClaimed, (await ClaimAsync(run)).Outcome.Error);
    }

    [Fact]
    public async Task ARiftThatIsGone_HandsTheCrystalsBack_Once()
    {
        var rift = await RealmWithRiftAsync();
        await GiveAsync(1, 1, 1);
        var (_, run, _) = await BeginAsync(rift, 0, 5);
        Assert.Equal((1, 1, 0), await HeldAsync());
        _db.Rifts.Remove(await _db.Rifts.SingleAsync());
        await _db.SaveChangesAsync();

        Assert.False((await ClaimAsync(run, kills: 1)).Outcome.Succeeded);
        Assert.Equal((1, 1, 1), await HeldAsync());

        Assert.Equal(PveError.RunAlreadyClaimed, (await ClaimAsync(run)).Outcome.Error);
        Assert.Equal((1, 1, 1), await HeldAsync());
    }
}
