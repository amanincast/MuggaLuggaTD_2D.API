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
    public static CoopAnswer<T> NotFound => new(null, 404, "That lobby is gone.");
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
/// A party in one fight (design co-op §4, coop-fights §3 for fights beyond the delve, party §5 for the lobby; Unity repo). Each has an ordinary run of
/// their own: opened together, all or none, and claimed apart. The host's PC runs the fight and says how it ended; that is stored
/// on every run before the guests hear it, and only a run stored as won is ever paid. A run whose player did not end the fight gets
/// back what it was charged. What a fight asks, charges, opens and pays is its kind's (<see cref="ICoopKind"/>); the room is here.
/// </summary>
public class CoopService
{
    public const string ClosedNow = "Playing together is closed for now.";
    public const string InAFight = "You are in a fight with your party.";
    public const string NotShared = "That fight can't be shared yet.";

    /// <summary>How long the players have to reach the relay once a fight begins, and the longest a fight can be.</summary>
    public static readonly TimeSpan ArriveWithin = TimeSpan.FromSeconds(90), LongestFight = TimeSpan.FromHours(2);

    /// <summary>How long a lobby stands after its leader last looked at it (their game asks every few seconds), and the least time between two calls.</summary>
    public static readonly TimeSpan LobbyQuiet = TimeSpan.FromMinutes(2), CallAgainAfter = TimeSpan.FromSeconds(10);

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

    /// <summary>The longest target any kind names (a site id); anything longer is no fight.</summary>
    private const int MaxTarget = 128;

    /// <summary>
    /// The caller's room, or the lobby that calls them now. A leader's read keeps their lobby alive and its calls in step with the party:
    /// whoever joined it since is called, whoever left it is called no more.
    /// </summary>
    public async Task<CoopRoomDto?> MineAsync(Guid realm, string userId)
    {
        if (_rooms.Of(userId) is { } mine)
        {
            if (mine.Realm != realm) return null;
            if (mine.State == CoopRoomState.Gathering && mine.Host.UserId == userId)
            {
                await mine.Gate.WaitAsync();
                try { if (mine.State == CoopRoomState.Gathering) await KeepUpAsync(mine); }
                finally { mine.Gate.Release(); }
            }
            return mine.State == CoopRoomState.Closed ? null : ToDto(mine);
        }
        return _rooms.Calling(realm, userId) is { } calling ? ToDto(calling) : null;
    }

    /// <summary>
    /// A party leader's GO IN: the lobby opens with their seat taken, and the party's others are called (design party §5). Everything the
    /// leader must meet is asked first, what they pay too, so nobody is called to a fight that could not begin.
    /// </summary>
    public async Task<CoopAnswer<CoopRoomDto>> OpenAsync(Guid realm, string userId, CoopOpenRequest request)
    {
        if (!_settings.Enabled) return CoopAnswer<CoopRoomDto>.No(ClosedNow);
        if (WhyOldGame(request.Game) is { } old) return CoopAnswer<CoopRoomDto>.No(old);
        var (kind, terms, badTerms) = TermsOf(request.Kind, request.Target, request.Depth, request.Empower);
        if (kind == null) return CoopAnswer<CoopRoomDto>.No(badTerms!);
        var party = await SocialPartyService.PartyOfAsync(_context, realm, userId);
        if (party == null) return CoopAnswer<CoopRoomDto>.No("You are in no party.");
        if (_rooms.FightLeaderOf(party) != userId) return CoopAnswer<CoopRoomDto>.No("Only the party's leader calls it to a fight.");

        var room = new CoopRoom(realm, new CoopSeat(userId, await NameOfAsync(userId)) { Ready = true })
        {
            ExpiresAt = Now + LobbyQuiet, LentBy = party.LeaderId == userId ? null : party.LeaderId,
        };
        if (await FillAsync(realm, kind, terms!, room.Host, host: true, request.CompanyId, request.HeroIds) is { } why) return CoopAnswer<CoopRoomDto>.No(why);
        await SetTermsAsync(room, kind, terms!);
        try
        {
            await CheckAsync(room, kind, room.Host);
            room.Level = (await kind.EncounterAsync(Ctx(realm), terms!, userId)).Level;
        }
        catch (CoopRefused refused) { return CoopAnswer<CoopRoomDto>.No(refused.Message); }
        room.Deed = await kind.DeedAsync(Ctx(realm), terms!);
        room.HostWorth = await PartyRoad.WorthAsync(_context, realm, terms!, room.Deed, userId, leads: true);

        // Whoever opens one leaves the room they were in, unless it is fighting. Not before the new one can be made.
        if (_rooms.Full) return CoopAnswer<CoopRoomDto>.No(Busy);
        if (await LeaveOtherAsync(userId) is { } fighting) return CoopAnswer<CoopRoomDto>.No(fighting);
        await room.Gate.WaitAsync();
        try
        {
            if (!_rooms.TryAdd(room)) return CoopAnswer<CoopRoomDto>.No(Busy);
            Log("COOP-LOBBY", room, "");
            await KeepUpAsync(room);
            return new(ToDto(room));
        }
        finally { room.Gate.Release(); }
    }

