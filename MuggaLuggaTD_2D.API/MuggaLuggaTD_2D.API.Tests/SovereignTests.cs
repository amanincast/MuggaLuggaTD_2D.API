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

/// <summary>The Sovereign Beyond's rules (design riftborn-world §9, Unity repo; next-direction #22).</summary>
public class SovereignRulesTests
{
    private static readonly DateTime Noon = new(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ItsSite_IsNoPlaceOfTheGateNorOfARoad()
    {
        Assert.Equal("world:riftborn:sovereign", SovereignRules.SiteId);
        Assert.True(SovereignRules.IsSite(SovereignRules.SiteId));
        Assert.False(RiftbornWorldRules.IsGateSite(SovereignRules.SiteId));
        Assert.False(RiftbornWorldRules.IsRoadPlace(SovereignRules.SiteId));
        Assert.False(DelveRules.IsSiteId(SovereignRules.SiteId));
        Assert.True(OtherWorldRules.IsOtherWorld(SovereignRules.SiteId));
        foreach (var other in new[] { null, "", "world:riftborn", "world:riftborn:1", RiftbornWorldRules.PlaceId(1, 6, 0) })
            Assert.False(SovereignRules.IsSite(other));
        Assert.Equal("sovereign", BossFightRecordService.FightKindOf(SovereignRules.SiteId));
    }

    [Theory]
    [InlineData(0, 135_000)]
    [InlineData(1, 135_000)]
    [InlineData(4, 540_000)]
    [InlineData(10, 1_350_000)]
    public void ThePool_IsThreeGoodAttemptsForEachPlayerInTheRealm(int players, long pool) => Assert.Equal(pool, SovereignRules.Pool(players));

    /// <summary>One finisher among ten must be able to bring it down before the week is out, and no honest blow may be cut.</summary>
    [Fact]
    public void TheCaps_LeaveRoomForALoneFinisher_AndForAStrongParty()
    {
        Assert.True(SovereignRules.MostByPlayer() >= SovereignRules.Pool(10));
        Assert.True(SovereignRules.MostBy(112) >= 209_000);   // the bench's best party, in GodLike gear (design §7.2)
    }

    [Theory]
    [InlineData(100, 1)]
    [InlineData(67, 1)]
    [InlineData(66, 2)]
    [InlineData(34, 2)]
    [InlineData(33, 3)]
    [InlineData(1, 3)]
    public void WhatItDoes_GoesByTheRealmsPool(long left, int phase) => Assert.Equal(phase, SovereignRules.Phase(100, left));

    [Fact]
    public void Attempts_AreThree_ForEightHoursFromTheFirst()
    {
        Assert.Equal((3, (DateTime?)null), SovereignRules.Attempts(Array.Empty<DateTime>(), Noon));
        var three = new[] { Noon, Noon.AddHours(1), Noon.AddHours(7) };
        Assert.Equal((2, (DateTime?)Noon.AddHours(8)), SovereignRules.Attempts(three.Take(1), Noon.AddHours(1)));
        Assert.Equal((0, (DateTime?)Noon.AddHours(8)), SovereignRules.Attempts(three, Noon.AddHours(7.9)));
        Assert.Equal((3, (DateTime?)null), SovereignRules.Attempts(three, Noon.AddHours(8)));
        // Unused ones don't add up, and the next window starts with its own first.
        Assert.Equal((2, (DateTime?)Noon.AddHours(38)), SovereignRules.Attempts(three.Append(Noon.AddHours(30)), Noon.AddHours(31)));
    }

    [Fact]
    public void OneAttempt_CountsForFiveGoodOnes_AndLessIfShort()
    {
        Assert.Equal(0, SovereignRules.MostBy(-5));
        Assert.Equal(5 * SovereignRules.GoodAttempt / 3, SovereignRules.MostBy(30));
        Assert.Equal(5 * SovereignRules.GoodAttempt, SovereignRules.MostBy(90));
        Assert.Equal(5 * SovereignRules.GoodAttempt, SovereignRules.MostBy(9000));
        Assert.Equal(60 * SovereignRules.GoodAttempt, SovereignRules.MostByPlayer());
    }

    [Fact]
    public void AWeekStanding_CutsWhatIsLeft_ToWhatTheFinishersCouldDo_AndKeepsWhatWasTaken()
    {
        long pool = SovereignRules.Pool(10), left = SovereignRules.Pool(9);
        var (after, kept) = SovereignRules.AfterAWeek(pool, left, 2);
        Assert.Equal(SovereignRules.Pool(2), kept);
        Assert.Equal(pool - left, after - kept);
        Assert.Equal((pool, left), SovereignRules.AfterAWeek(pool, left, 9));
        Assert.Equal(SovereignRules.Pool(1), SovereignRules.AfterAWeek(pool, left, 0).Left);
    }

    [Fact]
    public void ThePoolShrinks_ButWhatWasTakenStaysTaken_AndItNeverFallsByItself()
    {
        long five = SovereignRules.Pool(5), four = SovereignRules.Pool(4);
        Assert.Equal((four, four), SovereignRules.Shrunk(five, five, 4));
        Assert.Equal((four, four - 1000), SovereignRules.Shrunk(five, five - 1000, 4));
        Assert.Equal((five, five), SovereignRules.Shrunk(five, five, 6));
        Assert.Equal((four, 1), SovereignRules.Shrunk(five, 10, 4));
    }

    [Fact]
    public void EachWaking_IsAFifthHealthierAndHitsHarder()
    {
        var first = SovereignRules.StrengthOf(1);
        var third = SovereignRules.StrengthOf(3);
        Assert.Equal(40, first.Level);
        Assert.Equal(first.HealthFactor + 0.4, third.HealthFactor, 6);
        Assert.Equal(first.DamageFactor + 0.24, third.DamageFactor, 6);
        Assert.Equal(1, SovereignRules.BlowCounts(1), 6);
        Assert.Equal(first.HealthFactor / third.HealthFactor, SovereignRules.BlowCounts(3), 6);
    }

    [Fact]
    public void ItWakesAgainInAWeek_ButNotInASeasonsLastTwoDays()
    {
        Assert.Equal(Noon.AddDays(7), SovereignRules.NextDay(Noon, 0));
        Assert.Equal(Noon.AddDays(21), SovereignRules.NextDay(Noon, 2));
        Assert.True(SovereignRules.MayWake(Noon, Noon.AddDays(2)));
        Assert.False(SovereignRules.MayWake(Noon.AddSeconds(1), Noon.AddDays(2)));
    }

    [Fact]
    public void WhatItPays_GoesByThePart()
    {
        Assert.Equal(0, SovereignRules.Shards(0));
        Assert.Equal(1, SovereignRules.Shards(SovereignRules.GoodAttempt / 10));
        Assert.Equal(3, SovereignRules.Shards(SovereignRules.GoodAttempt));
        Assert.Equal(9, SovereignRules.Shards(100 * SovereignRules.GoodAttempt));
        Assert.Equal(300, SovereignRules.Points(5 * SovereignRules.FairShare));
        Assert.Equal(150, SovereignRules.Points(SovereignRules.FairShare / 2));
        Assert.Null(SovereignRules.ChestRarity(0));
        Assert.Equal(ItemRarityTypes.Magic, SovereignRules.ChestRarity(1));
        Assert.Equal(ItemRarityTypes.Riftforged, SovereignRules.ChestRarity(SovereignRules.FairShare));
    }

    [Fact]
    public void TheLegArmour_IsCertainOnce_ForHalfAGoodAttempt_ThenAQuarterOfTheTime()
    {
        long half = SovereignRules.GoodAttempt / 2;
        Assert.True(SovereignRules.HoldsInfluence(half, false, 0.99));
        Assert.False(SovereignRules.HoldsInfluence(half - 1, false, 0));
        Assert.True(SovereignRules.HoldsInfluence(half, true, 0.24));
        Assert.False(SovereignRules.HoldsInfluence(half, true, 0.25));

        var legs = new[] { new ItemTemplate { ItemName = "Greaves", ItemType = ItemTypes.LegArmor } };
        for (int i = 0; i < 20; i++)
        {
            var piece = SovereignRules.Piece(legs, new Random(i));
            Assert.Equal(BossInfluenceRules.LongVigil, piece.BossInfluence);
            Assert.Equal(ItemTypes.LegArmor, piece.ItemType);
            Assert.True(piece.Rarity >= ItemRarityTypes.Riftforged);
            Assert.True((int)piece.PowerTier >= SovereignRules.LowestGearTier);
        }
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(3.9, 0)]
    [InlineData(4, 0.01)]
    [InlineData(60, 0.15)]
    [InlineData(500, 0.30)]
    public void TheLongVigil_GrowsWithTheFight(float seconds, float bonus) =>
        Assert.Equal(bonus, BossInfluenceRules.VigilBonus(seconds), 4);
}

/// <summary>
/// The Sovereign's Echo in a realm (design riftborn-world §9, Unity repo; next-direction #22): when it wakes, what an attempt is, how far a
/// report is believed, its fall, its weeks, and what the season's end and a leaver do to it.
/// </summary>
public partial class SovereignTests : IDisposable
{
    private const long Good = SovereignRules.GoodAttempt;

