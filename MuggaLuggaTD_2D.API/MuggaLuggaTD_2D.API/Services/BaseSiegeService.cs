using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>What a siege call came to: a value, or why not in words ready to show.</summary>
public sealed record SiegeAnswer<T>(T? Value, int Status = 200, string? Message = null) where T : class
{
    public bool Ok => Status == 200;
    public static SiegeAnswer<T> No(string message) => new(null, 409, message);
    public static SiegeAnswer<T> NotFound(string message) => new(null, 404, message);
}

/// <summary>What a siege's fight stands on, kept as it was when it began: nothing done to the land, its guard or a study since then changes it.</summary>
public sealed class FrozenBase
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    /// <summary>The whole pieces that fight, as the land's row had them, without what was paid for them.</summary>
    public List<BuiltPiece> Pieces { get; set; } = new();
    public int KeepLevel { get; set; } = 1;
    public int Level { get; set; } = 1;
    public int StrengthPercent { get; set; }
    public RegionSide Side { get; set; }
    public string? GuardName { get; set; }
    public List<CoopFighterDto> Guards { get; set; } = new();
    public int SoldierCount { get; set; }
    public double SoldierStrength { get; set; }
    public bool SoldierCaptain { get; set; }

    /// <summary>What the attacker's own studies lend them.</summary>
    public RunStudies? Studies { get; set; }

    // As the saves are kept: a hero's save is Newtonsoft's to write.
    public string Write() => Newtonsoft.Json.JsonConvert.SerializeObject(this);

    /// <summary>Reads it back; one of a version this server doesn't know is empty.</summary>
    public static FrozenBase Read(string json) =>
        Newtonsoft.Json.JsonConvert.DeserializeObject<FrozenBase>(json) is { Version: CurrentVersion } frozen ? frozen : new FrozenBase();
}

/// <summary>
/// Sieges between players in a bases realm (bases B10a, <see cref="BaseSiegeRules"/>): priced, begun, frozen, claimed and let lapse. The attacker's
/// game fights it and says how it went; the server decides everything it may cost either side. Every change is made under the realm's lock, with
/// the defender's land settled first, so it is judged as it stands now.
///
/// <para><b>The lock commits whatever returns</b>, a refusal too: so settling writes rows and map together, and nothing is spent until
/// everything else has been asked.</para>
/// </summary>
public class BaseSiegeService
{
    /// <summary>Told to the realm when a siege begins or ends: ask for the list again.</summary>
    public const string ChangedEvent = "BaseSiegesChanged";

    private readonly ApplicationDbContext _context;
    private readonly IGameContentProvider _content;
    private readonly MaterialWalletService _wallet;
    private readonly GoldService _gold;
    private readonly HiringService _hiring;
    private readonly RegionTendingService _tending;
    private readonly LetterService _letters;
    private readonly IHubContext<GameHub> _hub;
    private readonly ISessionLog _sessionLog;
    private readonly ILogger<BaseSiegeService> _logger;
    private readonly RealmPresence? _presence;
    private readonly BaseSiegeEndings _endings;

    /// <summary>Overridable so tests can move time.</summary>
    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    public BaseSiegeService(ApplicationDbContext context, IGameContentProvider content, MaterialWalletService wallet, GoldService gold,
        HiringService hiring, RegionTendingService tending, LetterService letters, IHubContext<GameHub> hub, ISessionLog sessionLog,
        ILogger<BaseSiegeService> logger, BaseSiegeEndings endings, RealmPresence? presence = null)
    {
        _endings = endings;
        _context = context;
        _content = content;
        _wallet = wallet;
        _gold = gold;
        _hiring = hiring;
        _tending = tending;
        _letters = letters;
        _hub = hub;
        _sessionLog = sessionLog;
        _logger = logger;
        _presence = presence;
    }

    // -----------------------------------------------------------------
    // Reading
    // -----------------------------------------------------------------

    /// <summary>The sieges being fought and the shields that stand, for everyone. What was frozen is never read for it.</summary>
    public async Task<BaseSiegesDto> ListAsync(Guid gameInstanceId)
    {
        var now = Clock();
        int season = await _context.GameInstances.Where(g => g.Id == gameInstanceId).Select(g => g.SeasonNumber).FirstOrDefaultAsync();
        var live = await (from s in _context.BaseSieges
                where s.GameInstanceId == gameInstanceId && s.SeasonNumber == season && s.State == BaseSiegeState.Live && s.HoldEndsAt > now
                join u in _context.Users on s.AttackerUserId equals u.Id into named
                from u in named.DefaultIfEmpty()
                orderby s.BeganAt
                select new LiveBaseSiegeDto(s.Id, s.RegionId, s.AttackerUserId, u == null ? null : u.DisplayName ?? u.UserName, s.DefenderUserId, s.BeganAt, s.HoldEndsAt))
            .ToListAsync();
        var shields = await _context.BaseSieges
            .Where(s => s.GameInstanceId == gameInstanceId && s.SeasonNumber == season && s.ShieldUntil != null && s.ShieldUntil > now)
            .Select(s => new { s.RegionId, s.RegionSeed, s.DefenderUserId, s.ShieldUntil }).ToListAsync();
        if (shields.Count == 0) return new BaseSiegesDto(live, new List<ShieldedRegionDto>());

        // A shield is its holder's: one who has lost the land since took it with them.
        var map = await _context.WorldViewGameData.AsNoTracking().Where(w => w.GameInstanceId == gameInstanceId).Select(w => w.GameData).FirstOrDefaultAsync();
        var owners = map == null ? new Dictionary<string, (string? Owner, int Seed)>()
            : WorldRegionBlob.ReadAllRegions(JsonNode.Parse(map)).ToDictionary(r => r.RegionId, r => (LandHolder.Of(r), r.Seed));
        return new BaseSiegesDto(live, shields.Where(s => owners.GetValueOrDefault(s.RegionId) == (s.DefenderUserId, s.RegionSeed))
            .GroupBy(s => s.RegionId).Select(g => new ShieldedRegionDto(g.Key, g.Max(s => s.ShieldUntil!.Value))).ToList());
    }

