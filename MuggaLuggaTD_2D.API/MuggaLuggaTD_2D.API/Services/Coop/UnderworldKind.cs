using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services.Coop;

/// <summary>
/// A gate fight of the Underworld with the party (design underworld §9, <c>world:underworld:r{region}:{place}</c>). The host needs what they need
/// alone; a guest needs heroes of the land's level and may help in any region, reached or not: the realm opened the Underworld to everyone. A win
/// frees the place for the host, as alone (the Great Gate's prizes, the points, the Lord of Death's fall); a loss drops the host's region a step.
/// </summary>
public sealed class UnderworldKind : ICoopKind
{
    public string Kind => CoopRules.Kinds.Underworld;

    public bool IsSite(string siteId) => UnderworldRules.IsPlace(siteId);

    /// <summary>As the solo begin: the regions' rows are the season's.</summary>
    public CoopRealmLock RealmLock => CoopRealmLock.Queue;

    public bool GuestClaimsAsAlone => false;

    public string? ClaimFirstPrefix => UnderworldRules.PlacePrefix;

    /// <summary>Only a place's one true id.</summary>
    public string? WhyNotTerms(CoopTerms terms) => Read(terms) is { } at && terms.Target == UnderworldRules.PlaceId(at.Region, at.Place) && terms.Empower == 0
        ? null : CoopService.NotShared;

    private static (int Region, int Place)? Read(CoopTerms terms) =>
        UnderworldRules.TryParsePlace(terms.Target, out int region, out int place) ? (region, place) : null;

    public Task<string> TargetNameAsync(CoopCtx c, CoopTerms terms) => Task.FromResult(Read(terms) is not { } at ? "the Underworld"
        : UnderworldRules.IsLord(at.Region, at.Place) ? "the Lord of Death"
        : at.Place == UnderworldRules.GreatGate ? $"the Great Gate of {UnderworldRules.NameOf(at.Region)}" : $"the graves of {UnderworldRules.NameOf(at.Region)}");

    /// <summary>The leader's way down alone: a Great Gate the road asks for that they have not broken yet, or the Lord of Death they have not felled.</summary>
    public async Task<CoopDeed?> DeedAsync(CoopCtx c, CoopTerms terms, string leader)
    {
        if (Read(terms) is not { } at || PartyDeeds.StepOfUnderworld(at.Region, at.Place) is not { } step) return null;
        int season = await RiftbornWorldService.SeasonAsync(c.Db, c.Realm);
        bool done = step == RoadRules.Lord ? await UnderworldService.FelledAsync(c.Db, c.Realm, season, leader)
            : (UnderworldService.FirstFreedMask((await UnderworldService.RegionsOfAsync(c.Db, c.Realm, season, leader, tracked: false)).Values) & (1 << (at.Region - 1))) != 0;
        return done ? null : new CoopDeed(step, Shared: false);
    }

    public double LeastSeconds(CoopCtx c, CoopTerms terms, CoopEncounter encounter) =>
        Read(terms) is { } at ? UnderworldRules.LeastSeconds(at.Region, at.Place, encounter.Underworld?.Gates ?? 1) : 0;

    /// <summary>No door of a player's own: the realm opened it, and only the heroes' levels are asked, once they are chosen.</summary>
    public Task<CoopNo?> WhyNotFriendAsync(CoopCtx c, CoopTerms terms, string userId, string name) => Task.FromResult<CoopNo?>(null);

    public async Task<CoopSeatCheck> CheckSeatAsync(CoopCtx c, CoopTerms terms, string userId, bool host, Guid companyId, IReadOnlyCollection<string> heroIds)
    {
        if (host)
        {
            var (outcome, leg) = await c.Pve.CheckUnderworldAsync(c.Realm, userId, terms.Target, companyId, heroIds);
            return leg == null ? CoopSeatCheck.No(outcome.Message ?? "You cannot go in now.") : new CoopSeatCheck(null, leg.Company.Name, leg.Fighters, leg);
        }
        var (refused, company, fighters) = await c.Pve.CheckHelperAsync(c.Realm, userId, companyId, heroIds, OtherWorld.Underworld);
        return company == null ? CoopSeatCheck.No(refused.Message ?? "You cannot help now.") : new CoopSeatCheck(null, company.Name, fighters);
    }

    public (int Glimmer, int Crystals) CostOf(CoopCtx c, CoopTerms terms, bool host) => (0, 0);

    public Task<string?> WhyShortAsync(CoopCtx c, CoopTerms terms, string userId, bool host) => Task.FromResult<string?>(null);

    /// <summary>The place as the host meets it next: the season's land and rules, their step, their easing there.</summary>
    public async Task<CoopEncounter> EncounterAsync(CoopCtx c, CoopTerms terms, string hostUserId)
    {
        var (fight, why, _) = await c.Pve.NextUnderworldFightAsync(c.Realm, hostUserId, terms.Target);
        return new CoopEncounter(Underworld: fight ?? throw new CoopRefused(why ?? "That land is not open now."));
    }

    public async Task<Guid> OpenAsync(CoopCtx c, CoopTerms terms, string userId, bool host, CoopSeatCheck seat, CoopEncounter encounter, CoopFightOf fight)
    {
        var leg = host ? seat.State as WorldPveService.UnderworldLeg ?? throw new CoopRefused("Look again, then press READY.") : null;
        var run = await c.Pve.OpenUnderworldTogetherAsync(c.Realm, userId, encounter.Underworld ?? throw new CoopRefused("That land is not open now."),
            leg?.Fighters ?? seat.Fighters ?? new List<string>(), leg?.Company, fight, guest: !host);
        return run.Id;
    }

    public Task<PvePayDto?> PayAsync(CoopCtx c, CoopTerms terms, CoopEncounter encounter, string userId) =>
        c.Pve.PayOfAsync(c.Realm, terms.Target, null, null, null, null, null, underworld: encounter.Underworld);

    public Task OnWonAsync(CoopCtx c, PveRun run) => Task.CompletedTask;

    /// <summary>The host's region a step weaker, as a fight lost alone, in the fight's ending's transaction. The row has a revision, as the road's.</summary>
    public async Task OnLostAsync(CoopCtx c, PveRun hostRun, CoopOutcome how)
    {
        await c.Pve.CountUnderworldLossOfAsync(hostRun, hostRun.CoopEndedAt ?? DateTime.UtcNow);
        await c.Db.SaveChangesAsync();
    }

    /// <summary>Nothing was charged.</summary>
    public Task<int> RefundAsync(CoopCtx c, PveRun run) => Task.FromResult(0);

    public Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimGuestAsync(CoopCtx c, PveRun run, PveClaimRequest request) =>
        c.Pve.ClaimUnderworldGuestAsync(c.Realm, run.UserId, run, request);
}
