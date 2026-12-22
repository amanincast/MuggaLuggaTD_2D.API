using System.Text.Json.Nodes;
using Enums;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// The gate on what a player may persist.
///
/// <para>Ability upgrades drive ability damage, ability damage drives party power, and party power
/// decides PvP. A run's level-up picks end with the run (Mike, 2026-09-29), so a save carries none:
/// any upgrade in one is an old build or a forgery, and it would be a PvP exploit the server then
/// computed with. So every one goes, legal-looking or not.</para>
/// </summary>
public class PlayerSaveValidatorTests
{
    private const string Ability = "Fireball";

    /// <summary>The pool the game actually offers for <see cref="Ability"/>.</summary>
    private static PlayerSaveValidator ValidatorOfferingTheUsualPool()
    {
        return new PlayerSaveValidator(FakeGameContent.WithUpgradePool(
            Ability,
            TestSave.Upgrade("Scorching", AbilityUpgradeModifierTypes.FlatIncrease, 5),
            TestSave.Upgrade("Blazing", AbilityUpgradeModifierTypes.MultiplierIncrease, 1.5)));
    }

    // -----------------------------------------------------------------
    // Nothing survives
    // -----------------------------------------------------------------

    [Fact]
    public void AnUpgradeTheGameOffers_IsStrippedToo()
    {
        // A pick the game really offered was kept until picks became the run's alone. A save
        // that still carries one is an old build, and its pick would price PvP from a run long over.
        var save = TestSave.AsNode(TestSave.WithAppliedUpgrades(
            Ability, TestSave.Applied("Scorching", AbilityUpgradeModifierTypes.FlatIncrease, 5)));

        var result = ValidatorOfferingTheUsualPool().StripRunPicks(save);

        Assert.Equal(0, result.Accepted);
        Assert.Equal(1, result.Rejected);
        Assert.True(result.Changed);
        Assert.Empty(AppliedUpgrades(save));
    }

    [Fact]
    public void AnUpgradeTheGameDoesNotOffer_IsStripped()
    {
        var save = TestSave.AsNode(TestSave.WithAppliedUpgrades(
            Ability, TestSave.Applied("Invented", AbilityUpgradeModifierTypes.FlatIncrease, 9999)));

        var result = ValidatorOfferingTheUsualPool().StripRunPicks(save);

        Assert.Equal(0, result.Accepted);
        Assert.Equal(1, result.Rejected);
        Assert.True(result.Changed);
        Assert.Empty(AppliedUpgrades(save));
        Assert.Contains("Fireball", result.RejectedDetails.Single());
        Assert.Contains("Invented", result.RejectedDetails.Single());
    }

    [Fact]
    public void ARealUpgradeWithAnInflatedValue_IsStripped()
    {
        // The exploit this exists for: take an upgrade the game does offer and edit its number up.
        // The modifier set no longer matches anything in the pool, so it fails.
        var save = TestSave.AsNode(TestSave.WithAppliedUpgrades(
            Ability, TestSave.Applied("Scorching", AbilityUpgradeModifierTypes.FlatIncrease, 500)));

        var result = ValidatorOfferingTheUsualPool().StripRunPicks(save);

        Assert.Equal(1, result.Rejected);
        Assert.Empty(AppliedUpgrades(save));
    }

    [Fact]
    public void ARealUpgradeRetargetedAtAnotherProperty_IsStripped()
    {
        // Same value, different property: a damage bonus moved onto range is not an upgrade the
        // game offers, even though every number in it came from one that is.
        var save = TestSave.AsNode(TestSave.WithAppliedUpgrades(
            Ability, TestSave.Applied("Scorching", AbilityUpgradeModifierTypes.FlatIncrease, 5, property: "Range")));

        var result = ValidatorOfferingTheUsualPool().StripRunPicks(save);

        Assert.Equal(1, result.Rejected);
    }

    [Fact]
    public void AnUpgradeAppliedToAnAbilityWithNoPool_IsStripped()
    {
        // An ability the content does not know about has no legal upgrades, so nothing it carries
        // can be vouched for.
        var save = TestSave.AsNode(TestSave.WithAppliedUpgrades(
            "AbilityThatDoesNotExist", TestSave.Applied("Scorching", AbilityUpgradeModifierTypes.FlatIncrease, 5)));

        var result = ValidatorOfferingTheUsualPool().StripRunPicks(save);

        Assert.Equal(1, result.Rejected);
        Assert.Equal(0, result.Accepted);
    }

