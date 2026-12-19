using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>What is told of a siege beyond its row (<see cref="BaseSiege.ReportJson"/>), as a versioned document.</summary>
public sealed class BaseSiegeReportDocument
{
    public const int CurrentVersion = 1;
    public int Version { get; set; } = CurrentVersion;

    /// <summary>The towers and traps that hurt the attackers most, as the attacker's game counted: shown, and nothing more.</summary>
    public List<SiegeBlowDto> Blows { get; set; } = new();

    /// <summary>The goods the loser was given back.</summary>
    public Dictionary<string, int> Returned { get; set; } = new();

    public string Write() => JsonSerializer.Serialize(this);
    public static BaseSiegeReportDocument Read(string? json) =>
        string.IsNullOrEmpty(json) ? new() : JsonSerializer.Deserialize<BaseSiegeReportDocument>(json) ?? new();
}

/// <summary>
/// What follows from a siege that is over (bases B10b, docs/design/bases.md §6, Unity repo): the land changing hands, what its loser gets back,
/// companies, season points, letters and the war log. Called once for each, under the realm's lock and in its one transaction, with the siege's state already on
/// the row and everything it broke already on the land: for <see cref="BaseSiegeState.Won"/>, <see cref="BaseSiegeState.Held"/> and
/// <see cref="BaseSiegeState.Lapsed"/>. One called off never comes here.
/// </summary>
public class BaseSiegeEndings
{
    private readonly ApplicationDbContext _context;
    private readonly MaterialWalletService _wallet;
    private readonly SeasonScoreService _seasons;
    private readonly LetterService _letters;
    private readonly WarLogService _warLog;
    private readonly IHubContext<GameHub> _hub;
    private readonly ISessionLog _sessionLog;

    public BaseSiegeEndings(ApplicationDbContext context, MaterialWalletService wallet, SeasonScoreService seasons, LetterService letters,
        WarLogService warLog, IHubContext<GameHub> hub, ISessionLog sessionLog)
    {
        _context = context;
        _wallet = wallet;
        _seasons = seasons;
        _letters = letters;
        _warLog = warLog;
        _hub = hub;
        _sessionLog = sessionLog;
    }

    /// <param name="now">When it ended: for a lapse, when its hold did, not when anyone noticed.</param>
    public async Task ApplyAsync(RealmLock realm, BaseSiege siege, JsonNode world, DateTime now)
    {
        bool won = siege.State == BaseSiegeState.Won;
        int broken = JsonSerializer.Deserialize<List<int>>(siege.BrokenPieceIds)?.Count ?? 0;
        var report = BaseSiegeReportDocument.Read(siege.ReportJson);
        var walked = new List<string>();

        if (won) walked = await TakeAsync(realm, siege, world, report, now);
        else await SendHomeAsync(_context, siege, world, now);
        siege.ReportJson = report.Write();

        // A faction keeps no score of its own here, and has no letters or goods to get back; holding costs it a little strength.
        bool faction = !LandHolder.IsPlayer(siege.DefenderUserId);
        if (faction && !won && broken > 0) await TireAsync(siege);
        int points = faction && !won ? 0 : BaseSiegeRules.PointsFor(won, broken, await PaidLatelyAsync(siege, won, now));
        if (won) siege.AttackerPoints = points;
        else if (!faction) siege.DefenderPoints = points;
        await _context.SaveChangesAsync();
        // Either settles the realm on the map as it is by now: both players earn by it from here, and the loser's workers go home.
        if (points > 0)
            await _seasons.AwardManyAsync(siege.GameInstanceId, new[] { (won ? siege.AttackerUserId : siege.DefenderUserId, (double)points) },
                won ? SeasonDeed.SiegeWon : SeasonDeed.SiegeRepelled, now);
        else if (won) await _seasons.SettleAllAsync(siege.GameInstanceId, world, now);

        await TellAsync(realm, siege, report, walked, now);
    }

