using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services;

public enum PartyError
{
    None = 0,
    ContractMismatch,
    WorldNotFound,
    PartyNotFound,
    NoRoster,
    TooManyCompanies,
    TooManyMembers,
    NotYourCharacter,
    CharacterCommitted,
    InAnotherCompany,
    /// <summary>A hero is somewhere else: heroes change companies only in the same region (world roster, Mike 2026-12-05).</summary>
    NotHere,
    BadName,
    BadBanner,
    LastCompany,
    Busy,
    SiteNotFound,
    NotInThisRegion,
    AlreadyThere,
    NoRoute,
    Empty,
    NotAmbushed,
    RunNotFound,
    RunTooFast,
    QuestNotFound,
    NotAtTheVillage,
    CaravanTaken,
    /// <summary>An other world this player has not opened (design earth-kingdom).</summary>
    Sealed,
    /// <summary>The portal opens in the capital region only (Mike, 2026-12-06).</summary>
    NotInCapital,

    /// <summary>A hero below the level the world asks (<c>OtherWorldInfo.LeastLevel</c>).</summary>
    TooLow,
    /// <summary>Recalled, but it is not beyond the map.</summary>
    NotAbroad,
    /// <summary>HALT asked of a company that is not on the road.</summary>
    NotMarching,
    /// <summary>A march's purpose is not a fight at its destination (<c>PartyService.Purposes</c>).</summary>
    BadPurpose,
}

public record PartyOutcome(PartyError Error, string? Message = null)
{
    public bool Succeeded => Error == PartyError.None;
}

/// <summary>
/// A player's companies: forming, naming and manning them, and the one answer to "is this character
/// free". <c>docs/design/parties-and-travel.md</c> (Unity repo), phase 1.
///
/// <para><b>The first company is the party the player already had.</b> The first read of a player's
/// companies in a realm forms one from the save's <c>ActiveCharacterIds</c>, standing at their capital's
/// keep, so nothing changes for a player who never forms a second.</para>
///
/// <para><b>What wins over a company.</b> A character in a company can still be garrisoned (the
/// garrison takes them out of the company — <see cref="ReleaseAsync"/>), marched on a raid or siege,
/// or captured. Those are commitments of the world; a company is a standing arrangement. What a
/// commitment does do is keep a character out of a fight and out of any company's roster until it
/// ends.</para>
/// </summary>
public partial class PartyService
{
    private readonly ApplicationDbContext _context;
    private readonly TavernService _tavern;
    private readonly IGameContentProvider _content;
    private readonly MaterialWalletService _wallet;
    private readonly GoldService _gold;
    private readonly ISessionLog _sessionLog;
    private readonly ILogger<PartyService> _logger;

    /// <summary>Where ambushes and a won ambush's spoils are rolled from. Tests fix it.</summary>
    public Random Dice { get; set; } = Random.Shared;

    private readonly ItemLedgerService _items;

    /// <summary>Ticks First Steps where they happen; optional so tests can build this without it.</summary>
    private readonly FirstStepsService? _firstSteps;

    /// <summary>Counts an ambush fought off toward the player's quests. Optional so tests can leave it out.</summary>
    private readonly QuestService? _quests;
    private readonly LetterService? _letters;

    /// <summary>Catches companies in auto mode up before they are read; optional so tests can build this without it.</summary>
    private readonly AutoFightService? _auto;

    /// <summary>As <see cref="_auto"/>, for companies that guard: their days are settled with their land (bases B3d).</summary>
    private readonly RegionTendingService? _tending;
    private readonly UnderworldSettings? _underworld;
    private readonly FurnaceSettings? _furnace;

    public PartyService(ApplicationDbContext context, TavernService tavern, IGameContentProvider content,
        MaterialWalletService wallet, GoldService gold, ISessionLog sessionLog, ILogger<PartyService> logger,
        ItemLedgerService items, FirstStepsService? firstSteps = null, AutoFightService? auto = null,
        QuestService? quests = null, LetterService? letters = null, RegionTendingService? tending = null,
        UnderworldSettings? underworld = null, FurnaceSettings? furnace = null)
    {
        _furnace = furnace;
        _underworld = underworld;
        _tending = tending;
        _letters = letters;
        _quests = quests;
        _firstSteps = firstSteps;
        _auto = auto;
        _items = items;
        _context = context;
        _tavern = tavern;
        _content = content;
        _wallet = wallet;
        _gold = gold;
        _sessionLog = sessionLog;
        _logger = logger;
    }

    /// <summary>This player's companies, forming the first from their party if they have none yet.</summary>
    public async Task<(PartyOutcome Outcome, PartiesResponse? Response)> ListAsync(Guid gameInstanceId, string userId)
    {
        // A company in auto mode has been busy since it was last read (auto-fight.md): catch it up first, and a guard's land with
        // it, before the map is read, as that says who guards it.
        if (_auto != null) await _auto.SettleAsync(gameInstanceId, userId);
        if (_tending != null) await _tending.SettleIfDueAsync(gameInstanceId, userId);
        var world = await LoadWorldAsync(gameInstanceId);
        if (world == null) return (new PartyOutcome(PartyError.WorldNotFound, "This realm has no world yet."), null);
        await EnsureFirstAsync(gameInstanceId, userId, world);
        return (new PartyOutcome(PartyError.None), await ResponseAsync(gameInstanceId, userId, world));
    }

    /// <summary>
    /// The other players' companies <paramref name="userId"/> can see now (phase 5): those standing
    /// or walking in a region the viewer holds or borders (<see cref="RegionSight"/>), or where one of
    /// the viewer's own companies is. Of a company's road only the legs in sight are sent, and of its
    /// ends only those in sight. Arrivals and ambushes are settled first, as any read settles them -
    /// both are fixed by the clock, so it does not matter whose read it is.
    /// </summary>
    public async Task<(PartyOutcome Outcome, RivalCompaniesResponse? Response)> OthersAsync(Guid gameInstanceId, string userId)
    {
        var world = await LoadWorldAsync(gameInstanceId);
        if (world == null) return (new PartyOutcome(PartyError.WorldNotFound, "This realm has no world yet."), null);

        var now = DateTime.UtcNow;
        var all = await _context.PlayerParties.Where(p => p.GameInstanceId == gameInstanceId).ToListAsync();
        bool settled = false;
        var landed = new List<RoadEvent>();
        foreach (var p in all) settled |= SettleArrival(p, now, landed);
        if (settled) await _context.SaveChangesAsync();
        await SendLettersAsync(gameInstanceId, landed);

        var sight = RegionSight.Lit(WorldRegionBlob.ReadAllRegions(world), userId);
        foreach (var mine in all.Where(p => p.UserId == userId && p.RegionId != null)) sight.Add(mine.RegionId!);

        var seen = all
            .Where(p => p.UserId != userId && p.RegionId != null && sight.Contains(p.RegionId))
            .Where(p => MarchingArmy.ReadIds(p.CharacterIdsJson).Count > 0)
            .OrderBy(p => p.UserId).ThenBy(p => p.SortOrder)
            .ToList();

        var owners = seen.Select(p => p.UserId).Distinct().ToList();
        var names = await _context.Users.AsNoTracking()
            .Where(u => owners.Contains(u.Id))
            .Select(u => new { u.Id, u.DisplayName, u.UserName })
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName ?? u.UserName ?? "A rival");
        var sheets = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var saves = new Dictionary<string, UserSaveData?>(StringComparer.Ordinal);
        foreach (var owner in owners)
        {
            var save = await MarchingArmy.LoadPlayerSaveAsync(_context, _logger, gameInstanceId, owner);
            saves[owner] = save;
            sheets[owner] = save?.Characters?
                .Where(c => c?.Id != null && !string.IsNullOrEmpty(c.SpriteLibraryAssetLocation))
                .GroupBy(c => c.Id)
                .ToDictionary(g => g.Key, g => g.First().SpriteLibraryAssetLocation, StringComparer.Ordinal)
                ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }

        string? InSight(string? siteId) =>
            siteId != null && sight.Contains(SiteSpec.RegionIdOf(siteId)) ? siteId : null;

        var companies = seen.Select(p =>
        {
            var journey = JourneyOf(p);
            if (journey != null)
                journey = journey with
                {
                    FromSiteId = InSight(journey.FromSiteId),
                    ToSiteId = InSight(journey.ToSiteId),
                    Legs = journey.Legs.Where(l => sight.Contains(l.RegionId)).ToList(),
                };
            var looks = MarchingArmy.ReadIds(p.CharacterIdsJson)
                .Select(id => sheets[p.UserId].TryGetValue(id, out var sheet) ? sheet : null)
                .Where(s => s != null).Select(s => s!).ToList();
            float power = PartyPowerCalculator.CalculatePartyPower(saves[p.UserId], MarchingArmy.ReadIds(p.CharacterIdsJson),
                _content.AbilityTemplates, _content.Signatures);
            return new RivalCompanyDto(p.Id, p.Name, p.Banner, p.State, p.RegionId, p.SiteId, journey,
                p.UserId, names.TryGetValue(p.UserId, out var name) ? name : "A rival", looks, ApproxPower(power));
        }).ToList();