    private const string Hero = "hero", Third = "third-player";

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeSessionLog _log = new();
    private readonly FakeHubContext _hub = new();
    private readonly FakeGameContent _content = new()
    {
        DroppableItems = new[]
        {
            new ItemTemplate { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon },
            new ItemTemplate { ItemName = "Greaves", ItemType = ItemTypes.LegArmor },
        }
    };
    private DateTime _now = DateTime.UtcNow;
    private SovereignSettings _settings = new();
    private LevelCapSettings _levelCap = new();
    private Guid _realm;
    private readonly Dictionary<string, Guid> _companies = new();

    public void Dispose() => _db.Dispose();

    private ItemLedgerService Items => new(_db, _log, NullLogger<ItemLedgerService>.Instance);
    private GoldService Gold => new(_db, _log, NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet => new(_db, _log, NullLogger<MaterialWalletService>.Instance);
    private LetterService Letters => new(_db, _hub, NullLogger<LetterService>.Instance, new FakeClock(_now));
    private SeasonScoreService Scores => new(_db, Gold, new WorldProvisioningService(_db, NullLogger<WorldProvisioningService>.Instance),
        _hub, _log, NullLogger<SeasonScoreService>.Instance);
    private SovereignService Sovereign => new(_db, _content, Items, Wallet, _log, _settings, letters: Letters,
        warLog: new WarLogService(_db, _hub, NullLogger<WarLogService>.Instance, new FakeClock(_now), Letters), scores: Scores, hub: _hub, levelCap: _levelCap)
    {
        Clock = () => _now,
    };
    private WorldPveService Pve => new(_db, _content, Wallet, Gold, new TavernService(_db, _content, Wallet, Gold, _log, NullLogger<TavernService>.Instance),
        NullLogger<WorldPveService>.Instance, Items, hub: _hub, sovereign: Sovereign);

    /// <summary>A realm five days into its season, with three members whose companies stand beyond the gate.</summary>
    private async Task RealmAsync(double daysLeft = 23)
    {
        var instance = await _db.AddInstanceAsync();
        _realm = instance.Id;
        instance.SeasonStartedAt = _now.AddDays(daysLeft - instance.SeasonLengthDays);
        await _db.AddWorldAsync(_realm, TestWorld.Blob(TestWorld.OwnedBy(TestIds.Player, "r1"), TestWorld.OwnedBy(TestIds.Rival, "r4")));
        foreach (var user in new[] { TestIds.Player, TestIds.Rival, Third })
        {
            _db.Users.Add(new ApplicationUser { Id = user, UserName = user, DisplayName = user });
            await _db.AddPlayerSaveAsync(_realm, user, TestSave.ToJson(TestSave.Roster(TestSave.Character(Hero))));
            var company = new PlayerParty
            {
                GameInstanceId = _realm, UserId = user, Name = "The Vanguard", State = CompanyState.Abroad, WorldId = "riftborn",
                CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { Hero }),
            };
            _db.PlayerParties.Add(company);
            _companies[user] = company.Id;
        }
        await _db.SaveChangesAsync();
    }