    /// <summary>What a siege of this land with this company would come to, asked as <see cref="BeginAsync"/> asks it.</summary>
    public Task<SiegeAnswer<BaseSiegeQuoteDto>> QuoteAsync(Guid gameInstanceId, string userId, string regionId, Guid companyId) =>
        RealmLock.RunAsync(_context, gameInstanceId, async realm =>
        {
            var weighed = await WeighAsync(realm, userId, regionId, companyId);
            if (weighed == null) return SiegeAnswer<BaseSiegeQuoteDto>.NotFound("There is no such land in this realm.");
            return new SiegeAnswer<BaseSiegeQuoteDto>(new BaseSiegeQuoteDto(regionId, weighed.Refusal, weighed.Strength,
                weighed.Strength == 0 ? 0 : RegionHoldCalculator.SiegeGate(weighed.Strength), Math.Floor(weighed.Power), weighed.Gold,
                weighed.Goods.Select(g => new SiegeGoodDto(g.Key, g.Value)).ToList(), weighed.Side, weighed.Resting));
        });

    /// <summary>A siege as it would begin now: everything asked but whether it can be paid for.</summary>
    private sealed class Weighed
    {
        public string? Refusal;
        public JsonNode World = null!;
        public int Season;
        public WorldRegionData Land = null!;
        public List<WorldRegionData> Regions = new();
        public List<BuiltPiece> Pieces = new();
        public PlayerParty? Company;
        public List<string> Heroes = new();
        public List<RestingHeroDto> Resting = new();
        public long Strength, Gold;
        public double Power;
        public Dictionary<string, int> Goods = new();
        public RegionSide? Side;
    }

    private async Task<Weighed?> WeighAsync(RealmLock realm, string userId, string regionId, Guid companyId)
    {
        var world = await realm.LoadMapAsync();
        var instance = await _context.GameInstances.FirstOrDefaultAsync(g => g.Id == realm.Realm);
        if (world == null || instance == null || WorldRegionBlob.FindRegion(world, regionId) is not { } node) return null;

        await LapseDueAsync(realm, world);
        string? holder = WorldRegionBlob.ReadRegion(node).OwnerUserId;
        if (!string.IsNullOrEmpty(holder) && holder != userId) await _tending.SettleHeldAsync(realm, holder, world);

        var now = Clock();
        var regions = WorldRegionBlob.ReadAllRegions(world).ToList();
        var land = regions.First(r => r.RegionId == regionId);
        var weighed = new Weighed { World = world, Season = instance.SeasonNumber, Land = land, Regions = regions };
        weighed.Refusal = BaseSiegeRules.WhyNotLand(land, userId, regions, await LastShieldAsync(_context, realm.Realm, instance.SeasonNumber, land), now, instance.SeasonEndsAt)
                          ?? await WhyNotNowAsync(realm.Realm, instance.SeasonNumber, userId, land, regions, now);
        // Only land that could be besieged tells its strength: it says how strong another player's company is.
        if (weighed.Refusal != null) return weighed;

        var row = await _context.RegionBuilds.AsNoTracking().FirstOrDefaultAsync(b => b.GameInstanceId == realm.Realm && b.RegionId == regionId);
        if (FactionBaseRules.Stands(land)) weighed.Pieces = FactionBaseRules.PiecesOf(land, regions).ToList();
        else if (row != null) weighed.Pieces = RegionBuildService.PiecesOn(land, row).Pieces;
        double guard = await MarchingArmy.GuardPowerAsync(_context, _content, _logger, realm.Realm, land, world) ?? 0;
        weighed.Strength = BaseSiegeRules.Strength(land, regions, guard, now);
        weighed.Gold = BaseSiegeRules.GoldFor(land.Tier);
        weighed.Goods = BaseSiegeRules.GoodsFor(land, weighed.Pieces);
        weighed.Refusal = await WhyNotCompanyAsync(realm.Realm, userId, companyId, weighed, now);
        return weighed;
    }

