using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Controllers;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// After a full reset no hero may hold more experience than the server paid its player, and nobody who earned it is ever
/// held back, however fast they play (Mike, 2026-12-16).
/// </summary>
public class HeroLevelsTests : IDisposable
{
    private const string Player = TestIds.Player;

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeGameContent _content = new();
    private readonly FakeSessionLog _log = new();

    public void Dispose() => _db.Dispose();

    private GoldService Gold => new(_db, _log, NullLogger<GoldService>.Instance);

    private static JsonObject Hero(string id, object level, object experience) => new()
    {
        ["Id"] = id, ["LinkName"] = "TestHero", ["Level"] = JsonValue.Create(level), ["CurrentExperience"] = JsonValue.Create(experience),
        ["MaxHealth"] = new JsonObject { ["BaseValue"] = 340, ["AdjustedBaseValue"] = 340 },
    };

    private static JsonObject Save(params JsonNode[] heroes) => new() { ["Characters"] = new JsonArray(heroes) };

    // -----------------------------------------------------------------
    // The rule
    // -----------------------------------------------------------------

    [Fact]
    public void TheLevelATotalBuys_IsTheOneTheGameReaches()
    {
        for (long level = 1; level <= CharacterProgression.MaxLevel; level++)
        {
            long cost = CharacterProgression.CumulativeExperienceFor(level);
            Assert.Equal(level, CharacterProgression.LevelFor(cost, out long left));
            Assert.Equal(0, left);
            if (level > 1) Assert.Equal(level - 1, CharacterProgression.LevelFor(cost - 1, out _));
        }
        Assert.Equal(1, CharacterProgression.LevelFor(-5, out long none));
        Assert.Equal(0, none);
    }

    /// <summary>The heavy player: every party size, thousands of fights on end, paid and split as the game does it.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void HoweverMuchIsPlayed_NobodyWhoEarnedIt_IsLowered(int party)
    {
        var dice = new Random(party);
        var level = Enumerable.Repeat(1L, 6).ToArray();
        var have = new long[6];
        long earned = 0;
        for (int fight = 0; fight < 4000; fight++)
        {
            long pay = dice.Next(6) == 0 ? dice.Next(1, 4) : dice.Next(50, 60_000);
            earned += pay;
            long share = Math.Max(1, pay / party);   // RunRewardApplier.ShareOf
            // Whoever goes, the first hero always does.
            foreach (int who in Enumerable.Range(1, 5).OrderBy(_ => dice.Next()).Take(party - 1).Append(0))
            {
                have[who] += share;                  // GameCharacter.AppylyExperience
                while (CharacterProgression.RequiredExperienceFor(level[who]) is > 0 and var need && have[who] >= need)
                {
                    have[who] -= need;
                    level[who]++;
                }
                if (CharacterProgression.IsAtCap(level[who])) have[who] = 0;
            }
            var save = Save(Enumerable.Range(0, 6).Select(i => (JsonNode)Hero($"h{i}", level[i], have[i])).ToArray());
            Assert.Empty(HeroLevels.HoldTo(save, earned, _content.HeroTemplates));
        }
        Assert.Equal(CharacterProgression.MaxLevel, level[0]);
    }

    [Fact]
    public void LastSeasonsHero_IsPutDownToWhatWasPaid_WithTheHealthOfThatLevel()
    {
        long earned = CharacterProgression.CumulativeExperienceFor(3) + 10;
        var save = Save(Hero("old", 25L, 500L), Hero("new", 3L, 10L));

        var lowered = Assert.Single(HeroLevels.HoldTo(save, earned, _content.HeroTemplates));

        Assert.Equal(new LoweredHero("old", 25, 500, 3, 10), lowered);
        var hero = save["Characters"]![0]!;
        Assert.Equal(3, (long)hero["Level"]!);
        Assert.Equal(10, (long)hero["CurrentExperience"]!);
        Assert.Equal(CharacterProgression.RequiredExperienceFor(3), (long)hero["RequiredExperienceToLevel"]!);
        Assert.Equal(120, (long)hero["MaxHealth"]!["BaseValue"]!);
        Assert.Equal(120, (long)hero["MaxHealth"]!["AdjustedBaseValue"]!);
        Assert.Equal(340, (int)save["Characters"]![1]!["MaxHealth"]!["BaseValue"]!);   // not touched
    }