    /// <summary>
    /// The player frees the last region of their road, or only passes the trial. The realm's first to finish has felled the Sovereign too,
    /// long enough ago for its Echo to wake at <paramref name="at"/> (now, if not said), unless not <paramref name="felled"/>.
    /// </summary>
    private async Task FinishAsync(string user, DateTime? at = null, bool road = true, bool felled = true)
    {
        if (road && felled && !await _db.LordFalls.AnyAsync())
            _db.LordFalls.Add(new LordFall
            {
                GameInstanceId = _realm, SeasonNumber = 1, World = "riftborn", UserId = user, FellAt = (at ?? _now) - SovereignRules.LiesFor,
            });
        var traveller = new RiftbornTraveller
        {
            GameInstanceId = _realm, SeasonNumber = 1, UserId = user, GateWon = (1 << RiftbornWorldRules.GatePlaces) - 1, Road = road ? 1 : 0,
        };
        _db.RiftbornTravellers.Add(traveller);
        if (road)
            _db.RiftbornRegions.Add(new RiftbornRegion { TravellerId = traveller.Id, Region = RiftbornWorldRules.RegionsPerRoad, FirstFreedAt = at ?? _now });
        await _db.SaveChangesAsync();
    }

    private PveBeginRequest Ask(string user, string? key = null) =>
        new(SovereignRules.SiteId, SharedContract.Version, null, _companies[user], AttemptKey: key);

    private async Task<Guid> BeginAsync(string user = TestIds.Player, string? key = null)
    {
        var (outcome, run, encounter) = await Pve.BeginSovereignAsync(_realm, user, Ask(user, key));
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.NotNull(encounter!.Sovereign);
        return run;
    }