    /// <summary>What only the tables know of the land and the player: a siege already, and the one region in eight hours.</summary>
    private async Task<string?> WhyNotNowAsync(Guid realm, int season, string userId, WorldRegionData land, List<WorldRegionData> regions, DateTime now)
    {
        if (await _context.BaseSieges.AnyAsync(s => s.GameInstanceId == realm && s.SeasonNumber == season && s.State == BaseSiegeState.Live && s.AttackerUserId == userId))
            return "You are besieging already. One siege at a time.";
        if (await FactionService.IsBesiegedAsync(_context, realm, land.RegionId)) return "This land is under siege already.";
        // A faction is never away.
        if (!LandHolder.IsPlayer(LandHolder.Of(land))) return null;
        return await IsSparedAsync(_context, _presence, realm, season, land.OwnerUserId!, regions, now)
            ? "Its holder is away, and other land of theirs is under siege or was lost to one. An absent player loses one region in 8 hours at most." : null;
    }

    /// <summary>
    /// Whether a player is away and has lost a region to a siege in the last hours, or is losing one: nobody takes another meanwhile, a player or a
    /// faction. A faction's army that only musters doesn't count: it has taken nothing yet, and would keep everyone else off.
    /// </summary>
    internal static async Task<bool> IsSparedAsync(ApplicationDbContext context, RealmPresence? presence, Guid realm, int season, string holder,
        IReadOnlyCollection<WorldRegionData> regions, DateTime now)
    {
        // One being fought counts: two who begin together must not take two from a player who sleeps.
        var since = now - BaseSiegeRules.OneRegionIn;
        var lately = await context.BaseSieges.Where(s => s.GameInstanceId == realm && s.SeasonNumber == season && s.DefenderUserId == holder
            && (s.State == BaseSiegeState.Live || (s.State == BaseSiegeState.Won && s.ResolvedAt > since)))
            .Select(s => new { s.State, s.RegionId }).ToListAsync();
        // A win counts for the land it took: one that left it with its holder would let a friend keep everyone else off.
        bool Lost(string regionId) => !regions.Any(r => r.RegionId == regionId && r.IsOwnedByPlayer(holder));
        bool hit = lately.Any(s => s.State == BaseSiegeState.Live || Lost(s.RegionId)) ||
                   (await context.FactionSieges.Where(s => s.GameInstanceId == realm && s.SeasonNumber == season && s.DefenderUserId == holder
                       && s.State == SiegeState.Won && s.ResolvedAt > since).Select(s => s.RegionId).ToListAsync()).Any(Lost);
        return hit && !await IsOnlineAsync(context, presence, realm, holder, now);
    }

    /// <summary>Whether a player is here: a line open to the realm, or heard from in the last few minutes.</summary>
    private static async Task<bool> IsOnlineAsync(ApplicationDbContext context, RealmPresence? presence, Guid realm, string userId, DateTime now)
    {
        if (presence?.ConnectionsOf(realm, userId) > 0) return true;
        var seen = await context.KingdomTendings.AsNoTracking().Where(k => k.GameInstanceId == realm && k.UserId == userId).Select(k => k.LastSeenAt).FirstOrDefaultAsync();
        return seen + TroubleRules.OnlineFor > now;
    }

    private async Task<string?> WhyNotCompanyAsync(Guid realm, string userId, Guid companyId, Weighed weighed, DateTime now)
    {
        // Their rows are held, so a march that set out is seen.
        await AutoFightService.HoldCompaniesAsync(_context, realm, userId);
        PlayerParty? company = null;
        foreach (var from in BaseSiegeRules.StartsFrom(weighed.Land, userId, weighed.Regions))
        {
            company = await PartyService.CompanyInRegionAsync(_context, realm, userId, companyId, from.RegionId);
            if (company == null) continue;
            weighed.Side = BaseSiegeRules.SideOf(weighed.Land, from);
            break;
        }
        if (company == null) return "The company that goes has to be at rest in land of yours that touches this, and led by you.";
        weighed.Company = company;
        var heroes = weighed.Heroes = MarchingArmy.ReadIds(company.CharacterIdsJson).Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();

        weighed.Resting = (await _context.BaseSiegeHeroes.AsNoTracking()
                .Where(h => h.GameInstanceId == realm && h.UserId == userId && heroes.Contains(h.HeroId) && h.RestsUntil > now)
                .Select(h => new { h.HeroId, h.RestsUntil }).ToListAsync())
            .Select(h => new RestingHeroDto(h.HeroId, h.RestsUntil)).ToList();

        if (await PartyService.WhyCannotFightAsync(_context, _logger, weighed.World, realm, userId, heroes) is { } unavailable) return unavailable;
        var muster = await MarchingArmy.MusterAsync(_context, _content, _logger, realm, userId, weighed.World, heroes);
        weighed.Power = muster.Power;
        if (weighed.Resting.Count > 0)
        {
            var last = weighed.Resting.OrderByDescending(r => r.Until).First();
            string name = muster.Save?.Characters?.FirstOrDefault(c => c?.Id == last.HeroId)?.CharacterName ?? "A hero";
            return $"{name} has besieged lately, and can again in {BaseSiegeRules.InWords(last.Until - now)}.";
        }
        return BaseSiegeRules.WhyTooWeak(weighed.Power, weighed.Strength);
    }

    // -----------------------------------------------------------------
    // Begun
    // -----------------------------------------------------------------

