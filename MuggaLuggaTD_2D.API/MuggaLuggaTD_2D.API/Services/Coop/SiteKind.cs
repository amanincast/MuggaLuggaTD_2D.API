using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services.Coop;

/// <summary>
/// An ordinary site of the world with the party (coop-fights #8): a cave, a portal, a ruin or a camp, begun as <c>pve/begin</c> begins
/// it alone. The host needs what they need alone (their company at the site, the rotation, a hunt on cleansed land); the helper needs
/// nothing but heroes to bring. A win is the host's clear (the rotation, resolve, a recruit, the hunt, a treasure map); the helper is paid
/// from their own run and the site is not cleared for them. A keep is not shared: taking it is a conquest, not a clear.
/// </summary>
public sealed class SiteKind : ICoopKind
{
    public string Kind => CoopRules.Kinds.Site;

    public bool IsSite(string siteId) => IsOrdinary(siteId);

    /// <summary>A site of the world's regions that no other kind of fight claims (<c>PveController.BeginByKindAsync</c>'s last branch).</summary>
    public static bool IsOrdinary(string? siteId) =>
        !string.IsNullOrEmpty(siteId) && SiteSpec.RegionIdOf(siteId) != null
        && !RiftRules.IsSiteId(siteId) && !RiftbornWorldRules.IsGateSite(siteId) && !RiftbornWorldRules.IsRoadPlace(siteId)
        && !UnderworldRules.IsPlace(siteId)
        && !SovereignRules.IsSite(siteId) && !SovereignRules.IsFirstSite(siteId) && !BountyRules.IsSiteId(siteId) && !TreasureMapRules.IsSiteId(siteId)
        && !HordeRules.IsSiteId(siteId) && !HordeRules.IsPackSiteId(siteId) && !DelveRules.IsSiteId(siteId)
        && !MarchesRules.IsSiteId(siteId) && !TroubleRoad.IsSiteId(siteId) && !UprisingRules.IsSiteId(siteId)
        && !FactionSiegeRules.IsSiteId(siteId) && !CaravanRules.TryParseSiteId(siteId, out _);

    /// <summary>As the solo begin: the realm is not held for a site.</summary>
    public CoopRealmLock RealmLock => CoopRealmLock.Queue;

    public bool GuestClaimsAsAlone => false;

    public string? WhyNotTerms(CoopTerms terms) => IsOrdinary(terms.Target) ? null : CoopService.NotShared;

    public async Task<string> TargetNameAsync(CoopCtx c, CoopTerms terms)
    {
        var resolved = await c.Pve.ResolveSiteAsync(c.Realm, terms.Target);
        if (resolved == null) return "A site";
        string name = Naming.SiteName(resolved.Region, Naming.RegionName(resolved.Region), resolved.Site);
        return string.IsNullOrEmpty(name) ? resolved.Site.Type.ToString() : name;
    }

    /// <summary>The helper needs nothing of the site: the host's march is enough.</summary>
    public Task<string?> WhyNotFriendAsync(CoopCtx c, CoopTerms terms, string userId, string name) => Task.FromResult<string?>(null);

    public async Task<CoopSeatCheck> CheckSeatAsync(CoopCtx c, CoopTerms terms, string userId, bool host, Guid companyId,
        IReadOnlyCollection<string> heroIds)
    {
        if (!host)
        {
            var (refused, company, fighters) = await c.Pve.CheckHelperAsync(c.Realm, userId, companyId, heroIds);
            return company == null ? CoopSeatCheck.No(refused.Message ?? "You cannot help now.") : new CoopSeatCheck(null, company.Name, fighters);
        }
        var (outcome, leg) = await c.Pve.CheckSiteAsync(c.Realm, userId, terms.Target, companyId, heroIds);
        if (leg == null) return CoopSeatCheck.No(outcome.Message ?? "You cannot go in now.");
        if (ConquestResolver.ResolveOnPlayerVictory(leg.Resolved.Site.Type) != ConquestOutcome.RemoveLocation)
            return CoopSeatCheck.No(CoopService.NotShared);
        return new CoopSeatCheck(null, leg.Company.Name, leg.Fighters, leg);
    }

    public (int Glimmer, int Crystals) CostOf(CoopCtx c, CoopTerms terms, bool host) => (0, 0);

    public Task<string?> WhyShortAsync(CoopCtx c, CoopTerms terms, string userId, bool host) => Task.FromResult<string?>(null);

    /// <summary>The host's fight: the site at its level for the host (a hunt's own, on cleansed land).</summary>
    public async Task<CoopEncounter> EncounterAsync(CoopCtx c, CoopTerms terms, string hostUserId)
    {
        var resolved = await c.Pve.ResolveSiteAsync(c.Realm, terms.Target) ?? throw new CoopRefused("That site is gone.");
        return new CoopEncounter(SiteLevel: await c.Pve.FightLevelForAsync(c.Realm, hostUserId, resolved));
    }

    public async Task<Guid> OpenAsync(CoopCtx c, CoopTerms terms, string userId, bool host, CoopSeatCheck seat, CoopEncounter encounter, CoopFightOf fight)
    {
        if (host)
        {
            var leg = seat.State as WorldPveService.SiteLeg ?? throw new CoopRefused("Look again, then press READY.");
            return (await c.Pve.OpenSiteAsync(c.Realm, userId, leg.Resolved, leg.Fighters, leg.Company, leg.Hunt,
                encounter.SiteLevel, fight, guest: false)).Id;
        }
        var resolved = await c.Pve.ResolveSiteAsync(c.Realm, terms.Target) ?? throw new CoopRefused("That site is gone.");
        return (await c.Pve.OpenSiteAsync(c.Realm, userId, resolved, seat.Fighters ?? new List<string>(), null, null,
            encounter.SiteLevel, fight, guest: true)).Id;
    }

    /// <summary>What the site pays alone at the host's level, for both: the claim prices it the same way.</summary>
    public Task<PvePayDto?> PayAsync(CoopCtx c, CoopTerms terms, CoopEncounter encounter, string userId) =>
        c.Pve.PayOfAsync(c.Realm, terms.Target, null, null, null, null, null, siteLevel: encounter.SiteLevel);

    public Task OnWonAsync(CoopCtx c, PveRun run) => Task.CompletedTask;

    public Task OnLostAsync(CoopCtx c, PveRun hostRun, CoopOutcome how) => Task.CompletedTask;

    /// <summary>Nothing was charged.</summary>
    public Task<int> RefundAsync(CoopCtx c, PveRun run) => Task.FromResult(0);

    public Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimGuestAsync(CoopCtx c, PveRun run, PveClaimRequest request) =>
        c.Pve.ClaimSiteGuestAsync(c.Realm, run.UserId, run, request);
}
