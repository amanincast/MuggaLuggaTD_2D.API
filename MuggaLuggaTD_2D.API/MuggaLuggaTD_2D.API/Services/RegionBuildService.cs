using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

public enum RegionBuildError
{
    None,
    WorldNotFound,
    RegionNotFound,
    Refused,
    CannotAfford
}

public record RegionBuildOutcome(RegionBuildError Error, RegionBaseResponse? Response = null, string? Message = null)
{
    public bool Succeeded => Error == RegionBuildError.None;
}

/// <summary>The pieces of one region, as <see cref="RegionBuild.Document"/> keeps them.</summary>
public sealed class RegionBuildDocument
{
    /// <summary>2: works (B6), with the gold paid for them. 3: halls (B9a), a study's subject. 4: dressing (B12), which an older server would let a horde break.</summary>
    public const int CurrentVersion = 4;

    public int Version { get; set; } = CurrentVersion;

    /// <summary>The number the next piece gets. Numbers are never given twice.</summary>
    public int NextId { get; set; } = 1;

    public List<BuiltPiece> Pieces { get; set; } = new();

    private static readonly JsonSerializerOptions Json = new()
    {
        IncludeFields = true,
        IgnoreReadOnlyProperties = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
    };

    public static RegionBuildDocument Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new RegionBuildDocument();
        var document = JsonSerializer.Deserialize<RegionBuildDocument>(json, Json) ?? new RegionBuildDocument();
        // Written back by a server that doesn't know all of it, it would lose the rest.
        if (document.Version > CurrentVersion)
            throw new InvalidOperationException($"A region's buildings are stored as version {document.Version}; this server knows {CurrentVersion}.");
        return document;
    }

    public string Write()
    {
        // Whatever it was read as, it is written as this server knows it: an older one must not take it for its own.
        Version = CurrentVersion;
        return JsonSerializer.Serialize(this, Json);
    }
}

/// <summary>
/// Building on land you hold (bases B4, docs/design/bases.md §5 and §8, Unity repo): placing, moving, raising, mending and
/// taking down. The server owns every piece and prices every order by <see cref="BuildingRules"/>.
///
/// <para><b>Nothing ticks.</b> A raise counts from its moment because its level is read from the clock
/// (<see cref="BuildingRules.LevelAt"/>). Only the number on the map, <c>Built</c>, has to be written down.</para>
///
/// <para><b>An order writes the map but doesn't show it:</b> building is dozens of orders in a row, and the map is one big
/// document sent to the whole realm. The sweep shows it once, within a minute (<see cref="ShowAllDueAsync"/>).</para>
/// </summary>
public class RegionBuildService
{
    private readonly ApplicationDbContext _context;
    private readonly MaterialWalletService _wallet;
    private readonly IHubContext<GameHub> _hub;
    private readonly ISessionLog _sessionLog;
    private readonly HiringService? _hiring;
    private readonly GoldService? _gold;
    private readonly FirstStepsService? _steps;
    private readonly TavernService? _tavern;
    private readonly RegionTendingService? _tending;

