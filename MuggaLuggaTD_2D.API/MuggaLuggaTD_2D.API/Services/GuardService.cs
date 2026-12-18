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

/// <summary>
/// A player's word to the companies that guard (bases B3d, <see cref="GuardRules"/>): the order, its steward, and taking a company back. Each
/// changes who guards the land, so each is one unit of work under the realm's lock: the land is settled to now, the word is given, and it
/// is settled again, which stamps the map. Realms on today's rules go straight to <see cref="AutoFightService"/>.
/// </summary>
public class GuardService
{
    private readonly ApplicationDbContext _context;
    private readonly AutoFightService _auto;
    private readonly RegionTendingService _tending;
    private readonly ISessionLog _sessionLog;
    private readonly ILogger<GuardService> _logger;
    private readonly IHubContext<GameHub>? _hub;
    private readonly FirstStepsService? _firstSteps;

    public GuardService(ApplicationDbContext context, AutoFightService auto, RegionTendingService tending, ISessionLog sessionLog,
        ILogger<GuardService> logger, IHubContext<GameHub>? hub = null, FirstStepsService? firstSteps = null)
    {
        _context = context;
        _auto = auto;
        _tending = tending;
        _sessionLog = sessionLog;
        _logger = logger;
        _hub = hub;
        _firstSteps = firstSteps;
    }

    /// <summary>Puts a company on its own, or takes it back. Taking back one that guards ends its guard, and its steward's office with it.</summary>
    public async Task<AutoOutcome> SetModeAsync(Guid realm, string userId, Guid partyId, AutoModeRequest request)
    {
        // In a bases realm always under the lock: an order given at the same moment would otherwise be missed, and its stamp left behind.
        if (request.On || await IsBasesAsync(realm) != true) return await _auto.SetModeAsync(realm, userId, partyId, request);
        if (request.SharedContractVersion != SharedContract.Version) return Mismatch;
        if (await AskedOfAsync(realm, userId, partyId) is not { } asked) return NoSuchCompany;
        if (!asked.AutoMode) return new AutoOutcome(AutoError.None);

        return await ChangeAsync(realm, userId, partyId, (party, _) =>
        {
            _sessionLog.Log("AUTO-MODE", $"user={userId} party={party.Id} on=False was={party.AutoOrder}");
            if (party.AutoMode) AutoFightService.HandBack(party);
            return Task.FromResult(new AutoOutcome(AutoError.None));
        });
    }

