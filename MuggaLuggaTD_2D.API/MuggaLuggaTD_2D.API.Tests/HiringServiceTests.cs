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
/// The Hiring Hall (design 12e). What is pinned: the board fills on a first visit and then one local
/// at a time; a hire needs a bed (land) and the gold; a worker goes only to a site of their trade, in
/// land their employer holds, with room; gathering pays whole goods into the wallet and keeps the
/// fraction; a Foreman lifts the rest of the crew; losing the land sends workers home; and a season
/// reset takes the workers, the board and the goods.
/// </summary>
public class HiringServiceTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeSessionLog _log = new();
    private Guid _realm;
    private DateTime _now = new(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
    private const string Player = TestIds.Player;

    public void Dispose() => _db.Dispose();

    private GoldService Gold => new(_db, _log, NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet => new(_db, _log, NullLogger<MaterialWalletService>.Instance);

    private HiringService Hiring => new(_db, Wallet, Gold, _log) { Dice = _dice, Clock = () => _now };
    private readonly Random _dice = new(7);

    /// <summary>
    /// A world of <paramref name="regions"/> held by the player, the first of which has a resource
    /// site. Region ids are searched rather than assumed: whether a region has a node is the
    /// generator's call.
    /// </summary>
    private async Task<(WorldRegionData Region, SiteSpec Site, ResourceTrade Trade)> WorldAsync(int regions = 1, string owner = Player,
        Func<ResourceTrade, bool>? wanted = null)
    {
        _realm = (await _db.AddInstanceAsync()).Id;
        for (int i = 0; i < 200; i++)
        {
            var region = TestWorld.OwnedBy(owner, $"r{i}", tier: 2);
            var site = RegionGenerator.Generate(region).Sites.FirstOrDefault(s => s.Type == LocationType.ResourceNode);
            if (site == null) continue;
            if (wanted != null && !wanted(ResourceNodeRules.TradeOf(site.SiteId, region.Biome))) continue;

            var all = new List<WorldRegionData> { region };
            for (int n = 1; n < regions; n++)
                all.Add(TestWorld.Region($"x{n}", q: n, r: 0, ownership: LocationOwnership.Player, ownerUserId: owner));
            await _db.AddWorldAsync(_realm, TestWorld.Blob(all.ToArray()));
            return (region, site, ResourceNodeRules.TradeOf(site.SiteId, region.Biome));
        }
        throw new InvalidOperationException("no region with a resource site");
    }

    /// <summary>What a worker at <paramref name="siteId"/> gathers over a stretch, raiders included (nobody patrols).</summary>
    private double Expected(HiredWorker worker, double rate, string siteId, DateTime from, DateTime to) =>
        HiringRules.Gathered(rate, from, to, false, worker.Id.ToString(),
            h => HarassmentRules.IsHarried(_realm.ToString(), SiteSpec.RegionIdOf(siteId), h));

    private async Task<HiredWorker> WorkerAsync(ResourceTrade trade, params WorkerTrait[] traits)
    {
        var worker = new HiredWorker
        {
            GameInstanceId = _realm, UserId = Player, Name = "Tam", Trade = trade, Tier = WorkerTier.Local,
            Traits = HiringTraits.Write(traits), HomeBiome = BiomeType.Volcanic, HiredAt = _now, LastSettledAt = _now
        };
        _db.HiredWorkers.Add(worker);
        await _db.SaveChangesAsync();
        return worker;
    }

    private async Task<int> GoodsAsync(ResourceTrade trade)
        => (await Wallet.ReadAsync(_realm, Player)).Where(m => m.MaterialName == ResourceNodeRules.GoodOf(trade)).Sum(m => m.Quantity);

    // -----------------------------------------------------------------
    // The board
    // -----------------------------------------------------------------

    [Fact]
    public async Task AFirstVisitFillsTheBoard()
    {
        await WorldAsync();

        var board = await Hiring.ReadBoardAsync(_realm, Player);

        Assert.Equal(HiringRules.BoardSize, board.Count);
        Assert.Equal(Enumerable.Range(0, HiringRules.BoardSize), board.Select(c => c.Slot));
    }

    [Fact]
    public async Task AnEmptySeatFillsOneLocalPerInterval()
    {
        await WorldAsync(regions: 3);
        await Gold.GrantAsync(_realm, Player, 10_000, "test");
        await Hiring.ReadBoardAsync(_realm, Player);
        await Hiring.HireAsync(_realm, Player, 0);
        await Hiring.HireAsync(_realm, Player, 1);

        _now += HiringRules.ArrivalInterval - TimeSpan.FromMinutes(1);
        Assert.Equal(4, (await Hiring.ReadBoardAsync(_realm, Player)).Count);

        _now += TimeSpan.FromMinutes(1);
        Assert.Equal(5, (await Hiring.ReadBoardAsync(_realm, Player)).Count);
    }

    [Fact]
    public async Task AFullBoardBanksNoArrivals()
    {
        await WorldAsync(regions: 3);
        await Gold.GrantAsync(_realm, Player, 10_000, "test");
        await Hiring.ReadBoardAsync(_realm, Player);

        _now += TimeSpan.FromHours(20);
        await Hiring.ReadBoardAsync(_realm, Player);
        await Hiring.HireAsync(_realm, Player, 0);
        await Hiring.HireAsync(_realm, Player, 1);

        Assert.Equal(4, (await Hiring.ReadBoardAsync(_realm, Player)).Count);
    }

    [Fact]
    public async Task ARefreshDoublesUntilADungeonIsCleared()
    {
        await WorldAsync();
        await Gold.GrantAsync(_realm, Player, 10_000, "test");
        var before = (await Hiring.ReadBoardAsync(_realm, Player)).Select(c => c.Name).ToList();

        Assert.True((await Hiring.RefreshAsync(_realm, Player)).Succeeded);
        Assert.Equal(HiringRules.RefreshBaseCost * 2, await Hiring.RefreshCostAsync(_realm, Player));
        Assert.Equal(10_000 - HiringRules.RefreshBaseCost, await Gold.BalanceAsync(_realm, Player));
        Assert.NotEqual(before, (await Hiring.ReadBoardAsync(_realm, Player)).Select(c => c.Name).ToList());

        await Hiring.ResetRefreshAsync(_realm, Player);
        Assert.Equal(HiringRules.RefreshBaseCost, await Hiring.RefreshCostAsync(_realm, Player));
    }

    [Fact]
    public async Task ARefreshThePlayerCannotAffordChangesNothing()
    {
        await WorldAsync();
        var before = (await Hiring.ReadBoardAsync(_realm, Player)).Select(c => c.Name).ToList();

        var outcome = await Hiring.RefreshAsync(_realm, Player);

        Assert.Equal(HiringError.CannotAfford, outcome.Error);
        Assert.Equal(before, (await Hiring.ReadBoardAsync(_realm, Player)).Select(c => c.Name).ToList());
    }

    // -----------------------------------------------------------------
    // Goods flow: idle workers walk, a work's card hires straight to it
    // -----------------------------------------------------------------

    [Fact]
    public async Task IdleWorkers_WalkToFreePlacesOfTheirOwnTrade_BestFirst_AndAreNotPaidForTheWait()
    {
        var (region, site, trade) = await WorldAsync(regions: 3);
        int places = ResourceNodeRules.SlotsFor(region.Tier);
        var other = ResourceNodeRules.Trades.First(t => t != trade);
        var idle = new List<HiredWorker>();
        for (int i = 0; i < places + 1; i++) idle.Add(await WorkerAsync(trade));
        idle[^1].Tier = WorkerTier.Master;          // the best goes first
        var wrong = await WorkerAsync(other);
        await _db.SaveChangesAsync();

        _now += TimeSpan.FromHours(10);             // they sat at the Hall all that time
        int walked = await Hiring.SendIdleAsync(_realm, Player);

        // Other land of the world may have sites too: count what walked, and look at this site.
        Assert.Equal(await _db.HiredWorkers.CountAsync(w => w.SiteId != null), walked);
        var at = await _db.HiredWorkers.Where(w => w.SiteId == site.SiteId).ToListAsync();
        Assert.Equal(places, at.Count);
        Assert.Contains(at, w => w.Tier == WorkerTier.Master);
        Assert.All(at, w => Assert.Equal(trade, w.Trade));
        Assert.All(await _db.HiredWorkers.Where(w => w.SiteId != null).ToListAsync(), w => Assert.Equal(_now, w.LastSettledAt));
        Assert.NotEqual(site.SiteId, (await _db.HiredWorkers.FindAsync(wrong.Id))!.SiteId);
        Assert.Equal(0, await Hiring.SendIdleAsync(_realm, Player));
        Assert.Empty(await Wallet.ReadAsync(_realm, Player));
    }

    [Fact]
    public async Task AHireForASite_GoesStraightThere_AndIsRefusedBeforeAnyGoldWhenItCannotWorkIt()
    {
        var (_, site, trade) = await WorldAsync(regions: 3);
        await Gold.GrantAsync(_realm, Player, 50_000, "test");
        var board = await Hiring.ReadBoardAsync(_realm, Player);
        board[0].Trade = trade; board[0].SecondTrade = null;
        board[1].Trade = ResourceNodeRules.Trades.First(t => t != trade); board[1].SecondTrade = null;
        await _db.SaveChangesAsync();

        long before = await Gold.BalanceAsync(_realm, Player);
        var (refused, _) = await Hiring.HireAsync(_realm, Player, 1, site.SiteId);
        Assert.Equal(HiringError.WrongTrade, refused.Error);
        Assert.Equal(before, await Gold.BalanceAsync(_realm, Player));

        var (outcome, worker) = await Hiring.HireAsync(_realm, Player, 0, site.SiteId);
        Assert.True(outcome.Succeeded);
        Assert.Equal(site.SiteId, worker!.SiteId);
        Assert.True(worker.RatePerHour > 0);
    }

    [Fact]
    public void TheBoardLeans_TowardWantedTrades_AndDrawsAsEverWithNone()
    {
        var wanted = new[] { ResourceTrade.Forester };
        int foresters = 0, n = 3000;
        var dice = new Random(11);
        for (int i = 0; i < n; i++) if (HiringRules.Roll(dice, BiomeType.Volcanic, wanted).Trade == ResourceTrade.Forester) foresters++;
        Assert.True(foresters > n * 2 / 3, $"{foresters} of {n}");

        var a = HiringRules.Roll(new Random(5), BiomeType.Grassland);
        var b = HiringRules.Roll(new Random(5), BiomeType.Grassland, Array.Empty<ResourceTrade>());
        Assert.Equal((a.Trade, a.Tier, a.Look, a.Name), (b.Trade, b.Tier, b.Look, b.Name));
    }

    // -----------------------------------------------------------------
    // Hiring
    // -----------------------------------------------------------------

    [Fact]
    public async Task AHireCostsGold_AndFreesTheSeat()
    {
        await WorldAsync();
        await Gold.GrantAsync(_realm, Player, 5_000, "test");
        var seat = (await Hiring.ReadBoardAsync(_realm, Player)).First();

        var (outcome, worker) = await Hiring.HireAsync(_realm, Player, seat.Slot);

        Assert.True(outcome.Succeeded);
        Assert.Equal(seat.Name, worker!.Name);
        Assert.Equal(5_000 - HiringRules.CostOf(seat.Tier), await Gold.BalanceAsync(_realm, Player));
        Assert.DoesNotContain(await Hiring.ReadBoardAsync(_realm, Player), c => c.Slot == seat.Slot);
    }

    [Fact]
    public async Task BedsAreTiedToLand()
    {
        await WorldAsync(regions: 1);
        await Gold.GrantAsync(_realm, Player, 50_000, "test");
        await Hiring.ReadBoardAsync(_realm, Player);

        // More beds than a board has seats: all but one are filled already.
        for (int i = 1; i < HiringRules.BedsFor(1); i++) await WorkerAsync(ResourceTrade.Farmer);
        Assert.True((await Hiring.HireAsync(_realm, Player, 0)).Outcome.Succeeded);

        var (refused, _) = await Hiring.HireAsync(_realm, Player, 1);
        Assert.Equal(HiringError.NoBeds, refused.Error);
    }

    [Fact]
    public async Task AHireThePlayerCannotAffordLeavesTheSeatTaken()
    {
        await WorldAsync();
        var seat = (await Hiring.ReadBoardAsync(_realm, Player)).First();

        var (outcome, _) = await Hiring.HireAsync(_realm, Player, seat.Slot);

        Assert.Equal(HiringError.CannotAfford, outcome.Error);
        Assert.Contains(await Hiring.ReadBoardAsync(_realm, Player), c => c.Slot == seat.Slot);
        Assert.Empty(await Hiring.WorkersAsync(_realm, Player));
    }

    // -----------------------------------------------------------------
    // Assigning
    // -----------------------------------------------------------------

    [Fact]
    public async Task AWorkerGoesOnlyToASiteOfTheirTrade()
    {
        var (_, site, trade) = await WorldAsync();
        var other = ResourceNodeRules.Trades.First(t => t != trade);
        var worker = await WorkerAsync(other);

        var outcome = await Hiring.AssignAsync(_realm, Player, worker.Id, site.SiteId);

        Assert.Equal(HiringError.WrongTrade, outcome.Error);
    }

    [Fact]
    public async Task AVersatileWorkerWorksTheirSecondTrade()
    {
        var (_, site, trade) = await WorldAsync();
        var worker = await WorkerAsync(ResourceNodeRules.Trades.First(t => t != trade), WorkerTrait.Versatile);
        worker.SecondTrade = trade;
        await _db.SaveChangesAsync();

        Assert.True((await Hiring.AssignAsync(_realm, Player, worker.Id, site.SiteId)).Succeeded);
        Assert.True(worker.RatePerHour > 0);
    }

    [Fact]
    public async Task ASiteHasRoomForItsSlotsOnly()
    {
        var (region, site, trade) = await WorldAsync();
        for (int i = 0; i < ResourceNodeRules.SlotsFor(region.Tier); i++)
            Assert.True((await Hiring.AssignAsync(_realm, Player, (await WorkerAsync(trade)).Id, site.SiteId)).Succeeded);

        var outcome = await Hiring.AssignAsync(_realm, Player, (await WorkerAsync(trade)).Id, site.SiteId);

        Assert.Equal(HiringError.SiteFull, outcome.Error);
    }

    [Fact]
    public async Task NobodyIsSentToARivalsLand()
    {
        var (_, site, trade) = await WorldAsync(owner: TestIds.Rival);
        var worker = await WorkerAsync(trade);

        var outcome = await Hiring.AssignAsync(_realm, Player, worker.Id, site.SiteId);

        Assert.Equal(HiringError.NotYourLand, outcome.Error);
    }

    // -----------------------------------------------------------------
    // Gathering
    // -----------------------------------------------------------------

    [Fact]
    public async Task GatheringPaysWholeGoods_AndKeepsTheFraction()
    {
        var (region, site, trade) = await WorldAsync();
        ToAFairFreeDay(region.RegionId);
        var worker = await WorkerAsync(trade);
        await Hiring.AssignAsync(_realm, Player, worker.Id, site.SiteId);
        double rate = worker.RatePerHour;

        var from = _now;
        _now += TimeSpan.FromHours(2.5);
        await Hiring.SettlePlayerAsync(_realm, Player);

        double expected = Expected(worker, rate, site.SiteId, from, _now);
        Assert.Equal((int)Math.Floor(expected), await GoodsAsync(trade));
        Assert.Equal(expected - Math.Floor(expected), worker.Carry, 6);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Diggers_TurnUpGlimmer_OneInEveryForty(bool digger)
    {
        var (region, site, trade) = await WorldAsync(wanted: t => GlimmerRules.MinedBy(t) == digger);
        ToAFairFreeDay(region.RegionId);
        var worker = await WorkerAsync(trade);
        await Hiring.AssignAsync(_realm, Player, worker.Id, site.SiteId);

        _now += TimeSpan.FromHours(12);
        await Hiring.SettlePlayerAsync(_realm, Player);

        int goods = await GoodsAsync(trade);
        int glimmer = (await Wallet.ReadAsync(_realm, Player)).Where(m => m.MaterialName == GlimmerRules.Name).Sum(m => m.Quantity);
        Assert.True(goods >= GlimmerRules.MinedEvery, $"only {goods} goods in 12 hours");
        Assert.Equal(digger ? goods / GlimmerRules.MinedEvery : 0, glimmer);
    }

    [Fact]
    public async Task AWorkerAtTheHallGathersNothing()
    {
        var (_, _, trade) = await WorldAsync();
        await WorkerAsync(trade);

        _now += TimeSpan.FromHours(10);
        await Hiring.SettlePlayerAsync(_realm, Player);

        Assert.Equal(0, await GoodsAsync(trade));
    }

    [Fact]
    public async Task AForemanLiftsTheRestOfTheCrew()
    {
        var (_, site, trade) = await WorldAsync();
        var worker = await WorkerAsync(trade);
        await Hiring.AssignAsync(_realm, Player, worker.Id, site.SiteId);
        double alone = worker.RatePerHour;

        var foreman = await WorkerAsync(trade, WorkerTrait.Foreman);
        await Hiring.AssignAsync(_realm, Player, foreman.Id, site.SiteId);
        Assert.Equal(alone * (1 + HiringRules.ForemanBonus), worker.RatePerHour, 6);

        await Hiring.AssignAsync(_realm, Player, foreman.Id, null);
        Assert.Equal(alone, worker.RatePerHour, 6);
    }

    [Fact]
    public async Task LosingTheLandSendsWorkersHome_AfterPayingThem()
    {
        var (region, site, trade) = await WorldAsync();
        ToAFairFreeDay(region.RegionId);
        var worker = await WorkerAsync(trade);
        await Hiring.AssignAsync(_realm, Player, worker.Id, site.SiteId);
        double rate = worker.RatePerHour;
        var from = _now;

        _now += TimeSpan.FromHours(4);
        region.Ownership = LocationOwnership.Player;
        region.OwnerUserId = TestIds.Rival;
        await Hiring.SettleAllAsync(_realm, new[] { region }, _now);

        Assert.Null(worker.SiteId);
        Assert.Equal(0, worker.RatePerHour);
        Assert.Equal((int)Math.Floor(Expected(worker, rate, site.SiteId, from, _now)), await GoodsAsync(trade));
    }

    // -----------------------------------------------------------------
    // Raiders at the diggings (auto-fight.md §7, phase 5)
    // -----------------------------------------------------------------

    /// <summary>
    /// Moves the clock to the start of a day that holds at least one harried hour for the region, and
    /// no Harvest Fair there (the region is the only one held), so only the raiders change its goods.
    /// </summary>
    /// <summary>
    /// Moves the clock to the start of a day with no Harvest Fair in the region. A fair is rolled from the
    /// realm's id, which is random per test, so a test that prices plain work must step around one.
    /// </summary>
    private void ToAFairFreeDay(string regionId)
    {
        for (int day = 0; day < 200; day++)
        {
            var start = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(day);
            if (FairHours(regionId, HarassmentRules.HourOf(start)) == 0) { _now = start; return; }
        }
        throw new InvalidOperationException("two hundred days of fairs");
    }

    private int ToATroubledDay(string regionId)
    {
        for (int day = 0; day < 200; day++)
        {
            var start = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(day);
            long first = HarassmentRules.HourOf(start);
            int harried = Enumerable.Range(0, 24).Count(h => HarassmentRules.IsHarried(_realm.ToString(), regionId, first + h));
            if (harried > 0 && FairHours(regionId, first) == 0) { _now = start; return harried; }
        }
        throw new InvalidOperationException("two hundred quiet days");
    }

    /// <summary>How many of the 24 hours from <paramref name="first"/> hold a Harvest Fair in the region (the only one held).</summary>
    private int FairHours(string regionId, long first) =>
        Enumerable.Range(0, 24).Count(h =>
            RegionConditionRules.Of(_realm.ToString(), first + h, regionId, new[] { regionId }) == RegionCondition.HarvestFair);

    [Fact]
    public async Task AHarvestFairLiftsTheDiggingsForItsHour()
    {
        var (region, site, trade) = await WorldAsync();
        int fairs = 0;
        for (int day = 0; day < 200 && fairs == 0; day++)
        {
            _now = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(day);
            fairs = FairHours(region.RegionId, HarassmentRules.HourOf(_now));
        }
        Assert.True(fairs > 0);

        var worker = await WorkerAsync(trade);
        worker.LastSettledAt = _now;
        await Hiring.AssignAsync(_realm, Player, worker.Id, site.SiteId);
        double rate = worker.RatePerHour;

        // A patrol keeps the raiders off, so only the fair changes the day.
        _db.PlayerParties.Add(new PlayerParty
        {
            GameInstanceId = _realm, UserId = Player, Name = "The Watch", CharacterIdsJson = "[\"hero-1\"]",
            AutoMode = true, AutoOrder = AutoOrder.Patrol, AutoRegionId = region.RegionId, AutoStatus = AutoStatus.Patrolling,
        });
        await _db.SaveChangesAsync();

        _now += TimeSpan.FromHours(24);
        await Hiring.SettlePlayerAsync(_realm, Player);

        double expected = rate * (24 + fairs * (RegionConditionRules.FairGoodsFactor - 1));
        Assert.Equal((int)Math.Floor(expected), await GoodsAsync(trade));
    }

    [Fact]
    public async Task RaidersHarryTheDiggingsOfARegionNobodyPatrols()
    {
        var (region, site, trade) = await WorldAsync();
        int harried = ToATroubledDay(region.RegionId);
        var worker = await WorkerAsync(trade);
        worker.LastSettledAt = _now;
        await Hiring.AssignAsync(_realm, Player, worker.Id, site.SiteId);
        double rate = worker.RatePerHour;

        _now += TimeSpan.FromHours(24);
        await Hiring.SettlePlayerAsync(_realm, Player);

        // Each harried hour paid half of its work.
        double expected = rate * (24 - harried * (1 - HarassmentRules.HarriedFactor));
        Assert.Equal((int)Math.Floor(expected), await GoodsAsync(trade));
        Assert.True(await GoodsAsync(trade) < (int)Math.Floor(rate * 24));
    }

    [Fact]
    public async Task AnInvasionHarriesTheDiggingsEveryHour_PatrolOrNot_UntilItsRiftIsSealed()
    {
        var (region, site, trade) = await WorldAsync();
        // A day without a Harvest Fair, so every hour pays the same.
        for (int day = 0; FairHours(region.RegionId, HarassmentRules.HourOf(_now)) > 0; day++)
            _now = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc).AddDays(day);
        var worker = await WorkerAsync(trade);
        worker.LastSettledAt = _now;
        await Hiring.AssignAsync(_realm, Player, worker.Id, site.SiteId);
        double rate = worker.RatePerHour;

        // A patrol keeps the raiders off, so only the invasion can harry it. Invaded now; sealed 12 hours on.
        _db.PlayerParties.Add(new PlayerParty
        {
            GameInstanceId = _realm, UserId = Player, Name = "The Watch", CharacterIdsJson = "[\"hero-1\"]",
            AutoMode = true, AutoOrder = AutoOrder.Patrol, AutoRegionId = region.RegionId, AutoStatus = AutoStatus.Patrolling,
        });
        _db.Rifts.Add(new Rift
        {
            GameInstanceId = _realm, SeasonNumber = 1, Kind = RiftKind.Lesser, EventNumber = 1, RegionId = region.RegionId,
            TargetUserId = Player, Stage = RiftStage.Sealed, OmenAt = _now.AddHours(-2), OpensAt = _now.AddHours(-1.5),
            ClosesAt = _now, InvadedAt = _now, SealedAt = _now.AddHours(12), SealedByUserId = Player, BreachMax = 1,
        });
        await _db.SaveChangesAsync();

        _now += TimeSpan.FromHours(24);
        await Hiring.SettlePlayerAsync(_realm, Player);

        double expected = rate * (24 - 12 * (1 - HarassmentRules.HarriedFactor));
        Assert.Equal((int)Math.Floor(expected), await GoodsAsync(trade));
    }

    [Fact]
    public async Task APatrolKeepsTheRaidersOff()
    {
        var (region, site, trade) = await WorldAsync();
        ToATroubledDay(region.RegionId);
        var worker = await WorkerAsync(trade);
        worker.LastSettledAt = _now;
        await Hiring.AssignAsync(_realm, Player, worker.Id, site.SiteId);
        double rate = worker.RatePerHour;

        _db.PlayerParties.Add(new PlayerParty
        {
            GameInstanceId = _realm, UserId = Player, Name = "The Watch", CharacterIdsJson = "[\"hero-1\"]",
            AutoMode = true, AutoOrder = AutoOrder.Patrol, AutoRegionId = region.RegionId, AutoStatus = AutoStatus.Patrolling,
        });
        await _db.SaveChangesAsync();

        _now += TimeSpan.FromHours(24);
        await Hiring.SettlePlayerAsync(_realm, Player);

        Assert.Equal((int)Math.Floor(rate * 24), await GoodsAsync(trade));
    }

    [Fact]
    public async Task APatrolThatHasStoppedKeepsNobodyOff()
    {
        var (region, site, trade) = await WorldAsync();
        int harried = ToATroubledDay(region.RegionId);
        var worker = await WorkerAsync(trade);
        worker.LastSettledAt = _now;
        await Hiring.AssignAsync(_realm, Player, worker.Id, site.SiteId);
        double rate = worker.RatePerHour;

        _db.PlayerParties.Add(new PlayerParty
        {
            GameInstanceId = _realm, UserId = Player, Name = "The Watch", CharacterIdsJson = "[\"hero-1\"]",
            AutoMode = true, AutoOrder = AutoOrder.Patrol, AutoRegionId = region.RegionId, AutoStatus = AutoStatus.OutOfProvisions,
        });
        await _db.SaveChangesAsync();

        _now += TimeSpan.FromHours(24);
        await Hiring.SettlePlayerAsync(_realm, Player);

        Assert.Equal((int)Math.Floor(rate * (24 - harried * (1 - HarassmentRules.HarriedFactor))), await GoodsAsync(trade));
    }

    // -----------------------------------------------------------------
    // Season reset
    // -----------------------------------------------------------------

    [Fact]
    public async Task AResetTakesTheBoardAndTheGoods_AndKeepsTheVeteransAtTheHall()
    {
        var (_, site, trade) = await WorldAsync();
        await Hiring.ReadBoardAsync(_realm, Player);
        var worker = await WorkerAsync(trade);
        await Hiring.AssignAsync(_realm, Player, worker.Id, site.SiteId);
        _now += TimeSpan.FromHours(10);
        await Hiring.SettlePlayerAsync(_realm, Player);
        await Wallet.GrantAsync(_realm, Player, new List<MaterialGrant> { new() { MaterialName = "Minor Fire Essence", Quantity = 3 } }, "test");
        Assert.True(await GoodsAsync(trade) > 0);

        await HiringService.ResetRealmAsync(_db, _realm);
        await _db.SaveChangesAsync();

        // One worker: a veteran (the Workers spec keeps two), at the Hall on the new map.
        var kept = Assert.Single(await _db.HiredWorkers.Where(w => w.GameInstanceId == _realm).ToListAsync());
        Assert.Null(kept.SiteId);
        Assert.Empty(await _db.HiringCandidates.Where(c => c.GameInstanceId == _realm).ToListAsync());
        Assert.Equal(0, await GoodsAsync(trade));
        Assert.Contains(await Wallet.ReadAsync(_realm, Player), m => m.MaterialName == "Minor Fire Essence");
    }
}
