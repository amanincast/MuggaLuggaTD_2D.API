using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

public enum CoopRoomState { Gathering, Fighting, Closed }

/// <summary>Why a room closed, for whoever was in it or called to it.</summary>
public static class CoopRoomEnd
{
    /// <summary>Begun without whoever hears this; ended by its leader; begun by the leader alone; gone quiet; its fight is over; they left it themselves.</summary>
    public const string Started = "started", CalledOff = "calledOff", Alone = "alone", Quiet = "quiet", Over = "over", Left = "left";
}

/// <summary>
/// A party member called to the fight (design party §5). A call is no seat: it keeps nobody from their own fights. Replaced, never changed,
/// so a list read without the room's gate is always whole.
/// </summary>
/// <param name="WhyNot">Why they can't come to this fight at all; they are not called then.</param>
/// <param name="Worth">What a win does for their road, as they were called.</param>
public sealed record CoopCall(string UserId, string Name, DateTime CalledAt, bool Declined = false, Coop.CoopNo? WhyNot = null, CoopWorthDto? Worth = null);

/// <summary>What waits to go to one connected player, and the way to end their connection.</summary>
public sealed class CoopLine
{
    /// <summary>Past this much waiting, the player is not reading: their connection is cut.</summary>
    private const int MostWaitingBytes = 1024 * 1024, MostWaiting = 900;

    /// <summary>Past this many waiting, a position update is skipped: a newer one is coming. Nothing else ever is.</summary>
    private const int StaleAfter = 60;
    private const byte Loose = 0;

    private readonly Channel<byte[]> _waiting = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cut = new();
    private int _bytes, _count;

    public CancellationToken Cut => _cut.Token;
    public void CutNow() => _cut.Cancel();

    /// <summary>Nothing more will be sent; what waits still goes out, if the player reads it soon, before the connection closes.</summary>
    public void Finish()
    {
        _waiting.Writer.TryComplete();
        _cut.CancelAfter(TimeSpan.FromSeconds(5));
    }

    public void Send(byte[] message)
    {
        if (message.Length > 0 && message[0] == Loose && Volatile.Read(ref _count) > StaleAfter) return;
        if (Interlocked.Add(ref _bytes, message.Length) > MostWaitingBytes || Interlocked.Increment(ref _count) > MostWaiting) { CutNow(); return; }
        _waiting.Writer.TryWrite(message);
    }

    public async IAsyncEnumerable<byte[]> ReadAsync()
    {
        await foreach (var message in _waiting.Reader.ReadAllAsync(_cut.Token))
        {
            Interlocked.Add(ref _bytes, -message.Length);
            Interlocked.Decrement(ref _count);
            yield return message;
        }
    }
}

/// <summary>One of a room's players.</summary>
public sealed class CoopSeat(string userId, string name)
{
    public string UserId { get; } = userId;
    public string Name { get; } = name;
    public Guid? CompanyId { get; set; }
    public string? CompanyName { get; set; }

    /// <summary>
    /// Who they bring, the one they move first. The leader's is their whole company in the order it goes in: how many of it go depends on what
    /// the guests bring (<see cref="CoopRules.LeaderBrings"/>), and is settled at the start.
    /// </summary>
    public List<CoopHeroDto> Heroes { get; set; } = new();

    /// <summary>They agree to this fight with these heroes. It stands until they change them.</summary>
    public bool Ready { get; set; }

    // ---- in a fight ----
    public Guid? RunId { get; set; }
    public string? Ticket { get; set; }
    public DateTime TicketUntil { get; set; }

    /// <summary>Out of the fight: they quit or dropped, and their run is settled.</summary>
    public bool Out { get; set; }

    /// <summary>They reached the relay in this fight. Once only: a connection that goes ends co-op for them.</summary>
    public bool EverConnected { get; set; }

    /// <summary>Their connection to the relay, null while they have none.</summary>
    public CoopLine? Line { get; set; }
}

/// <summary>
/// The lobby of one fight, and the fight: its leader, whoever took a seat beside them, and whoever of the party is called. Everything that
/// changes it holds <see cref="Gate"/>; the lists are replaced whole, for they are read without it.
/// </summary>
public sealed class CoopRoom(Guid realm, CoopSeat host)
{
    public Guid Id { get; } = Guid.NewGuid();
    public Guid Realm { get; } = realm;
    public CoopSeat Host { get; } = host;

    /// <summary>The players, the leader first.</summary>
    public CoopSeat[] Seats { get; internal set; } = { host };

    public IEnumerable<CoopSeat> Guests => Seats.Where(s => s != Host);

    /// <summary>A seat's number in the fight, the leader's 0. The seats do not change once it has begun.</summary>
    public byte NumberOf(CoopSeat seat) => (byte)Array.IndexOf(Seats, seat);

