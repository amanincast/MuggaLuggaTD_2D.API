using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Controllers;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>A realm's level cap: lifted by the fall of a world's last lord, for everyone, and bought past only with what is won after (worlds-story §5).</summary>
public class RealmLevelsTests : IDisposable
{
    private const string Player = TestIds.Player;
    private static readonly LevelCapSettings On = new(true);
    private static readonly long To30 = CharacterProgression.CumulativeExperienceFor(30);

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeSessionLog _log = new();
    private readonly FakeGameContent _content = new();

    public void Dispose() => _db.Dispose();

    private GoldService Gold => new(_db, _log, NullLogger<GoldService>.Instance);

    private async Task<GameInstance> RealmAsync(long? earned, bool reset = true)
    {
        var realm = await _db.AddInstanceAsync();
        realm.FullResetSeason = reset ? 1 : 0;
        _db.PlayerGold.Add(new PlayerGold { GameInstanceId = realm.Id, UserId = Player, ExperienceEarned = earned });
        await _db.SaveChangesAsync();
        return realm;
    }

    private Task<bool> LiftAsync(Guid realm, int lift, LevelCapSettings? settings = null) =>
        RealmLevels.LiftAsync(_db, _log, settings ?? On, realm, lift, DateTime.UtcNow);

    private Task<PlayerGold> PurseAsync(Guid realm, string user = Player) =>
        _db.PlayerGold.AsNoTracking().SingleAsync(g => g.GameInstanceId == realm && g.UserId == user);