    /// <summary>
    /// Brings a lobby's calls in step with its leader's party. A leader who leads no more has none to call, and it closes; one whose party ended
    /// keeps it, to start alone. Called holding the room.
    /// </summary>
    private async Task KeepUpAsync(CoopRoom room)
    {
        room.ExpiresAt = Now + LobbyQuiet;
        var party = await SocialPartyService.PartyOfAsync(_context, room.Realm, room.Host.UserId);
        if (party != null && _rooms.FightLeaderOf(party) != room.Host.UserId)
        {
            await CloseAsync(room, CoopRoomEnd.CalledOff);
            return;
        }
        var others = party?.Members.Select(m => m.UserId).Where(id => id != room.Host.UserId).ToList() ?? new List<string>();
        var gone = room.Calls.Where(c => !others.Contains(c.UserId)).ToList();
        var come = others.Where(id => room.CallOf(id) == null).ToList();
        if (gone.Count == 0 && come.Count == 0) return;

        foreach (var call in gone)
            if (room.SeatOf(call.UserId) is { } seat) _rooms.Stand(room, seat);
        var called = new List<CoopCall>();
        foreach (var id in come) called.Add(await CallAsync(room, id));
        room.Calls = room.Calls.Except(gone).Concat(called).ToArray();
        room.Revision++;
        foreach (var call in gone) await PushAsync(call.UserId, "CoopRoomChanged", ToDto(room, CoopRoomEnd.Left));
        await PushRoomAsync(room);
        foreach (var call in called.Where(c => c.WhyNot == null)) await PushAsync(call.UserId, "CoopCalled", ToDto(room));
    }

    /// <summary>A call to one member as things stand now, or why they can't come to this fight.</summary>
    private async Task<CoopCall> CallAsync(CoopRoom room, string userId)
    {
        string name = await NameOfAsync(userId);
        var cannot = await CoopKinds.Find(room.Kind)!.WhyNotFriendAsync(Ctx(room.Realm), room.Terms, userId, name);
        return new CoopCall(userId, name, Now, WhyNot: cannot,
            Worth: cannot != null ? null : await PartyRoad.WorthAsync(_context, room.Realm, room.Terms, room.Deed, userId, leads: false));
    }

