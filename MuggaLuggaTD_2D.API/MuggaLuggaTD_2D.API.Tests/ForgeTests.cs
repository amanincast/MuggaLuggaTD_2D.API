using System.Text.Json;
using System.Text.Json.Nodes;
using Enums;
using Items.Models;
using Items.Utilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// The Forge, phase 1 (Forge spec; Mike 2026-10-10). What a player should be able to rely on:
/// - Temper and Ascend raise a piece and keep its rolls, near enough (±5%: no perfect craft).
/// - They cost what the table says, or nothing at all.
/// - A worn piece stays worn, and its new power counts at once.
/// - Ascend eats its second piece; Salvage gives materials.
/// - A listed or unheld piece can't be touched.
/// </summary>
public class ForgeTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeSessionLog _log = new();
    private Guid _realm;
    private const string Me = TestIds.Player;

    private readonly FakeGameContent _content = new()
    {
        DroppableItems = new[] { new ItemTemplate { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon } },
        Materials = new[]
        {
            new MaterialTemplate { MaterialName = "Lesser Essence", Category = MaterialCategory.Essence, Tier = MaterialTier.Tier1 },
            new MaterialTemplate { MaterialName = "Greater Essence", Category = MaterialCategory.Essence, Tier = MaterialTier.Tier2 },
            new MaterialTemplate { MaterialName = "Common Shard", Category = MaterialCategory.RarityShard, Tier = MaterialTier.Tier1 },
            new MaterialTemplate { MaterialName = "Minor Fire Crystal", Category = MaterialCategory.AffinityCrystal, Tier = MaterialTier.Tier1, AffinityType = AffinityTypes.Fire },
            new MaterialTemplate { MaterialName = "Major Fire Crystal", Category = MaterialCategory.AffinityCrystal, Tier = MaterialTier.Tier2, AffinityType = AffinityTypes.Fire },
            new MaterialTemplate { MaterialName = "Perfect Fire Crystal", Category = MaterialCategory.AffinityCrystal, Tier = MaterialTier.Tier3, AffinityType = AffinityTypes.Fire },
            new MaterialTemplate { MaterialName = "Minor Earth Crystal", Category = MaterialCategory.AffinityCrystal, Tier = MaterialTier.Tier1, AffinityType = AffinityTypes.Earth },
            new MaterialTemplate { MaterialName = "Major Earth Crystal", Category = MaterialCategory.AffinityCrystal, Tier = MaterialTier.Tier2, AffinityType = AffinityTypes.Earth },
        }
    };

    public void Dispose() => _db.Dispose();

    private GoldService Gold => new(_db, _log, NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet => new(_db, _log, NullLogger<MaterialWalletService>.Instance);
    private ItemLedgerService Ledger => new(_db, _log, NullLogger<ItemLedgerService>.Instance);
    private ForgeService Forge => new(_db, _content, Ledger, Wallet, Gold, _log, NullLogger<ForgeService>.Instance);

    /// <summary>A blade with two explicit rolls at known qualities: Health at 80%, Evasion at 100%.</summary>
    private static ItemSaveData Blade(string id, ItemRarityTypes rarity = ItemRarityTypes.Common, int tier = 2,
        ItemTypes type = ItemTypes.Weapon, string? wornBy = null)
    {
        var t = (ItemPowerTier)tier;
        return new ItemSaveData
        {
            Id = id, ItemName = "Cinder Blade", ItemType = type, ItemCount = 1, Rarity = rarity, PowerTier = t,
            EquippedByCharacterId = wornBy,
            ImplicitAttribute = new ItemImplicitAttribute { Type = ItemImplicitTypes.MovementSpeed, Value = ItemAttributeRoller.ImplicitValue(ItemImplicitTypes.MovementSpeed, t) },
            ExplicitAttributes = new List<ItemExplicitAttribute>
            {
                new() { Type = ItemExplicitTypes.Health, Value = 0.8f * ItemAttributeRoller.MaxExplicitValue(ItemExplicitTypes.Health, t, rarity, false) },
                new() { Type = ItemExplicitTypes.EvasionFlat, Value = ItemAttributeRoller.MaxExplicitValue(ItemExplicitTypes.EvasionFlat, t, rarity, false) },
            },
        };
    }

    /// <summary>A realm where I hold <paramref name="items"/> (granted and saved), my best hero at <paramref name="level"/>.</summary>
    private async Task RealmAsync(int level, params ItemSaveData[] items)
    {
        var realm = await _db.AddInstanceAsync();
        _realm = realm.Id;
        var save = new JsonObject
        {
            ["Characters"] = new JsonArray(new JsonObject { ["Id"] = "hero-1", ["Level"] = level }),
            ["InventoryItems"] = new JsonArray(items.Select(i => JsonSerializer.SerializeToNode(i)).ToArray()),
        };
        // Granted before the save exists, as a run's claim would be, so the ledger adopts nothing twice.
        await Ledger.GrantAsync(_realm, Me, items.Select(i => { var c = Copy(i); c.EquippedByCharacterId = null; return c; }), "test");
        await _db.AddPlayerSaveAsync(_realm, Me, save.ToJsonString());
    }

    private static ItemSaveData Copy(ItemSaveData item) => JsonSerializer.Deserialize<ItemSaveData>(JsonSerializer.Serialize(item))!;

    private async Task Give(string material, int quantity) =>
        await Wallet.GrantAsync(_realm, Me, new[] { new MaterialGrant { MaterialName = material, Quantity = quantity } }, "test");

    private async Task<int> Held(string material) =>
        (await Wallet.ReadAsync(_realm, Me)).FirstOrDefault(m => m.MaterialName == material)?.Quantity ?? 0;

    private async Task<JsonObject?> StoredItemAsync(string id)
    {
        var json = await _db.PlayerGameData.AsNoTracking().Where(p => p.GameInstanceId == _realm && p.UserId == Me).Select(p => p.GameData).FirstAsync();
        return ItemLedgerService.SaveItems(JsonNode.Parse(json))!.OfType<JsonObject>().FirstOrDefault(i => (string?)i["Id"] == id);
    }

    private static double Quality(ItemExplicitAttribute a, ItemPowerTier tier, ItemRarityTypes rarity) =>
        a.Value / ItemAttributeRoller.MaxExplicitValue(a.Type, tier, rarity, a.IsInfluenceBonus);

    // -----------------------------------------------------------------
    // The rules
    // -----------------------------------------------------------------

    [Theory]
    [InlineData(2, "Lesser Essence", 2, 100)]
    [InlineData(4, "Lesser Essence", 4, 200)]
    [InlineData(5, "Greater Essence", 2, 300)]
    [InlineData(7, "Greater Essence", 4, 500)]
    [InlineData(8, "Supreme Essence", 2, 750)]
    [InlineData(10, "Supreme Essence", 4, 1500)]
    public void TemperCosts_FollowTheTable(int toTier, string essence, int count, long gold)
    {
        var cost = ForgeRules.TemperTable(toTier);
        Assert.Equal(essence, cost.Materials.Single().MaterialName);
        Assert.Equal(count, cost.Materials.Single().Quantity);
        Assert.Equal(gold, cost.Gold);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 2)]
    [InlineData(12, 5)]
    [InlineData(30, 10)]
    public void TheTemperCap_IsWhatADropCouldReachAtTheBestHerosLevel(int level, int cap) =>
        Assert.Equal(cap, ForgeRules.TemperCap(level));

    [Fact]
    public void AnUpgrade_KeepsEachRollsQuality_WithoutDriftInAPreview()
    {
        var item = Blade("a");
        ForgeRules.Raise(item, ItemPowerTier.Tier3, ItemRarityTypes.Uncommon, random: null);
        Assert.Equal(0.8, Quality(item.ExplicitAttributes[0], ItemPowerTier.Tier3, ItemRarityTypes.Uncommon), 3);
        Assert.Equal(1.0, Quality(item.ExplicitAttributes[1], ItemPowerTier.Tier3, ItemRarityTypes.Uncommon), 3);
        Assert.Equal(ItemAttributeRoller.ImplicitValue(ItemImplicitTypes.MovementSpeed, ItemPowerTier.Tier3), item.ImplicitAttribute.Value);
    }

    [Fact]
    public void TheDrift_MovesARollAtMostFivePercent_AndNeverOutOfItsRange()
    {
        var random = new Random(7);
        for (int i = 0; i < 500; i++)
        {
            var item = Blade("a");
            ForgeRules.Temper(item, random);
            double health = Quality(item.ExplicitAttributes[0], item.PowerTier, item.Rarity);
            double evasion = Quality(item.ExplicitAttributes[1], item.PowerTier, item.Rarity);
            Assert.InRange(health, 0.75 - 1e-6, 0.85 + 1e-6);
            Assert.InRange(evasion, 0.95 - 1e-6, 1.0 + 1e-6);
        }
    }

    [Fact]
    public void APerfectRoll_CannotBeLockedIn()
    {
        var random = new Random(11);
        var qualities = Enumerable.Range(0, 200).Select(_ =>
        {
            var item = Blade("a");
            ForgeRules.Temper(item, random);
            return Quality(item.ExplicitAttributes[1], item.PowerTier, item.Rarity);
        }).ToList();
        Assert.Contains(qualities, q => q < 0.99);
    }

    [Fact]
    public void AnUpgrade_OpensTheSlotsItsTierAndRarityGrant()
    {
        var temper = Blade("a", tier: 2);
        ForgeRules.Temper(temper, new Random(1));
        Assert.Equal(ItemAttributeRoller.GetTotalExplicitCount(ItemPowerTier.Tier3, ItemRarityTypes.Common), temper.ExplicitAttributes.Count);

        var ascend = Blade("b", ItemRarityTypes.Uncommon);
        ForgeRules.Ascend(ascend, new Random(1));
        Assert.Equal(ItemRarityTypes.Magic, ascend.Rarity);
        Assert.Equal(ItemAttributeRoller.GetTotalExplicitCount(ItemPowerTier.Tier2, ItemRarityTypes.Magic), ascend.ExplicitAttributes.Count);
    }

    [Fact]
    public void AscendStops_AtLegendary_AndWantsAFitSecondPiece()
    {
        Assert.NotNull(ForgeRules.CantAscend(Blade("a", ItemRarityTypes.Legendary), null));
        var rare = Blade("a", ItemRarityTypes.Rare);
        Assert.Null(ForgeRules.CantAscend(rare, Blade("b", ItemRarityTypes.Rare)));
        Assert.Null(ForgeRules.CantAscend(rare, Blade("b", ItemRarityTypes.Legendary)));
        Assert.Contains("at least Rare", ForgeRules.CantAscend(rare, Blade("b", ItemRarityTypes.Magic)));
        Assert.NotNull(ForgeRules.CantAscend(rare, Blade("b", ItemRarityTypes.Rare, type: ItemTypes.Gloves)));
        Assert.NotNull(ForgeRules.CantAscend(rare, rare));
    }

    [Theory]
    [InlineData(6, 7, true)]
    [InlineData(6, 6, true)]
    [InlineData(6, 5, true)]
    [InlineData(6, 4, false)]
    [InlineData(1, 1, true)]
    public void TheFeed_IsAtMostOneTierBelow(int tier, int feedTier, bool fits)
    {
        var piece = Blade("a", ItemRarityTypes.Rare, tier);
        var feed = Blade("b", ItemRarityTypes.Rare, feedTier);
        Assert.Equal(fits, ForgeRules.CanFeed(piece, feed));
        if (!fits) Assert.Contains("at least tier 5", ForgeRules.CantAscend(piece, feed));
    }

    [Fact]
    public async Task AFeedOfTheSameRarity_OneTierBelow_IsEaten()
    {
        await RealmAsync(12, Blade("blade", ItemRarityTypes.Rare, 6), Blade("fodder", ItemRarityTypes.Rare, 5));
        await Give("Legendary Shard", 1);
        await Gold.GrantAsync(_realm, Me, 100000, "test");

        var outcome = await Forge.AscendAsync(_realm, Me, "blade", "fodder");
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(ItemRarityTypes.Legendary, outcome.Response!.Item!.Rarity);
        Assert.Null(await Ledger.FindAsync(_realm, Me, "fodder"));
    }

    /// <summary>A tester's report: a Magic made a Rare a Legendary at once. Nor does an old, low piece.</summary>
    [Theory]
    [InlineData(ItemRarityTypes.Magic, 6)]
    [InlineData(ItemRarityTypes.Rare, 4)]
    public async Task AFeedBelowTheFloor_IsRefused_AndNothingIsSpent(ItemRarityTypes rarity, int tier)
    {
        await RealmAsync(12, Blade("blade", ItemRarityTypes.Rare, 6), Blade("fodder", rarity, tier));
        await Give("Legendary Shard", 1);
        await Gold.GrantAsync(_realm, Me, 100000, "test");

        Assert.Equal(ForgeError.Refused, (await Forge.AscendAsync(_realm, Me, "blade", "fodder")).Error);
        Assert.Equal(1, await Held("Legendary Shard"));
        Assert.NotNull(await Ledger.FindAsync(_realm, Me, "fodder"));
    }

    [Fact]
    public void Salvage_GivesEssenceByTier_AShardByRarity_AndACrystalPerInfluence()
    {
        var item = Blade("a", ItemRarityTypes.Rare, tier: 7);
        item.Influences = new List<ItemInfluence> { new() { AffinityType = AffinityTypes.Fire, Stars = 2 } };
        var table = ForgeRules.SalvageTable(item, a => a == AffinityTypes.Fire ? "Minor Fire Crystal" : null);

        Assert.Contains(table, l => l.MaterialName == "Greater Essence" && l.Quantity == 3 && l.Chance == 1);
        Assert.Contains(table, l => l.MaterialName == "Common Shard" && l.Chance == 1);
        Assert.Contains(table, l => l.MaterialName == "Rare Shard" && l.Chance == 0.25);
        Assert.Contains(table, l => l.MaterialName == "Minor Fire Crystal");
    }

    [Fact]
    public void ATemper_CostsMoreThanThePriceItAdds_SoTemperingToSellDoesNotPay()
    {
        // The Bazaar prices gear by its power; if a step cost less than the price it adds, the Forge
        // would print gold (spec §10). Checked for every step, for a Common and a Rare piece.
        foreach (var rarity in new[] { ItemRarityTypes.Common, ItemRarityTypes.Rare })
            for (int tier = 1; tier < 10; tier++)
            {
                var before = Blade("a", rarity, tier);
                var after = ForgeRules.Preview(before, (ItemPowerTier)(tier + 1), rarity);
                long gain = BazaarAssay.NetOf(BazaarAssay.PriceOf(after)) - BazaarAssay.NetOf(BazaarAssay.PriceOf(before));
                var cost = ForgeRules.TemperCost(before);
                long materials = cost.Materials.Sum(m => m.Quantity * BazaarAssay.PriceOf(MaterialCategory.Essence,
                    m.MaterialName == ForgeRules.LesserEssence ? MaterialTier.Tier1 : m.MaterialName == ForgeRules.GreaterEssence ? MaterialTier.Tier2 : MaterialTier.Tier3));
                Assert.True(cost.Gold + materials >= gain, $"{rarity} tier {tier}->{tier + 1}: costs {cost.Gold}+{materials}, adds {gain}");
            }
    }

    // -----------------------------------------------------------------
    // The service
    // -----------------------------------------------------------------

    [Fact]
    public async Task Tempering_PaysTheTable_RaisesThePiece_AndAWornPieceStaysWornAndCountsAtOnce()
    {
        await RealmAsync(12, Blade("blade", wornBy: "hero-1"));
        await Give("Lesser Essence", 5);
        await Gold.GrantAsync(_realm, Me, 1000, "test");

        var outcome = await Forge.TemperAsync(_realm, Me, "blade");
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(ItemPowerTier.Tier3, outcome.Response!.Item!.PowerTier);
        Assert.Equal(2, await Held("Lesser Essence"));
        Assert.Equal(1000 - ForgeRules.TemperCost(Blade("blade")).Gold, await Gold.BalanceAsync(_realm, Me));

        var stored = await StoredItemAsync("blade");
        Assert.Equal((int)ItemPowerTier.Tier3, (int)stored!["PowerTier"]!);
        Assert.Equal("hero-1", (string?)stored["EquippedByCharacterId"]);
        Assert.Equal(ItemPowerTier.Tier3, (await Ledger.FindAsync(_realm, Me, "blade"))!.Value.Item.PowerTier);
    }

    [Fact]
    public async Task WithoutTheMaterialsOrGold_NothingIsSpent()
    {
        await RealmAsync(12, Blade("blade"));
        await Give("Lesser Essence", 5);

        var outcome = await Forge.TemperAsync(_realm, Me, "blade");
        Assert.Equal(ForgeError.NotEnough, outcome.Error);
        Assert.Equal(5, await Held("Lesser Essence"));

        await Gold.GrantAsync(_realm, Me, 1000, "test");
        _db.PlayerMaterials.RemoveRange(_db.PlayerMaterials);
        await _db.SaveChangesAsync();
        Assert.Equal(ForgeError.NotEnough, (await Forge.TemperAsync(_realm, Me, "blade")).Error);
        Assert.Equal(1000, await Gold.BalanceAsync(_realm, Me));
    }

    [Fact]
    public async Task APieceCannotBeTemperedPastWhatTheHeroesCouldFind()
    {
        await RealmAsync(3, Blade("blade", tier: 2));
        await Give("Lesser Essence", 5);
        await Gold.GrantAsync(_realm, Me, 1000, "test");

        var outcome = await Forge.TemperAsync(_realm, Me, "blade");
        Assert.Equal(ForgeError.Refused, outcome.Error);
        Assert.Contains("level 6", outcome.Message);
    }

    [Fact]
    public async Task Ascending_EatsTheSecondPiece()
    {
        await RealmAsync(12, Blade("blade"), Blade("fodder"));
        await Give("Common Shard", 1);
        await Gold.GrantAsync(_realm, Me, 1000, "test");

        var outcome = await Forge.AscendAsync(_realm, Me, "blade", "fodder");
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(ItemRarityTypes.Uncommon, outcome.Response!.Item!.Rarity);
        Assert.Equal("fodder", outcome.Response.RemovedItemId);
        Assert.Null(await Ledger.FindAsync(_realm, Me, "fodder"));
        Assert.Null(await StoredItemAsync("fodder"));
    }

    [Fact]
    public async Task AWornSecondPiece_IsNotEaten()
    {
        await RealmAsync(12, Blade("blade"), Blade("fodder", wornBy: "hero-1"));
        await Give("Common Shard", 1);
        await Gold.GrantAsync(_realm, Me, 1000, "test");

        Assert.Equal(ForgeError.Worn, (await Forge.AscendAsync(_realm, Me, "blade", "fodder")).Error);
        Assert.Equal(1, await Held("Common Shard"));
    }

    [Fact]
    public async Task Salvaging_GivesMaterials_AndThePieceIsGone()
    {
        var item = Blade("old", ItemRarityTypes.Magic, tier: 4);
        item.Influences = new List<ItemInfluence> { new() { AffinityType = AffinityTypes.Fire, Stars = 1 } };
        await RealmAsync(12, item);

        var outcome = await Forge.SalvageAsync(_realm, Me, "old");
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(2, await Held("Lesser Essence"));
        Assert.Equal(1, await Held("Common Shard"));
        Assert.Equal(1, await Held("Minor Fire Crystal"));
        Assert.Null(await Ledger.FindAsync(_realm, Me, "old"));
    }

    [Fact]
    public async Task AWornPiece_IsNotBrokenDown()
    {
        await RealmAsync(12, Blade("blade", wornBy: "hero-1"));
        Assert.Equal(ForgeError.Worn, (await Forge.SalvageAsync(_realm, Me, "blade")).Error);
        Assert.NotNull(await Ledger.FindAsync(_realm, Me, "blade"));
    }

    [Fact]
    public async Task ALockedPiece_IsNotBrokenDown_NorFedToAscend()
    {
        await RealmAsync(12, Blade("keep"), Blade("spare"));
        await Ledger.SetLockedAsync(_realm, Me, "keep", true);
        var salvage = await Forge.SalvageAsync(_realm, Me, "keep");
        Assert.Equal(ForgeError.Refused, salvage.Error);
        Assert.Equal(ItemLedgerService.LockedRefusal, salvage.Message);
        Assert.NotNull(await Ledger.FindAsync(_realm, Me, "keep"));

        var ascend = await Forge.AscendAsync(_realm, Me, "spare", "keep");
        Assert.Equal(ForgeError.Refused, ascend.Error);
        Assert.NotNull(await Ledger.FindAsync(_realm, Me, "keep"));
    }

    [Fact]
    public async Task BreakingDownMany_SumsWhatTheyGive_AndRefusesTheLockedAndWornAlone()
    {
        await RealmAsync(12, Blade("a", ItemRarityTypes.Magic, tier: 4), Blade("b", ItemRarityTypes.Magic, tier: 4),
            Blade("keep"), Blade("worn", wornBy: "hero-1"));
        await Ledger.SetLockedAsync(_realm, Me, "keep", true);

        var many = await Forge.SalvageManyAsync(_realm, Me, new[] { "a", "b", "keep", "worn", "a", "", "nobody" });
        Assert.Equal(new[] { "a", "b" }, many.RemovedItemIds);
        Assert.Equal(new[] { "keep", "worn", "nobody" }, many.Refused.Select(r => r.ItemId));
        Assert.Equal(ItemLedgerService.LockedRefusal, many.Refused[0].Reason);
        Assert.Equal(4, many.Gained.Single(g => g.MaterialName == "Lesser Essence").Quantity);
        Assert.Equal(2, many.Gained.Single(g => g.MaterialName == "Common Shard").Quantity);
        Assert.Equal(4, await Held("Lesser Essence"));
        Assert.Null(await Ledger.FindAsync(_realm, Me, "a"));
        Assert.NotNull(await Ledger.FindAsync(_realm, Me, "keep"));
        Assert.NotNull(await Ledger.FindAsync(_realm, Me, "worn"));
    }

    [Fact]
    public async Task APieceOnTheBazaar_OrNotHeld_CannotBeTouched()
    {
        await RealmAsync(12, Blade("blade"));
        await Ledger.EscrowAsync(_realm, Me, "blade", Guid.NewGuid());
        Assert.Equal(ForgeError.Listed, (await Forge.SalvageAsync(_realm, Me, "blade")).Error);
        Assert.Equal(ForgeError.NoSuchItem, (await Forge.TemperAsync(_realm, Me, "someone-elses")).Error);
    }

    [Fact]
    public async Task AnOldSave_IsWrittenBackToTheForgedPiece()
    {
        var blade = Blade("blade");
        await RealmAsync(12, blade);
        await Give("Lesser Essence", 5);
        await Gold.GrantAsync(_realm, Me, 1000, "test");
        await Forge.TemperAsync(_realm, Me, "blade");

        // A save sent before the forge still carries tier 2; the ledger corrects it.
        var old = new JsonObject { ["InventoryItems"] = new JsonArray(JsonSerializer.SerializeToNode(blade)) };
        var result = await Ledger.ReconcileSaveAsync(_realm, Me, old);
        Assert.Equal(1, result.Corrected);
        Assert.Equal((int)ItemPowerTier.Tier3, (int)ItemLedgerService.SaveItems(old)![0]!["PowerTier"]!);
    }

    // -----------------------------------------------------------------
    // Phase 2: Imbue and Reforge
    // -----------------------------------------------------------------

    [Fact]
    public void ACrystalsGrade_DecidesHowFarItCanTakeAnAffinity()
    {
        Assert.Equal(new[] { MaterialTier.Tier1, MaterialTier.Tier2, MaterialTier.Tier3 }, ForgeRules.ImbueGrades(1));
        Assert.Equal(new[] { MaterialTier.Tier1, MaterialTier.Tier2, MaterialTier.Tier3 }, ForgeRules.ImbueGrades(2));
        Assert.Equal(new[] { MaterialTier.Tier2, MaterialTier.Tier3 }, ForgeRules.ImbueGrades(3));
        Assert.Equal(new[] { MaterialTier.Tier3 }, ForgeRules.ImbueGrades(5));
        Assert.Empty(ForgeRules.ImbueGrades(6));
    }

    [Fact]
    public void FiveStars_IsAsManyAsAPieceHolds()
    {
        var item = Blade("blade");
        item.Influences = new List<ItemInfluence> { new() { AffinityType = AffinityTypes.Fire, Stars = 3 }, new() { AffinityType = AffinityTypes.Water, Stars = 1 } };
        Assert.Null(ForgeRules.CantImbue(item));
        item.Influences[1].Stars = 2;
        Assert.NotNull(ForgeRules.CantImbue(item));
    }

    [Fact]
    public void AnImbue_CostsMoreThanThePriceItAdds()
    {
        var item = Blade("blade", ItemRarityTypes.Rare, tier: 6);
        long added = BazaarAssay.PriceOf(ForgeRules.PreviewImbue(item, AffinityTypes.Fire)) - BazaarAssay.PriceOf(item);
        Assert.True(added > 0);
        Assert.True(ForgeRules.ImbueCost(item, AffinityTypes.Fire, "Minor Fire Crystal").Gold > added);
    }

    [Fact]
    public async Task Imbuing_AddsAStarAndItsBonus_SpendingTheLowestCrystalThatCan()
    {
        await RealmAsync(12, Blade("blade"));
        await Give("Minor Fire Crystal", 1);
        await Give("Major Fire Crystal", 1);
        await Gold.GrantAsync(_realm, Me, 5000, "test");

        var outcome = await Forge.ImbueAsync(_realm, Me, "blade", AffinityTypes.Fire);
        Assert.True(outcome.Succeeded, outcome.Message);
        var item = outcome.Response!.Item!;
        Assert.Equal(1, ForgeRules.StarsOf(item, AffinityTypes.Fire));
        Assert.Single(item.ExplicitAttributes, a => a.IsInfluenceBonus && a.AffinityType == AffinityTypes.Fire);
        Assert.Equal(0, await Held("Minor Fire Crystal"));
        Assert.Equal(1, await Held("Major Fire Crystal"));
    }

    [Fact]
    public async Task AThirdStar_WantsAMajorCrystal()
    {
        var blade = Blade("blade");
        blade.Influences = new List<ItemInfluence> { new() { AffinityType = AffinityTypes.Fire, Stars = 2 } };
        await RealmAsync(12, blade);
        await Give("Minor Fire Crystal", 3);
        await Gold.GrantAsync(_realm, Me, 5000, "test");

        var refused = await Forge.ImbueAsync(_realm, Me, "blade", AffinityTypes.Fire);
        Assert.Equal(ForgeError.NotEnough, refused.Error);
        Assert.Contains("Major", refused.Message);
        Assert.Equal(5000, await Gold.BalanceAsync(_realm, Me));

        await Give("Major Fire Crystal", 1);
        var outcome = await Forge.ImbueAsync(_realm, Me, "blade", AffinityTypes.Fire);
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(3, ForgeRules.StarsOf(outcome.Response!.Item!, AffinityTypes.Fire));
        Assert.Equal(3, await Held("Minor Fire Crystal"));
    }

    [Fact]
    public async Task Reforging_ReRollsTheAttributes_KeepingTheImplicitAndTheStars()
    {
        var blade = Blade("blade", tier: 3);
        blade.Influences = new List<ItemInfluence> { new() { AffinityType = AffinityTypes.Fire, Stars = 1 } };
        blade.ExplicitAttributes.Add(new ItemExplicitAttribute { Type = ItemExplicitTypes.AffinityDamageFlat, AffinityType = AffinityTypes.Fire, Value = 3, IsInfluenceBonus = true });
        await RealmAsync(12, blade);
        await Give("Lesser Essence", 1);
        await Gold.GrantAsync(_realm, Me, 1000, "test");

        var outcome = await Forge.ReforgeAsync(_realm, Me, "blade");
        Assert.True(outcome.Succeeded, outcome.Message);
        var item = outcome.Response!.Item!;
        Assert.Equal(2, item.ExplicitAttributes.Count(a => !a.IsInfluenceBonus));
        Assert.Single(item.ExplicitAttributes, a => a.IsInfluenceBonus && a.Value == 3);
        Assert.Equal(blade.ImplicitAttribute!.Value, item.ImplicitAttribute!.Value);
        Assert.Equal(1, ForgeRules.StarsOf(item, AffinityTypes.Fire));
        Assert.Equal(0, await Held("Lesser Essence"));
        Assert.Equal(1000 - 300, await Gold.BalanceAsync(_realm, Me));
    }

    [Fact]
    public async Task APieceTakesTwoReforges_AndAThirdIsRefusedAndCostsNothing()
    {
        await RealmAsync(12, Blade("blade", tier: 2));
        await Give("Lesser Essence", 5);
        await Gold.GrantAsync(_realm, Me, 5000, "test");

        for (int used = 1; used <= ForgeRules.MostReforges; used++)
        {
            var outcome = await Forge.ReforgeAsync(_realm, Me, "blade");
            Assert.True(outcome.Succeeded, outcome.Message);
            Assert.Equal(used, outcome.Response!.Item!.Reforges);
        }

        int essence = await Held("Lesser Essence");
        long gold = await Gold.BalanceAsync(_realm, Me);
        var refused = await Forge.ReforgeAsync(_realm, Me, "blade");
        Assert.Equal(ForgeError.Refused, refused.Error);
        Assert.Contains("No reforges left", refused.Message);
        Assert.Equal(essence, await Held("Lesser Essence"));
        Assert.Equal(gold, await Gold.BalanceAsync(_realm, Me));
    }

    [Fact]
    public async Task TheReforgesUsed_StayWithThePiece_ThroughTheOtherActions()
    {
        var blade = Blade("blade", tier: 2);
        blade.Reforges = ForgeRules.MostReforges;
        await RealmAsync(12, blade, Blade("feed", tier: 3));
        await Give("Lesser Essence", 10);
        await Give("Common Shard", 10);
        await Give("Minor Fire Crystal", 1);
        await Give("Jade", 1);
        await Gold.GrantAsync(_realm, Me, 50000, "test");

        foreach (var act in new Func<Task<ForgeOutcome>>[]
        {
            () => Forge.TemperAsync(_realm, Me, "blade"),
            () => Forge.AscendAsync(_realm, Me, "blade", "feed"),
            () => Forge.ImbueAsync(_realm, Me, "blade", AffinityTypes.Fire),
            () => Forge.SetGemAsync(_realm, Me, "blade", "Jade"),
        })
        {
            var outcome = await act();
            Assert.True(outcome.Succeeded, outcome.Message);
            Assert.Equal(ForgeRules.MostReforges, outcome.Response!.Item!.Reforges);
        }
        Assert.Equal(ForgeError.Refused, (await Forge.ReforgeAsync(_realm, Me, "blade")).Error);
    }

    // -----------------------------------------------------------------
    // Overtemper and Rekindle (furnace.md §7)
    // -----------------------------------------------------------------

    [Fact]
    public async Task AFullPriceFirstStep_Takes_IsPaid_AndReachesTheStoredSave()
    {
        var blade = Blade("blade", ItemRarityTypes.Legendary, tier: 10);
        await RealmAsync(27, blade);
        await Give(FireTemperRules.LivingEmber, 65);
        await Gold.GrantAsync(_realm, Me, 50_000, "test");
        var cost = FireTemperRules.OvertemperCost(blade, 30);

        var outcome = await Forge.OvertemperAsync(_realm, Me, "blade", 1, 30);   // 30 Embers are certain
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(1, outcome.Response!.Item!.FireTemper);
        Assert.Equal(blade.ExplicitAttributes[0].Value, outcome.Response.Item.ExplicitAttributes[0].Value);
        Assert.Equal(35, await Held(FireTemperRules.LivingEmber));
        Assert.Equal(50_000 - cost.Gold, await Gold.BalanceAsync(_realm, Me));
        Assert.Equal(1, (int)(await StoredItemAsync("blade"))!["FireTemper"]!);

        Assert.Equal(ItemHistoryKinds.Overtempered, ItemLedgerService.KindOfForge("forge overtemper +0->+1 embers=30"));
        Assert.Equal(ItemHistoryKinds.Rekindled, ItemLedgerService.KindOfForge("forge rekindle"));

        // The same press again names a step that is behind it: refused, and nothing is paid.
        var again = await Forge.OvertemperAsync(_realm, Me, "blade", 1, 30);
        Assert.Equal(ForgeError.Refused, again.Error);
        Assert.Equal(35, await Held(FireTemperRules.LivingEmber));
    }

    [Fact]
    public async Task WhateverTheRoll_ATryIsPaid_AndThePieceIsOneStepUpOrOneDown()
    {
        await RealmAsync(27, Blade("blade", ItemRarityTypes.Legendary, tier: 10));
        await Give(FireTemperRules.LivingEmber, 5000);
        await Give(FireTemperRules.BrightEmber, 5000);
        await Gold.GrantAsync(_realm, Me, 5_000_000, "test");

        int steps = 0;
        for (int i = 0; i < 40; i++)
        {
            if (steps == 2) break;
            var takes = FireTemperRules.StepTo(steps + 1);
            int held = await Held(takes.Ember);
            var outcome = await Forge.OvertemperAsync(_realm, Me, "blade", steps + 1, takes.Least);
            Assert.True(outcome.Succeeded, outcome.Message);
            int now = outcome.Response!.Item!.FireTemper;
            Assert.Contains(now, new[] { steps + 1, FireTemperRules.AfterFailing(steps) });
            Assert.Equal(held - takes.Least, await Held(takes.Ember));
            if (now <= steps) Assert.Contains("did not take", outcome.Message);
            steps = now;
        }
    }

    [Fact]
    public async Task OvertemperIsRefused_BelowTierTen_AndWithoutTheEmbers()
    {
        await RealmAsync(27, Blade("nine", ItemRarityTypes.Legendary, tier: 9), Blade("ten", ItemRarityTypes.Legendary, tier: 10));
        await Give(FireTemperRules.LivingEmber, 9);
        await Gold.GrantAsync(_realm, Me, 50_000, "test");
        Assert.Equal(ForgeError.Refused, (await Forge.OvertemperAsync(_realm, Me, "nine", 1, 10)).Error);
        Assert.Equal(ForgeError.Refused, (await Forge.OvertemperAsync(_realm, Me, "ten", 1, 9)).Error);
        Assert.Equal(ForgeError.NotEnough, (await Forge.OvertemperAsync(_realm, Me, "ten", 1, 10)).Error);
        Assert.Equal(9, await Held(FireTemperRules.LivingEmber));
        Assert.Equal(50_000, await Gold.BalanceAsync(_realm, Me));
    }

    [Fact]
    public async Task Rekindling_GivesOneReforgeMore_ForAnAsh_AndOnlyOnce()
    {
        var blade = Blade("blade", tier: 2);
        blade.Reforges = 1;
        await RealmAsync(12, blade);
        await Give("Lesser Essence", 10);
        await Give(FireTemperRules.PhoenixAsh, 2);
        await Gold.GrantAsync(_realm, Me, 5000, "test");

        Assert.Equal(ForgeError.Refused, (await Forge.RekindleAsync(_realm, Me, "blade")).Error);
        Assert.True((await Forge.ReforgeAsync(_realm, Me, "blade")).Succeeded);
        var outcome = await Forge.RekindleAsync(_realm, Me, "blade");
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(3, outcome.Response!.Item!.Reforges);
        Assert.Equal(1, await Held(FireTemperRules.PhoenixAsh));
        Assert.Equal(8, await Held("Lesser Essence"));

        Assert.Equal(ForgeError.Refused, (await Forge.RekindleAsync(_realm, Me, "blade")).Error);
        Assert.Equal(ForgeError.Refused, (await Forge.ReforgeAsync(_realm, Me, "blade")).Error);
        Assert.Equal(1, await Held(FireTemperRules.PhoenixAsh));
    }

    [Fact]
    public void ReforgesLeft_CountsDown_AndNeverGoesBelowNone()
    {
        var item = Blade("blade");
        Assert.Equal(ForgeRules.MostReforges, ForgeRules.ReforgesLeft(item));
        item.Reforges = ForgeRules.MostReforges + 3;
        Assert.Equal(0, ForgeRules.ReforgesLeft(item));
        Assert.Equal(item.Reforges, ForgeRules.Copy(item).Reforges);
    }

    [Fact]
    public async Task RiftTouching_SpendsShards_AddsTheLine_AndASecondIsRefused()
    {
        await RealmAsync(12, Blade("blade", ItemRarityTypes.Magic, tier: 3));
        await Give(RiftLoot.ShardName, 2 * ForgeRules.RiftTouchShards);
        await Gold.GrantAsync(_realm, Me, 20000, "test");

        var outcome = await Forge.RiftTouchAsync(_realm, Me, "blade", AffinityTypes.Arcane);
        Assert.True(outcome.Succeeded, outcome.Message);
        var line = Assert.Single(outcome.Response!.Item!.ExplicitAttributes, a => a.IsRiftTouched);
        Assert.Equal(AffinityTypes.Arcane, line.AffinityType);
        Assert.Equal(ForgeRules.RiftTouchShards, await Held(RiftLoot.ShardName));
        Assert.True((bool?)(await StoredItemAsync("blade"))!["ExplicitAttributes"]!.AsArray()
            .Any(a => (bool?)a!["IsRiftTouched"] == true));   // the save is rewritten with it

        var again = await Forge.RiftTouchAsync(_realm, Me, "blade", AffinityTypes.Dark);
        Assert.Equal(ForgeError.Refused, again.Error);
        Assert.Equal(ForgeRules.RiftTouchShards, await Held(RiftLoot.ShardName));
    }

    [Fact]
    public async Task RiftTouching_WithoutShards_SpendsNothing_AndFireIsNotARiftAffinity()
    {
        await RealmAsync(12, Blade("blade", ItemRarityTypes.Magic, tier: 3));
        await Gold.GrantAsync(_realm, Me, 20000, "test");

        var poor = await Forge.RiftTouchAsync(_realm, Me, "blade", AffinityTypes.Dark);
        Assert.Equal(ForgeError.NotEnough, poor.Error);
        Assert.Equal(20000, await Gold.BalanceAsync(_realm, Me));

        await Give(RiftLoot.ShardName, ForgeRules.RiftTouchShards);
        var fire = await Forge.RiftTouchAsync(_realm, Me, "blade", AffinityTypes.Fire);
        Assert.Equal(ForgeError.Refused, fire.Error);
        Assert.Equal(ForgeRules.RiftTouchShards, await Held(RiftLoot.ShardName));
    }

    // -----------------------------------------------------------------
    // Gems and geodes (design earth-kingdom §7, queue #5)
    // -----------------------------------------------------------------

    [Fact]
    public async Task SettingAGem_SpendsItAndTheGold_AddsItsLine_AndRaisesThePower()
    {
        await RealmAsync(12, Blade("blade", ItemRarityTypes.Magic, tier: 3));
        await Give("Garnet", 1);
        await Gold.GrantAsync(_realm, Me, 1000, "test");
        float before = PartyPowerCalculator.CalculateItemPower(Blade("blade", ItemRarityTypes.Magic, tier: 3));

        var outcome = await Forge.SetGemAsync(_realm, Me, "blade", "Garnet");
        Assert.True(outcome.Succeeded, outcome.Message);
        var item = outcome.Response!.Item!;
        var line = Assert.Single(item.ExplicitAttributes, a => a.Gem != null);
        Assert.Equal((ItemExplicitTypes.Health, 40f), (line.Type, line.Value));
        Assert.Equal(before + GemRules.PowerOf("Garnet"), PartyPowerCalculator.CalculateItemPower(item));
        Assert.Equal(0, await Held("Garnet"));
        Assert.Equal(1000 - GemRules.SetGold(item), await Gold.BalanceAsync(_realm, Me));
        Assert.Equal("Garnet", (string?)(await StoredItemAsync("blade"))!["ExplicitAttributes"]!.AsArray()
            .Select(a => a!["Gem"]).Single(g => g != null));   // the save is rewritten with it
    }

    [Fact]
    public async Task ATakenSocket_IsSwapped_AndTheOldGemComesBack()
    {
        await RealmAsync(12, Blade("blade", tier: 2));
        await Give("Garnet", 1);
        await Give("Flawless Topaz", 1);
        await Gold.GrantAsync(_realm, Me, 1000, "test");
        Assert.True((await Forge.SetGemAsync(_realm, Me, "blade", "Garnet")).Succeeded);
        Assert.Equal(new[] { RoadRules.Gem }, (await _db.FirstStepsProgress.AsNoTracking().SingleAsync()).RoadKeys);

        var swap = await Forge.SetGemAsync(_realm, Me, "blade", "Flawless Topaz");
        Assert.True(swap.Succeeded, swap.Message);
        var line = Assert.Single(swap.Response!.Item!.ExplicitAttributes, a => a.Gem != null);
        Assert.Equal((ItemExplicitTypes.DamagePercent, 12f), (line.Type, line.Value));
        Assert.Equal(1, await Held("Garnet"));
        Assert.Equal("Garnet", Assert.Single(swap.Response.Gained).MaterialName);

        var same = await Forge.SetGemAsync(_realm, Me, "blade", "Flawless Topaz");
        Assert.Equal(ForgeError.Refused, same.Error);
    }

    [Fact]
    public async Task AGem_StaysThroughTemperAndReforge_AndComesBackWhenThePieceIsBrokenDown()
    {
        await RealmAsync(12, Blade("blade", tier: 2));
        await Give("Jade", 1);
        await Give("Lesser Essence", 10);
        await Gold.GrantAsync(_realm, Me, 5000, "test");
        Assert.True((await Forge.SetGemAsync(_realm, Me, "blade", "Jade")).Succeeded);

        var tempered = await Forge.TemperAsync(_realm, Me, "blade");
        Assert.True(tempered.Succeeded, tempered.Message);
        var reforged = await Forge.ReforgeAsync(_realm, Me, "blade");
        Assert.True(reforged.Succeeded, reforged.Message);
        var line = Assert.Single(reforged.Response!.Item!.ExplicitAttributes, a => a.Gem != null);
        Assert.Equal((ItemExplicitTypes.CooldownPercent, 5f), (line.Type, line.Value));
        Assert.Equal(ItemAttributeRoller.GetTotalExplicitCount(reforged.Response.Item.PowerTier, reforged.Response.Item.Rarity),
            reforged.Response.Item.ExplicitAttributes.Count(ForgeRules.IsOrdinary));   // the gem opens no slot and takes none

        var broken = await Forge.SalvageAsync(_realm, Me, "blade");
        Assert.True(broken.Succeeded, broken.Message);
        Assert.Equal(1, await Held("Jade"));
    }

    [Fact]
    public async Task CrackingAGeode_SpendsItAndTheGold_AndGrantsWhatItHeld()
    {
        await RealmAsync(12);
        await Give(GemRules.Geode, 1);
        await Gold.GrantAsync(_realm, Me, 1000, "test");

        var outcome = await Forge.CrackAsync(_realm, Me, GemRules.Geode);
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(0, await Held(GemRules.Geode));
        Assert.Equal(1000 - GemRules.CrackGold(GemRules.Geode), await Gold.BalanceAsync(_realm, Me));
        var gained = outcome.Response!.Gained;
        Assert.InRange(gained.Where(g => g.MaterialName.EndsWith("Crystal")).Sum(g => g.Quantity), 2, 4);
        foreach (var g in gained) Assert.Equal(g.Quantity, await Held(g.MaterialName));
        Assert.Equal(new[] { RoadRules.Geode }, (await _db.FirstStepsProgress.AsNoTracking().SingleAsync()).RoadKeys);

        var none = await Forge.CrackAsync(_realm, Me, GemRules.Geode);
        Assert.Equal(ForgeError.NotEnough, none.Error);
        Assert.Equal(1000 - GemRules.CrackGold(GemRules.Geode), await Gold.BalanceAsync(_realm, Me));
        Assert.Equal(ForgeError.Refused, (await Forge.CrackAsync(_realm, Me, "Garnet")).Error);
    }

    [Fact]
    public void Geodes_FavourEarth_AndOnlyADeepOneGivesAFlawlessGem()
    {
        var random = new Random(7);
        string Crystal(AffinityTypes a, MaterialTier t) => $"{(t == MaterialTier.Tier1 ? "Minor" : "Major")} {a} Crystal";
        var all = Enum.GetValues<AffinityTypes>();
        var plain = Enumerable.Range(0, 400).SelectMany(_ => GemRules.Crack(GemRules.Geode, random, Crystal, all)).ToList();
        var deep = Enumerable.Range(0, 400).SelectMany(_ => GemRules.Crack(GemRules.DeepGeode, random, Crystal, all)).ToList();

        int earth = plain.Where(g => g.MaterialName.Contains("Earth")).Sum(g => g.Quantity);
        int crystals = plain.Where(g => g.MaterialName.EndsWith("Crystal")).Sum(g => g.Quantity);
        Assert.InRange((double)earth / crystals, 0.55, 0.75);
        Assert.DoesNotContain(plain, g => GemRules.IsFlawless(g.MaterialName) || g.MaterialName.StartsWith("Major"));
        Assert.InRange(plain.Count(g => GemRules.IsGem(g.MaterialName)), 60, 140);   // ~25% of 400
        Assert.Contains(deep, g => GemRules.IsFlawless(g.MaterialName));
        Assert.InRange(deep.Count(g => GemRules.IsGem(g.MaterialName)), 200, 280);   // ~60%
    }

    [Theory]
    [InlineData(1, new[] { "Geode" })]
    [InlineData(5, new[] { "Deep Geode" })]
    [InlineData(10, new[] { "Deep Geode", "Geode" })]
    public void EveryChamber_HoldsAGeode_ABossADeepOne(int depth, string[] geodes)
    {
        Assert.Equal(geodes, GemRules.ForLeg(depth));
        var drops = GemRules.Drops(depth, 20);
        Assert.Equal(geodes, drops.Select(d => d.Material));
        Assert.All(drops, d => Assert.InRange(d.Kill, 1, 19));
    }

    [Fact]
    public void TheVault_SaysWhatEachMaterialIsForAtTheForge()
    {
        Assert.Equal("Tempers gear to tiers 5–7; reforges tiers 5–7", ForgeRules.ForgeUse(MaterialCategory.Essence, MaterialTier.Tier2, null));
        Assert.Equal("Ascends gear to Legendary", ForgeRules.ForgeUse(MaterialCategory.RarityShard, MaterialTier.Tier3, null));
        Assert.Equal("Imbues gear with Fire, up to ★4", ForgeRules.ForgeUse(MaterialCategory.AffinityCrystal, MaterialTier.Tier2, AffinityTypes.Fire));
        Assert.Null(ForgeRules.ForgeUse(MaterialCategory.Goods, MaterialTier.Tier1, null));
    }
}