    [Fact]
    public void ALevelWrittenAnotherWay_OrPaidForWithADebt_IsSeenToo()
    {
        Assert.Single(HeroLevels.HoldTo(Save(Hero("a", 25.0, 0L)), 0, null));
        Assert.Single(HeroLevels.HoldTo(Save(Hero("a", 25, 0)), 0, null));
        Assert.Single(HeroLevels.HoldTo(Save(Hero("a", 25L, -9_000_000L)), 0, null));
        Assert.Single(HeroLevels.HoldTo(Save(Hero("a", 1L, long.MaxValue)), 0, null));
        Assert.Single(HeroLevels.HoldTo(Save(Hero("a", 1e300, 0L)), 0, null));
        Assert.Empty(HeroLevels.HoldTo(Save(Hero("a", 1L, 0L)), 0, null));
        foreach (var odd in new JsonNode?[] { null, new JsonArray(), new JsonObject(), new JsonObject { ["Characters"] = 4 }, Save(JsonValue.Create(3)) })
            Assert.Empty(HeroLevels.HoldTo(odd, 0, null));
    }

    [Fact]
    public void LogOnly_ChangesNothing()
    {
        var save = Save(Hero("a", 25L, 0L));
        Assert.Single(HeroLevels.HoldTo(save, 0, _content.HeroTemplates, enforce: false));
        Assert.Equal(25, (long)save["Characters"]![0]!["Level"]!);
    }

    // -----------------------------------------------------------------
    // The count
    // -----------------------------------------------------------------

    [Fact]
    public async Task OnlyARealmThatWasReset_Counts_AndAPurseMadeThereLaterStartsAtZero()
    {
        var realm = await _db.AddInstanceAsync();
        await Gold.AddExperienceAsync(realm.Id, "early", 500);
        Assert.Null((await _db.PlayerGold.SingleAsync(g => g.UserId == "early")).ExperienceEarned);

        realm.FullResetSeason = 2;
        await _db.SaveChangesAsync();
        await Gold.AddExperienceAsync(realm.Id, "late", 3);   // too little to pay gold
        await Gold.AddExperienceAsync(realm.Id, "late", 500);
        await Gold.SettleAllAsync(realm.Id, new List<MuggaLuggaTD.Shared.World.WorldRegionData>(), new[] { "late", "settled" }, DateTime.UtcNow);

        Assert.Equal(503, (await _db.PlayerGold.SingleAsync(g => g.UserId == "late")).ExperienceEarned);
        Assert.Equal(0, (await _db.PlayerGold.SingleAsync(g => g.UserId == "settled")).ExperienceEarned);
        Assert.Null((await _db.PlayerGold.SingleAsync(g => g.UserId == "early")).ExperienceEarned);
    }

