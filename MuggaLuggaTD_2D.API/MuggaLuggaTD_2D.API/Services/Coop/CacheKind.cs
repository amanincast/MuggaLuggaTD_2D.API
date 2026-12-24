using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services.Coop;

/// <summary>
/// A treasure map's cache with the party (coop-fights #8, <c>cache:{map id}</c>). The host needs what they need alone: the map held and
/// unopened, their company at rest in its region. The helper needs nothing but heroes to bring. A win opens the cache for the host (its
/// chest, any next map); the helper is paid from their own run, at its share, and holds no map. A loss keeps the map, as alone.
/// </summary>
public sealed class CacheKind : ICoopKind
{
    public string Kind => CoopRules.Kinds.Cache;

    public bool IsSite(string siteId) => TreasureMapRules.IsSiteId(siteId);

    /// <summary>As the solo begin: the realm is not held for a cache.</summary>
    public CoopRealmLock RealmLock => CoopRealmLock.Queue;

    public bool GuestClaimsAsAlone => false;

    public string? WhyNotTerms(CoopTerms terms) => TreasureMapRules.TryParseSiteId(terms.Target, out _) ? null : CoopService.NotShared;

    public Task<string> TargetNameAsync(CoopCtx c, CoopTerms terms) => Task.FromResult("A buried cache");

    /// <summary>A cache pays each helper once (Gate B): a host who never opens it would otherwise dig it with them for ever.</summary>
    public async Task<CoopNo?> WhyNotFriendAsync(CoopCtx c, CoopTerms terms, string userId, string name) =>
        await HelpedAsync(c, terms, userId) ? new CoopNo($"{name} has already helped dig this cache.") : null;

    private static Task<bool> HelpedAsync(CoopCtx c, CoopTerms terms, string userId) =>
        c.Db.PveRuns.AnyAsync(r => r.GameInstanceId == c.Realm && r.UserId == userId && r.LocationId == terms.Target && r.CoopOutcome == CoopOutcome.Won);

    public async Task<CoopSeatCheck> CheckSeatAsync(CoopCtx c, CoopTerms terms, string userId, bool host, Guid companyId,
        IReadOnlyCollection<string> heroIds)
    {
        if (!host)
        {
            if (await HelpedAsync(c, terms, userId)) return CoopSeatCheck.No("You have already helped dig this cache.");
            var (refused, company, fighters) = await c.Pve.CheckHelperAsync(c.Realm, userId, companyId, heroIds);
            return company == null ? CoopSeatCheck.No(refused.Message ?? "You cannot help now.") : new CoopSeatCheck(null, company.Name, fighters);
        }
        var (outcome, dig) = await c.Pve.CheckCacheAsync(c.Realm, userId, terms.Target, companyId, heroIds);
        return dig == null ? CoopSeatCheck.No(outcome.Message ?? "You cannot dig now.") : new CoopSeatCheck(null, dig.Company.Name, dig.Fighters, dig);
    }

    public (int Glimmer, int Crystals) CostOf(CoopCtx c, CoopTerms terms, bool host) => (0, 0);

    public Task<string?> WhyShortAsync(CoopCtx c, CoopTerms terms, string userId, bool host) => Task.FromResult<string?>(null);

    /// <summary>The host's dig: the cache their map points to.</summary>
    public async Task<CoopEncounter> EncounterAsync(CoopCtx c, CoopTerms terms, string hostUserId)
    {
        var state = await HostMapAsync(c, terms, hostUserId) ?? throw new CoopRefused("You hold no map to that cache.");
        return new CoopEncounter(Cache: WorldPveService.EncounterOf(state));
    }

    public async Task<Guid> OpenAsync(CoopCtx c, CoopTerms terms, string userId, bool host, CoopSeatCheck seat, CoopEncounter encounter, CoopFightOf fight)
    {
        if (host)
        {
            var dig = seat.State as WorldPveService.CacheDig ?? throw new CoopRefused("Look again, then press READY.");
            return (await c.Pve.OpenCacheAsync(c.Realm, userId, terms.Target, dig.State, dig.Fighters, dig.Company, fight, guest: false)).Id;
        }
        // The helper digs the host's cache: its terms, read whoever holds the map.
        var state = await c.Pve.CacheTermsAsync(c.Realm, terms.Target) ?? throw new CoopRefused("That cache is gone.");
        return (await c.Pve.OpenCacheAsync(c.Realm, userId, terms.Target, state, seat.Fighters ?? new List<string>(), null, fight, guest: true)).Id;
    }

    /// <summary>What the cache pays alone, for both: the claim prices it the same way.</summary>
    public Task<PvePayDto?> PayAsync(CoopCtx c, CoopTerms terms, CoopEncounter encounter, string userId) =>
        c.Pve.PayOfAsync(c.Realm, terms.Target, null, null, encounter.Cache, null, null);

    public Task OnWonAsync(CoopCtx c, PveRun run) => Task.CompletedTask;

    public Task OnLostAsync(CoopCtx c, PveRun hostRun, CoopOutcome how) => Task.CompletedTask;

    /// <summary>Nothing was charged: a lost dig keeps the map, as alone.</summary>
    public Task<int> RefundAsync(CoopCtx c, PveRun run) => Task.FromResult(0);

    public Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimGuestAsync(CoopCtx c, PveRun run, PveClaimRequest request) =>
        c.Pve.ClaimCacheGuestAsync(c.Realm, run.UserId, run, request);

    private static async Task<TreasureMapState?> HostMapAsync(CoopCtx c, CoopTerms terms, string hostUserId) =>
        TreasureMapRules.TryParseSiteId(terms.Target, out var mapId) ? await c.Pve.HeldMapAsync(c.Realm, hostUserId, mapId) : null;
}
