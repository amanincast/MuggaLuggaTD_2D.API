using System.Text.Json;
using System.Text.Json.Nodes;
using Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// The full season reset (season-reset.md §3 and §7, Unity repo): the people stay, their power goes, and only in a season
/// that ends on or after its date. How a close is done at all is in <see cref="SeasonCloseTests"/>.
/// </summary>
public class SeasonResetTests : IDisposable
{
    private const string Player = TestIds.Player;

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeSessionLog _log = new();
    private readonly FakeGameContent _content = new()
    {
        HeroTemplates = new Dictionary<string, HeroTemplate> { ["Warrior_1"] = new("Warrior", 200, 0.08f), ["Mage_1"] = new("Mage", 90, 0.04f) },
        DroppableItems = new[]
        {
            new ItemTemplate { ItemName = "Sword", ItemType = ItemTypes.Weapon, Classes = new List<string> { "Warrior" } },
            new ItemTemplate { ItemName = "Staff", ItemType = ItemTypes.Weapon, Classes = new List<string> { "Mage" } },
            new ItemTemplate { ItemName = "Helm", ItemType = ItemTypes.Helmet },
        },
    };

    public void Dispose() => _db.Dispose();

    private static readonly SeasonSettings Always = new(DateTime.UtcNow.AddYears(-1));

    private SeasonScoreService Seasons(ApplicationDbContext db, SeasonSettings? settings = null)
    {
        var items = new ItemLedgerService(db, _log, NullLogger<ItemLedgerService>.Instance);
        var wallet = new MaterialWalletService(db, _log, NullLogger<MaterialWalletService>.Instance);
        return new SeasonScoreService(db, new GoldService(db, _log, NullLogger<GoldService>.Instance),
            new WorldProvisioningService(db, NullLogger<WorldProvisioningService>.Instance), new FakeHubContext(), _log,
            NullLogger<SeasonScoreService>.Instance, content: _content, items: items,
            letters: new LetterService(db, new FakeHubContext(), NullLogger<LetterService>.Instance, TimeProvider.System),
            reset: new SeasonResetService(db, _content, items, wallet, _log, NullLogger<SeasonResetService>.Instance),
            settings: settings ?? Always);
    }

    private static JsonObject Hero(string id, string sheet, long level) => new()
    {
        ["Id"] = id, ["CharacterName"] = $"Name of {id}", ["LinkName"] = sheet, ["SignatureId"] = "sig", ["Rarity"] = 3, ["Level"] = level,
        ["CurrentExperience"] = 77, ["RequiredExperienceToLevel"] = 9, ["DamageTaken"] = 12, ["TalentDirection"] = "tank", ["FreeRespecUsed"] = true,
        ["Talents"] = new JsonObject { ["thick-skin"] = 3 }, ["Equipment"] = new JsonObject { ["HeadSlotItemId"] = "old-helm" },
        ["MaxHealth"] = new JsonObject { ["BaseValue"] = 5000, ["AdjustedBaseValue"] = 5000 },
        ["Abilities"] = new JsonArray(new JsonObject { ["AbilityLinkName"] = "x", ["Level"] = 4, ["AppliedUpgrades"] = new JsonArray(new JsonObject()) }),
    };

