using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;
using static MuggaLuggaTD_2D.API.Services.BossFightRecordService;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// Boss fights recorded for tuning (boss-identity §7): the player's own runs only, once each, settled or not, and
/// nothing else changes.
/// </summary>
public class BossFightRecordTests : IDisposable
{
    private const string Boss = "Enemy_Forest_Troll_Boss_1";

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeGameContent _content = new() { FoeKeys = new HashSet<string> { Boss } };
    private Guid _realm;

    public void Dispose() => _db.Dispose();

    private BossFightRecordService Records => new(_db, _content);

    private async Task<PveRun> RunAsync(string siteId = "r1:2", string user = TestIds.Player, DateTime? claimedAt = null, int? empower = null)
    {
        if (_realm == Guid.Empty)
        {
            var realm = await _db.AddInstanceAsync();
            realm.SeasonNumber = 3;
            _realm = realm.Id;
            _db.Users.Add(new ApplicationUser { Id = TestIds.Player, UserName = TestIds.Player });
            _db.Users.Add(new ApplicationUser { Id = TestIds.Rival, UserName = TestIds.Rival });
        }
        var run = new PveRun { GameInstanceId = _realm, UserId = user, LocationId = siteId, ClaimedAt = claimedAt, RiftEmpower = empower,
            StartedAt = DateTime.UtcNow.AddHours(-2) };
        _db.PveRuns.Add(run);
        await _db.SaveChangesAsync();
        return run;
    }

    private static BossFightReportRequest Report(Guid run, string outcome = "won") =>
        new(run, Boss, outcome, Tier: 3, Level: 14, Seconds: 71.5, PhaseReached: 3, HeroesDowned: 2, PartyLevels: new List<int> { 9, 12, 11 });

