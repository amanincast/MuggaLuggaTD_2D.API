using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services.Coop;

/// <summary>
/// A place on the host's road of the Riftborn's world with the party (coop-fights #6, <c>world:riftborn:r{road}-{region}:{place}</c>).
/// The host needs what they need alone: the world open to them, their own road, the region open, a company beyond the gate. Both fight
/// the host's place at the host's step and easing. A win frees it for the host, as alone (the region, the star, the prizes, the points);
/// the helper is paid the road's pay for that fight and nothing of the road. A loss of the host's drops their region a step, as alone.
/// </summary>
public sealed class RoadKind : ICoopKind
{
    public string Kind => CoopRules.Kinds.Road;

    public bool IsSite(string siteId) => RiftbornWorldRules.IsRoadPlace(siteId);

    /// <summary>As the solo begin: the road's rows are the season's.</summary>
    public CoopRealmLock RealmLock => CoopRealmLock.Queue;

    public bool GuestClaimsAsAlone => false;

    public string? ClaimFirstPrefix => WorldPveService.RoadPlacePrefix;

    /// <summary>Only a place's one true id.</summary>
    public string? WhyNotTerms(CoopTerms terms) =>
        RiftbornWorldRules.TryParseRoadPlace(terms.Target, out int road, out int region, out int place)
        && terms.Target == RiftbornWorldRules.PlaceId(road, region, place) && terms.Empower == 0
            ? null : CoopService.NotShared;

    public Task<string> TargetNameAsync(CoopCtx c, CoopTerms terms)
    {
        RiftbornWorldRules.TryParseRoadPlace(terms.Target, out _, out int region, out int place);
        return Task.FromResult(place == RiftbornWorldRules.SeatIndex
            ? $"The Riftborn's road: the lord's seat of region {region}"
            : $"The Riftborn's road: region {region}, place {place + 1}");
    }

    /// <summary>The leader's road alone: each player has their own.</summary>
    public Task<CoopDeed?> DeedAsync(CoopCtx c, CoopTerms terms, string leader) => Task.FromResult<CoopDeed?>(
        RiftbornWorldRules.TryParseRoadPlace(terms.Target, out _, out int region, out _) ? new CoopDeed(PartyDeeds.StepOfRoadRegion(region), Shared: false) : null);

    public double LeastSeconds(CoopCtx c, CoopTerms terms, CoopEncounter encounter) =>
        RiftbornWorldRules.TryParseRoadPlace(terms.Target, out _, out int region, out _) ? RiftbornWorldRules.MinimumRoadSeconds(RiftbornWorldRules.TierOf(region)) : 0;

    /// <summary>The helper needs nothing of the road, which is the host's, but the world it is in must be open to them.</summary>
    public Task<CoopNo?> WhyNotFriendAsync(CoopCtx c, CoopTerms terms, string userId, string name) => WhyNotThroughAsync(c, userId, name);

    /// <summary>The Riftborn's world is shut to a player until they have passed its trial (Mike, 2026-12-23: nobody is taken past a door they have not opened).</summary>
    internal static async Task<CoopNo?> WhyNotThroughAsync(CoopCtx c, string userId, string name) =>
        await RiftbornWorldService.IsOpenAsync(c.Db, c.Realm, userId) ? null
            : new CoopNo($"{name} has not opened the Riftborn's world yet. It opens at the end of chapter VII.", Door: true);

    public async Task<CoopSeatCheck> CheckSeatAsync(CoopCtx c, CoopTerms terms, string userId, bool host, Guid companyId,
        IReadOnlyCollection<string> heroIds)
    {
        if (!host)
        {
            var (refused, company, fighters) = await c.Pve.CheckHelperAsync(c.Realm, userId, companyId, heroIds);
            return company == null ? CoopSeatCheck.No(refused.Message ?? "You cannot help now.") : new CoopSeatCheck(null, company.Name, fighters);
        }
        var (outcome, leg) = await c.Pve.CheckRoadAsync(c.Realm, userId, terms.Target, companyId, heroIds);
        return leg == null ? CoopSeatCheck.No(outcome.Message ?? "You cannot go in now.") : new CoopSeatCheck(null, leg.Company.Name, leg.Fighters, leg);
    }