    /// <summary>The party's others, called or not to be called; those who sat down too.</summary>
    public CoopCall[] Calls { get; set; } = Array.Empty<CoopCall>();
    public CoopCall? CallOf(string userId) => Calls.FirstOrDefault(c => c.UserId == userId);
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public CoopRoomState State { get; set; } = CoopRoomState.Gathering;

    /// <summary>Why it closed (<see cref="CoopRoomEnd"/>).</summary>
    public string? End { get; set; }

    /// <summary>Which fight (design coop-fights §3): a kind (CoopRules.Kinds) and its site id, fixed when the lobby opens.</summary>
    public string Kind { get; set; } = CoopRules.Kinds.Delve;
    public string Target { get; set; } = "";
    public string TargetName { get; set; } = "";

    /// <summary>The delve's leg; 0 for any other kind.</summary>
    public int Depth { get; set; }

    /// <summary>A rift's empowerment, the host's to choose and to pay for.</summary>
    public int Empower { get; set; }

    /// <summary>What the host pays to go in: the Glimmer a leg burns, the crystals an empowering takes. Nobody else pays (Mike, 2026-12-23).</summary>
    public int Glimmer { get; set; }
    public int Crystals { get; set; }

    /// <summary>The level it is fought at, as the lobby opened.</summary>
    public int Level { get; set; }

    public Services.Coop.CoopTerms Terms => new(Kind, Target, Depth, Empower);

    /// <summary>What a win is on the road, as the lobby opened, and what it does for the leader's.</summary>
    public Services.Coop.CoopDeed? Deed { get; set; }
    public CoopWorthDto? HostWorth { get; set; }

    /// <summary>The party's own leader, when the host leads this one fight for them (<see cref="CoopRooms.FightLeaderOf"/>).</summary>
    public string? LentBy { get; set; }

    /// <summary>Raised with every change, so that a late word is known for one.</summary>
    public int Revision { get; set; } = 1;
    public DateTime ExpiresAt { get; set; }

    public Guid? FightId { get; set; }

    /// <summary>The fight's encounter, the host's, read once as it began (Services.Coop.CoopEncounter): every run was priced from it.</summary>
    public object? Encounter { get; set; }
    public DateTime BegunAt { get; set; }

    public CoopSeat? SeatOf(string userId) => Seats.FirstOrDefault(s => s.UserId == userId);
}

/// <summary>
/// The co-op rooms open now, in memory (design co-op §4, Unity repo): a restart forgets them, and whatever fight was on is
/// settled from its runs (<see cref="CoopSweeper"/>). A player is in one room at a time.
/// </summary>
public sealed class CoopRooms
{
    /// <summary>The rooms at once, and the fights among them: a lobby is a few words in memory, a fight a relay that never rests.</summary>
    public const int MostRooms = 400, MostFights = 50;
    private static readonly TimeSpan TicketLife = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<Guid, CoopRoom> _rooms = new();
    private readonly object _adding = new();

    public ICollection<CoopRoom> All => _rooms.Values;
    public bool Full => _rooms.Count >= MostRooms;
    public bool FightsFull => _rooms.Values.Count(r => r.State == CoopRoomState.Fighting) >= MostFights;

    // The lead lent for one fight (LEAD THIS, design party §7), by party. In memory as the lobbies are: a restart can strand nobody without it.
    private readonly ConcurrentDictionary<Guid, (string By, string To, DateTime At)> _lent = new();
    private static readonly TimeSpan LoanLife = TimeSpan.FromDays(1);

    /// <summary>Who takes the party to a fight: its leader, or whoever they lent the lead to. A loan ends when either is out of the party, or the lead passes on for good.</summary>
    public string FightLeaderOf(SocialParty party)
    {
        if (!_lent.TryGetValue(party.Id, out var lent)) return party.LeaderId;
        if (lent.By == party.LeaderId && party.Members.Any(m => m.UserId == lent.To)) return lent.To;
        // Over for good, or it would stand again when they came back.
        _lent.TryRemove(new KeyValuePair<Guid, (string By, string To, DateTime At)>(party.Id, lent));
        return party.LeaderId;
    }

    public void Lend(SocialParty party, string to, DateTime now)
    {
        // Nobody asks after a party that ended: what it lent goes by age.
        foreach (var old in _lent.Where(l => now - l.Value.At > LoanLife).ToList()) _lent.TryRemove(old);
        _lent[party.Id] = (party.LeaderId, to, now);
    }

    /// <summary>The lead goes back to the party's leader; false when it was theirs.</summary>
    public bool TakeBack(Guid party) => _lent.TryRemove(party, out _);

    public CoopRoom? Find(Guid realm, Guid roomId, string userId) =>
        _rooms.TryGetValue(roomId, out var room) && room.Realm == realm && room.SeatOf(userId) is { Out: false } ? room : null;

