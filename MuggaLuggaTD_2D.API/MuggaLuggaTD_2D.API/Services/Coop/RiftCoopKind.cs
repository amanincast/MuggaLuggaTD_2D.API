using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services.Coop;

/// <summary>
/// A rift's fight with a friend (coop-fights #4, <c>rift:{id}:{n}</c>), Great or Lesser. The host needs what they need alone: the rift
/// open, a company at rest in its region, the Great Rift's places in order, a Lesser one theirs to close, past their own lockout; they
/// pay any empowering. The helper needs only to be past their own lockout on the site, and two heroes. Both fight the host's
/// empower level, and both are paid for it (then halved, as everything is). A win seals, chests and counts for the host, as alone;
/// it locks the site for both when it is stored. The helper gets their run's pay and nothing of the rift's.
/// </summary>
public sealed class RiftCoopKind : ICoopKind
{
    public string Kind => CoopRules.Kinds.Rift;

    public bool IsSite(string siteId) => RiftRules.IsSiteId(siteId);

    /// <summary>As the solo begin: the realm is not held for a rift.</summary>
    public CoopRealmLock RealmLock => CoopRealmLock.None;

    public bool GuestClaimsAsAlone => false;

    /// <summary>Only the site's one true id: another spelling of it (<c>:00</c>, a capital id) would miss every lockout and claim kept under it.</summary>
    public string? WhyNotTerms(CoopTerms terms) =>
        RiftRules.TryParseSiteId(terms.Target, out var key, out var index) && Guid.TryParse(key, out var id)
        && terms.Target == RiftRules.SiteId(id.ToString(), index) && terms.Empower >= 0 && terms.Empower <= RiftEmpowerRules.MaxLevel
            ? null : CoopService.NotShared;

    public async Task<string> TargetNameAsync(CoopCtx c, CoopTerms terms)
    {
        var (rift, index, _) = await c.Pve.RiftSiteAsync(c.Realm, terms.Target);
        if (rift == null) return "A rift";
        if (rift.Kind == RiftKind.Lesser) return "A Lesser Rift";
        string place = index switch { 0 => "the Breach", 1 => "the Hollow", _ => "the Heart" };
        return terms.Empower > 0 ? $"A Great Rift: {place}, empowered {terms.Empower}" : $"A Great Rift: {place}";
    }

    /// <summary>The helper needs to be past their own lockout here: the host's march and the rift's rules are the host's.</summary>
    public async Task<string?> WhyNotFriendAsync(CoopCtx c, CoopTerms terms, string userId, string name) =>
        await c.Pve.WhyRiftLockedAsync(c.Realm, userId, terms.Target, DateTime.UtcNow) is null
            ? null
            : $"{name} fought at this rift site too lately.";

    public async Task<CoopSeatCheck> CheckSeatAsync(CoopCtx c, CoopTerms terms, string userId, bool host, Guid companyId,
        IReadOnlyCollection<string> heroIds)
    {
        var (rift, index, refusal) = await c.Pve.RiftSiteAsync(c.Realm, terms.Target);
        if (rift == null) return CoopSeatCheck.No(refusal?.Message ?? "That rift is gone.");
        if (!host)
        {
            if (await c.Pve.WhyRiftLockedAsync(c.Realm, userId, terms.Target, DateTime.UtcNow) is { } locked)
                return CoopSeatCheck.No(locked.Message ?? "You fought here moments ago.");
            var (refused, company, fighters) = await c.Pve.CheckHelperAsync(c.Realm, userId, companyId, heroIds);
            return company == null ? CoopSeatCheck.No(refused.Message ?? "You cannot help now.") : new CoopSeatCheck(null, company.Name, fighters);
        }
        var (outcome, go) = await c.Pve.CheckRiftAsync(c.Realm, userId, rift, index, terms.Empower, companyId, heroIds);
        return go == null ? CoopSeatCheck.No(outcome.Message ?? "You cannot go in now.") : new CoopSeatCheck(null, go.Company?.Name, go.Fighters, 0, go);
    }