    /// <summary>Begins a siege: everything asked again, paid for, and the base frozen as the fight will stand it.</summary>
    public Task<SiegeAnswer<BaseSiegeRunDto>> BeginAsync(Guid gameInstanceId, string userId, BaseSiegeBeginRequest request)
    {
        if (!string.Equals(request.SharedContractVersion, SharedContract.Version, StringComparison.Ordinal))
            return Task.FromResult(SiegeAnswer<BaseSiegeRunDto>.No(
                $"Client gameplay rules v{request.SharedContractVersion} do not match the server's v{SharedContract.Version}. Update the game to lay a siege."));
        if (string.IsNullOrWhiteSpace(request.RequestId) || request.RequestId.Length > 64)
            return Task.FromResult(SiegeAnswer<BaseSiegeRunDto>.No("That siege was not asked for properly."));

        return RealmLock.RunAsync(_context, gameInstanceId, async realm =>
        {
            // Before anything else is asked: a begin sent again would be refused by its own siege.
            var before = await _context.BaseSieges.FirstOrDefaultAsync(s =>
                s.GameInstanceId == gameInstanceId && s.AttackerUserId == userId && s.RequestId == request.RequestId);
            if (before != null)
                return before.State == BaseSiegeState.Live && Clock() - before.BeganAt < BaseSiegeRules.SameBegin
                    ? new SiegeAnswer<BaseSiegeRunDto>(await RunOfAsync(before))
                    : SiegeAnswer<BaseSiegeRunDto>.No("That siege has begun already, and is fought only once.");

            var weighed = await WeighAsync(realm, userId, request.RegionId, request.CompanyId);
            if (weighed == null) return SiegeAnswer<BaseSiegeRunDto>.NotFound("There is no such land in this realm.");
            if (weighed.Refusal != null) return SiegeAnswer<BaseSiegeRunDto>.No(weighed.Refusal);
            var land = weighed.Land;

            // What the workers have gathered so far is theirs to spend. Gold first: refused its goods, it goes back.
            await _hiring.SettlePlayerAsync(gameInstanceId, userId);
            string why = $"siege region={land.RegionId} strength={weighed.Strength}";
            var paid = await _gold.SpendAsync(gameInstanceId, userId, weighed.Gold, why);
            if (!paid.Succeeded) return SiegeAnswer<BaseSiegeRunDto>.No(paid.Message ?? "You can't pay for it.");
            var supplied = await _wallet.SpendAsync(gameInstanceId, userId, Goods(weighed.Goods), why);
            if (!supplied.Succeeded)
            {
                await _gold.CreditAsync(gameInstanceId, userId, weighed.Gold, $"siege refused region={land.RegionId}");
                return SiegeAnswer<BaseSiegeRunDto>.No($"Your army cannot be supplied. {supplied.Message}");
            }

            var now = Clock();
            var siege = new BaseSiege
            {
                GameInstanceId = gameInstanceId, SeasonNumber = weighed.Season, RegionId = land.RegionId, RegionSeed = land.Seed,
                AttackerUserId = userId, DefenderUserId = LandHolder.Of(land)!, CompanyId = weighed.Company!.Id,
                HeroIdsJson = MarchingArmy.WriteIds(weighed.Heroes), BeganAt = now, HoldEndsAt = now + BaseSiegeRules.Hold,
                Strength = weighed.Strength, Power = weighed.Power, PriceGold = weighed.Gold, PriceGoods = JsonSerializer.Serialize(weighed.Goods),
                RequestId = request.RequestId, Frozen = (await FreezeAsync(gameInstanceId, userId, weighed, now)).Write()
            };
            _context.BaseSieges.Add(siege);
            PartyService.ClearPurpose(weighed.Company);
            await CloseRunsAsync(gameInstanceId, userId, weighed.Heroes, now);
            await RestAsync(siege, weighed.Heroes, now + BaseSiegeRules.HeroRest);
            var letter = await _letters.AddAsync(gameInstanceId, siege.DefenderUserId, LetterKind.BaseBesieged, now, $"base-besieged:{siege.Id}",
                siege.Id.ToString(), await NameOfAsync(userId), land.RegionId);
            await _context.SaveChangesAsync();

            if (letter != null) realm.After(() => _letters.DeliverAsync(new[] { letter }));
            Tell(realm);
            _sessionLog.Log("BASE-SIEGE", $"instance={gameInstanceId} siege={siege.Id} attacker={userId} defender={siege.DefenderUserId} region={land.RegionId} " +
                $"heroes={weighed.Heroes.Count} power={weighed.Power:F0} strength={weighed.Strength} gold={weighed.Gold} goods={siege.PriceGoods}");
            return new SiegeAnswer<BaseSiegeRunDto>(await RunOfAsync(siege));
        });
    }