    /// <summary>Overridable so tests can move time.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    public RegionBuildService(ApplicationDbContext context, MaterialWalletService wallet, IHubContext<GameHub> hub,
        ISessionLog sessionLog, HiringService? hiring = null, GoldService? gold = null, FirstStepsService? steps = null,
        TavernService? tavern = null, RegionTendingService? tending = null)
    {
        _tending = tending;
        _tavern = tavern;
        _gold = gold;
        _steps = steps;
        _context = context;
        _wallet = wallet;
        _hub = hub;
        _sessionLog = sessionLog;
        _hiring = hiring;
    }

    // -----------------------------------------------------------------
    // Reading
    // -----------------------------------------------------------------

    /// <summary>What stands in a region. Others may look (D17) where the fog is lifted for them, but only its holder sees the traps.</summary>
    public async Task<RegionBuildOutcome> ReadAsync(Guid gameInstanceId, string userId, string regionId)
    {
        var map = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        if (map == null) return Fail(RegionBuildError.WorldNotFound);
        var world = JsonNode.Parse(map.GameData)!;
        var node = WorldRegionBlob.FindRegion(world, regionId);
        if (node == null) return Fail(RegionBuildError.RegionNotFound);

        var region = WorldRegionBlob.ReadRegion(node);
        if (!await SeesAsync(gameInstanceId, userId, region, world)) return Fail(RegionBuildError.Refused, "The fog hides this land.");
        var row = await _context.RegionBuilds.AsNoTracking()
            .FirstOrDefaultAsync(b => b.GameInstanceId == gameInstanceId && b.RegionId == regionId);
        var now = Clock();
        var pieces = row == null ? new List<BuiltPiece>() : PiecesOn(region, row).Pieces;
        bool holder = region.IsOwnedByPlayer(userId);
        return Done(region, pieces, now, holder);
    }

    /// <summary>
    /// Whether a player sees a region now: land they hold, the ring round it, and where a company of theirs stands, as they
    /// see rival companies (<see cref="PartyService.OthersAsync"/>). What they only remember is not enough: a base is live news.
    /// </summary>
    private async Task<bool> SeesAsync(Guid gameInstanceId, string userId, WorldRegionData region, JsonNode world) =>
        region.IsOwnedByPlayer(userId)
        || RegionSight.Lit(WorldRegionBlob.ReadAllRegions(world), userId).Contains(region.RegionId)
        || await _context.PlayerParties.AnyAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId && p.RegionId == region.RegionId);

    /// <summary>
    /// A row's pieces as they stand on this region. A server that doesn't know the table may have changed the map since: what
    /// was built on other land is nothing, and what another player built went with their hold on it.
    /// </summary>
    internal static RegionBuildDocument PiecesOn(WorldRegionData region, RegionBuild row)
    {
        if (row.RegionSeed != region.Seed || string.IsNullOrEmpty(region.OwnerUserId) || row.OwnerUserId != region.OwnerUserId)
            return new RegionBuildDocument();
        return RegionBuildDocument.Read(row.Document);
    }

    /// <summary>
    /// Writes what a trouble or a horde broke on the row and on the map together, the region worked out again from its pieces. Saves nothing itself.
    /// </summary>
    internal static void WriteBroken(JsonNode world, WorldRegionData region, RegionBuild row, RegionBuildDocument pieces, DateTime now)
    {
        row.Document = pieces.Write();
        row.UpdatedAt = now;
        TroubleStrikes.Restamp(region, pieces.Pieces, now);
        if (WorldRegionBlob.FindRegion(world, region.RegionId) is not { } node) return;
        WorldRegionBlob.SetBuilt(node, region.Built, region.Toughened);
        WorldRegionBlob.SetWorks(node, region.Works);
        WorldRegionBlob.SetHalls(node, region.Halls);
    }

    // -----------------------------------------------------------------
    // Orders
    // -----------------------------------------------------------------

    /// <summary>Builds every piece of the order, or none. A wall takes the place of another kind of wall, which comes down for it.</summary>
    public Task<RegionBuildOutcome> PlaceAsync(Guid gameInstanceId, string userId, string regionId, IReadOnlyList<PlacePiece>? places) =>
        places == null || places.Count == 0 ? Refused("Nothing was named to build.")
        : places.Count > BuildingRules.MostInOneOrder ? Refused($"At most {BuildingRules.MostInOneOrder} pieces can be built at once.")
        : OrderAsync(gameInstanceId, userId, regionId, "PLACE", (site, order) =>
        {
            var pieces = site.Document.Pieces;
            var standing = BuildingRules.Standing(pieces);
            foreach (var place in places)
            {
                if (place == null) return "Nothing was named to build.";
                if (BuildingRules.Locked(place.Kind, site.Region) is { } locked) return locked;
                // Chapter V keeps BUILD to its step's pieces (Mike, 2026-12-21); each work founded takes its kind off the list.
                if (site.Lock != null && !site.Lock.Allows(place.Kind)) return site.Lock.Refusal(place.Kind);
                site.Lock?.Took(place.Kind);
                if (WorksRules.IsWork(place.Kind) && WorksRules.Refuses(site.Region, pieces, keepWaits: site.Lock != null) is { } capped) return capped;
                bool hall = BuildingRules.Of(place.Kind)?.IsHall == true;
                // A study is put up to teach something (§5.2); nothing else has a subject.
                if (place.Kind == BuildKind.Study && !HallRules.IsTaught(place.Subject, place.Focus)) return "Choose what the study teaches.";
                if (TowerElementRules.Takes(place.Kind) && !TowerElementRules.IsElement(place.Focus)) return "A mage tower can't take that element.";
                bool turned = place.Turned && BuildingRules.Of(place.Kind)!.IsGate;
                if (BuildingRules.Refuses(site.Grid, standing, place.Kind, place.X, place.Y, turned, out var givesWay) is { } refusal) return refusal;

                foreach (var old in givesWay)
                {
                    foreach (var square in BuildingRules.SquaresOf(old)) standing.Remove(square);
                    pieces.Remove(old);
                    // Taken down for it, so it gives back what taking down does, and nothing while an enemy gathers.
                    if (!BuildingRules.HoldsWhatStands(site.Region, site.ArmyGathers)) BuildingRules.Add(order.Returned, BuildingRules.Returned(old));
                }
                var price = BuildingRules.PriceOf(place.Kind, site.Discount);
                // A work is founded with gold; the first of each trade comes free, once (the capital's first, for a player under the
                // old gifts: WorksRules.FreeWorkDue). The mark goes on the order's own list, so a second farm in it pays.
                int gold = BuildingRules.Of(place.Kind)!.Gold;
                if (gold > 0 && WorksRules.FreeWorkDue(site.Region, place.Kind, site.Marks))
                {
                    gold = 0;
                    var mark = WorksRules.FreeWorkMark(place.Kind, site.Marks);
                    site.Marks.Add(mark);
                    order.FreeMarks.Add(mark);
                }
                var piece = new BuiltPiece
                {
                    Id = site.Document.NextId++, Kind = place.Kind, X = place.X, Y = place.Y, Turned = turned,
                    PlacedAtUtcTicks = site.Now.Ticks, Paid = price, PaidGold = gold,
                    // A hall stands only once it is up (HallRules.PutUp): until then it is level 0 and does nothing.
                    LevelFromUtcTicks = hall ? (site.Now + BuildingRules.TimeToPutUp(place.Kind)).Ticks : 0,
                    Subject = place.Kind == BuildKind.Study ? place.Subject : StudySubject.None,
                    Focus = BuildingRules.FocusKept(place.Kind, place.Subject, place.Focus),
                };
                order.Gold += gold;
                // The first of a trade's works in the order may bring its worker.
                if (WorksRules.TradeOf(place.Kind) is { } trade && !order.Founded.ContainsKey(trade)) order.Founded[trade] = piece;
                pieces.Add(piece);
                foreach (var square in BuildingRules.SquaresOf(piece)) standing[square] = piece;
                BuildingRules.Add(order.Spent, price);
            }
            return pieces.Count > BuildingRules.MostPieces ? $"No more than {BuildingRules.MostPieces} pieces can stand in one region." : null;
        });

    /// <summary>Puts a piece somewhere else, for nothing. What is being raised goes on.</summary>
    public Task<RegionBuildOutcome> MoveAsync(Guid gameInstanceId, string userId, string regionId, int pieceId, int x, int y, bool turned) =>
        OrderAsync(gameInstanceId, userId, regionId, "MOVE", (site, bill) =>
        {
            if (site.Find(pieceId) is not { } piece) return Gone;
            turned &= BuildingRules.Of(piece.Kind)?.IsGate == true;
            if (BuildingRules.Refuses(site.Grid, BuildingRules.Standing(site.Document.Pieces), piece.Kind, x, y, turned, out _, moving: piece) is { } refusal)
                return refusal;
            piece.X = x;
            piece.Y = y;
            piece.Turned = turned;
            return null;
        });

    /// <summary>Starts raising a tower or a trap a level. It stands and strikes at its old one until that is done.</summary>
    public Task<RegionBuildOutcome> RaiseAsync(Guid gameInstanceId, string userId, string regionId, int pieceId) =>
        OrderAsync(gameInstanceId, userId, regionId, "RAISE", (site, order) =>
        {
            if (site.Find(pieceId) is not { } piece) return Gone;
            if (site.Lock != null) return site.Lock.Waits;
            if (BuildingRules.RaiseRefuses(piece, site.Now, site.Region) is { } refusal) return refusal;
            piece.Level = BuildingRules.LevelAt(piece, site.Now) + 1;
            piece.LevelFromUtcTicks = (site.Now + BuildingRules.TimeToRaise(piece.Kind, piece.Level)).Ticks;
            var cost = BuildingRules.CostToRaise(piece.Kind, piece.Level, site.Discount);
            BuildingRules.Add(piece.Paid, cost);
            BuildingRules.Add(order.Spent, cost);
            return null;
        });

    /// <summary>
    /// Mends the pieces named, or everything broken when none are. Mending is not counted as paid for the piece, or
    /// breaking and mending would make it worth more taken down.
    /// </summary>
    public Task<RegionBuildOutcome> MendAsync(Guid gameInstanceId, string userId, string regionId, IReadOnlyCollection<int>? pieceIds) =>
        pieceIds?.Count > BuildingRules.MostPieces ? Refused(TooMany)
        : OrderAsync(gameInstanceId, userId, regionId, "MEND", (site, order) =>
        {
            var named = pieceIds?.ToHashSet();
            var broken = site.Document.Pieces.Where(p => p.IsBroken && named?.Contains(p.Id) != false).ToList();
            if (broken.Count == 0) return "Nothing there is broken.";
            foreach (var piece in broken)
            {
                BuildingRules.Add(order.Spent, BuildingRules.CostToMend(piece, site.Now, site.MendDiscount));
                piece.BrokenAtUtcTicks = 0;
            }
            return null;
        });

    /// <summary>A study takes up another subject (bases §5.2), for half of what its level is worth.</summary>
    public Task<RegionBuildOutcome> TeachAsync(Guid gameInstanceId, string userId, string regionId, int pieceId, StudySubject subject, int focus) =>
        OrderAsync(gameInstanceId, userId, regionId, "TEACH", (site, order) =>
        {
            if (site.Find(pieceId) is not { } piece) return Gone;
            if (site.Lock != null) return site.Lock.Waits;
            if (BuildingRules.TeachRefuses(piece, subject, site.Now, focus) is { } refusal) return refusal;
            BuildingRules.Add(order.Spent, BuildingRules.CostToTeach(piece, site.Now, site.Discount));
            piece.Subject = subject;
            piece.Focus = HallRules.FocusOf(subject, focus);
            return null;
        });

    /// <summary>A mage tower takes another element (bases B13), for half of what its level is worth. As with teaching, that is not counted as paid for it.</summary>
    public Task<RegionBuildOutcome> AttuneAsync(Guid gameInstanceId, string userId, string regionId, int pieceId, int element) =>
        OrderAsync(gameInstanceId, userId, regionId, "ATTUNE", (site, order) =>
        {
            if (site.Find(pieceId) is not { } piece) return Gone;
            if (site.Lock != null) return site.Lock.Waits;
            if (BuildingRules.AttuneRefuses(piece, element) is { } refusal) return refusal;
            BuildingRules.Add(order.Spent, BuildingRules.CostToAttune(piece, site.Now, site.Discount));
            piece.Focus = element;
            return null;
        });

    /// <summary>Takes pieces down for half of what was really paid for them.</summary>
    public Task<RegionBuildOutcome> TakeDownAsync(Guid gameInstanceId, string userId, string regionId, IReadOnlyCollection<int>? pieceIds) =>
        pieceIds?.Count > BuildingRules.MostPieces ? Refused(TooMany)
        : OrderAsync(gameInstanceId, userId, regionId, "TAKEDOWN", (site, order) =>
        {
            if (BuildingRules.HoldsWhatStands(site.Region, site.ArmyGathers)) return BuildingRules.NothingComesDown;
            var ids = (pieceIds ?? Array.Empty<int>()).ToHashSet();
            var going = site.Document.Pieces.Where(p => ids.Contains(p.Id)).ToList();
            if (ids.Count == 0 || going.Count < ids.Count) return Gone;
            // A barracks whose room is needed stays (§5.3): nobody hires fifty heroes and sells the barracks.
            order.BarracksDown = going.Any(p => p.Kind == BuildKind.Barracks);
            foreach (var piece in going)
            {
                BuildingRules.Add(order.Returned, BuildingRules.Returned(piece));
                order.GoldReturned += (long)(piece.PaidGold * BuildingRules.TakeDownShare);
            }
            site.Document.Pieces.RemoveAll(going.Contains);
            return null;
        });

    private const string Gone = "That no longer stands.";
    private static readonly string TooMany = $"No more than {BuildingRules.MostPieces} pieces can be named at once.";

    /// <summary>Refused before the realm is held for it.</summary>
    private static Task<RegionBuildOutcome> Refused(string why) => Task.FromResult(Fail(RegionBuildError.Refused, why));

    /// <summary>The goods an order costs and gives back.</summary>
    private sealed class Bill
    {
        public Dictionary<string, int> Spent { get; } = new();
        public Dictionary<string, int> Returned { get; } = new();

        /// <summary>The gold founding works costs, and what taking them down gives back.</summary>
        public long Gold { get; set; }
        public long GoldReturned { get; set; }

        /// <summary>The free-work marks this order used (<see cref="WorksRules.FreeWorkMark"/>), saved with it.</summary>
        public List<string> FreeMarks { get; } = new();

        /// <summary>The first work of each trade founded in this order: the first ever of a trade brings its worker.</summary>
        public Dictionary<ResourceTrade, BuiltPiece> Founded { get; } = new();

        /// <summary>A barracks comes down in this order: its room must not be needed.</summary>
        public bool BarracksDown { get; set; }
    }

    /// <summary>The region an order is about, as it stands while the realm is held.</summary>
    private sealed class BuildSite(WorldRegionData region, JsonNode world, RegionBuildDocument document, DateTime now)
    {
        private BuildGrid? _grid;

        public WorldRegionData Region { get; } = region;
        public RegionBuildDocument Document { get; } = document;
        public DateTime Now { get; } = now;

        public BuildGrid Grid
        {
            get
            {
                if (_grid != null) return _grid;
                var hexes = WorldRegionBlob.ReadAllRegions(world).Select(r => r.Hex).ToHashSet();
                return _grid = BuildGrid.For(Region, hexes.Contains);
            }
        }

        public BuiltPiece? Find(int id) => Document.Pieces.FirstOrDefault(p => p.Id == id);

        /// <summary>The once-only gifts the player has had (<see cref="FirstStepsRules.IsMark"/>), with those this order gives.</summary>
        public HashSet<string> Marks { get; set; } = new();

        /// <summary>Chapter V's hold on BUILD (<see cref="RoadRules.BuildLock"/>), or null.</summary>
        public RoadRules.BuildLock? Lock { get; set; }

        /// <summary>Whether a faction's army musters against the land: the rest of the building goes on (bases B11b).</summary>
        public bool ArmyGathers { get; set; }

        /// <summary>What the holder's building-cost study takes off (<see cref="HallRules.CostDiscount"/>), and with the storehouse for mending.</summary>
        public double Discount { get; set; }
        public double MendDiscount { get; set; }
    }

    /// <summary>
    /// One order, from the region's state to the goods: under the realm's lock, so a capture or another order waits its turn,
    /// and all of it or nothing. <paramref name="change"/> works on the pieces and the bill, and returns why not.
    /// </summary>
    private Task<RegionBuildOutcome> OrderAsync(Guid gameInstanceId, string userId, string regionId, string name, Func<BuildSite, Bill, string?> change) =>
        RealmLock.RunAsync(_context, gameInstanceId, async realm =>
        {
            var world = await realm.LoadMapAsync();
            if (world == null) return Fail(RegionBuildError.WorldNotFound);
            // What trouble has got to the walls by now is judged by what stood then, and kept whether or not the order is refused: a
            // later replay must never see what this order builds, moves or mends (B8a). So it comes before anything is read.
            if (_tending != null) await _tending.SettleHeldAsync(realm, userId, world);
            var node = WorldRegionBlob.FindRegion(world, regionId);
            if (node == null) return Fail(RegionBuildError.RegionNotFound);

            var region = WorldRegionBlob.ReadRegion(node);
            bool fought = await FactionService.IsFoughtOverAsync(_context, gameInstanceId, regionId, Clock());
            if (BuildingRules.Closed(region, userId, fought, Clock()) is { } closed) return Fail(RegionBuildError.Refused, closed);

            var now = Clock();
            var row = await _context.RegionBuilds.FirstOrDefaultAsync(b => b.GameInstanceId == gameInstanceId && b.RegionId == regionId);
            var site = new BuildSite(region, world, row == null ? new RegionBuildDocument() : PiecesOn(region, row), now);
            var steps = _steps == null ? null : await _steps.ReadAsync(gameInstanceId, userId);
            var marks = MarksOf(steps);
            site.Marks = new HashSet<string>(marks, StringComparer.Ordinal);
            site.ArmyGathers = await FactionService.IsBesiegedAsync(_context, gameInstanceId, regionId);
            var everyRegion = WorldRegionBlob.ReadAllRegions(world);
            // From the map in hand (the trouble settled above may have changed it), with nothing written.
            site.Lock = _steps == null ? null : await RoadRecord.BuildLockAsync(_context, gameInstanceId, userId, steps, everyRegion);
            site.Discount = HallRules.CostDiscount(userId, everyRegion, now);
            site.MendDiscount = HallRules.MendDiscount(userId, everyRegion, region, now);
            string worksBefore = WorksWords(region.RegionId, site.Document.Pieces);
            string hallsBefore = HallsWords(site.Document.Pieces);
            int roomBefore = HallRules.BarracksRoom(userId, everyRegion, now);
            var roadBefore = RoadRules.BuildingSteps(site.Document.Pieces);
            var bill = new Bill();
            if (change(site, bill) is { } refusal) return Fail(RegionBuildError.Refused, refusal);
            var works = WorksRules.WorksOf(region.RegionId, site.Document.Pieces);
            bool worksChanged = WorksWords(region.RegionId, site.Document.Pieces) != worksBefore;
            var halls = HallRules.StampsOf(site.Document.Pieces);
            bool hallsChanged = HallsWords(site.Document.Pieces) != hallsBefore;
            if (bill.BarracksDown && _tavern != null)
            {
                // The map as it would be without them: this region's halls as the order leaves them.
                var without = everyRegion.Select(r => r.RegionId == region.RegionId ? region : r).ToList();
                region.Halls = halls.Count == 0 ? null : halls;
                int room = HallRules.BarracksRoom(userId, without, now);
                // One that makes no room now (still going up, or a sixth) is nobody's to miss, even over the limit.
                var standing = room < roomBefore ? await _tavern.RosterStandingAsync(gameInstanceId, userId) : null;
                if (standing != null && standing.Used > standing.Cap - (roomBefore - room))
                    return Fail(RegionBuildError.Refused, $"Your heroes need its room: you hold {standing.Used}, and without it there is room for {standing.Cap - (roomBefore - room)}.");
            }

            // What the workers have gathered so far is paid first, at the rates that stood: so a bill meets the real stock, and
            // a work moved, raised or taken down changes nothing already worked.
            // A study coming, going or changing (the workers' study) is paid up to now first, too (§8).
            if ((bill.Spent.Count > 0 || worksChanged || hallsChanged) && _hiring != null) await _hiring.SettlePlayerAsync(gameInstanceId, userId);
            if (bill.Gold > 0)
            {
                if (_gold == null) return Fail(RegionBuildError.Refused, "Works can't be founded here.");
                var paid = await _gold.SpendAsync(gameInstanceId, userId, bill.Gold, $"build {name} region={regionId}");
                if (!paid.Succeeded) return Fail(RegionBuildError.CannotAfford, paid.Message);
            }
            if (bill.Spent.Count > 0)
            {
                var paid = await _wallet.SpendAsync(gameInstanceId, userId, Goods(bill.Spent), $"build {name} region={regionId}");
                if (!paid.Succeeded)
                {
                    // All of it or none: the gold goes back.
                    if (bill.Gold > 0) await _gold!.CreditAsync(gameInstanceId, userId, bill.Gold, $"build {name} refused region={regionId}");
                    return Fail(RegionBuildError.CannotAfford, paid.Message);
                }
            }
            if (bill.Returned.Count > 0)
                await _wallet.GrantAsync(gameInstanceId, userId, Goods(bill.Returned), $"build {name} region={regionId}");
            if (bill.GoldReturned > 0 && _gold != null)
                await _gold.CreditAsync(gameInstanceId, userId, bill.GoldReturned, $"build {name} region={regionId}");

            if (row == null)
            {
                row = new RegionBuild { GameInstanceId = gameInstanceId, RegionId = regionId, CreatedAt = now };
                _context.RegionBuilds.Add(row);
            }
            row.OwnerUserId = userId;
            row.RegionSeed = region.Seed;
            row.Document = site.Document.Write();
            row.UpdatedAt = now;

            int built = DefenceRules.Built(site.Document.Pieces, region.Tier, now);
            int toughened = DefenceRules.Toughened(site.Document.Pieces, region.Tier, now);
            bool changed = built != region.Built || toughened != region.Toughened || worksChanged || hallsChanged;
            // A change not shown yet stays due.
            if (changed) row.ShowAt = now;
            else if (row.ShowAt == null || row.ShowAt > now) row.ShowAt = BuildingRules.NextDone(site.Document.Pieces, now);

            // The free works' marks are saved with the order, never after it: a lost write would hand them out again.
            foreach (var mark in bill.FreeMarks) await MarkAsync(gameInstanceId, userId, mark);
            // So is the long road's word for what stands here: taken down or lost, it was built. After the spends, whose retry would
            // read the row again and lose it; with what stood before, for a base older than these steps. One of each work spread over
            // several regions counts too, from the map as this order leaves it.
            var road = roadBefore.Union(RoadRules.BuildingSteps(site.Document.Pieces)).ToList();
            if (worksChanged && !road.Contains(RoadRules.Found))
            {
                // everyRegion is this order's own read of the map, never written back.
                if (everyRegion.FirstOrDefault(r => r.RegionId == region.RegionId) is { } here) here.Works = works.Count == 0 ? null : works;
                if (RoadRules.HasFounded(userId, everyRegion)) road.Add(RoadRules.Found);
            }
            if (road.Count > 0) await RoadRecord.NoteAsync(_context, gameInstanceId, userId, road.ToArray());

            if (changed)
            {
                WorldRegionBlob.SetBuilt(node, built, toughened);
                WorldRegionBlob.SetWorks(node, works);
                WorldRegionBlob.SetHalls(node, halls);
                region.Built = built;
                region.Toughened = toughened;
                region.Works = works.Count == 0 ? null : works;
                region.Halls = halls.Count == 0 ? null : halls;
                await realm.SaveMapAsync(hub: null);
            }
            else await _context.SaveChangesAsync();

            if (worksChanged && _hiring != null)
            {
                // Workers at a work taken down go home; the rest are rated for where their work stands now.
                await _hiring.SettlePlayerAsync(gameInstanceId, userId);
                await _hiring.RerateAsync(gameInstanceId, works.Select(w => w.Id));
                // The first work of each trade ever founded brings its worker (only the first farm, under the old gifts), in place of
                // the one reclaiming gave (§5.1). A gift arrives whatever the beds; its mark is saved with it, under the realm's lock.
                bool gifted = false;
                foreach (var (trade, piece) in bill.Founded)
                {
                    if (!FirstStepsRules.FreeWorkerDue(trade, marks)) continue;
                    // The mark first, so the grant's own save writes it with the worker: never a worker without its mark.
                    var mark = FirstStepsRules.FreeWorkerMark(trade, marks);
                    await MarkAsync(gameInstanceId, userId, mark);
                    marks.Add(mark);
                    await _hiring.GrantFreeWorkerAsync(gameInstanceId, userId, region, WorksRules.SiteIdOf(region.RegionId, piece));
                    gifted = true;
                }
                if (gifted) await _context.SaveChangesAsync();
                // Idle workers walk to a new work of their trade (goods flow). After the free workers, who take no account of places.
                await _hiring.SendIdleAsync(gameInstanceId, userId);
            }

            _sessionLog.Log($"BUILD-{name}", $"user={userId} realm={gameInstanceId} region={regionId} pieces={site.Document.Pieces.Count} built={built} " +
                $"spent={Words(bill.Spent)} returned={Words(bill.Returned)}");
            return Done(region, site.Document.Pieces, now, holder: true, bill);
        });

    /// <summary>
    /// The once-only gifts a player has had (<see cref="FirstStepsRules.IsMark"/>). Without the steps service every one reads as given,
    /// so nothing is handed out by a server that can't keep the marks.
    /// </summary>
    private HashSet<string> MarksOf(FirstStepsProgress? steps) =>
        _steps == null ? FirstStepsRules.AllGiftMarks.ToHashSet(StringComparer.Ordinal)
        : (steps?.DoneSteps ?? Array.Empty<string>()).Where(FirstStepsRules.IsMark).ToHashSet(StringComparer.Ordinal);
    /// <summary>
    /// Adds a once-only gift's mark to the player's steps (<see cref="FirstStepsRules.IsMark"/>), saved with whatever the caller
    /// saves next. Unlike <see cref="FirstStepsService.RecordAsync"/> it never lets one go: a lost mark would give the gift again.
    /// </summary>
    private async Task MarkAsync(Guid gameInstanceId, string userId, string mark)
    {
        var progress = await RoadRecord.RowAsync(_context, gameInstanceId, userId);
        if (progress.DoneSteps.Contains(mark)) return;
        progress.Done = string.Join(',', progress.DoneSteps.Append(mark).Distinct());
        progress.UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>The halls as the map carries them, in one line to compare.</summary>
    private static string HallsWords(IEnumerable<BuiltPiece> pieces) =>
        string.Join(";", HallRules.StampsOf(pieces).Select(h => $"{(int)h.Kind},{(int)h.Subject},{h.Focus},{h.Level},{h.LevelFromUtcTicks},{h.BrokenAtUtcTicks}"));


    /// <summary>The works as the map carries them, in one line to compare.</summary>
    private static string WorksWords(string regionId, IEnumerable<BuiltPiece> pieces) =>
        string.Join(";", WorksRules.WorksOf(regionId, pieces).Select(w => $"{w.Id},{w.X},{w.Y},{w.Level},{w.LevelFromUtcTicks},{w.BrokenAtUtcTicks}"));

    private static List<MaterialGrant> Goods(Dictionary<string, int> bill) =>
        bill.Select(b => new MaterialGrant { MaterialName = b.Key, Quantity = b.Value }).ToList();

    private static string Words(Dictionary<string, int> bill) => string.Join(",", bill.Select(b => $"{b.Key}:{b.Value}"));

    private static RegionBuildOutcome Fail(RegionBuildError error, string? message = null) => new(error, Message: message ?? error switch
    {
        RegionBuildError.WorldNotFound => "World view data not found.",
        _ => "Region not found in this world."
    });

    private static RegionBuildOutcome Done(WorldRegionData region, IEnumerable<BuiltPiece> pieces, DateTime now, bool holder, Bill? bill = null)
    {
        // Others see no traps, and no hall before it is up (it would read as standing: they are told nothing of raising).
        var seen = pieces.Where(p => holder || (BuildingRules.Of(p.Kind)?.IsTrap != true && !BuildingRules.IsGoingUp(p, now))).Select(p =>
        {
            bool raising = holder && BuildingRules.IsRaising(p, now);
            return new BuiltPieceView(holder ? p.Id : 0, p.Kind, p.X, p.Y, p.Turned, BuildingRules.LevelAt(p, now), p.IsBroken,
                raising ? p.Level : 0, raising ? new DateTime(p.LevelFromUtcTicks, DateTimeKind.Utc) : null, holder ? p.Paid : null,
                p.Subject, p.Focus);
        });
        // The same for its halls. (The map everybody reads carries their stamps whole, as it does the works': §5.)
        var halls = HallRules.StampsOf(pieces);
        if (!holder)
        {
            halls.RemoveAll(h => HallRules.LevelAt(h, now) == 0);
            foreach (var hall in halls)
            {
                hall.Level = HallRules.LevelAt(hall, now);
                hall.LevelFromUtcTicks = 0;
            }
        }
        return new RegionBuildOutcome(RegionBuildError.None, new RegionBaseResponse(region.RegionId, BuildingRules.KeepLevelOf(region),
            region.Built, seen.ToList(), bill?.Spent ?? new(), bill?.Returned ?? new(), (region.Works ?? new()).Select(FoundedWorkView.Of).ToList(),
            bill?.Gold ?? 0, bill?.GoldReturned ?? 0, halls.Select(HallStampView.Of).ToList(), region.Toughened));
    }

    // -----------------------------------------------------------------
    // The sweep
    // -----------------------------------------------------------------

    /// <summary>
    /// Shows every realm the ratings that changed since it was last told, by an order or by a raise being done. Runs before
    /// the sieges' sweep, which freezes a region's hold. Returns how many regions were shown.
    /// </summary>
    public async Task<int> ShowAllDueAsync(ILogger? logger = null)
    {
        var now = Clock();
        var realms = await _context.RegionBuilds.Where(b => b.ShowAt <= now && b.GameInstance.DeletedAt == null).Select(b => b.GameInstanceId).Distinct().ToListAsync();
        int total = 0;
        foreach (var id in realms)
        {
            // One realm failing (its season closed under this sweep, say) does not stop the rest.
            try { total += await RealmLock.RunAsync(_context, id, ShowDueAsync); }
            catch (Exception ex)
            {
                logger?.LogError(ex, "The buildings sweep failed in realm {Realm}.", id);
                _context.ChangeTracker.Clear();
            }
        }
        return total;
    }

    private async Task<int> ShowDueAsync(RealmLock realm)
    {
        var now = Clock();
        var due = await _context.RegionBuilds.Where(b => b.GameInstanceId == realm.Realm && b.ShowAt <= now).ToListAsync();
        if (due.Count == 0) return 0;
        var world = await realm.LoadMapAsync();
        foreach (var row in due)
        {
            row.ShowAt = null;
            if (WorldRegionBlob.FindRegion(world, row.RegionId) is not { } node) continue;
            row.ShowAt = BuildingRules.NextDone(Rate(node, row, now), now);
        }
        if (world != null) await realm.SaveMapAsync(_hub);
        else await _context.SaveChangesAsync();
        return due.Count;
    }

    /// <summary>Writes what stands in a region down as its rating, and returns the pieces.</summary>
    private static List<BuiltPiece> Rate(JsonNode node, RegionBuild row, DateTime now)
    {
        var region = WorldRegionBlob.ReadRegion(node);
        var pieces = PiecesOn(region, row).Pieces;
        WorldRegionBlob.SetBuilt(node, DefenceRules.Built(pieces, region.Tier, now), DefenceRules.Toughened(pieces, region.Tier, now));
        return pieces;
    }

    /// <summary>
    /// Puts the ratings the sweep has not got to yet on a map just read (<see cref="RealmMap.LoadMapAsync"/>): a siege may
    /// freeze a hold in that minute, for good. The rows stay due, so the realm is still shown.
    /// </summary>
    public static async Task BringUpToDateAsync(ApplicationDbContext context, Guid realm, JsonNode world)
    {
        if (!WorldRegionBlob.IsBasesWorld(world)) return;
        var now = DateTime.UtcNow;
        foreach (var row in await context.RegionBuilds.AsNoTracking().Where(b => b.GameInstanceId == realm && b.ShowAt <= now).ToListAsync())
            if (WorldRegionBlob.FindRegion(world, row.RegionId) is { } node) Rate(node, row, now);
    }

    // -----------------------------------------------------------------
    // Where buildings end
    // -----------------------------------------------------------------

    /// <summary>
    /// The land has a new holder, or none (<see cref="LandEndings"/>): what was built there is gone, whoever took it, and they build
    /// their own (D14, Mike 2026-12-18). What the loser is owed for it (B10b) must be read before this. Saves nothing itself.
    /// </summary>
    public static async Task ChangeHandsAsync(ApplicationDbContext context, Guid realm, JsonNode world, IReadOnlyCollection<string> regionIds)
    {
        if (regionIds.Count == 0) return;
        context.RegionBuilds.RemoveRange(await context.RegionBuilds.Where(b => b.GameInstanceId == realm && regionIds.Contains(b.RegionId)).ToListAsync());
        foreach (var regionId in regionIds)
        {
            if (WorldRegionBlob.FindRegion(world, regionId) is not { } node) continue;
            WorldRegionBlob.SetBuilt(node, 0, 0);
            WorldRegionBlob.SetWorks(node, null);
            WorldRegionBlob.SetHalls(node, null);
        }
    }

    /// <summary>The realm's map starts over: what stood on the old one goes with it.</summary>
    public static async Task ResetRealmAsync(ApplicationDbContext context, Guid realmId) =>
        context.RegionBuilds.RemoveRange(await context.RegionBuilds.Where(b => b.GameInstanceId == realmId).ToListAsync());
}
