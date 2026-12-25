using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services.Coop;

/// <summary>
/// A fight of the trial at the Riftborn's gate with the party (coop-fights #6, <c>world:riftborn:{n}</c>). The host needs what they need
/// alone: the gate open, its places in order, a company at the gate. Both fight the realm's gate fight, the same for everyone. A win is
/// the place won for everyone in the fight (Mike, 2026-12-23), written down as each claims.
/// </summary>
public sealed class GateKind : ICoopKind
{
    public string Kind => CoopRules.Kinds.Gate;

    public bool IsSite(string siteId) => RiftbornWorldRules.IsGateSite(siteId);

    /// <summary>As the solo begin: the trial's row is the season's.</summary>
    public CoopRealmLock RealmLock => CoopRealmLock.Queue;

    public bool GuestClaimsAsAlone => false;

    public string? WhyNotTerms(CoopTerms terms) =>
        RiftbornWorldRules.IsGateSite(terms.Target) && terms.Empower == 0 ? null : CoopService.NotShared;

    public Task<string> TargetNameAsync(CoopCtx c, CoopTerms terms)
    {
        RiftbornWorldRules.TryParseGateSiteId(terms.Target, out int place);
        return Task.FromResult($"The Riftborn's gate, fight {place + 1}");
    }

    /// <summary>A place of the trial, everyone's.</summary>
    public Task<CoopDeed?> DeedAsync(CoopCtx c, CoopTerms terms, string leader) => Task.FromResult<CoopDeed?>(
        RiftbornWorldRules.TryParseGateSiteId(terms.Target, out int place) ? new CoopDeed(PartyDeeds.StepOfPlace(place), Shared: true) : null);

    public double LeastSeconds(CoopCtx c, CoopTerms terms, CoopEncounter encounter) => c.Pve.LeastRiftSeconds(encounter.Rift?.Tier ?? 1);

    /// <summary>The helper needs nothing of the trial, or nobody who still needs it could be called to it: the realm's open gate is enough.</summary>
    public Task<CoopNo?> WhyNotFriendAsync(CoopCtx c, CoopTerms terms, string userId, string name) => Task.FromResult<CoopNo?>(null);

    public async Task<CoopSeatCheck> CheckSeatAsync(CoopCtx c, CoopTerms terms, string userId, bool host, Guid companyId,
        IReadOnlyCollection<string> heroIds)
    {
        if (!host)
        {
            var (refused, company, fighters) = await c.Pve.CheckHelperAsync(c.Realm, userId, companyId, heroIds);
            return company == null ? CoopSeatCheck.No(refused.Message ?? "You cannot help now.") : new CoopSeatCheck(null, company.Name, fighters);
        }
        // Won together this season and not claimed is the host's to claim, or to fight alone (Gate B, #6): led again, a win left
        // unclaimed would pay a helper over and over while the fight stays.
        if ((await c.Pve.WonTogetherThisSeasonAsync(c.Realm, userId, terms.Target, asHost: true)).Count > 0)
            return CoopSeatCheck.No("You won here with your party already. Claim it, or fight it alone.");
        var (outcome, leg) = await c.Pve.CheckGateAsync(c.Realm, userId, terms.Target, companyId, heroIds);
        return leg == null ? CoopSeatCheck.No(outcome.Message ?? "You cannot go in now.") : new CoopSeatCheck(null, leg.Company.Name, leg.Fighters, leg);
    }

    public (int Glimmer, int Crystals) CostOf(CoopCtx c, CoopTerms terms, bool host) => (0, 0);

    public Task<string?> WhyShortAsync(CoopCtx c, CoopTerms terms, string userId, bool host) => Task.FromResult<string?>(null);

    /// <summary>The place's fight this season: the realm's, the same for everyone.</summary>
    public async Task<CoopEncounter> EncounterAsync(CoopCtx c, CoopTerms terms, string hostUserId)
    {
        RiftbornWorldRules.TryParseGateSiteId(terms.Target, out int place);
        int season = await RiftbornWorldService.SeasonAsync(c.Db, c.Realm);
        return new CoopEncounter(Rift: WorldPveService.EncounterOfGate(c.Realm, season, place));
    }

    public async Task<Guid> OpenAsync(CoopCtx c, CoopTerms terms, string userId, bool host, CoopSeatCheck seat, CoopEncounter encounter, CoopFightOf fight)
    {
        var leg = host ? seat.State as WorldPveService.GateLeg ?? throw new CoopRefused("Look again, then press READY.") : null;
        var run = await c.Pve.OpenGateAsync(c.Realm, userId, terms.Target, encounter.Rift ?? throw new CoopRefused("The gate is shut."),
            leg?.Fighters ?? seat.Fighters ?? new List<string>(), leg?.Company, coopFight: fight, guest: !host);
        return run.Id;
    }

    public Task<PvePayDto?> PayAsync(CoopCtx c, CoopTerms terms, CoopEncounter encounter, string userId) =>
        c.Pve.PayOfAsync(c.Realm, terms.Target, encounter.Rift, null, null, null, null);

    public Task OnWonAsync(CoopCtx c, PveRun run) => Task.CompletedTask;

    /// <summary>A gate fight lost costs nothing, alone or not.</summary>
    public Task OnLostAsync(CoopCtx c, PveRun hostRun, CoopOutcome how) => Task.CompletedTask;

    /// <summary>Nothing was charged.</summary>
    public Task<int> RefundAsync(CoopCtx c, PveRun run) => Task.FromResult(0);

    public Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimGuestAsync(CoopCtx c, PveRun run, PveClaimRequest request) =>
        c.Pve.ClaimGateGuestAsync(c.Realm, run.UserId, run, request);
}
