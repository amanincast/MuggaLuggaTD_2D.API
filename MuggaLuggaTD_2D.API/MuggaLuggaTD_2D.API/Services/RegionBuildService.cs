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
    public const int CurrentVersion = 1;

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

    public string Write() => JsonSerializer.Serialize(this, Json);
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

    /// <summary>Overridable so tests can move time.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    public RegionBuildService(ApplicationDbContext context, MaterialWalletService wallet, IHubContext<GameHub> hub,
        ISessionLog sessionLog, HiringService? hiring = null)
    {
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
        var pieces = row == null ? new List<BuiltPiece>() : PiecesOn(region, row, now).Pieces;
        return Done(region, pieces, now, region.IsOwnedByPlayer(userId));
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
    /// was built on other land is nothing, and what another player held was captured.
    /// </summary>
    private static RegionBuildDocument PiecesOn(WorldRegionData region, RegionBuild row, DateTime now)
    {
        if (row.RegionSeed != region.Seed || string.IsNullOrEmpty(region.OwnerUserId)) return new RegionBuildDocument();
        var document = RegionBuildDocument.Read(row.Document);
        if (row.OwnerUserId != region.OwnerUserId) BuildingRules.ChangeHands(document.Pieces, now);
        return document;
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
                bool turned = place.Turned && BuildingRules.Of(place.Kind)!.IsGate;
                if (BuildingRules.Refuses(site.Grid, standing, place.Kind, place.X, place.Y, turned, out var givesWay) is { } refusal) return refusal;

                foreach (var old in givesWay)
                {
                    foreach (var square in BuildingRules.SquaresOf(old)) standing.Remove(square);
                    pieces.Remove(old);
                    // Taken down for it, so it gives back what taking down does, and nothing while a horde gathers.
                    if (!BuildingRules.HoldsWhatStands(site.Region)) BuildingRules.Add(order.Returned, BuildingRules.Returned(old));
                }
                var price = BuildingRules.PriceOf(place.Kind);
                var piece = new BuiltPiece
                {
                    Id = site.Document.NextId++, Kind = place.Kind, X = place.X, Y = place.Y, Turned = turned,
                    PlacedAtUtcTicks = site.Now.Ticks, Paid = price
                };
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
            if (BuildingRules.RaiseRefuses(piece, site.Now) is { } refusal) return refusal;
            piece.Level = BuildingRules.LevelAt(piece, site.Now) + 1;
            piece.LevelFromUtcTicks = (site.Now + BuildingRules.TimeToRaise(piece.Level)).Ticks;
            var cost = BuildingRules.CostToRaise(piece.Kind, piece.Level);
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
                BuildingRules.Add(order.Spent, BuildingRules.CostToMend(piece, site.Now));
                piece.BrokenAtUtcTicks = 0;
            }
            return null;
        });

    /// <summary>Takes pieces down for half of what was really paid for them.</summary>
    public Task<RegionBuildOutcome> TakeDownAsync(Guid gameInstanceId, string userId, string regionId, IReadOnlyCollection<int>? pieceIds) =>
        pieceIds?.Count > BuildingRules.MostPieces ? Refused(TooMany)
        : OrderAsync(gameInstanceId, userId, regionId, "TAKEDOWN", (site, order) =>
        {
            if (BuildingRules.HoldsWhatStands(site.Region)) return "Nothing is taken down while a horde gathers.";
            var ids = (pieceIds ?? Array.Empty<int>()).ToHashSet();
            var going = site.Document.Pieces.Where(p => ids.Contains(p.Id)).ToList();
            if (ids.Count == 0 || going.Count < ids.Count) return Gone;
            foreach (var piece in going) BuildingRules.Add(order.Returned, BuildingRules.Returned(piece));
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
            var node = WorldRegionBlob.FindRegion(world, regionId);
            if (node == null) return Fail(RegionBuildError.RegionNotFound);

            var region = WorldRegionBlob.ReadRegion(node);
            bool besieged = await FactionService.IsBesiegedAsync(_context, gameInstanceId, regionId);
            if (BuildingRules.Closed(region, userId, besieged) is { } closed) return Fail(RegionBuildError.Refused, closed);

            var now = Clock();
            var row = await _context.RegionBuilds.FirstOrDefaultAsync(b => b.GameInstanceId == gameInstanceId && b.RegionId == regionId);
            var site = new BuildSite(region, world, row == null ? new RegionBuildDocument() : PiecesOn(region, row, now), now);
            var bill = new Bill();
            if (change(site, bill) is { } refusal) return Fail(RegionBuildError.Refused, refusal);

            if (bill.Spent.Count > 0)
            {
                // Goods the workers have gathered so far are paid first, so the bill meets the real stock.
                if (_hiring != null) await _hiring.SettlePlayerAsync(gameInstanceId, userId);
                var paid = await _wallet.SpendAsync(gameInstanceId, userId, Goods(bill.Spent), $"build {name} region={regionId}");
                if (!paid.Succeeded) return Fail(RegionBuildError.CannotAfford, paid.Message);
            }
            if (bill.Returned.Count > 0)
                await _wallet.GrantAsync(gameInstanceId, userId, Goods(bill.Returned), $"build {name} region={regionId}");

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
            bool changed = built != region.Built;
            // A change not shown yet stays due.
            if (changed) row.ShowAt = now;
            else if (row.ShowAt == null || row.ShowAt > now) row.ShowAt = BuildingRules.NextDone(site.Document.Pieces, now);

            if (changed)
            {
                WorldRegionBlob.SetBuilt(node, built);
                region.Built = built;
                await realm.SaveMapAsync(hub: null);
            }
            else await _context.SaveChangesAsync();

            _sessionLog.Log($"BUILD-{name}", $"user={userId} realm={gameInstanceId} region={regionId} pieces={site.Document.Pieces.Count} built={built} " +
                $"spent={Words(bill.Spent)} returned={Words(bill.Returned)}");
            return Done(region, site.Document.Pieces, now, holder: true, bill);
        });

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
        var seen = pieces.Where(p => holder || BuildingRules.Of(p.Kind)?.IsTrap != true).Select(p =>
        {
            bool raising = holder && BuildingRules.IsRaising(p, now);
            return new BuiltPieceView(holder ? p.Id : 0, p.Kind, p.X, p.Y, p.Turned, BuildingRules.LevelAt(p, now), p.IsBroken,
                raising ? p.Level : 0, raising ? new DateTime(p.LevelFromUtcTicks, DateTimeKind.Utc) : null, holder ? p.Paid : null);
        });
        return new RegionBuildOutcome(RegionBuildError.None, new RegionBaseResponse(region.RegionId, BuildingRules.KeepLevelOf(region),
            region.Built, seen.ToList(), bill?.Spent ?? new(), bill?.Returned ?? new()));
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
        var pieces = PiecesOn(region, row, now).Pieces;
        WorldRegionBlob.SetBuilt(node, DefenceRules.Built(pieces, region.Tier, now));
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
    /// The land has a new holder, or none (<see cref="LandEndings"/>). A player who took it has it as it stands (D14), though
    /// nobody paid for it any more; with a faction or the wild it is gone. What the loser is owed for it (B10b) must be read
    /// before this. Saves nothing itself.
    /// </summary>
    public static async Task ChangeHandsAsync(ApplicationDbContext context, Guid realm, JsonNode world, IReadOnlyCollection<string> regionIds)
    {
        if (regionIds.Count == 0) return;
        var now = DateTime.UtcNow;
        var rows = await context.RegionBuilds.Where(b => b.GameInstanceId == realm && regionIds.Contains(b.RegionId)).ToListAsync();
        foreach (var row in rows)
        {
            if (WorldRegionBlob.FindRegion(world, row.RegionId) is not { } node) continue;
            var region = WorldRegionBlob.ReadRegion(node);
            if (region.Ownership != LocationOwnership.Player || string.IsNullOrEmpty(region.OwnerUserId))
            {
                context.RegionBuilds.Remove(row);
                WorldRegionBlob.SetBuilt(node, 0);
                continue;
            }
            var document = PiecesOn(region, row, now);
            row.Document = document.Write();
            row.OwnerUserId = region.OwnerUserId;
            row.RegionSeed = region.Seed;
            row.ShowAt = null;
            row.UpdatedAt = now;
            WorldRegionBlob.SetBuilt(node, DefenceRules.Built(document.Pieces, region.Tier, now));
        }
    }

    /// <summary>The realm's map starts over: what stood on the old one goes with it.</summary>
    public static async Task ResetRealmAsync(ApplicationDbContext context, Guid realmId) =>
        context.RegionBuilds.RemoveRange(await context.RegionBuilds.Where(b => b.GameInstanceId == realmId).ToListAsync());
}
