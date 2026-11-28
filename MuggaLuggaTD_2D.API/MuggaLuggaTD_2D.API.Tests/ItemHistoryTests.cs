using Enums;
using Items.Models;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;
using StateManagement.Models;
using Xunit;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// An item's story and its lock (design 18a ITS STORY, 18e Lock; Mike 2026-11-28/29). What is pinned: a drop says where
/// and by which company; the Forge and a sale add lines rather than erase the origin; an older piece falls back to its
/// ledger row; and a lock holds on the server, survives the Forge, and is cleared by a sale.
/// </summary>
public class ItemHistoryTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private static readonly Guid Realm = Guid.NewGuid();
    private const string Player = "player-1";
    private const string Buyer = "player-2";

    private ItemLedgerService Ledger => new(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance);

    public void Dispose() => _db.Dispose();

    private static ItemSaveData Sword(string id) => new()
    {
        Id = id, ItemName = "Iron Sword", ItemCount = 1, ItemType = ItemTypes.Weapon,
        Rarity = ItemRarityTypes.Magic, PowerTier = ItemPowerTier.Tier2,
    };

    private Guid Run(string site, params string[] fighters)
    {
        var run = new PveRun
        {
            GameInstanceId = Realm, UserId = Player, LocationId = site,
            FighterIdsJson = System.Text.Json.JsonSerializer.Serialize(fighters),
        };
        _db.PveRuns.Add(run);
        _db.SaveChanges();
        return run.Id;
    }

    private void Company(string name, int order, params string[] heroes)
    {
        _db.PlayerParties.Add(new PlayerParty
        {
            GameInstanceId = Realm, UserId = Player, Name = name, SortOrder = order,
            CharacterIdsJson = System.Text.Json.JsonSerializer.Serialize(heroes),
        });
        _db.SaveChanges();
    }

    [Fact]
    public async Task ADrop_SaysWhereAndWhichCompanyFoughtForIt()
    {
        Company("The Vanguard", 0, "h1", "h2");
        Company("Second Spear", 1, "h3", "h4", "h5");
        var run = Run("r53:4", "h3", "h4");

        await Ledger.GrantAsync(Realm, Player, new[] { Sword("s1") }, $"pve-claim run={run}");

        var entry = Assert.Single((await Ledger.StoryAsync(Realm, Player, "s1"))!);
        Assert.Equal(ItemHistoryKinds.Dropped, entry.Kind);
        Assert.Equal("r53:4", entry.SiteId);
        Assert.Equal("Second Spear", entry.Company);
    }

    [Fact]
    public async Task TheForge_AddsALine_AndTheOriginStays()
    {
        var run = Run("r53:1");
        await Ledger.GrantAsync(Realm, Player, new[] { Sword("s1") }, $"horde-claim run={run}");

        var tempered = Sword("s1");
        tempered.PowerTier = ItemPowerTier.Tier3;
        await Ledger.ReplaceAsync(Realm, Player, tempered, "forge temper Tier2->Tier3");
        await _db.SaveChangesAsync();

        var story = (await Ledger.StoryAsync(Realm, Player, "s1"))!;
        Assert.Equal(new[] { ItemHistoryKinds.Dropped, ItemHistoryKinds.Tempered }, story.Select(e => e.Kind));
        Assert.Equal("r53:1", story[0].SiteId);
        Assert.Equal("forge temper Tier2->Tier3", story[1].Detail);
    }

    [Fact]
    public async Task AnOlderPiece_FallsBackToItsLedgerRow()
    {
        _db.ItemGrants.Add(new ItemGrant
        {
            GameInstanceId = Realm, UserId = Player, ItemId = "old", ItemJson = "{}", Source = "adopted",
            GrantedAt = new DateTime(2026, 9, 29, 0, 0, 0, DateTimeKind.Utc),
        });
        _db.ItemLedgerStates.Add(new ItemLedgerState { GameInstanceId = Realm, UserId = Player });
        _db.SaveChanges();

        var entry = Assert.Single((await Ledger.StoryAsync(Realm, Player, "old"))!);
        Assert.Equal(ItemHistoryKinds.Held, entry.Kind);
        Assert.Equal(9, entry.At.Month);
    }

    [Fact]
    public async Task AStory_IsOnlyForWhoeverHoldsIt()
    {
        await Ledger.GrantAsync(Realm, Player, new[] { Sword("s1") }, "quest q1");
        Assert.Null(await Ledger.StoryAsync(Realm, Buyer, "s1"));
        Assert.Equal(ItemHistoryKinds.Reward, Assert.Single((await Ledger.StoryAsync(Realm, Player, "s1"))!).Kind);
    }

    [Fact]
    public async Task ASale_IsSoldThenBought_AndTheLockIsLeftBehind()
    {
        await Ledger.GrantAsync(Realm, Player, new[] { Sword("s1") }, "quest q1");
        Assert.True(await Ledger.SetLockedAsync(Realm, Player, "s1", true));
        // The Bazaar refuses a locked piece before it escrows; escrow itself is the ledger's, so unlock to sell.
        await Ledger.SetLockedAsync(Realm, Player, "s1", false);
        var listing = Guid.NewGuid();
        await Ledger.EscrowAsync(Realm, Player, "s1", listing);
        await Ledger.SetLockedAsync(Realm, Player, "s1", true);   // listed: it can't be locked
        Assert.NotNull(await Ledger.TransferAsync(Realm, listing, Buyer));

        var story = (await Ledger.StoryAsync(Realm, Buyer, "s1"))!;
        Assert.Equal(new[] { ItemHistoryKinds.Reward, ItemHistoryKinds.Sold, ItemHistoryKinds.Bought }, story.Select(e => e.Kind));
        Assert.False(await Ledger.IsLockedAsync(Realm, Buyer, "s1"));
    }

    [Fact]
    public async Task ALock_IsTheHoldersAndSurvivesTheForge()
    {
        await Ledger.GrantAsync(Realm, Player, new[] { Sword("s1"), Sword("s2") }, "quest q1");
        Assert.True(await Ledger.SetLockedAsync(Realm, Player, "s1", true));
        Assert.False(await Ledger.SetLockedAsync(Realm, Buyer, "s2", true), "not theirs");

        await Ledger.ReplaceAsync(Realm, Player, Sword("s1"), "forge reforge");
        await _db.SaveChangesAsync();

        Assert.Equal(new[] { "s1" }, await Ledger.LockedIdsAsync(Realm, Player));
        Assert.True(await Ledger.IsLockedAsync(Realm, Player, "s1"));
        Assert.True(await Ledger.SetLockedAsync(Realm, Player, "s1", false));
        Assert.Empty(await Ledger.LockedIdsAsync(Realm, Player));
    }

    [Theory]
    [InlineData("pve-claim run=6f1c2a8e-1d2b-4c3d-9e4f-5a6b7c8d9e0f", ItemHistoryKinds.Dropped)]
    [InlineData("auto user=u fights=3", ItemHistoryKinds.Dropped)]
    [InlineData("first-steps chest", ItemHistoryKinds.Reward)]
    [InlineData("season 3 chest", ItemHistoryKinds.Reward)]
    [InlineData("starter gear", ItemHistoryKinds.Starter)]
    [InlineData("adopted", ItemHistoryKinds.Held)]
    [InlineData("forge temper Tier2->Tier3", ItemHistoryKinds.Held)]
    [InlineData("debug forge pieces", ItemHistoryKinds.Granted)]
    public void ASource_HasAKind(string source, string kind) => Assert.Equal(kind, ItemLedgerService.KindOfSource(source));
}