    private async Task<(long Level, long Experience, long Cap)> SaveAsync(Guid realm, long level, long experience)
    {
        var wallet = new MaterialWalletService(_db, _log, NullLogger<MaterialWalletService>.Instance);
        var controller = new PlayerGameDataController(_db, new PlayerSaveValidator(_content),
            new TavernService(_db, _content, wallet, Gold, _log, NullLogger<TavernService>.Instance), _log,
            new ItemLedgerService(_db, _log, NullLogger<ItemLedgerService>.Instance), _content);
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, Player) }, "test")) };
        http.Request.Headers[SeasonBellFilter.Header] = "1";
        controller.ControllerContext = new ControllerContext { HttpContext = http };
        if (!await _db.PlayerGameData.AnyAsync(p => p.GameInstanceId == realm && p.UserId == Player))
        {
            _db.PlayerGameData.Add(new PlayerGameData { GameInstanceId = realm, UserId = Player, Season = 1, GameData = "{}" });
            await _db.SaveChangesAsync();
        }
        var save = new JsonObject { ["Characters"] = new JsonArray(new JsonObject { ["Id"] = "a", ["LinkName"] = "TestHero", ["Level"] = level, ["CurrentExperience"] = experience }) };
        var answer = Assert.IsType<OkObjectResult>((await controller.SaveMyPlayerData(realm, new SavePlayerGameDataRequest(save))).Result);
        var hero = JsonNode.Parse((await _db.PlayerGameData.AsNoTracking().SingleAsync(p => p.GameInstanceId == realm && p.UserId == Player)).GameData)!["Characters"]![0]!;
        return ((long)hero["Level"]!, (long)hero["CurrentExperience"]!, ((PlayerGameDataResponse)answer.Value!).LevelCap);
    }

    [Fact]
    public async Task UntilItIsSwitchedOn_NothingLiftsTheCap()
    {
        Assert.False(new LevelCapSettings().Lifts);
        var realm = await RealmAsync(To30 * 3);
        Assert.False(await LiftAsync(realm.Id, RealmLevels.Sovereign, new LevelCapSettings()));
        Assert.Equal(30, await RealmLevels.CapAsync(_db, realm.Id));
        Assert.Equal(30, (await SaveAsync(realm.Id, 34, 0)).Level);
    }

    [Fact]
    public async Task TheFirstFall_LiftsItOnce_AndNotesWhatEveryoneHadEarned()
    {
        var realm = await RealmAsync(5000);
        var other = new GameInstance { Name = "Another", OwnerId = realm.OwnerId };
        _db.GameInstances.Add(other);
        _db.PlayerGold.Add(new PlayerGold { GameInstanceId = other.Id, UserId = Player, ExperienceEarned = 7000 });
        await _db.SaveChangesAsync();

        Assert.True(await LiftAsync(realm.Id, RealmLevels.Sovereign));
        await Gold.AddExperienceAsync(realm.Id, Player, 300);
        await Gold.AddExperienceAsync(realm.Id, "newcomer", 40);
        Assert.False(await LiftAsync(realm.Id, RealmLevels.Sovereign));

        Assert.Equal(35, await RealmLevels.CapAsync(_db, realm.Id));
        Assert.Equal((5300, 5000), ((await PurseAsync(realm.Id)).ExperienceEarned, (await PurseAsync(realm.Id)).EarnedAtLift1));
        Assert.Equal(new long[] { 0 }, (await PurseAsync(realm.Id, "newcomer")).EarnedAtLifts(1));
        Assert.Equal(30, await RealmLevels.CapAsync(_db, other.Id));
        Assert.Null((await PurseAsync(other.Id)).EarnedAtLift1);

        Assert.True(await LiftAsync(realm.Id, RealmLevels.LordOfDeath));
        Assert.Equal(new long[] { 5000, 5300 }, (await PurseAsync(realm.Id)).EarnedAtLifts(2));
        Assert.Equal(40, await RealmLevels.CapAsync(_db, realm.Id));
        Assert.False(await LiftAsync(realm.Id, 4));
    }

    [Fact]
    public async Task ExperienceWonAtTheOldCap_BuysNoLevelPastIt()
    {
        var realm = await RealmAsync(To30 * 5);
        await LiftAsync(realm.Id, RealmLevels.Sovereign);

        Assert.Equal((30, 0, 35), await SaveAsync(realm.Id, 34, 0));

        long next = CharacterProgression.RequiredExperienceFor(30);
        await Gold.AddExperienceAsync(realm.Id, Player, next + 9);
        Assert.Equal((31, 9, 35), await SaveAsync(realm.Id, 31, 9));
        Assert.Equal((31, 9, 35), await SaveAsync(realm.Id, 45, 0));
    }

    [Fact]
    public async Task ARealmThatNeverCounted_CountsFromTheLift_SoNobodyWritesTheirNewLevels()
    {
        var realm = await RealmAsync(null, reset: false);
        Assert.Equal((30, 0, 30), await SaveAsync(realm.Id, 30, 9_000_000));
        _db.PlayerGameData.Add(new PlayerGameData { GameInstanceId = realm.Id, UserId = "no purse", Season = 1, GameData = "{}" });
        await _db.SaveChangesAsync();

        await LiftAsync(realm.Id, RealmLevels.Sovereign);

        Assert.Equal((30, 0, 35), await SaveAsync(realm.Id, 30, 0));
        Assert.Equal((30, 0, 35), await SaveAsync(realm.Id, 35, 0));
        await Gold.AddExperienceAsync(realm.Id, Player, CharacterProgression.RequiredExperienceFor(30));
        Assert.Equal((31, 0, 35), await SaveAsync(realm.Id, 31, 0));
        Assert.Equal(To30, (await PurseAsync(realm.Id, "no purse")).ExperienceEarned);
        await Gold.AddExperienceAsync(realm.Id, "newcomer", 40);
        Assert.Equal(40, (await PurseAsync(realm.Id, "newcomer")).ExperienceEarned);
    }

    /// <summary>A fight counts, and is told, under the cap of its own time, however many lifts came before it was settled.</summary>
    [Fact]
    public async Task AFightSettledAfterTwoLifts_CountsBeforeThoseItWasFoughtBefore()
    {
        var realm = await RealmAsync(0);
        DateTime first = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), second = first.AddDays(5);
        await RealmLevels.LiftAsync(_db, _log, On, realm.Id, 1, first);
        await RealmLevels.LiftAsync(_db, _log, On, realm.Id, 2, second);
        var fights = new[] { (At: first.AddHours(-1), Pay: 100L), (At: first.AddHours(1), Pay: 20L), (At: second.AddHours(1), Pay: 3L) };

        await Gold.AddExperienceAsync(realm.Id, Player, 123, lifted => fights.Where(f => f.At < lifted).Sum(f => f.Pay));

        Assert.Equal(new long[] { 100, 120 }, (await PurseAsync(realm.Id)).EarnedAtLifts(2));
        var lifts = await RealmLevels.LiftsAsync(_db, realm.Id);
        Assert.Equal(new long[] { 30, 35, 40 }, fights.Select(f => lifts.CapAt(f.At)));
    }

    /// <summary>A lift that races a claim: each purse's note and count must both be right, whichever comes first.</summary>
    [PostgresFact]
    public async Task ALiftAndClaimsAtOnce_LoseNothing()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context())
        {
            var made = await seed.AddInstanceAsync();
            made.FullResetSeason = 1;
            realm = made.Id;
            seed.PlayerGold.Add(new PlayerGold { GameInstanceId = realm, UserId = Player, ExperienceEarned = 0 });
            await seed.SaveChangesAsync();
        }
        async Task PayAsync()
        {
            await using var db = scratch.Context();
            await new GoldService(db, _log, NullLogger<GoldService>.Instance).AddExperienceAsync(realm, Player, 100);
        }
        async Task LiftNowAsync()
        {
            await using var db = scratch.Context();
            Assert.True(await RealmLevels.LiftAsync(db, _log, On, realm, RealmLevels.Sovereign, DateTime.UtcNow));
        }
        await Task.WhenAll(PayAsync(), LiftNowAsync(), PayAsync());

        await using var check = scratch.Context();
        var purse = await check.PlayerGold.SingleAsync();
        Assert.Equal(200, purse.ExperienceEarned);
        Assert.Contains(purse.EarnedAtLift1!.Value, new long[] { 0, 100, 200 });
        Assert.Equal(1, (await check.GameInstances.SingleAsync()).LevelLifts);
    }
}
