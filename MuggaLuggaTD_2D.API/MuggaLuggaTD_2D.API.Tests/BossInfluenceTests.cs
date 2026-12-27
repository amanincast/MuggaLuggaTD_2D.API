using Enums;
using Items.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// Boss influences and delve trophies (queue earth-kingdom #13, Mike's answers 2026-12-08): what a stratum boss drops and
/// on which slot, the rarity floor by pass, the first-defeat points, the trophies and titles, and the claim that pays them.
/// </summary>
public class BossInfluenceTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeGameContent _content = new()
    {
        DroppableItems = new[]
        {
            new ItemTemplate { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon },
            new ItemTemplate { ItemName = "Miner's Hauberk", ItemType = ItemTypes.BodyArmor },
            new ItemTemplate { ItemName = "Iron Cap", ItemType = ItemTypes.Helmet },
            new ItemTemplate { ItemName = "Treads", ItemType = ItemTypes.Boots },
        }
    };

    public void Dispose() => _db.Dispose();

    // -----------------------------------------------------------------
    // The rules
    // -----------------------------------------------------------------

    [Fact]
    public void EachBoss_HasAPool_AndEachInfluenceItsOwnSlot()
    {
        Assert.Equal(ItemTypes.BodyArmor, Assert.Single(BossInfluenceRules.PoolOf(0)).Slot);   // the Foreman
        Assert.Equal(ItemTypes.Weapon, Assert.Single(BossInfluenceRules.PoolOf(1)).Slot);      // the Crystal Matriarch
        Assert.Equal(ItemTypes.Helmet, Assert.Single(BossInfluenceRules.PoolOf(2)).Slot);      // the Champion
        Assert.Equal(ItemTypes.Boots, Assert.Single(BossInfluenceRules.PoolOf(3)).Slot);       // the Heart Wyrm
        Assert.Equal(BossInfluenceRules.All.Count, BossInfluenceRules.All.Select(i => i.Id).Distinct().Count());
        // The Furnace's are another choice for three of those slots; a piece still holds one.
        var bosses = BossInfluenceRules.All.Where(i => i.World != OtherWorld.Furnace).ToList();
        Assert.Equal(bosses.Count, bosses.Select(i => i.Slot).Distinct().Count());
        Assert.Equal(new[] { ItemTypes.Weapon, ItemTypes.Gloves, ItemTypes.BodyArmor }, BossInfluenceRules.Of(OtherWorld.Furnace).Select(i => i.Slot));
    }

    [Theory]
    [InlineData(10, true)]     // the Foreman
    [InlineData(5, false)]     // a boss, not a stratum boss
    [InlineData(9, false)]
    [InlineData(20, true)]     // the Crystal Matriarch (queue #9)
    [InlineData(30, true)]     // the Deposed King's Champion (queue #10)
    [InlineData(40, true)]     // the Heart Wyrm (queue #11)
    [InlineData(50, true)]     // the Elder Foreman
    [InlineData(90, true)]
    public void OnlyTheBuiltStrata_Drop(int depth, bool drops) =>
        Assert.Equal(drops, BossInfluenceRules.Drops(depth));

    [Theory]
    [InlineData(10, ItemRarityTypes.Magic)]
    [InlineData(40, ItemRarityTypes.Magic)]
    [InlineData(50, ItemRarityTypes.Rare)]
    [InlineData(80, ItemRarityTypes.Rare)]
    [InlineData(90, ItemRarityTypes.Legendary)]
    [InlineData(130, ItemRarityTypes.Legendary)]   // the delve's climb stops there (2.73.0)
    [InlineData(1000, ItemRarityTypes.Legendary)]
    public void TheFloor_IsMagic_ThenATierAPassDeeper(int depth, ItemRarityTypes floor)
    {
        Assert.Equal(floor, BossInfluenceRules.MinimumRarity(depth));
        var random = new Random(7);
        for (int i = 0; i < 200; i++)
        {
            var rolled = BossInfluenceRules.RollRarity(depth, random);
            Assert.InRange((int)rolled, (int)floor, Math.Min((int)floor + 2, (int)ItemRarityTypes.Legendary));
        }
    }

    [Theory]
    [InlineData(10, 40)]
    [InlineData(20, 60)]
    [InlineData(30, 80)]
    [InlineData(40, 100)]
    [InlineData(50, 120)]      // Mike: the Foreman at 50 is 120
    [InlineData(90, 200)]      // and at 90, 200
    [InlineData(60, 140)]
    [InlineData(5, 0)]
    [InlineData(11, 0)]
    public void FirstDefeats_Pay_40_60_80_100_And80APassDeeper(int depth, double points) =>
        Assert.Equal(points, BossInfluenceRules.FirstDefeatPoints(depth));

    [Fact]
    public void Trophies_AreOneABossBeaten_AndTheTitleIsTheDeepests()
    {
        Assert.Empty(BossInfluenceRules.TrophiesFor(9));
        Assert.Null(BossInfluenceRules.TitleFor(9));
        Assert.Equal(new[] { 1, 2 }, BossInfluenceRules.TrophiesFor(27));
        Assert.Equal("Crystal-Shatterer", BossInfluenceRules.TitleFor(27));
        Assert.Equal("Wyrmslayer", BossInfluenceRules.TitleFor(40));
        Assert.Equal("Foreman-Breaker II", BossInfluenceRules.TitleFor(50));
        Assert.Equal("Wyrmslayer III", BossInfluenceRules.TitleFor(120));
        Assert.Equal("The Foreman's Pick", BossInfluenceRules.TrophyName(1));
        Assert.Equal("The Foreman's Pick, Deeper", BossInfluenceRules.TrophyName(5));
        Assert.Equal("The Wyrm's Heart, Deepest", BossInfluenceRules.TrophyName(12));
    }

    [Fact]
    public void APiece_CarriesItsInfluence_OnItsSlot_AtLeastTheFloor_AndCountsForPower()
    {
        var piece = BossInfluenceRules.Make(50, DelveRules.Level(50), _content.DroppableItems.ToList(), new Random(3))!;
        Assert.Equal(BossInfluenceRules.StoneWard, piece.BossInfluence);
        Assert.Equal(ItemTypes.BodyArmor, piece.ItemType);
        Assert.True(piece.Rarity >= ItemRarityTypes.Rare);

        var plain = ForgeRules.Copy(piece);
        Assert.Equal(BossInfluenceRules.StoneWard, plain.BossInfluence);
        plain.BossInfluence = null;
        Assert.Equal(BossInfluenceRules.Power,
            PartyPowerCalculator.CalculateItemPower(piece) - PartyPowerCalculator.CalculateItemPower(plain));
    }

    [Fact]
    public void NoTemplateForTheSlot_DropsNothing()
    {
        var weaponsOnly = new List<ItemTemplate> { new() { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon } };
        Assert.Null(BossInfluenceRules.Make(10, 15, weaponsOnly, new Random(1)));
    }

    [Fact]
    public void AFirstDefeat_AlwaysDrops_AndAReplay_DropsAQuarterOfTheTime()
    {
        // Mike, 2026-12-10: certain the first time, 25% on every replay of the same depth.
        var templates = _content.DroppableItems.ToList();
        var random = new Random(7);
        for (int i = 0; i < 200; i++)
            Assert.NotNull(BossInfluenceRules.Roll(10, DelveRules.Level(10), templates, firstDefeat: true, random));

        int dropped = Enumerable.Range(0, 4000)
            .Count(_ => BossInfluenceRules.Roll(10, DelveRules.Level(10), templates, firstDefeat: false, random) != null);
        Assert.InRange(dropped / 4000.0, 0.22, 0.28);

        // A leg with no stratum boss drops nothing, first defeat or not.
        Assert.Null(BossInfluenceRules.Roll(5, DelveRules.Level(5), templates, firstDefeat: true, random));
    }

    [Fact]
    public void TheForge_NeverTouchesTheInfluence()
    {
        var piece = BossInfluenceRules.Make(10, 15, _content.DroppableItems.ToList(), new Random(5))!;
        var raised = ForgeRules.Preview(piece, piece.PowerTier + 1, piece.Rarity + 1);
        Assert.Equal(BossInfluenceRules.StoneWard, raised.BossInfluence);
    }

    // -----------------------------------------------------------------
    // The claim
    // -----------------------------------------------------------------

    private GoldService Gold => new(_db, new FakeSessionLog(), NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet => new(_db, new FakeSessionLog(), NullLogger<MaterialWalletService>.Instance);
    private ItemLedgerService Items => new(_db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance);
    private TavernService Tavern => new(_db, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<TavernService>.Instance);
    private PartyService Parties => new(_db, Tavern, _content, Wallet, Gold, new FakeSessionLog(), NullLogger<PartyService>.Instance, Items);
    private OtherWorldService Worlds => new(_db, new FakeSessionLog());
    private WorldPveService Pve => new(_db, _content, Wallet, Gold, Tavern, NullLogger<WorldPveService>.Instance, Items);
    private DelveService Delve => new(_db);

    private async Task<(Guid Instance, Guid Company)> SeedAtAsync(int deepest)
    {
        var instance = await _db.AddInstanceAsync();
        var capital = TestWorld.OwnedBy(TestIds.Player, "r0");
        capital.IsCapital = true;
        await _db.AddWorldAsync(instance.Id, TestWorld.Blob(capital));
        var save = TestSave.Roster(TestSave.Character("hero-1", 20), TestSave.Character("hero-2", 20));
        save.ActiveCharacterIds = new List<string> { "hero-1", "hero-2" };
        await _db.AddPlayerSaveAsync(instance.Id, TestIds.Player, TestSave.ToJson(save));
        await Worlds.UnlockAsync(instance.Id, TestIds.Player, OtherWorld.Earth, "test");
        var (_, list) = await Parties.ListAsync(instance.Id, TestIds.Player);
        var id = list!.Parties.Single().Id;
        var party = await _db.PlayerParties.SingleAsync(p => p.Id == id);
        party.WorldId = OtherWorldRules.Key(OtherWorld.Earth);
        party.State = CompanyState.Abroad;
        party.SiteId = null;
        await _db.SaveChangesAsync();
        await Wallet.GrantAsync(instance.Id, TestIds.Player,
            new List<MaterialGrant> { new MaterialGrant { MaterialName = GlimmerRules.Name, Quantity = 500 } }, "test");
        await Delve.DebugSetDeepestAsync(instance.Id, TestIds.Player, deepest);
        return (instance.Id, id);
    }

    private async Task<PveClaimResponse> WinAsync(Guid instance, Guid company, int depth)
    {
        var (begun, runId, _) = await Pve.BeginDelveAsync(instance, TestIds.Player,
            new PveBeginRequest(DelveRules.SiteId(depth), SharedContract.Version, PartyId: company));
        Assert.True(begun.Succeeded, begun.Message);
        var run = await _db.PveRuns.SingleAsync(r => r.Id == runId);
        run.StartedAt = DateTime.UtcNow.AddMinutes(-3);
        await _db.SaveChangesAsync();
        var (claimed, response, _) = await Pve.ClaimAsync(instance, TestIds.Player, "Mira", new PveClaimRequest(runId, SharedContract.Version));
        Assert.True(claimed.Succeeded, claimed.Message);
        return response!;
    }

    [Fact]
    public async Task TheForeman_PaysPointsOnlyTheFirstTime_AndFarmingHimDropsHisInfluence()
    {
        var (instance, company) = await SeedAtAsync(9);

        var first = await WinAsync(instance, company, 10);
        Assert.True(first.Delve!.NewDeepest);
        Assert.Equal(40, first.Delve.FirstDefeatPoints);

        // Farm the boss leg from checkpoint 9: 25% a kill, so 60 kills all but never miss (0.75^60 ≈ 3e-8).
        var influenced = new List<ItemSaveData>();
        // The first defeat always drops one (Mike, 2026-12-10).
        Assert.NotNull(first.Delve.InfluenceItemId);
        influenced.Add(first.Items.Single(i => i.Id == first.Delve.InfluenceItemId));
        for (int i = 0; i < 60; i++)
        {
            var again = await WinAsync(instance, company, 10);
            Assert.False(again.Delve!.NewDeepest);
            Assert.Equal(0, again.Delve.FirstDefeatPoints);
            if (again.Delve.InfluenceItemId != null) influenced.Add(again.Items.Single(p => p.Id == again.Delve.InfluenceItemId));
        }

        Assert.NotEmpty(influenced);
        Assert.InRange(influenced.Count, 3, 35);
        Assert.All(influenced, piece =>
        {
            Assert.Equal(BossInfluenceRules.StoneWard, piece.BossInfluence);
            Assert.Equal(ItemTypes.BodyArmor, piece.ItemType);
            Assert.True(piece.Rarity >= ItemRarityTypes.Magic);
        });

        // The ledger holds the influence, so a save cannot drop or add one.
        var grant = await _db.ItemGrants.SingleAsync(g => g.ItemId == influenced[0].Id);
        Assert.Contains(BossInfluenceRules.StoneWard, grant.ItemJson);
    }

    [Fact]
    public async Task AnOrdinaryLeg_AndAPlainBoss_DropNoInfluence_AndPayNoPoints()
    {
        var (instance, company) = await SeedAtAsync(4);
        for (int i = 0; i < 12; i++)
        {
            var won = await WinAsync(instance, company, 5);
            Assert.Null(won.Delve!.InfluenceItemId);
            Assert.Equal(0, won.Delve.FirstDefeatPoints);
            Assert.DoesNotContain(won.Items, p => p.BossInfluence != null);
        }
    }

    [Fact]
    public async Task TheMatriarch_PaysHerFirstDefeat_AndFarmingHerDropsCrystalSplitWeapons()
    {
        var (instance, company) = await SeedAtAsync(19);
        var first = await WinAsync(instance, company, 20);
        Assert.Equal(60, first.Delve!.FirstDefeatPoints);

        // Her stratum is built (queue #9): 25% a kill, so 60 kills all but never miss.
        var influenced = new List<ItemSaveData>();
        // The first defeat always drops one (Mike, 2026-12-10).
        Assert.NotNull(first.Delve.InfluenceItemId);
        influenced.Add(first.Items.Single(i => i.Id == first.Delve.InfluenceItemId));
        for (int i = 0; i < 60; i++)
        {
            var again = await WinAsync(instance, company, 20);
            if (again.Delve!.InfluenceItemId != null) influenced.Add(again.Items.Single(p => p.Id == again.Delve.InfluenceItemId));
        }

        Assert.NotEmpty(influenced);
        Assert.All(influenced, piece =>
        {
            Assert.Equal(BossInfluenceRules.CrystalSplit, piece.BossInfluence);
            Assert.Equal(ItemTypes.Weapon, piece.ItemType);
        });
    }

    [Fact]
    public async Task TheHeartWyrm_PaysItsFirstDefeat_AndFarmingItDropsTremorStepBoots()
    {
        var (instance, company) = await SeedAtAsync(39);
        var first = await WinAsync(instance, company, 40);
        Assert.Equal(100, first.Delve!.FirstDefeatPoints);

        // Its stratum is built (queue #11): 25% a kill, so 60 kills all but never miss.
        var influenced = new List<ItemSaveData>();
        // The first defeat always drops one (Mike, 2026-12-10).
        Assert.NotNull(first.Delve.InfluenceItemId);
        influenced.Add(first.Items.Single(i => i.Id == first.Delve.InfluenceItemId));
        for (int i = 0; i < 60; i++)
        {
            var again = await WinAsync(instance, company, 40);
            if (again.Delve!.InfluenceItemId != null) influenced.Add(again.Items.Single(p => p.Id == again.Delve.InfluenceItemId));
        }

        Assert.NotEmpty(influenced);
        Assert.All(influenced, piece =>
        {
            Assert.Equal(BossInfluenceRules.TremorStep, piece.BossInfluence);
            Assert.Equal(ItemTypes.Boots, piece.ItemType);
        });
    }
}
