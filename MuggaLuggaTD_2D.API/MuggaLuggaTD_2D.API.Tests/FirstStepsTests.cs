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

    private FirstStepsService Steps =>
        new(_db, _content, new ItemLedgerService(_db, _log, NullLogger<ItemLedgerService>.Instance), _log,
            new MaterialWalletService(_db, _log, NullLogger<MaterialWalletService>.Instance));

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
    public void AClientMayOnlyReportTheStepsThatGrantNothing()
    {
        foreach (var step in new[] { FirstStepsRules.Company, GuidedPathRules.Equip, GuidedPathRules.WalkSeat,
                     GuidedPathRules.Hiring, GuidedPathRules.WalkOut })
            Assert.True(GuidedPathRules.MayClientReport(step), step);
        foreach (var step in new[] { GuidedPathRules.Reclaim, GuidedPathRules.Hire, GuidedPathRules.Talent,
                     GuidedPathRules.Claim, GuidedPathRules.Garrison, GuidedPathRules.Quest, GuidedPathRules.Trade,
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

    [Fact]
    public async Task ARaider_IsAVeteran()
    {
        await SeatAsync(Emberhold, overrun: false);
        Assert.False((await Steps.PathAsync(Emberhold, Player)).Veteran);

        _db.RegionRaids.Add(new RegionRaid { GameInstanceId = Emberhold, UserId = Player, RegionId = "r9" });
        await _db.SaveChangesAsync();
        Assert.True((await Steps.PathAsync(Emberhold, Player)).Veteran);
    }
}