    /// <summary>
    /// Sets a company to guard a region its player holds, or changes who in it is steward. Any level may guard: what it can't see off is
    /// left to its player. A step in progress is finished first, unless the land is another.
    /// </summary>
    public async Task<AutoOutcome> OrderAsync(Guid realm, string userId, Guid partyId, AutoOrderRequest request)
    {
        if (request.Order != AutoOrder.Guard) return await _auto.OrderAsync(realm, userId, partyId, request);
        if (request.SharedContractVersion != SharedContract.Version) return Mismatch;

        // What can be refused without the realm's lock is: holding it settles the land and holds everyone else up.
        var bases = await IsBasesAsync(realm);
        if (bases == null) return NoWorld;
        if (bases == false) return new AutoOutcome(AutoError.WrongOrder, GuardRules.WhyNotGuard(null, userId));
        if (await AskedOfAsync(realm, userId, partyId) is not { } asked) return NoSuchCompany;
        var chosen = string.IsNullOrEmpty(request.StewardId) ? null : request.StewardId;
        bool already = asked.AutoMode && asked.AutoOrder == AutoOrder.Guard && asked.AutoRegionId == request.RegionId && asked.AutoStewardId == chosen;

        var outcome = already ? new AutoOutcome(AutoError.None) : await ChangeAsync(realm, userId, partyId, async (party, regions) =>
        {
            if (!party.AutoMode) return new AutoOutcome(AutoError.NotInAutoMode, $"{party.Name} is not in auto mode.");
            var region = regions.FirstOrDefault(r => r.RegionId == request.RegionId);
            if (GuardRules.WhyNotGuard(region, userId) is { } why) return new AutoOutcome(AutoError.RegionNotHeld, why);

            if (!string.IsNullOrEmpty(request.StewardId))
            {
                var save = await MarchingArmy.LoadPlayerSaveAsync(_context, _logger, realm, userId);
                var hero = save?.Characters?.FirstOrDefault(c => c?.Id == request.StewardId);
                if (hero == null || !MarchingArmy.ReadIds(party.CharacterIdsJson).Contains(request.StewardId))
                    return new AutoOutcome(AutoError.BadSteward, $"The steward is one of {party.Name}.");
                if (!GuardRules.CanSteward(region, (int)Math.Max(1, hero.Level)))
                    return new AutoOutcome(AutoError.BadSteward, $"This land's steward must be level {StewardRules.LevelFor(region!.Tier)} or higher.");
            }

            bool another = party.AutoOrder != AutoOrder.Guard || party.AutoRegionId != region!.RegionId;
            party.AutoOrder = AutoOrder.Guard;
            party.AutoRegionId = region!.RegionId;
            party.AutoStewardId = chosen;
            if (another)
            {
                party.AutoGuardSince = null;
                party.AutoTargetTroubleId = null;
                // A walk or a rest is finished first; the roads of the land it leaves, and a fight there, are not.
                if (party.AutoStatus is AutoStatus.Patrolling or AutoStatus.Fighting)
                {
                    party.State = CompanyState.Idle;
                    party.AutoStatus = AutoStatus.Ready;
                    party.AutoStepEndsAt = null;
                }
                if (party.AutoStatus == AutoStatus.Ready) party.AutoSettledAt = _auto.Clock();
                // A step of the long road, kept with the order: the company may be taken back before anyone looks.
                await RoadRecord.NoteAsync(_context, realm, userId, RoadRules.Patrol);
            }
            _sessionLog.Log("AUTO-ORDER", $"user={userId} party={party.Id} order=Guard region={region.RegionId} steward={party.AutoStewardId ?? "-"}");
            return new AutoOutcome(AutoError.None);
        });
        // Setting a company to guard is a bases realm's "station a garrison".
        if (outcome.Succeeded && _firstSteps != null) await _firstSteps.RecordAsync(realm, userId, FirstStepsRules.Garrison);
        return outcome;
    }

    /// <summary>The land settled, a company changed, and the land settled again, as one: what the change did is on the map.</summary>
    private Task<AutoOutcome> ChangeAsync(Guid realm, string userId, Guid partyId,
        Func<PlayerParty, IReadOnlyList<WorldRegionData>, Task<AutoOutcome>> change) =>
        RealmLock.RunAsync(_context, realm, async held =>
        {
            var world = await held.LoadMapAsync();
            if (world == null) return NoWorld;
            var now = _auto.Clock();
            bool changed = await _tending.SettleOwnerAsync(realm, userId, world, now);

            var party = await _context.PlayerParties.FirstOrDefaultAsync(p => p.Id == partyId && p.GameInstanceId == realm && p.UserId == userId);
            var outcome = party == null
                ? NoSuchCompany
                : await change(party, WorldRegionBlob.ReadAllRegions(world).ToList());
            if (outcome.Succeeded)
            {
                party!.UpdatedAt = now;
                await _context.SaveChangesAsync();
                changed |= await _tending.SettleOwnerAsync(realm, userId, world, now);
            }
            // Refused or not, the settling stands. The map is written, and shown to everyone, only when it says something new.
            if (changed) await held.SaveMapAsync(_hub);
            else await _context.SaveChangesAsync();
            return outcome;
        });

    /// <summary>Whether the realm is played by the bases rules, or null while it has no world. Read without its lock: a realm's rules never change.</summary>
    private async Task<bool?> IsBasesAsync(Guid realm)
    {
        var map = await _context.WorldViewGameData.AsNoTracking().Where(w => w.GameInstanceId == realm).Select(w => w.GameData).FirstOrDefaultAsync();
        return map == null ? null : WorldRegionBlob.IsBasesText(map);
    }

    private Task<PlayerParty?> AskedOfAsync(Guid realm, string userId, Guid partyId) =>
        _context.PlayerParties.AsNoTracking().FirstOrDefaultAsync(p => p.Id == partyId && p.GameInstanceId == realm && p.UserId == userId);

    private static AutoOutcome NoSuchCompany => new(AutoError.PartyNotFound, "No such company.");
    private static AutoOutcome NoWorld => new(AutoError.WorldNotFound, "This realm has no world yet.");

    private static AutoOutcome Mismatch => new(AutoError.ContractMismatch, "Your game is running different rules from the server.");
}