    /// <summary>CALL AGAIN: everyone without a seat, whoever said no too. Pressed over and over, it calls once in a while.</summary>
    public Task<CoopAnswer<CoopRoomDto>> AgainAsync(Guid realm, Guid roomId, string userId) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (seat != room.Host) return CoopAnswer<CoopRoomDto>.No("The leader calls the party.");
            if (room.State != CoopRoomState.Gathering) return CoopAnswer<CoopRoomDto>.No(TooLate);
            await KeepUpAsync(room);
            if (room.State != CoopRoomState.Gathering) return CoopAnswer<CoopRoomDto>.NotFound;
            var again = room.Calls.Where(c => room.SeatOf(c.UserId) == null && Now - c.CalledAt >= CallAgainAfter).ToList();
            if (again.Count == 0) return new(ToDto(room));
            var fresh = new Dictionary<string, CoopCall>();
            foreach (var call in again) fresh[call.UserId] = await CallAsync(room, call.UserId);
            room.Calls = room.Calls.Select(c => fresh.GetValueOrDefault(c.UserId) ?? c).ToArray();
            var answer = await ChangedAsync(room);
            foreach (var call in fresh.Values.Where(c => c.WhyNot == null)) await PushAsync(call.UserId, "CoopCalled", ToDto(room));
            return answer;
        });

    /// <summary>JOIN THE FIGHT: a seat in the lobby that calls the caller. Their heroes are picked there.</summary>
    public async Task<CoopAnswer<CoopRoomDto>> JoinAsync(Guid realm, Guid roomId, string userId, CoopGame game)
    {
        if (!_settings.Enabled) return CoopAnswer<CoopRoomDto>.No(ClosedNow);
        if (WhyOldGame(game) is { } old) return CoopAnswer<CoopRoomDto>.No(old);
        if (_rooms.FindCalled(realm, roomId, userId) == null) return CoopAnswer<CoopRoomDto>.NotFound;
        // Before this room is held: holding two could wait on someone going the other way.
        if (_rooms.Of(userId)?.Id != roomId && await LeaveOtherAsync(userId) is { } fighting) return CoopAnswer<CoopRoomDto>.No(fighting);
        return await InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (seat != null) return new(ToDto(room));   // asked twice
            if (room.State != CoopRoomState.Gathering) return CoopAnswer<CoopRoomDto>.No(TooLate);
            if (await WhyNotTogetherAsync(realm, room.Host.UserId, userId) is { } apart) return CoopAnswer<CoopRoomDto>.No(apart);
            string name = room.CallOf(userId)!.Name;
            if (await CoopKinds.Find(room.Kind)!.WhyNotFriendAsync(Ctx(realm), room.Terms, userId, name) is { } cannot) return CoopAnswer<CoopRoomDto>.No(cannot.Why);
            if (!_rooms.TrySit(room, new CoopSeat(userId, name))) return CoopAnswer<CoopRoomDto>.No("Every seat is taken.");
            // Called while they could not come, nobody had worked it out.
            var worth = room.CallOf(userId)!.Worth ?? await PartyRoad.WorthAsync(_context, realm, room.Terms, room.Deed, userId, leads: false);
            room.Calls = room.Calls.Select(c => c.UserId == userId ? c with { Declined = false, WhyNot = null, Worth = worth } : c).ToArray();
            return await ChangedAsync(room);
        }, called: true);
    }

    /// <summary>The caller's company and heroes, for the others to see. A guest's own READY falls with it; nobody else's does.</summary>
    public Task<CoopAnswer<CoopRoomDto>> PickAsync(Guid realm, Guid roomId, string userId, CoopPickRequest request) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (room.State != CoopRoomState.Gathering) return CoopAnswer<CoopRoomDto>.No(TooLate);
            // Someone may have come since they looked: the first they picked still come.
            var heroes = (request.HeroIds ?? new List<string>()).Take(seat == room.Host ? CoopRules.HeroesInFight : GuestHeroes(room)).ToList();
            if (await FillAsync(realm, CoopKinds.Find(room.Kind)!, room.Terms, seat!, seat == room.Host, request.CompanyId, heroes) is { } why)
                return CoopAnswer<CoopRoomDto>.No(why);
            seat!.Ready = seat == room.Host;
            return await ChangedAsync(room);
        });

    /// <summary>A guest's READY: this fight, with exactly these heroes. It stands until they pick others.</summary>
    public Task<CoopAnswer<CoopRoomDto>> ReadyAsync(Guid realm, Guid roomId, string userId, CoopReadyRequest request) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (!_settings.Enabled) return CoopAnswer<CoopRoomDto>.No(ClosedNow);
            if (room.State != CoopRoomState.Gathering) return CoopAnswer<CoopRoomDto>.No(TooLate);
            if (WhyOldGame(request.Game) is { } old) return CoopAnswer<CoopRoomDto>.No(old);
            var kind = CoopKinds.Find(room.Kind)!;
            if (request.Kind != room.Kind || request.Target != room.Target || request.Depth != room.Depth || request.Empower != room.Empower)
                return CoopAnswer<CoopRoomDto>.No(PlanChanged);
            if (seat != room.Host && request.HeroIds?.Count > GuestHeroes(room)) return CoopAnswer<CoopRoomDto>.No(PlanChanged);
            // As the save they just sent has them.
            if (await FillAsync(realm, kind, room.Terms, seat!, seat == room.Host, request.CompanyId, request.HeroIds) is { } why)
                return CoopAnswer<CoopRoomDto>.No(why);
            try { await CheckAsync(room, kind, seat!); }
            catch (CoopRefused refused) { return CoopAnswer<CoopRoomDto>.No(refused.Message); }
            seat!.Ready = true;
            return await ChangedAsync(room);
        });

    /// <summary>Why the caller's game can't share a fight here, or null: both PCs must run the same rules and speak the same words.</summary>
    private string? WhyOldGame(CoopGame? game) =>
        game == null || game.SharedContractVersion != SharedContract.Version || game.Protocol != CoopRules.Protocol || game.ContentVersion != _content.Version
            ? "Your game is not the same version as the realm's. Restart it from the launcher." : null;

    /// <summary>
    /// How many heroes a guest may bring: their part of the four among everyone who is here or can still answer (Mike, 2026-12-23: 2 + 2, 2 + 1 + 1,
    /// one each). Whoever is away, said no or can't come is not counted; the leader fills what is left.
    /// </summary>
    private int GuestHeroes(CoopRoom room) => SocialPartyRules.HeroesFor(CoopRules.Expected(room.Seats.Length, StillAsked(room)), 1);

    private int StillAsked(CoopRoom room) => room.Calls.Count(c => room.SeatOf(c.UserId) == null && AnswerOf(room, c) is CoopCallState.Waiting or CoopCallState.Fighting);

    /// <summary>The leader's heroes that would go in if everyone still asked came: who is not here yet, or has not picked, is counted at their part.</summary>
    private IEnumerable<CoopHeroDto> LeaderShows(CoopRoom room)
    {
        int each = GuestHeroes(room), free = CoopRules.MostPlayers - room.Seats.Length;
        int guests = room.Guests.Sum(g => g.Heroes.Count == 0 ? each : g.Heroes.Count) + Math.Min(free, StillAsked(room)) * each;
        return room.Host.Heroes.Take(CoopRules.LeaderBrings(guests));
    }

    /// <summary>Why these two may not fight together, or null: one party, led by the host, and no block either way. A block is not told.</summary>
    private async Task<string?> WhyNotTogetherAsync(Guid realm, string host, string userId)
    {
        var party = await SocialPartyService.PartyOfAsync(_context, realm, host);
        return party != null && _rooms.FightLeaderOf(party) == host && party.Members.Any(m => m.UserId == userId)
               && !await _context.UserBlocks.AnyAsync(b => (b.BlockerId == host && b.BlockedUserId == userId) || (b.BlockerId == userId && b.BlockedUserId == host))
            ? null : "Only a party can fight together.";
    }

    /// <summary>The caller leaves whatever room they sit in; why not, or null.</summary>
    private async Task<string?> LeaveOtherAsync(string userId)
    {
        if (_rooms.Of(userId) is not { } old) return null;
        if (old.State == CoopRoomState.Fighting) return InAFight;
        await LeaveAsync(old.Realm, old.Id, userId);
        return null;
    }

    private const string Busy = "The realm is busy. Try again in a moment.";
    private const string TooLate = "That fight has begun, or was called off.";
    private const string PlanChanged = "The fight has changed. Look again.";

    // -----------------------------------------------------------------
    // Begin: all or nobody
    // -----------------------------------------------------------------

    /// <summary>
    /// The leader's START, naming whoever it goes without. Refused when that is not how things stand: a seat not named that is not ready, or one
    /// named that is by now. With nobody ready but the leader the room only closes, and they go in as alone, with the whole company.
    /// </summary>
    public Task<CoopAnswer<CoopRoomDto>> StartAsync(Guid realm, Guid roomId, string userId, CoopStartRequest request) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (seat != room.Host) return CoopAnswer<CoopRoomDto>.No("The leader starts the fight.");
            if (room.State == CoopRoomState.Fighting) return new(ToDto(room));   // asked again (its answer was lost): the fight that is on
            if (!_settings.Enabled) return CoopAnswer<CoopRoomDto>.No(ClosedNow);
            if (request.Glimmer != room.Glimmer || request.Crystals != room.Crystals) return CoopAnswer<CoopRoomDto>.No(PlanChanged);
            var without = (request.Without ?? new List<string>()).ToHashSet(StringComparer.Ordinal);
            foreach (var guest in room.Seats.Where(s => s != room.Host))
            {
                bool ready = IsReady(room, guest);
                if (ready && without.Contains(guest.UserId)) return CoopAnswer<CoopRoomDto>.No($"{guest.Name} is ready now. Look again.");
                if (!ready && !without.Contains(guest.UserId)) return CoopAnswer<CoopRoomDto>.No($"{guest.Name} is not ready yet.");
            }
            var going = room.Seats.Where(s => s == room.Host || IsReady(room, s)).ToArray();
            if (going.Length == 1)
            {
                await CloseAsync(room, CoopRoomEnd.Alone);
                await LeadGoesBackAsync(room);
                return new(ToDto(room));
            }
            if (_rooms.FightsFull) return CoopAnswer<CoopRoomDto>.No(Busy);
            var kind = CoopKinds.Find(room.Kind)!;

            // As for a fight begun alone: a run opened after the bell would be claimed into a season that no longer exists.
            // Closing it closes the realm's rooms, this one too. It may be another request that closed it, so the room is looked at again.
            if (await _seasons.EnsureSeasonCurrentAsync(realm) || room.State == CoopRoomState.Closed)
                return CoopAnswer<CoopRoomDto>.No(SeasonBellFilter.Message);

            // Every player's land brought up to date, as before a fight alone (PveController.Begin): a hunt or trouble read below is today's.
            foreach (var s in going) await _pve.SettleLandAsync(realm, s.UserId);

            // The leader fills what the guests leave of the four, in the order of their company (Mike, 2026-12-23).
            var bring = going.ToDictionary(s => s, s => s.Heroes);
            bring[room.Host] = room.Host.Heroes.Take(CoopRules.LeaderBrings(going.Where(s => s != room.Host).Sum(s => s.Heroes.Count))).ToList();
            var fight = new CoopFightOf(Guid.NewGuid(), going.Length, bring.Values.Sum(h => h.Count));
            (Dictionary<CoopSeat, Guid> Runs, CoopEncounter Encounter) opened;
            try
            {
                // Once before the realm's lock, so that a START that can't be is refused without holding the realm up; again under it.
                foreach (var s in going) await CheckAsync(room, kind, s, bring[s], named: true);
                // The realm's lock where the kind's solo begin takes one, outside the players' own (PveController.Begin).
                opened = kind.RealmLock switch
                {
                    CoopRealmLock.Run => await RealmLock.RunAsync(_context, realm, _ => OpenAllAsync(room, bring, kind, fight)),
                    _ => await RealmLock.QueueAsync(_context, realm, () => OpenAllAsync(room, bring, kind, fight), ofThisSeason: true),
                };
            }
            catch (CoopRefused refused)
            {
                _context.ChangeTracker.Clear();
                // Only the one it is about looks again; the others agreed to nothing that changed.
                if (going.FirstOrDefault(s => s != room.Host && s.UserId == refused.UserId) is { } about) about.Ready = false;
                await ChangedAsync(room);
                return CoopAnswer<CoopRoomDto>.No(refused.Message);
            }

            // The season ended as the last run was kept: it took the runs with it, and the room (SeasonScoreService).
            if (room.State == CoopRoomState.Closed) return CoopAnswer<CoopRoomDto>.No(SeasonBellFilter.Message);

            var left = room.Calls.Where(c => going.All(s => s.UserId != c.UserId)).ToList();
            foreach (var s in room.Seats.Except(going).ToList()) _rooms.Stand(room, s);
            foreach (var s in going)
                lock (s)
                {
                    s.RunId = opened.Runs.TryGetValue(s, out var run) ? run : null;
                    s.Heroes = bring[s];
                }
            room.FightId = fight.Id;
            room.Encounter = opened.Encounter;
            room.BegunAt = Now;
            room.Calls = room.Calls.Except(left).ToArray();
            room.Revision++;
            room.State = CoopRoomState.Fighting;
            Log("COOP-BEGIN", room, $"fight={fight.Id} players={fight.Players} heroes={fight.Heroes} runs={string.Join(",", room.Seats.Select(s => $"{s.UserId}:{s.RunId}:{s.Heroes.Count}"))} pays={_settings.Pays}");
            foreach (var call in left) await PushAsync(call.UserId, "CoopRoomChanged", ToDto(room, CoopRoomEnd.Started));
            foreach (var s in room.Seats) await PushAsync(s.UserId, "CoopBegun", new CoopBegunNotification(room.Id, fight.Id));
            return new(ToDto(room));
        });

    /// <summary>
    /// Opens the runs of everyone going in one transaction, under all their begin locks (taken in user-id order, so two groups never wait on
    /// each other). They are all checked whole, what they pay too, before either is charged; whatever refuses after that throws,
    /// which undoes it all: a plain return would commit (<see cref="Concurrency.TransactionAsync{T}"/>). The encounter is the host's,
    /// read once, so every run is priced from the same fight. No runs while co-op pays nothing.
    /// </summary>
    private Task<(Dictionary<CoopSeat, Guid> Runs, CoopEncounter Encounter)> OpenAllAsync(CoopRoom room, Dictionary<CoopSeat, List<CoopHeroDto>> bring, ICoopKind kind, CoopFightOf fight)
    {
        var order = bring.Keys.OrderBy(s => s.UserId, StringComparer.Ordinal).ToArray();
        return Held(0);

        Task<(Dictionary<CoopSeat, Guid> Runs, CoopEncounter Encounter)> Held(int next) =>
            next == order.Length ? OpenAsync() : _pve.OneBeginAtATimeAsync(room.Realm, order[next].UserId, () => Held(next + 1));

        async Task<(Dictionary<CoopSeat, Guid> Runs, CoopEncounter Encounter)> OpenAsync()
        {
            var checks = new Dictionary<CoopSeat, CoopSeatCheck>();
            foreach (var seat in order)
            {
                if (seat != room.Host && await WhyNotTogetherAsync(room.Realm, room.Host.UserId, seat.UserId) is { } apart) throw new CoopRefused(apart, seat.UserId);
                checks[seat] = await CheckAsync(room, kind, seat, bring[seat], named: true);
            }

            var c = Ctx(room.Realm);
            var encounter = await kind.EncounterAsync(c, room.Terms, room.Host.UserId);
            var runs = new Dictionary<CoopSeat, Guid>();
            if (!_settings.Pays) return (runs, encounter);
            foreach (var seat in order)
            {
                try { runs[seat] = await kind.OpenAsync(c, room.Terms, seat.UserId, seat == room.Host, checks[seat], encounter, fight); }
                catch (CoopRefused refused) { throw new CoopRefused($"{seat.Name}: {refused.Message}", seat.UserId); }
            }
            return (runs, encounter);
        }
    }

    /// <summary>Everything one player must still meet for the room's terms, as the solo fight asks it, what they pay last. Throws why not.</summary>
    /// <param name="heroes">Who they bring; the leader's whole company while it is not settled how many of it go.</param>
    private async Task<CoopSeatCheck> CheckAsync(CoopRoom room, ICoopKind kind, CoopSeat seat, List<CoopHeroDto>? heroes = null, bool named = false)
    {
        string who = named ? $"{seat.Name}: " : "";
        if (!IsOnline(room.Realm, seat.UserId)) throw new CoopRefused($"{seat.Name} is not in the realm right now.", seat.UserId);
        bool host = seat == room.Host;
        var c = Ctx(room.Realm);
        var check = await kind.CheckSeatAsync(c, room.Terms, seat.UserId, host, seat.CompanyId ?? Guid.Empty, (heroes ?? seat.Heroes).Select(h => h.Id).ToList());
        if (check.Why != null) throw new CoopRefused(who + check.Why, seat.UserId);
        if (!host && await kind.WhyNotFriendAsync(c, room.Terms, seat.UserId, seat.Name) is { } cannot) throw new CoopRefused(cannot.Why, seat.UserId);   // it names them already
        if (_settings.Pays && await kind.WhyShortAsync(c, room.Terms, seat.UserId, host) is { } tooLittle) throw new CoopRefused(who + tooLittle, seat.UserId);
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
            throw new CoopRefused($"{seat.Name} has a won fight to claim first.", seat.UserId);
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
            // The player's share: together they earn what one run would (CoopRules.Share).
            if (seat!.RunId != null && await kind.PayAsync(c, room.Terms, encounter, seat.UserId) is { } whole)
                pay = whole with
                {
                    Experience = CoopRules.ExperienceFor(whole.Experience, seat.Heroes.Count, room.Seats.Sum(s => s.Heroes.Count)),
                    Gold = CoopRules.GoldFor(whole.Gold, room.Seats.Length),
                };
            var partners = new List<CoopPartnerDto>();
            foreach (var other in room.Seats.Where(s => s != seat)) partners.Add(new CoopPartnerDto(room.NumberOf(other), other.Name, await FightersAsync(realm, other)));
            return new CoopAnswer<CoopRunDto>(new CoopRunDto(fight, seat == room.Host ? "host" : "guest", seat.RunId, encounter.Delve,
                seat.RunId is { } run ? await _pve.DropsOfAsync(run) : null, pay,
                room.NumberOf(seat), seat.Heroes.Select(h => h.Id).ToList(), partners, CoopRelay.Path, CoopRooms.IssueTicket(seat, Now),
                room.Kind, room.Target, encounter.Rift, encounter.Bounty, encounter.Cache, encounter.Horde, encounter.Marches,
                encounter.SiteLevel));
        });

    /// <summary>A player's heroes in the fight from their save: what the fight needs of them, and nothing else that player has.</summary>
    private async Task<List<CoopFighterDto>> FightersAsync(Guid realm, CoopSeat seat)
    {
        var save = await MarchingArmy.LoadPlayerSaveAsync(_context, _logger, realm, seat.UserId);
        var bloodied = await AutoFightService.BloodiedAsync(_context, realm, seat.UserId, Now);
        return FighterCards.Of(save, seat.Heroes.Select(h => h.Id), bloodied.Keys, _content.HeroTemplates);
    }

    // -----------------------------------------------------------------
    // The end
    // -----------------------------------------------------------------

    /// <summary>The host says how it ended. Stored on every run first; then the guests hear it and may claim.</summary>
    public Task<CoopAnswer<CoopRoomDto>> ResultAsync(Guid realm, Guid roomId, string userId, CoopResultRequest request) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (seat != room.Host) return CoopAnswer<CoopRoomDto>.No("The host says how the fight ended.");
            if (room.State != CoopRoomState.Fighting || room.FightId != request.FightId) return CoopAnswer<CoopRoomDto>.No("That fight is over.");
            // Settled before it is stored as won: a rift won is a place on every player's road from that moment.
            if (request.Won && (Now - room.BegunAt < WorldPveService.MinimumRunDuration
                || room.Encounter is CoopEncounter encounter && CoopKinds.Find(room.Kind) is { } kind
                    && _pve.WonTooFast(room.Target, userId, (Now - room.BegunAt).TotalSeconds, kind.LeastSeconds(Ctx(realm), room.Terms, encounter))))
            {
                await SettleAsync(request.FightId, _ => new Ending(CoopOutcome.TooFast));
                Log("COOP-TOO-FAST", room, $"fight={request.FightId} seconds={(Now - room.BegunAt).TotalSeconds:F0}");
                foreach (var s in room.Seats.Where(s => !s.Out)) await EndedAsync(room, s, "tooFast", 0);
                return await FightOverAsync(room);
            }

            // A guest whose game never came to the fight won nothing: a place on their road and a rift's chest hang on it.
            if (request.Won)
                foreach (var absent in room.Guests.Where(s => !s.Out && !s.EverConnected).ToList()) await OutAsync(room, absent, quit: false);

            var outcome = request.Won ? CoopOutcome.Won : CoopOutcome.Lost;
            var (_, settled) = await SettleAsync(request.FightId, _ => new Ending(outcome));
            Log("COOP-END", room, $"fight={request.FightId} outcome={outcome} kills={request.KillCount} " +
                                  $"seconds={(Now - room.BegunAt).TotalSeconds:F0} out={string.Join(",", room.Seats.Where(s => s.Out).Select(s => s.UserId))}");
            foreach (var s in room.Seats.Where(s => !s.Out))
            {
                // A run can be gone: the season closed under the fight, or they left the realm. That is no win to claim.
                bool gone = _settings.Pays && !settled.Contains(s.UserId);
                s.Line?.Send(new[] { request.Won && !gone ? CoopRelay.Won : CoopRelay.Lost });
                await EndedAsync(room, s, gone ? "gone" : request.Won ? "won" : "lost", 0);
            }

            return await FightOverAsync(room);
        });

    /// <summary>
    /// The room was this fight's: the party outlives it, and its next fight calls again (design party §5). The players' lines stay up until
    /// their own screens let go of them, or the last word could be lost under a closing one.
    /// </summary>
    private async Task<CoopAnswer<CoopRoomDto>> FightOverAsync(CoopRoom room)
    {
        room.FightId = null;
        _rooms.Close(room, CoopRoomEnd.Over, hangUp: false);
        await PushRoomAsync(room);
        await LeadGoesBackAsync(room);
        return new(ToDto(room));
    }

    /// <summary>Out: NOT THIS TIME, a seat given up, the lobby called off by its leader, or a fight quit.</summary>
    public Task<CoopAnswer<CoopRoomDto>> LeaveAsync(Guid realm, Guid roomId, string userId) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (room.State == CoopRoomState.Fighting)
            {
                if (seat == null) return CoopAnswer<CoopRoomDto>.NotFound;
                await OutAsync(room, seat, quit: true);
                return new(ToDto(room));
            }
            Log("COOP-LEAVE", room, $"by={userId}");
            if (seat == room.Host)
            {
                await CloseAsync(room, CoopRoomEnd.CalledOff);
                return new(ToDto(room));
            }
            if (seat != null) _rooms.Stand(room, seat);
            room.Calls = room.Calls.Select(c => c.UserId == userId ? c with { Declined = true } : c).ToArray();
            await ChangedAsync(room);
            return new CoopAnswer<CoopRoomDto>(ToDto(room, CoopRoomEnd.Left));   // for them it is over
        }, called: true);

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
    /// it is over; without a guest the others fight on. Nobody is Bloodied for it (Mike, 2026-12-21). Called holding the room.
    /// </summary>
    private async Task OutAsync(CoopRoom room, CoopSeat seat, bool quit)
    {
        var fight = room.FightId!.Value;
        bool host = seat == room.Host;
        // No refund for whoever quits or whose own connection went, or pulling the plug would be the free way out of a losing fight (Mike,
        // 2026-12-14). One who never reached the fight has seen none of it, and gets theirs back: their game says so when it can't open it.
        var (returned, _) = await SettleAsync(fight, run =>
            run.UserId == seat.UserId ? new Ending(quit ? CoopOutcome.YouLeft : CoopOutcome.YouDropped, Refund: !seat.EverConnected)
            : host ? new Ending(CoopOutcome.HostGone, Refund: true)
            : null);
        seat.Out = true;
        Log("COOP-OUT", room, $"fight={fight} by={seat.UserId} host={host} quit={quit} returned={Describe(returned)}");

        await EndedAsync(room, seat, quit ? "youLeft" : "dropped", returned.GetValueOrDefault(seat.UserId));
        foreach (var other in room.Seats.Where(s => !s.Out))
        {
            other.Line?.Send(new[] { CoopRelay.PartnerGone, room.NumberOf(seat) });
            await EndedAsync(room, other, host ? "hostGone" : "partnerLeft", returned.GetValueOrDefault(other.UserId), seat.Name);
        }
        seat.Line?.Finish();
        if (!host) return;
        _rooms.Close(room, CoopRoomEnd.Over);
        await LeadGoesBackAsync(room);
    }

    /// <summary>A lead lent for one fight is its leader's again once that fight is over, however it ended.</summary>
    private async Task LeadGoesBackAsync(CoopRoom room)
    {
        if (room.LentBy == null || await SocialPartyService.PartyOfAsync(_context, room.Realm, room.Host.UserId) is not { } party) return;
        if (_rooms.FightLeaderOf(party) != room.Host.UserId || !_rooms.TakeBack(party.Id)) return;
        foreach (var member in party.Members) await SocialPartyService.PushAsync(_hub, _logger, member.UserId, SocialPartyService.Changed, room.Realm);
    }

    /// <summary>The player is in a fight with their party now, in any realm: no run opens under it.</summary>
    public bool IsFighting(string userId) => _rooms.Of(userId) is { State: CoopRoomState.Fighting };

    /// <summary>
    /// A player began a fight of their own: they give up any seat in a lobby, or the leader would start a fight they are not coming to. A
    /// leader's lobby closes.
    /// </summary>
    public async Task StandDownAsync(string userId)
    {
        if (_rooms.Of(userId) is not { State: CoopRoomState.Gathering } room) return;
        await room.Gate.WaitAsync();
        try
        {
            if (room.State != CoopRoomState.Gathering || room.SeatOf(userId) is not { } seat) return;
            Log("COOP-STAND-DOWN", room, $"by={userId}");
            if (seat == room.Host) await CloseAsync(room, CoopRoomEnd.CalledOff);
            else
            {
                _rooms.Stand(room, seat);
                await ChangedAsync(room);
            }
        }
        finally { room.Gate.Release(); }
    }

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

    /// <summary>Rooms past their time: a lobby whose leader is gone, a fight a player never reached or has gone from.</summary>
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
        if (room.State == CoopRoomState.Gathering)
        {
            await room.Gate.WaitAsync();
            try
            {
                if (room.State != CoopRoomState.Gathering || Now <= room.ExpiresAt) return;
                Log("COOP-EXPIRED", room, "");
                await CloseAsync(room, CoopRoomEnd.Quiet);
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

    /// <summary>Acts on a room holding it, for whoever has a seat there; with <paramref name="called"/>, for whoever is called to it too (no seat then).</summary>
    private async Task<CoopAnswer<T>> InRoomAsync<T>(Guid realm, Guid roomId, string userId, Func<CoopRoom, CoopSeat?, Task<CoopAnswer<T>>> act, bool called = false)
        where T : class
    {
        var room = called ? _rooms.FindCalled(realm, roomId, userId) : _rooms.Find(realm, roomId, userId);
        if (room == null) return CoopAnswer<T>.NotFound;
        await room.Gate.WaitAsync();
        try
        {
            // All of it may have changed while waiting for the room.
            var seat = room.SeatOf(userId);
            if (room.State == CoopRoomState.Closed || seat is { Out: true }) return CoopAnswer<T>.NotFound;
            if (seat == null && !(called && room.CallOf(userId) != null)) return CoopAnswer<T>.NotFound;
            return await act(room, seat);
        }
        finally { room.Gate.Release(); }
    }

    /// <summary>Sits a player down with this company and these heroes, checked as the kind checks them alone; why not, or null.</summary>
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
        return null;
    }

    /// <summary>The room's fight and what its host pays for it.</summary>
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

    private bool IsOnline(Guid realm, string userId) => _presence.ConnectionsOf(realm, userId) > 0;

    private async Task<string> NameOfAsync(string userId) =>
        await _context.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.DisplayName ?? u.UserName).FirstOrDefaultAsync() ?? "Someone";

    /// <summary>A READY counts only while its player is here, and in no fight of their own (a siege or a trial begins without <see cref="StandDownAsync"/>).</summary>
    private bool IsReady(CoopRoom room, CoopSeat seat) =>
        seat.Ready && IsOnline(room.Realm, seat.UserId) && (seat == room.Host || _presence.PlaceOf(room.Realm, seat.UserId) != PlayerPlaces.Fight);

    /// <summary>Everyone a room's news is for: its seats, and whoever is called and has not said no.</summary>
    private static IEnumerable<string> Concerned(CoopRoom room) =>
        room.Seats.Select(s => s.UserId).Union(room.Calls.Where(c => !c.Declined && c.WhyNot == null).Select(c => c.UserId));

    /// <summary>A room closed from outside (the season's end), as each of them is told of it.</summary>
    public static (List<string> To, CoopRoomDto Room) LastWord(CoopRoom room) => (Concerned(room).ToList(),
        new CoopRoomDto(room.Id, room.Revision + 1, nameof(CoopRoomState.Closed).ToLowerInvariant(), room.End, room.Kind, room.Target, room.TargetName,
            room.Depth, room.Empower, room.Level, room.Glimmer, room.Crystals, new(), new()));

    private async Task CloseAsync(CoopRoom room, string end)
    {
        _rooms.Close(room, end);
        room.Revision++;
        await PushRoomAsync(room);
    }

    /// <summary>Something in the lobby moved: a new revision, and everyone in it or called to it sees it.</summary>
    private async Task<CoopAnswer<CoopRoomDto>> ChangedAsync(CoopRoom room)
    {
        room.Revision++;
        await PushRoomAsync(room);
        return new(ToDto(room));
    }

    private async Task PushRoomAsync(CoopRoom room)
    {
        foreach (var id in Concerned(room)) await PushAsync(id, "CoopRoomChanged", ToDto(room));
    }

    private Task EndedAsync(CoopRoom room, CoopSeat seat, string outcome, int returned, string? who = null) =>
        PushAsync(seat.UserId, "CoopEnded", new CoopEndedNotification(room.Id, room.FightId!.Value, outcome, returned, who));

    private async Task PushAsync(string userId, string method, object payload)
    {
        // What it tells is already settled, and the client can ask (rooms/mine): a failed push must not fail that.
        try { await _hub.Clients.User(userId).SendAsync(method, payload); }
        catch (Exception e) { _logger.LogWarning(e, "Co-op push {Method} failed.", method); }
    }

    private static string Describe(Dictionary<string, int> returned) => string.Join(",", returned.Select(r => $"{r.Key}:{r.Value}"));

    private void Log(string what, CoopRoom room, string more) =>
        _sessionLog.Log(what, $"room={room.Id} realm={room.Realm} host={room.Host.UserId} guests={string.Join(",", room.Guests.Select(g => g.UserId))} " +
                              $"kind={room.Kind} target={room.Target} depth={room.Depth} {more}");

    /// <param name="end">The room as over for whoever is told: they are no longer in it, though it goes on. Who is in it is no longer theirs to know.</param>
    private CoopRoomDto ToDto(CoopRoom room, string? end = null)
    {
        if (end != null)
            return new CoopRoomDto(room.Id, room.Revision, nameof(CoopRoomState.Closed).ToLowerInvariant(), end, room.Kind, room.Target, room.TargetName, room.Depth, room.Empower, room.Level,
                room.Glimmer, room.Crystals, new(), new());
        return new CoopRoomDto(room.Id, room.Revision, room.State.ToString().ToLowerInvariant(), room.End,
            room.Kind, room.Target, room.TargetName, room.Depth, room.Empower, room.Level, room.Glimmer, room.Crystals,
            room.Seats.Select(s => new CoopPlayerDto(s.UserId, s.Name, s.CompanyId, s.CompanyName,
                s == room.Host && room.State == CoopRoomState.Gathering ? LeaderShows(room).ToList() : s.Heroes, IsReady(room, s),
                s == room.Host ? room.HostWorth : room.CallOf(s.UserId)?.Worth)).ToList(),
            room.Calls.Where(c => room.SeatOf(c.UserId) == null).Select(c => new CoopCallDto(c.UserId, c.Name, AnswerOf(room, c), c.CalledAt, c.WhyNot?.Why, c.Worth, c.WhyNot?.Door == true)).ToList(),
            GuestHeroes(room), room.LentBy);
    }

    /// <summary>Where a call stands, as the leader's seat for them shows it.</summary>
    private string AnswerOf(CoopRoom room, CoopCall call) =>
        call.WhyNot != null ? CoopCallState.Cannot
        : call.Declined ? CoopCallState.Declined
        : !IsOnline(room.Realm, call.UserId) ? CoopCallState.Away
        : IsFighting(call.UserId) || _presence.PlaceOf(room.Realm, call.UserId) == PlayerPlaces.Fight ? CoopCallState.Fighting
        : CoopCallState.Waiting;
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
