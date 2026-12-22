using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services.Coop;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>What a co-op call came to: a value, or why not in words ready to show.</summary>
public sealed record CoopAnswer<T>(T? Value, int Status = 200, string? Message = null) where T : class
{
    public bool Ok => Status == 200;
    public static CoopAnswer<T> No(string message) => new(null, 409, message);
    public static CoopAnswer<T> NotFound => new(null, 404, "That group is gone.");
}

/// <summary>
/// The switches (<c>Coop:Enabled</c>, <c>Coop:Pays</c>). With Pays off nothing is burned, opened or granted.
/// <c>Coop:SettleOnStart</c> is off in Development only: several APIs share that database, and one starting would end the
/// fights on another.
/// </summary>
public sealed record CoopSettings(bool Enabled, bool Pays, bool SettleOnStart = true)
{
    public static CoopSettings From(IConfiguration configuration) =>
        new(configuration.GetValue("Coop:Enabled", false), configuration.GetValue("Coop:Pays", false), configuration.GetValue("Coop:SettleOnStart", true));
}

/// <summary>
/// Two friends in one fight (design co-op §4, and coop-fights §3 for fights beyond the delve; Unity repo). Each has an ordinary run of
/// their own: opened together, both or neither, and claimed apart. The host's PC runs the fight and says how it ended; that is stored
/// on both runs before the guest hears it, and only a run stored as won is ever paid. A run whose player did not end the fight gets
/// back what it was charged. What a fight asks, charges, opens and pays is its kind's (<see cref="ICoopKind"/>); the room is here.
/// </summary>
public class CoopService
{
    public const string ClosedNow = "Playing together is closed for now.";
    public const string InAFight = "You are in a fight with a friend.";
    public const string NotShared = "That fight can't be shared yet.";

    /// <summary>How long both players have to reach the relay once a fight begins, and the longest a fight can be.</summary>
    public static readonly TimeSpan ArriveWithin = TimeSpan.FromSeconds(90), LongestFight = TimeSpan.FromHours(2);
    private static readonly TimeSpan GatheringIdle = TimeSpan.FromMinutes(15);

    private readonly ApplicationDbContext _context;
    private readonly CoopRooms _rooms;
    private readonly WorldPveService _pve;
    private readonly MaterialWalletService _wallet;
    private readonly SeasonScoreService _seasons;
    private readonly IGameContentProvider _content;
    private readonly IHubContext<GameHub> _hub;
    private readonly RealmPresence _presence;
    private readonly ISessionLog _sessionLog;
    private readonly ILogger<CoopService> _logger;
    private readonly CoopSettings _settings;
    private readonly TimeProvider _clock;