    [PostgresFact]
    public async Task TwoFightsPaidAtOnce_AreBothCounted()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context())
        {
            realm = (await seed.AddInstanceAsync()).Id;
            seed.PlayerGold.Add(new PlayerGold { GameInstanceId = realm, UserId = Player, ExperienceEarned = 0 });
            await seed.SaveChangesAsync();
        }
        await Task.WhenAll(Enumerable.Range(0, 3).Select(async _ =>
        {
            await using var db = scratch.Context();
            await new GoldService(db, _log, NullLogger<GoldService>.Instance).AddExperienceAsync(realm, Player, 100);
        }));
        await using var check = scratch.Context();
        Assert.Equal(300, (await check.PlayerGold.SingleAsync()).ExperienceEarned);
    }

    // -----------------------------------------------------------------
    // The save
    // -----------------------------------------------------------------

    private PlayerGameDataController Controller(string? season, SeasonSettings? settings = null)
    {
        var wallet = new MaterialWalletService(_db, _log, NullLogger<MaterialWalletService>.Instance);
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, Player) }, "test")),
        };
        if (season != null) http.Request.Headers[SeasonBellFilter.Header] = season;
        return new PlayerGameDataController(_db, new PlayerSaveValidator(_content),
            new TavernService(_db, _content, wallet, Gold, _log, NullLogger<TavernService>.Instance), _log,
            new ItemLedgerService(_db, _log, NullLogger<ItemLedgerService>.Instance), _content, seasonSettings: settings)
        { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    private async Task<Guid> ResetRealmAsync(long? earned, int mark = 2)
    {
        var realm = await _db.AddInstanceAsync();
        realm.SeasonNumber = 2;
        realm.FullResetSeason = mark;
        _db.PlayerGold.Add(new PlayerGold { GameInstanceId = realm.Id, UserId = Player, ExperienceEarned = earned });
        _db.PlayerGameData.Add(new PlayerGameData { GameInstanceId = realm.Id, UserId = Player, Season = 2, GameData = Save(Hero("a", 1L, 0L)).ToJsonString() });
        await _db.SaveChangesAsync();
        return realm.Id;
    }

    private async Task<long> LevelAfterAsync(Guid realm, string? season, JsonObject save, SeasonSettings? settings = null)
    {
        var answer = await Controller(season, settings).SaveMyPlayerData(realm, new SavePlayerGameDataRequest(save));
        Assert.IsType<OkObjectResult>(answer.Result);
        var stored = await _db.PlayerGameData.AsNoTracking().SingleAsync(p => p.GameInstanceId == realm);
        return (long)JsonNode.Parse(stored.GameData)!["Characters"]![0]!["Level"]!;
    }

    [Fact]
    public async Task ASave_KeepsWhatWasPaidFor_AndLosesWhatWasNot()
    {
        long paid = CharacterProgression.CumulativeExperienceFor(9);
        var realm = await ResetRealmAsync(paid);
        Assert.Equal(9, await LevelAfterAsync(realm, "2", Save(Hero("a", 9L, 0L))));
        Assert.DoesNotContain(_log.Lines, e => e.Category == "SAVE-LEVEL-UNPAID");

        Assert.Equal(9, await LevelAfterAsync(realm, "2", Save(Hero("a", 25L, 0L))));
        Assert.Contains(_log.Lines, e => e.Category == "SAVE-LEVEL-UNPAID");
    }

    [Theory]
    [InlineData(LevelCheck.LogOnly, true)]
    [InlineData(LevelCheck.Off, false)]
    public async Task TheCheckCanBeTurnedDown_WithoutABuild(LevelCheck check, bool logged)
    {
        var realm = await ResetRealmAsync(0);
        Assert.Equal(25, await LevelAfterAsync(realm, "2", Save(Hero("a", 25L, 0L)), new SeasonSettings(null, check)));
        Assert.Equal(logged, _log.Lines.Any(e => e.Category == "SAVE-LEVEL-UNPAID"));
    }

    [Fact]
    public async Task ARealmNeverReset_IsNotChecked_AndStillTakesASaveThatNamesNoSeason()
    {
        var realm = await ResetRealmAsync(null, mark: 0);
        Assert.Equal(25, await LevelAfterAsync(realm, null, Save(Hero("a", 25L, 0L))));
    }

    [Fact]
    public async Task AfterAReset_ASaveThatNamesNoSeason_IsRefused()
    {
        var realm = await ResetRealmAsync(null);
        var answer = await Controller(null).SaveMyPlayerData(realm, new SavePlayerGameDataRequest(Save(Hero("a", 25L, 0L))));
        Assert.IsType<ConflictObjectResult>(answer.Result);
    }

    // -----------------------------------------------------------------
    // The settings
    // -----------------------------------------------------------------

    private static SeasonSettings From(string? date, string? check = null) => SeasonSettings.From(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Season:FullResetFrom"] = date, ["Season:CheckLevels"] = check }).Build());

    [Fact]
    public void TheDate_IsReadAsUtc_AndAWrongOneStopsTheServer()
    {
        Assert.Null(From(null).FullResetFrom);
        Assert.Null(From(" ").FullResetFrom);
        Assert.False(From(null).ResetsInFull(DateTime.MaxValue));
        var from = From("2027-01-31T18:00Z");
        Assert.False(from.ResetsInFull(new DateTime(2027, 1, 31, 17, 59, 59, DateTimeKind.Utc)));
        Assert.True(from.ResetsInFull(new DateTime(2027, 1, 31, 18, 0, 0, DateTimeKind.Utc)));
        Assert.Equal(LevelCheck.LogOnly, From(null, "logonly").CheckLevels);
        Assert.Throws<InvalidOperationException>(() => From("next Thursday"));
        Assert.Throws<InvalidOperationException>(() => From(null, "sometimes"));
        Assert.Throws<InvalidOperationException>(() => From(null, "7"));
    }
}