    private async Task<FrozenBase> FreezeAsync(Guid realm, string attacker, Weighed weighed, DateTime now)
    {
        var land = weighed.Land;
        var soldiers = SoldierRules.Of(HallRules.StampsOf(weighed.Pieces), now);
        var frozen = new FrozenBase
        {
            Pieces = weighed.Pieces.Where(p => !p.IsBroken && BuildingRules.Of(p.Kind)?.Fights == true).Select(p => new BuiltPiece
            {
                Id = p.Id, Kind = p.Kind, X = p.X, Y = p.Y, Turned = p.Turned, Level = p.Level, LevelFromUtcTicks = p.LevelFromUtcTicks, PlacedAtUtcTicks = p.PlacedAtUtcTicks
            }).ToList(),
            KeepLevel = FactionBaseRules.KeepLevelOf(land),
            StrengthPercent = HallRules.StrengthPercent(land.OwnerUserId, weighed.Regions, now),
            Side = weighed.Side!.Value,
            SoldierCount = soldiers.Count, SoldierStrength = soldiers.Strength, SoldierCaptain = soldiers.Captain,
            Studies = RunStudies.Of(attacker, weighed.Regions, now)
        };
        // The company that keeps the land defends it wherever they are in it, resting or hunting (Mike, 2026-12-19).
        if (GuardRules.IsGuarded(land) && Guid.TryParse(land.GuardId, out var guardId)
            && await _context.PlayerParties.AsNoTracking().FirstOrDefaultAsync(p => p.Id == guardId && p.UserId == land.OwnerUserId) is { } guard)
        {
            var save = await MarchingArmy.LoadPlayerSaveAsync(_context, _logger, realm, guard.UserId);
            var bloodied = await AutoFightService.BloodiedAsync(_context, realm, guard.UserId, now);
            frozen.GuardName = guard.Name;
            frozen.Guards = FighterCards.Of(save, MarchingArmy.ReadIds(guard.CharacterIdsJson), bloodied.Keys, _content.HeroTemplates);
        }
        frozen.Level = DefenceRules.FightLevel(land.Tier, frozen.Guards.Select(g => (long)g.Hero.Level).DefaultIfEmpty(0).Max());
        return frozen;
    }

    /// <summary>
    /// A fight these heroes left open elsewhere is over, unpaid: one company is not in two at once. Closed, not refused, for a game that was closed
    /// in one would keep them from sieges for as long as a run lasts.
    /// </summary>
    private async Task CloseRunsAsync(Guid realm, string userId, List<string> heroes, DateTime now)
    {
        var since = DateTime.UtcNow - WorldPveService.RunExpiry;
        var open = await _context.PveRuns.Where(r => r.GameInstanceId == realm && r.UserId == userId && r.ClaimedAt == null && r.CoopFightId == null && r.StartedAt >= since).ToListAsync();
        foreach (var run in open.Where(r => MarchingArmy.ReadIds(r.FighterIdsJson).Intersect(heroes).Any())) run.ClaimedAt = run.GivenUpAt = now;
    }

    private async Task RestAsync(BaseSiege siege, List<string> heroes, DateTime until)
    {
        var rows = await _context.BaseSiegeHeroes
            .Where(h => h.GameInstanceId == siege.GameInstanceId && h.UserId == siege.AttackerUserId && heroes.Contains(h.HeroId)).ToDictionaryAsync(h => h.HeroId);
        foreach (var id in heroes)
        {
            if (!rows.TryGetValue(id, out var row))
                _context.BaseSiegeHeroes.Add(row = new BaseSiegeHero { GameInstanceId = siege.GameInstanceId, UserId = siege.AttackerUserId, HeroId = id });
            row.SiegeId = siege.Id;
            row.RestsUntil = until;
        }
    }

    private async Task<BaseSiegeRunDto> RunOfAsync(BaseSiege siege)
    {
        var frozen = FrozenBase.Read(siege.Frozen);
        return new BaseSiegeRunDto(siege.Id, siege.RegionId, await NameOfAsync(siege.DefenderUserId), frozen.Side, frozen.Level, frozen.KeepLevel, frozen.StrengthPercent,
            frozen.Pieces.Select(p => new SiegePieceDto(p.Id, p.Kind, p.X, p.Y, p.Turned, BuildingRules.LevelAt(p, siege.BeganAt))).ToList(),
            frozen.GuardName, frozen.Guards, frozen.SoldierCount, frozen.SoldierStrength, frozen.SoldierCaptain, frozen.Studies,
            siege.BeganAt, siege.HoldEndsAt, siege.BeganAt + BaseSiegeRules.LeastWin(siege.Strength, siege.Power));
    }

    // -----------------------------------------------------------------
    // Over
    // -----------------------------------------------------------------