    /// <summary>
    /// The land goes to the attacker, bare. The order matters: the realm is settled while the land is still the loser's, or their workers, purse and points
    /// would be paid by a map where nothing of theirs stands; and what they are owed is read before the map is written, which clears it away
    /// (<see cref="LandEndings"/>). Returns the loser's companies that walked off unhurt.
    /// </summary>
    private async Task<List<string>> TakeAsync(RealmLock realm, BaseSiege siege, JsonNode world, BaseSiegeReportDocument report, DateTime now)
    {
        var node = WorldRegionBlob.FindRegion(world, siege.RegionId)!;
        await _seasons.SettleAllAsync(siege.GameInstanceId, world, now);

        var land = WorldRegionBlob.ReadRegion(node);
        var row = await _context.RegionBuilds.FirstOrDefaultAsync(b => b.GameInstanceId == siege.GameInstanceId && b.RegionId == siege.RegionId);
        if (row != null) report.Returned = BuildingRules.OwedForLoss(RegionBuildService.PiecesOn(land, row).Pieces);

        // Not CaptureWrecked: its low resolve is for raids to win land back by, and a bases realm has none.
        WorldRegionBlob.CaptureRegion(node, siege.AttackerUserId, await NameOfAsync(siege.AttackerUserId), now);
        // After the capture, which clears it: taken land needs its steward as claimed land does (§4.3).
        if (StewardRules.WouldNeedSteward(land, siege.AttackerUserId, WorldRegionBlob.ReadAllRegions(world).ToList()))
            WorldRegionBlob.NeedSteward(node, true);
        await realm.SaveMapAsync(_hub);

        var walked = !LandHolder.IsPlayer(siege.DefenderUserId) ? new List<string>()
            : await GuardEndings.WalkOffAsync(_context, siege.GameInstanceId, world, siege.RegionId, siege.DefenderUserId, now);
        await StandAtKeepAsync(siege, node, now);

        if (report.Returned.Count > 0)
            await _wallet.GrantAsync(siege.GameInstanceId, siege.DefenderUserId,
                BaseSiegeService.Goods(report.Returned), $"land lost region={siege.RegionId} siege={siege.Id}");
        _sessionLog.Log("BASE-SIEGE-TAKEN", $"instance={siege.GameInstanceId} siege={siege.Id} region={siege.RegionId} from={siege.DefenderUserId} " +
            $"to={siege.AttackerUserId} returned={string.Join(",", report.Returned.Select(g => $"{g.Key}:{g.Value}"))} walked={walked.Count}");
        return walked;
    }

    /// <summary>The company that took the land stands at its Keep (Mike, 2026-12-18), so it can be left to guard it at once.</summary>
    private async Task TireAsync(BaseSiege siege)
    {
        var id = LandHolder.FactionOf(siege.DefenderUserId);
        if (await _context.FactionStates.FirstOrDefaultAsync(f => f.GameInstanceId == siege.GameInstanceId && f.Faction == id) is { } state)
            state.Strength *= 1 - FactionBaseRules.HeldCost;
    }

    private async Task StandAtKeepAsync(BaseSiege siege, JsonNode node, DateTime now)
    {
        var company = await _context.PlayerParties.FirstOrDefaultAsync(p => p.Id == siege.CompanyId && p.UserId == siege.AttackerUserId);
        var keep = RegionGenerator.Generate(WorldRegionBlob.ReadRegion(node)).Sites.FirstOrDefault(s => s.Type == LocationType.Castle);
        if (company == null || keep == null || company.State != CompanyState.Idle || company.AutoMode) return;
        company.RegionId = siege.RegionId;
        company.SiteId = keep.SiteId;
        company.UpdatedAt = now;
    }

    /// <summary>
    /// Attackers thrown back, or whose siege was called off, rest where they set out from; if another player took that land meanwhile, they walk to the
    /// nearest of their own. Saves nothing itself.
    /// </summary>
    internal static async Task SendHomeAsync(ApplicationDbContext context, BaseSiege siege, JsonNode world, DateTime now)
    {
        var company = await context.PlayerParties.FirstOrDefaultAsync(p => p.Id == siege.CompanyId && p.UserId == siege.AttackerUserId);
        if (company?.RegionId == null || company.State != CompanyState.Idle || WorldRegionBlob.FindRegion(world, company.RegionId) is not { } node) return;
        var stands = WorldRegionBlob.ReadRegion(node);
        if (stands.Ownership == LocationOwnership.Player && !stands.IsOwnedByPlayer(siege.AttackerUserId)) GuardEndings.WalkAway(company, world, now);
    }

    /// <summary>Whether one of these two has been paid for the same thing within the day, whichever of them attacked: two friends trading land gain little.</summary>
    private Task<bool> PaidLatelyAsync(BaseSiege siege, bool won, DateTime now)
    {
        var since = now - BaseSiegeRules.PointsEvery;
        string a = siege.AttackerUserId, b = siege.DefenderUserId;
        // Two players could trade land for points. A faction won't, so it pays for every region of its own, though for each only once in the time.
        if (!LandHolder.IsPlayer(b))
            return _context.BaseSieges.AnyAsync(s => s.GameInstanceId == siege.GameInstanceId && s.Id != siege.Id && s.ResolvedAt > since
                && s.AttackerUserId == a && s.RegionId == siege.RegionId && s.AttackerPoints > 0);
        return _context.BaseSieges.AnyAsync(s => s.GameInstanceId == siege.GameInstanceId && s.Id != siege.Id && s.ResolvedAt > since
            && ((s.AttackerUserId == a && s.DefenderUserId == b) || (s.AttackerUserId == b && s.DefenderUserId == a))
            && (won ? s.AttackerPoints > 0 : s.DefenderPoints > 0));
    }