    /// <summary>
    /// A realm whose season ended <paramref name="daysAgo"/> days ago, with six heroes, something of everything, and a
    /// first company that is not the party last led.
    /// </summary>
    private async Task<Guid> OverdueAsync(ApplicationDbContext db, double daysAgo = 1, string? save = null)
    {
        var realm = await db.AddInstanceAsync();
        realm.SeasonLengthDays = 7;
        realm.SeasonStartedAt = DateTime.UtcNow.AddDays(-7 - daysAgo);
        var id = realm.Id;
        db.Users.Add(new ApplicationUser { Id = Player, UserName = "Player" });
        // Land that earned for as long as nobody came.
        db.PlayerGold.Add(new PlayerGold { GameInstanceId = id, UserId = Player, SettledGold = 5000, GoldPerHour = 100, LastSettledAt = realm.SeasonStartedAt });
        db.MarketOrders.Add(new MarketOrder { GameInstanceId = id, BuyerId = Player, MaterialName = "Iron Ore", Quantity = 5, UnitPrice = 6, HeldGold = 30 });
        db.ItemGrants.Add(new ItemGrant { GameInstanceId = id, UserId = Player, ItemId = "old-helm", ItemJson = """{"Id":"old-helm","ItemType":1}""" });
        db.ItemLedgerStates.Add(new ItemLedgerState { GameInstanceId = id, UserId = Player });
        db.ItemHistories.Add(new ItemHistory { GameInstanceId = id, ItemId = "old-helm", UserId = Player, Kind = ItemHistoryKinds.Dropped });
        db.PlayerMaterials.Add(new PlayerMaterial { GameInstanceId = id, UserId = Player, MaterialName = "Glimmer", Quantity = 900 });
        foreach (var price in TavernService.StarterPurse)
            db.PlayerMaterials.Add(new PlayerMaterial { GameInstanceId = id, UserId = Player, MaterialName = price.MaterialName, Quantity = 700 });
        db.PlayerOtherWorlds.Add(new PlayerOtherWorld { GameInstanceId = id, UserId = Player, World = "earth" });
        db.AutoFightReports.Add(new AutoFightReport { GameInstanceId = id, UserId = Player, PartyId = Guid.NewGuid(), PartyName = "Auto", SiteId = "r1:1", Experience = 90_000 });
        db.TavernRecruits.Add(new TavernRecruit { GameInstanceId = id, UserId = Player, Slot = 0, Name = "Board", Sheet = "Mage_1", CharacterClass = "Mage", SignatureId = "sig" });
        db.TavernLures.Add(new TavernLure { GameInstanceId = id, UserId = Player });
        db.TavernStates.Add(new TavernState { GameInstanceId = id, UserId = Player, PurchasedRosterSlots = 3, RefreshesSinceClear = 4 });
        var goal = new RealmGoal { GameInstanceId = id, Day = 20261216, Target = 10 };
        db.RealmGoals.Add(goal);
        db.RealmGoalShares.Add(new RealmGoalShare { GoalId = goal.Id, UserId = Player, Count = 5 });
        db.Letters.Add(new Letter { GameInstanceId = id, UserId = Player, Kind = nameof(LetterKind.RealmGoalReached), DedupKey = "old", ItemIds = "old-helm", Detail = "kept", OccurredAt = DateTime.UtcNow });
        for (int i = 0; i < 3; i++)
            db.HiredWorkers.Add(new HiredWorker { GameInstanceId = id, UserId = Player, Name = $"Worker {i}", HoursWorked = WorkerLevelRules.HoursAt(6 + i) });
        db.HiredCharacters.Add(new HiredCharacter { GameInstanceId = id, UserId = Player, CharacterId = "m1", Name = "M", Sheet = "Mage_1", CharacterClass = "Mage", SignatureId = "sig" });
        db.PlayerParties.AddRange(
            new PlayerParty { GameInstanceId = id, UserId = Player, Name = "Side", SortOrder = 2, CharacterIdsJson = "[\"w9\"]" },
            new PlayerParty { GameInstanceId = id, UserId = Player, Name = "Vanguard", SortOrder = 1, CharacterIdsJson = "[\"m1\",\"w2\",\"gone\"]" });
        await db.SaveChangesAsync();
        await db.AddWorldAsync(id, TestWorld.Blob(TestWorld.OwnedBy(Player, "r1"), TestWorld.OwnedBy(TestIds.Owner, "r2")));
        await db.AddPlayerSaveAsync(id, Player, save ?? new JsonObject
        {
            ["Username"] = "Player", ["LastSaveTime"] = "2026-12-01T10:00:00", [TalentService.Kept] = new JsonObject { ["gone"] = new JsonObject { ["FreeRespecUsed"] = true } }, ["FieldGuide"] = new JsonArray("wolf"),
            ["Characters"] = new JsonArray(Hero("w1", "Warrior_1", 25), Hero("m1", "Mage_1", 30), Hero("w2", "Warrior_1", 9), Hero("w9", "Warrior_1", 4), Hero("w3", "Warrior_1", 2)),
            ["ActiveCharacterIds"] = new JsonArray("w9"),
            ["InventoryItems"] = new JsonArray(new JsonObject { ["Id"] = "old-helm", ["ItemType"] = 1, ["EquippedByCharacterId"] = "w1" }),
            ["CapturedCharacters"] = new JsonArray(new JsonObject { ["CharacterId"] = "w3" }), ["DiscoveredLocationIds"] = new JsonArray("r1"),
        }.ToJsonString());
        return id;
    }

