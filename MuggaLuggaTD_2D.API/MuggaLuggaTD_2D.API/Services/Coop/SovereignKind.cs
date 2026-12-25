using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services.Coop;

/// <summary>
/// The Sovereign itself with the party (design worlds-story §4.4, Unity repo). The host needs what they need alone: their road finished, the
/// Sovereign not felled by them this season, a company beyond the gate. A win is the host's; the helper is paid the fight's pay and may
/// still fell it for themselves. Its Echo is the realm's fight and is never shared (Mike, 2026-12-21).
/// </summary>
public sealed class SovereignKind : ICoopKind
{
    public string Kind => CoopRules.Kinds.Sovereign;

    public bool IsSite(string siteId) => SovereignRules.IsFirstSite(siteId);

    public CoopRealmLock RealmLock => CoopRealmLock.Queue;

    public bool GuestClaimsAsAlone => false;

    public string? WhyNotTerms(CoopTerms terms) =>
        SovereignRules.IsFirstSite(terms.Target) && terms.Empower == 0 ? null : CoopService.NotShared;

    public Task<string> TargetNameAsync(CoopCtx c, CoopTerms terms) => Task.FromResult(SovereignRules.Name);

    /// <summary>The leader's fall alone.</summary>
    public Task<CoopDeed?> DeedAsync(CoopCtx c, CoopTerms terms, string leader) => Task.FromResult<CoopDeed?>(new CoopDeed(RoadRules.Fall, Shared: false));

    public double LeastSeconds(CoopCtx c, CoopTerms terms, CoopEncounter encounter) => SovereignRules.FirstLeastSeconds;

    /// <summary>The helper needs nothing of the road, but the world it is in must be open to them.</summary>
    public Task<CoopNo?> WhyNotFriendAsync(CoopCtx c, CoopTerms terms, string userId, string name) => RoadKind.WhyNotThroughAsync(c, userId, name);

    public async Task<CoopSeatCheck> CheckSeatAsync(CoopCtx c, CoopTerms terms, string userId, bool host, Guid companyId,
        IReadOnlyCollection<string> heroIds)
    {
        if (!host)
        {
            var (refused, company, fighters) = await c.Pve.CheckHelperAsync(c.Realm, userId, companyId, heroIds);
            return company == null ? CoopSeatCheck.No(refused.Message ?? "You cannot help now.") : new CoopSeatCheck(null, company.Name, fighters);
        }
        // As at the gate: led again, a win left unclaimed would pay a helper over and over.
        if ((await c.Pve.WonTogetherThisSeasonAsync(c.Realm, userId, terms.Target, asHost: true)).Count > 0)
            return CoopSeatCheck.No("You felled it with your party already. Claim it, or fight it alone.");
        var (outcome, leg) = await c.Pve.CheckSovereignFirstAsync(c.Realm, userId, companyId, heroIds);
        return leg == null ? CoopSeatCheck.No(outcome.Message ?? "You cannot go in now.") : new CoopSeatCheck(null, leg.Company.Name, leg.Fighters, leg);
    }

    public (int Glimmer, int Crystals) CostOf(CoopCtx c, CoopTerms terms, bool host) => (0, 0);

    public Task<string?> WhyShortAsync(CoopCtx c, CoopTerms terms, string userId, bool host) => Task.FromResult<string?>(null);

    public async Task<CoopEncounter> EncounterAsync(CoopCtx c, CoopTerms terms, string hostUserId) =>
        new(Rift: WorldPveService.SovereignFirstEncounter(c.Realm, await RiftbornWorldService.SeasonAsync(c.Db, c.Realm)));

    public async Task<Guid> OpenAsync(CoopCtx c, CoopTerms terms, string userId, bool host, CoopSeatCheck seat, CoopEncounter encounter, CoopFightOf fight)
    {
        var leg = host ? seat.State as WorldPveService.SovereignLeg ?? throw new CoopRefused("Look again, then press READY.") : null;
        var run = await c.Pve.OpenSovereignFirstAsync(c.Realm, userId, encounter.Rift!, leg?.Fighters ?? seat.Fighters ?? new List<string>(),
            leg?.Company, coopFight: fight, guest: !host);
        return run.Id;
    }

    public Task<PvePayDto?> PayAsync(CoopCtx c, CoopTerms terms, CoopEncounter encounter, string userId) =>
        c.Pve.PayOfAsync(c.Realm, terms.Target, encounter.Rift, null, null, null, null);

    public Task OnWonAsync(CoopCtx c, PveRun run) => Task.CompletedTask;

    /// <summary>A loss costs nothing, alone or not.</summary>
    public Task OnLostAsync(CoopCtx c, PveRun hostRun, CoopOutcome how) => Task.CompletedTask;

    /// <summary>Nothing was charged.</summary>
    public Task<int> RefundAsync(CoopCtx c, PveRun run) => Task.FromResult(0);

    public Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimGuestAsync(CoopCtx c, PveRun run, PveClaimRequest request) =>
        c.Pve.ClaimSovereignFirstGuestAsync(c.Realm, run.UserId, run, request);
}