    [Fact]
    public void AnUpgradeThatGrantsNothing_IsStripped()
    {
        var empty = TestSave.Applied("Hollow", AbilityUpgradeModifierTypes.FlatIncrease, 5);
        empty.Modifiers.Clear();
        var save = TestSave.AsNode(TestSave.WithAppliedUpgrades(Ability, empty));

        var result = ValidatorOfferingTheUsualPool().StripRunPicks(save);

        Assert.Equal(1, result.Rejected);
        Assert.Empty(AppliedUpgrades(save));
    }

    // -----------------------------------------------------------------
    // Surgery, not rewriting
    // -----------------------------------------------------------------

    [Fact]
    public void EveryUpgradeInTheListGoes()
    {
        var save = TestSave.AsNode(TestSave.WithAppliedUpgrades(
            Ability,
            TestSave.Applied("Invented A", AbilityUpgradeModifierTypes.FlatIncrease, 1000),
            TestSave.Applied("Scorching", AbilityUpgradeModifierTypes.FlatIncrease, 5),
            TestSave.Applied("Invented B", AbilityUpgradeModifierTypes.FlatIncrease, 2000),
            TestSave.Applied("Blazing", AbilityUpgradeModifierTypes.MultiplierIncrease, 1.5)));

        var result = ValidatorOfferingTheUsualPool().StripRunPicks(save);

        Assert.Equal(0, result.Accepted);
        Assert.Equal(4, result.Rejected);
        Assert.Empty(AppliedUpgrades(save));
    }

    [Fact]
    public void EverythingElseInTheSaveIsLeftAlone()
    {
        // The save is edited as JSON rather than round-tripped through a server-side model, because
        // the client writes fields the server has no type for. Losing them on every save would be a
        // far worse bug than the one this class prevents.
        var roster = TestSave.WithAppliedUpgrades(
            Ability, TestSave.Applied("Invented", AbilityUpgradeModifierTypes.FlatIncrease, 9999));
        roster.ActiveCharacterIds = new List<string> { "hero-1" };

        var save = TestSave.AsNode(roster);
        save["SomeFieldOnlyTheClientKnowsAbout"] = "keep me";
        save["Characters"]![0]!["AnotherClientOnlyField"] = 42;

        ValidatorOfferingTheUsualPool().StripRunPicks(save);

        Assert.Equal("keep me", save["SomeFieldOnlyTheClientKnowsAbout"]!.GetValue<string>());
        Assert.Equal(42, save["Characters"]![0]!["AnotherClientOnlyField"]!.GetValue<int>());
        Assert.Equal("tester", save["Username"]!.GetValue<string>());
        Assert.Equal("hero-1", save["ActiveCharacterIds"]![0]!.GetValue<string>());
    }

    [Fact]
    public void UpgradesAreStrippedFromEveryCharacterAndEveryAbility()
    {
        var first = TestSave.Character("hero-1");
        first.Abilities = new List<StateManagement.Models.AbilitySaveData>
        {
            AbilityWith(Ability, TestSave.Applied("Scorching", AbilityUpgradeModifierTypes.FlatIncrease, 5)),
            AbilityWith(Ability, TestSave.Applied("Invented", AbilityUpgradeModifierTypes.FlatIncrease, 777))
        };

        var second = TestSave.Character("hero-2");
        second.Abilities = new List<StateManagement.Models.AbilitySaveData>
        {
            AbilityWith(Ability, TestSave.Applied("Invented", AbilityUpgradeModifierTypes.FlatIncrease, 888))
        };

        var save = TestSave.AsNode(TestSave.Roster(first, second));

        var result = ValidatorOfferingTheUsualPool().StripRunPicks(save);

        Assert.Equal(0, result.Accepted);
        Assert.Equal(3, result.Rejected);
        Assert.Equal(3, result.RejectedDetails.Count);
    }

    // -----------------------------------------------------------------
    // Saves that are not shaped as expected
    // -----------------------------------------------------------------

