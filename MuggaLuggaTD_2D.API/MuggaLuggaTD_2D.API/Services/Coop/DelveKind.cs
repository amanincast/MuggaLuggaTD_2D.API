using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services.Coop;

/// <summary>
/// A leg of the Earth Kingdom's delve (design co-op): the first kind, and the one co-op was built for. Every player must be able
/// to take the leg alone (the Earth Kingdom open, the checkpoint above it reached) with a company there. The host alone burns the
/// leg's Glimmer (Mike, 2026-12-23: together they earn what one run would, so they pay what one would). Everything a leg's claim does is the claimer's own (their checkpoint), so the guest claims as alone.
/// </summary>
public sealed class DelveKind : ICoopKind
{
    public string Kind => CoopRules.Kinds.Delve;
    public bool IsSite(string siteId) => DelveRules.IsSiteId(siteId);
    public CoopRealmLock RealmLock => CoopRealmLock.Queue;
    public bool GuestClaimsAsAlone => true;

    public string? WhyNotTerms(CoopTerms terms) => CoopRules.WhyNotDepth(terms.Depth);

    public Task<string> TargetNameAsync(CoopCtx c, CoopTerms terms) => Task.FromResult($"The Earth Kingdom, leg {terms.Depth}");

    /// <summary>Each player's own checkpoint, and the road's step where the leg is one.</summary>
    public Task<CoopDeed?> DeedAsync(CoopCtx c, CoopTerms terms, string leader) => Task.FromResult<CoopDeed?>(new CoopDeed(PartyDeeds.StepOfDepth(terms.Depth), Shared: true));

    public async Task<CoopNo?> WhyNotFriendAsync(CoopCtx c, CoopTerms terms, string userId, string name)
    {
        if (!await DelveService.IsUnlockedAsync(c.Db, c.Realm, userId)) return new CoopNo($"{name} has not opened the Earth Kingdom yet. The Deep Envoy opens it in chapter VI.", Door: true);
        int deepest = await DelveService.DeepestOfAsync(c.Db, c.Realm, userId);
        return WhyTooDeep(name, deepest, terms.Depth);
    }

    /// <summary>A leg is open to a player from the checkpoint above it: their deepest, or one past it.</summary>
    private static CoopNo? WhyTooDeep(string name, int deepest, int depth) =>
        depth - 1 > deepest ? new CoopNo($"{name} has not reached the checkpoint above depth {depth}.") : null;

    public async Task<CoopSeatCheck> CheckSeatAsync(CoopCtx c, CoopTerms terms, string userId, bool host, Guid companyId,
        IReadOnlyCollection<string> heroIds)
    {
        var (refused, leg) = await c.Pve.CheckDelveAsync(c.Realm, userId, terms.Depth, companyId, heroIds);
        return leg == null
            ? CoopSeatCheck.No(refused.Message ?? "You cannot go down now.")
            : new CoopSeatCheck(null, leg.Company.Name, leg.Fighters, leg);
    }

    public (int Glimmer, int Crystals) CostOf(CoopCtx c, CoopTerms terms, bool host) => (host && c.Pays ? GlimmerRules.Cost(terms.Depth) : 0, 0);

    public async Task<string?> WhyShortAsync(CoopCtx c, CoopTerms terms, string userId, bool host) =>
        host && c.Pays ? GlimmerRules.WhyShort(terms.Depth, await c.Pve.GlimmerOfAsync(c.Realm, userId)) : null;

    public async Task<CoopEncounter> EncounterAsync(CoopCtx c, CoopTerms terms, string hostUserId) =>
        new(Delve: await c.Pve.DelveEncounterAsync(c.Realm, terms.Depth));

    public async Task<Guid> OpenAsync(CoopCtx c, CoopTerms terms, string userId, bool host, CoopSeatCheck seat, CoopEncounter encounter, CoopFightOf fight)
    {
        if (host && await c.Pve.BurnGlimmerAsync(c.Realm, userId, terms.Depth) is { } tooLittle) throw new CoopRefused(tooLittle.Message ?? "Not enough Glimmer.");
        return (await c.Pve.OpenDelveAsync(c.Realm, userId, (WorldPveService.DelveLeg)seat.State!, fight, guest: !host)).Run.Id;
    }

    public Task<PvePayDto?> PayAsync(CoopCtx c, CoopTerms terms, CoopEncounter encounter, string userId) =>
        c.Pve.PayOfAsync(c.Realm, DelveRules.SiteId(terms.Depth), null, null, null, null, encounter.Delve);

    public Task OnWonAsync(CoopCtx c, PveRun run) => Task.CompletedTask;

    public Task OnLostAsync(CoopCtx c, PveRun hostRun, CoopOutcome how) => Task.CompletedTask;

    public async Task<int> RefundAsync(CoopCtx c, PveRun run)
    {
        if (run.GlimmerPaid is not (> 0 and int paid)) return 0;
        await c.Wallet.GrantAsync(run.GameInstanceId, run.UserId,
            new List<MaterialGrant> { new() { MaterialName = GlimmerRules.Name, Quantity = paid } }, $"coop-refund run={run.Id}");
        return paid;
    }

    public Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimGuestAsync(CoopCtx c, PveRun run, PveClaimRequest request) =>
        throw new InvalidOperationException("A leg's guest claims as alone.");
}