    private async Task<SovereignReportResponse> ReportAsync(Guid run, long total, bool final = false, string user = TestIds.Player)
    {
        var (error, response) = await Sovereign.ReportAsync(_realm, user, run, total, final);
        Assert.Equal(SovereignError.None, error);
        return response!;
    }

    /// <summary>One whole attempt of two minutes that does <paramref name="total"/>.</summary>
    private async Task<SovereignReportResponse> FightAsync(long total, string user = TestIds.Player)
    {
        var run = await BeginAsync(user);
        _now = _now.AddMinutes(2);
        return await ReportAsync(run, total, final: true, user);
    }

    private Task<RiftbornSovereignDto> SeenAsync(string user = TestIds.Player) => Sovereign.ViewAsync(_realm, user);

    private async Task LeftAsync(long left)
    {
        var waking = await _db.RiftbornWakings.OrderByDescending(w => w.Number).FirstAsync();
        waking.Left = left;
        await _db.SaveChangesAsync();
    }

    private async Task<long> ShardsAsync(string user = TestIds.Player) =>
        (await Wallet.ReadAsync(_realm, user)).FirstOrDefault(m => m.MaterialName == RiftLoot.ShardName)?.Quantity ?? 0;

    // -----------------------------------------------------------------
    // Waking
    // -----------------------------------------------------------------

    [Fact]
    public async Task ItSleeps_UntilTheSovereignIsFelled_ThenWakesForTheWholeRealm_StampedWithWhenThatWas()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Rival, felled: false);   // a finished road wakes nothing by itself
        Assert.Equal(0, (await SeenAsync()).Number);
        Assert.Empty(_db.RiftbornWakings);

        var at = _now.AddHours(-3);
        await FinishAsync(TestIds.Player, at);
        var seen = await SeenAsync(Third);
        Assert.Equal((1, SovereignRules.Pool(3), SovereignRules.Pool(3)), (seen.Number, seen.Pool, seen.Left));   // the realm, not who may fight
        Assert.Equal(at, seen.WokeAt);
        Assert.Equal(at.AddDays(7), seen.NextAt);
        Assert.False(seen.Mine.MayFight);
        Assert.True((await SeenAsync()).Mine.MayFight);