    private static async Task<JsonObject> SaveOfAsync(ApplicationDbContext db, string user = Player) =>
        (JsonObject)JsonNode.Parse((await db.PlayerGameData.AsNoTracking().SingleAsync(p => p.UserId == user)).GameData)!;

    // -----------------------------------------------------------------
    // What stays and what goes
    // -----------------------------------------------------------------

    private async Task AssertResetAsync(ApplicationDbContext db)
    {
        var realm = await db.GameInstances.AsNoTracking().SingleAsync();
        Assert.Equal(2, realm.SeasonNumber);
        Assert.Equal(2, realm.FullResetSeason);

        var save = await SaveOfAsync(db);
        var heroes = save["Characters"]!.AsArray().Select(h => h!.AsObject()).ToDictionary(h => (string)h["Id"]!);
        Assert.Equal(5, heroes.Count);
        Assert.Null(save[TalentService.Kept]);
        foreach (var (id, hero) in heroes)
        {
            Assert.Equal(1, (long)hero["Level"]!);
            Assert.Equal(0, (long)hero["CurrentExperience"]!);
            Assert.Equal(CharacterProgression.RequiredExperienceFor(1), (long)hero["RequiredExperienceToLevel"]!);
            Assert.Equal(id == "m1" ? 90 : 200, (long)hero["MaxHealth"]!["AdjustedBaseValue"]!);
            Assert.Empty(hero["Talents"]!.AsObject());
            Assert.False(TalentService.ReadFreeRespecUsed(hero));
            Assert.Equal(1, (int)hero["Abilities"]![0]!["Level"]!);
            Assert.Empty(hero["Abilities"]![0]!["AppliedUpgrades"]!.AsArray());
            // Who they are stays.
            Assert.Equal($"Name of {id}", (string)hero["CharacterName"]!);
            Assert.Equal("sig", (string)hero["SignatureId"]!);
            Assert.Equal(3, (int)hero["Rarity"]!);
            Assert.Equal("tank", (string)hero["TalentDirection"]!);
        }
        Assert.Empty(save["CapturedCharacters"]!.AsArray());
        Assert.Empty(save["DiscoveredLocationIds"]!.AsArray());
        Assert.Equal("wolf", (string)save["FieldGuide"]![0]!);
        Assert.StartsWith("2026-12-01", (string)save["LastSaveTime"]!);

        // The kit: the first company, then the party last led, then the roster, four in all, each with a weapon of their class.
        var worn = save["InventoryItems"]!.AsArray().ToDictionary(i => (string)i!["EquippedByCharacterId"]!, i => i!);
        Assert.Equal(new[] { "m1", "w1", "w2", "w9" }, worn.Keys.OrderBy(k => k, StringComparer.Ordinal));
        foreach (var (id, weapon) in worn)
        {
            Assert.Equal(id == "m1" ? "Staff" : "Sword", (string)weapon["ItemName"]!);
            Assert.Equal((int)ItemRarityTypes.Common, (int)weapon["Rarity"]!);
            Assert.Equal((string)weapon["Id"]!, (string)heroes[id]["Equipment"]!["WeaponSlotItemId"]!);
        }
        // It is the ledger's too, so the next save keeps it, and nothing else.
        var grants = await db.ItemGrants.AsNoTracking().Where(g => g.UserId == Player).ToListAsync();
        Assert.Equal(worn.Values.Select(w => (string)w["Id"]!).Order(), grants.Select(g => g.ItemId).Order());
        Assert.False(ItemLedgerService.Reconcile(save, grants).Changed);

        Assert.Equal(TavernService.StarterPurse.Select(m => (m.MaterialName, m.Quantity)).Order(),
            (await db.PlayerMaterials.AsNoTracking().Where(m => m.UserId == Player).ToListAsync()).Select(m => (m.MaterialName, m.Quantity)).Order());

        var purse = await db.PlayerGold.AsNoTracking().SingleAsync(g => g.UserId == Player);
        Assert.InRange(purse.SettledGold, 0, 1);   // not a day of the old land's rate, nor the order's 30
        Assert.Equal(0, purse.ExperienceEarned);

        Assert.Empty(await db.PlayerOtherWorlds.ToListAsync());
        Assert.Empty(await db.AutoFightReports.ToListAsync());
        Assert.Empty(await db.TavernRecruits.ToListAsync());
        Assert.Empty(await db.TavernLures.ToListAsync());
        Assert.Empty(await db.RealmGoals.ToListAsync());
        Assert.Empty(await db.RealmGoalShares.ToListAsync());
        Assert.DoesNotContain(await db.ItemHistories.ToListAsync(), h => h.ItemId == "old-helm");
        var tavern = await db.TavernStates.AsNoTracking().SingleAsync();
        Assert.Equal((3, 0), (tavern.PurchasedRosterSlots, tavern.RefreshesSinceClear));
        var letter = await db.Letters.AsNoTracking().SingleAsync(l => l.DedupKey == "old");
        Assert.Equal(("kept", null), (letter.Detail, letter.ItemIds));

        var workers = await db.HiredWorkers.AsNoTracking().ToListAsync();
        Assert.Equal(2, workers.Count);
        Assert.All(workers, w => Assert.Equal((1, 1), (w.Level, w.SeasonsServed)));
        Assert.Single(await db.HiredCharacters.ToListAsync());
        Assert.Contains(await db.SeasonResults.ToListAsync(), r => r.UserId == Player);
    }