    [Fact]
    public void ASaveWithNoCharacters_IsLeftAloneRatherThanRejected()
    {
        var save = TestSave.AsNode(TestSave.Roster());

        var result = ValidatorOfferingTheUsualPool().StripRunPicks(save);

        Assert.Equal(0, result.Accepted);
        Assert.Equal(0, result.Rejected);
        Assert.False(result.Changed);
    }

    [Theory]
    [InlineData("[]")]                                  // the save body is an array
    [InlineData("5")]                                   // …or a bare number
    [InlineData("\"nonsense\"")]                        // …or a string
    [InlineData("{\"Characters\":\"nonsense\"}")]       // …or the roster is not a list
    [InlineData("{\"Characters\":[\"nonsense\"]}")]     // …or a character is not an object
    [InlineData("{\"Characters\":[{\"Abilities\":[\"nonsense\"]}]}")]
    [InlineData("{\"Characters\":[{\"Abilities\":[{\"AbilityLinkName\":7,\"AppliedUpgrades\":[]}]}]}")]
    public void ASaveThatIsNotShapedLikeASave_IsLeftAloneRatherThanThrowing(string json)
    {
        // The endpoint binds the save body as `object` and the merger hands a non-object straight
        // through, so any of these can reach here from a client. Indexing a JsonNode by name throws
        // unless it is an object — which turned a malformed body into a 500 on the save path.
        var result = ValidatorOfferingTheUsualPool().StripRunPicks(JsonNode.Parse(json));

        Assert.Equal(0, result.Accepted);
        Assert.Equal(0, result.Rejected);
        Assert.False(result.Changed);
    }

    [Fact]
    public void ASaveThatIsMissingEntirely_IsLeftAlone()
    {
        Assert.Equal(0, ValidatorOfferingTheUsualPool().StripRunPicks(null).Rejected);
    }

    [Fact]
    public void AnUpgradeEntryThatIsNonsense_IsStrippedRatherThanTrusted()
    {
        // A malformed entry cannot be shown to be legal, so it goes. Failing open here would be an
        // invitation to send deliberate garbage.
        var save = TestSave.AsNode(TestSave.WithAppliedUpgrades(Ability));
        ((JsonArray)save["Characters"]![0]!["Abilities"]![0]!["AppliedUpgrades"]!).Add("not an upgrade at all");

        var result = ValidatorOfferingTheUsualPool().StripRunPicks(save);

        Assert.Equal(1, result.Rejected);
        Assert.Empty(AppliedUpgrades(save));
    }

    // -----------------------------------------------------------------
    // Materials, which a save may no longer carry at all
    // -----------------------------------------------------------------

    [Fact]
    public void MaterialsInASaveAreDropped_BecauseTheServerHoldsThoseNow()
    {
        var save = SaveHoldingItems(
            (name: "Lesser Essence", type: (int)ItemTypes.Material, count: 40),
            (name: "Supreme Essence", type: (int)ItemTypes.Material, count: 3));

        var result = ValidatorOfferingTheUsualPool().StripMaterials(save);

        Assert.Equal(2, result.Removed);
        Assert.Equal(43, result.TotalQuantity);
        Assert.Empty((JsonArray)save["InventoryItems"]!);
    }

    [Fact]
    public void EquipmentIsLeftAlone_ItIsNotWhatThisStripIsFor()
    {
        var save = SaveHoldingItems(
            (name: "Lesser Essence", type: (int)ItemTypes.Material, count: 5),
            (name: "Iron Helm", type: (int)ItemTypes.Helmet, count: 1));

        var result = ValidatorOfferingTheUsualPool().StripMaterials(save);

        Assert.Equal(1, result.Removed);
        var remaining = (JsonArray)save["InventoryItems"]!;
        Assert.Equal("Iron Helm", (string)remaining.Single()!["ItemName"]!);
    }

    [Fact]
    public void ASaveWithNoInventoryIsNotATragedy()
    {
        var result = ValidatorOfferingTheUsualPool().StripMaterials(JsonNode.Parse("{}"));

        Assert.False(result.Changed);
    }