    private async Task TellAsync(RealmLock realm, BaseSiege siege, BaseSiegeReportDocument report, List<string> walked, DateTime now)
    {
        bool won = siege.State == BaseSiegeState.Won;
        string attacker = await NameOfAsync(siege.AttackerUserId) ?? "", defender = await NameOfAsync(siege.DefenderUserId) ?? "";
        var letters = new[]
        {
            await _letters.AddAsync(siege.GameInstanceId, siege.DefenderUserId, LetterKind.SiegeResultOnYou, now, $"base-siege:{siege.Id}:holder",
                siege.Id.ToString(), SiegeLetter.Write(won ? SiegeLetter.Lost : SiegeLetter.Held, report.Returned, walked), siege.RegionId, attacker),
            await _letters.AddAsync(siege.GameInstanceId, siege.AttackerUserId, LetterKind.YourSiegeResult, now, $"base-siege:{siege.Id}:attacker",
                siege.Id.ToString(), won ? SiegeLetter.Won : SiegeLetter.Failed, siege.RegionId, defender)
        }.OfType<Letter>().ToList();
        await _context.SaveChangesAsync();
        realm.After(() => _letters.DeliverAsync(letters));
        // A lapse is logged as held: they did come, and were not heard of again.
        await _warLog.RecordAsync(siege.GameInstanceId, won ? WarLogKind.SiegeWon : WarLogKind.SiegeRepelled, siege.AttackerUserId, siege.DefenderUserId,
            siege.RegionId, at: now, lettersWritten: true);
    }

    /// <summary>The holder's letter for a siege whose attacker left the realm, where nothing else follows. Saves nothing.</summary>
    public static async Task TellHeldAsync(ApplicationDbContext context, BaseSiege siege, DateTime now) =>
        context.Letters.Add(LetterService.Write(siege.GameInstanceId, siege.DefenderUserId, LetterKind.SiegeResultOnYou, now, $"base-siege:{siege.Id}:holder",
            siege.RegionId, siege.Id.ToString(), await NameOfAsync(context, siege.AttackerUserId), SiegeLetter.Held, null));

    /// <summary>The report of a siege that is over, for the two who were in it; null for anyone else, and once its season is gone.</summary>
    public async Task<BaseSiegeReportDto?> ReportAsync(Guid gameInstanceId, string userId, Guid siegeId)
    {
        var siege = await _context.BaseSieges.AsNoTracking().FirstOrDefaultAsync(s => s.Id == siegeId && s.GameInstanceId == gameInstanceId
            && (s.AttackerUserId == userId || s.DefenderUserId == userId));
        if (siege == null || siege.State is BaseSiegeState.Live or BaseSiegeState.CalledOff) return null;

        bool attacked = siege.AttackerUserId == userId;
        var frozen = FrozenBase.Read(siege.Frozen);
        var report = BaseSiegeReportDocument.Read(siege.ReportJson);
        var fell = JsonSerializer.Deserialize<List<int>>(siege.BrokenPieceIds) ?? new();
        // A trap that never touched them stays the holder's secret (D17).
        var known = fell.Concat(report.Blows.Select(b => b.Id)).ToHashSet();
        var pieces = frozen.Pieces.Where(p => !attacked || !BaseSiegeRules.IsTrap(p.Kind) || known.Contains(p.Id))
            .Select(p => new SiegePieceDto(p.Id, p.Kind, p.X, p.Y, p.Turned, BuildingRules.LevelAt(p, siege.BeganAt))).ToList();
        return new BaseSiegeReportDto(siege.Id, siege.RegionId, siege.State.ToString(), attacked, await NameOfAsync(siege.AttackerUserId),
            await NameOfAsync(siege.DefenderUserId), frozen.Side, frozen.KeepLevel, siege.BeganAt, siege.ResolvedAt ?? siege.HoldEndsAt, pieces, fell, report.Blows,
            // What its holder was given back is between them and the realm.
            attacked ? new() : report.Returned.Select(g => new SiegeGoodDto(g.Key, g.Value)).ToList(), (attacked ? siege.AttackerPoints : siege.DefenderPoints) ?? 0);
    }

    private Task<string?> NameOfAsync(string userId) => NameOfAsync(_context, userId);

    /// <summary>What a player is called, short enough for wherever it is written: nothing limits what they may call themselves.</summary>
    internal static async Task<string?> NameOfAsync(ApplicationDbContext context, string userId) =>
        FactionCatalog.Of(LandHolder.FactionOf(userId)) is { } faction ? faction.Title :
        await context.Users.Where(u => u.Id == userId).Select(u => u.DisplayName ?? u.UserName).FirstOrDefaultAsync() is { } name ? SeasonScoreService.Cut(name, 64) : null;
}
