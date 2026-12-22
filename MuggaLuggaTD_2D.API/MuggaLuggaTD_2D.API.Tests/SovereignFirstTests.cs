using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Migrations;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>The Sovereign itself, before its Echo (design worlds-story §4.4, Unity repo): who may fight it, and what a win does.</summary>
public partial class SovereignTests
{
    private Task<(PveOutcome Outcome, Guid RunId, RiftEncounterDto? Encounter)> AskFirstAsync(string user = TestIds.Player, string? key = null) =>
        Pve.BeginSovereignFirstAsync(_realm, user, new(SovereignRules.FirstSiteId, SharedContract.Version, null, _companies[user], AttemptKey: key));

    private async Task<Guid> BeginFirstAsync(string user = TestIds.Player, double secondsAgo = 600)
    {
        var (outcome, runId, _) = await AskFirstAsync(user);
        Assert.True(outcome.Succeeded, outcome.Message);
        (await _db.PveRuns.SingleAsync(r => r.Id == runId)).StartedAt = DateTime.UtcNow.AddSeconds(-secondsAgo);
        await _db.SaveChangesAsync();
        return runId;
    }

    private async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimFirstAsync(Guid run, string user = TestIds.Player)
    {
        var (outcome, response, world) = await Pve.ClaimAsync(_realm, user, user, new PveClaimRequest(run, SharedContract.Version));
        Assert.Null(world);
        return (outcome, response);
    }

    private async Task<PveClaimResponse> FellFirstAsync(string user = TestIds.Player)
    {
        var (outcome, response) = await ClaimFirstAsync(await BeginFirstAsync(user), user);
        Assert.True(outcome.Succeeded, outcome.Message);
        return response!;
    }

    [Fact]
    public void ItsSite_IsNeitherItsEchosNorAnyOtherPlace()
    {
        string site = SovereignRules.FirstSiteId;
        Assert.True(SovereignRules.IsFirstSite(site));
        Assert.False(SovereignRules.IsSite(site));
        Assert.False(SovereignRules.IsFirstSite(SovereignRules.SiteId));
        Assert.False(RiftbornWorldRules.IsGateSite(site) || RiftbornWorldRules.IsRoadPlace(site) || DelveRules.IsSiteId(site));
        Assert.False(MuggaLuggaTD_2D.API.Services.Coop.SiteKind.IsOrdinary(site));
        Assert.Equal("sovereign-first", BossFightRecordService.FightKindOf(site));
        Assert.True(BossFightRecordService.FightKindOf(site)!.Length <= 16);
    }