        return (new PartyOutcome(PartyError.None), new RivalCompaniesResponse(companies, now));
    }

    /// <summary>A rival's power as the roster shows it: to the nearest 100, never below 100 for anyone at all.</summary>
    public static int ApproxPower(float power) => power <= 0 ? 0 : Math.Max(100, (int)(Math.Round(power / 100f) * 100));

    public Task<(PartyOutcome Outcome, PartiesResponse? Response)> CreateAsync(
        Guid gameInstanceId, string userId, PartyCreateRequest request) =>
        OneMusterAtATimeAsync(_context, gameInstanceId, userId, () => CreateCoreAsync(gameInstanceId, userId, request));

    private async Task<(PartyOutcome Outcome, PartiesResponse? Response)> CreateCoreAsync(
        Guid gameInstanceId, string userId, PartyCreateRequest request)
    {
        if (request.SharedContractVersion != SharedContract.Version)
            return (Mismatch, null);

        var world = await LoadWorldAsync(gameInstanceId);
        if (world == null) return (new PartyOutcome(PartyError.WorldNotFound, "This realm has no world yet."), null);

        var parties = await EnsureFirstAsync(gameInstanceId, userId, world);
        var standing = await _tavern.RosterStandingAsync(gameInstanceId, userId);
        if (!CompanyRules.CanForm(parties.Count, standing.Cap))
        {
            return (new PartyOutcome(PartyError.TooManyCompanies,
                $"You can lead {CompanyRules.MaxCompanies(standing.Cap)} companies with a roster of {standing.Cap}. " +
                "A larger roster - more land, or slots bought at the Tavern - lets you form another."), null);
        }

        int ordinal = parties.Count + 1;
        var party = new PlayerParty
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            Name = CompanyRules.DefaultName(ordinal),
            Banner = CompanyRules.DefaultBanner(ordinal),
            SortOrder = parties.Count == 0 ? 0 : parties.Max(p => p.SortOrder) + 1,
            Season = _mapSeason,
        };
        StandAtCapital(party, world, userId);

        var check = await ApplyAsync(party, request.Name, request.Banner, request.CharacterIds, parties, world, gameInstanceId, userId);
        if (!check.Succeeded) return (check, null);

        _context.PlayerParties.Add(party);
        await _context.SaveChangesAsync();
        _sessionLog.Log("PARTY-FORM", $"user={userId} party={party.Id} name=\"{party.Name}\" members={party.CharacterIdsJson}");
        return (check, await ResponseAsync(gameInstanceId, userId, world));
    }

    public Task<(PartyOutcome Outcome, PartiesResponse? Response)> UpdateAsync(
        Guid gameInstanceId, string userId, Guid partyId, PartyUpdateRequest request) =>
        OneMusterAtATimeAsync(_context, gameInstanceId, userId, () => UpdateCoreAsync(gameInstanceId, userId, partyId, request));

    private async Task<(PartyOutcome Outcome, PartiesResponse? Response)> UpdateCoreAsync(
        Guid gameInstanceId, string userId, Guid partyId, PartyUpdateRequest request)
    {
        if (request.SharedContractVersion != SharedContract.Version)
            return (Mismatch, null);

        var world = await LoadWorldAsync(gameInstanceId);
        if (world == null) return (new PartyOutcome(PartyError.WorldNotFound, "This realm has no world yet."), null);

        var parties = await EnsureFirstAsync(gameInstanceId, userId, world);
        var party = parties.FirstOrDefault(p => p.Id == partyId);
        if (party == null) return (new PartyOutcome(PartyError.PartyNotFound, "No such company."), null);

        // A company on the road keeps who it set out with; its name and colours may still change.
        if (request.CharacterIds != null && party.AutoMode)
            return (new PartyOutcome(PartyError.Busy, $"{party.Name} is on its own. STOP it to change who marches with it."), null);
        if (request.CharacterIds != null && party.State != CompanyState.Idle)
            return (new PartyOutcome(PartyError.Busy, $"{party.Name} is away. Change who marches with it when it is at rest."), null);

        var check = await ApplyAsync(party, request.Name, request.Banner, request.CharacterIds, parties, world, gameInstanceId, userId, swapping: true);
        if (!check.Succeeded) return (check, null);

        // UpdatedAt is the company's walk clock (WalkArriveAsync's floor is measured from it), and re-manning moves
        // nobody: stamping it here meant a leader swapped on a walk (the client saves the new leader at once) had every
        // arrival refused as too fast for the whole walk again, so a site's card never let it in (Mike, 2026-11-28).
        await _context.SaveChangesAsync();
        _sessionLog.Log("PARTY-SET", $"user={userId} party={party.Id} name=\"{party.Name}\" members={party.CharacterIdsJson}");
        return (check, await ResponseAsync(gameInstanceId, userId, world));
    }

    /// <summary>
    /// Disbands a company; its members are simply free. A player always keeps one, and a company that
    /// is away - on the road, in a fight, stationed - comes home before it can be disbanded.
    /// </summary>
    public Task<(PartyOutcome Outcome, PartiesResponse? Response)> DisbandAsync(
        Guid gameInstanceId, string userId, Guid partyId) =>
        OneMusterAtATimeAsync(_context, gameInstanceId, userId, () => DisbandCoreAsync(gameInstanceId, userId, partyId));

    private async Task<(PartyOutcome Outcome, PartiesResponse? Response)> DisbandCoreAsync(
        Guid gameInstanceId, string userId, Guid partyId)
    {
        var world = await LoadWorldAsync(gameInstanceId);
        if (world == null) return (new PartyOutcome(PartyError.WorldNotFound, "This realm has no world yet."), null);

        var parties = await EnsureFirstAsync(gameInstanceId, userId, world);
        var party = parties.FirstOrDefault(p => p.Id == partyId);
        if (party == null) return (new PartyOutcome(PartyError.PartyNotFound, "No such company."), null);
        if (parties.Count <= 1) return (new PartyOutcome(PartyError.LastCompany, "You always lead at least one company."), null);
        if (party.AutoMode)
            return (new PartyOutcome(PartyError.Busy, $"{party.Name} is on its own. STOP it first."), null);
        if (party.State != CompanyState.Idle)
            return (new PartyOutcome(PartyError.Busy, "A company can only be disbanded when it is at rest."), null);

        _context.PlayerParties.Remove(party);
        await _context.SaveChangesAsync();
        _sessionLog.Log("PARTY-DISBAND", $"user={userId} party={party.Id} name=\"{party.Name}\"");
        return (new PartyOutcome(PartyError.None), await ResponseAsync(gameInstanceId, userId, world));
    }

    /// <summary>
    /// Sends a company to a site in the region it stands in (§3). The server finds the route on the
    /// region's roads (<see cref="RegionRoadNetwork"/>, the one the client paints), times it
    /// (<see cref="TravelRules.Marched"/>) and stamps it. Nothing ticks: the company is
    /// noticed to have arrived by the first read after it does.
    /// </summary>
    public Task<(PartyOutcome Outcome, PartiesResponse? Response)> TravelAsync(
        Guid gameInstanceId, string userId, Guid partyId, PartyTravelRequest request) =>
        OneMusterAtATimeAsync(_context, gameInstanceId, userId, async () =>
        {
            // Their rows are held, as a siege's begin holds them (bases B10a): whichever comes second sees the other.
            await AutoFightService.HoldCompaniesAsync(_context, gameInstanceId, userId);
            await Concurrency.RefreshAsync<PlayerParty>(_context, p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
            return await TravelCoreAsync(gameInstanceId, userId, partyId, request);
        });

    private async Task<(PartyOutcome Outcome, PartiesResponse? Response)> TravelCoreAsync(
        Guid gameInstanceId, string userId, Guid partyId, PartyTravelRequest request)
    {
        if (request.SharedContractVersion != SharedContract.Version)
            return (Mismatch, null);

        var world = await LoadWorldAsync(gameInstanceId);
        if (world == null) return (new PartyOutcome(PartyError.WorldNotFound, "This realm has no world yet."), null);

        var parties = await EnsureFirstAsync(gameInstanceId, userId, world);
        var party = parties.FirstOrDefault(p => p.Id == partyId);
        if (party == null) return (new PartyOutcome(PartyError.PartyNotFound, "No such company."), null);
        if (party.AutoMode)
            return (new PartyOutcome(PartyError.Busy, $"{party.Name} is on its own and goes where it chooses. STOP it to lead it."), null);
        if (party.State != CompanyState.Idle)
            return (new PartyOutcome(PartyError.Busy, $"{party.Name} is already on the move."), null);

        var members = MarchingArmy.ReadIds(party.CharacterIdsJson);
        if (members.Count == 0) return (new PartyOutcome(PartyError.Empty, $"{party.Name} has nobody in it to send."), null);

        // Anyone tied up since they joined stays behind as far as the rules go: a company does not
        // march half-garrisoned.
        var commitments = await CommitmentsAsync(_context, world, gameInstanceId, userId);
        var committed = members.FirstOrDefault(commitments.ContainsKey);
        if (committed != null)
            return (new PartyOutcome(PartyError.CharacterCommitted,
                $"{committed} is {Describe(commitments[committed])}; take them out of {party.Name} first."), null);

        var regionId = SiteSpec.RegionIdOf(request.SiteId);
        if (string.IsNullOrEmpty(party.RegionId) || string.IsNullOrEmpty(party.SiteId))
            return (new PartyOutcome(PartyError.NoRoute, $"{party.Name} has nowhere to set out from."), null);
        if (string.Equals(request.SiteId, party.SiteId, StringComparison.Ordinal))
            return (new PartyOutcome(PartyError.AlreadyThere, $"{party.Name} is already there."), null);

        var purpose = await WhyNotPurposeAsync(gameInstanceId, userId, request.Purpose, request.SiteId);
        if (purpose != null) return (new PartyOutcome(PartyError.BadPurpose, purpose), null);

        var now = DateTime.UtcNow;
        // The Guided Path's march out is quick and safe (testers 2026-12-06): the path waits on it.
        bool marchOut = _firstSteps != null && await _firstSteps.IsMarchOutAsync(gameInstanceId, userId, regionId);
        var (refused, route, chance) = await DepartAsync(gameInstanceId, userId, world, parties, party, request.SiteId, now, 1.0,
            mayBeHome: true, marchOut ? GuidedPathRules.MarchSeconds : null);
        if (refused != null) return (refused, null);

        // The road is rolled now, once (§4): re-reading the journey cannot re-roll it, and the client
        // is not told until it strikes.
        party.AmbushAt = marchOut ? null : AmbushRules.Roll(chance, Dice);
        party.SecondAmbushAt = null;
        if (!string.IsNullOrEmpty(request.Purpose)) SetPurpose(party, request.Purpose, now);
        await _context.SaveChangesAsync();

        _sessionLog.Log("PARTY-TRAVEL",
            $"user={userId} party={party.Id} {party.FromSiteId}->{party.ToSiteId} regions={route!.Legs.Count} secs={route.Duration.TotalSeconds:F0}{(marchOut ? " march-out" : "")} " +
            $"ambush-chance={chance:F2} ambush={(party.AmbushAt.HasValue ? party.AmbushAt.Value.ToString("F2") : "none")} for={party.PurposeSiteId ?? "-"}");
        if (_firstSteps != null) await _firstSteps.RecordAsync(gameInstanceId, userId, FirstStepsRules.March);
        return (new PartyOutcome(PartyError.None), await ResponseAsync(gameInstanceId, userId, world));
    }

    // ---- Other Worlds (design earth-kingdom §2-§3, Unity repo) ----

    /// <summary>
    /// Sends a company through the portal into another world (§3). From the capital region only, at once (Mike,
    /// 2026-12-06), and only for a world this player has opened. The company then stands on no hex: its region and
    /// site are cleared, so nothing at home finds it, and its heroes are committed "abroad" until it is recalled.
    /// </summary>
    public Task<(PartyOutcome Outcome, PartiesResponse? Response)> PortalAsync(
        Guid gameInstanceId, string userId, Guid partyId, PartyPortalRequest request) =>
        OneMusterAtATimeAsync(_context, gameInstanceId, userId, () => PortalCoreAsync(gameInstanceId, userId, partyId, request));

    private async Task<(PartyOutcome Outcome, PartiesResponse? Response)> PortalCoreAsync(
        Guid gameInstanceId, string userId, Guid partyId, PartyPortalRequest request)
    {
        if (request.SharedContractVersion != SharedContract.Version)
            return (Mismatch, null);
        if (!OtherWorldRules.TryParseKey(request.World, out var target))
            return (new PartyOutcome(PartyError.SiteNotFound, "There is no such world."), null);
        var info = OtherWorldRules.Info(target);

        var world = await LoadWorldAsync(gameInstanceId);
        if (world == null) return (new PartyOutcome(PartyError.WorldNotFound, "This realm has no world yet."), null);

        var parties = await EnsureFirstAsync(gameInstanceId, userId, world);
        var party = parties.FirstOrDefault(p => p.Id == partyId);
        if (party == null) return (new PartyOutcome(PartyError.PartyNotFound, "No such company."), null);

        bool unlocked = await OtherWorldService.IsOpenAsync(_context, gameInstanceId, userId, target, WorldRegionBlob.ReadAllRegions(world),
            _underworld, _furnace);
        var capital = CapitalOf(world, userId);
        var members = MarchingArmy.ReadIds(party.CharacterIdsJson);
        bool inCapital = capital != null && party.WorldId == null
                         && string.Equals(party.RegionId, capital.RegionId, StringComparison.Ordinal);

        string? tooLow = await WhyTooLowAsync(_context, _logger, gameInstanceId, userId, info, members);
        var why = OtherWorldRules.WhyNotSend(party.Name, unlocked, party.State, party.AutoMode, party.CaravanQuestId != null,
            members.Count, inCapital, info.Name, tooLow);
        if (why != null)
        {
            var error = !unlocked ? PartyError.Sealed
                : party.State == CompanyState.Abroad ? PartyError.AlreadyThere
                : members.Count == 0 && !party.AutoMode && party.State == CompanyState.Idle && party.CaravanQuestId == null ? PartyError.Empty
                : party.AutoMode || party.State != CompanyState.Idle || party.CaravanQuestId != null ? PartyError.Busy
                : inCapital ? PartyError.TooLow : PartyError.NotInCapital;
            return (new PartyOutcome(error, why), null);
        }

        // A company does not step through half-garrisoned, as it does not march so.
        var commitments = await CommitmentsAsync(_context, world, gameInstanceId, userId);
        var committed = members.FirstOrDefault(commitments.ContainsKey);
        if (committed != null)
            return (new PartyOutcome(PartyError.CharacterCommitted,
                $"{committed} is {Describe(commitments[committed])}; take them out of {party.Name} first."), null);

        string from = party.SiteId ?? "";
        party.State = CompanyState.Abroad;
        party.WorldId = info.Key;
        party.RegionId = null;
        party.SiteId = null;
        ClearJourney(party);
        ClearPurpose(party);
        party.PledgedIdsJson = NoPledges;
        party.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        _sessionLog.Log("PARTY-PORTAL", $"user={userId} party={party.Id} from={from} into={info.Key}");
        return (new PartyOutcome(PartyError.None), await ResponseAsync(gameInstanceId, userId, world));
    }

    /// <summary>
    /// Brings a company home from another world: it stands at its capital's keep again, at once (§3). Its run of the Furnace ends, so it
    /// takes the realm's turn, as a run's pay does.
    /// </summary>
    public Task<(PartyOutcome Outcome, PartiesResponse? Response)> RecallAsync(
        Guid gameInstanceId, string userId, Guid partyId, PartyRecallRequest request) =>
        RealmLock.QueueAsync(_context, gameInstanceId, () => RecallCoreAsync(gameInstanceId, userId, partyId, request));

    private async Task<(PartyOutcome Outcome, PartiesResponse? Response)> RecallCoreAsync(
        Guid gameInstanceId, string userId, Guid partyId, PartyRecallRequest request)
    {
        if (request.SharedContractVersion != SharedContract.Version)
            return (Mismatch, null);

        var world = await LoadWorldAsync(gameInstanceId);
        if (world == null) return (new PartyOutcome(PartyError.WorldNotFound, "This realm has no world yet."), null);

        var parties = await EnsureFirstAsync(gameInstanceId, userId, world);
        var party = parties.FirstOrDefault(p => p.Id == partyId);
        if (party == null) return (new PartyOutcome(PartyError.PartyNotFound, "No such company."), null);
        if (party.WorldId == null)
            return (new PartyOutcome(PartyError.NotAbroad, $"{party.Name} is not beyond the map."), null);
        if (party.State != CompanyState.Abroad)
            return (new PartyOutcome(PartyError.Busy, $"{party.Name} is busy. Recall it when it is at rest."), null);

        string from = party.WorldId;
        StandAtCapital(party, world, userId);
        if (string.IsNullOrEmpty(party.SiteId))
            return (new PartyOutcome(PartyError.NoRoute, "You have no capital to come home to."), null);
        party.State = CompanyState.Idle;
        party.WorldId = null;
        ClearPurpose(party);
        party.UpdatedAt = DateTime.UtcNow;
        await FurnaceService.EndOpenAsync(_context, gameInstanceId, userId, DateTime.UtcNow, party.Id);
        await _context.SaveChangesAsync();

        _sessionLog.Log("PARTY-RECALL", $"user={userId} party={party.Id} from={from} to={party.SiteId}");
        return (new PartyOutcome(PartyError.None), await ResponseAsync(gameInstanceId, userId, world));
    }

    /// <summary>Forgets a journey's road and its ambushes: the company is not on one.</summary>
    private static void ClearJourney(PlayerParty party)
    {
        party.FromSiteId = null;
        party.ToSiteId = null;
        party.DepartedAt = null;
        party.ArrivesAt = null;
        party.RouteJson = null;
        party.AmbushAt = null;
        party.SecondAmbushAt = null;
        party.HaltedAt = null;
        party.AmbushRunId = null;
        party.AmbushRunStartedAt = null;
    }

    /// <summary>
    /// The heroes in this player's companies beyond the map (design earth-kingdom §2). They fight, garrison and march
    /// nowhere at home: <see cref="CommitmentsAsync"/> and <see cref="MarchingArmy.MusterAsync"/> count them as committed.
    /// </summary>
    public static async Task<HashSet<string>> AbroadIdsAsync(ApplicationDbContext context, Guid gameInstanceId, string userId)
    {
        var abroad = await context.PlayerParties.AsNoTracking()
            .Where(p => p.GameInstanceId == gameInstanceId && p.UserId == userId && p.WorldId != null)
            .Select(p => new { p.CharacterIdsJson, p.WorldId })
            .ToListAsync();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in abroad) ids.UnionWith(MarchingArmy.ReadIds(p.CharacterIdsJson));
        return ids;
    }

    /// <summary>
    /// A company sets out on foot in its region (Exploration spec, phase 1). Nothing moves: the company still stands
    /// where it is, as everyone else sees it. Only its clock is stamped (<see cref="PlayerParty.UpdatedAt"/>), and
    /// that is what <see cref="WalkArriveAsync"/>'s floor is measured from.
    /// </summary>
    public async Task<(PartyOutcome Outcome, PartiesResponse? Response)> WalkBeginAsync(
        Guid gameInstanceId, string userId, Guid partyId, PartyTravelRequest request)
    {
        var (refused, world, party) = await WalkerAsync(gameInstanceId, userId, partyId, request);
        if (refused != null) return (refused, null);
        if (!string.Equals(request.SiteId, party!.SiteId, StringComparison.Ordinal))
            return (new PartyOutcome(PartyError.NotInThisRegion, $"{party.Name} is not standing there."), null);

        party.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        _sessionLog.Log("PARTY-WALK", $"user={userId} party={party.Id} begin at {party.SiteId}");
        return (new PartyOutcome(PartyError.None), await ResponseAsync(gameInstanceId, userId, world!));
    }

    /// <summary>
    /// A walking company reaches a site of its region (Exploration spec §3.2): it now stands there, as after a
    /// march, so PvE begin, garrisons and quests work unchanged. Refused if too little time has passed since the
    /// company last changed to walk the shortest way there (<see cref="WalkRules.Floor"/>). Walking rolls no
    /// ambush (row 8), and the company stays in its region.
    /// </summary>
    public async Task<(PartyOutcome Outcome, PartiesResponse? Response)> WalkArriveAsync(
        Guid gameInstanceId, string userId, Guid partyId, PartyTravelRequest request)
    {
        var (refused, world, party) = await WalkerAsync(gameInstanceId, userId, partyId, request);
        if (refused != null) return (refused, null);
        if (string.Equals(request.SiteId, party!.SiteId, StringComparison.Ordinal))
            return (new PartyOutcome(PartyError.None), await ResponseAsync(gameInstanceId, userId, world!));

        var regions = WorldRegionBlob.ReadAllRegions(world!).ToList();
        var region = regions.FirstOrDefault(r => r.RegionId == party.RegionId);
        if (region == null) return (new PartyOutcome(PartyError.SiteNotFound, "That region is not in this world."), null);
        if (!string.Equals(SiteSpec.RegionIdOf(request.SiteId), region.RegionId, StringComparison.Ordinal))
            return (new PartyOutcome(PartyError.NotInThisRegion, "That place is in another region; march there instead."), null);

        var layout = RegionGenerator.Generate(region);
        var to = layout.FindSite(request.SiteId);
        var from = layout.FindSite(party.SiteId);
        if (!HordeRules.IsStanding(region, to)) return (new PartyOutcome(PartyError.SiteNotFound, "There is no such place in this region."), null);
        if (from == null) return (new PartyOutcome(PartyError.NoRoute, $"{party.Name} has nowhere to set out from."), null);

        var hexes = regions.Select(r => r.Hex).ToHashSet();
        var roads = RegionRoadNetwork.For(region, hexes.Contains);
        var cells = WalkRules.CellsBetween(roads, from.Cell, to.Cell);
        if (cells == null)
            return (new PartyOutcome(PartyError.NoRoute, "No open ground leads there from where the company stands."), null);

        var now = DateTime.UtcNow;
        var since = now - DateTime.SpecifyKind(party.UpdatedAt, DateTimeKind.Utc);
        var floor = WalkRules.Floor(cells.Value);
        if (since < floor)
            return (new PartyOutcome(PartyError.RunTooFast,
                $"{party.Name} cannot have walked there yet ({Math.Ceiling((floor - since).TotalSeconds):F0}s more)."), null);

        // Walked off from what it was sent for: somewhere else in the region is another errand.
        ClearPurpose(party);
        party.SiteId = to.SiteId;
        party.UpdatedAt = now;
        await _context.SaveChangesAsync();
        _sessionLog.Log("PARTY-WALK", $"user={userId} party={party.Id} {from.SiteId}->{to.SiteId} cells={cells:F1} secs={since.TotalSeconds:F0} floor={floor.TotalSeconds:F0}");
        return (new PartyOutcome(PartyError.None), await ResponseAsync(gameInstanceId, userId, world!));
    }

    /// <summary>A company that may walk: yours, idle at a site, out of auto mode, with someone in it.</summary>
    private async Task<(PartyOutcome? Refused, JsonNode? World, PlayerParty? Party)> WalkerAsync(
        Guid gameInstanceId, string userId, Guid partyId, PartyTravelRequest request)
    {
        if (request.SharedContractVersion != SharedContract.Version) return (Mismatch, null, null);
        var world = await LoadWorldAsync(gameInstanceId);
        if (world == null) return (new PartyOutcome(PartyError.WorldNotFound, "This realm has no world yet."), null, null);

        var parties = await EnsureFirstAsync(gameInstanceId, userId, world);
        var party = parties.FirstOrDefault(p => p.Id == partyId);
        if (party == null) return (new PartyOutcome(PartyError.PartyNotFound, "No such company."), null, null);
        if (party.AutoMode)
            return (new PartyOutcome(PartyError.Busy, $"{party.Name} is on its own. STOP it to walk with it."), null, null);
        if (party.State != CompanyState.Idle || string.IsNullOrEmpty(party.SiteId) || string.IsNullOrEmpty(party.RegionId))
            return (new PartyOutcome(PartyError.Busy, $"{party.Name} is on the road. Walk with it when it arrives."), null, null);
        if (MarchingArmy.ReadIds(party.CharacterIdsJson).Count == 0)
            return (new PartyOutcome(PartyError.Empty, $"{party.Name} has nobody in it to walk with."), null, null);
        return (null, world, party);
    }

    /// <summary>
    /// Sets a company out from a village with an Escort quest's caravan (Active Content F, phase 2): to the quest's
    /// destination, at the caravan's pace (<see cref="CaravanRules.Pace"/>), with an ambush on the road for certain
    /// and a second on an escort three hexes long (<see cref="CaravanRules.RollAmbushes"/>). The company must stand at the
    /// village that gave the quest; auto companies cannot take caravans (F8).
    /// </summary>
    public async Task<(PartyOutcome Outcome, PartiesResponse? Response)> EscortAsync(
        Guid gameInstanceId, string userId, Guid partyId, PartyEscortRequest request)
    {
        if (request.SharedContractVersion != SharedContract.Version) return (Mismatch, null);

        var world = await LoadWorldAsync(gameInstanceId);
        if (world == null) return (new PartyOutcome(PartyError.WorldNotFound, "This realm has no world yet."), null);

        var parties = await EnsureFirstAsync(gameInstanceId, userId, world);
        var party = parties.FirstOrDefault(p => p.Id == partyId);
        if (party == null) return (new PartyOutcome(PartyError.PartyNotFound, "No such company."), null);
        if (party.AutoMode)
            return (new PartyOutcome(PartyError.Busy, $"{party.Name} is on its own. Caravans are escorted by hand: STOP it first."), null);
        if (party.State != CompanyState.Idle)
            return (new PartyOutcome(PartyError.Busy, $"{party.Name} is already on the move."), null);

        var quest = await _context.PlayerQuests.FirstOrDefaultAsync(q => q.Id == request.QuestId
            && q.GameInstanceId == gameInstanceId && q.UserId == userId && q.HandedInAt == null && q.DoneAt == null);
        var offer = quest?.Offer;
        if (quest == null || offer == null || offer.Kind != QuestKind.Escort || string.IsNullOrEmpty(offer.DestinationSiteId))
            return (new PartyOutcome(PartyError.QuestNotFound, "There is no such caravan to escort."), null);
        if (parties.Any(p => p.CaravanQuestId == quest.Id))
            return (new PartyOutcome(PartyError.CaravanTaken, "Another of your companies already has that caravan."), null);
        // An elder's caravan waits at the elder's village; the Hall's at a village of the player's own (QuestRules.OriginOf).
        string origin = QuestRules.OriginOf(offer);
        if (!string.Equals(party.SiteId, origin, StringComparison.Ordinal))
            return (new PartyOutcome(PartyError.NotAtTheVillage, $"The caravan waits at its village. Bring {party.Name} there first."), null);

        var now = DateTime.UtcNow;
        var (refused, route, chance) = await DepartAsync(gameInstanceId, userId, world, parties, party, offer.DestinationSiteId, now, CaravanRules.Pace,
            mayBeHome: false);
        if (refused != null) return (refused, null);

        // Struck once, and twice on an escort three hexes long (Mike 2026-10-16).
        var regions = WorldRegionBlob.ReadAllRegions(world).ToList();
        var giverRegion = regions.FirstOrDefault(r => r.RegionId == SiteSpec.RegionIdOf(origin));
        var destinationRegion = regions.FirstOrDefault(r => r.RegionId == SiteSpec.RegionIdOf(offer.DestinationSiteId));
        int hexes = giverRegion == null || destinationRegion == null ? 1 : HexCoord.Distance(giverRegion.Hex, destinationRegion.Hex);
        var (first, second) = CaravanRules.RollAmbushes(hexes, Dice);
        party.AmbushAt = first;
        party.SecondAmbushAt = second;
        party.CaravanQuestId = quest.Id;
        party.CaravanWagons = CaravanRules.Wagons;
        party.CaravanPerfect = true;
        await _context.SaveChangesAsync();

        _sessionLog.Log("CARAVAN-ESCORT",
            $"user={userId} party={party.Id} quest={quest.Id} {party.FromSiteId}->{party.ToSiteId} regions={route.Legs.Count} " +
            $"secs={route.Duration.TotalSeconds:F0} hexes={hexes} ambush={first:F2} second={(second.HasValue ? second.Value.ToString("F2") : "none")}");
        return (new PartyOutcome(PartyError.None), await ResponseAsync(gameInstanceId, userId, world));
    }

    /// <summary>
    /// Plans and stamps a journey for an idle company from where it stands to <paramref name="toSiteId"/>: the route
    /// across the world (each region's walk stretched by its weather and by <paramref name="pace"/>), the clock, and the
    /// route's chance of an ambush. Rolling the ambush is the caller's. Refused with a reason, or the route and chance.
    /// It marches at <see cref="TravelRules.Marched"/>; <paramref name="mayBeHome"/> lets the quicker march home apply (not to a
    /// caravan). <paramref name="most"/>, when given, is the longest the journey may take (<see cref="TravelRules.Hurried"/>).
    /// </summary>
    private async Task<(PartyOutcome? Refused, RoutePlan? Route, double Chance)> DepartAsync(Guid gameInstanceId, string userId,
        JsonNode world, List<PlayerParty> parties, PlayerParty party, string toSiteId, DateTime now, double pace, bool mayBeHome, TimeSpan? most = null)
    {
        var regionId = SiteSpec.RegionIdOf(toSiteId);
        var regions = WorldRegionBlob.ReadAllRegions(world).ToList();
        var region = regions.FirstOrDefault(r => r.RegionId == regionId);
        var home = regions.FirstOrDefault(r => r.RegionId == party.RegionId);
        if (region == null || home == null) return (new PartyOutcome(PartyError.SiteNotFound, "That region is not in this world."), null, 0);

        var to = RegionGenerator.Generate(region).FindSite(toSiteId);
        if (!HordeRules.IsStanding(region, to)) return (new PartyOutcome(PartyError.SiteNotFound, "There is no such place in this region."), null, 0);
        var from = RegionGenerator.Generate(home).FindSite(party.SiteId);
        if (from == null) return (new PartyOutcome(PartyError.NoRoute, $"{party.Name} has nowhere to set out from."), null, 0);
        // Overrun land (Reclaiming row 1): the roads out are held until the region is taken back. Inside it, companies go where they like.
        // Wild land is not held this way: companies walk in and out of it (testers 2026-12-06).
        if (HordeRules.HoldsRoadsOut(home) && !string.Equals(region.RegionId, home.RegionId, StringComparison.Ordinal))
            return (new PartyOutcome(PartyError.NoRoute, HordeRules.RoadsHeld), null, 0);

        // Across the world, region by region, each walked on its own roads (§6, phase 4).
        var byHex = regions.GroupBy(r => r.Hex).ToDictionary(g => g.Key, g => g.First());
        WorldRegionData? RegionAt(HexCoord hex) => byHex.TryGetValue(hex, out var r) ? r : null;
        // A storm on the way slows the walk through it, by the hour the company sets out (Active Content C); a
        // caravan is slower everywhere (Active Content F).
        var weather = RegionConditionRules.TravelFactors(
            RegionConditionRules.For(gameInstanceId.ToString(), HarassmentRules.HourOf(now), regions));
        Func<string, double> walk = pace == 1.0 ? weather : id => (weather?.Invoke(id) ?? 1.0) * pace;
        var road = TravelRules.PlanRoute(RegionAt, home, from.Cell, region, to.Cell, walk);
        if (road == null)
            return (new PartyOutcome(PartyError.NoRoute, "No road or open ground leads there from where the company stands."), null, 0);
        var route = TravelRules.Marched(road, mayBeHome && TravelRules.IsHome(region, userId));
        if (most.HasValue) route = TravelRules.Hurried(route, most.Value);

        ClearPurpose(party);
        party.State = CompanyState.Travelling;
        party.FromSiteId = party.SiteId;
        party.RegionId = home.RegionId;   // where it is now; settled forward leg by leg as it walks
        party.ToSiteId = to.SiteId;
        party.SiteId = null;
        party.DepartedAt = now;
        party.ArrivesAt = now + route.Duration;
        party.RouteJson = JsonSerializer.Serialize(route.Legs);
        party.UpdatedAt = now;

        // Every region walked is a chance of its own, and one of the player's companies patrolling it makes it
        // safer (auto-fight.md §6). By the road, not the march: going faster is no safer.
        var byId = regions.ToDictionary(r => r.RegionId);
        var patrolled = parties.Where(p => p.AutoMode && AutoFightRules.Guards(p.AutoOrder, p.AutoStatus) && p.AutoRegionId != null)
            .Select(p => p.AutoRegionId!).ToHashSet(StringComparer.Ordinal);
        patrolled.UnionWith(regions.Where(r => r.IsOwnedByPlayer(userId) && GuardRules.IsGuarded(r)).Select(r => r.RegionId));
        // Hunting Season makes its region's road likelier to be struck (Active Content C), and so, twice over,
        // does an invasion (Invasions R4).
        var conditions = RegionConditionRules.For(gameInstanceId.ToString(), HarassmentRules.HourOf(now), regions);
        var invasions = await RiftService.InvasionsAsync(_context, gameInstanceId);
        double chance = AmbushRules.ChanceForRoute(road.Legs.Select(leg =>
        {
            var land = byId[leg.RegionId];
            var walked = TimeSpan.FromSeconds(leg.Seconds.Count > 0 ? leg.Seconds[^1] - leg.Seconds[0] : 0);
            double hunt = RegionConditionRules.AmbushChanceFactor(conditions.GetValueOrDefault(leg.RegionId))
                          * RiftRules.AmbushChanceFactor(invasions, leg.RegionId, now);
            return (land.Tier, land.IsOwnedByPlayer(userId), walked, patrolled.Contains(leg.RegionId), hunt);
        }));
        party.HaltedAt = null;
        party.AmbushRunId = null;
        party.AmbushRunStartedAt = null;
        return (null, route, chance);
    }

    /// <summary>
    /// The company of this player's standing at <paramref name="siteId"/>, at rest, or null. PvE begin
    /// asks this: you fight where you stand. Settles arrivals first.
    /// </summary>
    public static async Task<PlayerParty?> CompanyAtAsync(ApplicationDbContext context, Guid gameInstanceId,
        string userId, Guid partyId, string siteId)
    {
        var party = await context.PlayerParties
            .FirstOrDefaultAsync(p => p.Id == partyId && p.GameInstanceId == gameInstanceId && p.UserId == userId);
        if (party == null || party.AutoMode) return null;
        if (SettleArrival(party, DateTime.UtcNow)) await context.SaveChangesAsync();
        return party.State == CompanyState.Idle && string.Equals(party.SiteId, siteId, StringComparison.Ordinal)
            ? party
            : null;
    }

    /// <summary>
    /// The company of this player's at rest anywhere in <paramref name="regionId"/>, or null. A rift's
    /// sites are not places on the road, so a company fights one from wherever it stands in the region.
    /// </summary>
    public static async Task<PlayerParty?> CompanyInRegionAsync(ApplicationDbContext context, Guid gameInstanceId,
        string userId, Guid partyId, string regionId)
    {
        var party = await context.PlayerParties
            .FirstOrDefaultAsync(p => p.Id == partyId && p.GameInstanceId == gameInstanceId && p.UserId == userId);
        if (party == null || party.AutoMode) return null;
        if (SettleArrival(party, DateTime.UtcNow)) await context.SaveChangesAsync();
        return party.State == CompanyState.Idle && party.SiteId != null
               && string.Equals(SiteSpec.RegionIdOf(party.SiteId), regionId, StringComparison.Ordinal)
            ? party
            : null;
    }

    /// <summary>
    /// The company, if it may fight at the Riftborn's gate: at rest in its player's capital, as the portal asks of one to send
    /// through. Else why not, in the portal's words.
    /// </summary>
    public static async Task<(PlayerParty? Company, string? Why)> CompanyAtTheGateAsync(ApplicationDbContext context, JsonNode world,
        Guid gameInstanceId, string userId, Guid? partyId)
    {
        var party = partyId == null ? null : await context.PlayerParties
            .FirstOrDefaultAsync(p => p.Id == partyId && p.GameInstanceId == gameInstanceId && p.UserId == userId);
        if (party == null) return (null, "Choose a company to fight at the gate.");
        if (SettleArrival(party, DateTime.UtcNow)) await context.SaveChangesAsync();

        var capital = CapitalOf(world, userId);
        bool inCapital = capital != null && party.WorldId == null && string.Equals(party.RegionId, capital.RegionId, StringComparison.Ordinal);
        var why = OtherWorldRules.WhyNotSend(party.Name, true, party.State, party.AutoMode, party.CaravanQuestId != null,
            MarchingArmy.ReadIds(party.CharacterIdsJson).Count, inCapital, OtherWorldRules.Info(OtherWorld.Riftborn).Name);
        return why == null ? (party, null) : (null, why);
    }

    /// <summary>A company halted by an ambush or landed, noticed by a settle: its owner's letter.</summary>
    private readonly record struct RoadEvent(PlayerParty Party, LetterKind Kind, DateTime At, string? RegionId);

    /// <summary>
    /// The letters for what a settle noticed (the inbox), dated when it happened, not when it was noticed.
    /// Whoever's read noticed it, the letter goes to the company's owner.
    /// </summary>
    private async Task SendLettersAsync(Guid gameInstanceId, List<RoadEvent> events)
    {
        if (_letters == null) return;
        foreach (var e in events)
        {
            string what = e.Kind is LetterKind.CompanyAmbushed or LetterKind.CaravanAmbushed ? "ambushed" : "arrived";
            await _letters.SendAsync(gameInstanceId, e.Party.UserId, e.Kind, e.At, $"party:{e.Party.Id}:{what}:{e.At.Ticks}",
                e.RegionId, e.Party.Id.ToString(), detail: e.Party.Name);
        }
    }

    /// <summary>
    /// Settles a company on the road by the clock: halts it where its ambush strikes, or lands it where
    /// it was going (or back where it set out, if it turned round). Returns whether anything changed.
    /// What it noticed is added to <paramref name="events"/>, for the owner's letters.
    /// </summary>
    private static bool SettleArrival(PlayerParty party, DateTime now, List<RoadEvent>? events = null)
    {
        // A company in auto mode walks by its own replay (AutoFightService), which lands it itself.
        if (party.AutoMode) return false;
        if (party.State is not (CompanyState.Travelling or CompanyState.Returning)
            || party.DepartedAt == null || party.ArrivesAt == null)
            return false;

        if (party.State == CompanyState.Travelling && party.AmbushAt is double share)
        {
            var strikes = party.DepartedAt.Value + TimeSpan.FromTicks((long)((party.ArrivesAt.Value - party.DepartedAt.Value).Ticks * share));
            if (strikes <= now)
            {
                party.State = CompanyState.Ambushed;
                party.HaltedAt = strikes;
                party.RegionId = RegionAlong(party, strikes) ?? party.RegionId;
                party.UpdatedAt = now;
                // Raiders after a caravan's cargo are their own letter (Active Content F, phase 3).
                bool caravan = party.CaravanQuestId != null && party.CaravanWagons > 0;
                events?.Add(new RoadEvent(party, caravan ? LetterKind.CaravanAmbushed : LetterKind.CompanyAmbushed, strikes, party.RegionId));
                return true;
            }
        }

        if (party.ArrivesAt > now)
        {
            // Still walking: it is in whichever region it has reached, which the view lists it under.
            var along = RegionAlong(party, now);
            if (along == null || along == party.RegionId) return false;
            party.RegionId = along;
            party.UpdatedAt = now;
            return true;
        }

        var arrivedAt = party.ArrivesAt.Value;
        // A caravan brought home after a flight is let go: its quest stays in the log, to set out again. One that
        // reached its destination stays on the company until its quest is stamped (DeliverCaravansAsync).
        if (party.State == CompanyState.Returning && party.CaravanQuestId != null) ClearCaravan(party);
        party.State = CompanyState.Idle;
        party.SiteId = party.ToSiteId;
        if (!string.IsNullOrEmpty(party.ToSiteId)) party.RegionId = SiteSpec.RegionIdOf(party.ToSiteId);
        // A caravan that got through says so in its own letter (CaravanDelivered), not as a plain arrival.
        if (party.CaravanQuestId == null)
            events?.Add(new RoadEvent(party, LetterKind.CompanyArrived, arrivedAt, party.RegionId));
        party.AmbushAt = null;
        party.SecondAmbushAt = null;
        party.HaltedAt = null;
        party.AmbushRunId = null;
        party.AmbushRunStartedAt = null;
        party.FromSiteId = null;
        party.ToSiteId = null;
        party.DepartedAt = null;
        party.ArrivesAt = null;
        party.RouteJson = null;
        party.UpdatedAt = now;
        return true;
    }

    private static void ClearCaravan(PlayerParty party)
    {
        party.CaravanQuestId = null;
        party.CaravanWagons = 0;
        party.CaravanPerfect = false;
    }

    /// <summary>
    /// Stamps the Escort quests whose caravans have arrived (Active Content F): a company at rest still holding a caravan
    /// has delivered it, so its quest is done, with the wagons that got through as its progress and whether every fight
    /// was perfect. Then the company lets the caravan go, and its owner has a letter (phase 3). Run after any settle;
    /// safe to run again.
    /// </summary>
    public static async Task<int> DeliverCaravansAsync(ApplicationDbContext context, IEnumerable<PlayerParty> parties, ISessionLog? log,
        LetterService? letters = null)
    {
        int delivered = 0, released = 0;
        var now = DateTime.UtcNow;
        var arrivals = new List<(PlayerParty Party, PlayerQuest Quest)>();
        foreach (var party in parties.Where(p => p.State == CompanyState.Idle && p.CaravanQuestId != null).ToList())
        {
            var quest = await context.PlayerQuests.FirstOrDefaultAsync(q => q.Id == party.CaravanQuestId
                && q.GameInstanceId == party.GameInstanceId && q.UserId == party.UserId && q.HandedInAt == null);
            if (quest != null && quest.DoneAt == null && party.CaravanWagons > 0)
            {
                quest.Progress = Math.Min(CaravanRules.Wagons, party.CaravanWagons);
                quest.Perfect = party.CaravanPerfect && party.CaravanWagons >= CaravanRules.Wagons;
                quest.DoneAt = now;
                delivered++;
                arrivals.Add((party, quest));
                log?.Log("CARAVAN-DELIVERED", $"user={party.UserId} party={party.Id} quest={quest.Id} wagons={quest.Progress} perfect={quest.Perfect}");
            }
            ClearCaravan(party);
            party.UpdatedAt = now;
            released++;
        }
        if (released > 0) await context.SaveChangesAsync();

        if (letters != null)
        {
            foreach (var (party, quest) in arrivals)
            {
                await letters.SendAsync(party.GameInstanceId, party.UserId, LetterKind.CaravanDelivered, quest.DoneAt ?? now,
                    $"caravan:{quest.Id}:delivered", party.RegionId, quest.Id.ToString(),
                    detail: $"{party.Name}|{quest.Progress}|{(quest.Perfect ? 1 : 0)}");
            }
        }
        return delivered;
    }

    /// <summary>
    /// Settles this player's caravan companies by the clock and stamps any that have delivered (the quest book asks
    /// before it answers, so a caravan that arrived while nobody looked is done when the log is read).
    /// </summary>
    public static async Task SettleCaravansAsync(ApplicationDbContext context, Guid gameInstanceId, string userId, ISessionLog? log,
        LetterService? letters = null)
    {
        var carrying = await context.PlayerParties
            .Where(p => p.GameInstanceId == gameInstanceId && p.UserId == userId && p.CaravanQuestId != null)
            .ToListAsync();
        if (carrying.Count == 0) return;
        var now = DateTime.UtcNow;
        bool changed = false;
        foreach (var p in carrying) changed |= SettleArrival(p, now);
        if (changed) await context.SaveChangesAsync();
        await DeliverCaravansAsync(context, carrying, log, letters);
    }

    /// <summary>A company lets go of a caravan whose quest was given up: it walks on as an ordinary company.</summary>
    public static async Task DropCaravanAsync(ApplicationDbContext context, Guid gameInstanceId, string userId, Guid questId)
    {
        var parties = await context.PlayerParties
            .Where(p => p.GameInstanceId == gameInstanceId && p.UserId == userId && p.CaravanQuestId == questId)
            .ToListAsync();
        foreach (var p in parties)
        {
            ClearCaravan(p);
            p.SecondAmbushAt = null;
        }
        if (parties.Count > 0) await context.SaveChangesAsync();
    }

    /// <summary>
    /// A journey's route as stored: its legs, region by region (<see cref="RouteLeg"/>). A route written
    /// before 1.35.0 (one region's cells, no legs) reads as none; the company still lands on time.
    /// </summary>
    internal static List<RouteLeg> LegsOf(PlayerParty p)
    {
        if (string.IsNullOrEmpty(p.RouteJson) || !p.RouteJson.TrimStart().StartsWith("[")) return new List<RouteLeg>();
        try { return JsonSerializer.Deserialize<List<RouteLeg>>(p.RouteJson) ?? new List<RouteLeg>(); }
        catch (JsonException) { return new List<RouteLeg>(); }
    }

    /// <summary>The region a company on the road is in at <paramref name="at"/>, or null if its route is unknown.</summary>
    internal static string? RegionAlong(PlayerParty p, DateTime at)
    {
        if (p.DepartedAt == null) return null;
        var legs = LegsOf(p);
        int leg = RoutePlan.LegAt(legs, (at - p.DepartedAt.Value).TotalSeconds);
        return leg < 0 ? null : legs[leg].RegionId;
    }

    private static JourneyDto? JourneyOf(PlayerParty p)
    {
        if (p.State is not (CompanyState.Travelling or CompanyState.Returning or CompanyState.Ambushed)
            || p.DepartedAt == null || p.ArrivesAt == null || p.RouteJson == null)
            return null;
        return new JourneyDto(p.FromSiteId ?? "", p.ToSiteId ?? "",
            DateTime.SpecifyKind(p.DepartedAt.Value, DateTimeKind.Utc), DateTime.SpecifyKind(p.ArrivesAt.Value, DateTimeKind.Utc),
            LegsOf(p),
            p.HaltedAt is DateTime halted ? DateTime.SpecifyKind(halted, DateTimeKind.Utc) : null);
    }

    // -----------------------------------------------------------------
    // Ambushes (§4, phase 3)
    // -----------------------------------------------------------------

    /// <summary>
    /// Opens a run against the warband that has halted a company. The company stays halted - if the
    /// player never finishes the fight they can open it again, or flee.
    /// </summary>
    public async Task<(PartyOutcome Outcome, AmbushFightResponse? Response)> FightAmbushAsync(
        Guid gameInstanceId, string userId, Guid partyId, AmbushOrderRequest request)
    {
        if (request.SharedContractVersion != SharedContract.Version) return (Mismatch, null);

        var world = await LoadWorldAsync(gameInstanceId);
        if (world == null) return (new PartyOutcome(PartyError.WorldNotFound, "This realm has no world yet."), null);

        var parties = await EnsureFirstAsync(gameInstanceId, userId, world);
        var party = parties.FirstOrDefault(p => p.Id == partyId);
        if (party == null) return (new PartyOutcome(PartyError.PartyNotFound, "No such company."), null);
        if (party.State != CompanyState.Ambushed)
            return (new PartyOutcome(PartyError.NotAmbushed, $"Nobody has {party.Name} halted."), null);

        var ambush = AmbushOf(party, world, await RiftService.InvasionsAsync(_context, gameInstanceId));
        if (ambush == null) return (new PartyOutcome(PartyError.SiteNotFound, "The road it was on is no longer in this world."), null);

        var fighters = MarchingArmy.ReadIds(party.CharacterIdsJson);
        var why = await WhyCannotFightAsync(_context, _logger, world, gameInstanceId, userId, fighters);
        if (why != null) return (new PartyOutcome(PartyError.CharacterCommitted, why), null);

        var now = DateTime.UtcNow;
        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            // Not a site: nothing is conquered, and a PvE claim naming it finds no site and closes it.
            LocationId = $"ambush:{party.Id}",
            LocationType = -1,
            FighterIdsJson = MarchingArmy.WriteIds(fighters),
            StartedAt = now,
        };
        // What it drops, decided now (ClickUp 32, phase 2): the fight shows these and the claim grants them.
        var drops = PlanAmbushDrops(ambush, IsCaravan(party), await RealmRarities.OddsAsync(_context, gameInstanceId));
        WorldPveService.StoreDrops(run, drops);
        var studies = RunStudies.Of(userId, WorldRegionBlob.ReadAllRegions(world).ToList(), now);
        WorldPveService.StoreStudies(run, studies);
        _context.PveRuns.Add(run);

        party.AmbushRunId = run.Id;
        party.AmbushRunStartedAt = now;
        party.UpdatedAt = now;
        await _context.SaveChangesAsync();

        _sessionLog.Log("AMBUSH-FIGHT", $"user={userId} party={party.Id} run={run.Id} level={ambush.Level} waves={ambush.Waves} " +
            $"drops={drops.Count(d => d.Item != null)}+{drops.Count(d => d.Item == null)}");
        return (new PartyOutcome(PartyError.None),
            new AmbushFightResponse(run.Id, ambush, await ResponseAsync(gameInstanceId, userId, world), drops, studies));
    }

    private static bool IsCaravan(PlayerParty party) => party.CaravanQuestId != null && party.CaravanWagons > 0;

    /// <summary>
    /// What a road fight drops (ClickUp 32, phase 2), numbered as the fight the client stages: an ambush is <see cref="SkirmishWaves"/>
    /// waves of a tier-1 open field, a caravan fight <see cref="CaravanRules.Waves"/> waves at its tier. Either keeps half (the skirmish's share),
    /// cut here so that what falls is what is kept.
    /// </summary>
    internal List<RunDrop> PlanAmbushDrops(AmbushDto ambush, bool caravan, RarityOdds odds = RarityOdds.Worlds)
    {
        var plan = RunDropPlan.Roll(Math.Max(1, ambush.Level), caravan ? CaravanRules.Tier : AmbushRules.SkirmishTier,
            _content.RunTuning, _content.DroppableItems, _content.Materials, Dice, LocationType.Portal,
            waves: caravan ? CaravanRules.Waves : SkirmishWaves, odds: odds);
        return RunDropPlan.Kept(plan, AmbushRules.RewardShare, Dice);
    }

    /// <summary>The enemies a road fight's plan numbers: what its claim's kills are held to.</summary>
    internal int AmbushEnemies(bool caravan) => caravan
        ? RunDropPlan.OpenFieldEnemies(_content.RunTuning, CaravanRules.Tier, CaravanRules.Waves)
        : RunDropPlan.OpenFieldEnemies(_content.RunTuning, AmbushRules.SkirmishTier, SkirmishWaves);

    /// <summary>Turns a halted company back the way it came (Mike: fight or flee).</summary>
    public async Task<(PartyOutcome Outcome, PartiesResponse? Response)> FleeAmbushAsync(
        Guid gameInstanceId, string userId, Guid partyId, AmbushOrderRequest request)
    {
        if (request.SharedContractVersion != SharedContract.Version) return (Mismatch, null);

        var world = await LoadWorldAsync(gameInstanceId);
        if (world == null) return (new PartyOutcome(PartyError.WorldNotFound, "This realm has no world yet."), null);

        var parties = await EnsureFirstAsync(gameInstanceId, userId, world);
        var party = parties.FirstOrDefault(p => p.Id == partyId);
        if (party == null) return (new PartyOutcome(PartyError.PartyNotFound, "No such company."), null);
        if (party.State != CompanyState.Ambushed)
            return (new PartyOutcome(PartyError.NotAmbushed, $"Nobody has {party.Name} halted."), null);

        TurnBack(party, DateTime.UtcNow, SetOutFromHome(party, world, userId));
        await _context.SaveChangesAsync();

        _sessionLog.Log("AMBUSH-FLEE", $"user={userId} party={party.Id} back-to={party.ToSiteId}");
        return (new PartyOutcome(PartyError.None), await ResponseAsync(gameInstanceId, userId, world));
    }

    /// <summary>
    /// HALTs a company on the road (testers; Mike, 2026-12-06): it stops where it has got to, at the nearest site of
    /// the region it has reached (<see cref="TravelRules.HaltSite"/>), at rest, to be sent anywhere from there or walked.
    /// A caravan cannot be left on the road, and an auto company walks by its own orders.
    /// </summary>
    public async Task<(PartyOutcome Outcome, PartiesResponse? Response)> HaltAsync(
        Guid gameInstanceId, string userId, Guid partyId, AmbushOrderRequest request)
    {
        if (request.SharedContractVersion != SharedContract.Version) return (Mismatch, null);

        var world = await LoadWorldAsync(gameInstanceId);
        if (world == null) return (new PartyOutcome(PartyError.WorldNotFound, "This realm has no world yet."), null);

        var parties = await EnsureFirstAsync(gameInstanceId, userId, world);
        var party = parties.FirstOrDefault(p => p.Id == partyId);
        if (party == null) return (new PartyOutcome(PartyError.PartyNotFound, "No such company."), null);
        var now = DateTime.UtcNow;
        SettleArrival(party, now);
        if (party.AutoMode)
            return (new PartyOutcome(PartyError.Busy, $"{party.Name} is on its own. STOP it first."), null);
        if (party.State == CompanyState.Ambushed)
            return (new PartyOutcome(PartyError.Busy, $"{party.Name} is halted by an ambush: fight or flee."), null);
        if (party.State is not (CompanyState.Travelling or CompanyState.Returning) || party.DepartedAt == null)
            return (new PartyOutcome(PartyError.NotMarching, $"{party.Name} is not on the road."), null);
        if (party.CaravanQuestId != null && party.CaravanWagons > 0)
            return (new PartyOutcome(PartyError.Busy, "A caravan cannot be left on the road. See it through, or give up the quest."), null);

        var along = TravelRules.CellAlong(LegsOf(party), (now - party.DepartedAt.Value).TotalSeconds);
        var legs = LegsOf(party);
        var regionId = along is { } a ? legs[a.Leg].RegionId : party.RegionId;
        var region = WorldRegionBlob.ReadAllRegions(world).FirstOrDefault(r => r.RegionId == regionId);
        var site = region == null ? null
            : TravelRules.HaltSite(RegionGenerator.Generate(region), along?.Cell ?? default, party.ToSiteId ?? "", region);
        if (site == null)
            return (new PartyOutcome(PartyError.NoRoute, $"{party.Name} has nowhere to stop here."), null);

        string? was = party.ToSiteId;
        ClearPurpose(party);
        party.State = CompanyState.Idle;
        party.SiteId = site.SiteId;
        party.RegionId = SiteSpec.RegionIdOf(site.SiteId);
        party.FromSiteId = null;
        party.ToSiteId = null;
        party.DepartedAt = null;
        party.ArrivesAt = null;
        party.RouteJson = null;
        party.AmbushAt = null;
        party.SecondAmbushAt = null;
        party.HaltedAt = null;
        party.AmbushRunId = null;
        party.AmbushRunStartedAt = null;
        party.UpdatedAt = now;
        await _context.SaveChangesAsync();

        _sessionLog.Log("PARTY-HALT", $"user={userId} party={party.Id} bound-for={was} stopped-at={site.SiteId}");
        return (new PartyOutcome(PartyError.None), await ResponseAsync(gameInstanceId, userId, world));
    }

    /// <summary>
    /// Settles an ambush fight. Won: half of a tier-1 run at the land's level, and the company marches
    /// on. Lost: nothing, the company turns back, and its fighters are Bloodied. Neither conquers, recruits or restores anything.
    /// </summary>
    public async Task<(PartyOutcome Outcome, AmbushClaimResponse? Response)> ClaimAmbushAsync(
        Guid gameInstanceId, string userId, Guid partyId, AmbushClaimRequest request)
    {
        // Settled once, and whole (epic review, 2026-12-10): the run is marked claimed and saved before anything is paid,
        // and ClaimedAt is a concurrency token, so of two settles sent at once the second is refused; in one transaction,
        // so a grant failing part-way leaves the fight to settle again.
        try
        {
            // It may be the deed that reaches the realm's goal (see QuestService.HandInAsync).
            return await RealmLock.QueueAsync(_context, gameInstanceId, async () =>
            {
                await AutoFightService.HoldCompaniesAsync(_context, gameInstanceId, userId);
                return await ClaimAmbushCoreAsync(gameInstanceId, userId, partyId, request);
            }, ofThisSeason: true);
        }
        catch (DbUpdateConcurrencyException race) when (race.Entries.FirstOrDefault(e => e.Entity is PveRun)?.Entity is PveRun lost)
        {
            _context.ChangeTracker.Clear();
            if (await Seasons.TurnedSinceAsync(_context, gameInstanceId, lost.StartedAt)) throw new SeasonTurnedException(gameInstanceId, race);
            return (new PartyOutcome(PartyError.RunNotFound, "That fight has already been settled."), null);
        }
    }

    private async Task<(PartyOutcome Outcome, AmbushClaimResponse? Response)> ClaimAmbushCoreAsync(
        Guid gameInstanceId, string userId, Guid partyId, AmbushClaimRequest request)
    {
        if (request.SharedContractVersion != SharedContract.Version) return (Mismatch, null);

        var world = await LoadWorldAsync(gameInstanceId);
        if (world == null) return (new PartyOutcome(PartyError.WorldNotFound, "This realm has no world yet."), null);

        var parties = await EnsureFirstAsync(gameInstanceId, userId, world);
        var party = parties.FirstOrDefault(p => p.Id == partyId);
        if (party == null) return (new PartyOutcome(PartyError.PartyNotFound, "No such company."), null);
        if (party.State != CompanyState.Ambushed || party.AmbushRunId != request.RunId)
            return (new PartyOutcome(PartyError.RunNotFound, "That fight is not this company's."), null);

        var run = await _context.PveRuns.FirstOrDefaultAsync(r =>
            r.Id == request.RunId && r.GameInstanceId == gameInstanceId && r.UserId == userId && r.ClaimedAt == null);
        if (run == null) return (new PartyOutcome(PartyError.RunNotFound, "That fight has already been settled."), null);

        var now = DateTime.UtcNow;
        var elapsed = now - run.StartedAt;
        bool caravan = party.CaravanQuestId != null && party.CaravanWagons > 0;
        var fastest = caravan ? TimeSpan.FromSeconds(CaravanRules.MinimumFightSeconds) : WorldPveService.MinimumRunDuration;
        if (request.Won && elapsed < fastest)
            return (new PartyOutcome(PartyError.RunTooFast, "That fight ended implausibly fast."), null);

        var ambush = AmbushOf(party, world, await RiftService.InvasionsAsync(_context, gameInstanceId));
        // A caravan fight is won with at least one wagon standing, never more than it began with (a report, held).
        int wagons = caravan ? Math.Max(0, Math.Min(party.CaravanWagons, request.WagonsStanding ?? 0)) : 0;
        int tier = caravan ? CaravanRules.Tier : AmbushRules.SkirmishTier;
        run.ClaimedAt = now;
        party.AmbushRunId = null;
        party.AmbushRunStartedAt = null;
        // Its own save, before any grant: a grant's save retries on a lost race and would reload the run and pay anyway.
        await _context.SaveChangesAsync();

        long experience = 0, gold = 0, balance = 0;
        string? lostCaravanIn = null;
        var items = new List<StateManagement.Models.ItemSaveData>();
        var materials = new List<MaterialGrant>();
        bool won = request.Won && elapsed <= WorldPveService.RunExpiry && ambush != null && (!caravan || wagons > 0);

        if (won)
        {
            // Priced as the smallest run there is, at the land's level, and paid at a share: a road
            // skirmish is not a dungeon.
            var full = RunRewardCalculator.Calculate(ambush!.Level, tier,
                _content.RunTuning, _content.DroppableItems, Dice);
            // Struck in Hunting Season: it pays more (Active Content C), by the hour it struck.
            double hunt = RegionConditionRules.AmbushRewardFactor(RegionConditionRules.At(gameInstanceId.ToString(),
                AmbushRegionOf(party, world), party.HaltedAt ?? now, WorldRegionBlob.ReadAllRegions(world)));
            experience = (long)Math.Round(full.Experience * AmbushRules.RewardShare * hunt);
            gold = GoldRules.GoldForClear(experience);
            // The experience study, as it was when the fight began (bases B9b): after the gold, which never changes with it.
            experience = RunStudies.Lift(experience, WorldPveService.StudiesOf(run)?.Experience ?? 0);
            // Gear and materials (ClickUp 32, phase 2): the fight's plan up to the kills made, already cut to the share.
            // A fight opened before 1.98.0 has none and is rolled here as before.
            var plan = WorldPveService.DropsOf(run);
            if (plan != null)
            {
                int kills = RunDropPlan.ClampKills(request.KillCount ?? 0, AmbushEnemies(caravan));
                var reached = RunDropPlan.Reached(plan, kills);
                items = RunDropPlan.Items(reached);
                materials = RunDropPlan.Materials(reached)
                    .Select(m => new MaterialGrant { MaterialName = m.MaterialName, Quantity = (int)Math.Round(m.Quantity * hunt) })
                    .Where(m => m.Quantity > 0)
                    .ToList();
                _logger.LogInformation("Ambush run {RunId}: {Kills} kill(s) reached {Items} item(s) and {Materials} material(s) of its plan.",
                    run.Id, kills, items.Count, materials.Sum(m => m.Quantity));
            }
            else
            {
                items = full.Items.Where(_ => Dice.NextDouble() < AmbushRules.RewardShare).ToList();
                materials = MaterialRewardCalculator.Calculate(ambush.Level, tier,
                        _content.RunTuning, _content.Materials, Dice)
                    .Select(m => new MaterialGrant { MaterialName = m.MaterialName, Quantity = (int)Math.Round(AmbushRules.Share(m.Quantity, Dice) * hunt) })
                    .Where(m => m.Quantity > 0)
                    .ToList();
            }

            await _wallet.GrantAsync(gameInstanceId, userId, materials, $"ambush run={run.Id}");
            await _items.GrantAsync(gameInstanceId, userId, items, $"ambush run={run.Id}");
            balance = await _gold.GrantAsync(gameInstanceId, userId, gold, $"ambush run={run.Id}");
            await _gold.AddExperienceAsync(gameInstanceId, userId, experience);

            // On it goes, from where it stood. It will not be stopped twice on one road - unless it is a caravan's
            // long road, whose second ambush comes later (Active Content F).
            var shift = now - (party.HaltedAt ?? now);
            party.DepartedAt += shift;
            party.ArrivesAt += shift;
            party.AmbushAt = caravan ? party.SecondAmbushAt : null;
            party.SecondAmbushAt = null;
            party.HaltedAt = null;
            party.State = CompanyState.Travelling;
            if (caravan)
            {
                party.CaravanWagons = wagons;
                party.CaravanPerfect = party.CaravanPerfect && request.Perfect == true && wagons >= CaravanRules.Wagons;
            }
        }
        else
        {
            // A lost caravan is gone, cargo and errand alike (F6: a loss pays nothing): its quest is struck from the log.
            if (caravan)
            {
                var lost = await _context.PlayerQuests.FirstOrDefaultAsync(q => q.Id == party.CaravanQuestId && q.HandedInAt == null);
                if (lost != null) _context.PlayerQuests.Remove(lost);
                _sessionLog.Log("CARAVAN-LOST", $"user={userId} party={party.Id} quest={party.CaravanQuestId}");
                lostCaravanIn = AmbushRegionOf(party, world) ?? party.RegionId ?? "";
                ClearCaravan(party);
            }
            // A lost ambush turns the company back, its fighters Bloodied (BloodiedRules).
            TurnBack(party, now, SetOutFromHome(party, world, userId));
            await AutoFightService.BloodyAsync(_context, gameInstanceId, userId, MarchingArmy.ReadIds(run.FighterIdsJson), now);
        }

        party.UpdatedAt = now;
        await _context.SaveChangesAsync();

        // The cargo is gone: its owner's letter (phase 3). The player saw it fall, but the inbox keeps the record.
        if (lostCaravanIn != null && _letters != null)
            await _letters.SendAsync(gameInstanceId, userId, LetterKind.CaravanLost, now, $"caravan:{run.Id}:lost",
                lostCaravanIn.Length > 0 ? lostCaravanIn : null, party.Id.ToString(), detail: party.Name);

        // Quests: an ambush fought off, where it struck, and the kills, held to a skirmish's plan.
        if (won && _quests != null)
        {
            var struck = WorldRegionBlob.ReadAllRegions(world)
                .FirstOrDefault(r => r.RegionId == SiteSpec.RegionIdOf(ambush!.SiteId));
            // Beaten in a storm, it counts twice for an Ambush quest (Active Content C, phase 2).
            var weather = RegionConditionRules.At(gameInstanceId.ToString(), struck?.RegionId ?? "", party.HaltedAt ?? now,
                WorldRegionBlob.ReadAllRegions(world));
            await _quests.RecordAsync(gameInstanceId, userId, new QuestDeed
            {
                RegionId = struck?.RegionId,
                AmbushWon = true,
                AmbushCount = RegionConditionRules.AmbushQuestCount(weather),
                Kills = struck == null ? new Dictionary<string, int>()
                    : new Dictionary<string, int>(_quests.ClampKills(request.Kills,
                        ambush!.Riftborn?.DonorBiome ?? struck.Biome, tier, null))
            });
        }

        _sessionLog.Log("AMBUSH-CLAIM",
            $"user={userId} party={party.Id} run={run.Id} won={won} xp={experience} gold={gold} items={items.Count} materials={materials.Sum(m => m.Quantity)}" +
            (caravan ? $" caravan wagons={wagons} perfect={request.Perfect == true} next={(party.AmbushAt.HasValue ? "second ambush" : "on to deliver")}" : ""));
        return (new PartyOutcome(PartyError.None), new AmbushClaimResponse(
            won, experience, items, materials, gold, balance, await ResponseAsync(gameInstanceId, userId, world),
            await RealmLevels.CapAsync(_context, gameInstanceId)));
    }

    /// <summary>Whether the journey this company is on began in its player's own capital region.</summary>
    private static bool SetOutFromHome(PlayerParty party, JsonNode world, string userId)
    {
        var from = SiteSpec.RegionIdOf(party.FromSiteId);
        return TravelRules.IsHome(WorldRegionBlob.ReadAllRegions(world).FirstOrDefault(r => r.RegionId == from), userId);
    }

    /// <summary>
    /// Sends a halted company back where it set out, over every cell it walked - across each border it
    /// crossed - as fast as it came, and no slower than a march home may be when <paramref name="home"/> is where it set
    /// out (auto mode, which keeps the road's own pace, leaves it false).
    /// </summary>
    internal static void TurnBack(PlayerParty party, DateTime now, bool home = false)
    {
        double halted = party.DepartedAt == null ? 0 : ((party.HaltedAt ?? now) - party.DepartedAt.Value).TotalSeconds;
        var back = AmbushRules.RouteBack(LegsOf(party), halted);
        if (home && back.Count > 0) back = TravelRules.Hurried(new RoutePlan(back), TravelRules.LongestMarchHome).Legs.ToList();
        var lastLeg = back.Count > 0 ? back[^1] : null;
        double walk = lastLeg != null && lastLeg.Seconds.Count > 0 ? lastLeg.Seconds[^1] : 0;

        var origin = party.FromSiteId;
        ClearPurpose(party);
        party.State = CompanyState.Returning;
        party.FromSiteId = party.ToSiteId;   // turned back from the road to here
        party.ToSiteId = origin;
        party.DepartedAt = now;
        party.ArrivesAt = now + TimeSpan.FromSeconds(Math.Max(5, walk));
        party.RouteJson = JsonSerializer.Serialize(back);
        if (back.Count > 0) party.RegionId = back[0].RegionId;
        party.AmbushAt = null;
        party.SecondAmbushAt = null;
        party.HaltedAt = null;
        party.AmbushRunId = null;
        party.AmbushRunStartedAt = null;
    }

    /// <summary>
    /// The warband that has a company halted, or null when it is not ambushed. Fought at the level of
    /// the land it happened in, as the smallest run there is: a tier-1 site's waves, no boss. In the
    /// region it was bound for, that is its destination's level; in a region it was passing through,
    /// the level of that region's sites. The site named is one in that region, which is what gives
    /// the fight its biome and brings the player back there after.
    /// </summary>
    ///
    /// <para>Struck in a region under invasion at that moment (Invasions R4), the warband is Riftborn: the rift's
    /// donor roster and its first mutator. It pays as any ambush does.</para>
    private static AmbushDto? AmbushOf(PlayerParty p, JsonNode world, IReadOnlyList<Invasion> invasions)
    {
        if (p.State != CompanyState.Ambushed || string.IsNullOrEmpty(p.ToSiteId)) return null;
        var destination = WorldRegionBlob.ResolveSite(world, p.ToSiteId);
        if (destination == null) return null;

        AmbushDto Riftborn(AmbushDto dto, WorldRegionData struck)
        {
            var invasion = p.HaltedAt is DateTime at ? RiftRules.InvasionAt(invasions, struck.RegionId, at) : null;
            // In land the Riftborn hold, a tier up too (rift-fights §3); the client knows them from the land (RiftFight.OfLand).
            if (invasion == null && FactionStrengthRules.Holds(FactionId.Riftborn, struck))
                return dto with { Level = RiftRules.SteppedLevel(dto.Level) };
            return invasion == null || !Guid.TryParse(invasion.RiftId, out var riftId) ? dto
                // One tier up (rift-fights §3, Mike's Q3): the prompt, the drop plan and the claim all read this level.
                : dto with { Level = RiftRules.SteppedLevel(dto.Level), Riftborn = new RiftbornDto(riftId,
                    RiftRules.DonorBiome(invasion.RiftId, struck.Biome), RiftRules.AmbushMutators(invasion.RiftId)) };
        }

        // A caravan's warband is fought as the caravan fight, at its tier, with the wagons still standing.
        bool caravan = p.CaravanQuestId != null && p.CaravanWagons > 0;
        int tier = caravan ? CaravanRules.Tier : AmbushRules.SkirmishTier;
        int waves = caravan ? CaravanRules.Waves : SkirmishWaves;
        int? wagons = caravan ? p.CaravanWagons : null;

        var regionId = p.HaltedAt is DateTime halted ? RegionAlong(p, halted) : null;
        if (regionId == null || regionId == destination.Region.RegionId)
            return Riftborn(new AmbushDto(p.ToSiteId, Math.Max(1, destination.Site.Level), tier, waves, null, wagons),
                destination.Region);

        var region = WorldRegionBlob.ReadAllRegions(world).FirstOrDefault(r => r.RegionId == regionId);
        // Only what stands: the wild middle of a bases world has no keep to name (bases §3); everywhere else this is every site.
        var sites = region == null ? null : HordeRules.StandingSites(region, RegionGenerator.Generate(region));
        if (sites == null || sites.Count == 0)
            return Riftborn(new AmbushDto(p.ToSiteId, Math.Max(1, destination.Site.Level), tier, waves, null, wagons),
                destination.Region);

        var keep = sites.FirstOrDefault(s => s.Type == LocationType.Castle) ?? sites[0];
        int level = (int)Math.Round(sites.Average(s => Math.Max(1, s.Level)));
        return Riftborn(new AmbushDto(keep.SiteId, Math.Max(1, level), tier, waves, null, wagons), region!);
    }

    /// <summary>The region a company was struck in: where it stood when halted, else where it was bound.</summary>
    private static string? AmbushRegionOf(PlayerParty p, JsonNode world)
    {
        var along = p.HaltedAt is DateTime halted ? RegionAlong(p, halted) : null;
        return along ?? (string.IsNullOrEmpty(p.ToSiteId) ? null : WorldRegionBlob.ResolveSite(world, p.ToSiteId)?.Region.RegionId);
    }

    /// <summary>
    /// The waves an ambush is fought with (Mike 2026-12-13): the window names them and the client fights as many as it is
    /// told (<see cref="AmbushDto.Waves"/>). Fewer than a tier-1 open field's own, which it used to be fought with.
    /// </summary>
    internal const int SkirmishWaves = 3;

    private static PartyOutcome Mismatch => new(PartyError.ContractMismatch, "Your game is running different rules from the server.");

    /// <summary>Validates and applies a name, banner and member list to <paramref name="party"/>; nothing is changed on a refusal.</summary>
    /// <param name="swapping">Changing an existing company's members: a hero may come straight from another company at rest in
    /// the same region (they leave it). Forming a company never takes heroes from another.</param>
    private async Task<PartyOutcome> ApplyAsync(PlayerParty party, string? name, string? banner, List<string>? characterIds,
        List<PlayerParty> parties, JsonNode world, Guid gameInstanceId, string userId, bool swapping = false)
    {
        string? newName = null;
        if (name != null)
        {
            newName = name.Trim();
            if (newName.Length == 0 || newName.Length > CompanyRules.MaxNameLength)
                return new PartyOutcome(PartyError.BadName, $"A company's name is 1 to {CompanyRules.MaxNameLength} characters.");
        }

        if (banner != null && !CompanyRules.IsBanner(banner))
            return new PartyOutcome(PartyError.BadBanner, "A banner is a colour, #rrggbb.");

        List<string>? members = null;
        var moving = new List<(PlayerParty From, string Id)>();
        if (characterIds != null)
        {
            members = characterIds.Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
            if (members.Count > CompanyRules.MaxSize)
                return new PartyOutcome(PartyError.TooManyMembers, $"A company is at most {CompanyRules.MaxSize}.");

            var refusal = await CheckMembersAsync(members, party, parties, world, gameInstanceId, userId, swapping, moving);
            if (!refusal.Succeeded) return refusal;
        }

        if (newName != null) party.Name = newName;
        if (banner != null) party.Banner = banner.ToLowerInvariant();
        if (members != null)
        {
            party.CharacterIdsJson = MarchingArmy.WriteIds(members);
            ForgetPledges(parties.Append(party), members);   // placed by hand: nobody waits for them any more
            // A place given away by hand is gone for whoever waited for it: the last to ask stay at the Hall.
            var waiting = MarchingArmy.ReadIds(party.PledgedIdsJson);
            int room = CompanyRules.MaxSize - members.Count;
            if (waiting.Count > room) party.PledgedIdsJson = MarchingArmy.WriteIds(waiting.Take(room).ToList());
        }
        foreach (var (from, id) in moving)
        {
            var left = MarchingArmy.ReadIds(from.CharacterIdsJson).Where(x => x != id).ToList();
            from.CharacterIdsJson = MarchingArmy.WriteIds(left);
            _sessionLog.Log("PARTY-MOVE", $"user={userId} hero={id} from={from.Id} to={party.Id}");
        }
        return new PartyOutcome(PartyError.None);
    }

    private async Task<PartyOutcome> CheckMembersAsync(List<string> members, PlayerParty party,
        List<PlayerParty> parties, JsonNode world, Guid gameInstanceId, string userId,
        bool swapping = false, List<(PlayerParty From, string Id)>? moving = null)
    {
        if (members.Count == 0) return new PartyOutcome(PartyError.None);

        var save = await MarchingArmy.LoadPlayerSaveAsync(_context, _logger, gameInstanceId, userId);
        if (save == null) return new PartyOutcome(PartyError.NoRoster, "You have no roster in this realm yet.");

        var owned = save.Characters.Where(c => c?.Id != null).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        // Hired since the save was last written: theirs from the hire on.
        owned.UnionWith((await _tavern.ReadHiredAsync(gameInstanceId, userId)).Select(h => h.CharacterId));
        var stranger = members.FirstOrDefault(id => !owned.Contains(id));
        if (stranger != null) return new PartyOutcome(PartyError.NotYourCharacter, $"{stranger} is not one of your characters.");

        var commitments = await CommitmentsAsync(_context, world, gameInstanceId, userId);
        foreach (var id in members)
            if (commitments.TryGetValue(id, out var why))
                return new PartyOutcome(PartyError.CharacterCommitted, $"{NameOf(save, id)} is {Describe(why)}.");

        // Where everyone is (world roster, Mike 2026-12-05): heroes change companies only in the same region. A hero in no
        // company is at the Hall, in the capital region. Those already in this company stay, wherever it is.
        var already = MarchingArmy.ReadIds(party.CharacterIdsJson).ToHashSet(StringComparer.Ordinal);
        string? capital = CapitalOf(world, userId)?.RegionId;
        string? here = party.RegionId ?? capital;

        foreach (var other in parties)
        {
            if (other.Id == party.Id) continue;
            var theirs = MarchingArmy.ReadIds(other.CharacterIdsJson);
            foreach (var shared in members.Where(theirs.Contains))
            {
                if (!swapping)
                    return new PartyOutcome(PartyError.InAnotherCompany, $"{NameOf(save, shared)} already marches with {other.Name}.");
                if (other.AutoMode || other.State != CompanyState.Idle)
                    return new PartyOutcome(PartyError.InAnotherCompany, $"{NameOf(save, shared)} marches with {other.Name}, which is away. Bring it to rest first.");
                if ((other.RegionId ?? capital) != here)
                    return new PartyOutcome(PartyError.NotHere, $"{NameOf(save, shared)} is with {other.Name} in another region. Heroes change companies only in the same region.");
                if (theirs.Count(id => !members.Contains(id)) == 0)
                    return new PartyOutcome(PartyError.InAnotherCompany, $"{NameOf(save, shared)} is all {other.Name} has left. Disband it instead.");
                moving?.Add((other, shared));
            }
        }

        bool inACompany(string id) => parties.Any(p => p.Id != party.Id && MarchingArmy.ReadIds(p.CharacterIdsJson).Contains(id));
        var fromTheHall = members.FirstOrDefault(id => !already.Contains(id) && !inACompany(id));
        if (fromTheHall != null && here != capital)
            return new PartyOutcome(PartyError.NotHere, $"{NameOf(save, fromTheHall)} is at the Hall. A hero in no company joins one in your capital region.");
        return new PartyOutcome(PartyError.None);
    }

    /// <summary>
    /// Everything that ties a player's characters up, and why: stationed in a garrison, held prisoner,
    /// or locked into a siege army. <b>The</b> question every path that takes characters asks - company
    /// membership, and the fighters a run opens with.
    /// </summary>
    /// <param name="withAbroad">Count the heroes of companies beyond the map ("abroad"). The companies list leaves them
    /// out: its companies already say where they are.</param>
    public static async Task<Dictionary<string, (string Reason, string? SiteId)>> CommitmentsAsync(
        ApplicationDbContext context, JsonNode? world, Guid gameInstanceId, string userId, bool withAbroad = true)
    {
        var all = new Dictionary<string, (string, string?)>(StringComparer.Ordinal);
        foreach (var pair in WorldRegionBlob.CollectCommitments(world, userId))
            all[pair.Key] = (pair.Value.Why == WorldRegionBlob.Commitment.Garrisoned ? "garrisoned" : "held", pair.Value.SiteId);
        foreach (var id in await MarchingArmy.SiegeLockedIdsAsync(context, gameInstanceId, userId))
            all.TryAdd(id, ("siege", null));
        if (withAbroad)
            foreach (var id in await AbroadIdsAsync(context, gameInstanceId, userId))
                all.TryAdd(id, ("abroad", null));
        return all;
    }

    /// <summary>
    /// Why the characters asked to fight cannot, or null if they all can: each must be the player's own
    /// and not garrisoned, held or in a siege. PvE begin asks this; before 1.32.0 it asked nothing, and a
    /// sieging army could slip off and run dungeons.
    ///
    /// <para>A Bloodied hero may go: the player is steering this fight, and the client fields them at a
    /// quarter less (BloodiedRules; Mike, 2026-10-04). Only auto mode and garrisons bar them.</para>
    /// </summary>
    public static async Task<string?> WhyCannotFightAsync(ApplicationDbContext context, ILogger logger,
        JsonNode? world, Guid gameInstanceId, string userId, IReadOnlyCollection<string> fighters, bool abroadMayFight = false)
    {
        if (fighters.Count == 0) return "Nobody is going in.";
        if (fighters.Count > CompanyRules.MaxSize) return $"A company is at most {CompanyRules.MaxSize}.";

        var save = await MarchingArmy.LoadPlayerSaveAsync(context, logger, gameInstanceId, userId);
        var owned = save?.Characters?.Where(c => c?.Id != null).Select(c => c.Id).ToHashSet(StringComparer.Ordinal)
                    ?? new HashSet<string>(StringComparer.Ordinal);

        // A company beyond the map fights there (the delve, earth-kingdom #3): its own heroes are "abroad" only to home.
        var commitments = await CommitmentsAsync(context, world, gameInstanceId, userId, withAbroad: !abroadMayFight);
        foreach (var id in fighters)
        {
            if (!owned.Contains(id)) return $"{id} is not one of your characters.";
            if (commitments.TryGetValue(id, out var why)) return $"{NameOf(save, id)} is {Describe(why)}.";
        }
        return null;
    }

    /// <summary>Why one of these heroes is below the level a world asks (<see cref="OtherWorldRules.WhyTooLow"/>), read from their save; or null.</summary>
    public static async Task<string?> WhyTooLowAsync(ApplicationDbContext context, ILogger logger, Guid gameInstanceId, string userId,
        OtherWorldInfo world, IReadOnlyCollection<string> heroes)
    {
        if (world.LeastLevel <= 0) return null;
        var save = await MarchingArmy.LoadPlayerSaveAsync(context, logger, gameInstanceId, userId);
        return OtherWorldRules.WhyTooLow(world, heroes.Select(id =>
            (NameOf(save, id), save?.Characters?.FirstOrDefault(c => c?.Id == id)?.Level ?? 0L)));
    }

    /// <summary>
    /// Takes characters out of whichever of this player's companies they are in: they have been
    /// stationed in a garrison, which wins. Saves.
    /// </summary>
    public static async Task ReleaseAsync(ApplicationDbContext context, Guid gameInstanceId, string userId, IEnumerable<string> characterIds)
    {
        var ids = characterIds.ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return;
        await OneMusterAtATimeAsync(context, gameInstanceId, userId, async () =>
        {
            await ReleaseCoreAsync(context, gameInstanceId, userId, ids);
            return true;
        });
    }

    private static async Task ReleaseCoreAsync(ApplicationDbContext context, Guid gameInstanceId, string userId, HashSet<string> ids)
    {
        await Concurrency.RefreshAsync<PlayerParty>(context, p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
        var parties = await context.PlayerParties.Where(p => p.GameInstanceId == gameInstanceId && p.UserId == userId).ToListAsync();
        bool changed = ForgetPledges(parties, ids);
        foreach (var party in parties)
        {
            var members = MarchingArmy.ReadIds(party.CharacterIdsJson);
            if (members.RemoveAll(ids.Contains) == 0) continue;
            party.CharacterIdsJson = MarchingArmy.WriteIds(members);
            party.UpdatedAt = DateTime.UtcNow;
            changed = true;
        }
        if (changed) await context.SaveChangesAsync();
    }

    /// <summary>A recovery's time left, as the refusal says it: "12 min".</summary>
    private static string Minutes(TimeSpan left) => $"{Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))} min";

    private static string Describe((string Reason, string? SiteId) why) => why.Reason switch
    {
        "garrisoned" => "stationed in a garrison",
        "held" => "held prisoner",
        "siege" => "marching with a siege army",
        "abroad" => "beyond the map, in another world",
        _ => "committed elsewhere",
    };

    private static string NameOf(StateManagement.Models.UserSaveData? save, string id)
    {
        // A starter nobody named is called what the client calls it, so a refusal names a person.
        var character = save?.Characters?.FirstOrDefault(c => c?.Id == id);
        return MuggaLuggaTD.Shared.World.Naming.ForCharacter(character?.CharacterName, character?.LinkName, id, character?.TypeName) ?? id;
    }

    /// <summary>
    /// This player's companies in order, forming the first if there are none: the save's active party,
    /// less anyone committed elsewhere, standing at their capital's keep.
    /// </summary>
    private async Task<List<PlayerParty>> EnsureFirstAsync(Guid gameInstanceId, string userId, JsonNode world)
    {
        var parties = await ReadPartiesAsync(gameInstanceId, userId);
        if (parties.Count > 0)
        {
            await PlaceStraysAsync(parties, world, userId);
            return await SettlePledgesAsync(gameInstanceId, userId, world, await SettledAsync(gameInstanceId, parties));
        }

        return await OneMusterAtATimeAsync(_context, gameInstanceId, userId, async () =>
        {
            // One first company per player per realm. Forming it is lazy, and the Hall opens with several reads at once: two
            // arriving together each saw none and each formed a Vanguard, the same four in both (playtest 2026-10-08).
            // Re-read inside the lock: a request that got here first may have formed it while we waited.
            parties = await ReadPartiesAsync(gameInstanceId, userId);
            if (parties.Count > 0) return await SettledAsync(gameInstanceId, parties);
            return new List<PlayerParty> { await FormFirstAsync(gameInstanceId, userId, world) };
        });
    }

    private Task<List<PlayerParty>> ReadPartiesAsync(Guid gameInstanceId, string userId) =>
        _context.PlayerParties
            .Where(p => p.GameInstanceId == gameInstanceId && p.UserId == userId)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.CreatedAt)
            .ToListAsync();

    private async Task<List<PlayerParty>> SettledAsync(Guid gameInstanceId, List<PlayerParty> parties)
    {
        // Arrival is noticed by the first read after it, like a season's end.
        var now = DateTime.UtcNow;
        bool landed = false;
        var events = new List<RoadEvent>();
        foreach (var p in parties) landed |= SettleArrival(p, now, events);
        if (landed) await _context.SaveChangesAsync();
        await SendLettersAsync(gameInstanceId, events);
        if (parties.Any(p => p.State == CompanyState.Idle && p.CaravanQuestId != null))
            await DeliverCaravansAsync(_context, parties, _sessionLog, _letters);
        return parties;
    }

    /// <summary>
    /// A season's close: every company comes home, wherever it was. Its road, its ambush, its caravan and the world it was in
    /// belong to the map that just ended. Standing nowhere, it is stood at the new capital by the next read
    /// (<see cref="PlaceStraysAsync"/>). Name, banner and members stay.
    /// </summary>
    public static async Task ResetRealmAsync(ApplicationDbContext context, Guid realmId, int season)
    {
        foreach (var party in await context.PlayerParties.Where(p => p.GameInstanceId == realmId).ToListAsync())
            ComeHome(party, season);
    }

    /// <summary>Takes a company off the map it was on, into <paramref name="season"/>: standing nowhere, doing nothing.</summary>
    private static void ComeHome(PlayerParty party, int season)
    {
        party.Season = season;
        party.State = CompanyState.Idle;
        party.RegionId = party.SiteId = party.WorldId = null;
        party.FromSiteId = party.ToSiteId = party.RouteJson = null;
        party.DepartedAt = party.ArrivesAt = null;
        party.AmbushAt = party.SecondAmbushAt = null;
        party.HaltedAt = party.AmbushRunStartedAt = null;
        party.AmbushRunId = null;
        party.CaravanQuestId = null;
        party.CaravanWagons = 0;
        party.CaravanPerfect = false;
        party.PurposeSiteId = null;
        party.PurposeAt = null;
        party.PledgedIdsJson = "[]";
        party.UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>The first company: the save's active party, less anyone committed elsewhere, at the capital's keep.</summary>
    private async Task<PlayerParty> FormFirstAsync(Guid gameInstanceId, string userId, JsonNode world)
    {
        var save = await MarchingArmy.LoadPlayerSaveAsync(_context, _logger, gameInstanceId, userId);
        var owned = save?.Characters?.Where(c => c?.Id != null).Select(c => c.Id).ToHashSet(StringComparer.Ordinal)
                    ?? new HashSet<string>(StringComparer.Ordinal);
        var commitments = await CommitmentsAsync(_context, world, gameInstanceId, userId);
        var members = (save?.ActiveCharacterIds ?? new List<string>())
            .Where(id => !string.IsNullOrEmpty(id) && owned.Contains(id) && !commitments.ContainsKey(id))
            .Distinct(StringComparer.Ordinal)
            .Take(CompanyRules.MaxSize)
            .ToList();

        var first = new PlayerParty
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            Name = CompanyRules.DefaultName(1),
            Banner = CompanyRules.DefaultBanner(1),
            CharacterIdsJson = MarchingArmy.WriteIds(members),
            SortOrder = 0,
            Season = _mapSeason,
        };
        StandAtCapital(first, world, userId);

        _context.PlayerParties.Add(first);
        await _context.SaveChangesAsync();
        _sessionLog.Log("PARTY-FORM", $"user={userId} party={first.Id} first-company members={first.CharacterIdsJson}");
        return first;
    }

    /// <summary>Stands a company at the keep of its player's capital, if they have one.</summary>
    private static void StandAtCapital(PlayerParty party, JsonNode world, string userId)
    {
        var capital = CapitalOf(world, userId);
        if (capital == null) return;

        party.RegionId = capital.RegionId;
        party.SiteId = KeepOf(capital);
    }

    /// <summary>
    /// A newcomer's first company is formed when their save first loads, which can come before the world seats them:
    /// with no capital yet, it was formed nowhere, and a company nowhere can't walk or march (Reclaiming's intro could
    /// not start). Once the seat exists, the next read stands it at the keep.
    ///
    /// <para>A season's close leaves companies nowhere too, and they are stood at the new seat here. One formed on the last
    /// map as the bell rang is on no map at all: it comes home first. And a map read before the bell is no map to stand
    /// anyone on.</para>
    /// </summary>
    private async Task PlaceStraysAsync(List<PlayerParty> parties, JsonNode world, string userId)
    {
        bool placed = false;
        foreach (var party in parties)
        {
            if (party.Season > _mapSeason) throw new SeasonTurnedException(party.GameInstanceId);
            if (party.Season < _mapSeason)
            {
                AutoFightService.StandDown(party);
                ComeHome(party, _mapSeason);
                placed = true;
            }
            if (party.State != CompanyState.Idle || !string.IsNullOrEmpty(party.RegionId) || !string.IsNullOrEmpty(party.SiteId)) continue;
            StandAtCapital(party, world, userId);
            if (string.IsNullOrEmpty(party.SiteId)) continue;
            placed = true;
            _sessionLog.Log("PARTY-PLACE", $"user={userId} party={party.Id} at={party.SiteId} (formed before the seat)");
        }
        if (placed) await _context.SaveChangesAsync();
    }

    private async Task<PartiesResponse> ResponseAsync(Guid gameInstanceId, string userId, JsonNode world)
    {
        var parties = await _context.PlayerParties.AsNoTracking()
            .Where(p => p.GameInstanceId == gameInstanceId && p.UserId == userId)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.CreatedAt)
            .ToListAsync();
        var standing = await _tavern.RosterStandingAsync(gameInstanceId, userId);
        var commitments = await CommitmentsAsync(_context, world, gameInstanceId, userId, withAbroad: false);
        var now = DateTime.UtcNow;
        var bloodied = await AutoFightService.BloodiedAsync(_context, gameInstanceId, userId, now);
        var invasions = parties.Any(p => p.State == CompanyState.Ambushed)
            ? await RiftService.InvasionsAsync(_context, gameInstanceId) : new List<Invasion>();

        return new PartiesResponse(
            parties.Select(p => new PartyDto(p.Id, p.Name, p.Banner, MarchingArmy.ReadIds(p.CharacterIdsJson),
                p.SortOrder, p.State, p.RegionId, p.SiteId, JourneyOf(p), AmbushOf(p, world, invasions), AutoOf(p),
                p.CaravanQuestId is Guid q && p.CaravanWagons > 0 ? new CaravanDto(q, p.CaravanWagons) : null, p.WorldId,
                p.PurposeSiteId, p.PurposeAt is DateTime sent ? DateTime.SpecifyKind(sent, DateTimeKind.Utc) : null,
                MarchingArmy.ReadIds(p.PledgedIdsJson))).ToList(),
            CompanyRules.MaxCompanies(standing.Cap),
            CompanyRules.MaxSize,
            standing.Cap,
            commitments.Select(c => new CharacterCommitmentDto(c.Key, c.Value.Reason, c.Value.SiteId)).ToList(),
            now,
            bloodied.Select(b => new BloodiedDto(b.Key, b.Value)).ToList());
    }

    private static AutoStateDto? AutoOf(PlayerParty p)
    {
        if (!p.AutoMode) return null;
        return new AutoStateDto(p.AutoOrder, p.AutoRegionId, p.AutoStatus, p.AutoTargetSiteId,
            p.AutoStepEndsAt is DateTime ends ? DateTime.SpecifyKind(ends, DateTimeKind.Utc) : null,
            p.AutoStewardId, p.AutoGuardSince != null, p.AutoTargetTroubleId);
    }

    private async Task<JsonNode?> LoadWorldAsync(Guid gameInstanceId)
    {
        var row = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        _mapSeason = row?.Season ?? 0;
        return row == null ? null : JsonNode.Parse(row.GameData);
    }

    /// <summary>The season of the map this request read last (<see cref="WorldViewGameData.Season"/>).</summary>
    private int _mapSeason;
}
