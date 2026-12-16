using Enums;
using Items.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// The Guided Path (grown from First Steps, design 12c). What is pinned: the Rare chest waits for every step of the
/// path and opens once; it holds a piece the ledger knows was granted; progress is per world, and a reset starts it
/// over; a client may report only the steps that grant nothing; and a step the realm already shows is done and written
/// down (row 8: grandfathering), including chapter 3's named region.
/// </summary>
public class FirstStepsTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private static readonly Guid Emberhold = Guid.NewGuid();
    private static readonly Guid Frostmere = Guid.NewGuid();
    private const string Player = "player";

    private readonly FakeGameContent _content = new()
    {
        DroppableItems = new[]
        {
            new ItemTemplate { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon },
        }
    };

    private readonly FakeSessionLog _log = new();

    public FirstStepsTests()
    {
        _db.GameInstances.Add(new GameInstance { Id = Emberhold, Name = "Emberhold", OwnerId = Player });
        _db.GameInstances.Add(new GameInstance { Id = Frostmere, Name = "Frostmere", OwnerId = Player });
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    private ItemLedgerService Ledger => new(_db, _log, NullLogger<ItemLedgerService>.Instance);
    private MaterialWalletService Wallet => new(_db, _log, NullLogger<MaterialWalletService>.Instance);
    private GoldService Gold => new(_db, _log, NullLogger<GoldService>.Instance);

    private FirstStepsService Steps => new(_db, _content, Ledger, _log, Wallet, Gold);

    private ForgeService Forge => new(_db, _content, Ledger, Wallet, Gold, _log, NullLogger<ForgeService>.Instance, Steps);

    private int Held(Guid realm, string material) =>
        _db.PlayerMaterials.Where(m => m.GameInstanceId == realm && m.UserId == Player && m.MaterialName == material)
            .Sum(m => m.Quantity);

    private static IEnumerable<string> PathSteps => GuidedPathRules.Steps.Select(s => s.Key).Where(k => k != GuidedPathRules.Chest);

    private async Task DoAll(Guid realm)
    {
        foreach (var step in PathSteps) await Steps.RecordAsync(realm, Player, step);
    }

    private async Task DoAllBut(Guid realm, string skipped)
    {
        foreach (var step in PathSteps.Where(s => s != skipped)) await Steps.RecordAsync(realm, Player, step);
    }

    private async Task SeatAsync(Guid realm, bool overrun, params WorldRegionData[] more)
    {
        var seat = TestWorld.OwnedBy(Player, "r1", tier: 1);
        seat.IsCapital = true;
        if (overrun) seat.Horde = HordeRules.NewHorde(1);
        await _db.AddWorldAsync(realm, TestWorld.Blob(new[] { seat }.Concat(more).ToArray()));
    }

    private static WorldRegionData Wild(string id, int q, int r, int tier)
    {
        var region = TestWorld.Region(id, q, r, tier: tier);
        region.Horde = HordeRules.NewWildHorde(tier);
        return region;
    }

    // ---------------------------------------------------------------
    // The chest
    // ---------------------------------------------------------------

    [Fact]
    public async Task TheChestWaitsForTheWholePath()
    {
        await DoAllBut(Emberhold, GuidedPathRules.Trade);

        var (error, item) = await Steps.OpenChestAsync(Emberhold, Player);

        Assert.Equal(FirstStepsError.NotFinished, error);
        Assert.Null(item);
    }

    [Fact]
    public async Task ThePathDoneOpensARareChest_ThatTheLedgerGranted()
    {
        await DoAll(Emberhold);

        var (error, item) = await Steps.OpenChestAsync(Emberhold, Player);

        Assert.Equal(FirstStepsError.None, error);
        Assert.Equal(ItemRarityTypes.Rare, item!.Rarity);
        Assert.True(await _db.ItemGrants.AnyAsync(g => g.GameInstanceId == Emberhold && g.UserId == Player && g.ItemId == item.Id),
            "an item the ledger did not record would vanish at the next save");
        var path = await Steps.PathAsync(Emberhold, Player);
        Assert.True(path.ChestOpened);
        Assert.Null(path.Current);
    }

    [Fact]
    public async Task AnOverrunSeat_KeepsTheChestShut_UntilItIsReclaimed()
    {
        await SeatAsync(Emberhold, overrun: true);
        await DoAllBut(Emberhold, GuidedPathRules.Reclaim);

        Assert.DoesNotContain(GuidedPathRules.Reclaim, (await Steps.PathAsync(Emberhold, Player)).Done);
        Assert.Equal(FirstStepsError.NotFinished, (await Steps.OpenChestAsync(Emberhold, Player)).Error);

        await Steps.RecordAsync(Emberhold, Player, GuidedPathRules.Reclaim);
        Assert.Equal(FirstStepsError.None, (await Steps.OpenChestAsync(Emberhold, Player)).Error);
    }

    [Fact]
    public async Task TheChestOpensOnce()
    {
        await DoAll(Emberhold);
        await Steps.OpenChestAsync(Emberhold, Player);

        var (error, item) = await Steps.OpenChestAsync(Emberhold, Player);

        Assert.Equal(FirstStepsError.AlreadyOpened, error);
        Assert.Null(item);
        Assert.Equal(1, await _db.ItemGrants.CountAsync(g => g.UserId == Player));
    }

    [Fact]
    public async Task EveryWorldHasItsOwnChest()
    {
        await DoAll(Emberhold);
        await Steps.OpenChestAsync(Emberhold, Player);

        var (beforeSteps, _) = await Steps.OpenChestAsync(Frostmere, Player);
        Assert.Equal(FirstStepsError.NotFinished, beforeSteps);

        await DoAll(Frostmere);
        var (error, _) = await Steps.OpenChestAsync(Frostmere, Player);
        Assert.Equal(FirstStepsError.None, error);
    }

    [Fact]
    public async Task ASeasonResetStartsTheStepsOver()
    {
        await DoAll(Emberhold);
        await Steps.OpenChestAsync(Emberhold, Player);

        await FirstStepsService.ResetRealmAsync(_db, Emberhold);
        await _db.SaveChangesAsync();

        Assert.Null(await Steps.ReadAsync(Emberhold, Player));
    }

    // ---------------------------------------------------------------
    // Recording and reporting
    // ---------------------------------------------------------------

    [Fact]
    public async Task RecordingTwiceIsOneStep()
    {
        await Steps.RecordAsync(Emberhold, Player, GuidedPathRules.Hire);
        await Steps.RecordAsync(Emberhold, Player, GuidedPathRules.Hire);
        await Steps.RecordAsync(Emberhold, Player, "not-a-step");

        var progress = await Steps.ReadAsync(Emberhold, Player);
        Assert.Equal(new[] { GuidedPathRules.Hire }, progress!.DoneSteps);
    }

    [Fact]
    public void OnlyTradingMayBeSkipped_AndASkipIsAStepTheClientMayReport()
    {
        Assert.Equal(new[] { GuidedPathRules.Trade }, GuidedPathRules.Skippable);
        foreach (var step in GuidedPathRules.Skippable) Assert.True(GuidedPathRules.MayClientReport(step), step);
        Assert.False(GuidedPathRules.MaySkip(GuidedPathRules.Chest));
    }

    [Fact]
    public void AClientMayOnlyReportTheStepsThatGrantNothing()
    {
        foreach (var step in new[] { FirstStepsRules.Company, GuidedPathRules.Equip, GuidedPathRules.WalkSeat,
                     GuidedPathRules.Hiring, GuidedPathRules.WalkOut, GuidedPathRules.Trade })
            Assert.True(GuidedPathRules.MayClientReport(step), step);
        foreach (var step in new[] { GuidedPathRules.Reclaim, GuidedPathRules.Hire, GuidedPathRules.Talent,
                     GuidedPathRules.Claim, GuidedPathRules.Garrison, GuidedPathRules.Quest,
                     GuidedPathRules.Auto, GuidedPathRules.Chest })
            Assert.False(GuidedPathRules.MayClientReport(step), step);
    }

    [Fact]
    public void EveryPathKey_FitsTheColumn()
    {
        // Done holds the path's keys and First Steps' older ones, comma-separated, in 500 characters.
        var all = GuidedPathRules.Steps.Select(s => s.Key).Concat(FirstStepsRules.Steps).Distinct();
        Assert.True(string.Join(',', all).Length < 500);
    }

    // ---------------------------------------------------------------
    // Grandfathering (row 8): what the realm shows is done, and written down
    // ---------------------------------------------------------------

    [Fact]
    public async Task AFreshOverrunSeat_StartsAtTakeItBack()
    {
        await SeatAsync(Emberhold, overrun: true);

        var path = await Steps.PathAsync(Emberhold, Player);

        Assert.Equal(GuidedPathRules.WalkSeat, path.Current);
        Assert.Empty(path.Done);
        Assert.Null(path.TargetRegionId);
    }

    [Fact]
    public async Task AReclaimedSeat_HasDoneChapterOne_AndNamesItsNeighbour()
    {
        await SeatAsync(Emberhold, overrun: false, Wild("r2", 1, 0, tier: 2), Wild("r3", 0, 1, tier: 1), Wild("r9", 3, 0, tier: 1));

        var path = await Steps.PathAsync(Emberhold, Player);

        Assert.Equal(GuidedPathRules.StepsOf(1), path.Done);
        Assert.Equal(GuidedPathRules.Equip, path.Current);
        Assert.Equal("r3", path.TargetRegionId); // bordering, and the lowest tier of those that border
        var progress = await Steps.ReadAsync(Emberhold, Player);
        Assert.Equal("r3", progress!.TargetRegionId);
        Assert.Contains(GuidedPathRules.Reclaim, progress.DoneSteps);
    }

    [Fact]
    public async Task TheNamedRegion_IsKept_UntilSomeoneElseClaimsIt()
    {
        var near = Wild("r3", 0, 1, tier: 1);
        await SeatAsync(Emberhold, overrun: false, near, Wild("r2", 1, 0, tier: 1));
        Assert.Equal("r2", (await Steps.PathAsync(Emberhold, Player)).TargetRegionId); // r2 before r3 by id

        // Another player claims r2: the path names the next one.
        var world = await _db.WorldViewGameData.FirstAsync(w => w.GameInstanceId == Emberhold);
        var regions = WorldRegionBlob.ReadAllRegions(System.Text.Json.Nodes.JsonNode.Parse(world.GameData)).ToList();
        var r2 = regions.First(r => r.RegionId == "r2");
        r2.Ownership = LocationOwnership.Player;
        r2.OwnerUserId = "rival";
        world.GameData = TestWorld.Blob(regions.ToArray()).ToJsonString();
        await _db.SaveChangesAsync();

        Assert.Equal("r3", (await Steps.PathAsync(Emberhold, Player)).TargetRegionId);
    }

    [Fact]
    public async Task ASecondRegionHeld_HasDoneChapterThreesMarchToTheClaim()
    {
        await SeatAsync(Emberhold, overrun: false, TestWorld.OwnedBy(Player, "r2", tier: 1));

        var path = await Steps.PathAsync(Emberhold, Player);

        foreach (var step in new[] { GuidedPathRules.MarchOut, GuidedPathRules.WalkOut, GuidedPathRules.TargetBands,
                     GuidedPathRules.Cleanse, GuidedPathRules.Claim })
            Assert.Contains(step, path.Done);
        Assert.DoesNotContain(GuidedPathRules.Garrison, path.Done);
    }

    [Fact]
    public async Task WhatTheRealmShows_StaysDone_WhenItMovesOn()
    {
        await SeatAsync(Emberhold, overrun: false);
        _db.PlayerQuests.Add(new PlayerQuest { GameInstanceId = Emberhold, UserId = Player, OfferId = "o1" });
        await _db.SaveChangesAsync();
        Assert.Contains(GuidedPathRules.Quest, (await Steps.PathAsync(Emberhold, Player)).Done);

        // The quest is abandoned: the step was written down, so it stays done.
        _db.PlayerQuests.RemoveRange(_db.PlayerQuests);
        await _db.SaveChangesAsync();
        Assert.Contains(GuidedPathRules.Quest, (await Steps.PathAsync(Emberhold, Player)).Done);
    }

    [Fact]
    public async Task AHireBeyondTheFourStarters_IsTheTavernStep()
    {
        await SeatAsync(Emberhold, overrun: false);
        for (int i = 0; i < CompanyRules.MaxSize; i++)
            _db.HiredCharacters.Add(new HiredCharacter { GameInstanceId = Emberhold, UserId = Player, CharacterId = "s" + i });
        await _db.SaveChangesAsync();
        Assert.DoesNotContain(GuidedPathRules.Hire, (await Steps.PathAsync(Emberhold, Player)).Done);

        _db.HiredCharacters.Add(new HiredCharacter { GameInstanceId = Emberhold, UserId = Player, CharacterId = "recruit" });
        await _db.SaveChangesAsync();
        Assert.Contains(GuidedPathRules.Hire, (await Steps.PathAsync(Emberhold, Player)).Done);
    }

    [Fact]
    public async Task ALaterStepDoneEarly_WaitsItsTurn()
    {
        await SeatAsync(Emberhold, overrun: false);
        await Steps.RecordAsync(Emberhold, Player, GuidedPathRules.Garrison);

        var path = await Steps.PathAsync(Emberhold, Player);

        Assert.Contains(GuidedPathRules.Garrison, path.Done);
        Assert.Equal(GuidedPathRules.Equip, path.Current);
    }

    // ---------------------------------------------------------------
    // Phase 2: chapter rewards, once; the veteran flag
    // ---------------------------------------------------------------

    private async Task DoChapters(Guid realm, int upTo)
    {
        foreach (var (key, chapter) in GuidedPathRules.Steps)
            if (chapter <= upTo) await Steps.RecordAsync(realm, Player, key);
    }

    [Fact]
    public async Task ChapterTwo_PaysItsGrainOnce()
    {
        await SeatAsync(Emberhold, overrun: false);
        await DoChapters(Emberhold, 1);
        await Steps.PathAsync(Emberhold, Player);
        Assert.Equal(0, Held(Emberhold, ResourceNodeRules.Grain));

        await DoChapters(Emberhold, 2);
        await Steps.PathAsync(Emberhold, Player);
        await Steps.PathAsync(Emberhold, Player);

        Assert.Equal(GuidedPathRules.ChapterTwoGrain, Held(Emberhold, ResourceNodeRules.Grain));
        Assert.Contains(GuidedPathRules.RewardKey(2), (await Steps.ReadAsync(Emberhold, Player))!.DoneSteps);
        Assert.DoesNotContain(GuidedPathRules.RewardKey(2), (await Steps.PathAsync(Emberhold, Player)).Done);
    }

    [Fact]
    public async Task ChapterThree_PaysOneLureCrystal()
    {
        await SeatAsync(Emberhold, overrun: false);
        await DoChapters(Emberhold, 3);
        await Steps.PathAsync(Emberhold, Player);
        await Steps.PathAsync(Emberhold, Player);

        string crystal = TavernRules.CrystalName(GuidedPathRules.LureAffinity(Player, Emberhold.ToString()), GuidedPathRules.ChapterThreeLure);
        Assert.StartsWith("Minor ", crystal);
        Assert.Equal(1, Held(Emberhold, crystal));
        Assert.Equal(GuidedPathRules.ChapterTwoGrain, Held(Emberhold, ResourceNodeRules.Grain)); // chapter II's too, once
    }

    // ---------------------------------------------------------------
    // Two reads at once: one store, two contexts, the second holding the row as it was
    // ---------------------------------------------------------------

    private FirstStepsService StepsOn(ApplicationDbContext db) => new(db, _content,
        new ItemLedgerService(db, _log, NullLogger<ItemLedgerService>.Instance), _log,
        new MaterialWalletService(db, _log, NullLogger<MaterialWalletService>.Instance),
        new GoldService(db, _log, NullLogger<GoldService>.Instance));

    /// <summary>A realm whose player has recorded <paramref name="steps"/> and holds a reclaimed seat.</summary>
    private async Task<string> StoreAsync(IEnumerable<string> steps)
    {
        string store = $"path-race-{Guid.NewGuid()}";
        await using var db = TestDb.Create(store);
        db.GameInstances.Add(new GameInstance { Id = Emberhold, Name = "Emberhold", OwnerId = Player });
        var seat = TestWorld.OwnedBy(Player, "r1", tier: 1);
        seat.IsCapital = true;
        await db.AddWorldAsync(Emberhold, TestWorld.Blob(seat));
        db.FirstStepsProgress.Add(new FirstStepsProgress { GameInstanceId = Emberhold, UserId = Player, Done = string.Join(',', steps) });
        await db.SaveChangesAsync();
        return store;
    }

    [Fact]
    public async Task TwoReadsAtOnce_PayAChapterOnce()
    {
        // Chapter II but for its hire, which a read finds in the realm and writes down.
        string store = await StoreAsync(GuidedPathRules.StepsOf(1).Concat(GuidedPathRules.StepsOf(2)).Where(s => s != GuidedPathRules.Hire));
        await using var first = TestDb.Create(store);
        await using var second = TestDb.Create(store);
        await second.FirstStepsProgress.SingleAsync();
        for (int i = 0; i <= CompanyRules.MaxSize; i++)
            first.HiredCharacters.Add(new HiredCharacter { GameInstanceId = Emberhold, UserId = Player, CharacterId = "h" + i });
        await first.SaveChangesAsync();

        await StepsOn(first).PathAsync(Emberhold, Player);
        var late = await StepsOn(second).PathAsync(Emberhold, Player);

        Assert.Contains(GuidedPathRules.Hire, late.Done);
        await using var check = TestDb.Create(store);
        Assert.Equal(GuidedPathRules.ChapterTwoGrain, (await check.PlayerMaterials.SingleAsync(m => m.MaterialName == ResourceNodeRules.Grain)).Quantity);
    }

    [Fact]
    public async Task AReadThatLostItsSave_LeavesTheRewardToTheNextRead()
    {
        string store = await StoreAsync(GuidedPathRules.StepsOf(1).Concat(GuidedPathRules.StepsOf(2)).Where(s => s != GuidedPathRules.Hire));
        await using var first = TestDb.Create(store);
        await using var second = TestDb.Create(store);
        await second.FirstStepsProgress.SingleAsync();
        for (int i = 0; i <= CompanyRules.MaxSize; i++)
            first.HiredCharacters.Add(new HiredCharacter { GameInstanceId = Emberhold, UserId = Player, CharacterId = "h" + i });
        await first.SaveChangesAsync();
        // The other write is not a read of the path, so it pays nothing itself.
        await StepsOn(first).RecordAsync(Emberhold, Player, GuidedPathRules.WalkOut);

        await StepsOn(second).PathAsync(Emberhold, Player);
        await using (var between = TestDb.Create(store)) Assert.Empty(await between.PlayerMaterials.ToListAsync());

        await StepsOn(second).PathAsync(Emberhold, Player);
        await using var check = TestDb.Create(store);
        Assert.Equal(GuidedPathRules.ChapterTwoGrain, (await check.PlayerMaterials.SingleAsync(m => m.MaterialName == ResourceNodeRules.Grain)).Quantity);
    }

    [Fact]
    public async Task TwoTakesAtOnce_GiveTheGiftOnce()
    {
        // Up to the Forge step but for auto mode, which a read finds in the realm and writes down.
        string store = await StoreAsync(PathSteps.TakeWhile(s => s != GuidedPathRules.Auto));
        await using var first = TestDb.Create(store);
        await using var second = TestDb.Create(store);
        await second.FirstStepsProgress.SingleAsync();
        first.PlayerParties.Add(new PlayerParty { GameInstanceId = Emberhold, UserId = Player, Name = "Vanguard", AutoMode = true });
        await first.SaveChangesAsync();

        Assert.Equal(FirstStepsError.None, (await StepsOn(first).TakeGiftAsync(Emberhold, Player)).Error);
        var late = await StepsOn(second).TakeGiftAsync(Emberhold, Player);

        Assert.Equal(FirstStepsError.AlreadyOpened, late.Error);
        Assert.Empty(late.Items);
        await using var check = TestDb.Create(store);
        Assert.Equal(2, await check.ItemGrants.CountAsync());
    }

    [Fact]
    public async Task ARaider_IsAVeteran()
    {
        await SeatAsync(Emberhold, overrun: false);
        Assert.False((await Steps.PathAsync(Emberhold, Player)).Veteran);

        _db.RegionRaids.Add(new RegionRaid { GameInstanceId = Emberhold, UserId = Player, RegionId = "r9" });
        await _db.SaveChangesAsync();
        Assert.True((await Steps.PathAsync(Emberhold, Player)).Veteran);
    }

    // -----------------------------------------------------------------
    // The Forge step and Old Hobb's gift (ClickUp 21 and 22)
    // -----------------------------------------------------------------

    private async Task UpToTheForge(Guid realm)
    {
        foreach (var step in PathSteps.TakeWhile(s => s != GuidedPathRules.AscendGift)) await Steps.RecordAsync(realm, Player, step);
    }

    [Fact]
    public async Task TheForgeStep_ComesAfterSendingACompany_AndBeforeTheChest()
    {
        var keys = GuidedPathRules.Steps.Select(s => s.Key).ToList();
        Assert.Equal(keys.IndexOf(GuidedPathRules.Auto) + 1, keys.IndexOf(GuidedPathRules.AscendGift));
        Assert.Equal(keys.IndexOf(GuidedPathRules.Chest) - 1, keys.IndexOf(GuidedPathRules.AscendGift));
        Assert.Equal(4, GuidedPathRules.ChapterOf(GuidedPathRules.AscendGift));
        Assert.False(GuidedPathRules.MayClientReport(GuidedPathRules.AscendGift), "the server records an ascent itself");

        await UpToTheForge(Emberhold);
        Assert.Equal(GuidedPathRules.AscendGift, (await Steps.PathAsync(Emberhold, Player)).Current);
        Assert.Equal(FirstStepsError.NotFinished, (await Steps.OpenChestAsync(Emberhold, Player)).Error);
    }

    [Fact]
    public async Task TheGift_WaitsForTheForgeStep()
    {
        await DoAllBut(Emberhold, GuidedPathRules.Auto);

        var (error, items, _) = await Steps.TakeGiftAsync(Emberhold, Player);

        Assert.Equal(FirstStepsError.NotFinished, error);
        Assert.Empty(items);
        Assert.False(await _db.ItemGrants.AnyAsync(g => g.GameInstanceId == Emberhold));
    }

    [Fact]
    public async Task TheGift_IsAMatchingCommonPair_AndJustWhatOneAscentCosts_GivenOnce()
    {
        await UpToTheForge(Emberhold);

        var (error, items, cost) = await Steps.TakeGiftAsync(Emberhold, Player);

        Assert.Equal(FirstStepsError.None, error);
        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.Equal(ItemRarityTypes.Common, i.Rarity));
        Assert.All(items, i => Assert.Equal(ItemPowerTier.Tier1, i.PowerTier));
        Assert.Equal(items[0].ItemName, items[1].ItemName);
        Assert.True(ForgeRules.CanFeed(items[0], items[1]), "one feeds the other");
        foreach (var item in items)
            Assert.True(await _db.ItemGrants.AnyAsync(g => g.GameInstanceId == Emberhold && g.UserId == Player && g.ItemId == item.Id),
                "an item the ledger did not record would vanish at the next save");

        var ascent = ForgeRules.AscendCost(items[0]);
        Assert.Equal(ascent.Gold, cost!.Gold);
        Assert.Equal(ascent.Gold, await Gold.BalanceAsync(Emberhold, Player));
        foreach (var m in ascent.Materials) Assert.Equal(m.Quantity, Held(Emberhold, m.MaterialName));
        Assert.True((await Steps.PathAsync(Emberhold, Player)).GiftTaken);

        var again = await Steps.TakeGiftAsync(Emberhold, Player);
        Assert.Equal(FirstStepsError.AlreadyOpened, again.Error);
        Assert.Equal(2, await _db.ItemGrants.CountAsync(g => g.GameInstanceId == Emberhold));
        Assert.Equal(ascent.Gold, await Gold.BalanceAsync(Emberhold, Player));
    }

    [Fact]
    public async Task AscendingTheGift_DoesTheStep_AndReadiesTheChest()
    {
        await UpToTheForge(Emberhold);
        var (_, items, _) = await Steps.TakeGiftAsync(Emberhold, Player);
        var save = new System.Text.Json.Nodes.JsonObject
        {
            ["Characters"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["Id"] = "hero-1", ["Level"] = 1 }),
            ["InventoryItems"] = new System.Text.Json.Nodes.JsonArray(items.Select(i => System.Text.Json.JsonSerializer.SerializeToNode(i)).ToArray()),
        };
        await _db.AddPlayerSaveAsync(Emberhold, Player, save.ToJsonString());

        var outcome = await Forge.AscendAsync(Emberhold, Player, items[0].Id, items[1].Id);

        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.Equal(0, await Gold.BalanceAsync(Emberhold, Player));
        var path = await Steps.PathAsync(Emberhold, Player);
        Assert.Contains(GuidedPathRules.AscendGift, path.Done);
        Assert.Equal(GuidedPathRules.Chest, path.Current);
        Assert.Equal(FirstStepsError.None, (await Steps.OpenChestAsync(Emberhold, Player)).Error);
    }

    [Fact]
    public async Task APathFinishedBeforeTheForgeStep_IsNotSentBackToIt()
    {
        foreach (var step in PathSteps.Where(s => s != GuidedPathRules.AscendGift)) await Steps.RecordAsync(Emberhold, Player, step);
        var progress = await _db.FirstStepsProgress.FirstAsync(p => p.GameInstanceId == Emberhold && p.UserId == Player);
        progress.ChestOpenedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        var path = await Steps.PathAsync(Emberhold, Player);

        Assert.Null(path.Current);
        Assert.Equal(FirstStepsError.NotFinished, (await Steps.TakeGiftAsync(Emberhold, Player)).Error);
    }

    [Fact]
    public void TheGiftsKind_IsAWeapon_TheSameForEveryReader()
    {
        var templates = new List<ItemTemplate>
        {
            new() { ItemName = "Iron Cap", ItemType = ItemTypes.Helmet },
            new() { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon },
            new() { ItemName = "Ash Bow", ItemType = ItemTypes.Weapon },
        };
        var a = GuidedPathRules.GiftTemplate(templates, Player, Emberhold.ToString());
        Assert.Equal(ItemTypes.Weapon, a!.ItemType);
        Assert.Same(a, GuidedPathRules.GiftTemplate(templates, Player, Emberhold.ToString()));
        Assert.Equal("Iron Cap", GuidedPathRules.GiftTemplate(templates.Take(1).ToList(), Player, "x")!.ItemName);
        Assert.Null(GuidedPathRules.GiftTemplate(new List<ItemTemplate>(), Player, "x"));
    }
}