    /// <summary>
    /// The attacker says how it went. One already over answers as it ended, so a lost answer can be asked for again. Giving up is a claim that
    /// isn't won.
    /// </summary>
    public Task<SiegeAnswer<BaseSiegeResultDto>> ClaimAsync(Guid gameInstanceId, string userId, Guid siegeId, BaseSiegeClaimRequest request) =>
        RealmLock.RunAsync(_context, gameInstanceId, async realm =>
        {
            var world = await realm.LoadMapAsync();
            var siege = await _context.BaseSieges.FirstOrDefaultAsync(s => s.Id == siegeId && s.GameInstanceId == gameInstanceId && s.AttackerUserId == userId);
            if (world == null || siege == null) return SiegeAnswer<BaseSiegeResultDto>.NotFound("There is no such siege of yours.");
            if (siege.State != BaseSiegeState.Live) return new SiegeAnswer<BaseSiegeResultDto>(ResultOf(siege));

            // Both players' companies before anything else of theirs: what follows may move them.
            foreach (var player in new[] { siege.AttackerUserId, siege.DefenderUserId }.Where(LandHolder.IsPlayer).OrderBy(p => p, StringComparer.Ordinal))
                await AutoFightService.HoldCompaniesAsync(_context, gameInstanceId, player);
            if (LandHolder.IsPlayer(siege.DefenderUserId)) await _tending.SettleHeldAsync(realm, siege.DefenderUserId, world);

            // Settling the land may have called it off.
            var now = Clock();
            if (siege.State == BaseSiegeState.Live)
            {
                var winFrom = siege.BeganAt + BaseSiegeRules.LeastWin(siege.Strength, siege.Power);
                if (siege.HoldEndsAt <= now)
                    await EndAsync(realm, siege, world, BaseSiegeState.Lapsed, Array.Empty<int>(), siege.HoldEndsAt);
                else if (request.Won && now < winFrom && WhyCalledOff(siege, world) == null)
                    return new SiegeAnswer<BaseSiegeResultDto>(ResultOf(siege) with { AskAgainAt = winFrom });
                else
                {
                    var stood = FrozenBase.Read(siege.Frozen).Pieces;
                    siege.ReportJson = new BaseSiegeReportDocument
                    {
                        Blows = BaseSiegeRules.WorstBlows(stood, request.Blows?.Take(BuildingRules.MostPieces).Where(b => b != null).Select(b => (b.Id, b.Damage)))
                            .Select(b => new SiegeBlowDto(b.Id, b.Damage)).ToList()
                    }.Write();
                    await EndAsync(realm, siege, world, request.Won ? BaseSiegeState.Won : BaseSiegeState.Held,
                        BaseSiegeRules.Believed(stood, request.BrokenPieceIds?.Take(BuildingRules.MostPieces), siege.BeganAt,
                            now - siege.BeganAt, siege.Power, siege.Strength), now);
                }
            }
            await PayBackAsync(realm);
            return new SiegeAnswer<BaseSiegeResultDto>(ResultOf(siege));
        });

    /// <summary>Why a siege of this land counts for nothing any more, or null: its holder has lost it some other way, or a horde has it.</summary>
    private static string? WhyCalledOff(BaseSiege siege, JsonNode world)
    {
        var land = WorldRegionBlob.FindRegion(world, siege.RegionId) is { } node ? WorldRegionBlob.ReadRegion(node) : null;
        if (land == null || land.Seed != siege.RegionSeed || LandHolder.Of(land) != siege.DefenderUserId) return "its holder lost the land";
        return HordeRules.IsOverrun(land) ? "the horde took the land" : null;
    }

    /// <summary>Ends a live siege and writes the map: what broke, the shield, the attackers' wounds, and what follows (<see cref="BaseSiegeEndings"/>).</summary>
    private async Task EndAsync(RealmLock realm, BaseSiege siege, JsonNode world, BaseSiegeState state, IReadOnlyCollection<int> broken, DateTime at)
    {
        Tell(realm);
        if (WhyCalledOff(siege, world) is { } why)
        {
            await CallOffAsync(_context, siege, world, Clock());
            await _context.SaveChangesAsync();
            _sessionLog.Log("BASE-SIEGE-OFF", $"instance={siege.GameInstanceId} siege={siege.Id} region={siege.RegionId}: {why}");
            return;
        }

        // Over before the map is written: what ends with a land's holder (LandEndings) calls off one still live, and pays it back.
        siege.State = state;
        siege.ResolvedAt = at;
        siege.BrokenPieceIds = JsonSerializer.Serialize(broken);
        await ResolveAsync(realm, siege, world, broken, at);
        await _endings.ApplyAsync(realm, siege, world, at);
        await realm.SaveMapAsync(_hub);
        _sessionLog.Log("BASE-SIEGE-OVER", $"instance={siege.GameInstanceId} siege={siege.Id} region={siege.RegionId} {state} broken={broken.Count} " +
            $"took={(at - siege.BeganAt).TotalSeconds:F0}s shield={siege.ShieldUntil:u}");
        // The win is the attacker's word. A strange one may be honest, by an open road, so it is only noted.
        if (state == BaseSiegeState.Won && WhyDoubt(siege, broken) is { } doubt)
            _sessionLog.Log("BASE-SIEGE-DOUBT", $"instance={siege.GameInstanceId} siege={siege.Id} attacker={siege.AttackerUserId} won {doubt}, " +
                $"power={siege.Power:F0} strength={siege.Strength} took={(at - siege.BeganAt).TotalSeconds:F0}s");
    }

    private static string? WhyDoubt(BaseSiege siege, IReadOnlyCollection<int> broken)
    {
        var stood = FrozenBase.Read(siege.Frozen).Pieces;
        if (stood.Count > 0 && broken.Count == 0) return "with nothing broken";
        return stood.Any(p => p.Kind is BuildKind.ArcherTower or BuildKind.MageTower or BuildKind.Ballista)
               && BaseSiegeReportDocument.Read(siege.ReportJson).Blows.Count == 0 ? "with no tower's blow told" : null;
    }

