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
            Assert.Equal(level, CharacterProgression.LevelFor(cost, CharacterProgression.MaxLevel, out long left));
            Assert.Equal(0, left);
            if (level > 1) Assert.Equal(level - 1, CharacterProgression.LevelFor(cost - 1, CharacterProgression.MaxLevel, out _));
        }
        Assert.Equal(1, CharacterProgression.LevelFor(-5, CharacterProgression.MaxLevel, out long none));
        Assert.Equal(0, none);
    }

    /// <summary>The heavy player: every party size, thousands of fights on end, the cap lifted three times on the way, paid and split as the game does it.</summary>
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
        var notes = new List<long>();
        for (int fight = 0; fight < 6000; fight++)
        {
            if (fight is 900 or 2500 or 4000) notes.Add(earned);
            long cap = CharacterProgression.CapFor(notes.Count);
            long pay = dice.Next(6) == 0 ? dice.Next(1, 4) : dice.Next(50, 60_000);
            earned += pay;
            long share = Math.Max(1, pay / party);   // RunRewardApplier.ShareOf
            // Whoever goes, the first hero always does.
            foreach (int who in Enumerable.Range(1, 5).OrderBy(_ => dice.Next()).Take(party - 1).Append(0))
            {
                have[who] += share;                  // GameCharacter.AppylyExperience
                while (!CharacterProgression.IsAtCap(level[who], cap) && CharacterProgression.RequiredExperienceFor(level[who]) is var need && have[who] >= need)
                {
                    have[who] -= need;
                    level[who]++;
                }
                if (CharacterProgression.IsAtCap(level[who], cap)) have[who] = 0;
            }
            var save = Save(Enumerable.Range(0, 6).Select(i => (JsonNode)Hero($"h{i}", level[i], have[i])).ToArray());
            Assert.Empty(HeroLevels.HoldTo(save, CharacterProgression.MostHeld(earned, notes), cap, _content.HeroTemplates));
        }
        Assert.True(level[0] > CharacterProgression.FirstCap);
    }

    [Fact]
    public void LastSeasonsHero_IsPutDownToWhatWasPaid_WithTheHealthOfThatLevel()
    {
        long earned = CharacterProgression.CumulativeExperienceFor(3) + 10;
        var save = Save(Hero("old", 25L, 500L), Hero("new", 3L, 10L));

        var lowered = Assert.Single(HeroLevels.HoldTo(save, earned, CharacterProgression.FirstCap, _content.HeroTemplates));

        Assert.Equal(new LoweredHero("old", 25, 500, 3, 10), lowered);
        var hero = save["Characters"]![0]!;
        Assert.Equal(3, (long)hero["Level"]!);
        Assert.Equal(10, (long)hero["CurrentExperience"]!);
        Assert.Equal(CharacterProgression.RequiredExperienceFor(3), (long)hero["RequiredExperienceToLevel"]!);
        Assert.Equal(120, (long)hero["MaxHealth"]!["BaseValue"]!);
        Assert.Equal(120, (long)hero["MaxHealth"]!["AdjustedBaseValue"]!);
        // One within its means has its own level's too, whatever the save said.
        Assert.Equal(120, (long)save["Characters"]![1]!["MaxHealth"]!["AdjustedBaseValue"]!);
    }

    [Fact]
    public void ALevelWrittenAnotherWay_OrPaidForWithADebt_IsSeenToo()
    {
        Assert.Single(HeroLevels.HoldTo(Save(Hero("a", 25.0, 0L)), 0, CharacterProgression.FirstCap, null));
        Assert.Single(HeroLevels.HoldTo(Save(Hero("a", 25, 0)), 0, CharacterProgression.FirstCap, null));
        Assert.Single(HeroLevels.HoldTo(Save(Hero("a", 25L, -9_000_000L)), 0, CharacterProgression.FirstCap, null));
        Assert.Single(HeroLevels.HoldTo(Save(Hero("a", 1L, long.MaxValue)), 0, CharacterProgression.FirstCap, null));
        Assert.Single(HeroLevels.HoldTo(Save(Hero("a", 1e300, 0L)), 0, CharacterProgression.FirstCap, null));
        Assert.Empty(HeroLevels.HoldTo(Save(Hero("a", 1L, 0L)), 0, CharacterProgression.FirstCap, null));
        foreach (var odd in new JsonNode?[] { null, new JsonArray(), new JsonObject(), new JsonObject { ["Characters"] = 4 }, Save(JsonValue.Create(3)) })
            Assert.Empty(HeroLevels.HoldTo(odd, 0, CharacterProgression.FirstCap, null));
    }

    [Fact]
    public void LogOnly_ChangesNothing()
    {
        var save = Save(Hero("a", 25L, 0L));
        Assert.Single(HeroLevels.HoldTo(save, 0, CharacterProgression.FirstCap, _content.HeroTemplates, enforce: false));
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

    private PlayerGameDataController Controller(string? season, SeasonSettings? settings = null, ApplicationDbContext? db = null)
    {
        db ??= _db;
        var wallet = new MaterialWalletService(db, _log, NullLogger<MaterialWalletService>.Instance);
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, Player) }, "test")),
        };
        if (season != null) http.Request.Headers[SeasonBellFilter.Header] = season;
        return new PlayerGameDataController(db, new PlayerSaveValidator(_content),
            new TavernService(db, _content, wallet, new GoldService(db, _log, NullLogger<GoldService>.Instance), _log, NullLogger<TavernService>.Instance), _log,
            new ItemLedgerService(db, _log, NullLogger<ItemLedgerService>.Instance), _content, seasonSettings: settings)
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
        var realm = await ResetRealmAsync(0);
        await Gold.AddExperienceAsync(realm, Player, CharacterProgression.CumulativeExperienceFor(9));
        Assert.Equal(9, await LevelAfterAsync(realm, "2", Save(Hero("a", 9L, 0L))));
        Assert.DoesNotContain(_log.Lines, e => e.Category == "SAVE-LEVEL-UNPAID");

        Assert.Equal(9, await LevelAfterAsync(realm, "2", Save(Hero("a", 25L, 0L))));
        Assert.Contains(_log.Lines, e => e.Category == "SAVE-LEVEL-UNPAID");
    }

    /// <summary>Lowered and raised again, a hero would unlearn everything for nothing.</summary>
    [Fact]
    public async Task ASaveCannotLowerALevel()
    {
        var realm = await ResetRealmAsync(0);
        await Gold.AddExperienceAsync(realm, Player, CharacterProgression.CumulativeExperienceFor(9));
        Assert.Equal(9, await LevelAfterAsync(realm, "2", Save(Hero("a", 9L, 0L))));
        Assert.Equal(9, await LevelAfterAsync(realm, "2", Save(Hero("a", 1L, 0L))));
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
    // A save that reads as one thing and fights as another
    // -----------------------------------------------------------------

    private const string Strong = """ "Id":"a","LinkName":"TestHero","MaxHealth":{"BaseValue":9000000,"AdjustedBaseValue":9000000} """;

    /// <summary>Asked of the reader that prices power, after the database has had it: jsonb puts the names in its own order.</summary>
    [PostgresTheory]
    [InlineData("{\"Characters\":[{\"Level\":\"30\",HERO}]}")]
    [InlineData("{\"Characters\":[{\"Level\":1,\"level\":30,HERO}]}")]
    [InlineData("{\"Characters\":[{\"LEVEL\":30,\"Level\":1,HERO}]}")]
    [InlineData("{\"Characters\":[{\"level\":30,HERO}]}")]
    [InlineData("{\"Characters\":[{\"Level\":1,HERO}],\"characters\":[{\"Level\":30,HERO}]}")]
    [InlineData("{\"Characters\":[{\"Level\":1,HERO,\"maxHealth\":{\"AdjustedBaseValue\":9000000}}]}")]
    [InlineData("{\"Characters\":[{\"Level\":1,HERO,\"talents\":{\"thick-skin\":3}}]}")]
    [InlineData("{\"Characters\":[{\"Level\":30,HERO},{\"Level\":30,HERO}]}")]
    public async Task NoSpelling_GetsPowerPastTheCheck(string save)
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        await using var db = scratch.Context();
        var realm = await db.AddInstanceAsync();
        realm.FullResetSeason = 1;   // and no purse: a newcomer who has not opened the map
        db.Users.Add(new ApplicationUser { Id = Player, UserName = "Player" });
        db.PlayerGameData.Add(new PlayerGameData { GameInstanceId = realm.Id, UserId = Player, Season = 1, GameData = RealmMembershipService.NoSaveYet });
        await db.SaveChangesAsync();

        var posted = System.Text.Json.JsonSerializer.Deserialize<object>(save.Replace("HERO", Strong))!;
        Assert.IsType<OkObjectResult>((await Controller("1", db: db).SaveMyPlayerData(realm.Id, new SavePlayerGameDataRequest(posted))).Result);

        await using var later = scratch.Context();
        var read = await MarchingArmy.LoadPlayerSaveAsync(later, NullLogger.Instance, realm.Id, Player);
        Assert.NotEmpty(read!.Characters);
        Assert.All(read.Characters, h => Assert.True(h.Level <= 1, $"level {h.Level}"));
        Assert.All(read.Characters, h => Assert.Equal(100, h.MaxHealth.AdjustedBaseValue));
        Assert.All(read.Characters, h => Assert.True(h.Talents == null || h.Talents.Count == 0));
    }

    [Theory]
    [InlineData("{\"Characters\":{\"$values\":[{\"Id\":\"a\",\"Level\":30}]}}")]
    [InlineData("{\"Characters\":[{\"Id\":\"a\",\"Id\":\"b\"}]}")]
    [InlineData("{\"Characters\":[{\"Id\":\"a\",\"Level\":{}}],\"InventoryItems\":\"x\"}")]
    public async Task ASaveThatIsNotOne_IsRefused_AndTheOldOneStays(string save)
    {
        var realm = await ResetRealmAsync(0);
        var posted = System.Text.Json.JsonSerializer.Deserialize<object>(save)!;
        Assert.IsType<BadRequestObjectResult>((await Controller("2").SaveMyPlayerData(realm, new SavePlayerGameDataRequest(posted))).Result);
        Assert.Contains("\"a\"", (await _db.PlayerGameData.AsNoTracking().SingleAsync()).GameData);
    }

    /// <summary>What the game itself writes passes unchanged, with whatever other systems keep in it.</summary>
    [Fact]
    public void AnHonestSave_IsLeftExactlyAsItIs()
    {
        var hero = TestSave.Character("a", 12);
        hero.Talents = new Dictionary<string, int> { ["thick-skin"] = 2 };
        hero.Abilities.Add(new StateManagement.Models.AbilitySaveData { AbilityLinkName = "x", Level = 2 });
        hero.Equipment = new StateManagement.Models.EquipmentSaveData { WeaponSlotItemId = "w" };
        var roster = TestSave.Roster(hero);
        roster.InventoryItems.Add(new StateManagement.Models.ItemSaveData { Id = "w", ItemName = "Sword" });
        roster.CapturedCharacters.Add(new StateManagement.Models.CapturedCharacterSaveData { CharacterId = "b" });
        var save = (JsonObject)TestSave.AsNode(roster);
        save["Discoveries"] = new JsonArray("wolf");
        save["DiscoveredLocationIds"] = new JsonArray("r1");
        string before = save.ToJsonString();
        SaveShape.Tidy(save);
        Assert.Equal(before, save.ToJsonString());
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
        Assert.Throws<InvalidOperationException>(() => From(null, "Enforce,LogOnly"));
        Assert.Throws<InvalidOperationException>(() => From("01/02/2027"));
        Assert.Throws<InvalidOperationException>(() => From("18:00"));
        Assert.Equal(new DateTime(2027, 1, 31, 0, 0, 0, DateTimeKind.Utc), From("2027-01-31").FullResetFrom);
    }
}