    /// <summary>The host pays the empowering, in Dark power; the helper nothing.</summary>
    public (int Glimmer, int Crystals) CostOf(CoopCtx c, CoopTerms terms, bool host) =>
        (0, host && c.Pays ? RiftEmpowerRules.Cost(terms.Empower) : 0);

    public async Task<string?> WhyShortAsync(CoopCtx c, CoopTerms terms, string userId, bool host)
    {
        if (!host || !c.Pays || terms.Empower <= 0) return null;
        return await c.Pve.WhyShortOfCrystalsAsync(c.Realm, userId, terms.Empower);
    }

    /// <summary>The host's rift fight, at the host's empower level.</summary>
    public async Task<CoopEncounter> EncounterAsync(CoopCtx c, CoopTerms terms, string hostUserId)
    {
        var (rift, index, _) = await c.Pve.RiftSiteAsync(c.Realm, terms.Target);
        var encounter = rift == null ? null : await c.Pve.RiftEncounterAsync(c.Realm, rift, index, terms.Empower);
        return new CoopEncounter(Rift: encounter ?? throw new CoopRefused("That rift is gone."));
    }

    public async Task<Guid> OpenAsync(CoopCtx c, CoopTerms terms, string userId, bool host, CoopSeatCheck seat, CoopEncounter encounter, Guid fight)
    {
        if (host)
        {
            var go = seat.State as WorldPveService.RiftGo ?? throw new CoopRefused("Look again, then press READY.");
            // The crystals after every check, as alone; a refusal throws, which undoes the begin.
            List<MaterialGrant>? paid = null;
            if (c.Pays)
            {
                var (spent, tooLittle) = await c.Pve.SpendOnEmpowerAsync(c.Realm, userId, terms.Empower, go.SiteId);
                if (tooLittle != null) throw new CoopRefused(tooLittle.Message ?? "Not enough Dark crystals.");
                paid = spent;
            }
            return (await c.Pve.OpenRiftAsync(c.Realm, userId, go, paid, fight, guest: false)).Id;
        }
        // The helper fights the host's rift, at the host's empower level, with their own two.
        var (rift, index, _) = await c.Pve.RiftSiteAsync(c.Realm, terms.Target);
        if (rift == null || encounter.Rift == null) throw new CoopRefused("That rift is gone.");
        var theirs = new WorldPveService.RiftGo(rift, index, RiftRules.SiteId(rift.Id.ToString(), index), encounter.Rift, null,
            seat.Fighters ?? new List<string>());
        return (await c.Pve.OpenRiftAsync(c.Realm, userId, theirs, null, fight, guest: true)).Id;
    }

    /// <summary>What the rift pays alone at the host's empower level: both are rewarded for it.</summary>
    public Task<PvePayDto?> PayAsync(CoopCtx c, CoopTerms terms, CoopEncounter encounter, string userId) =>
        c.Pve.PayOfAsync(c.Realm, terms.Target, encounter.Rift, null, null, null, null);

    /// <summary>
    /// The win stored: the host's clear is written now, before either claims (their lockout, and the place won). The helper's lockout
    /// is the won run itself (<see cref="WorldPveService.WhyRiftLockedAsync"/>): a clear would count as a place won.
    /// </summary>
    public Task OnWonAsync(CoopCtx c, PveRun run) => run.CoopGuest == false
        ? c.Pve.MarkRiftFoughtAsync(run.GameInstanceId, run.UserId, run.LocationId, DateTime.UtcNow)
        : Task.CompletedTask;

    public Task OnLostAsync(CoopCtx c, PveRun hostRun, CoopOutcome how) => Task.CompletedTask;

    /// <summary>A fight that never ran gives the host their crystals back, once; the helper paid none. No Glimmer to tell of.</summary>
    public async Task<int> RefundAsync(CoopCtx c, PveRun run)
    {
        await c.Pve.ReturnRiftCrystalsAsync(run);
        return 0;
    }

    public Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimGuestAsync(CoopCtx c, PveRun run, PveClaimRequest request) =>
        c.Pve.ClaimRiftGuestAsync(c.Realm, run.UserId, run, request);
}
