using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

public enum HiringError
{
    None,
    NoSuchSlot,
    NoBeds,
    CannotAfford,
    NoSuchWorker,
    NoSuchSite,
    NotYourLand,
    WrongTrade,
    SiteFull,
    NoWorld,
    KeepFull
}

public record HiringOutcome(HiringError Error, string? Message = null)
{
    public bool Succeeded => Error == HiringError.None;
}

/// <summary>A resource site as the Hiring Hall sees it: where it is, what it yields, how full it is.</summary>
public record HiringSite(string SiteId, string RegionId, ResourceTrade Trade, int Tier, BiomeType Biome, int Slots, int Used);

/// <summary>
/// The Hiring Hall (design 12e; plan docs/design/hiring-hall.md in the Unity repo). Locals are hired
/// with gold from a six-seat board and sent to resource sites in regions their employer holds, where
/// they gather goods into the material wallet.
///
/// <para><b>Output is lazy, like gold</b>: a worker carries a rate and a since-when, and
/// <see cref="SettleAllAsync"/> pays what they have gathered. It is called from
/// <see cref="SeasonScoreService.SettleAllAsync"/>, beside gold, because a region changing hands is
/// exactly when output must be settled and the workers there sent home; and before anything reads
/// or spends a player's goods.</para>
/// </summary>
public class HiringService
{
    private readonly ApplicationDbContext _context;
    private readonly MaterialWalletService _wallet;
    private readonly GoldService _gold;
    private readonly ISessionLog _sessionLog;

    /// <summary>Overridable so tests can roll a board they know.</summary>
    public Random Dice { get; set; } = Random.Shared;

    /// <summary>Overridable so tests can move time.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    private readonly SeasonSettings _seasonSettings;

    public HiringService(ApplicationDbContext context, MaterialWalletService wallet, GoldService gold, ISessionLog sessionLog,
        SeasonSettings? seasonSettings = null)
    {
        _seasonSettings = seasonSettings ?? new SeasonSettings();
        _context = context;
        _wallet = wallet;
        _gold = gold;
        _sessionLog = sessionLog;
    }

    // -----------------------------------------------------------------
    // The board
    // -----------------------------------------------------------------

    /// <summary>
    /// The board, with whoever has arrived since it was last read: one local into a free seat every
    /// <see cref="HiringRules.ArrivalInterval"/>. A first visit rolls a full board.
    /// </summary>
    public async Task<List<HiringCandidate>> ReadBoardAsync(Guid gameInstanceId, string userId)
    {
        var now = Clock();
        var state = await StateAsync(gameInstanceId, userId);
        var board = await LoadBoardAsync(gameInstanceId, userId);
        var regions = await RegionsAsync(gameInstanceId);

        if (board.Count == 0 && state.UpdatedAt == default)
        {
            await FillAsync(gameInstanceId, userId, board, HiringRules.BoardSize, regions, now);
            state.LastArrivalAt = now;
        }
        else
        {
            long due = (now - state.LastArrivalAt).Ticks / HiringRules.ArrivalInterval.Ticks;
            if (due > 0)
            {
                int free = HiringRules.BoardSize - board.Count;
                await FillAsync(gameInstanceId, userId, board, (int)Math.Min(due, free), regions, now);
                // Arrivals into a full room are not banked: the clock keeps its phase, nothing more.
                state.LastArrivalAt += TimeSpan.FromTicks(HiringRules.ArrivalInterval.Ticks * due);
            }
        }

        state.UpdatedAt = now;
        await _context.SaveChangesAsync();
        return board.OrderBy(c => c.Slot).ToList();
    }

    public async Task<DateTime> NextArrivalAsync(Guid gameInstanceId, string userId)
        => (await StateAsync(gameInstanceId, userId)).LastArrivalAt + HiringRules.ArrivalInterval;

    public async Task<long> RefreshCostAsync(Guid gameInstanceId, string userId)
        => HiringRules.RefreshCostFor((await StateAsync(gameInstanceId, userId)).RefreshesSinceClear);

    /// <summary>A paid refresh: a whole new board. Doubles in price until a dungeon is cleared.</summary>
    public async Task<HiringOutcome> RefreshAsync(Guid gameInstanceId, string userId)
    {
        var state = await StateAsync(gameInstanceId, userId);
        long cost = HiringRules.RefreshCostFor(state.RefreshesSinceClear);
        var paid = await _gold.SpendAsync(gameInstanceId, userId, cost, "hiring-refresh");
        if (!paid.Succeeded) return new HiringOutcome(HiringError.CannotAfford, paid.Message);

        var board = await LoadBoardAsync(gameInstanceId, userId);
        _context.HiringCandidates.RemoveRange(board);
        board.Clear();
        await FillAsync(gameInstanceId, userId, board, HiringRules.BoardSize, await RegionsAsync(gameInstanceId), Clock());

        state.RefreshesSinceClear++;
        state.UpdatedAt = Clock();
        await _context.SaveChangesAsync();
        _sessionLog.Log("HIRING-REFRESH", $"user={userId} realm={gameInstanceId} cost={cost}");
        return new HiringOutcome(HiringError.None);
    }

    /// <summary>A cleared dungeon or portal puts the refresh back to its base price, as at the Tavern.</summary>
    public async Task ResetRefreshAsync(Guid gameInstanceId, string userId)
    {
        var state = await _context.HiringStates.FirstOrDefaultAsync(s => s.GameInstanceId == gameInstanceId && s.UserId == userId);
        if (state == null || state.RefreshesSinceClear == 0) return;
        state.RefreshesSinceClear = 0;
        await _context.SaveChangesAsync();
    }