    [Fact]
    public async Task OnlyAFinishedRoad_MayFightIt_AsOftenAsItTakes()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player, felled: false);
        await FinishAsync(TestIds.Rival, road: false);
        Assert.Equal(PveError.NotPveTarget, (await AskFirstAsync(TestIds.Rival)).Outcome.Error);
        Assert.Empty(_db.PveRuns);
        Assert.False((await SeenAsync(TestIds.Rival)).First.MayFight);
        Assert.True((await SeenAsync()).First.MayFight);

        // No attempts are counted: each try takes the last one's place, and the same ask again is the same try.
        for (int i = 0; i < 5; i++) await BeginFirstAsync();
        var (_, run, encounter) = await AskFirstAsync(key: "k1");
        Assert.Equal(run, (await AskFirstAsync(key: "k1")).RunId);
        Assert.Single(_db.PveRuns);
        Assert.Equal((SovereignRules.FirstSiteId, 40, (SovereignEncounterDto?)null), (encounter!.SiteId, encounter.Level, encounter.Sovereign));
        Assert.Equal(SovereignRules.FirstKey(_realm.ToString(), 1), encounter.Key);
        Assert.Empty((await Pve.DropsOfAsync(run))!);
        Assert.Contains(RoadRules.Stand, (await _db.FirstStepsProgress.SingleAsync()).RoadKeys);

        // Lost: it closes, and nothing else happens.
        var (gaveUp, _) = await Pve.AbandonAsync(_realm, TestIds.Player, new PveAbandonRequest(run, SharedContract.Version));
        Assert.True(gaveUp.Succeeded, gaveUp.Message);
        Assert.True((await SeenAsync()).First.MayFight);
        Assert.Empty(_db.LordFalls);
    }

    /// <summary>The realm's first win lifts its cap, once the setting is on (worlds-story §5), and sets when the Echo wakes.</summary>
    [Theory]
    [InlineData(false, 30)]
    [InlineData(true, 35)]
    public async Task TheRealmsFirstWin_LiftsTheCap_TellsEveryone_AndWakesTheEchoEighteenHoursLater(bool lifts, long cap)
    {
        _levelCap = new LevelCapSettings(lifts);
        await RealmAsync();
        await FinishAsync(TestIds.Player, felled: false);
        var won = await FellFirstAsync();

        Assert.True(won.Sovereign!.First);
        Assert.Equal(_now.AddHours(18), won.Sovereign.EchoAt);
        Assert.Equal(cap, won.LevelCap);
        Assert.True(won.Experience > 0 && won.Gold > 0);
        Assert.Equal(won.Items.Select(i => i.Id), won.Sovereign.ChestItemIds);
        Assert.NotEmpty(won.Items);
        Assert.All(won.Items, i => Assert.True((int)i.PowerTier >= RiftbornWorldRules.LowestGearTier(RiftbornWorldRules.SovereignTier, 0)));
        Assert.Equal(3, await _db.Letters.CountAsync(l => l.Kind == nameof(LetterKind.SovereignFelled) && l.ActorName == TestIds.Player));
        Assert.Equal((nameof(WarLogKind.SovereignFelled), "first"), (await _db.WarLog.Select(w => new { w.Kind, w.Detail }).ToListAsync()).Select(w => (w.Kind, w.Detail)).Single());
        Assert.Contains(SovereignService.ChangedEvent, _hub.MethodsSentTo(_realm));

        var seen = await SeenAsync(Third);
        Assert.Equal((0, (DateTime?)_now.AddHours(18)), (seen.Number, seen.NextAt));
        Assert.Equal((false, null, (DateTime?)_now, TestIds.Player), (seen.First.MayFight, seen.First.FelledAt, seen.First.RealmAt, seen.First.RealmBy));
        Assert.Equal((false, (DateTime?)_now), ((await SeenAsync()).First.MayFight, (await SeenAsync()).First.FelledAt));

        var fell = _now;
        _now = fell.AddHours(17.9);
        Assert.Equal(0, (await SeenAsync()).Number);
        _now = fell.AddHours(20);
        Assert.Equal((1, (DateTime?)fell.AddHours(18)), ((await SeenAsync()).Number, (await SeenAsync()).WokeAt));
    }

    [Fact]
    public async Task EveryoneAfter_WinsItForThemselves_Once()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player, felled: false);
        await FinishAsync(TestIds.Rival, felled: false);
        await FellFirstAsync();
        var first = _now;
        _now = _now.AddHours(2);
        var second = await FellFirstAsync(TestIds.Rival);
        Assert.False(second.Sovereign!.First);
        Assert.Equal(first.AddHours(18), second.Sovereign.EchoAt);   // it goes by the realm's first
        Assert.Equal(3, await _db.Letters.CountAsync());
        Assert.Equal(2, await _db.WarLog.CountAsync());
        Assert.Equal(first, (await SeenAsync(TestIds.Rival)).First.RealmAt);

        Assert.Equal(PveError.NotPveTarget, (await AskFirstAsync()).Outcome.Error);
    }

    /// <summary>A run left open (won with a friend, say) while another was won pays nothing more.</summary>
    [Fact]
    public async Task ASecondWin_PaysNothing()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player, felled: false);
        var run = await BeginFirstAsync();
        await Sovereign.FellAsync(_realm, TestIds.Player);
        var (outcome, response) = await ClaimFirstAsync(run);
        Assert.Equal(PveError.RunAlreadyClaimed, outcome.Error);
        Assert.Null(response);
        Assert.Empty(_db.ItemGrants);
        Assert.Single(_db.LordFalls);
    }

    [Fact]
    public async Task AWinTooSoon_IsRefused_AndTheRunStaysOpen()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player, felled: false);
        var run = await BeginFirstAsync(secondsAgo: SovereignRules.FirstLeastSeconds - 5);
        Assert.Equal(PveError.RunTooFast, (await ClaimFirstAsync(run)).Outcome.Error);
        Assert.Empty(_db.LordFalls);
        Assert.Null((await _db.PveRuns.SingleAsync()).ClaimedAt);
    }

    [Fact]
    public async Task TheEcho_NeverWakes_WhenTheSeasonEndsTooSoon()
    {
        await RealmAsync(daysLeft: 2.5);
        await FinishAsync(TestIds.Player, felled: false);
        Assert.Null((await FellFirstAsync()).Sovereign!.EchoAt);
        Assert.Null((await SeenAsync()).NextAt);
        Assert.All(await _db.Letters.ToListAsync(), l => Assert.Equal("", l.Detail));
    }

    /// <summary>A realm whose first waking came before the Sovereign had a fight of its own: that waking opens nothing, and its hour is the one told.</summary>
    [Fact]
    public async Task AnEchoAlreadyAwake_LiftsNothing_AndIsWhatTheFirstWinIsTold()
    {
        _levelCap = new LevelCapSettings(true);
        await RealmAsync();
        await FinishAsync(TestIds.Player);
        var woke = (await SeenAsync()).WokeAt;
        _db.LordFalls.RemoveRange(_db.LordFalls);
        await _db.SaveChangesAsync();

        Assert.Equal(woke, (await FellFirstAsync()).Sovereign!.EchoAt);
        Assert.Equal(35, await RealmLevels.CapAsync(_db, _realm));

        _db.LordFalls.RemoveRange(_db.LordFalls);
        (await _db.GameInstances.SingleAsync(g => g.Id == _realm)).LevelLifts = 0;
        await _db.SaveChangesAsync();
        await LeftAsync(1);
        Assert.NotNull((await FightAsync(5000)).FellAt);
        Assert.Equal(CharacterProgression.FirstCap, await RealmLevels.CapAsync(_db, _realm));
    }

    /// <summary>Leaving gives up a player's own win; what the realm won stays won (worlds-story §4.1).</summary>
    [Fact]
    public async Task ALeaver_GivesUpTheirWin_ButTheRealmKeepsIt()
    {
        await RealmAsync();
        await FinishAsync(TestIds.Player, felled: false);
        await FellFirstAsync();
        var at = _now;
        Assert.Equal(RealmLeaveOutcome.Left, await new RealmDepartureService(_db, _log, Gold, _hub).LeaveAsync(_realm, TestIds.Player));
        Assert.Equal(at, (await SeenAsync(Third)).First.RealmAt);
        Assert.Null(await SovereignService.FelledAtAsync(_db, _realm, 1, TestIds.Player));

        _now = at.AddDays(1);
        var again = await Sovereign.FellAsync(_realm, TestIds.Player);
        Assert.False(again!.Value.First);
        Assert.Equal(at, (await SeenAsync(Third)).First.RealmAt);
        Assert.Single(_db.LordFalls);
    }

    /// <summary>Whoever had a part in a fall this season, before the first pass was, has felled it; nobody else has.</summary>
    [PostgresFact]
    public async Task TheMigration_CountsAPartInAFallOfTheRunningSeason()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        await using var db = scratch.Context();
        var realm = await db.AddInstanceAsync();
        realm.SeasonNumber = 2;
        foreach (var user in new[] { TestIds.Player, TestIds.Rival, Third }) db.Users.Add(new ApplicationUser { Id = user, UserName = user });
        await db.AddPlayerSaveAsync(realm.Id, TestIds.Player, "{}");
        await db.AddPlayerSaveAsync(realm.Id, Third, "{}");
        var fell = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        RiftbornWaking Woke(int season, int number, DateTime? fellAt) =>
            new() { GameInstanceId = realm.Id, SeasonNumber = season, Number = number, Pool = 100, WokeAt = fell.AddDays(-1), FellAt = fellAt };
        var (past, one, two, standing) = (Woke(1, 1, fell.AddDays(-30)), Woke(2, 1, fell), Woke(2, 2, fell.AddDays(1)), Woke(2, 3, null));
        RiftbornShare Part(RiftbornWaking waking, string user, long amount) => new() { WakingId = waking.Id, UserId = user, Amount = amount };
        RiftbornAttempt Tried(RiftbornWaking waking, string user) => new() { WakingId = waking.Id, GameInstanceId = realm.Id, UserId = user, RunId = Guid.NewGuid(), BeganAt = fell };
        db.AddRange(Tried(one, TestIds.Player), Tried(two, TestIds.Player), Tried(past, Third), Tried(standing, Third));   // the rival left: none of theirs
        db.AddRange(past, one, two, standing, Part(one, TestIds.Player, 10), Part(two, TestIds.Player, 10), Part(two, TestIds.Rival, 10),
            Part(past, Third, 10), Part(one, Third, 0), Part(standing, Third, 10));
        await db.SaveChangesAsync();

        foreach (var sql in new LordFalls().UpOperations.OfType<SqlOperation>()) await db.Database.ExecuteSqlRawAsync(sql.Sql.Replace("{", "{{").Replace("}", "}}"));

        Assert.Equal(new[] { (TestIds.Player, 2, "riftborn", fell, false), (TestIds.Rival, 2, "riftborn", fell.AddDays(1), true) },
            (await db.LordFalls.AsNoTracking().OrderBy(f => f.FellAt).ToListAsync()).Select(f => (f.UserId, f.SeasonNumber, f.World, f.FellAt, f.GivenUp)));
    }
}
