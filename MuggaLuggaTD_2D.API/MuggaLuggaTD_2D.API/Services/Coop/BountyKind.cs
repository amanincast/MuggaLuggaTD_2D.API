using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services.Coop;

/// <summary>
/// A wanted champion with the party (coop-fights #6, <c>bounty:{slot}</c>). The host needs what they need alone: the champion roaming
/// and unclaimed, their hour past, a company at rest where it stands; their hour is used. The helper's is not (no limit on helping).
/// A win is the host's claim, as alone (its chest, the points, the announcement), but the bounty is split (Mike, 2026-12-22): the
/// host half, the helper the consolation sum, which is the other half
/// (what a hunter who came second gets), and their own run's pay.
/// </summary>
public sealed class BountyKind : ICoopKind
{
    public string Kind => CoopRules.Kinds.Bounty;

    public bool IsSite(string siteId) => BountyRules.IsSiteId(siteId);

    /// <summary>As the solo begin: the realm is not held for a hunt.</summary>
    public CoopRealmLock RealmLock => CoopRealmLock.Queue;

    public bool GuestClaimsAsAlone => false;

    /// <summary>Only the champion's one true id: another spelling of it would miss the hour kept under it.</summary>
    public string? WhyNotTerms(CoopTerms terms) =>
        BountyRules.TryParseSiteId(terms.Target, out long slot) && terms.Target == BountyRules.SiteId(slot) && terms.Empower == 0
            ? null : CoopService.NotShared;

    public async Task<string> TargetNameAsync(CoopCtx c, CoopTerms terms) =>
        (await c.Pve.LiveBountyAsync(c.Realm, terms.Target)).State?.Champion.Name ?? "A wanted champion";

    /// <summary>
    /// The helper's own hour is not used, but they are paid for a champion once (Gate B, #6): its consolation is a sum, not a fight's
    /// pay, and alone it is paid at most once.
    /// </summary>
    public async Task<string?> WhyNotFriendAsync(CoopCtx c, CoopTerms terms, string userId, string name) =>
        (await c.Pve.WonTogetherThisSeasonAsync(c.Realm, userId, terms.Target, asHost: false)).Count > 0
            ? $"{name} has helped bring this champion down already."
            : null;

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
        var (outcome, leg) = await c.Pve.CheckBountyAsync(c.Realm, userId, terms.Target, companyId, heroIds);
        return leg == null ? CoopSeatCheck.No(outcome.Message ?? "You cannot go in now.") : new CoopSeatCheck(null, leg.Company.Name, leg.Fighters, leg);
    }

    public (int Glimmer, int Crystals) CostOf(CoopCtx c, CoopTerms terms, bool host) => (0, 0);

    public Task<string?> WhyShortAsync(CoopCtx c, CoopTerms terms, string userId, bool host) => Task.FromResult<string?>(null);

    /// <summary>The champion as it stands now: the same fight for whoever goes after it.</summary>
    public async Task<CoopEncounter> EncounterAsync(CoopCtx c, CoopTerms terms, string hostUserId)
    {
        var (state, gone) = await c.Pve.LiveBountyAsync(c.Realm, terms.Target);
        return new CoopEncounter(Bounty: state == null ? throw new CoopRefused(gone?.Message ?? "That champion is gone.") : c.Pve.BountyEncounterOf(state));
    }

    public async Task<Guid> OpenAsync(CoopCtx c, CoopTerms terms, string userId, bool host, CoopSeatCheck seat, CoopEncounter encounter, CoopFightOf fight)
    {
        var leg = host ? seat.State as WorldPveService.BountyLeg ?? throw new CoopRefused("Look again, then press READY.") : null;
        var state = leg?.State ?? (await c.Pve.LiveBountyAsync(c.Realm, terms.Target)).State ?? throw new CoopRefused("That champion is gone.");
        var run = await c.Pve.OpenBountyAsync(c.Realm, userId, terms.Target, state, leg?.Fighters ?? seat.Fighters ?? new List<string>(),
            leg?.Company, fight, guest: !host);
        return run.Id;
    }

    /// <summary>
    /// What the hunt pays alone: the room halves it, as the claims split the bounty (the helper's half is the consolation sum).
    /// </summary>
    public Task<PvePayDto?> PayAsync(CoopCtx c, CoopTerms terms, CoopEncounter encounter, string userId) =>
        c.Pve.PayOfAsync(c.Realm, terms.Target, null, encounter.Bounty, null, null, null);

    public Task OnWonAsync(CoopCtx c, PveRun run) => Task.CompletedTask;

    /// <summary>The host's hour was used as the fight opened, as alone.</summary>
    public Task OnLostAsync(CoopCtx c, PveRun hostRun, CoopOutcome how) => Task.CompletedTask;

    /// <summary>Nothing was charged.</summary>
    public Task<int> RefundAsync(CoopCtx c, PveRun run) => Task.FromResult(0);

    public Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimGuestAsync(CoopCtx c, PveRun run, PveClaimRequest request) =>
        c.Pve.ClaimBountyGuestAsync(c.Realm, run.UserId, run, request);
}