    /// <summary>A room that calls this player, or that they sit in.</summary>
    public CoopRoom? FindCalled(Guid realm, Guid roomId, string userId) =>
        _rooms.TryGetValue(roomId, out var room) && room.Realm == realm && (room.CallOf(userId) != null || room.SeatOf(userId) is { Out: false }) ? room : null;

    /// <summary>The lobby that calls this player now: still gathering, and not one they said no to or can't come to.</summary>
    public CoopRoom? Calling(Guid realm, string userId) => _rooms.Values.FirstOrDefault(r =>
        r.Realm == realm && r.State == CoopRoomState.Gathering && r.CallOf(userId) is { Declined: false, WhyNot: null });

    /// <summary>The room a player has a seat in, in any realm. Not one whose fight they are out of.</summary>
    public CoopRoom? Of(string userId) => _rooms.Values.FirstOrDefault(r => r.SeatOf(userId) is { Out: false });

    /// <summary>False when its leader sits in a room already, or there are too many.</summary>
    public bool TryAdd(CoopRoom room)
    {
        lock (_adding)
            return !Full && Of(room.Host.UserId) == null && _rooms.TryAdd(room.Id, room);
    }

    /// <summary>Sits a player down; false when every seat is taken, the lobby is over, or they sit somewhere else.</summary>
    public bool TrySit(CoopRoom room, CoopSeat seat)
    {
        lock (_adding)
        {
            if (room.State != CoopRoomState.Gathering || room.Seats.Length >= CoopRules.MostPlayers || Of(seat.UserId) != null) return false;
            room.Seats = room.Seats.Append(seat).ToArray();
            // One more shares the four: whoever brought more than their part now brings the first they picked.
            int most = SocialPartyRules.HeroesFor(room.Seats.Length, 1);
            foreach (var guest in room.Guests) if (guest.Heroes.Count > most) guest.Heroes = guest.Heroes.Take(most).ToList();
            return true;
        }
    }

    /// <summary>Frees a guest's seat.</summary>
    public void Stand(CoopRoom room, CoopSeat seat)
    {
        lock (_adding) room.Seats = room.Seats.Where(s => s != seat || s == room.Host).ToArray();
    }

    /// <param name="hangUp">False once a fight has its result: the players' lines end with their own screens, not under them.</param>
    public void Close(CoopRoom room, string end = CoopRoomEnd.CalledOff, bool hangUp = true)
    {
        room.End ??= end;
        room.State = CoopRoomState.Closed;
        _rooms.TryRemove(room.Id, out _);
        if (hangUp) foreach (var seat in room.Seats) seat.Line?.Finish();
    }

    /// <summary>
    /// A realm's season ended: its rooms hold last season's heroes, and any fight's runs are gone. Returns the rooms closed,
    /// as they stood. Takes no room's gate, since a close can be reached from inside one (<c>CoopService.StartAsync</c>).
    /// </summary>
    public List<(CoopRoom Room, Guid? Fight)> CloseRealm(Guid realm)
    {
        var closed = new List<(CoopRoom, Guid?)>();
        foreach (var room in _rooms.Values.Where(r => r.Realm == realm).ToList())
        {
            closed.Add((room, room.State == CoopRoomState.Fighting ? room.FightId : null));
            Close(room);
        }
        return closed;
    }

    /// <summary>A new way in for this player; the old one is void.</summary>
    public static string IssueTicket(CoopSeat seat, DateTime now)
    {
        lock (seat)
        {
            seat.TicketUntil = now + TicketLife;
            return seat.Ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        }
    }

    /// <summary>Spends a ticket: the room, seat, fight and line it opens, or null when it is wrong, late or used.</summary>
    public (CoopRoom Room, CoopSeat Seat, Guid Fight, CoopLine Line)? TakeTicket(string userId, string? ticket, DateTime now)
    {
        var room = Of(userId);
        var seat = room?.SeatOf(userId);
        if (room == null || seat == null || string.IsNullOrEmpty(ticket)) return null;
        lock (seat)
        {
            if (room.State != CoopRoomState.Fighting || room.FightId is not { } fight || seat.Ticket == null || now > seat.TicketUntil
                || seat.EverConnected
                || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(seat.Ticket), Encoding.UTF8.GetBytes(ticket)))
                return null;
            seat.Ticket = null;
            seat.Line = new CoopLine();
            seat.EverConnected = true;
            // Whoever went before this line was up: the word was sent to no one, and the others would wait for them for good.
            foreach (var gone in room.Seats.Where(s => s.Out)) seat.Line.Send(new[] { CoopRelay.PartnerGone, room.NumberOf(gone) });
            return (room, seat, fight, seat.Line);
        }
    }
}
