using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Models;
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
/// Two friends on one leg of the delve (design co-op §4, Unity repo). Each has an ordinary run of their own: opened
/// together, both or neither, and claimed apart. The host's PC runs the fight and says how it ended; that is stored on both
/// runs before the guest hears it, and only a run stored as won is ever paid. A run whose player did not end the fight gets
/// its Glimmer back.
/// </summary>
public class CoopService
{
    public const string ClosedNow = "Playing together is closed for now.";
    public const string InAFight = "You are in a fight with a friend.";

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

    // -----------------------------------------------------------------
    // Gathering
    // -----------------------------------------------------------------

    /// <summary>The caller's accepted friends who play in this realm, those online first.</summary>
    public async Task<List<CoopFriendDto>> FriendsAsync(Guid realm, string userId)
    {
        if (!_settings.Enabled || !await _context.PlayerGameData.AnyAsync(p => p.GameInstanceId == realm && p.UserId == userId)) return new();
        var friends = await FriendsOf(userId).ToListAsync();
        var here = await _context.PlayerGameData.AsNoTracking()
            .Where(p => p.GameInstanceId == realm && friends.Contains(p.UserId)).Select(p => p.UserId).ToListAsync();
        var list = new List<CoopFriendDto>();
        foreach (var id in here)
            list.Add(new CoopFriendDto(id, await NameOfAsync(id), IsOnline(realm, id),
                await DelveService.IsUnlockedAsync(_context, realm, id), await DelveService.DeepestOfAsync(_context, realm, id)));
        return list.OrderByDescending(f => f.Online).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Everyone else who plays in this realm, less anyone blocked either way: friends (online first), then those who ask the
    /// caller, those the caller asked, the rest; by name. Friendship is how co-op begins, so this is where it is asked for.
    /// A few queries for the whole realm; only friends are looked up further.
    /// </summary>
    public async Task<List<CoopPersonDto>> PeopleAsync(Guid realm, string userId)
    {
        if (!_settings.Enabled || !await _context.PlayerGameData.AnyAsync(p => p.GameInstanceId == realm && p.UserId == userId)) return new();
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
                    await DelveService.IsUnlockedAsync(_context, realm, other.Id), await DelveService.DeepestOfAsync(_context, realm, other.Id))
                : new CoopPersonDto(other.Id, name, relation, requestId, null, null, null));
        }
        return people
            .OrderBy(p => Array.IndexOf(RelationOrder, p.Relation))
            .ThenByDescending(p => p.Online == true)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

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

    /// <summary>The caller's room. While it gathers, how far each has reached is read again: a leg won together moves it at the claim.</summary>
    public async Task<CoopRoomDto?> MineAsync(Guid realm, string userId)
    {
        if (_rooms.Of(userId) is not { } room || room.Realm != realm) return null;
        if (room.State == CoopRoomState.Gathering)
            foreach (var seat in room.Seats) seat.Deepest = await DelveService.DeepestOfAsync(_context, realm, seat.UserId);
        return ToDto(room);
    }

    public async Task<CoopAnswer<CoopRoomDto>> InviteAsync(Guid realm, string userId, CoopInviteRequest request)
    {
        if (!_settings.Enabled) return CoopAnswer<CoopRoomDto>.No(ClosedNow);
        if (CoopRules.WhyNotDepth(request.Depth) is { } tooDeep) return CoopAnswer<CoopRoomDto>.No(tooDeep);
        string friendId = request.FriendUserId ?? "";
        if (!await FriendsOf(userId).ContainsAsync(friendId)) return CoopAnswer<CoopRoomDto>.No("Only friends can go down together.");
        if (!IsOnline(realm, friendId)) return CoopAnswer<CoopRoomDto>.No("They are not in this realm right now.");

        var friend = new CoopSeat(friendId, await NameOfAsync(friendId)) { Deepest = await DelveService.DeepestOfAsync(_context, realm, friendId) };
        if (!await DelveService.IsUnlockedAsync(_context, realm, friendId))
            return CoopAnswer<CoopRoomDto>.No($"{friend.Name} has not opened the Earth Kingdom yet.");
        if (WhyTooDeepFor(friend, request.Depth) is { } unreached) return CoopAnswer<CoopRoomDto>.No(unreached);

        var me = new CoopSeat(userId, await NameOfAsync(userId));
        if (await FillAsync(realm, me, request.Depth, request.CompanyId, request.HeroIds) is { } why) return CoopAnswer<CoopRoomDto>.No(why);

        // Whoever invites leaves the group they were in, unless it is fighting. Not before the new one can be made.
        var old = _rooms.Of(userId);
        if (_rooms.Full || (_rooms.Of(friendId) is { } theirs && theirs != old))
            return CoopAnswer<CoopRoomDto>.No($"{friend.Name} is in another group. Try again in a moment.");
        if (old != null)
        {
            if (old.State == CoopRoomState.Fighting) return CoopAnswer<CoopRoomDto>.No(InAFight);
            await LeaveAsync(old.Realm, old.Id, userId);
        }

        var room = new CoopRoom(realm, me, friend)
        {
            Depth = request.Depth, Glimmer = GlimmerOf(request.Depth), ExpiresAt = Now.AddSeconds(CoopRules.InviteSeconds),
        };
        if (!_rooms.TryAdd(room)) return CoopAnswer<CoopRoomDto>.No($"{friend.Name} is in another group. Try again in a moment.");
        Log("COOP-INVITE", room, $"depth={room.Depth}");
        await PushAsync(friend.UserId, "CoopInvited", ToDto(room));
        return new(ToDto(room));
    }

    public Task<CoopAnswer<CoopRoomDto>> AcceptAsync(Guid realm, Guid roomId, string userId, CoopAcceptRequest request) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (seat != room.Guest || room.State != CoopRoomState.Invited || Now > room.ExpiresAt)
                return CoopAnswer<CoopRoomDto>.No("There is no invite to answer.");
            if (await FillAsync(realm, seat, room.Depth, request.CompanyId, request.HeroIds) is { } why) return CoopAnswer<CoopRoomDto>.No(why);
            room.State = CoopRoomState.Gathering;
            return await ChangedAsync(room);
        });

    /// <summary>New terms: the depth (the host's to choose) and the caller's own heroes. Both READYs fall.</summary>
    public Task<CoopAnswer<CoopRoomDto>> TermsAsync(Guid realm, Guid roomId, string userId, CoopTermsRequest request) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (room.State != CoopRoomState.Gathering) return CoopAnswer<CoopRoomDto>.No("The group is not getting ready now.");
            int depth = seat == room.Host ? request.Depth : room.Depth;
            if (CoopRules.WhyNotDepth(depth) is { } tooDeep) return CoopAnswer<CoopRoomDto>.No(tooDeep);
            // Asked again: a leg won together moved it since.
            var other = room.Other(seat);
            other.Deepest = await DelveService.DeepestOfAsync(_context, realm, other.UserId);
            if (WhyTooDeepFor(other, depth) is { } unreached) return CoopAnswer<CoopRoomDto>.No(unreached);
            if (await FillAsync(realm, seat, depth, request.CompanyId, request.HeroIds) is { } why) return CoopAnswer<CoopRoomDto>.No(why);
            room.Depth = depth;
            room.Glimmer = GlimmerOf(depth);
            return await ChangedAsync(room);
        });

    /// <summary>READY for exactly the terms the caller sees. It can spend their Glimmer, so a mismatch is refused, never guessed at.</summary>
    public Task<CoopAnswer<CoopRoomDto>> ReadyAsync(Guid realm, Guid roomId, string userId, CoopReadyRequest request) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (!_settings.Enabled) return CoopAnswer<CoopRoomDto>.No(ClosedNow);
            if (room.State != CoopRoomState.Gathering) return CoopAnswer<CoopRoomDto>.No("The group is not getting ready now.");
            if (request.SharedContractVersion != SharedContract.Version || request.Protocol != CoopRules.Protocol
                || request.ContentVersion != _content.Version)
                return CoopAnswer<CoopRoomDto>.No("Your game is not the same version as the realm's. Restart it from the launcher.");
            if (request.Revision != room.Revision || request.Depth != room.Depth || request.Glimmer != room.Glimmer
                || request.CompanyId != seat.CompanyId || request.HeroIds == null
                || !request.HeroIds.SequenceEqual(seat.Heroes.Select(h => h.Id)))
                return CoopAnswer<CoopRoomDto>.No(PlanChanged);

            try { await CheckAsync(room, seat); }
            catch (Refused refused) { return CoopAnswer<CoopRoomDto>.No(refused.Message); }
            // The same two, as the save they just sent has them: a leg won together has raised their levels.
            if (await FillAsync(realm, seat, room.Depth, request.CompanyId, request.HeroIds) is { } why) return CoopAnswer<CoopRoomDto>.No(why);

            seat.ReadyAt = Now;
            room.ExpiresAt = Now + GatheringIdle;
            await PushRoomAsync(room);
            return new(ToDto(room));
        });

    private const string PlanChanged = "The plan has changed. Look again, then press READY.";

    // -----------------------------------------------------------------
    // Begin: both or neither
    // -----------------------------------------------------------------

    /// <summary>Why a fight cannot begin. Thrown, not returned: only a throw undoes the transaction it happens in.</summary>
    private sealed class Refused(string message) : Exception(message);

    public Task<CoopAnswer<CoopRoomDto>> BeginAsync(Guid realm, Guid roomId, string userId, CoopBeginRequest request) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (seat != room.Host) return CoopAnswer<CoopRoomDto>.No("The host begins the fight.");
            // Asked again for the same terms (its answer was lost): the fight that is already on.
            if (room.State == CoopRoomState.Fighting && room.BegunRevision == request.Revision) return new(ToDto(room));
            if (!_settings.Enabled) return CoopAnswer<CoopRoomDto>.No(ClosedNow);
            if (room.State != CoopRoomState.Gathering || request.Revision != room.Revision) return CoopAnswer<CoopRoomDto>.No(PlanChanged);
            if (!room.Seats.All(s => CoopRoom.IsReady(s, Now))) return CoopAnswer<CoopRoomDto>.No("Both players must be ready.");

            // As for a leg begun alone: a run opened after the bell would be claimed into a season that no longer exists.
            // Closing it closes the realm's rooms, this one too.
            // Or someone else's request closed it while this one waited, so the room is looked at again.
            if (await _seasons.EnsureSeasonCurrentAsync(realm) || room.State == CoopRoomState.Closed)
                return CoopAnswer<CoopRoomDto>.No(SeasonBellFilter.Message);

            var fight = Guid.NewGuid();
            Dictionary<CoopSeat, Guid> runs;
            try
            {
                runs = await OpenBothAsync(room, fight);
            }
            catch (Refused refused)
            {
                _context.ChangeTracker.Clear();
                room.ClearReady();
                await PushRoomAsync(room);
                return CoopAnswer<CoopRoomDto>.No(refused.Message);
            }

            foreach (var s in room.Seats)
                lock (s)
                {
                    s.RunId = runs.TryGetValue(s, out var run) ? run : null;
                    s.Line?.Finish();   // the last fight's, if the client never closed it
                    s.Line = null;
                    s.Ticket = null;
                    s.Out = s.EverConnected = false;
                }
            room.FightId = fight;
            room.BegunRevision = room.Revision;
            room.BegunAt = Now;
            room.State = CoopRoomState.Fighting;
            room.ClearReady();
            Log("COOP-BEGIN", room, $"fight={fight} depth={room.Depth} hostRun={room.Host.RunId} guestRun={room.Guest.RunId} pays={_settings.Pays}");
            foreach (var s in room.Seats) await PushAsync(s.UserId, "CoopBegun", new CoopBegunNotification(room.Id, fight));
            return new(ToDto(room));
        });

    /// <summary>
    /// Opens both runs in one transaction, under both players' begin locks (taken in user-id order, so two pairs never wait on
    /// each other). Both players are checked whole, Glimmer too, before either is charged; whatever refuses after that throws,
    /// which undoes it all: a plain return would commit (<see cref="Concurrency.TransactionAsync{T}"/>). No runs while co-op
    /// pays nothing.
    /// </summary>
    private Task<Dictionary<CoopSeat, Guid>> OpenBothAsync(CoopRoom room, Guid fight)
    {
        var order = room.Seats.OrderBy(s => s.UserId, StringComparer.Ordinal).ToArray();
        return _pve.OneBeginAtATimeAsync(room.Realm, order[0].UserId, () =>
            _pve.OneBeginAtATimeAsync(room.Realm, order[1].UserId, async () =>
            {
                if (!await FriendsOf(room.Host.UserId).ContainsAsync(room.Guest.UserId)) throw new Refused("Only friends can go down together.");
                var legs = new Dictionary<CoopSeat, WorldPveService.DelveLeg>();
                foreach (var seat in order) legs[seat] = await CheckAsync(room, seat, named: true);

                var runs = new Dictionary<CoopSeat, Guid>();
                if (!_settings.Pays) return runs;
                foreach (var seat in order)
                {
                    if (await _pve.BurnGlimmerAsync(room.Realm, seat.UserId, room.Depth) is { } tooLittle)
                        throw new Refused($"{seat.Name}: {tooLittle.Message}");
                    runs[seat] = (await _pve.OpenDelveAsync(room.Realm, seat.UserId, legs[seat], fight)).Run.Id;
                }
                return runs;
            }));
    }

    /// <summary>Everything one player must still meet for the room's terms, as the solo delve asks it, their Glimmer last. Throws why not.</summary>
    private async Task<WorldPveService.DelveLeg> CheckAsync(CoopRoom room, CoopSeat seat, bool named = false)
    {
        string who = named ? $"{seat.Name}: " : "";
        if (!IsOnline(room.Realm, seat.UserId)) throw new Refused($"{seat.Name} is not in the realm right now.");
        var (refused, leg) = await _pve.CheckDelveAsync(room.Realm, seat.UserId, room.Depth, seat.CompanyId, seat.Heroes.Select(h => h.Id).ToList());
        if (leg == null) throw new Refused(who + refused.Message);
        if (_settings.Pays && GlimmerRules.WhyShort(room.Depth, await _pve.GlimmerOfAsync(room.Realm, seat.UserId)) is { } tooLittle)
            throw new Refused(who + tooLittle);
        return leg;
    }

    /// <summary>The caller's own side of the fight. Asking again is safe, and gives a new ticket for the old one.</summary>
    public Task<CoopAnswer<CoopRunDto>> RunAsync(Guid realm, Guid roomId, string userId) =>
        InRoomAsync(realm, roomId, userId, async (room, seat) =>
        {
            if (room.State != CoopRoomState.Fighting || room.FightId is not { } fight) return CoopAnswer<CoopRunDto>.No("That fight is over.");
            var delve = await _pve.DelveEncounterAsync(realm, room.Depth);
            PvePayDto? pay = null;
            if (seat.RunId != null && await _pve.PayOfAsync(realm, DelveRules.SiteId(room.Depth), null, null, null, null, delve) is { } whole)
                pay = whole with { Experience = CoopRules.ExperienceFor(whole.Experience) };
            var other = room.Other(seat);
            return new CoopAnswer<CoopRunDto>(new CoopRunDto(fight, seat == room.Host ? "host" : "guest", seat.RunId, delve,
                seat.RunId is { } run ? await _pve.DropsOfAsync(run) : null, pay,
                await FightersAsync(realm, other), other.Name, CoopRelay.Path, CoopRooms.IssueTicket(seat, Now)));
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
            Log("COOP-END", room, $"fight={request.FightId} outcome={outcome} depth={room.Depth} kills={request.KillCount} " +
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
            // Back to getting ready for the next leg. How far each has reached moves with their claim, so READY asks again.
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
    /// it is over; without the guest the host fights on. Called holding the room.
    /// </summary>
    private async Task OutAsync(CoopRoom room, CoopSeat seat, bool quit)
    {
        var fight = room.FightId!.Value;
        bool host = seat == room.Host;
        var other = room.Other(seat);
        // No refund for whoever's own connection went, or pulling the plug would be the free way out of a losing fight (Mike,
        // 2026-12-14). One who never reached the fight has seen none of it, and gets theirs back.
        var (returned, _) = await SettleAsync(fight, run =>
            run.UserId == seat.UserId ? (quit ? new Ending(CoopOutcome.YouLeft, Bloody: true) : new Ending(CoopOutcome.YouDropped, Refund: !seat.EverConnected))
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

    /// <summary>Fights that were on when the server stopped: nobody can say how they ended, so everyone's Glimmer goes back.</summary>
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

    private sealed record Ending(CoopOutcome Outcome, bool Refund = false, bool Bloody = false);

    /// <summary>
    /// Ends the undecided runs of a fight, each as <paramref name="ending"/> says (null leaves it on). Returns the Glimmer handed
    /// back by player, and whose runs it ended. In one transaction under the fight's own lock, so a result and a dropped line arriving together
    /// are taken one after the other and the second finds nothing undecided. Each run is taken in a save of its own before its
    /// refund: the grant's save retries when it loses a race, and would otherwise pay on top of a claim.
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

                if (end.Refund && run.GlimmerPaid is > 0 and int paid)
                {
                    await _wallet.GrantAsync(run.GameInstanceId, run.UserId,
                        new List<MaterialGrant> { new() { MaterialName = GlimmerRules.Name, Quantity = paid } }, $"coop-refund run={run.Id}");
                    returned[run.UserId] = paid;
                }
                if (end.Bloody)
                {
                    await AutoFightService.BloodyAsync(_context, run.GameInstanceId, run.UserId, MarchingArmy.ReadIds(run.FighterIdsJson), Now);
                    await _context.SaveChangesAsync();
                }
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

    /// <summary>Sits a player down with this company and these two heroes, checked as the delve checks them; why not, or null.</summary>
    private async Task<string?> FillAsync(Guid realm, CoopSeat seat, int depth, Guid companyId, List<string>? heroIds)
    {
        var (refused, leg) = await _pve.CheckDelveAsync(realm, seat.UserId, depth, companyId, heroIds ?? new List<string>());
        if (leg == null) return refused.Message ?? "You cannot go down now.";
        var save = await MarchingArmy.LoadPlayerSaveAsync(_context, _logger, realm, seat.UserId);
        var heroes = leg.Fighters.Select(id => save?.Characters?.FirstOrDefault(c => c?.Id == id)).ToList();
        if (heroes.Any(h => h == null)) return "Those heroes are not in your hall.";
        seat.Heroes = heroes.Select(c => new CoopHeroDto(c!.Id, FighterCards.Short(c.CharacterName), FighterCards.Short(c.LinkName), c.Level)).ToList();
        seat.CompanyId = companyId;
        seat.CompanyName = leg.Company.Name;
        seat.Deepest = leg.Deepest;
        return null;
    }

    /// <summary>Accepted friends, less anyone either of the two has blocked.</summary>
    private IQueryable<string> FriendsOf(string userId) =>
        _context.Friendships.AsNoTracking()
            .Where(f => f.Status == FriendshipStatus.Accepted && (f.RequesterId == userId || f.AddresseeId == userId))
            .Select(f => f.RequesterId == userId ? f.AddresseeId : f.RequesterId)
            .Where(id => !_context.UserBlocks.Any(b =>
                (b.BlockerId == userId && b.BlockedUserId == id) || (b.BlockerId == id && b.BlockedUserId == userId)));

    private bool IsOnline(Guid realm, string userId) => _presence.ConnectionsOf(realm, userId) > 0;

    private static string? WhyTooDeepFor(CoopSeat seat, int depth) =>
        depth - 1 > seat.Deepest ? $"{seat.Name} has not reached the checkpoint above depth {depth}." : null;

    private async Task<string> NameOfAsync(string userId) =>
        await _context.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.DisplayName ?? u.UserName).FirstOrDefaultAsync() ?? "A friend";

    private int GlimmerOf(int depth) => _settings.Pays ? GlimmerRules.Cost(depth) : 0;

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
        _sessionLog.Log(what, $"room={room.Id} realm={room.Realm} host={room.Host.UserId} guest={room.Guest.UserId} {more}");

    private CoopRoomDto ToDto(CoopRoom room)
    {
        CoopPlayerDto Player(CoopSeat s) => new(s.UserId, s.Name, s.CompanyId, s.CompanyName, s.Heroes, CoopRoom.IsReady(s, Now), s.Deepest);
        return new CoopRoomDto(room.Id, room.Revision, room.Depth, room.Glimmer, room.State.ToString().ToLowerInvariant(), room.ExpiresAt,
            Player(room.Host), Player(room.Guest));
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
