using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services.Coop;

/// <summary>What a kind needs to answer: the database, the PvE service whose solo rules it reuses, and the realm.</summary>
public sealed record CoopCtx(ApplicationDbContext Db, WorldPveService Pve, MaterialWalletService Wallet, Guid Realm, bool Pays);

/// <summary>Which fight a room is for (design coop-fights §3). <c>Depth</c> is the delve's leg; <c>Empower</c> a rift's (the host pays).</summary>
public sealed record CoopTerms(string Kind, string Target, int Depth, int Empower);

/// <summary>
/// The step of the long road a win is (<see cref="PartyDeeds"/>): for everyone in the fight (<c>Shared</c>), or for its leader alone. A shared one
/// of no step is a leg between the road's checkpoints: a new checkpoint for whoever has not been there.
/// </summary>
public sealed record CoopDeed(string? Step, bool Shared);

/// <summary>Why a member can't come to a fight. <c>Door</c>: it is beyond a door to another world they have not opened.</summary>
public sealed record CoopNo(string Why, bool Door = false);

/// <summary>One player sat down for these terms: why not, or the company and the heroes that go in.</summary>
public sealed record CoopSeatCheck(string? Why, string? CompanyName = null, List<string>? Fighters = null, object? State = null)
{
    public static CoopSeatCheck No(string why) => new(why);
}

/// <summary>
/// The host's encounter, which every player is sent: the fields <c>pve/begin</c> would have sent alone. <c>SiteLevel</c> is the level a
/// site of the world is fought at for the host (its own, or a hunt's), which every run takes; it stays on the server,
/// as does <c>HostUserId</c>, whose road a road fight is at (six roads are shared by more players than six).
/// </summary>
public sealed record CoopEncounter(DelveEncounterDto? Delve = null, RiftEncounterDto? Rift = null, BountyEncounterDto? Bounty = null,
    CacheEncounterDto? Cache = null, HordeEncounterDto? Horde = null, MarchesEncounterDto? Marches = null, int? SiteLevel = null, string? HostUserId = null,
    UnderworldEncounterDto? Underworld = null)
{
    /// <summary>The level it is fought at, which the lobby and the call say.</summary>
    public int Level => Delve?.Level ?? Rift?.Level ?? Bounty?.Level ?? Cache?.Level ?? Horde?.Level ?? Marches?.Level ?? Underworld?.Level ?? SiteLevel ?? 0;
}

/// <summary>
/// The realm lock a kind's begin takes, outside the players' own: Run where its solo begin changes the map (<c>PveController.Begin</c>), else Queue.
/// Queue even where the solo begin takes none: several runs and what the host paid must not land on both sides of a season's end.
/// </summary>
public enum CoopRealmLock { Queue, Run }

/// <summary>
/// Why a fight together cannot open. Thrown, not returned: only a throw undoes the transaction it happens in. <c>UserId</c> names the player it is about,
/// when it is one.
/// </summary>
public sealed class CoopRefused(string message, string? userId = null) : Exception(message)
{
    public string? UserId { get; } = userId;
}

/// <summary>
/// One kind of fight a party can share (design coop-fights §3). Each keeps its solo rules for who may go, what is charged, how a run
/// opens, what a loss costs and what a guest keeps; <see cref="CoopService"/> holds the room, the READYs and the endings. A kind
/// calls its solo begin's own checks, never a copy of them. One kind per file.
/// </summary>
public interface ICoopKind
{
    /// <summary>The kind's name (<see cref="CoopRules.Kinds"/>).</summary>
    string Kind { get; }

    /// <summary>Whether a run at this site id is one of this kind's.</summary>
    bool IsSite(string siteId);

    /// <summary>The realm lock its begin takes, outside the players' begin locks.</summary>
    CoopRealmLock RealmLock { get; }

    /// <summary>
    /// True when the guest's claim is the solo claim itself, because everything it does is the guest's own (the delve: their
    /// checkpoint). Otherwise the guest is paid by <see cref="ClaimGuestAsync"/> and the claim returns before any world change.
    /// </summary>
    bool GuestClaimsAsAlone { get; }

    /// <summary>
    /// A won fight at any site id that begins so is claimed before the next together, not only one at the same site: the horde, the road and the
    /// Underworld free a place only by the host's claim, so a host who never claims could take helpers from place to place, each paid.
    /// </summary>
    string? ClaimFirstPrefix => null;

    /// <summary>The terms as they arrive, read into this kind's (the delve's target is its leg's site id); why not, or null.</summary>
    string? WhyNotTerms(CoopTerms terms);

