using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD_2D.API.Controllers;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;
using Result = MuggaLuggaTD_2D.API.Services.BossFightRecordService.Result;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>Whole fights recorded for tuning: the player's own runs only, once each, clamped, and nothing else changes.</summary>
public class FightRecordTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private Guid _realm;

    public void Dispose() => _db.Dispose();

    private FightRecordService Records => new(_db);

    private async Task<PveRun> RunAsync(string siteId = "r1:2", Action<PveRun>? with = null)
    {
        if (_realm == Guid.Empty)
        {
            var realm = await _db.AddInstanceAsync();
            realm.SeasonNumber = 3;
            _realm = realm.Id;
            _db.Users.Add(new ApplicationUser { Id = TestIds.Player, UserName = TestIds.Player });
            _db.Users.Add(new ApplicationUser { Id = TestIds.Rival, UserName = TestIds.Rival });
        }
        var run = new PveRun { GameInstanceId = _realm, UserId = TestIds.Player, LocationId = siteId, StartedAt = DateTime.UtcNow.AddMinutes(-20) };
        with?.Invoke(run);
        _db.PveRuns.Add(run);
        await _db.SaveChangesAsync();
        return run;
    }

    private static FightHeroLine Hero(long taken = 100, long healed = 0, int downs = 0, string cls = "Mage") =>
        new(cls, "mage_blast", 23, 900, 5000, taken, healed, 40, 300, 20, 250, downs, 4, 9, 380,
            new List<FightDamageSource> { new("Bow Attack", 60), new("contact", 40) });

    private static FightReportRequest Report(Guid run, params FightHeroLine[] heroes) =>
        new(run, "won", 5, 12, 400, 10, 10, heroes.Length == 0 ? new List<FightHeroLine> { Hero() } : heroes.ToList());

    [Fact]
    public async Task AFight_IsKept_WithItsTotals_AndWhatTheServerKnowsItself()
    {
        var run = await RunAsync("world:riftborn:r1-2:1", r => { r.FightLevel = 30; r.RiftEmpower = 1; r.ClaimedAt = DateTime.UtcNow; });
        Assert.Equal(Result.Recorded, await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id, Hero(100, downs: 1), Hero(250, 700, cls: "Cleric")), "0.1.900"));

        var kept = await _db.FightRecords.SingleAsync();
        Assert.Equal(("road", "world:riftborn:r1-2:1", 30, 1, 3), (kept.FightKind, kept.LocationId, kept.Level, kept.Empower, kept.SeasonNumber));
        Assert.Equal((10000, 350, 700, 80, 600, 40), (kept.Dealt, kept.Taken, kept.Healed, kept.Overheal, kept.Mitigated, kept.Absorbed));
        Assert.Equal((1, 8, 18, 10, 10, "0.1.900"), (kept.Downs, kept.Dodges, kept.Kills, kept.WavesCleared, kept.WavesNeeded, kept.GameVersion));
        var heroes = JsonSerializer.Deserialize<List<FightHeroLine>>(kept.HeroesJson)!;
        Assert.Equal(new[] { "Mage", "Cleric" }, heroes.Select(h => h.Class));
        Assert.Equal("Bow Attack", heroes[0].TakenFrom![0].What);
    }

    [Fact]
    public async Task WhatHealed_IsKept_AndAnOlderBuildsReport_StillReads()
    {
        var run = await RunAsync();
        var heals = Enumerable.Range(0, 9).Select(i => new FightDamageSource("h" + i, i)).Append(new FightDamageSource("Eclipse", 700)).ToList();
        await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id, Hero(healed: 736) with { HealedBy = heals }, Hero()) with { FormatVersion = 2 }, null);

        var kept = await _db.FightRecords.SingleAsync();
        var heroes = JsonSerializer.Deserialize<List<FightHeroLine>>(kept.HeroesJson)!;
        Assert.Equal(("Eclipse", 700L, FightRecordService.MaxSources), (heroes[0].HealedBy![0].What, heroes[0].HealedBy![0].Amount, heroes[0].HealedBy!.Count));
        Assert.Empty(heroes[1].HealedBy!);   // format 1 said nothing of it
        Assert.Equal(2, kept.FormatVersion);
    }

    [Fact]
    public async Task AFightTogether_IsKept_AsTheGuestsOwn()
    {
        var run = await RunAsync(with: r => { r.CoopFightId = Guid.NewGuid(); r.CoopPlayers = 2; r.CoopHeroes = 4; r.CoopGuest = true; });
        Assert.Equal(Result.Recorded, await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id), null));
        var kept = await _db.FightRecords.SingleAsync();
        Assert.Equal((2, 4, true), (kept.CoopPlayers, kept.CoopHeroes, kept.CoopGuest));
    }

    [Fact]
    public async Task ASecondReport_ChangesNothing()
    {
        var run = await RunAsync();
        await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id), null);
        Assert.Equal(Result.AlreadyRecorded, await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id) with { Outcome = "lost" }, null));
        Assert.Equal("won", (await _db.FightRecords.SingleAsync()).Outcome);
    }

    [Fact]
    public async Task AnothersRun_OrOneElsewhere_OrAGoneOne_RecordsNothing()
    {
        var run = await RunAsync();
        Assert.Equal(Result.NoSuchRun, await Records.RecordAsync(_realm, TestIds.Rival, Report(run.Id), null));
        Assert.Equal(Result.NoSuchRun, await Records.RecordAsync(Guid.NewGuid(), TestIds.Player, Report(run.Id), null));
        Assert.Equal(Result.NoSuchRun, await Records.RecordAsync(_realm, TestIds.Player, Report(Guid.NewGuid()), null));
        Assert.Empty(_db.FightRecords);
    }

    [Fact]
    public async Task NoHeroes_OrAnOddOutcome_IsInvalid()
    {
        var run = await RunAsync();
        Assert.Equal(Result.Invalid, await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id) with { Heroes = new List<FightHeroLine>() }, null));
        Assert.Equal(Result.Invalid, await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id) with { Heroes = new List<FightHeroLine> { null! } }, null));
        Assert.Equal(Result.Invalid, await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id) with { Outcome = "draw" }, null));
        Assert.Empty(_db.FightRecords);
    }

    [Fact]
    public async Task WildNumbers_AreHeldInBounds()
    {
        var run = await RunAsync();
        var wild = new FightHeroLine("A\0" + new string('x', 90), null, -5, long.MaxValue, long.MaxValue, -1, long.MaxValue, 0, 0, 0, 0, -3, int.MaxValue, 0, double.NaN,
            Enumerable.Range(0, 40).Select(i => new FightDamageSource("s" + i, i)).ToList());
        var report = Report(run.Id, Enumerable.Repeat(wild, 12).ToArray()) with { Seconds = 1e9, Tier = 99, Level = -1, WavesCleared = -4 };
        Assert.Equal(Result.Recorded, await Records.RecordAsync(_realm, TestIds.Player, report, "bad version!"));

        var kept = await _db.FightRecords.SingleAsync();
        var heroes = JsonSerializer.Deserialize<List<FightHeroLine>>(kept.HeroesJson)!;
        Assert.Equal(FightRecordService.MaxHeroes, heroes.Count);
        Assert.Equal((FightRecordService.MaxText, 1, 0L, 0d), (heroes[0].Class!.Length, heroes[0].Level, heroes[0].Taken, heroes[0].AliveSeconds));
        Assert.DoesNotContain('\0', heroes[0].Class!);
        Assert.Equal(new[] { "s39", "s38" }, heroes[0].TakenFrom!.Take(2).Select(s => s.What));
        Assert.Equal(FightRecordService.MaxSources, heroes[0].TakenFrom!.Count);
        Assert.Equal(FightRecordService.MaxAmount * FightRecordService.MaxHeroes, kept.Dealt);
        Assert.InRange(kept.Seconds, 1, 1300);   // no longer than the run was open
        Assert.Equal((1, 0, 0), (kept.Level, kept.WavesCleared, kept.Downs));
        Assert.Null(kept.GameVersion);
    }

    [Fact]
    public async Task PastTheDaysMost_NothingMoreIsKept()
    {
        var run = await RunAsync();
        for (int i = 0; i < BossFightRecordService.MostADay; i++)
            _db.FightRecords.Add(new FightRecord { RunId = Guid.NewGuid(), UserId = TestIds.Player, FightKind = "site", LocationId = "r1:1", Outcome = "won" });
        await _db.SaveChangesAsync();
        Assert.Equal(Result.TooMany, await Records.RecordAsync(_realm, TestIds.Player, Report(run.Id), null));
    }

    [Theory]
    [InlineData("r1:2", "site")]
    [InlineData("ambush:abc", "ambush")]
    [InlineData("world:earth:9", "delve")]
    [InlineData("rift:abc:1", "rift")]
    [InlineData("trouble:r94:7", "trouble")]
    [InlineData("uprising:r94", "uprising")]
    [InlineData("faction-siege:r94", "faction-siege")]
    [InlineData("world:nowhere:1", "other")]
    [InlineData("hordepack:r94:guard", null)]   // several are fought as one
    public void EachKind_HasItsName(string siteId, string? kind) => Assert.Equal(kind, FightRecordService.KindOf(siteId));

    [Theory]
    [InlineData("trouble:r94:7")]
    [InlineData("uprising:r94")]
    [InlineData("faction-siege:r94")]
    [InlineData("world:nowhere:1")]
    [InlineData("ambush:abc")]
    [InlineData("hordepack:r94:guard")]
    public void AFightWithNoBoss_HasNoBossRecordsKind(string siteId) => Assert.Null(BossFightRecordService.FightKindOf(siteId));

    [Fact]
    public async Task TheEndpoint_KeepsTheVersion_AndAnswersARepeatOrAGoneRun_AsFine()
    {
        var run = await RunAsync();
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, TestIds.Player) }, "test")) };
        http.Request.Headers[ClientVersionGate.Header] = "0.1.900";
        var controller = new PveController(_db, null!, null!, null!, null!, null!, null!, Records) { ControllerContext = new ControllerContext { HttpContext = http } };
        async Task<string> Send(FightReportRequest report) => JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(await controller.Fight(_realm, report)).Value);

        Assert.Equal("{\"recorded\":true}", await Send(Report(run.Id)));
        Assert.Equal("{\"recorded\":false}", await Send(Report(run.Id)));
        Assert.Equal("{\"recorded\":false}", await Send(Report(Guid.NewGuid())));
        Assert.IsType<BadRequestObjectResult>(await controller.Fight(_realm, Report(run.Id) with { Outcome = "draw" }));
        Assert.Equal("0.1.900", (await _db.FightRecords.SingleAsync()).GameVersion);
    }
}