    /// <summary>
    /// Hires the local in a seat, if there is a bed for them and the gold to pay. With <paramref name="siteId"/> (a work's own card, goods
    /// flow) they go straight to it, in the same save: the site is checked as <see cref="AssignAsync"/> checks it, before any gold is spent.
    /// </summary>
    public async Task<(HiringOutcome Outcome, HiredWorker? Worker)> HireAsync(Guid gameInstanceId, string userId, int slot, string? siteId = null)
    {
        var candidate = await _context.HiringCandidates.FirstOrDefaultAsync(c =>
            c.GameInstanceId == gameInstanceId && c.UserId == userId && c.Slot == slot);
        if (candidate == null) return (new HiringOutcome(HiringError.NoSuchSlot, "Nobody is sitting there."), null);

        var (beds, used) = await BedsAsync(gameInstanceId, userId);
        if (used >= beds)
            return (new HiringOutcome(HiringError.NoBeds,
                $"Every bed is taken ({used} of {beds}). Hold more land to house more workers."), null);

        IReadOnlyList<WorldRegionData>? regions = null;
        HiringSite? target = null;
        if (siteId != null)
        {
            regions = await RegionsAsync(gameInstanceId);
            target = (await SitesAsync(gameInstanceId, userId)).FirstOrDefault(s => s.SiteId == siteId);
            if (target == null) return (new HiringOutcome(HiringError.NoSuchSite, "There is no work of yours there."), null);
            if (!HiringRules.CanWork(candidate.Trade, candidate.SecondTrade, target.Trade))
                return (new HiringOutcome(HiringError.WrongTrade,
                    $"{candidate.Name} cannot work a {ResourceNodeRules.PlaceOf(target.Trade).ToLowerInvariant()}."), null);
            if (target.Used >= target.Slots) return (new HiringOutcome(HiringError.SiteFull, "Every place at that site is taken."), null);
        }

        long cost = HiringRules.CostOf(candidate.Tier);
        var paid = await _gold.SpendAsync(gameInstanceId, userId, cost, $"hiring slot={slot}");
        if (!paid.Succeeded) return (new HiringOutcome(HiringError.CannotAfford, paid.Message), null);

        var now = Clock();
        // Those already at the site are paid up to now, at the rates they had before a newcomer (perhaps a Foreman) joined them.
        if (regions != null) await SettleAllAsync(gameInstanceId, regions, now, userId);
        var worker = await PlacingAsync(gameInstanceId, userId, async used =>
        {
            // Filled by another call since the check (two hires at once): the gold is spent, so the worker is hired and waits at the
            // Hall, and walks there at the next read if a place frees.
            if (siteId != null && target!.Slots <= used.GetValueOrDefault(siteId)) siteId = null;
            var hired = new HiredWorker
            {
                GameInstanceId = gameInstanceId,
                UserId = userId,
                Name = candidate.Name,
                Trade = candidate.Trade,
                Tier = candidate.Tier,
                Traits = candidate.Traits,
                SecondTrade = candidate.SecondTrade,
                HomeBiome = candidate.HomeBiome,
                Look = candidate.Look,
                HiredAt = now,
                LastSettledAt = now,
                SiteId = siteId,
                AssignedAt = siteId == null ? null : now
            };
            _context.HiringCandidates.Remove(candidate);
            _context.HiredWorkers.Add(hired);
            await _context.SaveChangesAsync();
            return hired;
        });
        if (siteId != null) await RerateAsync(gameInstanceId, regions!, new[] { siteId });

        _sessionLog.Log("HIRING-HIRE", $"user={userId} realm={gameInstanceId} {worker.Name} {worker.Trade}/{worker.Tier} traits={worker.Traits} cost={cost} at={siteId ?? "hall"}");
        return (new HiringOutcome(HiringError.None), worker);
    }

    /// <summary>
    /// Idle workers walk (goods flow, Mike 2026-12-21): every worker of this player's waiting at the Hall goes to a site of their own trade
    /// with a free place, the best worker for a site first. A second trade does not count: it pays half. Live, ten of twenty-five workers
    /// sat at the Hall, most because they were hired before their work stood. Called when a work is founded and when the Hall is read
    /// (a raised work's places come when the raise finishes, which nothing ticks to tell). Returns how many walked.
    /// </summary>
    public async Task<int> SendIdleAsync(Guid gameInstanceId, string userId)
    {
        var idle = await _context.HiredWorkers
            .Where(w => w.GameInstanceId == gameInstanceId && w.UserId == userId && w.SiteId == null).ToListAsync();
        if (idle.Count == 0) return 0;
        var open = (await SitesAsync(gameInstanceId, userId)).Where(s => s.Used < s.Slots && idle.Any(w => w.Trade == s.Trade)).ToList();
        if (open.Count == 0) return 0;

        var regions = await RegionsAsync(gameInstanceId);
        var now = Clock();
        // Those already at work are paid up to now at their old rates; a newcomer (a Foreman) changes them.
        await SettleAllAsync(gameInstanceId, regions, now, userId);

        var touched = new List<string>();
        int walked = await PlacingAsync(gameInstanceId, userId, async used =>
        {
            int count = 0;
            foreach (var site in open)
            {
                // The places counted again under the lock: a hire or another read may have taken one since.
                var best = idle.Where(w => w.SiteId == null && w.Trade == site.Trade)
                    .OrderByDescending(w => WorkerLevelRules.RateAt(w.Sheet(), site.Trade, site.Biome, site.Tier, 0)).ThenBy(w => w.HiredAt)
                    .Take(Math.Max(0, site.Slots - used.GetValueOrDefault(site.SiteId))).ToList();
                foreach (var worker in best)
                {
                    worker.SiteId = site.SiteId;
                    worker.AssignedAt = now;
                    // Paid from the moment they arrive, not for the hours they sat at the Hall.
                    worker.LastSettledAt = now;
                    _sessionLog.Log("HIRING-WALK", $"user={userId} worker={worker.Id} hall->{site.SiteId}");
                }
                if (best.Count > 0) touched.Add(site.SiteId);
                count += best.Count;
            }
            if (count > 0) await _context.SaveChangesAsync();
            return count;
        });
        if (walked > 0) await RerateAsync(gameInstanceId, regions, touched);
        return walked;
    }

    /// <summary>
    /// Reclaiming's free worker (row 5): a Skilled local of the right trade, already at work at the first resource
    /// site the player freed in <paramref name="region"/>. Null when the region has no resource site or every bed is
    /// taken. <paramref name="regions"/> is the world as it now stands (the caller saves it).
    /// </summary>
    public async Task<(HiredWorker Worker, string SiteId)?> GrantReclaimWorkerAsync(Guid gameInstanceId, string userId,
        WorldRegionData region, IReadOnlyList<WorldRegionData> regions)
    {
        var layout = RegionGenerator.Generate(region);
        var resources = layout.Sites.Where(s => s.Type == LocationType.ResourceNode).ToList();
        if (resources.Count == 0) return null;
        var freed = region.Horde?.Freed ?? new List<string>();
        var site = resources.OrderBy(s => freed.IndexOf(s.SiteId) is var i && i >= 0 ? i : int.MaxValue).First();
        return await GrantSkilledAtAsync(gameInstanceId, userId, region, regions, site.SiteId, "HIRING-RECLAIM");
    }