    private static async Task ResolveAsync(RealmLock realm, BaseSiege siege, JsonNode world, IReadOnlyCollection<int> broken, DateTime at)
    {
        var context = realm.Context;
        if (siege.State != BaseSiegeState.Won)
        {
            if (WorldRegionBlob.FindRegion(world, siege.RegionId) is { } node)
            {
                var land = WorldRegionBlob.ReadRegion(node);
                if (BaseSiegeRules.EarnsShield(at - siege.BeganAt, broken.Count))
                    siege.ShieldUntil = BaseSiegeRules.ShieldUntil(at, await LastShieldAsync(context, siege.GameInstanceId, siege.SeasonNumber, land));
                if (broken.Count > 0) await BreakAsync(context, siege.GameInstanceId, world, land, broken, at);
            }
            await AutoFightService.BloodyAsync(context, siege.GameInstanceId, siege.AttackerUserId, MarchingArmy.ReadIds(siege.HeroIdsJson), at);
        }
    }

    private static async Task BreakAsync(ApplicationDbContext context, Guid realm, JsonNode world, WorldRegionData land, IReadOnlyCollection<int> broken, DateTime at)
    {
        var row = await context.RegionBuilds.FirstOrDefaultAsync(b => b.GameInstanceId == realm && b.RegionId == land.RegionId);
        if (row == null) return;
        var document = RegionBuildService.PiecesOn(land, row);
        // Nothing is built or mended there meanwhile, so what stood stands, but for what trouble broke.
        foreach (var piece in document.Pieces.Where(p => !p.IsBroken && broken.Contains(p.Id))) piece.BrokenAtUtcTicks = at.Ticks;
        RegionBuildService.WriteBroken(world, land, row, document, at);
    }

    /// <summary>The land was lost another way: nobody's doing, so the price goes back and its heroes needn't rest. Saves nothing itself.</summary>
    private static async Task CallOffAsync(ApplicationDbContext context, BaseSiege siege, JsonNode world, DateTime now)
    {
        siege.State = BaseSiegeState.CalledOff;
        siege.ResolvedAt = now;
        siege.RefundDue = true;
        context.BaseSiegeHeroes.RemoveRange(await context.BaseSiegeHeroes.Where(h => h.SiegeId == siege.Id).ToListAsync());
        await BaseSiegeEndings.SendHomeAsync(context, siege, world, now);
    }

    /// <summary>
    /// For <see cref="LandEndings"/>: calls off the sieges of land its holder has just lost, or a horde has overrun. The price is paid back by the next
    /// to look at the realm's sieges, the sweep at the latest. Saves nothing itself.
    /// </summary>
    public static async Task LandLostAsync(ApplicationDbContext context, Guid realm, JsonNode world, IReadOnlyCollection<string> regionIds, DateTime now)
    {
        if (regionIds.Count == 0) return;
        var sieges = await context.BaseSieges.Where(s => s.GameInstanceId == realm && s.State == BaseSiegeState.Live && regionIds.Contains(s.RegionId)).ToListAsync();
        // Asked again of the rows in hand: the one that took this land is over, though not saved yet.
        foreach (var siege in sieges.Where(s => s.State == BaseSiegeState.Live)) await CallOffAsync(context, siege, world, now);
    }

    /// <summary>
    /// For a player leaving the realm, their land gone already (which calls off the sieges of it). Their own siege is held, for nothing back. What is
    /// over stays: the other player's shield is read from it. Says whether the map is to be saved.
    /// </summary>
    public static async Task<bool> LeaveAsync(RealmLock realm, string userId, JsonNode? world, DateTime now, IHubContext<GameHub>? hub)
    {
        var context = realm.Context;
        var theirs = await context.BaseSieges
            .Where(s => s.GameInstanceId == realm.Realm && s.AttackerUserId == userId && (s.State == BaseSiegeState.Live || s.RefundDue)).ToListAsync();
        if (theirs.Count > 0 && hub != null) Tell(realm, hub);
        bool ended = false;
        foreach (var siege in theirs)
        {
            siege.RefundDue = false;
            if (siege.State != BaseSiegeState.Live) continue;
            siege.State = BaseSiegeState.Held;
            siege.ResolvedAt = now;
            if (world == null) continue;
            await ResolveAsync(realm, siege, world, Array.Empty<int>(), now);
            if (LandHolder.IsPlayer(siege.DefenderUserId)) await BaseSiegeEndings.TellHeldAsync(context, siege, now);
            ended = true;
        }
        context.BaseSiegeHeroes.RemoveRange(await context.BaseSiegeHeroes.Where(h => h.GameInstanceId == realm.Realm && h.UserId == userId).ToListAsync());
        return ended;
    }