    public CoopService(ApplicationDbContext context, CoopRooms rooms, WorldPveService pve, MaterialWalletService wallet,
        SeasonScoreService seasons, IGameContentProvider content, IHubContext<GameHub> hub, RealmPresence presence,
        ISessionLog sessionLog, ILogger<CoopService> logger, CoopSettings settings, TimeProvider clock)
    {
        _context = context;
        _rooms = rooms;
        _pve = pve;
        _wallet = wallet;
        _seasons = seasons;
        _content = content;
        _hub = hub;
        _presence = presence;
        _sessionLog = sessionLog;
        _logger = logger;
        _settings = settings;
        _clock = clock;
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private CoopCtx Ctx(Guid realm) => new(_context, _pve, _wallet, realm, _settings.Pays);

    /// <summary>
    /// The kind and terms a request names, or why not. No kind is the delve, at its depth, as an older client asks; the delve's target
    /// is always its leg's site id.
    /// </summary>
    private static (ICoopKind? Kind, CoopTerms? Terms, string? Why) TermsOf(string? kindName, string? target, int depth, int empower)
    {
        var kind = CoopKinds.Find(kindName);
        if (kind == null || target?.Length > MaxTarget) return (null, null, NotShared);
        if (kind.Kind == CoopRules.Kinds.Delve)
        {
            if (!string.IsNullOrEmpty(target) && DelveRules.TryParseSiteId(target, out int leg)) depth = leg;
            target = DelveRules.SiteId(depth);
            empower = 0;
        }
        else depth = 0;
        if (string.IsNullOrEmpty(target)) return (null, null, "Which fight?");
        var terms = new CoopTerms(kind.Kind, target, depth, Math.Max(0, empower));
        return kind.WhyNotTerms(terms) is { } why ? (null, null, why) : (kind, terms, null);
    }

    // -----------------------------------------------------------------
    // Gathering
    // -----------------------------------------------------------------

    /// <summary>
    /// The caller's accepted friends who play in this realm, those online first. Asked about a fight (<paramref name="kind"/> and
    /// <paramref name="target"/>), each says why they could not come, or null.
    /// </summary>
    public async Task<List<CoopFriendDto>> FriendsAsync(Guid realm, string userId, string? kind = null, string? target = null)
    {
        if (!_settings.Enabled || !await _context.PlayerGameData.AnyAsync(p => p.GameInstanceId == realm && p.UserId == userId)) return new();
        var asked = Asked(kind, target);
        var friends = await FriendsOf(userId).ToListAsync();
        var here = await _context.PlayerGameData.AsNoTracking()
            .Where(p => p.GameInstanceId == realm && friends.Contains(p.UserId)).Select(p => p.UserId).ToListAsync();
        var list = new List<CoopFriendDto>();
        foreach (var id in here)
        {
            string name = await NameOfAsync(id);
            list.Add(new CoopFriendDto(id, name, IsOnline(realm, id),
                await DelveService.IsUnlockedAsync(_context, realm, id), await DelveService.DeepestOfAsync(_context, realm, id),
                await WhyNotFriendAsync(realm, asked, id, name)));
        }
        return list.OrderByDescending(f => f.Online).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Everyone else who plays in this realm, less anyone blocked either way: friends (online first), then those who ask the
    /// caller, those the caller asked, the rest; by name. Friendship is how co-op begins, so this is where it is asked for.
    /// A few queries for the whole realm; only friends are looked up further, and asked about a fight when one is named.
    /// </summary>
    public async Task<List<CoopPersonDto>> PeopleAsync(Guid realm, string userId, string? kind = null, string? target = null)
    {
        if (!_settings.Enabled || !await _context.PlayerGameData.AnyAsync(p => p.GameInstanceId == realm && p.UserId == userId)) return new();
        var asked = Asked(kind, target);
        var others = await _context.PlayerGameData.AsNoTracking()
            .Where(p => p.GameInstanceId == realm && p.UserId != userId)
            .Join(_context.Users, p => p.UserId, u => u.Id, (p, u) => new { u.Id, Name = u.DisplayName ?? u.UserName })
            .Distinct().ToListAsync();
        var blocked = (await _context.UserBlocks.AsNoTracking()
            .Where(b => b.BlockerId == userId || b.BlockedUserId == userId)
            .Select(b => b.BlockerId == userId ? b.BlockedUserId : b.BlockerId).ToListAsync()).ToHashSet();
        var ties = await _context.Friendships.AsNoTracking()
            .Where(f => f.RequesterId == userId || f.AddresseeId == userId).ToListAsync();

        var people = new List<CoopPersonDto>();
        foreach (var other in others.Where(o => !blocked.Contains(o.Id)))
        {
            var tie = ties.FirstOrDefault(f => f.RequesterId == other.Id || f.AddresseeId == other.Id);
            var (relation, requestId) = RelationOf(tie, userId, Now);
            string name = other.Name ?? "A player";
            people.Add(relation == CoopRelation.Friend
                ? new CoopPersonDto(other.Id, name, relation, null, IsOnline(realm, other.Id),
                    await DelveService.IsUnlockedAsync(_context, realm, other.Id), await DelveService.DeepestOfAsync(_context, realm, other.Id),
                    await WhyNotFriendAsync(realm, asked, other.Id, name))
                : new CoopPersonDto(other.Id, name, relation, requestId, null, null, null));
        }
        return people
            .OrderBy(p => Array.IndexOf(RelationOrder, p.Relation))
            .ThenByDescending(p => p.Online == true)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The fight a list is asked about, if one is named whole (a kind and its target); otherwise nothing is asked.</summary>
    private static (ICoopKind? Kind, CoopTerms? Terms, string? Why) Asked(string? kind, string? target) =>
        string.IsNullOrEmpty(target) ? default
        : target.Length > MaxTarget ? (null, null, NotShared)
        : TermsOf(kind, target, 0, 0);

    /// <summary>The longest target any kind names (a site id); anything longer is no fight.</summary>
    private const int MaxTarget = 128;

    /// <summary>Why this friend could not come to the fight asked about; null when none was asked, or they may.</summary>
    private async Task<string?> WhyNotFriendAsync(Guid realm, (ICoopKind? Kind, CoopTerms? Terms, string? Why) asked, string friendId, string name) =>
        asked.Why ?? (asked.Kind == null ? null : await asked.Kind.WhyNotFriendAsync(Ctx(realm), asked.Terms!, friendId, name));

    private static readonly string[] RelationOrder = { CoopRelation.Friend, CoopRelation.AsksYou, CoopRelation.Asked, CoopRelation.None };

    /// <summary>
    /// What one friendship row makes the other player to <paramref name="me"/>. A request of mine they turned down still reads "asked"
    /// until the day's wait is over (<see cref="Controllers.FriendshipController.AskAgainAfter"/>); then it is "none", and I may ask again.
    /// </summary>
    public static (string Relation, Guid? RequestId) RelationOf(Friendship? tie, string me, DateTime now) => tie switch
    {
        null => (CoopRelation.None, null),
        { Status: FriendshipStatus.Accepted } => (CoopRelation.Friend, null),
        { Status: FriendshipStatus.Pending } when tie.AddresseeId == me => (CoopRelation.AsksYou, tie.Id),
        { Status: FriendshipStatus.Pending } => (CoopRelation.Asked, tie.Id),
        _ when tie.RequesterId == me && now - tie.UpdatedAt < Controllers.FriendshipController.AskAgainAfter => (CoopRelation.Asked, null),
        _ => (CoopRelation.None, null),
    };

    /// <summary>The caller's room. While a leg gathers, how far each has reached is read again: a leg won together moves it at the claim.</summary>
    public async Task<CoopRoomDto?> MineAsync(Guid realm, string userId)
    {
        if (_rooms.Of(userId) is not { } room || room.Realm != realm) return null;
        if (room.State == CoopRoomState.Gathering && room.Kind == CoopRules.Kinds.Delve)
            foreach (var seat in room.Seats) seat.Deepest = await DelveService.DeepestOfAsync(_context, realm, seat.UserId);
        return ToDto(room);
    }

    public async Task<CoopAnswer<CoopRoomDto>> InviteAsync(Guid realm, string userId, CoopInviteRequest request)
    {
        if (!_settings.Enabled) return CoopAnswer<CoopRoomDto>.No(ClosedNow);
        var (kind, terms, badTerms) = TermsOf(request.Kind, request.Target, request.Depth, request.Empower);
        if (kind == null) return CoopAnswer<CoopRoomDto>.No(badTerms!);
        string friendId = request.FriendUserId ?? "";
        if (!await FriendsOf(userId).ContainsAsync(friendId)) return CoopAnswer<CoopRoomDto>.No("Only friends can fight together.");
        if (!IsOnline(realm, friendId)) return CoopAnswer<CoopRoomDto>.No("They are not in this realm right now.");

        var friend = new CoopSeat(friendId, await NameOfAsync(friendId));
        if (kind.Kind == CoopRules.Kinds.Delve) friend.Deepest = await DelveService.DeepestOfAsync(_context, realm, friendId);
        if (await kind.WhyNotFriendAsync(Ctx(realm), terms!, friendId, friend.Name) is { } cannot) return CoopAnswer<CoopRoomDto>.No(cannot);

        var me = new CoopSeat(userId, await NameOfAsync(userId));
        if (await FillAsync(realm, kind, terms!, me, host: true, request.CompanyId, request.HeroIds) is { } why) return CoopAnswer<CoopRoomDto>.No(why);

        // Whoever invites leaves the group they were in, unless it is fighting. Not before the new one can be made.
        var old = _rooms.Of(userId);
        if (_rooms.Full || (_rooms.Of(friendId) is { } theirs && theirs != old))
            return CoopAnswer<CoopRoomDto>.No($"{friend.Name} is in another group. Try again in a moment.");
        if (old != null)
        {
            if (old.State == CoopRoomState.Fighting) return CoopAnswer<CoopRoomDto>.No(InAFight);
            await LeaveAsync(old.Realm, old.Id, userId);
        }

        var room = new CoopRoom(realm, me, friend) { ExpiresAt = Now.AddSeconds(CoopRules.InviteSeconds) };
        await SetTermsAsync(room, kind, terms!);
        if (!_rooms.TryAdd(room)) return CoopAnswer<CoopRoomDto>.No($"{friend.Name} is in another group. Try again in a moment.");
        Log("COOP-INVITE", room, "");
        await PushAsync(friend.UserId, "CoopInvited", ToDto(room));
        return new(ToDto(room));
    }

    public Task<CoopAnswer<CoopRoomDto>> AcceptAsync(Guid realm, Guid roomId, string userId, CoopAcceptRequest request) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (seat != room.Guest || room.State != CoopRoomState.Invited || Now > room.ExpiresAt)
                return CoopAnswer<CoopRoomDto>.No("There is no invite to answer.");
            if (CoopKinds.Find(room.Kind) is not { } kind) return CoopAnswer<CoopRoomDto>.No(NotShared);
            if (await FillAsync(realm, kind, room.Terms, seat, host: false, request.CompanyId, request.HeroIds) is { } why) return CoopAnswer<CoopRoomDto>.No(why);
            room.State = CoopRoomState.Gathering;
            return await ChangedAsync(room);
        });

    /// <summary>
    /// New terms: the depth and empowerment (the host's to choose; the kind and target stay the room's) and the caller's own heroes.
    /// Both READYs fall.
    /// </summary>
    public Task<CoopAnswer<CoopRoomDto>> TermsAsync(Guid realm, Guid roomId, string userId, CoopTermsRequest request) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (room.State != CoopRoomState.Gathering) return CoopAnswer<CoopRoomDto>.No("The group is not getting ready now.");
            bool host = seat == room.Host;
            var (kind, terms, badTerms) = host
                ? TermsOf(room.Kind, room.Kind == CoopRules.Kinds.Delve ? null : room.Target, request.Depth, request.Empower)
                : (CoopKinds.Find(room.Kind), room.Terms, null);
            if (kind == null) return CoopAnswer<CoopRoomDto>.No(badTerms ?? NotShared);
            // Asked again: a leg won together moved it since.
            var other = room.Other(seat);
            if (room.Kind == CoopRules.Kinds.Delve) other.Deepest = await DelveService.DeepestOfAsync(_context, realm, other.UserId);
            if (await kind.WhyNotFriendAsync(Ctx(realm), terms!, other.UserId, other.Name) is { } cannot) return CoopAnswer<CoopRoomDto>.No(cannot);
            if (await FillAsync(realm, kind, terms!, seat, host, request.CompanyId, request.HeroIds) is { } why) return CoopAnswer<CoopRoomDto>.No(why);
            await SetTermsAsync(room, kind, terms!);
            return await ChangedAsync(room);
        });

    /// <summary>READY for exactly the terms the caller sees. It can spend what they hold, so a mismatch is refused, never guessed at.</summary>
    public Task<CoopAnswer<CoopRoomDto>> ReadyAsync(Guid realm, Guid roomId, string userId, CoopReadyRequest request) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (!_settings.Enabled) return CoopAnswer<CoopRoomDto>.No(ClosedNow);
            if (room.State != CoopRoomState.Gathering) return CoopAnswer<CoopRoomDto>.No("The group is not getting ready now.");
            if (request.SharedContractVersion != SharedContract.Version || request.Protocol != CoopRules.Protocol
                || request.ContentVersion != _content.Version)
                return CoopAnswer<CoopRoomDto>.No("Your game is not the same version as the realm's. Restart it from the launcher.");
            if (CoopKinds.Find(room.Kind) is not { } kind) return CoopAnswer<CoopRoomDto>.No(NotShared);
            // No kind or target is the delve's way of asking, as before kinds: its depth says which leg.
            bool sameFight = (request.Kind ?? CoopRules.Kinds.Delve) == room.Kind
                             && (request.Target == null ? room.Kind == CoopRules.Kinds.Delve : request.Target == room.Target);
            if (!sameFight || request.Revision != room.Revision || request.Depth != room.Depth || request.Glimmer != room.Glimmer
                || request.Empower != room.Empower || request.Crystals != room.Crystals
                || request.CompanyId != seat.CompanyId || request.HeroIds == null
                || !request.HeroIds.SequenceEqual(seat.Heroes.Select(h => h.Id)))
                return CoopAnswer<CoopRoomDto>.No(PlanChanged);

            try { await CheckAsync(room, kind, seat); }
            catch (CoopRefused refused) { return CoopAnswer<CoopRoomDto>.No(refused.Message); }
            // The same two, as the save they just sent has them: a fight won together has raised their levels.
            if (await FillAsync(realm, kind, room.Terms, seat, seat == room.Host, request.CompanyId, request.HeroIds) is { } why)
                return CoopAnswer<CoopRoomDto>.No(why);

            seat.ReadyAt = Now;
            room.ExpiresAt = Now + GatheringIdle;
            await PushRoomAsync(room);
            return new(ToDto(room));
        });

    private const string PlanChanged = "The plan has changed. Look again, then press READY.";

    // -----------------------------------------------------------------
    // Begin: both or neither
    // -----------------------------------------------------------------

    public Task<CoopAnswer<CoopRoomDto>> BeginAsync(Guid realm, Guid roomId, string userId, CoopBeginRequest request) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (seat != room.Host) return CoopAnswer<CoopRoomDto>.No("The host begins the fight.");
            // Asked again for the same terms (its answer was lost): the fight that is already on.
            if (room.State == CoopRoomState.Fighting && room.BegunRevision == request.Revision) return new(ToDto(room));
            if (!_settings.Enabled) return CoopAnswer<CoopRoomDto>.No(ClosedNow);
            if (room.State != CoopRoomState.Gathering || request.Revision != room.Revision) return CoopAnswer<CoopRoomDto>.No(PlanChanged);
            if (!room.Seats.All(s => CoopRoom.IsReady(s, Now))) return CoopAnswer<CoopRoomDto>.No("Both players must be ready.");
            if (CoopKinds.Find(room.Kind) is not { } kind) return CoopAnswer<CoopRoomDto>.No(NotShared);

            // As for a fight begun alone: a run opened after the bell would be claimed into a season that no longer exists.
            // Closing it closes the realm's rooms, this one too.
            // Or someone else's request closed it while this one waited, so the room is looked at again.
            if (await _seasons.EnsureSeasonCurrentAsync(realm) || room.State == CoopRoomState.Closed)
                return CoopAnswer<CoopRoomDto>.No(SeasonBellFilter.Message);

            // Both players' land brought up to date, as before a fight alone (PveController.Begin): a hunt or trouble read below is today's.
            foreach (var s in room.Seats) await _pve.SettleLandAsync(realm, s.UserId);

            var fight = Guid.NewGuid();
            (Dictionary<CoopSeat, Guid> Runs, CoopEncounter Encounter) opened;
            try
            {
                // The realm's lock where the kind's solo begin takes one, outside both players' own (PveController.Begin).
                opened = kind.RealmLock switch
                {
                    CoopRealmLock.Run => await RealmLock.RunAsync(_context, realm, _ => OpenBothAsync(room, kind, fight)),
                    CoopRealmLock.Queue => await RealmLock.QueueAsync(_context, realm, () => OpenBothAsync(room, kind, fight), ofThisSeason: true),
                    _ => await OpenBothAsync(room, kind, fight),
                };
            }
            catch (CoopRefused refused)
            {
                _context.ChangeTracker.Clear();
                room.ClearReady();
                await PushRoomAsync(room);
                return CoopAnswer<CoopRoomDto>.No(refused.Message);
            }

            foreach (var s in room.Seats)
                lock (s)
                {
                    s.RunId = opened.Runs.TryGetValue(s, out var run) ? run : null;
                    s.Line?.Finish();   // the last fight's, if the client never closed it
                    s.Line = null;
                    s.Ticket = null;
                    s.Out = s.EverConnected = false;
                }
            room.FightId = fight;
            room.Encounter = opened.Encounter;
            room.BegunRevision = room.Revision;
            room.BegunAt = Now;
            room.State = CoopRoomState.Fighting;
            room.ClearReady();
            Log("COOP-BEGIN", room, $"fight={fight} hostRun={room.Host.RunId} guestRun={room.Guest.RunId} pays={_settings.Pays}");
            foreach (var s in room.Seats) await PushAsync(s.UserId, "CoopBegun", new CoopBegunNotification(room.Id, fight));
            return new(ToDto(room));
        });

    /// <summary>
    /// Opens both runs in one transaction, under both players' begin locks (taken in user-id order, so two pairs never wait on
    /// each other). Both players are checked whole, what they pay too, before either is charged; whatever refuses after that throws,
    /// which undoes it all: a plain return would commit (<see cref="Concurrency.TransactionAsync{T}"/>). The encounter is the host's,
    /// read once, so both runs are priced from the same fight. No runs while co-op pays nothing.
    /// </summary>
    private Task<(Dictionary<CoopSeat, Guid> Runs, CoopEncounter Encounter)> OpenBothAsync(CoopRoom room, ICoopKind kind, Guid fight)
    {
        var order = room.Seats.OrderBy(s => s.UserId, StringComparer.Ordinal).ToArray();
        return _pve.OneBeginAtATimeAsync(room.Realm, order[0].UserId, () =>
            _pve.OneBeginAtATimeAsync(room.Realm, order[1].UserId, async () =>
            {
                if (!await FriendsOf(room.Host.UserId).ContainsAsync(room.Guest.UserId)) throw new CoopRefused("Only friends can fight together.");
                var checks = new Dictionary<CoopSeat, CoopSeatCheck>();
                foreach (var seat in order) checks[seat] = await CheckAsync(room, kind, seat, named: true);

                var c = Ctx(room.Realm);
                var encounter = await kind.EncounterAsync(c, room.Terms, room.Host.UserId);
                var runs = new Dictionary<CoopSeat, Guid>();
                if (!_settings.Pays) return (runs, encounter);
                foreach (var seat in order)
                {
                    try { runs[seat] = await kind.OpenAsync(c, room.Terms, seat.UserId, seat == room.Host, checks[seat], encounter, fight); }
                    catch (CoopRefused refused) { throw new CoopRefused($"{seat.Name}: {refused.Message}"); }
                }
                return (runs, encounter);
            }));
    }

    /// <summary>Everything one player must still meet for the room's terms, as the solo fight asks it, what they pay last. Throws why not.</summary>
    private async Task<CoopSeatCheck> CheckAsync(CoopRoom room, ICoopKind kind, CoopSeat seat, bool named = false)
    {
        string who = named ? $"{seat.Name}: " : "";
        if (!IsOnline(room.Realm, seat.UserId)) throw new CoopRefused($"{seat.Name} is not in the realm right now.");
        bool host = seat == room.Host;
        var c = Ctx(room.Realm);
        var check = await kind.CheckSeatAsync(c, room.Terms, seat.UserId, host, seat.CompanyId ?? Guid.Empty, seat.Heroes.Select(h => h.Id).ToList());
        if (check.Why != null) throw new CoopRefused(who + check.Why);
        if (!host && await kind.WhyNotFriendAsync(c, room.Terms, seat.UserId, seat.Name) is { } cannot) throw new CoopRefused(cannot);   // it names them already
        if (_settings.Pays && await kind.WhyShortAsync(c, room.Terms, seat.UserId, host) is { } tooLittle) throw new CoopRefused(who + tooLittle);
        // A win here waiting for its claim is claimed first (Gate B, coop-fights #8): wins piled up unclaimed would each pay, and
        // a host who never claims would keep a cache unopened for their helper to be paid again and again. Not the delve, whose
        // every leg is paid for in Glimmer, and which may be won twice before a claim (as before kinds).
        // For the horde, a win anywhere (Gate B, #5): its site is freed only by the host's claim, so a host who never claims could take
        // helpers from held site to held site, each paid, the land never changing. Alone a held site pays once. The road's the same
        // (#6): a place is freed only by the host's claim, and its region has several.
        var since = Now - WorldPveService.RunExpiry;
        string? anyOf = kind.Kind == CoopRules.Kinds.Horde ? HordeRules.SitePrefix
            : kind.Kind == CoopRules.Kinds.Road ? WorldPveService.RoadPlacePrefix : null;
        if (!kind.GuestClaimsAsAlone && await _context.PveRuns.AnyAsync(r => r.GameInstanceId == room.Realm && r.UserId == seat.UserId
                && (r.LocationId == room.Target || (anyOf != null && r.LocationId.StartsWith(anyOf)))
                && r.CoopOutcome == CoopOutcome.Won && r.ClaimedAt == null && r.StartedAt >= since))
            throw new CoopRefused($"{seat.Name} has a won fight to claim first.");
        return check;
    }

    /// <summary>The caller's own side of the fight. Asking again is safe, and gives a new ticket for the old one.</summary>
    public Task<CoopAnswer<CoopRunDto>> RunAsync(Guid realm, Guid roomId, string userId) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (room.State != CoopRoomState.Fighting || room.FightId is not { } fight) return CoopAnswer<CoopRunDto>.No("That fight is over.");
            if (CoopKinds.Find(room.Kind) is not { } kind) return CoopAnswer<CoopRunDto>.No(NotShared);
            var c = Ctx(realm);
            var encounter = room.Encounter as CoopEncounter ?? await kind.EncounterAsync(c, room.Terms, room.Host.UserId);
            PvePayDto? pay = null;
            // The player's share: two earn what one run would (CoopRules.Share).
            if (seat.RunId != null && await kind.PayAsync(c, room.Terms, encounter, seat.UserId) is { } whole)
                pay = whole with { Experience = CoopRules.ExperienceFor(whole.Experience), Gold = CoopRules.GoldFor(whole.Gold) };
            var other = room.Other(seat);
            return new CoopAnswer<CoopRunDto>(new CoopRunDto(fight, seat == room.Host ? "host" : "guest", seat.RunId, encounter.Delve,
                seat.RunId is { } run ? await _pve.DropsOfAsync(run) : null, pay,
                await FightersAsync(realm, other), other.Name, CoopRelay.Path, CoopRooms.IssueTicket(seat, Now),
                room.Kind, room.Target, encounter.Rift, encounter.Bounty, encounter.Cache, encounter.Horde, encounter.Marches,
                encounter.SiteLevel));
        });

    /// <summary>A player's two heroes from their save: what the fight needs of them, and nothing else that player has.</summary>
    private async Task<List<CoopFighterDto>> FightersAsync(Guid realm, CoopSeat seat)
    {
        var save = await MarchingArmy.LoadPlayerSaveAsync(_context, _logger, realm, seat.UserId);
        var bloodied = await AutoFightService.BloodiedAsync(_context, realm, seat.UserId, Now);
        return FighterCards.Of(save, seat.Heroes.Select(h => h.Id), bloodied.Keys, _content.HeroTemplates);
    }

    // -----------------------------------------------------------------
    // The end
    // -----------------------------------------------------------------

    /// <summary>The host says how it ended. Stored on both runs first; then the guest hears it and may claim.</summary>
    public Task<CoopAnswer<CoopRoomDto>> ResultAsync(Guid realm, Guid roomId, string userId, CoopResultRequest request) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (seat != room.Host) return CoopAnswer<CoopRoomDto>.No("The host says how the fight ended.");
            if (room.LastFightId == request.FightId) return new(ToDto(room));   // the first answer stands
            if (room.State != CoopRoomState.Fighting || room.FightId != request.FightId) return CoopAnswer<CoopRoomDto>.No("That fight is over.");
            if (request.Won && Now - room.BegunAt < WorldPveService.MinimumRunDuration)
                return CoopAnswer<CoopRoomDto>.No("That fight was won implausibly fast.");

            var outcome = request.Won ? CoopOutcome.Won : CoopOutcome.Lost;
            var (_, settled) = await SettleAsync(request.FightId, _ => new Ending(outcome));
            Log("COOP-END", room, $"fight={request.FightId} outcome={outcome} kills={request.KillCount} " +
                                  $"seconds={(Now - room.BegunAt).TotalSeconds:F0} guestOut={room.Guest.Out}");
            foreach (var s in room.Seats.Where(s => !s.Out))
            {
                // A run can be gone: the season closed under the fight, or they left the realm. That is no win to claim.
                bool gone = _settings.Pays && !settled.Contains(s.UserId);
                s.Line?.Send(new[] { request.Won && !gone ? CoopRelay.Won : CoopRelay.Lost });
                await EndedAsync(room, s, gone ? "gone" : request.Won ? "won" : "lost", 0);
            }

            room.LastFightId = room.FightId;
            room.FightId = null;
            if (room.Guest.Out)
            {
                _rooms.Close(room);
                return new(ToDto(room));
            }
            // Back to getting ready for the next fight. How far each has reached moves with their claim, so READY asks again.
            room.State = CoopRoomState.Gathering;
            return await ChangedAsync(room);
        });

    public Task<CoopAnswer<CoopRoomDto>> LeaveAsync(Guid realm, Guid roomId, string userId) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (room.State == CoopRoomState.Fighting) await OutAsync(room, seat, quit: true);
            else
            {
                _rooms.Close(room);
                Log("COOP-LEAVE", room, $"by={seat.UserId}");
                await PushAsync(room.Other(seat).UserId, "CoopRoomChanged", ToDto(room));
            }
            return new CoopAnswer<CoopRoomDto>(ToDto(room));
        });

    /// <summary>A player's connection went in this fight, or never came. It ends co-op for them at once.</summary>
    public async Task DroppedAsync(CoopRoom room, CoopSeat seat, Guid fight)
    {
        await room.Gate.WaitAsync();
        try
        {
            if (room.State == CoopRoomState.Fighting && room.FightId == fight && !seat.Out) await OutAsync(room, seat, quit: false);
        }
        finally { room.Gate.Release(); }
    }

    /// <summary>
    /// One player is out of a fight that is on (the table in design co-op §4). The fight runs on the host's PC: without the host
    /// it is over; without the guest the host fights on. Nobody is Bloodied for it (Mike, 2026-12-21). Called holding the room.
    /// </summary>
    private async Task OutAsync(CoopRoom room, CoopSeat seat, bool quit)
    {
        var fight = room.FightId!.Value;
        bool host = seat == room.Host;
        var other = room.Other(seat);
        // No refund for whoever's own connection went, or pulling the plug would be the free way out of a losing fight (Mike,
        // 2026-12-14). One who never reached the fight has seen none of it, and gets theirs back.
        var (returned, _) = await SettleAsync(fight, run =>
            run.UserId == seat.UserId ? (quit ? new Ending(CoopOutcome.YouLeft) : new Ending(CoopOutcome.YouDropped, Refund: !seat.EverConnected))
            : host ? new Ending(CoopOutcome.HostGone, Refund: true)
            : null);
        seat.Out = true;
        Log("COOP-OUT", room, $"fight={fight} by={seat.UserId} host={host} quit={quit} returned={Describe(returned)}");

        await EndedAsync(room, seat, quit ? "youLeft" : "dropped", returned.GetValueOrDefault(seat.UserId));
        if (!other.Out)
        {
            other.Line?.Send(new[] { CoopRelay.PartnerGone });
            await EndedAsync(room, other, host ? "hostGone" : "partnerLeft", returned.GetValueOrDefault(other.UserId));
        }
        seat.Line?.Finish();
        if (host) _rooms.Close(room);
    }

    /// <summary>The player is in a fight with a friend now, in any realm: no run opens under it.</summary>
    public bool IsFighting(string userId) => _rooms.Of(userId) is { State: CoopRoomState.Fighting };

    /// <summary>Fights that were on when the server stopped: nobody can say how they ended, so everyone gets back what they paid.</summary>
    /// <param name="before">When this server started: a fight begun since is its own, however late this runs.</param>
    public async Task<int> SettleAfterRestartAsync(DateTime before)
    {
        var fights = await _context.PveRuns.AsNoTracking()
            .Where(r => r.CoopFightId != null && r.CoopOutcome == null && r.ClaimedAt == null && r.StartedAt < before)
            .Select(r => r.CoopFightId!.Value).Distinct().ToListAsync();
        foreach (var fight in fights)
        {
            var (returned, _) = await SettleAsync(fight, _ => new Ending(CoopOutcome.ServerRestart, Refund: true));
            _sessionLog.Log("COOP-RESTART", $"fight={fight} returned={Describe(returned)}");
        }
        return fights.Count;
    }

    private sealed record Ending(CoopOutcome Outcome, bool Refund = false);

    /// <summary>The host's own losses: what a fight lost alone costs (a road's step). Not a restart, nor the guest's going.</summary>
    private static readonly CoopOutcome[] HostLosses = { CoopOutcome.Lost, CoopOutcome.YouLeft, CoopOutcome.YouDropped };

    /// <summary>
    /// Ends the undecided runs of a fight, each as <paramref name="ending"/> says (null leaves it on). Returns the Glimmer handed
    /// back by player, and whose runs it ended. In one transaction under the fight's own lock, so a result and a dropped line arriving together
    /// are taken one after the other and the second finds nothing undecided. Each run is taken in a save of its own before its
    /// refund: the grant's save retries when it loses a race, and would otherwise pay on top of a claim. What a won run or the host's
    /// lost one means beyond the room (a rift's lockout, a road's step) is its kind's.
    /// </summary>
    private Task<(Dictionary<string, int> Returned, HashSet<string> Settled)> SettleAsync(Guid fight, Func<PveRun, Ending?> ending) =>
        Concurrency.TransactionAsync(_context, async () =>
        {
            if (_context.Database.IsRelational())
            {
                long key = unchecked((long)Naming.Hash($"coop-fight:{fight}"));
                await _context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})");
            }
            _context.ChangeTracker.Clear();   // read as it stands now, under the lock
            var returned = new Dictionary<string, int>();
            var settled = new HashSet<string>();
            var runs = await _context.PveRuns
                .Where(r => r.CoopFightId == fight && r.CoopOutcome == null && r.ClaimedAt == null).OrderBy(r => r.UserId).ToListAsync();
            foreach (var run in runs)
            {
                if (ending(run) is not { } end) continue;
                run.CoopOutcome = end.Outcome;
                run.CoopEndedAt = Now;
                if (end.Outcome != CoopOutcome.Won) run.ClaimedAt = Now;   // closed for good; a won one waits for its player's claim
                await _context.SaveChangesAsync();
                settled.Add(run.UserId);

                if (CoopKinds.ForSite(run.LocationId) is not { } kind) continue;
                var c = Ctx(run.GameInstanceId);
                if (end.Outcome == CoopOutcome.Won) await kind.OnWonAsync(c, run);
                // Not a host who never reached the fight (a drop refunded): they have seen none of it (Gate B, #6).
                else if (run.CoopGuest == false && HostLosses.Contains(end.Outcome) && !end.Refund) await kind.OnLostAsync(c, run, end.Outcome);
                if (end.Refund && await kind.RefundAsync(c, run) is > 0 and int paid) returned[run.UserId] = paid;
            }
            return (returned, settled);
        });

    /// <summary>Rooms past their time: an unanswered invite, a group gone quiet, a fight a player never reached or has gone from.</summary>
    public async Task SweepAsync()
    {
        foreach (var room in _rooms.All.ToList())
        {
            // One room that cannot be settled must not keep the others waiting.
            try { await SweepAsync(room); }
            catch (Exception e) { _logger.LogError(e, "Co-op room {Room} could not be swept.", room.Id); }
        }
    }

    private async Task SweepAsync(CoopRoom room)
    {
        if (room.State is CoopRoomState.Invited or CoopRoomState.Gathering)
        {
            await room.Gate.WaitAsync();
            try
            {
                if (room.State is not (CoopRoomState.Invited or CoopRoomState.Gathering) || Now <= room.ExpiresAt) return;
                _rooms.Close(room);
                Log("COOP-EXPIRED", room, "");
                await PushRoomAsync(room);
            }
            finally { room.Gate.Release(); }
        }
        else if (room.State == CoopRoomState.Fighting && room.FightId is { } fight)
        {
            var on = Now - room.BegunAt;
            foreach (var seat in room.Seats)
            {
                // A line that went and was not settled then (the database was away): again now.
                bool gone = seat.EverConnected && seat.Line == null;
                bool neverCame = !seat.EverConnected && on > ArriveWithin;
                if (!seat.Out && (gone || neverCame || on > LongestFight)) await DroppedAsync(room, seat, fight);
            }
        }
    }

    // -----------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------

    private async Task<CoopAnswer<T>> InRoomAsync<T>(Guid realm, Guid roomId, string userId, Func<CoopRoom, CoopSeat, Task<CoopAnswer<T>>> act)
        where T : class
    {
        var room = _rooms.Find(realm, roomId, userId);
        if (room == null) return CoopAnswer<T>.NotFound;
        await room.Gate.WaitAsync();
        try
        {
            // Both may have changed while waiting for the room.
            var seat = room.SeatOf(userId)!;
            return room.State == CoopRoomState.Closed || seat.Out ? CoopAnswer<T>.NotFound : await act(room, seat);
        }
        finally { room.Gate.Release(); }
    }

    /// <summary>Sits a player down with this company and these two heroes, checked as the kind checks them alone; why not, or null.</summary>
    private async Task<string?> FillAsync(Guid realm, ICoopKind kind, CoopTerms terms, CoopSeat seat, bool host, Guid companyId, List<string>? heroIds)
    {
        var check = await kind.CheckSeatAsync(Ctx(realm), terms, seat.UserId, host, companyId, heroIds ?? new List<string>());
        if (check.Why != null) return check.Why;
        var save = await MarchingArmy.LoadPlayerSaveAsync(_context, _logger, realm, seat.UserId);
        var heroes = (check.Fighters ?? new List<string>()).Select(id => save?.Characters?.FirstOrDefault(c => c?.Id == id)).ToList();
        if (heroes.Count == 0 || heroes.Any(h => h == null)) return "Those heroes are not in your hall.";
        seat.Heroes = heroes.Select(c => new CoopHeroDto(c!.Id, FighterCards.Short(c.CharacterName), FighterCards.Short(c.LinkName), c.Level)).ToList();
        seat.CompanyId = companyId;
        seat.CompanyName = check.CompanyName;
        seat.Deepest = check.Deepest;
        return null;
    }

    /// <summary>The room's fight and what it costs: each player's Glimmer, the host's crystals.</summary>
    private async Task SetTermsAsync(CoopRoom room, ICoopKind kind, CoopTerms terms)
    {
        var c = Ctx(room.Realm);
        room.Kind = terms.Kind;
        room.Target = terms.Target;
        room.Depth = terms.Depth;
        room.Empower = terms.Empower;
        room.TargetName = await kind.TargetNameAsync(c, terms);
        (room.Glimmer, room.Crystals) = kind.CostOf(c, terms, host: true);
    }

    /// <summary>Accepted friends, less anyone either of the two has blocked.</summary>
    private IQueryable<string> FriendsOf(string userId) =>
        _context.Friendships.AsNoTracking()
            .Where(f => f.Status == FriendshipStatus.Accepted && (f.RequesterId == userId || f.AddresseeId == userId))
            .Select(f => f.RequesterId == userId ? f.AddresseeId : f.RequesterId)
            .Where(id => !_context.UserBlocks.Any(b =>
                (b.BlockerId == userId && b.BlockedUserId == id) || (b.BlockerId == id && b.BlockedUserId == userId)));

    private bool IsOnline(Guid realm, string userId) => _presence.ConnectionsOf(realm, userId) > 0;

    private async Task<string> NameOfAsync(string userId) =>
        await _context.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.DisplayName ?? u.UserName).FirstOrDefaultAsync() ?? "A friend";

    /// <summary>The terms moved: a new revision, no READY stands, and both players see it.</summary>
    private async Task<CoopAnswer<CoopRoomDto>> ChangedAsync(CoopRoom room)
    {
        room.Revision++;
        room.ClearReady();
        room.ExpiresAt = Now + GatheringIdle;
        await PushRoomAsync(room);
        return new(ToDto(room));
    }

    private async Task PushRoomAsync(CoopRoom room)
    {
        foreach (var seat in room.Seats) await PushAsync(seat.UserId, "CoopRoomChanged", ToDto(room));
    }

    private Task EndedAsync(CoopRoom room, CoopSeat seat, string outcome, int returned) =>
        PushAsync(seat.UserId, "CoopEnded", new CoopEndedNotification(room.Id, room.FightId!.Value, outcome, returned));

    private async Task PushAsync(string userId, string method, object payload)
    {
        // What it tells is already settled, and the client can ask (rooms/mine): a failed push must not fail that.
        try { await _hub.Clients.User(userId).SendAsync(method, payload); }
        catch (Exception e) { _logger.LogWarning(e, "Co-op push {Method} failed.", method); }
    }

    private static string Describe(Dictionary<string, int> returned) => string.Join(",", returned.Select(r => $"{r.Key}:{r.Value}"));

    private void Log(string what, CoopRoom room, string more) =>
        _sessionLog.Log(what, $"room={room.Id} realm={room.Realm} host={room.Host.UserId} guest={room.Guest.UserId} " +
                              $"kind={room.Kind} target={room.Target} depth={room.Depth} {more}");

    private CoopRoomDto ToDto(CoopRoom room)
    {
        CoopPlayerDto Player(CoopSeat s) => new(s.UserId, s.Name, s.CompanyId, s.CompanyName, s.Heroes, CoopRoom.IsReady(s, Now), s.Deepest);
        return new CoopRoomDto(room.Id, room.Revision, room.Depth, room.Glimmer, room.State.ToString().ToLowerInvariant(), room.ExpiresAt,
            Player(room.Host), Player(room.Guest), room.Kind, room.Target, room.TargetName, room.Empower, room.Crystals);
    }
}

/// <summary>Settles the fights a stopped server left, then every few seconds closes the rooms past their time.</summary>
public sealed class CoopSweeper(IServiceScopeFactory scopes, CoopRooms rooms, CoopSettings settings, ILogger<CoopSweeper> logger) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        var started = DateTime.UtcNow;
        bool settled = !settings.SettleOnStart;
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                if (!settled || rooms.All.Count > 0)
                {
                    using var scope = scopes.CreateScope();
                    var coop = scope.ServiceProvider.GetRequiredService<CoopService>();
                    if (!settled)
                    {
                        int fights = await coop.SettleAfterRestartAsync(started);
                        settled = true;
                        if (fights > 0) logger.LogInformation("Co-op: settled {Fights} fight(s) the last server left.", fights);
                    }
                    await coop.SweepAsync();
                }
            }
            catch (Exception e) { logger.LogError(e, "The co-op sweep failed; it runs again shortly."); }

            try { await Task.Delay(Every, stopping); }
            catch (OperationCanceledException) { return; }
        }
    }
}