    private static JsonNode SaveHoldingItems(params (string name, int type, int count)[] items)
    {
        var array = new JsonArray();
        foreach (var item in items)
        {
            array.Add(new JsonObject
            {
                ["ItemName"] = item.name,
                ["ItemType"] = item.type,
                ["ItemCount"] = item.count
            });
        }

        // The shape the client writes (UserSaveData.InventoryItems). These tests once built
        // ItemInventory.Items instead, which no client writes, and so passed while the strip never ran.
        return new JsonObject { ["InventoryItems"] = array };
    }


    // -----------------------------------------------------------------
    // Levels
    // -----------------------------------------------------------------

    [Fact]
    public void ALevelInsideTheCurveIsLeftAlone()
    {
        var save = SaveWithLevels(1, 12, CharacterProgression.FirstCap);

        var result = ValidatorOfferingTheUsualPool().ClampLevels(save, CharacterProgression.FirstCap);

        Assert.False(result.Changed);
        Assert.Equal(CharacterProgression.FirstCap, result.HighestSeen);
        Assert.Equal(new long[] { 1, 12, CharacterProgression.FirstCap }, LevelsIn(save));
    }

    [Fact]
    public void AHandEditedLevelIsPulledBackToTheCap()
    {
        // Level scales health and ability damage, and PvP power is recomputed from this roster, so a
        // level 9999 in a save file is a power rating in a siege.
        var save = SaveWithLevels(9999, 4);

        var result = ValidatorOfferingTheUsualPool().ClampLevels(save, CharacterProgression.FirstCap);

        Assert.True(result.Changed);
        Assert.Equal(1, result.Clamped);
        Assert.Equal(9999, result.HighestSeen);
        Assert.Equal(new long[] { CharacterProgression.FirstCap, 4 }, LevelsIn(save));
    }

    [Fact]
    public void ALevelBelowOneIsPulledUp()
    {
        var save = SaveWithLevels(0, -7);

        var result = ValidatorOfferingTheUsualPool().ClampLevels(save, CharacterProgression.FirstCap);

        Assert.Equal(2, result.Clamped);
        Assert.Equal(new long[] { 1, 1 }, LevelsIn(save));
    }

    [Fact]
    public void ASaveWithNoCharactersIsNotATragedy()
    {
        var validator = ValidatorOfferingTheUsualPool();

        Assert.False(validator.ClampLevels(JsonNode.Parse("{}"), CharacterProgression.FirstCap).Changed);
        Assert.False(validator.ClampLevels(JsonNode.Parse("[]"), CharacterProgression.FirstCap).Changed);
        Assert.False(validator.ClampLevels(null, CharacterProgression.FirstCap).Changed);
    }

    [Fact]
    public void ACharacterWithNoLevelAtAllIsSkipped_NotDefaulted()
    {
        // Writing a level onto a character that never had one would invent progression rather than
        // bound it.
        var save = JsonNode.Parse("""{"Characters":[{"CharacterName":"Nameless"}]}""");

        var result = ValidatorOfferingTheUsualPool().ClampLevels(save, CharacterProgression.FirstCap);

        Assert.False(result.Changed);
        Assert.Null(save!["Characters"]![0]!["Level"]);
    }

    private static JsonNode SaveWithLevels(params long[] levels)
    {
        var characters = new JsonArray();
        foreach (var level in levels)
            characters.Add(new JsonObject { ["CharacterName"] = "Hero", ["Level"] = level });

        return new JsonObject { ["Characters"] = characters };
    }

    private static long[] LevelsIn(JsonNode? save)
        => ((JsonArray)save!["Characters"]!).Select(c => (long)c!["Level"]!).ToArray();
    // -----------------------------------------------------------------

    private static JsonArray AppliedUpgrades(JsonNode? save)
        => (JsonArray)save!["Characters"]![0]!["Abilities"]![0]!["AppliedUpgrades"]!;

    private static StateManagement.Models.AbilitySaveData AbilityWith(
        string linkName, params StateManagement.Models.AbilityUpgradeSaveData[] applied)
    {
        return new StateManagement.Models.AbilitySaveData
        {
            AbilityLinkName = linkName,
            AbilityName = linkName,
            Level = 1,
            AppliedUpgrades = applied.ToList()
        };
    }
}
