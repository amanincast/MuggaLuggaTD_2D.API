using System.Text.Json.Nodes;
using Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>Worn gear a hero's class can't use comes off, everywhere, once (Mike, 2026-12-12).</summary>
public class WrongClassGearTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private static readonly DateTime Now = new(2026, 12, 13, 6, 0, 0, DateTimeKind.Utc);

    public void Dispose() => _db.Dispose();

    private static readonly FakeGameContent Content = new()
    {
        DroppableItems = new[]
        {
            new ItemTemplate { ItemName = "Greaves", ItemType = ItemTypes.LegArmor, Classes = new List<string> { "Warrior" } },
            new ItemTemplate { ItemName = "Greaves", ItemType = ItemTypes.Boots, Classes = new List<string> { "Mage" } }, // one name, two slots
            new ItemTemplate { ItemName = "Staff", ItemType = ItemTypes.Weapon, Classes = new List<string> { "Cleric", "Mage" } },
            new ItemTemplate { ItemName = "Band", ItemType = ItemTypes.Ring },
        },
        Signatures = new[] { new SignatureDefinition { SignatureId = "mage_bolt", Class = "Mage" } },
        RecruitSheets = new[] { new RecruitSheet { Sheet = "Old_Warrior", Class = "Warrior" } },
    };

    private static ItemSaveData Piece(string id, string name, ItemTypes type, string? wornBy) =>
        new() { Id = id, ItemName = name, ItemType = type, ItemCount = 1, EquippedByCharacterId = wornBy };

    /// <summary>A Mage in plate legs with a staff, boots, a ring and a piece no content knows; a Warrior with no signature in the same legs.</summary>
    private static UserSaveData Save()
    {
        var mage = TestSave.Character("mage");
        mage.SignatureId = "mage_bolt";
        mage.Equipment = new EquipmentSaveData { LegsSlotItemId = "legs", WeaponSlotItemId = "staff", FeetSlotItemId = "boots", Ring1SlotItemId = "ring", HeadSlotItemId = "odd" };
        var warrior = TestSave.Character("warrior");
        warrior.LinkName = "Old_Warrior";
        warrior.Equipment = new EquipmentSaveData { LegsSlotItemId = "legs2", WeaponSlotItemId = "staff2", ChestSlotItemId = "gone" };
        var save = TestSave.Roster(mage, warrior);
        save.InventoryItems = new List<ItemSaveData>
        {
            Piece("legs", "Greaves", ItemTypes.LegArmor, "mage"), Piece("staff", "Staff", ItemTypes.Weapon, "mage"),
            Piece("boots", "Greaves", ItemTypes.Boots, "mage"), Piece("ring", "Band", ItemTypes.Ring, "mage"),
            Piece("odd", "Hat of Nowhere", ItemTypes.Helmet, "mage"),
            Piece("legs2", "Greaves", ItemTypes.LegArmor, "warrior"), Piece("staff2", "Staff", ItemTypes.Weapon, "warrior"),
        };
        return save;
    }

    [Fact]
    public void OnlyWhatTheClassCantUseComesOff_AndStaysInTheStash()
    {
        var node = TestSave.AsNode(Save());
        var unknown = new List<string>();
        var off = WrongClassGear.TakeOff(node, Content, unknown);
        Assert.Equal(new[] { "Hat of Nowhere" }, unknown);

        Assert.Equal(new[] { "legs", "staff2" }, off.Select(o => o.ItemId));
        var after = Newtonsoft.Json.JsonConvert.DeserializeObject<UserSaveData>(node.ToJsonString())!;
        Assert.Null(after.Characters[0].Equipment.LegsSlotItemId);
        Assert.Null(after.Characters[1].Equipment.WeaponSlotItemId);
        Assert.Equal("staff", after.Characters[0].Equipment.WeaponSlotItemId);
        Assert.Equal("boots", after.Characters[0].Equipment.FeetSlotItemId);
        Assert.Equal("odd", after.Characters[0].Equipment.HeadSlotItemId);
        Assert.Equal("legs2", after.Characters[1].Equipment.LegsSlotItemId);
        Assert.Equal(7, after.InventoryItems.Count);
        Assert.Equal(new[] { "legs", "staff2" }, after.InventoryItems.Where(i => i.EquippedByCharacterId == null).Select(i => i.Id));

        Assert.Empty(WrongClassGear.TakeOff(node, Content)); // again: nothing left to take
        Assert.Empty(WrongClassGear.TakeOff(JsonNode.Parse("{}"), Content));
        Assert.Empty(WrongClassGear.TakeOff(null, Content));
    }

    [Fact]
    public async Task EverySaveIsDone_WithOneLetterEach_AndADryRunChangesNothing()
    {
        var realm = await _db.AddInstanceAsync();
        string json = TestSave.ToJson(Save());
        _db.PlayerGameData.Add(new PlayerGameData { GameInstanceId = realm.Id, UserId = TestIds.Player, GameData = json });
        _db.PlayerGameData.Add(new PlayerGameData { GameInstanceId = realm.Id, UserId = TestIds.Rival, GameData = RealmMembershipService.NoSaveYet });
        await _db.SaveChangesAsync();

        Assert.Equal(2, Assert.Single(await WrongClassGear.RunAsync(_db, Content, Now, dryRun: true)).Off.Count);
        await _db.SaveChangesAsync();
        Assert.Equal(json, (await _db.PlayerGameData.AsNoTracking().SingleAsync(p => p.UserId == TestIds.Player)).GameData);
        Assert.Empty(_db.Letters);

        await WrongClassGear.RunAsync(_db, Content, Now, dryRun: false);
        Assert.Empty(await WrongClassGear.RunAsync(_db, Content, Now, dryRun: false));
        var letter = await _db.Letters.SingleAsync();
        Assert.Equal((nameof(LetterKind.GearTakenOff), TestIds.Player, "2:2"), (letter.Kind, letter.UserId, letter.Detail));

        // It needs the player until it is read.
        var letters = new LetterService(_db, null, NullLogger<LetterService>.Instance, new FakeClock(Now));
        Assert.True((await letters.SummaryAsync(realm.Id, TestIds.Player)).Flagged);
        await letters.MarkReadAsync(realm.Id, TestIds.Player, null, all: true);
        Assert.False((await letters.PageAsync(realm.Id, TestIds.Player)).Letters.Single().Flagged);
    }
}
