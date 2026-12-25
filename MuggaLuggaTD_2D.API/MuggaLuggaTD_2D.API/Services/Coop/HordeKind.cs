using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services.Coop;

/// <summary>
/// A site the horde holds, its lair or a wild warlord, with the party (coop-fights #5): <c>horde:{site}</c>, begun as <c>pve/begin</c> begins it
/// alone. The host needs what they need alone (the site held, their company at it), and the lair's try is counted on the host (their
/// stake, on wild land). Both fight at the host's level and ease. A win frees, reclaims or cleanses for the host as alone, chests to the
/// stakeholders; the helper is paid from their own run, with no stake and no chest. Not the warbands met on the roads.
/// </summary>
public sealed class HordeKind : ICoopKind
{
    public string Kind => CoopRules.Kinds.Horde;

    public bool IsSite(string siteId) => HordeRules.IsSiteId(siteId);

    /// <summary>As the solo begin: a lair's try is written to the map.</summary>
    public CoopRealmLock RealmLock => CoopRealmLock.Run;

    public bool GuestClaimsAsAlone => false;

    public string? ClaimFirstPrefix => HordeRules.SitePrefix;

    public string? WhyNotTerms(CoopTerms terms) => HordeRules.IsSiteId(terms.Target) ? null : CoopService.NotShared;

    public async Task<string> TargetNameAsync(CoopCtx c, CoopTerms terms)
    {
        var resolved = WorldRegionBlob.ResolveSite(await c.Pve.ReadMapAsync(c.Realm), HordeRules.TargetOf(terms.Target));
        if (resolved == null) return "The horde";
        string name = Naming.SiteName(resolved.Region, Naming.RegionName(resolved.Region), resolved.Site);
        return string.IsNullOrEmpty(name) ? resolved.Site.Type.ToString() : name;
    }

    /// <summary>The helper needs nothing of the land: the host's march is enough.</summary>
    public Task<CoopNo?> WhyNotFriendAsync(CoopCtx c, CoopTerms terms, string userId, string name) => Task.FromResult<CoopNo?>(null);

    public async Task<CoopSeatCheck> CheckSeatAsync(CoopCtx c, CoopTerms terms, string userId, bool host, Guid companyId,
        IReadOnlyCollection<string> heroIds)
    {
        if (!host)
        {
            var (refused, company, fighters) = await c.Pve.CheckHelperAsync(c.Realm, userId, companyId, heroIds);
            return company == null ? CoopSeatCheck.No(refused.Message ?? "You cannot help now.") : new CoopSeatCheck(null, company.Name, fighters);
        }
        var world = await c.Pve.ReadMapAsync(c.Realm);
        if (world == null) return CoopSeatCheck.No("World view data not found.");
        var (outcome, leg) = await c.Pve.CheckHordeAsync(world, c.Realm, userId, terms.Target, companyId, heroIds);
        return leg == null ? CoopSeatCheck.No(outcome.Message ?? "You cannot go in now.") : new CoopSeatCheck(null, leg.Company.Name, leg.Fighters, leg);
    }

    public (int Glimmer, int Crystals) CostOf(CoopCtx c, CoopTerms terms, bool host) => (0, 0);

    public Task<string?> WhyShortAsync(CoopCtx c, CoopTerms terms, string userId, bool host) => Task.FromResult<string?>(null);

    /// <summary>The fight as the host meets it next: their ease, their try not yet counted (it is, as their run opens).</summary>
    public async Task<CoopEncounter> EncounterAsync(CoopCtx c, CoopTerms terms, string hostUserId)
    {
        var resolved = WorldRegionBlob.ResolveSite(await c.Pve.ReadMapAsync(c.Realm), HordeRules.TargetOf(terms.Target))
                       ?? throw new CoopRefused("That site is gone.");
        return new CoopEncounter(Horde: WorldPveService.NextHordeEncounterOf(resolved, hostUserId));
    }

    /// <summary>Under the realm's lock, which the room already holds for this kind (<see cref="RealmLock"/>): this joins it.</summary>
    public Task<Guid> OpenAsync(CoopCtx c, CoopTerms terms, string userId, bool host, CoopSeatCheck seat, CoopEncounter encounter, CoopFightOf fight) =>
        Data.RealmLock.RunAsync(c.Db, c.Realm, async realm =>
        {
            var world = await realm.LoadMapAsync() ?? throw new CoopRefused("World view data not found.");
            var leg = host ? seat.State as WorldPveService.HordeLeg ?? throw new CoopRefused("Look again, then press READY.") : null;
            var (run, _) = await c.Pve.OpenHordeAsync(realm, world, c.Realm, userId, terms.Target, leg?.Fighters ?? seat.Fighters ?? new List<string>(),
                leg?.Company, encounter.Horde?.Level, fight, guest: !host);
            return run.Id;
        });

    public Task<PvePayDto?> PayAsync(CoopCtx c, CoopTerms terms, CoopEncounter encounter, string userId) =>
        c.Pve.PayOfAsync(c.Realm, terms.Target, null, null, null, encounter.Horde, null);

    public Task OnWonAsync(CoopCtx c, PveRun run) => Task.CompletedTask;

    /// <summary>The host's try was counted as the fight opened, as alone.</summary>
    public Task OnLostAsync(CoopCtx c, PveRun hostRun, CoopOutcome how) => Task.CompletedTask;

    /// <summary>Nothing was charged.</summary>
    public Task<int> RefundAsync(CoopCtx c, PveRun run) => Task.FromResult(0);

    public Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimGuestAsync(CoopCtx c, PveRun run, PveClaimRequest request) =>
        c.Pve.ClaimHordeGuestAsync(c.Realm, run.UserId, run, request);
}