    /// <summary>The name a player sees for the fight.</summary>
    Task<string> TargetNameAsync(CoopCtx c, CoopTerms terms);

    /// <summary>What a win is on the road, or null when it is no step of it. Asked once, as the lobby opens.</summary>
    Task<CoopDeed?> DeedAsync(CoopCtx c, CoopTerms terms, string leader) => Task.FromResult<CoopDeed?>(null);

    /// <summary>
    /// The seconds a win takes at the very least, asked as the host reports one: it is stored for every player, and a rift's credits each of them
    /// at once. A run's claim is not asked again: it can come hours later.
    /// </summary>
    double LeastSeconds(CoopCtx c, CoopTerms terms, CoopEncounter encounter) => 0;

    /// <summary>Whether a member could come along at all, before any heroes are chosen (asked as they are called); why not, or null.</summary>
    Task<CoopNo?> WhyNotFriendAsync(CoopCtx c, CoopTerms terms, string userId, string name);

    /// <summary>One player with this company and these heroes, checked as the solo begin checks them, the cost aside.</summary>
    Task<CoopSeatCheck> CheckSeatAsync(CoopCtx c, CoopTerms terms, string userId, bool host, Guid companyId, IReadOnlyCollection<string> heroIds);

    /// <summary>What a player pays to go in: (Glimmer, crystals). Only the host ever pays.</summary>
    (int Glimmer, int Crystals) CostOf(CoopCtx c, CoopTerms terms, bool host);

    /// <summary>Whether the player holds what they would pay; why not, or null.</summary>
    Task<string?> WhyShortAsync(CoopCtx c, CoopTerms terms, string userId, bool host);

    /// <summary>The fight both are sent: the host's, built from the host's state where the kind has any.</summary>
    Task<CoopEncounter> EncounterAsync(CoopCtx c, CoopTerms terms, string hostUserId);

    /// <summary>Charges the player and opens their run, inside the begin's one transaction. Throws <see cref="CoopRefused"/>.</summary>
    Task<Guid> OpenAsync(CoopCtx c, CoopTerms terms, string userId, bool host, CoopSeatCheck seat, CoopEncounter encounter, CoopFightOf fight);

    /// <summary>What a win would pay this player alone (the room splits it: <see cref="CoopRules.Share"/>).</summary>
    Task<PvePayDto?> PayAsync(CoopCtx c, CoopTerms terms, CoopEncounter encounter, string userId);

    /// <summary>A run stored as won, before its claim (a rift's lockout, for both).</summary>
    Task OnWonAsync(CoopCtx c, PveRun run);

    /// <summary>The host's run ended lost, quit or dropped: what a loss costs alone (a road's step).</summary>
    Task OnLostAsync(CoopCtx c, PveRun hostRun, CoopOutcome how);

    /// <summary>Gives back what this kind charged the run, once; the Glimmer returned, for the player to be told.</summary>
    Task<int> RefundAsync(CoopCtx c, PveRun run);

    /// <summary>
    /// A guest's won run: their own share of the pay and nothing of the host's world (see <see cref="GuestClaimsAsAlone"/>). The run
    /// is already taken (claimed) when this is called, and the claim returns straight after it, before the controller's quest,
    /// season and world branches: everything the guest is owed is granted here.
    /// </summary>
    Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimGuestAsync(CoopCtx c, PveRun run, PveClaimRequest request);
}

/// <summary>Every kind a party can share. A kind not listed yet is refused as the lobby opens.</summary>
public static class CoopKinds
{
    /// <summary>The site kind is last: it is any site of the world no other kind names.</summary>
    public static readonly IReadOnlyList<ICoopKind> All = new ICoopKind[]
    {
        new DelveKind(), new RiftCoopKind(), new CacheKind(), new HordeKind(), new MarchesKind(), new BountyKind(), new GateKind(), new RoadKind(),
        new SovereignKind(), new UnderworldKind(), new SiteKind(),
    };

    /// <summary>The kind by name: none named is the delve, as before kinds (an older client).</summary>
    public static ICoopKind? Find(string? kind) => All.FirstOrDefault(k => k.Kind == (string.IsNullOrEmpty(kind) ? CoopRules.Kinds.Delve : kind));

    /// <summary>The kind whose run is at this site.</summary>
    public static ICoopKind? ForSite(string? siteId) => siteId == null ? null : All.FirstOrDefault(k => k.IsSite(siteId));
}
