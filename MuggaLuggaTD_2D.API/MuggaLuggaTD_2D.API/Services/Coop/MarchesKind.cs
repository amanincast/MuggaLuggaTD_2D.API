using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services.Coop;

/// <summary>
/// The Warlord of the Marches with the party (coop-fights #6, <c>{region}:marches</c>). The host needs what they need alone: the chapter
/// open, the camp's region theirs, a company at rest there; their try is counted as the fight opens. Both fight him at the host's
/// level and ease. A win is the host's road key, piece and crystal, as alone; the helper is paid from their own run and nothing more.
/// </summary>
public sealed class MarchesKind : ICoopKind
{
    public string Kind => CoopRules.Kinds.Marches;

    public bool IsSite(string siteId) => MarchesRules.IsSiteId(siteId);

    /// <summary>As the solo begin: the try is counted on the path's row, which a read of it writes too.</summary>
    public CoopRealmLock RealmLock => CoopRealmLock.Queue;

    public bool GuestClaimsAsAlone => false;

    public string? WhyNotTerms(CoopTerms terms) =>
        MarchesRules.IsSiteId(terms.Target) && terms.Empower == 0 ? null : CoopService.NotShared;

    public Task<string> TargetNameAsync(CoopCtx c, CoopTerms terms) => Task.FromResult("The Warlord of the Marches");

    /// <summary>The leader's chapter alone: he is camped on their land.</summary>
    public Task<CoopDeed?> DeedAsync(CoopCtx c, CoopTerms terms, string leader) => Task.FromResult<CoopDeed?>(new CoopDeed(RoadRules.Marches, Shared: false));

    /// <summary>The helper needs nothing of the host's road: the host's march is enough.</summary>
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
        var (outcome, leg) = await c.Pve.CheckMarchesAsync(c.Realm, userId, terms.Target, companyId, heroIds);
        return leg == null ? CoopSeatCheck.No(outcome.Message ?? "You cannot go in now.") : new CoopSeatCheck(null, leg.Company.Name, leg.Fighters, leg);
    }

    public (int Glimmer, int Crystals) CostOf(CoopCtx c, CoopTerms terms, bool host) => (0, 0);

    public Task<string?> WhyShortAsync(CoopCtx c, CoopTerms terms, string userId, bool host) => Task.FromResult<string?>(null);

    /// <summary>Him as the host meets him next: their camp, their seed, their ease with this try counted (it is, as their run opens).</summary>
    public async Task<CoopEncounter> EncounterAsync(CoopCtx c, CoopTerms terms, string hostUserId) =>
        new(Marches: await c.Pve.NextMarchesEncounterAsync(c.Realm, hostUserId) ?? throw new CoopRefused("No warlord is camped there now."));

    public async Task<Guid> OpenAsync(CoopCtx c, CoopTerms terms, string userId, bool host, CoopSeatCheck seat, CoopEncounter encounter, CoopFightOf fight)
    {
        var leg = host ? seat.State as WorldPveService.MarchesLeg ?? throw new CoopRefused("Look again, then press READY.") : null;
        var run = await c.Pve.OpenMarchesAsync(c.Realm, userId, terms.Target, leg, leg?.Fighters ?? seat.Fighters ?? new List<string>(),
            level: encounter.Marches?.Level, coopFight: fight, guest: !host);
        return run.Id;
    }

    public Task<PvePayDto?> PayAsync(CoopCtx c, CoopTerms terms, CoopEncounter encounter, string userId) =>
        c.Pve.PayOfAsync(c.Realm, terms.Target, null, null, null, null, null, encounter.Marches);

    public Task OnWonAsync(CoopCtx c, PveRun run) => Task.CompletedTask;

    /// <summary>The host's try was counted as the fight opened, as alone.</summary>
    public Task OnLostAsync(CoopCtx c, PveRun hostRun, CoopOutcome how) => Task.CompletedTask;

    /// <summary>Nothing was charged.</summary>
    public Task<int> RefundAsync(CoopCtx c, PveRun run) => Task.FromResult(0);

    public Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimGuestAsync(CoopCtx c, PveRun run, PveClaimRequest request) =>
        c.Pve.ClaimMarchesGuestAsync(c.Realm, run.UserId, run, request);
}