    /// <summary>
    /// A founded work's free worker (bases B6, §5.1; one a trade from 2.64.0), in place of reclaiming's: a Skilled worker of the
    /// work's trade already at work at <paramref name="siteId"/>. It arrives whatever the beds (Mike, 2026-12-21). The map must
    /// already carry the work.
    /// </summary>
    public async Task<(HiredWorker Worker, string SiteId)?> GrantFreeWorkerAsync(Guid gameInstanceId, string userId, WorldRegionData region, string siteId) =>
        await GrantSkilledAtAsync(gameInstanceId, userId, region, await RegionsAsync(gameInstanceId), siteId, "HIRING-FIRST-WORK", anyBeds: true);

    private async Task<(HiredWorker Worker, string SiteId)?> GrantSkilledAtAsync(Guid gameInstanceId, string userId,
        WorldRegionData region, IReadOnlyList<WorldRegionData> regions, string siteId, string logAs, bool anyBeds = false)
    {
        if (!anyBeds)
        {
            int held = RosterCapRules.RegionsHeldBy(userId, regions);
            int used = await _context.HiredWorkers.CountAsync(w => w.GameInstanceId == gameInstanceId && w.UserId == userId);
            if (used >= HiringRules.BedsFor(held)) return null;
        }

        var trade = ResourceNodeRules.TradeOf(siteId, region.Biome);
        var roll = HiringRules.Roll(Dice, region.Biome);
        var now = Clock();
        var worker = new HiredWorker
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            Name = roll.Name,
            Trade = trade,
            Tier = HordeRules.ReclaimWorkerTier,
            Traits = HiringTraits.Write(roll.Traits.Where(t => t != WorkerTrait.Versatile).Take(1).ToList()),
            HomeBiome = region.Biome,
            Look = roll.Look,
            HiredAt = now,
            LastSettledAt = now,
            SiteId = siteId,
            AssignedAt = now
        };
        _context.HiredWorkers.Add(worker);
        await _context.SaveChangesAsync();
        await RerateAsync(gameInstanceId, regions, new[] { siteId });