    /// <summary>
    /// The realm's map starts over (a season's end, a new world), and its sieges with it. Saves nothing itself. None is owed its price by then: no
    /// siege begins as a season closes (<see cref="SiegeRules.SeasonIsClosing"/>), and what was called off is paid within a minute.
    /// </summary>
    public static async Task ResetRealmAsync(ApplicationDbContext context, Guid realm)
    {
        context.BaseSiegeHeroes.RemoveRange(await context.BaseSiegeHeroes.Where(h => h.GameInstanceId == realm).ToListAsync());
        context.BaseSieges.RemoveRange(await context.BaseSieges.Where(s => s.GameInstanceId == realm).ToListAsync());
    }

    /// <summary>The minute's sweep, a step of <see cref="SiegeScheduler"/>: sieges nobody spoke of, and prices to pay back.</summary>
    public async Task<int> SweepAsync()
    {
        var now = Clock();
        var realms = await _context.BaseSieges
            .Where(s => ((s.State == BaseSiegeState.Live && s.HoldEndsAt <= now) || s.RefundDue) && s.GameInstance.DeletedAt == null)
            .Select(s => s.GameInstanceId).Distinct().ToListAsync();
        int total = 0;
        foreach (var id in realms)
        {
            try
            {
                total += await RealmLock.RunAsync(_context, id, async realm => await realm.LoadMapAsync() is { } world ? await LapseDueAsync(realm, world) : 0);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not end the sieges of realm {Realm}; the next sweep will try again.", id);
            }
        }
        return total;
    }

    private async Task<int> LapseDueAsync(RealmLock realm, JsonNode world)
    {
        var now = Clock();
        var due = await _context.BaseSieges.Where(s => s.GameInstanceId == realm.Realm && s.State == BaseSiegeState.Live && s.HoldEndsAt <= now).ToListAsync();
        foreach (var siege in due) await EndAsync(realm, siege, world, BaseSiegeState.Lapsed, Array.Empty<int>(), siege.HoldEndsAt);
        return due.Count + await PayBackAsync(realm);
    }

    /// <summary>
    /// Pays back what was called off, once: the mark goes in the same change as the payment. What calls one off as the land goes has no line to the
    /// games (<see cref="LandLostAsync"/>), so they are told here, within the minute.
    /// </summary>
    private async Task<int> PayBackAsync(RealmLock realm)
    {
        var gameInstanceId = realm.Realm;
        var owed = await _context.BaseSieges.Where(s => s.GameInstanceId == gameInstanceId && s.RefundDue).ToListAsync();
        if (owed.Count > 0) Tell(realm);
        foreach (var siege in owed)
        {
            siege.RefundDue = false;
            await _context.SaveChangesAsync();
            string why = $"siege called off region={siege.RegionId} siege={siege.Id}";
            await _gold.CreditAsync(gameInstanceId, siege.AttackerUserId, siege.PriceGold, why);
            await _wallet.GrantAsync(gameInstanceId, siege.AttackerUserId, Goods(JsonSerializer.Deserialize<Dictionary<string, int>>(siege.PriceGoods) ?? new()), why);
        }
        return owed.Count;
    }

    // -----------------------------------------------------------------

    private static BaseSiegeResultDto ResultOf(BaseSiege siege) => new(siege.Id, siege.RegionId, siege.State.ToString(),
        JsonSerializer.Deserialize<List<int>>(siege.BrokenPieceIds) ?? new(), siege.ShieldUntil, null);

    /// <summary>For a Development server: this player's heroes have rested, and the realm's shields are over.</summary>
    public Task<string> RestedAsync(Guid gameInstanceId, string userId) =>
        RealmLock.RunAsync(_context, gameInstanceId, async realm =>
        {
            var heroes = await _context.BaseSiegeHeroes.Where(h => h.GameInstanceId == gameInstanceId && h.UserId == userId).ToListAsync();
            _context.BaseSiegeHeroes.RemoveRange(heroes);
            var shielded = await _context.BaseSieges.Where(s => s.GameInstanceId == gameInstanceId && s.ShieldUntil != null).ToListAsync();
            foreach (var siege in shielded) siege.ShieldUntil = null;
            await _context.SaveChangesAsync();
            Tell(realm);
            return $"{heroes.Count} heroes rested, {shielded.Count} shields over.";
        });

    /// <summary>When the land's last shield under this holder ends or ended; null when it never had one.</summary>
    internal static Task<DateTime?> LastShieldAsync(ApplicationDbContext context, Guid realm, int season, WorldRegionData land)
    {
        string? holder = LandHolder.Of(land);
        return context.BaseSieges.Where(s => s.GameInstanceId == realm && s.SeasonNumber == season && s.RegionId == land.RegionId && s.RegionSeed == land.Seed
            && s.DefenderUserId == holder && s.ShieldUntil != null).MaxAsync(s => s.ShieldUntil);
    }

    private Task<string?> NameOfAsync(string userId) => BaseSiegeEndings.NameOfAsync(_context, userId);

    internal static List<MaterialGrant> Goods(Dictionary<string, int> bill) =>
        bill.Select(b => new MaterialGrant { MaterialName = b.Key, Quantity = b.Value }).ToList();

    private void Tell(RealmLock realm) => Tell(realm, _hub);

    private static void Tell(RealmLock realm, IHubContext<GameHub> hub) => realm.After(() => hub.Clients.Group(realm.Realm.ToString()).SendAsync(ChangedEvent));
}
