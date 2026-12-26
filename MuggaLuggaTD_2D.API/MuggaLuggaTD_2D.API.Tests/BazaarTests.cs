using System.Text.Json.Nodes;
using Enums;
using Items.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// The Crossroads Bazaar (design 12d). What is pinned: nobody sets a price; goods leave the seller
/// when listed and come back when pulled; a material is one queue, oldest first, across worlds; the
/// buyer pays from their realm and the seller is paid in theirs, less a tenth; and a world's reset
/// destroys its unsold goods but pays what was already earned.
/// </summary>
public class BazaarTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private static readonly Guid Emberhold = Guid.NewGuid();
    private static readonly Guid Frostmere = Guid.NewGuid();
    private const string Seller = "seller";
    private const string Rival = "rival";
    private const string Buyer = "buyer";

    private readonly FakeGameContent _content = new()
    {
        Materials = new[]
        {
            new MaterialTemplate { MaterialName = "Lesser Essence", Category = MaterialCategory.Essence, Tier = MaterialTier.Tier1 },
            new MaterialTemplate { MaterialName = "Legendary Shard", Category = MaterialCategory.RarityShard, Tier = MaterialTier.Tier3 },
            new MaterialTemplate { MaterialName = "Timber", Category = MaterialCategory.Goods, Tier = MaterialTier.Tier1 },
            new MaterialTemplate { MaterialName = "Cinder", Category = MaterialCategory.Cinder, Tier = MaterialTier.Tier1 },
            new MaterialTemplate { MaterialName = "Living Ember", Category = MaterialCategory.Ember, Tier = MaterialTier.Tier1 },
        }
    };

    private readonly FakeSessionLog _log = new();

    public BazaarTests()
    {
        _db.GameInstances.Add(new GameInstance { Id = Emberhold, Name = "Emberhold", OwnerId = Seller });
        _db.GameInstances.Add(new GameInstance { Id = Frostmere, Name = "Frostmere", OwnerId = Buyer });
        _db.SaveChanges();

        // Listing takes a deposit (Marketplace row 8), so every seller starts with a purse in each world.
        foreach (var realm in new[] { Emberhold, Frostmere })
            foreach (var player in new[] { Seller, Rival })
                Gold.GrantAsync(realm, player, Purse, "test").GetAwaiter().GetResult();

        // And every buyer has a hero the sword of these tests is sold to.
        foreach (var realm in new[] { Emberhold, Frostmere })
            foreach (var player in new[] { Rival, Buyer })
                Best(realm, player, 9).GetAwaiter().GetResult();
    }

    private async Task Best(Guid realm, string player, int level)
    {
        _db.PlayerGameData.RemoveRange(_db.PlayerGameData.Where(p => p.GameInstanceId == realm && p.UserId == player));
        await _db.SaveChangesAsync();
        await _db.AddPlayerSaveAsync(realm, player, $$"""{"Characters":[{"Id":"a","Level":1},{"Id":"b","Level":{{level}}}]}""");
    }

    /// <summary>What each seller starts with in each world, for deposits.</summary>
    private const long Purse = 5_000;

    /// <summary>The deposits a player has paid from a realm so far.</summary>
    private long DepositsPaid(Guid realm, string player) =>
        _db.MarketplaceListings.Where(l => l.GameInstanceId == realm && l.SellerId == player).Sum(l => l.Deposit);

    public void Dispose() => _db.Dispose();

    private GoldService Gold => new(_db, _log, NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet => new(_db, _log, NullLogger<MaterialWalletService>.Instance);
    private ItemLedgerService Ledger => new(_db, _log, NullLogger<ItemLedgerService>.Instance);
    private BazaarService Bazaar => new(_db, _content, Ledger, Wallet, Gold, _log);

    private static ItemSaveData Sword(string id, ItemRarityTypes rarity = ItemRarityTypes.Rare) => new()
    {
        Id = id,
        ItemName = "Cinder Blade",
        ItemCount = 1,
        ItemType = ItemTypes.Weapon,
        Rarity = rarity,
        PowerTier = ItemPowerTier.Tier4,
        ImplicitAttribute = new ItemImplicitAttribute { Type = ItemImplicitTypes.MovementSpeed, Value = 3 },
    };

    private async Task<int> Held(Guid realm, string user, string material) =>
        (await Wallet.ReadAsync(realm, user)).FirstOrDefault(m => m.MaterialName == material)?.Quantity ?? 0;

    private async Task Give(Guid realm, string user, string material, int quantity) =>
        await Wallet.GrantAsync(realm, user, new[] { new MaterialGrant { MaterialName = material, Quantity = quantity } }, "test");

    // -----------------------------------------------------------------
    // The Assay
    // -----------------------------------------------------------------

    [Fact]
    public void TheAssayPricesByWhatAThingIs_NotByWhoSellsIt()
    {
        Assert.Equal(BazaarAssay.PriceOf(Sword("a")), BazaarAssay.PriceOf(Sword("b")));
        Assert.True(BazaarAssay.PriceOf(Sword("a", ItemRarityTypes.Legendary)) > BazaarAssay.PriceOf(Sword("a", ItemRarityTypes.Common)));
        Assert.True(BazaarAssay.PriceOf(MaterialCategory.Essence, MaterialTier.Tier3) > BazaarAssay.PriceOf(MaterialCategory.Essence, MaterialTier.Tier1));
        Assert.True(BazaarAssay.PriceOf(MaterialCategory.RarityShard, MaterialTier.Tier1) > BazaarAssay.PriceOf(MaterialCategory.Essence, MaterialTier.Tier1));
    }

    [Fact]
    public void PricesAreTidy_AndNeverBelowTheFloor()
    {
        Assert.Equal(BazaarAssay.MinimumPrice, BazaarAssay.Tidy(0.3));
        Assert.Equal(0, BazaarAssay.Tidy(47.2) % 5);
        Assert.Equal(0, BazaarAssay.Tidy(4_321) % 50);
        Assert.Equal(0, BazaarAssay.Tidy(54_321) % 100);
    }

    [Fact]
    public void TheHouseKeepsATenth()
    {
        Assert.Equal(100, BazaarAssay.FeeOn(1_000));
        Assert.Equal(900, BazaarAssay.NetOf(1_000));
        Assert.Equal(0, BazaarAssay.NetOf(0));
    }

    // -----------------------------------------------------------------
    // The Furnace's materials (furnace.md §7.4)
    // -----------------------------------------------------------------

    [Fact]
    public async Task CindersAreNeverTraded_AndNothingIsTaken()
    {
        await Give(Emberhold, Seller, "Cinder", 50);
        await Gold.GrantAsync(Frostmere, Buyer, 100_000, "test");
        Assert.Equal(BazaarError.UnknownGoods, (await Bazaar.ListMaterialAsync(Emberhold, Seller, "Cinder", 10)).Outcome.Error);
        Assert.Equal(BazaarError.UnknownGoods, (await Bazaar.BuyMaterialAsync(Frostmere, Buyer, "Cinder", 1, null)).Outcome.Error);
        Assert.Equal(BazaarError.UnknownGoods, (await Bazaar.PostOrderAsync(Frostmere, Buyer, "Cinder", 1)).Outcome.Error);
        Assert.Equal(50, await Held(Emberhold, Seller, "Cinder"));
        Assert.Equal(100_000, await Gold.BalanceAsync(Frostmere, Buyer));
    }

    [Fact]
    public async Task AnEmberIsSoldByAnyone_ButOnlyToAPlayerWithALevel27Hero()
    {
        await Give(Emberhold, Seller, "Living Ember", 5);
        await Gold.GrantAsync(Frostmere, Buyer, 100_000, "test");
        Assert.Equal(BazaarError.None, (await Bazaar.ListMaterialAsync(Emberhold, Seller, "Living Ember", 5)).Outcome.Error);

        await Best(Frostmere, Buyer, 26);
        Assert.Equal(BazaarError.TooStrong, (await Bazaar.BuyMaterialAsync(Frostmere, Buyer, "Living Ember", 1, null)).Outcome.Error);
        Assert.Equal(BazaarError.TooStrong, (await Bazaar.PostOrderAsync(Frostmere, Buyer, "Living Ember", 1)).Outcome.Error);
        Assert.Equal(100_000, await Gold.BalanceAsync(Frostmere, Buyer));

        await Best(Frostmere, Buyer, 27);
        Assert.Equal(BazaarError.None, (await Bazaar.BuyMaterialAsync(Frostmere, Buyer, "Living Ember", 2, 1_000)).Outcome.Error);
        Assert.Equal(98_000, await Gold.BalanceAsync(Frostmere, Buyer));
        Assert.Equal(2, await Held(Frostmere, Buyer, "Living Ember"));
    }

    // -----------------------------------------------------------------
    // Materials
    // -----------------------------------------------------------------

    [Fact]
    public async Task ListingTakesTheMaterialsOutOfTheWallet_AndPullingBackReturnsWhatIsUnsold()
    {
        await Give(Emberhold, Seller, "Lesser Essence", 10);
        var (outcome, listing) = await Bazaar.ListMaterialAsync(Emberhold, Seller, "Lesser Essence", 8);
        Assert.True(outcome.Succeeded);
        Assert.Equal(2, await Held(Emberhold, Seller, "Lesser Essence"));

        await Gold.GrantAsync(Frostmere, Buyer, 10_000, "test");
        Assert.True((await Bazaar.BuyMaterialAsync(Frostmere, Buyer, "Lesser Essence", 3, null)).Outcome.Succeeded);

        var (pulled, _, returned) = await Bazaar.PullBackAsync(Emberhold, Seller, listing!.Id);
        Assert.True(pulled.Succeeded);
        Assert.Equal(5, returned);
        Assert.Equal(7, await Held(Emberhold, Seller, "Lesser Essence"));
    }

    [Fact]
    public async Task YouCannotListWhatYouDoNotHave()
    {
        await Give(Emberhold, Seller, "Lesser Essence", 2);
        var (outcome, _) = await Bazaar.ListMaterialAsync(Emberhold, Seller, "Lesser Essence", 3);
        Assert.Equal(BazaarError.NotHeld, outcome.Error);
        Assert.Equal(2, await Held(Emberhold, Seller, "Lesser Essence"));
    }

    [Fact]
    public async Task TheOldestListingSellsFirst_AcrossSellersAndWorlds()
    {
        await Give(Emberhold, Seller, "Lesser Essence", 5);
        await Give(Frostmere, Rival, "Lesser Essence", 5);
        var (_, first) = await Bazaar.ListMaterialAsync(Emberhold, Seller, "Lesser Essence", 5);
        first!.CreatedAt = DateTime.UtcNow.AddMinutes(-10);
        _db.SaveChanges();
        var (_, second) = await Bazaar.ListMaterialAsync(Frostmere, Rival, "Lesser Essence", 5);

        await Gold.GrantAsync(Frostmere, Buyer, 10_000, "test");
        await Bazaar.BuyMaterialAsync(Frostmere, Buyer, "Lesser Essence", 7, null);

        Assert.Equal(5, _db.MarketplaceListings.Find(first.Id)!.QuantitySold);
        Assert.Equal(ListingStatus.Sold, _db.MarketplaceListings.Find(first.Id)!.Status);
        Assert.Equal(2, _db.MarketplaceListings.Find(second!.Id)!.QuantitySold);
        Assert.Equal(7, await Held(Frostmere, Buyer, "Lesser Essence"));
    }

    [Fact]
    public async Task TheBuyerPaysInTheirWorld_AndTheSellerIsPaidInTheirs_LessATenth()
    {
        long unit = BazaarAssay.PriceOf(MaterialCategory.Essence, MaterialTier.Tier1);
        await Give(Emberhold, Seller, "Lesser Essence", 10);
        await Bazaar.ListMaterialAsync(Emberhold, Seller, "Lesser Essence", 10);
        await Gold.GrantAsync(Frostmere, Buyer, 10_000, "test");

        var bought = await Bazaar.BuyMaterialAsync(Frostmere, Buyer, "Lesser Essence", 10, unit);

        Assert.Equal(unit * 10, bought.Spent);
        Assert.Equal(10_000 - unit * 10, await Gold.BalanceAsync(Frostmere, Buyer));
        long deposit = DepositsPaid(Emberhold, Seller);
        Assert.True(deposit > 0);
        // Sold out, so the whole deposit comes back with the takings.
        Assert.Equal(BazaarAssay.NetOf(unit * 10) + deposit, await Bazaar.OwedAsync(Emberhold, Seller));
        Assert.Equal(Purse - deposit, await Gold.BalanceAsync(Emberhold, Seller));   // not until collected

        var (collected, balance) = await Bazaar.CollectAsync(Emberhold, Seller);
        Assert.Equal(BazaarAssay.NetOf(unit * 10) + deposit, collected);
        Assert.Equal(Purse, balance - BazaarAssay.NetOf(unit * 10));
        Assert.Equal(0, await Bazaar.OwedAsync(Emberhold, Seller));
        Assert.Equal(0, (await Bazaar.CollectAsync(Emberhold, Seller)).Collected);   // nothing twice
    }

    [Fact]
    public async Task APurchaseIsAllOrNothing()
    {
        await Give(Emberhold, Seller, "Lesser Essence", 3);
        await Bazaar.ListMaterialAsync(Emberhold, Seller, "Lesser Essence", 3);
        await Gold.GrantAsync(Frostmere, Buyer, 10_000, "test");

        var tooMany = await Bazaar.BuyMaterialAsync(Frostmere, Buyer, "Lesser Essence", 4, null);
        Assert.Equal(BazaarError.NotEnoughListed, tooMany.Outcome.Error);
        Assert.Equal(10_000, await Gold.BalanceAsync(Frostmere, Buyer));

        var broke = await Bazaar.BuyMaterialAsync(Emberhold, "pauper", "Lesser Essence", 1, null);
        Assert.Equal(BazaarError.CannotAfford, broke.Outcome.Error);
        Assert.Equal(0, _db.MarketplaceListings.Single().QuantitySold);
    }

    [Fact]
    public async Task ABuyerIsNeverSoldTheirOwnGoods()
    {
        await Give(Emberhold, Seller, "Lesser Essence", 5);
        await Bazaar.ListMaterialAsync(Emberhold, Seller, "Lesser Essence", 5);
        await Gold.GrantAsync(Emberhold, Seller, 10_000, "test");

        var own = await Bazaar.BuyMaterialAsync(Emberhold, Seller, "Lesser Essence", 1, null);
        Assert.Equal(BazaarError.NotEnoughListed, own.Outcome.Error);
        Assert.Empty(await Bazaar.MaterialsAsync(Seller));
        Assert.Single(await Bazaar.MaterialsAsync(Buyer));
    }

    [Fact]
    public async Task ARepricedItemIsRefused_NotCharged()
    {
        await Give(Emberhold, Seller, "Lesser Essence", 5);
        await Bazaar.ListMaterialAsync(Emberhold, Seller, "Lesser Essence", 5);
        await Gold.GrantAsync(Frostmere, Buyer, 10_000, "test");

        var stale = await Bazaar.BuyMaterialAsync(Frostmere, Buyer, "Lesser Essence", 1, quotedUnitPrice: 1);
        Assert.Equal(BazaarError.PriceChanged, stale.Outcome.Error);
        Assert.Equal(10_000, await Gold.BalanceAsync(Frostmere, Buyer));
    }

    [Fact]
    public async Task MyListingsSayHowManyStandAhead()
    {
        await Give(Frostmere, Rival, "Lesser Essence", 22);
        var (_, theirs) = await Bazaar.ListMaterialAsync(Frostmere, Rival, "Lesser Essence", 22);
        theirs!.CreatedAt = DateTime.UtcNow.AddMinutes(-5);
        _db.SaveChanges();
        await Give(Emberhold, Seller, "Lesser Essence", 6);
        await Bazaar.ListMaterialAsync(Emberhold, Seller, "Lesser Essence", 6);

        var mine = Assert.Single(await Bazaar.MineAsync(Emberhold, Seller));
        Assert.Equal(22, mine.UnitsAhead);
        Assert.Equal(BazaarAssay.PriceOf(MaterialCategory.Essence, MaterialTier.Tier1), mine.UnitPrice);
    }

    // -----------------------------------------------------------------
    // Equipment
    // -----------------------------------------------------------------

    [Fact]
    public async Task ALockedPiece_IsNotListed()
    {
        await Ledger.GrantAsync(Emberhold, Seller, new[] { Sword("blade-1") }, "test");
        await Ledger.SetLockedAsync(Emberhold, Seller, "blade-1", true);
        var (listed, listing) = await Bazaar.ListEquipmentAsync(Emberhold, Seller, "blade-1");
        Assert.Equal(BazaarError.Locked, listed.Error);
        Assert.Null(listing);
    }

    [Fact]
    public async Task ListingMany_ListsEachAsOne_AndRefusesTheLockedAlone()
    {
        await Ledger.GrantAsync(Emberhold, Seller, new[] { Sword("s-1"), Sword("s-2"), Sword("s-3") }, "test");
        await Ledger.SetLockedAsync(Emberhold, Seller, "s-2", true);
        var (listed, refused) = await Bazaar.ListEquipmentManyAsync(Emberhold, Seller, new[] { "s-1", "s-2", "s-3", "s-1" });
        Assert.Equal(new[] { "s-1", "s-3" }, listed);
        Assert.Equal("s-2", Assert.Single(refused).ItemId);
        Assert.True((await Ledger.FindAsync(Emberhold, Seller, "s-1"))?.Listed);
        Assert.False((await Ledger.FindAsync(Emberhold, Seller, "s-2"))?.Listed);
    }

    [Fact]
    public async Task EquipmentCrossesWorlds_AndArrivesInTheBuyersLedger()
    {
        await Ledger.GrantAsync(Emberhold, Seller, new[] { Sword("blade-1") }, "test");
        var (listed, listing) = await Bazaar.ListEquipmentAsync(Emberhold, Seller, "blade-1");
        Assert.True(listed.Succeeded);

        var board = Assert.Single(await Bazaar.EquipmentAsync(Buyer));
        Assert.Equal("Emberhold", board.FromWorld);
        Assert.Equal(BazaarAssay.PriceOf(Sword("blade-1")), board.Price);

        await Gold.GrantAsync(Frostmere, Buyer, 100_000, "test");
        var bought = await Bazaar.BuyEquipmentAsync(Frostmere, Buyer, listing!.Id, board.Price);
        Assert.True(bought.Outcome.Succeeded);
        Assert.Equal("blade-1", bought.Item!.Id);

        Assert.Single(await Ledger.HeldAsync(Frostmere, Buyer));
        Assert.Empty(await Ledger.HeldAsync(Emberhold, Seller));
        // The tenth is kept; the deposit comes back with the takings.
        Assert.Equal(BazaarAssay.NetOf(board.Price) + BazaarAssay.DepositOn(board.Price), await Bazaar.OwedAsync(Emberhold, Seller));

        var sold = Assert.Single(await Bazaar.MineAsync(Emberhold, Seller));
        Assert.Equal("Frostmere", sold.SoldIntoWorld);
    }

    [Fact]
    public async Task AnItemIdTakenInTheBuyersWorld_IsGivenAFreshOne()
    {
        await Ledger.GrantAsync(Emberhold, Seller, new[] { Sword("same-id") }, "test");
        await Ledger.GrantAsync(Frostmere, "someone", new[] { Sword("same-id") }, "test");
        var (_, listing) = await Bazaar.ListEquipmentAsync(Emberhold, Seller, "same-id");
        await Gold.GrantAsync(Frostmere, Buyer, 100_000, "test");

        var bought = await Bazaar.BuyEquipmentAsync(Frostmere, Buyer, listing!.Id, null);

        Assert.NotEqual("same-id", bought.Item!.Id);
        Assert.Equal(bought.Item.Id, Assert.Single(await Ledger.HeldAsync(Frostmere, Buyer)).ItemId);
    }

    [Fact]
    public async Task EquipmentIsSoldOnce()
    {
        await Ledger.GrantAsync(Emberhold, Seller, new[] { Sword("blade-1") }, "test");
        var (_, listing) = await Bazaar.ListEquipmentAsync(Emberhold, Seller, "blade-1");
        await Gold.GrantAsync(Frostmere, Buyer, 100_000, "test");
        await Gold.GrantAsync(Frostmere, Rival, 100_000, "test");

        Assert.True((await Bazaar.BuyEquipmentAsync(Frostmere, Buyer, listing!.Id, null)).Outcome.Succeeded);
        var late = await Bazaar.BuyEquipmentAsync(Frostmere, Rival, listing.Id, null);
        Assert.Equal(BazaarError.NotActive, late.Outcome.Error);
        Assert.Equal(100_000 + Purse, await Gold.BalanceAsync(Frostmere, Rival));
    }

    // -----------------------------------------------------------------
    // Hardening 5 and 7: the server's own checks on a listed piece
    // -----------------------------------------------------------------

    /// <summary>A stored save holding <paramref name="item"/>, worn by <paramref name="wearer"/> if named.</summary>
    private async Task SaveHoldingAsync(Guid realm, string user, ItemSaveData item, string? wearer)
    {
        var node = System.Text.Json.JsonSerializer.SerializeToNode(item)!.AsObject();
        node["EquippedByCharacterId"] = wearer;
        var save = new JsonObject { ["Characters"] = new JsonArray(), ["InventoryItems"] = new JsonArray(node) };
        await _db.AddPlayerSaveAsync(realm, user, save.ToJsonString());
    }

    [Fact]
    public async Task AWornPiece_CannotBeListed_WhateverTheRequestSays()
    {
        await Ledger.GrantAsync(Emberhold, Seller, new[] { Sword("blade-1") }, "test");
        await SaveHoldingAsync(Emberhold, Seller, Sword("blade-1"), wearer: "hero-1");

        var (outcome, listing) = await Bazaar.ListEquipmentAsync(Emberhold, Seller, "blade-1");

        Assert.Equal(BazaarError.Equipped, outcome.Error);
        Assert.Null(listing);
        Assert.Single(await Ledger.HeldAsync(Emberhold, Seller));
    }

    [Fact]
    public async Task AListedPiece_LeavesTheStoredSave_SoServerPowerStopsCountingIt()
    {
        await Ledger.GrantAsync(Emberhold, Seller, new[] { Sword("blade-1") }, "test");
        await SaveHoldingAsync(Emberhold, Seller, Sword("blade-1"), wearer: null);

        Assert.True((await Bazaar.ListEquipmentAsync(Emberhold, Seller, "blade-1")).Outcome.Succeeded);

        var save = await MarchingArmy.LoadPlayerSaveAsync(_db, NullLogger.Instance, Emberhold, Seller);
        Assert.NotNull(save);
        Assert.DoesNotContain(save!.InventoryItems ?? new List<ItemSaveData>(), i => i.Id == "blade-1");
    }

    [Fact]
    public async Task PullingBackEquipmentReturnsIt()
    {
        await Ledger.GrantAsync(Emberhold, Seller, new[] { Sword("blade-1") }, "test");
        var (_, listing) = await Bazaar.ListEquipmentAsync(Emberhold, Seller, "blade-1");
        Assert.Empty(await Ledger.HeldAsync(Emberhold, Seller));

        var (outcome, item, _) = await Bazaar.PullBackAsync(Emberhold, Seller, listing!.Id);
        Assert.True(outcome.Succeeded);
        Assert.Equal("blade-1", item!.Id);
        Assert.Single(await Ledger.HeldAsync(Emberhold, Seller));
    }

    [Fact]
    public async Task OnlyTheSellerMayPullBack_FromTheWorldItCameFrom()
    {
        await Ledger.GrantAsync(Emberhold, Seller, new[] { Sword("blade-1") }, "test");
        var (_, listing) = await Bazaar.ListEquipmentAsync(Emberhold, Seller, "blade-1");

        Assert.Equal(BazaarError.NotYours, (await Bazaar.PullBackAsync(Emberhold, Rival, listing!.Id)).Outcome.Error);
        Assert.Equal(BazaarError.NotYours, (await Bazaar.PullBackAsync(Frostmere, Seller, listing.Id)).Outcome.Error);
    }

    // -----------------------------------------------------------------
    // A world resets
    // -----------------------------------------------------------------

    [Fact]
    public async Task AResetDestroysThatWorldsUnsoldGoods_ButPaysWhatWasEarned()
    {
        await Give(Emberhold, Seller, "Lesser Essence", 10);
        await Bazaar.ListMaterialAsync(Emberhold, Seller, "Lesser Essence", 10);
        await Ledger.GrantAsync(Emberhold, Seller, new[] { Sword("blade-1") }, "test");
        await Bazaar.ListEquipmentAsync(Emberhold, Seller, "blade-1");
        await Give(Frostmere, Rival, "Legendary Shard", 2);
        await Bazaar.ListMaterialAsync(Frostmere, Rival, "Legendary Shard", 2);

        await Gold.GrantAsync(Frostmere, Buyer, 100_000, "test");
        await Bazaar.BuyMaterialAsync(Frostmere, Buyer, "Lesser Essence", 4, null);
        long earned = await Bazaar.OwedAsync(Emberhold, Seller);

        await BazaarService.ExpireRealmAsync(_db, Gold, _log, Emberhold);

        Assert.Equal(Purse - DepositsPaid(Emberhold, Seller) + earned, await Gold.BalanceAsync(Emberhold, Seller));
        Assert.Equal(0, await Bazaar.OwedAsync(Emberhold, Seller));
        Assert.Empty(await Bazaar.EquipmentAsync(Buyer));
        Assert.Empty(_db.ItemGrants.Where(g => g.ItemId == "blade-1"));
        Assert.Equal(0, await Held(Emberhold, Seller, "Lesser Essence"));   // destroyed, not returned

        // Another world's goods are untouched.
        var left = Assert.Single(await Bazaar.MaterialsAsync(Buyer));
        Assert.Equal("Legendary Shard", left.Name);
    }

    // -----------------------------------------------------------------
    // Who may buy gear (season-reset.md §6)
    // -----------------------------------------------------------------

    /// <summary>The limit is the Forge's: whatever tier a best hero could temper to, the Bazaar sells them.</summary>
    [Fact]
    public void GearIsSold_UpToTheTierTheForgeWouldTemperTo()
    {
        for (int tier = 1; tier <= 10; tier++)
            for (int level = 1; level <= 35; level++)
            {
                var item = Sword("a");
                item.PowerTier = (ItemPowerTier)tier;
                Assert.Equal(tier <= ForgeRules.TemperCap(level), BazaarAssay.TooStrongFor(item, level) == null);
            }
    }

    [Fact]
    public async Task GearAboveTheBuyersBestHero_IsRefused_SayingThatItIsTheLevel_AndCostsNothing()
    {
        await Ledger.GrantAsync(Emberhold, Seller, new[] { Sword("blade") }, "test");
        var (listed, listing) = await Bazaar.ListEquipmentAsync(Emberhold, Seller, "blade");
        Assert.True(listed.Succeeded);
        await Best(Frostmere, Buyer, 8);

        // Not even the gold for it: the level is still what is said.
        var poor = await Bazaar.BuyEquipmentAsync(Frostmere, Buyer, listing!.Id, null);
        Assert.Equal(BazaarError.TooStrong, poor.Outcome.Error);
        await Gold.GrantAsync(Frostmere, Buyer, 100_000, "test");
        var refused = await Bazaar.BuyEquipmentAsync(Frostmere, Buyer, listing.Id, null);
        Assert.Equal("The Bazaar sells tier 4 gear once one of your heroes is level 9. Your best is level 8.", refused.Outcome.Message);
        Assert.Equal(100_000, await Gold.BalanceAsync(Frostmere, Buyer));

        // A strong hero in another realm does not count: the piece would arrive here.
        await Best(Emberhold, Buyer, 30);
        Assert.False((await Bazaar.BuyEquipmentAsync(Frostmere, Buyer, listing.Id, null)).Outcome.Succeeded);

        await Best(Frostmere, Buyer, 9);
        Assert.True((await Bazaar.BuyEquipmentAsync(Frostmere, Buyer, listing.Id, null)).Outcome.Succeeded);
    }

    [Fact]
    public async Task SomeoneWithNoHeroesYet_CountsAsLevelOne()
    {
        var plain = Sword("plain");
        plain.PowerTier = ItemPowerTier.Tier1;
        await Ledger.GrantAsync(Emberhold, Seller, new[] { plain, Sword("blade") }, "test");
        var (_, first) = await Bazaar.ListEquipmentAsync(Emberhold, Seller, "plain");
        var (_, second) = await Bazaar.ListEquipmentAsync(Emberhold, Seller, "blade");
        await Gold.GrantAsync(Frostmere, "stranger", 100_000, "test");
        Assert.True((await Bazaar.BuyEquipmentAsync(Frostmere, "stranger", first!.Id, null)).Outcome.Succeeded);
        Assert.Equal(BazaarError.TooStrong, (await Bazaar.BuyEquipmentAsync(Frostmere, "stranger", second!.Id, null)).Outcome.Error);
    }
    // -----------------------------------------------------------------
    // Goods from the house (goods flow, Mike 2026-12-21)
    // -----------------------------------------------------------------

    [Fact]
    public async Task TheHouseSellsGoods_InARealmOfBases_AtItsPrice_AndNothingElse()
    {
        var land = TestWorld.OwnedBy(Buyer, "r0", tier: 1);
        land.RuleSet = MuggaLuggaTD.Shared.World.WorldRuleSets.Bases;
        await _db.AddWorldAsync(Frostmere, TestWorld.Blob(land));
        await Gold.GrantAsync(Frostmere, Buyer, 2_000, "test");

        var bought = await Bazaar.BuyGoodsAsync(Frostmere, Buyer, "Timber", 150, BazaarAssay.GoodsHousePrice);
        Assert.True(bought.Outcome.Succeeded, bought.Outcome.Message);
        Assert.Equal(150 * BazaarAssay.GoodsHousePrice, bought.Spent);
        Assert.Equal(150, await Held(Frostmere, Buyer, "Timber"));
        Assert.Equal(2_000 - 1_500, await Gold.BalanceAsync(Frostmere, Buyer));

        Assert.Equal(BazaarError.CannotAfford, (await Bazaar.BuyGoodsAsync(Frostmere, Buyer, "Timber", 100, null)).Outcome.Error);
        Assert.Equal(BazaarError.PriceChanged, (await Bazaar.BuyGoodsAsync(Frostmere, Buyer, "Timber", 1, 2)).Outcome.Error);
        Assert.Equal(BazaarError.UnknownGoods, (await Bazaar.BuyGoodsAsync(Frostmere, Buyer, "Lesser Essence", 1, null)).Outcome.Error);
        Assert.False((await Bazaar.BuyGoodsAsync(Frostmere, Buyer, "Timber", BazaarAssay.GoodsHouseMostAtOnce + 1, null)).Outcome.Succeeded);
        Assert.Equal(150, await Held(Frostmere, Buyer, "Timber"));

        // A realm of the older rules buys goods only from other players.
        await Gold.GrantAsync(Emberhold, Buyer, 2_000, "test");
        await _db.AddWorldAsync(Emberhold, TestWorld.Blob(TestWorld.OwnedBy(Buyer, "r0", tier: 1)));
        Assert.False((await Bazaar.BuyGoodsAsync(Emberhold, Buyer, "Timber", 1, null)).Outcome.Succeeded);
        Assert.Equal(2_000, await Gold.BalanceAsync(Emberhold, Buyer));
    }
}