        _sessionLog.Log(logAs, $"user={userId} realm={gameInstanceId} {worker.Name} {worker.Trade}/{worker.Tier} at={siteId}");
        return (worker, siteId);
    }

    // -----------------------------------------------------------------
    // The workforce
    // -----------------------------------------------------------------

    public async Task<List<HiredWorker>> WorkersAsync(Guid gameInstanceId, string userId)
        => await _context.HiredWorkers.Where(w => w.GameInstanceId == gameInstanceId && w.UserId == userId)
            .OrderBy(w => w.HiredAt).ToListAsync();

    /// <summary>Beds (HiringRules.BedsFor: five, and five a region held) and how many are taken.</summary>
    public async Task<(int Beds, int Used)> BedsAsync(Guid gameInstanceId, string userId)
    {
        int held = RosterCapRules.RegionsHeldBy(userId, await RegionsAsync(gameInstanceId));
        int used = await _context.HiredWorkers.CountAsync(w => w.GameInstanceId == gameInstanceId && w.UserId == userId);
        return (HiringRules.BedsFor(held), used);
    }

    /// <summary>Every resource site in the regions this player holds, with how many of their workers are there.</summary>
    public async Task<List<HiringSite>> SitesAsync(Guid gameInstanceId, string userId)
    {
        var regions = (await RegionsAsync(gameInstanceId)).Where(r => r.IsOwnedByPlayer(userId)).ToList();
        var used = await _context.HiredWorkers
            .Where(w => w.GameInstanceId == gameInstanceId && w.UserId == userId && w.SiteId != null)
            .GroupBy(w => w.SiteId!).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count);

        var sites = new List<HiringSite>();
        foreach (var region in regions)
            // A site the horde holds can't be worked until it is freed (Reclaiming row 1).
        {
            var layout = RegionGenerator.Generate(region);
            foreach (var site in layout.Sites.Where(s => s.Type == LocationType.ResourceNode && !HordeRules.IsHeld(region, s)))
                sites.Add(new HiringSite(site.SiteId, region.RegionId, ResourceNodeRules.TradeOf(site.SiteId, region.Biome),
                    region.Tier, region.Biome, ResourceNodeRules.SlotsFor(region.Tier), used.GetValueOrDefault(site.SiteId)));
            // Founded works (bases B6): a level adds a place. None stand while the horde holds the land.
            if (!HordeRules.IsOverrun(region))
                foreach (var work in region.Works ?? new List<FoundedWork>())
                    sites.Add(new HiringSite(work.Id, region.RegionId, ResourceNodeRules.TradeOf(work.Id, region.Biome),
                        region.Tier, region.Biome, WorksRules.PlacesAt(WorksRules.LevelAt(work, Clock())), used.GetValueOrDefault(work.Id)));
        }
        return sites;
    }

    /// <summary>
    /// Sends a worker to a site, or home to the Hall when <paramref name="siteId"/> is null. What they
    /// had gathered where they were is paid first, and both sites' rates are worked out again (a
    /// Foreman arriving or leaving changes everyone's).
    /// </summary>
    public async Task<HiringOutcome> AssignAsync(Guid gameInstanceId, string userId, Guid workerId, string? siteId)
    {
        var worker = await _context.HiredWorkers.FirstOrDefaultAsync(w =>
            w.Id == workerId && w.GameInstanceId == gameInstanceId && w.UserId == userId);
        if (worker == null) return new HiringOutcome(HiringError.NoSuchWorker, "You employ nobody by that name.");

        var regions = await RegionsAsync(gameInstanceId);
        HiringSite? target = null;
        if (siteId != null)
        {
            target = (await SitesAsync(gameInstanceId, userId)).FirstOrDefault(s => s.SiteId == siteId);
            if (target == null)
            {
                var region = regions.FirstOrDefault(r => r.RegionId == SiteSpec.RegionIdOf(siteId));
                if (region != null && HordeRules.IsOverrun(region))
                    return new HiringOutcome(HiringError.NoSuchSite, HordeRules.SiteHeld);
                return region != null && !region.IsOwnedByPlayer(userId)
                    ? new HiringOutcome(HiringError.NotYourLand, "Workers can only be sent to land you hold.")
                    : new HiringOutcome(HiringError.NoSuchSite, "There is no resource site there.");
            }
            if (!HiringRules.CanWork(worker.Trade, worker.SecondTrade, target.Trade))
                return new HiringOutcome(HiringError.WrongTrade,
                    $"{worker.Name} cannot work a {ResourceNodeRules.PlaceOf(target.Trade).ToLowerInvariant()}.");
            if (worker.SiteId != siteId && target.Used >= target.Slots)
                return new HiringOutcome(HiringError.SiteFull, "Every place at that site is taken.");
        }

        var now = Clock();
        await SettleAllAsync(gameInstanceId, regions, now, userId);

        string? from = null;
        bool full = await PlacingAsync(gameInstanceId, userId, async used =>
        {
            // Counted again under the lock: two sends at once must not both take the last place.
            if (target != null && worker.SiteId != siteId && used.GetValueOrDefault(siteId!) >= target.Slots) return true;
            from = worker.SiteId;
            worker.SiteId = siteId;
            worker.AssignedAt = siteId == null ? null : now;
            worker.LastSettledAt = now;
            await _context.SaveChangesAsync();
            return false;
        });
        if (full) return new HiringOutcome(HiringError.SiteFull, "Every place at that site is taken.");

        await RerateAsync(gameInstanceId, regions, new[] { from, siteId });
        _sessionLog.Log("HIRING-ASSIGN", $"user={userId} worker={worker.Id} {from ?? "hall"}->{siteId ?? "hall"}");
        return new HiringOutcome(HiringError.None);
    }

    /// <summary>
    /// Puts workers in places under a lock on this player's workers (goods flow, Gate B): <paramref name="work"/> gets how many work at
    /// each site now, counted after the lock, so two calls at once (a hire and a Hall read, two sends) never fill a place twice. Run it
    /// after <see cref="SettleAllAsync"/>, never around it: settling hands goods over, and holding the workers while waiting for the
    /// goods could meet a claim that holds the goods.
    /// </summary>
    private Task<T> PlacingAsync<T>(Guid gameInstanceId, string userId, Func<Dictionary<string, int>, Task<T>> work) =>
        Concurrency.TransactionAsync(_context, async () =>
        {
            if (_context.Database.IsRelational())
            {
                await _context.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT 1 FROM \"HiredWorkers\" WHERE \"GameInstanceId\" = {gameInstanceId} AND \"UserId\" = {userId} ORDER BY \"Id\" FOR UPDATE");
                await Concurrency.RefreshAsync<HiredWorker>(_context, w => w.GameInstanceId == gameInstanceId && w.UserId == userId);
            }
            var used = await _context.HiredWorkers
                .Where(w => w.GameInstanceId == gameInstanceId && w.UserId == userId && w.SiteId != null)
                .GroupBy(w => w.SiteId!).Select(g => new { g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Key, g => g.Count);
            return await work(used);
        });

    // -----------------------------------------------------------------
    // Settling
    // -----------------------------------------------------------------

    /// <summary>
    /// Pays every assigned worker in the realm (or one player's, with <paramref name="onlyUserId"/>)
    /// what they have gathered up to <paramref name="until"/>, then sends home anyone whose site is in
    /// a region their employer no longer holds. Never claws anything back.
    /// </summary>
    /// <param name="regions">The map to pay them by, or null for the realm's as it is once their rows are held.</param>
    public async Task SettleAllAsync(Guid gameInstanceId, IReadOnlyList<WorldRegionData>? regions, DateTime until, string? onlyUserId = null)
    {
        var query = _context.HiredWorkers.Where(w => w.GameInstanceId == gameInstanceId && w.SiteId != null);
        if (onlyUserId != null) query = query.Where(w => w.UserId == onlyUserId);
        if (!await query.AnyAsync())
        {
            if (onlyUserId == null && _context.StudiesBefore?.Realm == gameInstanceId) _context.StudiesBefore = null;
            return;
        }

        // Of two that settle at once, the second waits here and finds the hours paid. On its own this ends before the goods
        // are handed over: holding the workers while waiting for the goods, it could meet a claim that holds the goods.
        var pay = await Concurrency.TransactionAsync(_context, async () =>
        {
            if (_context.Database.IsRelational())
                await _context.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT 1 FROM \"HiredWorkers\" WHERE \"GameInstanceId\" = {gameInstanceId} AND ({onlyUserId}::text IS NULL OR \"UserId\" = {onlyUserId}) ORDER BY \"Id\" FOR UPDATE");
            await Concurrency.RefreshAsync<HiredWorker>(_context, w => w.GameInstanceId == gameInstanceId);
            return await WorkAsync(gameInstanceId, await query.ToListAsync(), regions ?? await RegionsAsync(gameInstanceId), until, onlyUserId);
        });

        if (onlyUserId == null && _context.StudiesBefore?.Realm == gameInstanceId) _context.StudiesBefore = null;

        foreach (var (userId, goods) in pay.Where(p => p.Value.Count > 0))
            await _wallet.GrantAsync(gameInstanceId, userId,
                goods.Select(g => new MaterialGrant { MaterialName = g.Key, Quantity = g.Value }).ToList(), "hiring-output");
    }

    /// <summary>Works <paramref name="workers"/> up to <paramref name="asked"/> and saves them; returns the goods each player is owed.</summary>
    private async Task<Dictionary<string, Dictionary<string, int>>> WorkAsync(Guid gameInstanceId, List<HiredWorker> workers,
        IReadOnlyList<WorldRegionData> regions, DateTime asked, string? onlyUserId)
    {

        var byId = regions.ToDictionary(r => r.RegionId ?? "", r => r);
        var touched = new HashSet<string?>();
        var pay = new Dictionary<string, Dictionary<string, int>>();
        var guarded = await GuardedAsync(gameInstanceId, onlyUserId, regions);
        string realm = gameInstanceId.ToString();
        var invasions = await RiftService.InvasionsAsync(_context, gameInstanceId);
        int season = await SeasonAsync(gameInstanceId);

        // A Harvest Fair lifts a region's goods for its hour (Active Content C). One factor per region,
        // shared by its workers, as each works the hours out once.
        var held = RegionConditionRules.HeldIds(regions);
        var fairs = new Dictionary<string, Func<long, double>?>(StringComparer.Ordinal);
        // A Huntmaster steward lifts them too, for as long as it stands at the keep (Reclaiming phase 4).
        Func<long, double>? FairsIn(string regionId)
        {
            if (fairs.TryGetValue(regionId, out var f)) return f;
            var fair = RegionConditionRules.GoodsFactor(realm, regionId, held);
            double steward = byId.TryGetValue(regionId, out var r) ? StewardBonusRules.GoodsFactor(r) : 1.0;
            return fairs[regionId] = steward == 1.0 ? fair : fair == null ? _ => steward : h => fair(h) * steward;
        }

        // A study of workers' output lifts every worker of its player (bases B9a), from the first whole hour it is up and whole:
        // one factor per player and hour. Land just won or lost counts for the hours up to now as it did before.
        var studied = _context.StudiesBefore is { } kept && kept.Realm == gameInstanceId ? kept.Regions : regions;
        var studies = new Dictionary<(string, long), double>();
        double StudyAt(string userId, long hour)
        {
            if (studies.TryGetValue((userId, hour), out var f)) return f;
            return studies[(userId, hour)] = HallRules.OutputFactor(userId, studied, new DateTime(hour * TimeSpan.TicksPerHour, DateTimeKind.Utc));
        }

        // Mentors lift the experience of the others at their site; computed before anyone changes.
        var mentorsAt = workers.Where(w => w.PerkList.Contains(WorkerPerk.Mentor))
            .GroupBy(w => w.SiteId!).ToDictionary(g => g.Key, g => g.Select(w => w.Id).ToHashSet());

        // Past the first trouble still to be judged nothing is certain: a work, or the workers' study, may have broken then (bases B8a).
        // Those hours are paid once the land is settled.
        var certain = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        DateTime CertainFor(string userId) => certain.TryGetValue(userId, out var known) ? known : certain[userId] =
            regions.Where(r => r.Troubles != null && r.IsOwnedByPlayer(userId)).Select(r => TroubleStrikes.CertainUntil(r, asked)).DefaultIfEmpty(asked).Min();

        foreach (var worker in workers)
        {
            var until = CertainFor(worker.UserId);
            if (until > worker.LastSettledAt)
            {
                // Raiders harry the diggings of a region nobody patrols, now and then (auto-fight.md §7); an
                // invasion harries them every hour, patrol or not, until its rift is sealed (Invasions R4).
                string regionId = SiteSpec.RegionIdOf(worker.SiteId!);
                bool patrolled = guarded.Contains((worker.UserId, regionId));
                var invaded = invasions.Where(i => i.RegionId == regionId).ToList();
                Func<long, bool>? harried = patrolled && invaded.Count == 0 ? null
                    : h => RiftRules.IsHarried(realm, regionId, h, patrolled, invaded);
                byId.TryGetValue(regionId, out var siteRegion);
                // At a broken work they earn up to the break and then wait for its mending, which settles them first.
                long broken = WorksRules.IsWorkId(worker.SiteId) ? WorksRules.Find(siteRegion, worker.SiteId)?.BrokenAtUtcTicks ?? 0 : 0;
                var settled = until;
                if (broken > 0 && broken < until.Ticks) until = new DateTime(Math.Max(broken, worker.LastSettledAt.Ticks), DateTimeKind.Utc);
                var sheet = worker.Sheet();
                var fair = FairsIn(regionId);
                string employer = worker.UserId;
                double plain = WorkerLevelRules.Gathered(worker.RatePerHour, worker.LastSettledAt, until,
                    sheet, worker.Id.ToString(), harried, worker.AssignedAt, fair);
                double lifted = plain;
                if (HallRules.StudyLevel(employer, studied, StudySubject.WorkersOutput, until) > 0
                    || HallRules.StudyLevel(employer, studied, StudySubject.WorkersOutput, worker.LastSettledAt) > 0)
                    lifted = WorkerLevelRules.Gathered(worker.RatePerHour, worker.LastSettledAt, until,
                        sheet, worker.Id.ToString(), harried, worker.AssignedAt,
                        h => (fair?.Invoke(h) ?? 1.0) * StudyAt(employer, h));
                double gathered = worker.Carry + lifted;
                int whole = (int)Math.Floor(gathered);
                worker.Carry = gathered - whole;
                long lifetimeBefore = worker.LifetimeOutput;
                worker.LifetimeOutput += whole;

                if (!pay.TryGetValue(worker.UserId, out var goods)) pay[worker.UserId] = goods = new();
                var trade = SiteTrade(worker.SiteId!, byId);
                if (whole > 0 && trade.HasValue)
                {
                    string good = ResourceNodeRules.GoodOf(trade.Value);
                    goods[good] = goods.GetValueOrDefault(good) + whole;
                    // Diggers turn up Glimmer as they go (earth-kingdom #4): one in every GlimmerRules.MinedEvery goods. Among
                    // founded works only the region's first mine or quarry does (bases §5.1).
                    if (GlimmerRules.MinedBy(trade.Value)
                        && (!WorksRules.IsWorkId(worker.SiteId) || WorksRules.GlimmerWork(siteRegion) == worker.SiteId))
                    {
                        int glimmer = GlimmerRules.Mined(lifetimeBefore, worker.LifetimeOutput, plain > 0 ? lifted / plain : 1);   // a study never raises it
                        if (glimmer > 0) goods[GlimmerRules.Name] = goods.GetValueOrDefault(GlimmerRules.Name) + glimmer;
                    }
                }
                // Keen Eye and Lucky Strike turn things up now and then.
                if (siteRegion != null)
                    foreach (var (find, count) in WorkerLevelRules.Finds(sheet, worker.Id.ToString(), worker.LastSettledAt, until, siteRegion.Biome))
                        goods[find] = goods.GetValueOrDefault(find) + count;

                // Experience is time at work. A level gained re-rates the site; a roll level rolls.
                bool mentorBeside = mentorsAt.TryGetValue(worker.SiteId!, out var mentors) && mentors.Any(id => id != worker.Id);
                int before = worker.Level;
                worker.HoursWorked += (until - worker.LastSettledAt).TotalHours * WorkerLevelRules.ExperienceFactor(sheet, mentorBeside);
                worker.LastSettledAt = settled;
                if (RollUp(worker, season)) touched.Add(worker.SiteId);
                if (worker.Level != before) touched.Add(worker.SiteId);
            }

            // Land lost: home to the Hall, with what they had gathered already paid above. The fraction
            // they carry is kept for their next site.
            byId.TryGetValue(SiteSpec.RegionIdOf(worker.SiteId!), out var region);
            // Land a horde took back (Reclaiming row P3-6) stops its workers too: they come home until it is reclaimed.
            // A work taken down (bases B6) sends its workers home too.
            if (region == null || !region.IsOwnedByPlayer(worker.UserId) || (HordeRules.IsReturned(region) && HordeRules.IsOverrun(region))
                || (WorksRules.IsWorkId(worker.SiteId) && WorksRules.Find(region, worker.SiteId) == null))
            {
                touched.Add(worker.SiteId);
                worker.SiteId = null;
                worker.AssignedAt = null;
                worker.RatePerHour = 0;
                _sessionLog.Log("HIRING-HOME", $"user={worker.UserId} worker={worker.Id} region lost");
            }
        }

        foreach (var goods in pay.Values)
            foreach (var key in goods.Where(g => g.Value <= 0).Select(g => g.Key).ToList())
                goods.Remove(key);

        await _context.SaveChangesAsync();
        if (touched.Count > 0) await RerateAsync(gameInstanceId, regions, touched);
        return pay;
    }

    /// <summary>
    /// The regions each player keeps a patrol in (<see cref="AutoFightRules.Guards"/>), as they stand
    /// now. A settle covering a long stretch takes the patrol as it is at the end of it: every read of
    /// the player's companies or wallet settles both, so the stretch is short while they play.
    /// </summary>
    private async Task<HashSet<(string UserId, string RegionId)>> GuardedAsync(Guid gameInstanceId, string? onlyUserId, IReadOnlyList<WorldRegionData> regions)
    {
        // In a bases realm the land says who guards it (bases B3d).
        if (regions.Any(WorldRuleSets.IsBases))
            return regions.Where(r => GuardRules.IsGuarded(r) && !string.IsNullOrEmpty(r.OwnerUserId)).Select(r => (r.OwnerUserId, r.RegionId)).ToHashSet();

        var query = _context.PlayerParties.AsNoTracking()
            .Where(p => p.GameInstanceId == gameInstanceId && p.AutoMode && p.AutoOrder == AutoOrder.Patrol && p.AutoRegionId != null);
        if (onlyUserId != null) query = query.Where(p => p.UserId == onlyUserId);
        var patrols = await query.Select(p => new { p.UserId, p.AutoRegionId, p.AutoOrder, p.AutoStatus }).ToListAsync();
        return patrols.Where(p => AutoFightRules.Guards(p.AutoOrder, p.AutoStatus))
            .Select(p => (p.UserId, p.AutoRegionId!)).ToHashSet();
    }

    /// <summary>Settles one player's workers against the realm's current world. Before their goods are read or spent.</summary>
    public async Task SettlePlayerAsync(Guid gameInstanceId, string userId)
        => await SettleAllAsync(gameInstanceId, null, Clock(), userId);

    // -----------------------------------------------------------------
    // Veterancy (Workers spec)
    // -----------------------------------------------------------------

    /// <summary>Debug: the next promotion roll per player is forced to succeed (true) or fail (false).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> ForcedPromotions = new();

    /// <summary>
    /// Makes the rolls for every roll level a worker has reached and not yet rolled, in order, and
    /// applies them: a perk, a promotion's tier and trait, a second trade. True if anything changed
    /// their rate.
    /// </summary>
    private bool RollUp(HiredWorker worker, int season)
    {
        int level = worker.Level;
        if (level <= worker.LevelRolledTo) return false;

        var rolls = worker.RollList;
        bool changed = false;
        for (int l = worker.LevelRolledTo + 1; l <= level; l++)
        {
            if (!WorkerLevelRules.RollsAt(l)) continue;
            bool? force = null;
            if (WorkerLevelRules.IsPromotionLevel(l) && ForcedPromotions.TryRemove(worker.UserId, out var forced)) force = forced;

            var sheet = worker.Sheet();
            var roll = WorkerLevelRules.Roll(worker.Id.ToString(), l, season, sheet, force);
            if (roll == null) continue;
            WorkerLevelRules.Apply(sheet, roll);
            worker.Tier = sheet.Tier;
            worker.Traits = HiringTraits.Write(sheet.Traits);
            worker.SecondTrade = sheet.SecondTrade;
            rolls.Add(roll);
            changed = true;
            _sessionLog.Log("HIRING-ROLL", $"user={worker.UserId} worker={worker.Id} level={l} {roll.Kind} " +
                $"perk={roll.Perk} tier={roll.NewTier} trait={roll.NewTrait}");
        }
        worker.Rolls = WorkerRollLog.Write(rolls);
        worker.LevelRolledTo = level;
        return changed;
    }

    /// <summary>★ KEEP: marks a worker to go with the player into the next season. At most two.</summary>
    public async Task<HiringOutcome> KeepAsync(Guid gameInstanceId, string userId, Guid workerId, bool keep)
    {
        var workers = await WorkersAsync(gameInstanceId, userId);
        var worker = workers.FirstOrDefault(w => w.Id == workerId);
        if (worker == null) return new HiringOutcome(HiringError.NoSuchWorker, "You employ nobody by that name.");
        if (keep && !worker.Keep && workers.Count(w => w.Keep) >= WorkerLevelRules.VeteransKept)
            return new HiringOutcome(HiringError.KeepFull,
                $"You can keep only {WorkerLevelRules.VeteransKept} workers into the next season. Unmark one first.");
        worker.Keep = keep;
        await _context.SaveChangesAsync();
        return new HiringOutcome(HiringError.None);
    }

    /// <summary>DISMISS: a worker leaves for good (no refund), freeing their bed. What they gathered is paid first.</summary>
    public async Task<HiringOutcome> DismissAsync(Guid gameInstanceId, string userId, Guid workerId)
    {
        var worker = await _context.HiredWorkers.FirstOrDefaultAsync(w =>
            w.Id == workerId && w.GameInstanceId == gameInstanceId && w.UserId == userId);
        if (worker == null) return new HiringOutcome(HiringError.NoSuchWorker, "You employ nobody by that name.");

        var regions = await RegionsAsync(gameInstanceId);
        await SettleAllAsync(gameInstanceId, regions, Clock(), userId);
        string? site = worker.SiteId;
        _context.HiredWorkers.Remove(worker);
        await _context.SaveChangesAsync();
        await RerateAsync(gameInstanceId, regions, new[] { site });
        _sessionLog.Log("HIRING-DISMISS", $"user={userId} worker={worker.Id} {worker.Name} level={worker.Level}");
        return new HiringOutcome(HiringError.None);
    }

    /// <summary>The reveals have played: every roll so far is seen.</summary>
    public async Task MarkRollsSeenAsync(Guid gameInstanceId, string userId)
    {
        foreach (var worker in await WorkersAsync(gameInstanceId, userId))
            worker.RollsSeen = worker.RollList.Count;
        await _context.SaveChangesAsync();
    }

    /// <summary>Debug: adds hours of work to every worker of this player (assigned or not), rolling any levels crossed.</summary>
    public async Task DebugAddHoursAsync(Guid gameInstanceId, string userId, double hours)
    {
        var regions = await RegionsAsync(gameInstanceId);
        await SettleAllAsync(gameInstanceId, regions, Clock(), userId);
        int season = await SeasonAsync(gameInstanceId);
        var sites = new HashSet<string?>();
        foreach (var worker in await WorkersAsync(gameInstanceId, userId))
        {
            worker.HoursWorked += hours;
            RollUp(worker, season);
            sites.Add(worker.SiteId);
        }
        await _context.SaveChangesAsync();
        await RerateAsync(gameInstanceId, regions, sites);
    }

    /// <summary>Debug: sets a worker's level (its hours to that level's start), rolling any levels crossed.</summary>
    public async Task<HiringOutcome> DebugSetLevelAsync(Guid gameInstanceId, string userId, Guid workerId, int level)
    {
        var worker = await _context.HiredWorkers.FirstOrDefaultAsync(w =>
            w.Id == workerId && w.GameInstanceId == gameInstanceId && w.UserId == userId);
        if (worker == null) return new HiringOutcome(HiringError.NoSuchWorker, "You employ nobody by that name.");
        worker.HoursWorked = WorkerLevelRules.HoursAt(level);
        RollUp(worker, await SeasonAsync(gameInstanceId));
        await _context.SaveChangesAsync();
        await RerateAsync(gameInstanceId, await RegionsAsync(gameInstanceId), new[] { worker.SiteId });
        return new HiringOutcome(HiringError.None);
    }

    /// <summary>Debug: this player's next promotion roll succeeds (true), fails (false), or is left to chance (null).</summary>
    public static void DebugForcePromotion(string userId, bool? succeed)
    {
        if (succeed.HasValue) ForcedPromotions[userId] = succeed.Value;
        else ForcedPromotions.TryRemove(userId, out _);
    }

    /// <summary>Debug: every roll is unseen again, so the reveals replay.</summary>
    public async Task DebugReplayRevealsAsync(Guid gameInstanceId, string userId)
    {
        foreach (var worker in await WorkersAsync(gameInstanceId, userId)) worker.RollsSeen = 0;
        await _context.SaveChangesAsync();
    }

    /// <summary>Who would go with this player into the next season, and at what level.</summary>
    public async Task<List<(HiredWorker Worker, int Level)>> CarryOverPreviewAsync(Guid gameInstanceId, string userId)
    {
        var workers = await WorkersAsync(gameInstanceId, userId);
        var ids = WorkerLevelRules.Veterans(workers.Select(Candidate));
        var realm = await _context.GameInstances.AsNoTracking().FirstOrDefaultAsync(g => g.Id == gameInstanceId);
        bool inFull = realm != null && _seasonSettings.ResetsInFull(realm.SeasonEndsAt);
        return ids.Select(id => workers.First(w => w.Id.ToString() == id))
            .Select(w => (w, CarriedLevel(w, inFull))).ToList();
    }

    private static int CarriedLevel(HiredWorker worker, bool inFull) =>
        inFull ? SeasonResetRules.VeteranLevel : WorkerLevelRules.CarriedLevel(worker.Level);

    private static WorkerLevelRules.Candidate Candidate(HiredWorker w) => new() { Id = w.Id.ToString(), Keep = w.Keep, Hours = w.HoursWorked };

    /// <summary>
    /// Readies a veteran for the new season (spec §3.4): half their level (level 1 in a full reset), hours reset to its start;
    /// tier and traits kept, promotions included; perks rolled above the new level dropped, to be
    /// rolled afresh when reached again; at the Hall, nothing carried.
    /// </summary>
    public static void CarryOver(HiredWorker worker, DateTime now, bool inFull = false)
    {
        int level = CarriedLevel(worker, inFull);
        var kept = worker.RollList.Where(r => r.Level <= level).ToList();
        worker.HoursWorked = WorkerLevelRules.HoursAt(level);
        worker.Rolls = WorkerRollLog.Write(kept);
        worker.RollsSeen = kept.Count;
        worker.LevelRolledTo = level;
        // A second trade from a Jack of Trades who no longer has the perk goes with it.
        if (!worker.TraitList.Contains(WorkerTrait.Versatile) && !kept.Any(r => r.Perk == WorkerPerk.JackOfTrades))
            worker.SecondTrade = null;
        worker.SiteId = null;
        worker.AssignedAt = null;
        worker.RatePerHour = 0;
        worker.Carry = 0;
        worker.LastSettledAt = now;
        worker.SeasonsServed++;
    }

    /// <summary>
    /// A season reset: the board and the goods go, and every worker but each player's two veterans
    /// (★ KEEP first, then the highest levels), who come back at half their level (Workers spec §3.4).
    /// Goods gathered for the old map still fortify nothing on the new.
    /// </summary>
    public static async Task ResetRealmAsync(ApplicationDbContext context, Guid realmId, bool inFull = false)
    {
        var now = DateTime.UtcNow;
        var workers = await context.HiredWorkers.Where(w => w.GameInstanceId == realmId).ToListAsync();
        foreach (var employer in workers.GroupBy(w => w.UserId))
        {
            var veterans = WorkerLevelRules.Veterans(employer.Select(Candidate)).ToHashSet();
            foreach (var worker in employer)
            {
                if (veterans.Contains(worker.Id.ToString())) CarryOver(worker, now, inFull);
                else context.HiredWorkers.Remove(worker);
            }
        }
        context.HiringCandidates.RemoveRange(context.HiringCandidates.Where(c => c.GameInstanceId == realmId));
        context.HiringStates.RemoveRange(context.HiringStates.Where(s => s.GameInstanceId == realmId));
        var goods = ResourceNodeRules.Trades.Select(ResourceNodeRules.GoodOf).ToList();
        context.PlayerMaterials.RemoveRange(context.PlayerMaterials.Where(m => m.GameInstanceId == realmId && goods.Contains(m.MaterialName)));
        await Task.CompletedTask;
    }

    // -----------------------------------------------------------------

    /// <summary>Works out every rate at the given sites again, on the map as it is saved.</summary>
    public async Task RerateAsync(Guid gameInstanceId, IEnumerable<string?> siteIds) =>
        await RerateAsync(gameInstanceId, await RegionsAsync(gameInstanceId), siteIds);

    /// <summary>Works out every rate at the given sites again, from who is there now.</summary>
    private async Task RerateAsync(Guid gameInstanceId, IReadOnlyList<WorldRegionData> regions, IEnumerable<string?> siteIds)
    {
        var byId = regions.ToDictionary(r => r.RegionId ?? "", r => r);
        foreach (var siteId in siteIds.Where(s => s != null).Distinct())
        {
            var crew = await _context.HiredWorkers.Where(w => w.GameInstanceId == gameInstanceId && w.SiteId == siteId).ToListAsync();
            byId.TryGetValue(SiteSpec.RegionIdOf(siteId!), out var region);
            var trade = SiteTrade(siteId!, byId);
            var sheets = crew.ToDictionary(w => w.Id, w => w.Sheet());
            // A founded work beside its land gathers more (bases §5.1), worked out from the ground each time.
            double fit = 1.0;
            if (region != null && WorksRules.Find(region, siteId!) is { } work)
                fit += WorksRules.FitBonus(RegionGenerator.Generate(region), region.Biome, work.Kind, work.X, work.Y) / 100.0;
            foreach (var worker in crew)
            {
                // A Foreman (or an Overseer) lifts everyone else at the site.
                double bonus = crew.Where(o => o.Id != worker.Id).Sum(o => WorkerLevelRules.ForemanBonusOf(sheets[o.Id]));
                worker.RatePerHour = region == null || !trade.HasValue ? 0
                    : WorkerLevelRules.RateAt(sheets[worker.Id], trade.Value, region.Biome, region.Tier, bonus) * fit;
            }
        }
        await _context.SaveChangesAsync();
    }

    private static ResourceTrade? SiteTrade(string siteId, IReadOnlyDictionary<string, WorldRegionData> regions)
        => regions.TryGetValue(SiteSpec.RegionIdOf(siteId), out var region)
            ? ResourceNodeRules.TradeOf(siteId, region.Biome)
            : null;

    private async Task FillAsync(Guid gameInstanceId, string userId, List<HiringCandidate> board, int count,
        IReadOnlyList<WorldRegionData> regions, DateTime now)
    {
        // Locals come from the land the player holds, so where they rule shapes who walks in.
        var held = regions.Where(r => r.IsOwnedByPlayer(userId)).ToList();
        var wanted = count > 0 ? await WantedTradesAsync(gameInstanceId, userId, held) : new List<ResourceTrade>();
        for (int i = 0; i < count; i++)
        {
            int slot = Enumerable.Range(0, HiringRules.BoardSize).FirstOrDefault(s => board.All(c => c.Slot != s), -1);
            if (slot < 0) return;

            var biome = held.Count > 0 ? held[Dice.Next(held.Count)].Biome : BiomeType.Grassland;
            var roll = HiringRules.Roll(Dice, biome, wanted);
            var candidate = new HiringCandidate
            {
                GameInstanceId = gameInstanceId,
                UserId = userId,
                Slot = slot,
                Name = roll.Name,
                Trade = roll.Trade,
                Tier = roll.Tier,
                Traits = HiringTraits.Write(roll.Traits),
                SecondTrade = roll.SecondTrade,
                HomeBiome = roll.HomeBiome,
                Look = roll.Look,
                RolledAt = now
            };
            _context.HiringCandidates.Add(candidate);
            board.Add(candidate);
        }
    }

    /// <summary>
    /// The trades the board leans toward (goods flow, bases realms only): those whose works have more free places than idle workers of
    /// the trade waiting for them. Elsewhere the land alone shapes who walks in, as it always did.
    /// </summary>
    private async Task<List<ResourceTrade>> WantedTradesAsync(Guid gameInstanceId, string userId, IReadOnlyList<WorldRegionData> held)
    {
        if (!held.Any(WorldRuleSets.IsBases)) return new List<ResourceTrade>();
        var waiting = await _context.HiredWorkers.Where(w => w.GameInstanceId == gameInstanceId && w.UserId == userId && w.SiteId == null)
            .GroupBy(w => w.Trade).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count);
        return (await SitesAsync(gameInstanceId, userId)).GroupBy(s => s.Trade)
            .Where(g => g.Sum(s => Math.Max(0, s.Slots - s.Used)) > waiting.GetValueOrDefault(g.Key))
            .Select(g => g.Key).OrderBy(t => t).ToList();
    }

    private async Task<List<HiringCandidate>> LoadBoardAsync(Guid gameInstanceId, string userId)
        => await _context.HiringCandidates.Where(c => c.GameInstanceId == gameInstanceId && c.UserId == userId).ToListAsync();

    private async Task<HiringState> StateAsync(Guid gameInstanceId, string userId)
    {
        var state = await _context.HiringStates.FirstOrDefaultAsync(s => s.GameInstanceId == gameInstanceId && s.UserId == userId);
        if (state != null) return state;
        state = new HiringState { GameInstanceId = gameInstanceId, UserId = userId, LastArrivalAt = Clock(), UpdatedAt = default };
        _context.HiringStates.Add(state);
        return state;
    }

    /// <summary>The realm's season number, which seeds the workers' rolls (a veteran re-rolls afresh).</summary>
    private async Task<int> SeasonAsync(Guid gameInstanceId)
        => await _context.GameInstances.AsNoTracking().Where(g => g.Id == gameInstanceId)
            .Select(g => g.SeasonNumber).FirstOrDefaultAsync();

    private async Task<IReadOnlyList<WorldRegionData>> RegionsAsync(Guid gameInstanceId)
    {
        var row = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        return row == null ? Array.Empty<WorldRegionData>() : WorldRegionBlob.ReadAllRegions(JsonNode.Parse(row.GameData));
    }
}