    [Fact]
    public async Task AFight_IsRecorded_WithWhatTheServerKnowsItself()
    {
        var run = await RunAsync("rift:abc:4", empower: 2);
        Assert.Equal(Result.Recorded, await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id), "0.1.900"));

        var kept = await _db.BossFightRecords.SingleAsync();
        Assert.Equal((run.Id, TestIds.Player, _realm, 3), (kept.RunId, kept.UserId, kept.GameInstanceId, kept.SeasonNumber));
        Assert.Equal(("rift", 2, "won", "0.1.900"), (kept.FightKind, kept.Empower, kept.Outcome, kept.GameVersion));
        Assert.Equal((3, 14, 71.5, 3, 2, "12,11,9"), (kept.Tier, kept.Level, kept.Seconds, kept.PhaseReached, kept.HeroesDowned, kept.PartyLevels));
    }

    [Theory]
    [InlineData("won")]
    [InlineData("lost")]
    [InlineData("gaveup")]
    public async Task ASettledRun_IsStillRecorded_AndNotTouched(string outcome)
    {
        var settled = DateTime.UtcNow.AddSeconds(-3);
        var run = await RunAsync(claimedAt: settled);
        Assert.Equal(Result.Recorded, await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id, outcome), null));
        Assert.Equal(settled, (await _db.PveRuns.AsNoTracking().SingleAsync()).ClaimedAt);
    }

    [Fact]
    public async Task AnOpenRun_StaysOpen()
    {
        var run = await RunAsync();
        await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id), null);
        Assert.Null((await _db.PveRuns.AsNoTracking().SingleAsync()).ClaimedAt);
    }

    [Fact]
    public async Task ASecondReport_ChangesNothing()
    {
        var run = await RunAsync();
        await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id, "lost"), null);
        Assert.Equal(Result.AlreadyRecorded, await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id, "won"), null));
        Assert.Equal("lost", (await _db.BossFightRecords.SingleAsync()).Outcome);
    }

    [Fact]
    public async Task AnothersRun_OrARunElsewhere_OrAGoneOne_RecordsNothing()
    {
        var theirs = await RunAsync(user: TestIds.Rival);
        var mine = await RunAsync();
        Assert.Equal(Result.NoSuchRun, await Records.RecordAsync(_realm, TestIds.Player, Report(theirs.Id), null));
        Assert.Equal(Result.NoSuchRun, await Records.RecordAsync(Guid.NewGuid(), TestIds.Player, Report(mine.Id), null));
        Assert.Equal(Result.NoSuchRun, await Records.RecordAsync(_realm, TestIds.Player, Report(Guid.NewGuid()), null));
        Assert.Empty(_db.BossFightRecords);
    }

    [Fact]
    public async Task AnUnknownBossOrOutcome_IsRefused()
    {
        var run = await RunAsync();
        Assert.Equal(Result.Invalid, await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id) with { BossKey = "Robert'); --" }, null));
        Assert.Equal(Result.Invalid, await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id, "victory"), null));
        Assert.Empty(_db.BossFightRecords);
    }

    [Fact]
    public async Task WildNumbers_AreClamped()
    {
        var run = await RunAsync();
        var wild = new BossFightReportRequest(run.Id, Boss, "won", 99, -4, 1e12, 50, -1,
            Enumerable.Repeat(int.MaxValue, 500).ToList(), "not a kind!", int.MaxValue, -9, -1);
        await Records.RecordAsync(_realm, TestIds.Player, wild, new string('9', 400));

        var kept = await _db.BossFightRecords.SingleAsync();
        Assert.Equal((MuggaLuggaTD.Shared.Gameplay.RiftbornWorldRules.HighestTier, 1, (double)MaxSeconds, 3, 0), (kept.Tier, kept.Level, kept.Seconds, kept.PhaseReached, kept.HeroesDowned));
        Assert.Equal((MaxSignatures, 0, 0), (kept.SignaturesMet, kept.SignaturesMissed, kept.FormatVersion));
        Assert.Null(kept.BossKind);
        Assert.Null(kept.GameVersion);
        Assert.Equal(MaxParty, kept.PartyLevels.Split(',').Length);
        Assert.True(kept.PartyLevels.Length <= 64);
    }

    [Theory]
    [InlineData("r1:2", "site")]
    [InlineData("horde:r1:2", "horde")]
    [InlineData("rift:abc:4", "rift")]
    [InlineData("bounty:17", "bounty")]
    [InlineData("cache:00000000000000000000000000000000", "cache")]
    [InlineData("world:earth:5", "delve")]
    [InlineData("world:riftborn:3", "gate")]
    [InlineData("world:riftborn:r1-1:0", "road")]
    [InlineData("hordepack:r1:0", null)]
    [InlineData("ambush:abc", null)]
    public void TheFightsKind_ComesFromItsRun(string siteId, string? kind) => Assert.Equal(kind, FightKindOf(siteId));

    [Fact]
    public async Task ARunWithNoBoss_RecordsNothing()
    {
        var run = await RunAsync("ambush:abc");
        Assert.Equal(Result.Invalid, await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id), null));
        Assert.Empty(_db.BossFightRecords);
    }

    [Fact]
    public async Task AFight_IsNoLongerThanItsRun()
    {
        var run = await RunAsync();
        run.StartedAt = DateTime.UtcNow.AddSeconds(-40);
        await _db.SaveChangesAsync();
        await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id), null);
        Assert.InRange((await _db.BossFightRecords.SingleAsync()).Seconds, 39, 45);
    }

    [Fact]
    public async Task ADaysRecords_AreCapped_ForThatPlayerOnly()
    {
        var mine = await RunAsync();
        var theirs = await RunAsync(user: TestIds.Rival);
        for (int i = 0; i < MostADay; i++)
            _db.BossFightRecords.Add(new BossFightRecord { RunId = Guid.NewGuid(), UserId = TestIds.Player, BossKey = Boss, FightKind = "site", Outcome = "won" });
        await _db.SaveChangesAsync();

        Assert.Equal(Result.TooMany, await Records.RecordAsync(_realm, TestIds.Player, Report(mine.Id), null));
        Assert.Equal(Result.Recorded, await Records.RecordAsync(_realm, TestIds.Rival, Report(theirs.Id), null));

        foreach (var old in _db.BossFightRecords.Where(b => b.UserId == TestIds.Player)) old.RecordedAt = DateTime.UtcNow.AddDays(-2);
        await _db.SaveChangesAsync();
        Assert.Equal(Result.Recorded, await Records.RecordAsync(_realm, TestIds.Player, Report(mine.Id), null));
    }

    [Fact]
    public async Task TheRecord_OutlivesItsRun()
    {
        var run = await RunAsync();
        await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id, "lost"), null);
        _db.PveRuns.Remove(run);
        await _db.SaveChangesAsync();
        Assert.Equal(1, await _db.BossFightRecords.CountAsync());

        var entity = _db.Model.FindEntityType(typeof(BossFightRecord))!;
        Assert.DoesNotContain(entity.GetForeignKeys(), k => k.PrincipalEntityType.ClrType == typeof(PveRun));
        Assert.Equal(DeleteBehavior.SetNull, entity.GetForeignKeys().Single(k => k.PrincipalEntityType.ClrType == typeof(GameInstance)).DeleteBehavior);
        Assert.True(entity.GetIndexes().Single(i => i.Properties[0].Name == nameof(BossFightRecord.RunId)).IsUnique);
    }
}