    public (int Glimmer, int Crystals) CostOf(CoopCtx c, CoopTerms terms, bool host) => (0, 0);

    public Task<string?> WhyShortAsync(CoopCtx c, CoopTerms terms, string userId, bool host) => Task.FromResult<string?>(null);

    /// <summary>The place as the host meets it next: their road's land, their step, their easing there.</summary>
    public async Task<CoopEncounter> EncounterAsync(CoopCtx c, CoopTerms terms, string hostUserId)
    {
        var (fight, why, _) = await c.Pve.NextRoadFightAsync(c.Realm, hostUserId, terms.Target);
        return new CoopEncounter(Rift: fight?.Encounter ?? throw new CoopRefused(why ?? "That land is not open now."), HostUserId: hostUserId);
    }

    public async Task<Guid> OpenAsync(CoopCtx c, CoopTerms terms, string userId, bool host, CoopSeatCheck seat, CoopEncounter encounter, CoopFightOf fight)
    {
        var leg = host ? seat.State as WorldPveService.RoadLeg ?? throw new CoopRefused("Look again, then press READY.") : null;
        // The helper fights the host's place: its land and kind are the road's, its level and step the host's (the encounter).
        var hostFight = leg?.Fight ?? await HostFightOfAsync(c, terms, encounter);
        var run = await c.Pve.OpenRoadForTwoAsync(c.Realm, userId, terms.Target, hostFight,
            leg?.Fighters ?? seat.Fighters ?? new List<string>(), leg?.Company, fight, guestOf: host ? null : encounter.HostUserId ?? throw new CoopRefused("That land is not open now."));
        return run.Id;
    }

    /// <summary>The host's place as the helper meets it: the road's land and kind of fight, at the host's level and step.</summary>
    private static async Task<WorldPveService.RoadFightOf> HostFightOfAsync(CoopCtx c, CoopTerms terms, CoopEncounter encounter)
    {
        var rift = encounter.Rift ?? throw new CoopRefused("That land is not open now.");
        RiftbornWorldRules.TryParseRoadPlace(terms.Target, out int road, out int region, out int place);
        int season = await RiftbornWorldService.SeasonAsync(c.Db, c.Realm);
        return WorldPveService.RoadEncounter(c.Realm, season, road, region, place, rift.Step, 0) with { Encounter = rift };
    }

    public Task<PvePayDto?> PayAsync(CoopCtx c, CoopTerms terms, CoopEncounter encounter, string userId) =>
        c.Pve.PayOfAsync(c.Realm, terms.Target, encounter.Rift, null, null, null, null);

    public Task OnWonAsync(CoopCtx c, PveRun run) => Task.CompletedTask;

    /// <summary>
    /// The host's region a step weaker, as a fight lost alone (one of 60 s or more), in the fight's ending's transaction. Not under the
    /// realm's turn: the region's row has a revision, so a begin or claim racing it makes one of them run again.
    /// </summary>
    public async Task OnLostAsync(CoopCtx c, PveRun hostRun, CoopOutcome how)
    {
        await c.Pve.CountRoadLossOfAsync(hostRun, hostRun.CoopEndedAt ?? DateTime.UtcNow);
        await c.Db.SaveChangesAsync();
    }

    /// <summary>Nothing was charged.</summary>
    public Task<int> RefundAsync(CoopCtx c, PveRun run) => Task.FromResult(0);

    public Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimGuestAsync(CoopCtx c, PveRun run, PveClaimRequest request) =>
        c.Pve.ClaimRoadGuestAsync(c.Realm, run.UserId, run, request);
}