    [Fact]
    public async Task ThePeopleStay_AndTheirPowerGoes()
    {
        var realm = await OverdueAsync(_db, daysAgo: 3);
        Assert.True(await Seasons(_db).EnsureSeasonCurrentAsync(realm));
        await AssertResetAsync(_db);
    }

    [PostgresFact]
    public async Task OnPostgresToo_AndAServerThatStopsAtAnyStep_LeavesEverybodyAsTheyWere()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await OverdueAsync(seed);

        for (int step = 1; ; step++)
        {
            Assert.True(step < 80, "the close never got through");
            await using var db = scratch.Context(new FailsAt(step));
            try
            {
                Assert.True(await Seasons(db).EnsureSeasonCurrentAsync(realm));
                break;
            }
            catch (InvalidOperationException) { }

            await using var check = scratch.Context();
            Assert.Equal(0, (await check.GameInstances.SingleAsync()).FullResetSeason);
            Assert.Equal(25, (long)(await SaveOfAsync(check))["Characters"]![0]!["Level"]!);
            Assert.Equal("old-helm", (await check.ItemGrants.SingleAsync()).ItemId);
            Assert.Equal(5000, (await check.PlayerGold.SingleAsync(g => g.UserId == Player)).SettledGold);
            Assert.Equal(900, (await check.PlayerMaterials.SingleAsync(m => m.MaterialName == "Glimmer")).Quantity);
            Assert.Equal(3, await check.HiredWorkers.CountAsync());
        }
        await using var after = scratch.Context();
        await AssertResetAsync(after);
    }

    [PostgresFact]
    public async Task ASaveUnderWayAtTheBell_IsWaitedFor()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await OverdueAsync(seed);

        // Another request has written a save, a new hero in it, and not committed yet.
        await using var saving = scratch.Context();
        await using var theirs = await saving.Database.BeginTransactionAsync();
        var row = await saving.PlayerGameData.SingleAsync();
        var save = (JsonObject)JsonNode.Parse(row.GameData)!;
        save["Characters"]!.AsArray().Add(Hero("w10", "Warrior_1", 8));
        row.GameData = save.ToJsonString();
        await saving.SaveChangesAsync();

        await using var db = scratch.Context();
        var close = Seasons(db).EnsureSeasonCurrentAsync(realm);
        await Task.Delay(500);
        Assert.False(close.IsCompleted);
        await theirs.CommitAsync();
        Assert.True(await close.WaitAsync(TimeSpan.FromSeconds(20)));

        await using var check = scratch.Context();
        var heroes = (await SaveOfAsync(check))["Characters"]!.AsArray();
        Assert.Equal(6, heroes.Count);
        Assert.All(heroes, h => Assert.Equal(1, (long)h!["Level"]!));
    }

    // -----------------------------------------------------------------
    // The date
    // -----------------------------------------------------------------

    [Theory]
    [InlineData(null)]
    [InlineData(-0.5)]   // the date is after the season's end, though before the close: the season ended in time
    public async Task ASeasonThatEndedBeforeTheDate_OrWithNoDate_ChangesNobody(double? fromDaysAgo)
    {
        var realm = await OverdueAsync(_db, daysAgo: 1);
        var settings = fromDaysAgo is { } d ? new SeasonSettings(DateTime.UtcNow.AddDays(d)) : new SeasonSettings();
        Assert.True(await Seasons(_db, settings).EnsureSeasonCurrentAsync(realm));

        var closed = await _db.GameInstances.AsNoTracking().SingleAsync();
        Assert.Equal((2, 0), (closed.SeasonNumber, closed.FullResetSeason));
        var save = await SaveOfAsync(_db);
        Assert.Equal(25, (long)save["Characters"]![0]!["Level"]!);
        Assert.Equal("old-helm", (string)save["InventoryItems"]![0]!["Id"]!);
        Assert.Equal(900, (await _db.PlayerMaterials.SingleAsync(m => m.MaterialName == "Glimmer")).Quantity);
        Assert.True((await _db.PlayerGold.SingleAsync(g => g.UserId == Player)).SettledGold >= 5030);
        Assert.Null((await _db.PlayerGold.SingleAsync(g => g.UserId == Player)).ExperienceEarned);
        // The one thing an ordinary close does take: the other worlds lock again (Mike, 2026-12-18, long-road §8).
        Assert.Empty(await _db.PlayerOtherWorlds.ToListAsync());
        Assert.Contains(await _db.HiredWorkers.ToListAsync(), w => w.Level > 1);
    }

    [Fact]
    public async Task AnOrdinaryCloseAfterAFullReset_LeavesTheCountAndTheMarkAlone()
    {
        var realm = await OverdueAsync(_db);
        var instance = await _db.GameInstances.SingleAsync();
        instance.FullResetSeason = 1;
        (await _db.PlayerGold.SingleAsync()).ExperienceEarned = 1234;
        (await _db.PlayerGold.SingleAsync()).EarnedAtLift1 = 1000;
        instance.LevelLifts = 1;
        await _db.SaveChangesAsync();

        Assert.True(await Seasons(_db, new SeasonSettings()).EnsureSeasonCurrentAsync(realm));
        Assert.Equal(1, (await _db.GameInstances.AsNoTracking().SingleAsync()).FullResetSeason);
        Assert.Equal(1234, (await _db.PlayerGold.AsNoTracking().SingleAsync(g => g.UserId == Player)).ExperienceEarned);
        // Heroes keep their levels at such a close, so the cap they stand under stays too.
        Assert.Equal(1, (await _db.GameInstances.AsNoTracking().SingleAsync()).LevelLifts);
        Assert.Equal(1000, (await _db.PlayerGold.AsNoTracking().SingleAsync(g => g.UserId == Player)).EarnedAtLift1);
    }

    [Fact]
    public async Task AFullReset_PutsTheLevelCapBack()
    {
        var realm = await OverdueAsync(_db);
        var instance = await _db.GameInstances.SingleAsync();
        (instance.LevelLifts, instance.LevelLift1At, instance.LevelLift2At) = (2, DateTime.UtcNow, DateTime.UtcNow);
        var purse = await _db.PlayerGold.SingleAsync();
        (purse.ExperienceEarned, purse.EarnedAtLift1, purse.EarnedAtLift2) = (9000, 10, 20);
        await _db.SaveChangesAsync();

        Assert.True(await Seasons(_db).EnsureSeasonCurrentAsync(realm));

        instance = await _db.GameInstances.AsNoTracking().SingleAsync();
        Assert.Equal((0, null, null), (instance.LevelLifts, instance.LevelLift1At, instance.LevelLift2At));
        Assert.Equal(new long[] { 0, 0, 0 }, (await _db.PlayerGold.AsNoTracking().SingleAsync(g => g.UserId == Player)).EarnedAtLifts(3));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheDebugBell_ClosesTheWayItIsTold(bool full)
    {
        var realm = await OverdueAsync(_db);
        (await _db.GameInstances.SingleAsync()).SeasonStartedAt = DateTime.UtcNow.AddDays(-1);
        await _db.SaveChangesAsync();
        Assert.True(await Seasons(_db, full ? new SeasonSettings() : Always).DebugRingBellAsync(realm, full));
        Assert.Equal(full ? 2 : 0, (await _db.GameInstances.AsNoTracking().SingleAsync()).FullResetSeason);
    }

    // -----------------------------------------------------------------
    // The odd ones
    // -----------------------------------------------------------------

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"Characters\":{\"a\":1}}")]
    [InlineData("{}")]
    [InlineData("{\"Characters\":[{\"Id\":\"a\"}],\"InventoryItems\":[],\"ItemInventory\":{\"a\":1,\"a\":2}}")]   // .NET throws another kind for a name given twice
    public async Task WhoeverHasNoSaveThatCanBeRead_BeginsFromTheirHires_WithAWeaponWaiting(string save)
    {
        var realm = await OverdueAsync(_db, save: save);
        Assert.True(await Seasons(_db).EnsureSeasonCurrentAsync(realm));

        Assert.Equal(RealmMembershipService.NoSaveYet, (await _db.PlayerGameData.AsNoTracking().SingleAsync(p => p.UserId == Player)).GameData);
        var wallet = new MaterialWalletService(_db, _log, NullLogger<MaterialWalletService>.Instance);
        var tavern = new TavernService(_db, _content, wallet, new GoldService(_db, _log, NullLogger<GoldService>.Instance), _log, NullLogger<TavernService>.Instance);
        var (_, heroes, gear) = await tavern.ClaimStartersAsync(realm, Player);
        Assert.Equal("m1", Assert.Single(heroes).CharacterId);
        Assert.Equal("Staff", gear!.ItemName);
    }

    [Fact]
    public async Task ASecondRosterUnderAnotherSpelling_DoesNotComeThrough()
    {
        var old = new JsonObject
        {
            ["Characters"] = new JsonArray(Hero("m1", "Mage_1", 30)), ["characters"] = new JsonArray(Hero("m1", "Mage_1", 30)),
            ["inventoryItems"] = new JsonArray(new JsonObject { ["Id"] = "old-helm" }),
        };
        var realm = await OverdueAsync(_db, save: old.ToJsonString());
        Assert.True(await Seasons(_db).EnsureSeasonCurrentAsync(realm));
        var read = await MarchingArmy.LoadPlayerSaveAsync(_db, NullLogger.Instance, realm, Player);
        Assert.Equal(1, Assert.Single(read!.Characters).Level);
        Assert.Equal("Staff", Assert.Single(read.InventoryItems).ItemName);
    }

    [Fact]
    public async Task SomeoneWhoNeverPlayed_IsLeftToComeAsANewcomer()
    {
        var realm = await OverdueAsync(_db);
        await _db.AddPlayerSaveAsync(realm, "idle", RealmMembershipService.NoSaveYet);
        Assert.True(await Seasons(_db).EnsureSeasonCurrentAsync(realm));
        Assert.False(await _db.ItemGrants.AnyAsync(g => g.UserId == "idle"));
        Assert.False(await _db.PlayerMaterials.AnyAsync(g => g.UserId == "idle"));
    }

    [Fact]
    public async Task AnotherRealm_IsNotTouched()
    {
        var realm = await OverdueAsync(_db);
        var other = new GameInstance { Name = "Other", OwnerId = TestIds.Owner };
        _db.GameInstances.Add(other);
        _db.PlayerMaterials.Add(new PlayerMaterial { GameInstanceId = other.Id, UserId = Player, MaterialName = "Glimmer", Quantity = 5 });
        _db.ItemGrants.Add(new ItemGrant { GameInstanceId = other.Id, UserId = Player, ItemId = "theirs" });
        _db.PlayerGold.Add(new PlayerGold { GameInstanceId = other.Id, UserId = Player, SettledGold = 40, LastSettledAt = DateTime.UtcNow });
        var theirs = new JsonObject { ["Characters"] = new JsonArray(Hero("w1", "Warrior_1", 25)) }.ToJsonString();
        await _db.AddPlayerSaveAsync(other.Id, Player, theirs);

        Assert.True(await Seasons(_db).EnsureSeasonCurrentAsync(realm));

        Assert.Equal(5, (await _db.PlayerMaterials.SingleAsync(m => m.GameInstanceId == other.Id)).Quantity);
        Assert.Equal("theirs", (await _db.ItemGrants.SingleAsync(m => m.GameInstanceId == other.Id)).ItemId);
        Assert.Equal(40, (await _db.PlayerGold.SingleAsync(m => m.GameInstanceId == other.Id)).SettledGold);
        Assert.Equal(theirs, (await _db.PlayerGameData.SingleAsync(m => m.GameInstanceId == other.Id)).GameData);
    }

    [Theory]
    [InlineData(true, ItemPowerTier.Tier1)]
    [InlineData(false, null)]
    public async Task AChestOfAnySeason_OpensAtTierOne_OnceTheRealmWasReset(bool full, ItemPowerTier? tier)
    {
        var realm = await OverdueAsync(_db);
        _db.SeasonResults.Add(new SeasonResult { GameInstanceId = realm, UserId = Player, SeasonNumber = 0, ChestRarity = ItemRarityTypes.Rare });
        await _db.SaveChangesAsync();
        var seasons = Seasons(_db, full ? Always : new SeasonSettings());
        Assert.True(await seasons.EnsureSeasonCurrentAsync(realm));

        var (error, chest) = await seasons.OpenChestAsync(realm, Player, 0);

        Assert.Equal(SeasonScoreService.ChestError.None, error);
        Assert.Equal(ItemRarityTypes.Rare, chest!.Item.Rarity);
        if (tier != null) Assert.Equal(tier, chest.Item.PowerTier);
    }

    // -----------------------------------------------------------------
    // Every table
    // -----------------------------------------------------------------

    [Fact]
    public void EveryTable_SaysWhatAResetDoesWithIt()
    {
        var tables = _db.Model.GetEntityTypes().Select(e => e.ClrType)
            .Where(t => t.Namespace?.StartsWith("Microsoft.AspNetCore.Identity", StringComparison.Ordinal) != true).ToHashSet();
        Assert.Empty(tables.Except(SeasonTables.All.Keys).Select(t => $"{t.Name} is not in SeasonTables: decide what a new season finds in it"));
        Assert.Empty(SeasonTables.All.Keys.Except(tables).Select(t => $"{t.Name} is no table"));
        // Nothing that names a realm may be waved through as nobody's.
        Assert.Empty(SeasonTables.All.Where(t => t.Value.Fate == SeasonFate.NotARealms && t.Key.GetProperty("GameInstanceId") != null && t.Value.Why == "").Select(t => t.Key.Name));
    }

    // -----------------------------------------------------------------
    // The keepsake (D13)
    // -----------------------------------------------------------------

    private const string Treasures = """
        [{"Id":"a","ItemName":"Pot","ItemType":1,"Rarity":0,"PowerTier":1},{"Id":"b","ItemName":"Cinder Helm","ItemType":1,"Rarity":4,"PowerTier":7}]
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSeasonsBestHeroAndPiece_AreRemembered_AndToldToTheirPlayerAlone(bool inFull)
    {
        var strong = Hero("m1", "Mage_1", 30);
        strong["CharacterName"] = new string('R', 80);
        var realm = await OverdueAsync(_db, save: new JsonObject
        {
            ["Characters"] = new JsonArray(Hero("w1", "Warrior_1", 3), strong), ["InventoryItems"] = JsonNode.Parse(Treasures),
        }.ToJsonString());
        var seasons = Seasons(_db, inFull ? Always : new SeasonSettings());
        Assert.True(await seasons.EnsureSeasonCurrentAsync(realm));

        var page = (await seasons.EndedForAsync(realm, Player, unseenOnly: true))!;
        Assert.EndsWith("R, level 30", page.Mine!.BestHero);
        Assert.Equal(64, page.Mine.BestHero!.Length);
        Assert.Equal($"{(ItemRarityTypes)4} Cinder Helm, tier 7", page.Mine.BestPiece);
        Assert.All(page.FinalTable, row => Assert.Null(row.BestHero ?? row.BestPiece));
        Assert.Equal(page.Mine.BestPiece, (await seasons.HistoryForUserAsync(Player)).Single().BestPiece);
    }

    /// <summary>The game names a hero who was never named, or only by their class; the page must use the same name.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("Mage")]
    public async Task AHeroNobodyNamed_IsRememberedByTheNameTheGameShows(string stored)
    {
        var strong = Hero("m1", "Mage_1", 30);
        strong["CharacterName"] = stored;
        strong["TypeName"] = "Mage";
        var realm = await OverdueAsync(_db, save: new JsonObject { ["Characters"] = new JsonArray(Hero("w1", "Warrior_1", 3), strong) }.ToJsonString());
        Assert.True(await Seasons(_db).EnsureSeasonCurrentAsync(realm));
        var result = await _db.SeasonResults.AsNoTracking().FirstAsync(r => r.UserId == Player);
        Assert.Equal($"{Naming.ForCharacter(stored, "Mage_1", "m1", "Mage")}, level 30", result.BestHero);
        Assert.DoesNotContain("Mage, level", result.BestHero);
        Assert.Null(result.BestPiece);   // heroes and no inventory at all
    }

    /// <summary>The database refuses half an emoji, and a refused name would keep the whole realm's season from closing.</summary>
    [PostgresFact]
    public async Task ANameCutInsideAnEmoji_DoesNotKeepTheSeasonFromClosing()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var strong = Hero("m1", "Mage_1", 30);
        strong["CharacterName"] = new string('R', 53) + "\U0001F600 and more";
        Guid realm;
        await using (var seed = scratch.Context())
        {
            realm = await OverdueAsync(seed, save: new JsonObject { ["Characters"] = new JsonArray(strong) }.ToJsonString());
            (await seed.GameInstances.SingleAsync()).Name = new string('W', 63) + "\U0001F600";
            await seed.SaveChangesAsync();
        }
        await using (var db = scratch.Context()) Assert.True(await Seasons(db).EnsureSeasonCurrentAsync(realm));
        await using var check = scratch.Context();
        var result = await check.SeasonResults.SingleAsync(r => r.UserId == Player);
        Assert.Equal(new string('R', 53) + ", level 30", result.BestHero);
        Assert.Equal(new string('W', 63), result.RealmName);
    }

    [Fact]
    public async Task ASaveThatCannotBeRead_LeavesNoKeepsake_AndTheSeasonStillCloses()
    {
        var realm = await OverdueAsync(_db, save: "{ not a save");
        Assert.True(await Seasons(_db).EnsureSeasonCurrentAsync(realm));
        var result = await _db.SeasonResults.AsNoTracking().FirstAsync(r => r.UserId == Player);
        Assert.Null(result.BestHero ?? result.BestPiece);
    }
}