        var letters = await _db.Letters.Where(l => l.Kind == nameof(LetterKind.SovereignWoke)).ToListAsync();
        Assert.Equal(3, letters.Count);
        Assert.All(letters, l => Assert.Equal(TestIds.Player, l.ActorName));
        Assert.Equal(nameof(WarLogKind.SovereignWoke), (await _db.WarLog.SingleAsync()).Kind);
        Assert.Contains(SovereignService.ChangedEvent, _hub.MethodsSentTo(_realm));
    }

    /// <summary>The Sovereign's own fall does that (worlds-story §4.4), but one felled before the setting was on has only this left to lift it.</summary>
    [Theory]
    [InlineData(false, 30)]
    [InlineData(true, 35)]
    public async Task ItsFall_LiftsACapTheSovereignsOwnLeft(bool lifts, long cap)
    {
        _levelCap = new LevelCapSettings(lifts);
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        await SeenAsync();
        await LeftAsync(1);
        Assert.NotNull((await FightAsync(5000)).FellAt);
        Assert.Equal(cap, await RealmLevels.CapAsync(_db, _realm));
    }

    [Fact]
    public async Task ThePool_CountsEveryoneInTheRealm_SeenLatelyOrNot()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        var away = await _db.PlayerGameData.SingleAsync(p => p.UserId == Third);
        away.UpdatedAt = _now.AddDays(-4);
        await _db.SaveChangesAsync();
        Assert.Equal(SovereignRules.Pool(3), (await SeenAsync()).Pool);
    }

    [Fact]
    public async Task ItDoesNotWake_InASeasonsLastTwoDays()
    {
        await RealmAsync(daysLeft: 1.9);
        await FinishAsync(TestIds.Player);
        Assert.Equal(0, (await SeenAsync()).Number);
        var (outcome, _, _) = await Pve.BeginSovereignAsync(_realm, TestIds.Player, Ask(TestIds.Player));
        Assert.Contains("sleeps", outcome.Message);
    }

    [Fact]
    public async Task OnlyAFinishedRoad_MayStandAgainstIt()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        await FinishAsync(TestIds.Rival, road: false);
        var (outcome, _, _) = await Pve.BeginSovereignAsync(_realm, TestIds.Rival, Ask(TestIds.Rival));
        Assert.Equal(PveError.NotPveTarget, outcome.Error);
        Assert.Empty(_db.RiftbornAttempts);
        Assert.Empty(_db.PveRuns);
    }

    // -----------------------------------------------------------------
    // Attempts
    // -----------------------------------------------------------------

    [Fact]
    public async Task TheFourthAttemptInEightHours_IsRefused()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        var first = _now;
        for (int i = 0; i < 3; i++) await FightAsync(1000);
        var (outcome, _, _) = await Pve.BeginSovereignAsync(_realm, TestIds.Player, Ask(TestIds.Player));
        Assert.False(outcome.Succeeded);
        Assert.Contains("spent", outcome.Message);
        var mine = (await SeenAsync()).Mine;
        Assert.Equal((0, (DateTime?)first.AddHours(8), 3000L, 3), (mine.AttemptsLeft, mine.AllAgainAt, mine.Amount, mine.Attempts));

        _now = first.AddHours(8);
        await BeginAsync();
        Assert.Equal(2, (await SeenAsync()).Mine.AttemptsLeft);
    }

    [Fact]
    public async Task ABeginSentAgain_IsTheSameAttempt_ButNeverOnceAReportIsIn()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        var run = await BeginAsync(key: "k1");
        Assert.Equal(run, await BeginAsync(key: "k1"));
        Assert.Equal(2, (await SeenAsync()).Mine.AttemptsLeft);

        _now = _now.AddSeconds(30);
        await ReportAsync(run, 0);
        var (outcome, _, _) = await Pve.BeginSovereignAsync(_realm, TestIds.Player, Ask(TestIds.Player, "k1"));
        Assert.Equal(PveError.RunAlreadyClaimed, outcome.Error);
        await ReportAsync(run, 500, final: true);
        (outcome, _, _) = await Pve.BeginSovereignAsync(_realm, TestIds.Player, Ask(TestIds.Player, "k1"));
        Assert.Equal(PveError.RunAlreadyClaimed, outcome.Error);
        Assert.Single(_db.RiftbornAttempts);
    }

    [Fact]
    public async Task TheEncounter_IsARiftFightAtTheCentre_AsStrongAsTheWaking()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        var (_, _, encounter) = await Pve.BeginSovereignAsync(_realm, TestIds.Player, Ask(TestIds.Player));
        Assert.Equal((SovereignRules.SiteId, RiftRules.HeartIndex, 40), (encounter!.SiteId, encounter.SiteIndex, encounter.Level));
        Assert.Equal(SovereignRules.Key(_realm.ToString(), 1, 1), encounter.Key);
        Assert.Equal(new SovereignEncounterDto(1, SovereignRules.Pool(3), SovereignRules.Pool(3)), encounter.Sovereign);
        Assert.Null(await Pve.PayOfAsync(_realm, SovereignRules.SiteId, encounter, null, null, null, null));
    }

    [Fact]
    public async Task AnAttempt_IsNeverClaimed_AndGivingItUpHurtsNobody()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        var run = await BeginAsync();
        _now = _now.AddSeconds(60);
        (await _db.PveRuns.SingleAsync()).StartedAt = DateTime.UtcNow.AddMinutes(-5);
        await _db.SaveChangesAsync();
        var (claim, response, _) = await Pve.ClaimAsync(_realm, TestIds.Player, null, new PveClaimRequest(run, SharedContract.Version));
        Assert.Equal(PveError.NotPveTarget, claim.Error);
        Assert.Null(response);

        await ReportAsync(run, Good);
        var (ended, bloodied) = await Pve.EndSovereignAsync(_realm, TestIds.Player, run);
        Assert.True(ended.Succeeded);
        Assert.Empty(bloodied!.Bloodied);
        Assert.Empty(_db.BloodiedCharacters);
        Assert.Equal(Good, (await SeenAsync()).Mine.Amount);
        Assert.Equal(3, await ShardsAsync());
    }

    // -----------------------------------------------------------------
    // Reports
    // -----------------------------------------------------------------

    [Fact]
    public async Task ARunningTotal_OnlyRises_AndTheSameReportTwiceAddsNothing()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        var run = await BeginAsync();
        _now = _now.AddSeconds(60);
        Assert.Equal(5000, (await ReportAsync(run, 5000)).Accepted);
        Assert.Equal(5000, (await ReportAsync(run, 5000)).Accepted);
        Assert.Equal(5000, (await ReportAsync(run, 100)).Accepted);
        Assert.Equal(5000, (await ReportAsync(run, -9)).Accepted);
        var last = await ReportAsync(run, Good, final: true);
        Assert.Equal((Good, true, 3, SovereignRules.Pool(3) - Good), (last.Accepted, last.Closed, last.Shards, last.Left));

        // Its answer was lost: the same again, and no more shards. Nor does anything after the end count.
        var again = await ReportAsync(run, 8 * Good / 3, final: true);
        Assert.Equal((Good, true, 3), (again.Accepted, again.Closed, again.Shards));
        Assert.Equal(3, await ShardsAsync());
        Assert.NotNull((await _db.PveRuns.SingleAsync()).ClaimedAt);
    }

    [Fact]
    public async Task AReportPastWhatAnAttemptCanDo_CountsForThat_AndIsLogged()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        var run = await BeginAsync();
        _now = _now.AddSeconds(30);
        Assert.Equal(5 * Good / 3, (await ReportAsync(run, long.MaxValue)).Accepted);
        _now = _now.AddMinutes(3);
        Assert.Equal(5 * Good, (await ReportAsync(run, long.MaxValue, final: true)).Accepted);
        Assert.Contains(_log.Lines, l => l.Category == "SOVEREIGN-CAP");
    }

    [Fact]
    public async Task WhenItWakesAgain_EveryoneHasAllTheirAttempts()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        for (int i = 0; i < 2; i++) await FightAsync(1000);
        await LeftAsync(1);
        Assert.NotNull((await FightAsync(1000)).FellAt);
        Assert.Equal(0, (await SeenAsync()).Mine.AttemptsLeft);

        Assert.True(SovereignRules.LiesFor > SovereignRules.Window);   // it lies longer than a spent window lasts
        _now = _now + SovereignRules.LiesFor;
        var seen = await SeenAsync();
        Assert.Equal((2, 3), (seen.Number, seen.Mine.AttemptsLeft));
    }

    [Theory]
    [InlineData(long.MinValue)]
    [InlineData(long.MinValue + 1)]
    [InlineData(-1)]
    public async Task ATotalBelowNothing_TakesNothing_AfterARealOne(long total)
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        var run = await BeginAsync();
        _now = _now.AddSeconds(30);
        long left = (await ReportAsync(run, 1000)).Left;
        var after = await ReportAsync(run, total);
        Assert.Equal((1000L, left), (after.Accepted, after.Left));
    }

    [Fact]
    public async Task ACap_IsLoggedWhenItIsMet_NotEachTimeItIsAskedAgain()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        var run = await BeginAsync();
        _now = _now.AddMinutes(3);
        for (int i = 0; i < 5; i++) await ReportAsync(run, long.MaxValue);
        Assert.Single(_log.Lines.Where(l => l.Category == "SOVEREIGN-CAP"));
    }

    [Fact]
    public async Task APlayersMost_InAWeek_IsKept_AndStartsAgainWithTheNext()
    {
        await RealmAsync();
        foreach (var user in new[] { TestIds.Player, TestIds.Rival, Third }) await FinishAsync(user);
        _settings = new SovereignSettings(MostShares: 2 / 3.0);   // two good attempts
        var woke = _now;
        await FightAsync(4 * Good / 3);
        var full = await FightAsync(4 * Good / 3);
        Assert.Equal((2 * Good / 3, 2 * Good, 2 * Good), (full.Accepted, full.Mine.WeekAmount, full.Mine.WeekMost));

        _now = woke.AddDays(7).AddMinutes(1);
        Assert.Equal(0, (await SeenAsync()).Mine.WeekAmount);
        var next = await FightAsync(4 * Good / 3);
        Assert.Equal((4 * Good / 3, 10 * Good / 3, 4 * Good / 3), (next.Accepted, next.Mine.Amount, next.Mine.WeekAmount));
    }

    [Fact]
    public async Task TheServerEndsAnAttemptItself_AfterEightMinutes_WithWhatItHas()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        var run = await BeginAsync();
        _now = _now.AddMinutes(1);
        await ReportAsync(run, 2 * Good / 3);
        _now = _now.AddMinutes(7);
        var late = await ReportAsync(run, 2 * Good, final: true);
        Assert.Equal((2 * Good / 3, true, 2), (late.Accepted, late.Closed, late.Shards));
        Assert.Equal(2, await ShardsAsync());
    }

    [Fact]
    public async Task AnotherPlayersAttempt_IsNotYoursToReport()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        var run = await BeginAsync();
        _now = _now.AddMinutes(1);
        Assert.Equal(SovereignError.NoSuchAttempt, (await Sovereign.ReportAsync(_realm, TestIds.Rival, run, 5, false)).Error);
        Assert.Equal(SovereignError.NoSuchAttempt, (await Sovereign.ReportAsync(_realm, TestIds.Player, Guid.NewGuid(), 5, false)).Error);
    }

    // -----------------------------------------------------------------
    // Its fall
    // -----------------------------------------------------------------

    [Fact]
    public async Task TwoPlayersTakingTheLastOfThePool_FellItOnce_AndBothHaveTheirPart()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        await FinishAsync(TestIds.Rival);
        await FightAsync(Good, TestIds.Rival);
        var mine = await BeginAsync();
        var theirs = await BeginAsync(TestIds.Rival);
        _now = _now.AddMinutes(1);
        await ReportAsync(theirs, Good, user: TestIds.Rival);
        await LeftAsync(4000);

        var fell = await ReportAsync(mine, 4 * Good / 3);
        Assert.Equal((4000L, 0L), (fell.Accepted, fell.Left));
        Assert.NotNull(fell.FellAt);
        Assert.Equal(ItemRarityTypes.Magic, fell.Chest);
        // The other's fight goes on a moment: it adds nothing, but ends as any does, with its shards.
        var after = await ReportAsync(theirs, 2 * Good, final: true, TestIds.Rival);
        Assert.Equal((Good, 3, (ItemRarityTypes?)ItemRarityTypes.Legendary), (after.Accepted, after.Shards, after.Chest));
        Assert.Equal(6, await ShardsAsync(TestIds.Rival));

        Assert.Equal(2, await _db.Letters.CountAsync(l => l.Kind == nameof(LetterKind.SovereignFell)));
        Assert.Equal(1, await _db.WarLog.CountAsync(w => w.Kind == nameof(WarLogKind.SovereignFell)));
        var score = await _db.SeasonScores.SingleAsync(s => s.UserId == TestIds.Rival);
        Assert.Equal(SovereignRules.Points(2 * Good), score.ClearingPoints, 3);

        var (outcome, _, _) = await Pve.BeginSovereignAsync(_realm, TestIds.Player, Ask(TestIds.Player));
        Assert.Contains("fallen", outcome.Message);
    }

    [Fact]
    public async Task ItsChest_OpensOnce_HoldsTheLegArmour_AndGivesTheSamePiecesToALostReply()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        await FightAsync(2 * Good / 3);
        Assert.Equal(SovereignError.NoChest, (await Sovereign.OpenChestAsync(_realm, TestIds.Player, 1)).Error);
        await LeftAsync(1);
        await FightAsync(2 * Good / 3);
        Assert.Equal(1, Assert.Single((await SeenAsync()).Chests).Number);
        var letters = await _db.Letters.Where(l => l.Kind == nameof(LetterKind.SovereignFell)).ToListAsync();
        Assert.Single(await Letters.FlagsAsync(_realm, TestIds.Player, letters));

        var (error, chest) = await Sovereign.OpenChestAsync(_realm, TestIds.Player, 1);
        Assert.Equal(SovereignError.None, error);
        var legs = chest!.Items.Single(i => i.Id == chest.InfluenceItemId);
        Assert.Equal(ItemTypes.LegArmor, legs.ItemType);
        Assert.All(chest.Items, i => Assert.True((int)i.PowerTier >= SovereignRules.LowestGearTier));

        var (_, again) = await Sovereign.OpenChestAsync(_realm, TestIds.Player, 1);
        Assert.Equal(chest.Items.Select(i => i.Id).Order(), again!.Items.Select(i => i.Id).Order());
        Assert.Equal(chest.InfluenceItemId, again.InfluenceItemId);
        Assert.Equal(chest.Items.Count, await _db.ItemGrants.CountAsync());
        Assert.Empty((await SeenAsync()).Chests);
        Assert.Empty(await Letters.FlagsAsync(_realm, TestIds.Player, letters));
        Assert.Equal(SovereignError.NoChest, (await Sovereign.OpenChestAsync(_realm, TestIds.Rival, 1)).Error);
    }

    // -----------------------------------------------------------------
    // Its weeks
    // -----------------------------------------------------------------

    [Fact]
    public async Task FallenItWakesAgainEighteenHoursLater_Stronger_WithAFreshPool()
    {
        await RealmAsync();
        var woke = _now;
        await FinishAsync(TestIds.Player);
        await SeenAsync();
        await LeftAsync(1);
        _now = woke.AddDays(5);   // when it woke does not matter, only when it fell
        await FightAsync(100);
        var fell = (await _db.RiftbornWakings.SingleAsync()).FellAt!.Value;
        Assert.Equal(fell.AddHours(18), (await SeenAsync()).NextAt);

        _now = fell.AddHours(17.9);
        Assert.Equal(1, (await SeenAsync()).Number);
        _now = fell.AddHours(30);
        (await _db.PlayerGameData.SingleAsync(p => p.UserId == TestIds.Player)).UpdatedAt = _now;
        await _db.SaveChangesAsync();
        var second = await SeenAsync();
        Assert.Equal((2, SovereignRules.Pool(3), (DateTime?)fell.AddHours(18), (DateTime?)null), (second.Number, second.Left, second.WokeAt, second.FellAt));
        Assert.Equal((3, 0L), (second.Mine.AttemptsLeft, second.Mine.Amount));
        Assert.Equal(fell.AddHours(18).AddDays(7), second.NextAt);   // standing, it goes by its week
        Assert.Equal(2, (await _db.Letters.CountAsync(l => l.Kind == nameof(LetterKind.SovereignWoke) && l.UserId == TestIds.Player)));
    }

    [Fact]
    public async Task StandingAfterAWeek_ItGoesOn_CutToWhatTheFinishersCouldDo_HoweverLateSomeoneLooks()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        foreach (var user in new[] { TestIds.Rival, Third }) await FinishAsync(user, road: false);
        for (int i = 0; i < 5; i++)
        {
            string user = $"past-{i}";
            await _db.AddPlayerSaveAsync(_realm, user, "{}");
            await FinishAsync(user, road: false);
        }
        var woke = _now;
        Assert.Equal(SovereignRules.Pool(8), (await SeenAsync()).Pool);   // eight in the realm, one finished
        await FightAsync(Good);

        _now = woke.AddDays(15);
        var seen = await SeenAsync();
        Assert.Equal((1, SovereignRules.Pool(1), SovereignRules.Pool(1) + Good), (seen.Number, seen.Left, seen.Pool));
        Assert.Equal(woke.AddDays(21), seen.NextAt);
        Assert.Equal((Good, 0L), (seen.Mine.Amount, seen.Mine.WeekAmount));
    }

    // -----------------------------------------------------------------
    // The season's end, and leaving
    // -----------------------------------------------------------------

    [Fact]
    public async Task TheSeasonsEnd_PaysWhatWasDoneToAStandingOne_BeforeTheStandings_AndClearsIt()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Rival);
        await FightAsync(3 * Good, TestIds.Rival);
        var open = await BeginAsync(TestIds.Rival);
        _now = _now.AddMinutes(1);
        await ReportAsync(open, Good, user: TestIds.Rival);
        long shards = await ShardsAsync(TestIds.Rival);

        var instance = await _db.GameInstances.SingleAsync();
        instance.SeasonStartedAt = DateTime.UtcNow.AddDays(-instance.SeasonLengthDays).AddMinutes(-1);
        await _db.SaveChangesAsync();
        // After the bell nothing more counts, whoever gets there before the close.
        Assert.Equal(Good, (await ReportAsync(open, 2 * Good, user: TestIds.Rival)).Accepted);

        Assert.True(await Scores.EnsureSeasonCurrentAsync(_realm));
        var result = await _db.SeasonResults.SingleAsync(r => r.UserId == TestIds.Rival && r.SeasonNumber == 1);
        Assert.Equal(SovereignRules.Points(4 * Good), result.ClearingPoints, 1);
        Assert.Equal(shards + 3, await ShardsAsync(TestIds.Rival));
        Assert.Empty(_db.RiftbornWakings);
        Assert.Empty(_db.RiftbornShares);
        Assert.Empty(_db.RiftbornAttempts);
        _now = DateTime.UtcNow;
        Assert.Equal((2, 0), ((await SeenAsync()).Season, (await SeenAsync()).Number));
    }

    [Fact]
    public async Task ALeaver_TakesTheirPartOfThePool_AndTheirShareIsKept()
    {
        await RealmAsync();
        foreach (var user in new[] { TestIds.Player, TestIds.Rival, Third }) await FinishAsync(user);
        await FightAsync(3 * Good, Third);
        // Somebody merely away is still counted: only the one who leaves is not.
        (await _db.PlayerGameData.SingleAsync(p => p.UserId == TestIds.Rival)).UpdatedAt = _now.AddDays(-5);
        await _db.SaveChangesAsync();

        Assert.Equal(RealmLeaveOutcome.Left, await new RealmDepartureService(_db, _log, Gold, _hub).LeaveAsync(_realm, Third));
        var seen = await SeenAsync();
        Assert.Equal((SovereignRules.Pool(2), SovereignRules.Pool(2) - 3 * Good), (seen.Pool, seen.Left));
        Assert.Equal(3 * Good, (await _db.RiftbornShares.SingleAsync()).Amount);
        Assert.Empty(_db.RiftbornAttempts);
    }

    [Fact]
    public async Task ALeaverWhoWasNeverCounted_TakesNothing()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        await SeenAsync();
        const string late = "late";   // joined after it woke
        _db.Users.Add(new ApplicationUser { Id = late, UserName = late, DisplayName = late });
        await _db.AddPlayerSaveAsync(_realm, late, "{}");
        await new RealmDepartureService(_db, _log, Gold, _hub).LeaveAsync(_realm, late);
        Assert.Equal(SovereignRules.Pool(3), (await SeenAsync()).Left);
    }
}
