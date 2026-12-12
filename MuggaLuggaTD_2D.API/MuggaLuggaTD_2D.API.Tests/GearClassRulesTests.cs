using Enums;
using MuggaLuggaTD.Shared.Gameplay;
using Newtonsoft.Json.Linq;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>Class gear (Mike, 2026-12-12): who can wear a piece, and drops even across the classes.</summary>
public class GearClassRulesTests
{
    private static readonly string[] Classes = { "Warrior", "Archer", "Mage", "Cleric" };

    private static List<ItemTemplate> Content()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "MuggaLuggaTD_2D.API", "GameContent", "ItemData.json")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var items = JObject.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "MuggaLuggaTD_2D.API", "GameContent", "ItemData.json")),
            new JsonLoadSettings { CommentHandling = CommentHandling.Ignore });
        return items.Properties().SelectMany(p => (JArray)p.Value).Select(i => i.ToObject<ItemTemplate>()!).ToList();
    }

    [Fact]
    public void APieceIsItsOwnClasses_AndOneWithoutAnyIsEveryones()
    {
        Assert.True(GearClassRules.CanWear(new[] { "Cleric", "Mage" }, "mage"));
        Assert.False(GearClassRules.CanWear(new[] { "Warrior" }, "Mage"));
        Assert.True(GearClassRules.CanWear(null, "Mage"));
        Assert.True(GearClassRules.CanWear(Array.Empty<string>(), "Mage"));
        Assert.True(GearClassRules.CanWear(new[] { "Warrior" }, null)); // an unknown hero is not locked out
        Assert.True(GearClassRules.CanWear(new[] { "Warrior" }, ""));
    }

    [Theory]
    [InlineData(ItemTypes.Helmet, 2)]
    [InlineData(ItemTypes.BodyArmor, 2)]
    [InlineData(ItemTypes.LegArmor, 2)]
    [InlineData(ItemTypes.Boots, 2)]
    [InlineData(ItemTypes.Gloves, 2)]
    [InlineData(ItemTypes.Offhand, 2)]
    [InlineData(ItemTypes.Weapon, 3)]
    public void TheContentGivesEveryClassSomethingForTheSlot_AndNamesOnlyRealClasses(ItemTypes slot, int least)
    {
        var pieces = Content().Where(t => t.ItemType == slot).ToList();
        Assert.All(pieces, t => Assert.True(t.Classes is { Count: > 0 }, $"{t.ItemName} names no class"));
        Assert.All(pieces.SelectMany(t => t.Classes), c => Assert.Contains(c, Classes));
        foreach (var heroClass in Classes)
            Assert.True(pieces.Count(t => GearClassRules.CanWear(t.Classes, heroClass)) >= least, $"{heroClass} has too few for {slot}");
        // Armour is one class's alone (Mike: no lighter armour either).
        if (slot != ItemTypes.Weapon && slot != ItemTypes.Offhand) Assert.All(pieces, t => Assert.Single(t.Classes));
    }

    [Fact]
    public void TheServersDropPoolCarriesTheClasses()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "MuggaLuggaTD_2D.API", "GameContent", "ItemData.json")))
            dir = dir.Parent;
        var content = new Services.GameContentProvider(
            new ShippedFactionDataTests.ContentRoot { ContentRootPath = Path.Combine(dir!.FullName, "MuggaLuggaTD_2D.API") },
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Services.GameContentProvider>.Instance);
        Assert.Equal(new[] { "Mage" }, content.DroppableItems.Single(t => t.ItemName == "Robe" && t.ItemType == ItemTypes.BodyArmor).Classes);
        Assert.Equal(new[] { "Cleric", "Mage" }, content.DroppableItems.Single(t => t.ItemName == "Staff").Classes);
    }

    [Fact]
    public void JewelleryAndCapesAreEveryones() =>
        Assert.All(Content().Where(t => t.ItemType is ItemTypes.Ring or ItemTypes.Amulet or ItemTypes.Bracelet or ItemTypes.Cape),
            t => Assert.True(t.Classes == null || t.Classes.Count == 0));

    [Fact]
    public void DropsAreEvenAcrossClasses_AndSlotsComeUpAsTheyDid()
    {
        var templates = Content();
        var random = new Random(7);
        var picks = Enumerable.Range(0, 40000).Select(_ => GearClassRules.Pick(templates, random)!).ToList();

        var chests = picks.Where(t => t.ItemType == ItemTypes.BodyArmor).ToList();
        foreach (var heroClass in Classes)
            Assert.InRange(chests.Count(t => t.Classes[0] == heroClass) / (double)chests.Count, 0.21, 0.29);
        // Weapons are shared, so a class sees its quarter and some of its neighbours'.
        var weapons = picks.Where(t => t.ItemType == ItemTypes.Weapon).ToList();
        foreach (var heroClass in Classes)
            Assert.True(weapons.Count(t => GearClassRules.CanWear(t.Classes, heroClass)) / (double)weapons.Count > 0.22, heroClass);

        foreach (var slot in templates.GroupBy(t => t.ItemType))
            Assert.Equal(slot.Count() / (double)templates.Count, picks.Count(t => t.ItemType == slot.Key) / (double)picks.Count, 2);
    }

    [Fact]
    public void OffhandsSuitTheirClass()
    {
        var offhands = Content().Where(t => t.ItemType == ItemTypes.Offhand).ToList();
        ItemTemplate Of(string name) => offhands.Single(t => t.ItemName == name);
        foreach (var shield in new[] { "Buckler", "Kite Shield" }) Assert.Equal(new[] { "Warrior", "Cleric" }, Of(shield).Classes);
        Assert.Equal(new[] { ItemImplicitTypes.ProjectilePierceCount, ItemImplicitTypes.IncreasedRange }, Of("Quiver").ImplicitPool);
        Assert.Equal(new[] { ItemImplicitTypes.ChainingCount, ItemImplicitTypes.CooldownReduction }, Of("Grimoire").ImplicitPool);
    }

    [Fact]
    public void AListOfOneSlotStaysInIt_AndOneWithoutClassesPicksAsBefore()
    {
        var helms = Content().Where(t => t.ItemType == ItemTypes.Helmet).ToList();
        var random = new Random(3);
        Assert.All(Enumerable.Range(0, 200), _ => Assert.Equal(ItemTypes.Helmet, GearClassRules.Pick(helms, random)!.ItemType));

        var plain = new List<ItemTemplate> { new() { ItemName = "A" }, new() { ItemName = "B" }, new() { ItemName = "C" } };
        Random one = new(5), two = new(5);
        for (int i = 0; i < 20; i++) Assert.Same(plain[one.Next(3)], GearClassRules.Pick(plain, two));
        Assert.Null(GearClassRules.Pick(new List<ItemTemplate>(), random));
    }
}
