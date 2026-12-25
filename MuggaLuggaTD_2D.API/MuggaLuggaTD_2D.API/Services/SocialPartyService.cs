using System.Security.Cryptography;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Hubs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>What was asked of a party: its state afterwards, or why not in words ready to show.</summary>
public sealed record SocialAnswer(SocialStateDto? State, string? Why = null);

/// <summary>
/// Parties of up to four players (design party §4, Unity repo). Friendship is needed to be invited; from then on being in the party is
/// the permission, since the lead moves between players who need not be friends. Every change is made in the realm's turn
/// (<see cref="RealmLock.QueueAsync{T}"/>), so a fifth never slips in and two joins at once make one party. Whoever has left the realm is
/// not counted, whatever their row says: a server from before parties may have let them go without a word here.
/// </summary>
public class SocialPartyService
{
    public const string Changed = "SocialPartyChanged", Invited = "SocialPartyInvited";

    private readonly ApplicationDbContext _context;
    private readonly IHubContext<GameHub> _hub;
    private readonly RealmPresence _presence;
    private readonly ISessionLog _log;
    private readonly ILogger<SocialPartyService> _logger;
    private readonly TimeProvider _clock;

    private readonly CoopRooms? _rooms;

    /// <summary>Whether a party can fight together here now (Coop:Enabled): without it a leader's GO IN goes straight in.</summary>
    private readonly bool _together;

    private readonly UnderworldSettings _underworld;

    public SocialPartyService(ApplicationDbContext context, IHubContext<GameHub> hub, RealmPresence presence, ISessionLog log,
        ILogger<SocialPartyService> logger, TimeProvider clock, CoopSettings? coop = null, CoopRooms? rooms = null, UnderworldSettings? underworld = null)
    {
        _underworld = underworld ?? new UnderworldSettings();
        _context = context;
        _hub = hub;
        _presence = presence;
        _log = log;
        _logger = logger;
        _clock = clock;
        _rooms = rooms;
        _together = coop?.Enabled == true;
    }

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;

    // -----------------------------------------------------------------
    // Reading
    // -----------------------------------------------------------------

    /// <summary>The caller's party and waiting invites; null when they don't play in this realm.</summary>
    public async Task<SocialStateDto?> StateAsync(Guid realm, string userId)
    {
        if (!await PlaysAsync(realm, userId)) return null;
        var now = Now;
        var party = await PartyOfAsync(realm, userId);
        var invites = await _context.SocialPartyInvites.AsNoTracking()
            .Where(i => i.GameInstanceId == realm && i.ExpiresAt > now && (i.ToUserId == userId || i.FromUserId == userId))
            .OrderBy(i => i.CreatedAt).ToListAsync();
        var blocked = await BlockedWithAsync(userId);
        invites.RemoveAll(i => blocked.Contains(i.FromUserId) || blocked.Contains(i.ToUserId));

        var names = await NamesAsync(invites.SelectMany(i => new[] { i.FromUserId, i.ToUserId }).Concat(party?.Members.Select(m => m.UserId) ?? Array.Empty<string>()));
        var forYou = new List<SocialInviteDto>();
        var fromYou = new List<SocialInviteDto>();
        foreach (var invite in invites)
        {
            int members = Math.Max(1, (await PartyOfAsync(realm, invite.FromUserId))?.Members.Count ?? 0);
            (invite.ToUserId == userId ? forYou : fromYou).Add(new SocialInviteDto(invite.Id, invite.FromUserId, names[invite.FromUserId],
                invite.ToUserId, names[invite.ToUserId], members, invite.ExpiresAt));
        }
        return new SocialStateDto(party == null ? null : await ToDtoAsync(party, userId, names), forYou, fromYou, _together);
    }

    private async Task<SocialPartyDto> ToDtoAsync(SocialParty party, string userId, IReadOnlyDictionary<string, string> names)
    {
        var since = await FriendsSinceAsync(userId);
        // A block takes its maker out of the party. Until it has, neither is shown where the other is.
        var blocked = await BlockedWithAsync(userId);
        return new SocialPartyDto(party.Id, party.LeaderId, InOrder(party).Select(m =>
        {
            bool hidden = blocked.Contains(m.UserId), online = !hidden && _presence.ConnectionsOf(party.GameInstanceId, m.UserId) > 0;
            return new SocialMemberDto(m.UserId, names[m.UserId], m.UserId == party.LeaderId, online,
                online ? _presence.PlaceOf(party.GameInstanceId, m.UserId) : null,
                online || hidden ? null : _presence.LastSeenAt(party.GameInstanceId, m.UserId), m.JoinedAt,
                since.TryGetValue(m.UserId, out var at) ? at : null);
        }).ToList(), _rooms?.FightLeaderOf(party) is { } leads && leads != party.LeaderId ? leads : null);
    }

    /// <summary>Where the caller's party stands on THE ROAD, and the fight that helps the most of it; null in no party. Read when the party's page is, for it reads every member's road.</summary>
    public async Task<SocialRoadDto?> RoadAsync(Guid realm, string userId) =>
        await PartyOfAsync(realm, userId) is { } party
            ? await PartyRoad.OfAsync(_context, _logger, party, _rooms?.FightLeaderOf(party) ?? party.LeaderId, await BlockedWithAsync(userId), _underworld) : null;

    /// <summary>Every friend of the caller, wherever they play: those here now first, then those elsewhere, then the rest by name.</summary>
    public async Task<List<SocialFriendDto>?> FriendsAsync(Guid realm, string userId)
    {
        if (!await PlaysAsync(realm, userId)) return null;
        var since = await FriendsSinceAsync(userId);
        foreach (var id in await BlockedWithAsync(userId)) since.Remove(id);
        var names = await NamesAsync(since.Keys);
        var here = (await PlayersAmongAsync(realm, since.Keys.ToList())).ToHashSet(StringComparer.Ordinal);
        var party = await PartyOfAsync(realm, userId);
        // A realm is named only to those who could see it in their own lists.
        var away = since.Keys.Select(_presence.RealmOf).OfType<RealmPresence.Realm>().Select(r => r.Id).Distinct().ToList();
        var named = (await _context.GameInstances.AsNoTracking()
            .Where(g => away.Contains(g.Id) && (g.AccessType == GameInstanceAccessType.Public || _context.PlayerGameData.Any(p => p.GameInstanceId == g.Id && p.UserId == userId)))
            .Select(g => g.Id).ToListAsync()).ToHashSet();
        return since.Select(f =>
        {
            bool online = _presence.ConnectionsOf(realm, f.Key) > 0;
            var other = online ? null : _presence.RealmOf(f.Key);
            string? elsewhere = other == null ? null : named.Contains(other.Id) && other.Name != null ? other.Name : "Another realm";
            return new SocialFriendDto(f.Key, names[f.Key], here.Contains(f.Key), online, online ? _presence.PlaceOf(realm, f.Key) : null,
                elsewhere, online || elsewhere != null ? null : _presence.LastSeenAt(null, f.Key),
                party?.Members.Any(m => m.UserId == f.Key) == true, f.Value);
        })
        .OrderByDescending(f => f.Online).ThenByDescending(f => f.Elsewhere != null).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // -----------------------------------------------------------------
    // Changing
    // -----------------------------------------------------------------

    private static readonly TimeSpan AskAgainAfter = TimeSpan.FromSeconds(30);

    /// <summary>Asks a friend into the caller's party, which is made only when one joins. Asked again, the invite starts its time over.</summary>
    public Task<SocialAnswer> InviteAsync(Guid realm, string userId, string toUserId) => ChangeAsync(realm, userId, async told =>
    {
        if (toUserId == userId || !(await FriendsSinceAsync(userId)).ContainsKey(toUserId) || (await BlockedWithAsync(userId)).Contains(toUserId))
            return "Only friends can be asked into your party.";
        if (!await PlaysAsync(realm, toUserId)) return "They don't play in this realm. A party lives in one realm.";
        var party = await PartyOfAsync(realm, userId);
        if (party != null && party.LeaderId != userId) return "Only the party's leader can invite.";
        if (party?.Members.Any(m => m.UserId == toUserId) == true) return "They are in your party already.";
        if (party?.Members.Count >= SocialPartyRules.MostMembers) return "Your party is full.";

        var now = Now;
        // Whatever ran out is cleared away here, so nothing needs a clock of its own.
        var mine = await _context.SocialPartyInvites.Where(i => i.GameInstanceId == realm && i.FromUserId == userId).ToListAsync();
        _context.SocialPartyInvites.RemoveRange(mine.Where(i => i.ExpiresAt <= now && i.ToUserId != toUserId));
        var invite = mine.FirstOrDefault(i => i.ToUserId == toUserId);
        if (invite == null || invite.ExpiresAt <= now)
            if (mine.Count(i => i.ExpiresAt > now) >= SocialPartyRules.MostInvites) return "You have enough invites waiting. Take one back, or wait for answers.";
        if (invite == null)
        {
            invite = new SocialPartyInvite { GameInstanceId = realm, FromUserId = userId, ToUserId = toUserId };
            _context.SocialPartyInvites.Add(invite);
        }
        else if (invite.ExpiresAt > now && invite.CreatedAt > now - AskAgainAfter) return null;   // just asked: no second card
        invite.CreatedAt = now;
        invite.ExpiresAt = now + SocialPartyRules.InviteLasts;
        told.Invited.Add(toUserId);
        return null;
    });

    /// <summary>Joins the party of whoever sent the invite, leaving the caller's own.</summary>
    public Task<SocialAnswer> JoinAsync(Guid realm, string userId, Guid inviteId) => ChangeAsync(realm, userId, async told =>
    {
        var now = Now;
        var invite = await _context.SocialPartyInvites.FirstOrDefaultAsync(i => i.Id == inviteId && i.GameInstanceId == realm && i.ToUserId == userId);
        if (invite == null || invite.ExpiresAt <= now) return "That invite is over.";
        string from = invite.FromUserId;
        if (!(await FriendsSinceAsync(userId)).ContainsKey(from) || (await BlockedWithAsync(userId)).Contains(from) || !await PlaysAsync(realm, from))
            return "That invite is over.";

        // Whoever left the realm without a word here still has a row: it goes now, or they would come back as a fifth.
        await LeaveCoreAsync(_context, realm, from, told, leaves: false);
        var theirs = await PartyOfAsync(realm, from);
        if (theirs?.Members.Any(m => m.UserId == userId) == true)
        {
            _context.SocialPartyInvites.Remove(invite);
            return null;
        }
        // The same words as any other end, before what a party can say for itself, and the invite goes: a block is not told.
        var blocked = await BlockedWithAsync(userId);
        if (theirs?.Members.Any(m => blocked.Contains(m.UserId)) == true)
        {
            _context.SocialPartyInvites.Remove(invite);
            await _context.SaveChangesAsync();
            return "That invite is over.";
        }
        if (theirs != null && theirs.LeaderId != from) return "They no longer lead their party.";
        if (theirs?.Members.Count >= SocialPartyRules.MostMembers) return "Their party is full.";

        await LeaveCoreAsync(realm, userId, told);
        await DropSentAsync(realm, userId, told);
        if (theirs == null)
        {
            theirs = new SocialParty { GameInstanceId = realm, LeaderId = from, CreatedAt = now };
            theirs.Members.Add(new SocialPartyMember { GameInstanceId = realm, UserId = from, PartyId = theirs.Id, JoinedAt = now });
            _context.SocialParties.Add(theirs);
        }
        _context.SocialPartyMembers.Add(new SocialPartyMember { GameInstanceId = realm, UserId = userId, PartyId = theirs.Id, JoinedAt = now });
        _context.SocialPartyInvites.Remove(invite);
        told.Changed.UnionWith(theirs.Members.Select(m => m.UserId));
        _log.Log("PARTY-JOIN", $"realm={realm} party={theirs.Id} user={userId} from={from}");
        return null;
    });

    /// <summary>Says no to an invite, or takes back one's own: either way it is gone.</summary>
    public Task<SocialAnswer> DropInviteAsync(Guid realm, string userId, Guid inviteId) => ChangeAsync(realm, userId, async told =>
    {
        var invite = await _context.SocialPartyInvites.FirstOrDefaultAsync(i =>
            i.Id == inviteId && i.GameInstanceId == realm && (i.ToUserId == userId || i.FromUserId == userId));
        if (invite == null) return null;   // gone already, which is what was asked
        _context.SocialPartyInvites.Remove(invite);
        told.Changed.Add(invite.ToUserId == userId ? invite.FromUserId : invite.ToUserId);
        return null;
    });

    public Task<SocialAnswer> LeaveAsync(Guid realm, string userId) => ChangeAsync(realm, userId, async told =>
    {
        await LeaveCoreAsync(realm, userId, told);
        return null;
    });

    public Task<SocialAnswer> RemoveAsync(Guid realm, string userId, string memberId) => ChangeAsync(realm, userId, async told =>
    {
        if (await WhyNotLeadsAsync(realm, userId, memberId) is { } why) return why;
        await LeaveCoreAsync(realm, memberId, told);
        return null;
    });

    public Task<SocialAnswer> MakeLeaderAsync(Guid realm, string userId, string memberId) => ChangeAsync(realm, userId, async told =>
    {
        if (await WhyNotLeadsAsync(realm, userId, memberId) is { } why) return why;
        var party = (await PartyOfAsync(realm, userId))!;
        await LeadAsync(party, memberId);
        _rooms?.TakeBack(party.Id);
        await DropSentAsync(realm, userId, told);
        told.Changed.UnionWith(party.Members.Select(m => m.UserId));
        _log.Log("PARTY-LEAD", $"realm={realm} party={party.Id} from={userId} to={memberId}");
        return null;
    });

    /// <summary>LEAD THIS: a member takes the party to its next fight. Only that: who is in the party, and who leads it for good, stay the leader's to say.</summary>
    public Task<SocialAnswer> LendAsync(Guid realm, string userId, string memberId) => ChangeAsync(realm, userId, async told =>
    {
        if (_rooms == null || !_together) return CoopService.ClosedNow;
        if (await WhyNotLeadsAsync(realm, userId, memberId) is { } why) return why;
        var party = (await PartyOfAsync(realm, userId))!;
        _rooms.Lend(party, memberId, Now);
        told.Changed.UnionWith(party.Members.Select(m => m.UserId));
        _log.Log("PARTY-LEND", $"realm={realm} party={party.Id} from={userId} to={memberId}");
        return null;
    });

    /// <summary>A lent lead goes back early: whoever holds it gives it back, or its leader takes it. A lobby open under it closes.</summary>
    public Task<SocialAnswer> TakeBackAsync(Guid realm, string userId) => ChangeAsync(realm, userId, async told =>
    {
        var party = await PartyOfAsync(realm, userId);
        if (party == null || _rooms == null || (userId != party.LeaderId && userId != _rooms.FightLeaderOf(party))) return "Only the party's leader can do that.";
        if (_rooms.TakeBack(party.Id)) told.Changed.UnionWith(party.Members.Select(m => m.UserId));
        return null;
    });

    private async Task<string?> WhyNotLeadsAsync(Guid realm, string userId, string memberId)
    {
        var party = await PartyOfAsync(realm, userId);
        if (party == null || party.LeaderId != userId) return "Only the party's leader can do that.";
        return memberId == userId || party.Members.All(m => m.UserId != memberId) ? "They are not in your party." : null;
    }

    /// <summary>
    /// Whoever blocked another leaves any party the two share, in every realm: the one who blocked, or a block would be a way to throw
    /// someone out. Their invites to each other go too. Called once the block is saved, and safe to call again.
    /// <para>Every realm both are in is looked at in its own turn, sharing a party or not: a join that did not see the block yet may be
    /// about to be kept. One realm that fails does not keep the others from being done. <paramref name="again"/>, for a block that stood
    /// already, looks only where the two still share something, so repeating it holds no realm for nothing.</para>
    /// </summary>
    public async Task BlockedAsync(string blocker, string blocked, bool again = false)
    {
        var realms = await (again ? RealmsShared(blocker, blocked) : RealmsOf(blocker).Intersect(RealmsOf(blocked))).ToListAsync();
        foreach (var realm in realms.OrderBy(r => r))
            try
            {
                await KeepAsync(realm, async told =>
                {
                    var invites = await _context.SocialPartyInvites.Where(i => i.GameInstanceId == realm
                        && ((i.FromUserId == blocker && i.ToUserId == blocked) || (i.FromUserId == blocked && i.ToUserId == blocker))).ToListAsync();
                    _context.SocialPartyInvites.RemoveRange(invites);
                    if (invites.Count > 0) told.Changed.UnionWith(new[] { blocker, blocked });
                    var mine = await _context.SocialPartyMembers.AsNoTracking().FirstOrDefaultAsync(m => m.GameInstanceId == realm && m.UserId == blocker);
                    if (mine != null && await _context.SocialPartyMembers.AnyAsync(m => m.PartyId == mine.PartyId && m.UserId == blocked))
                        await LeaveCoreAsync(realm, blocker, told);
                    return null;
                });
            }
            catch (Exception e)
            {
                _context.ChangeTracker.Clear();
                _logger.LogError(e, "Realm {Realm}: a block did not take its maker out of the party. Blocking again does it.", realm);
            }
    }

    /// <summary>The realms two players are in one party in, or have an invite between them in.</summary>
    private IQueryable<Guid> RealmsShared(string a, string b) =>
        _context.SocialPartyMembers.Where(m => m.UserId == a && _context.SocialPartyMembers.Any(o => o.PartyId == m.PartyId && o.UserId == b)).Select(m => m.GameInstanceId)
            .Union(_context.SocialPartyInvites.Where(i => (i.FromUserId == a && i.ToUserId == b) || (i.FromUserId == b && i.ToUserId == a)).Select(i => i.GameInstanceId));

    /// <summary>The realms a player has a save, a party or an invite in.</summary>
    private IQueryable<Guid> RealmsOf(string userId) =>
        _context.PlayerGameData.Where(p => p.UserId == userId).Select(p => p.GameInstanceId)
            .Union(_context.SocialPartyMembers.Where(m => m.UserId == userId).Select(m => m.GameInstanceId))
            .Union(_context.SocialPartyInvites.Where(i => i.FromUserId == userId || i.ToUserId == userId).Select(i => i.GameInstanceId));

    /// <summary>A player leaves the realm, inside its lock: their party goes on without them, and their invites go. Returns whom to tell.</summary>
    public static async Task<HashSet<string>> DepartAsync(ApplicationDbContext context, Guid realm, string userId)
    {
        var told = new Told();
        context.SocialPartyInvites.RemoveRange(await context.SocialPartyInvites
            .Where(i => i.GameInstanceId == realm && (i.FromUserId == userId || i.ToUserId == userId)).ToListAsync());
        await LeaveCoreAsync(context, realm, userId, told);
        await context.SaveChangesAsync();
        told.Changed.Remove(userId);
        return told.Changed;
    }

    // -----------------------------------------------------------------
    // Finding friends
    // -----------------------------------------------------------------

    // No 0, O, 1, I or L: codes are read out and typed.
    private const string CodeLetters = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";
    private const int MostFound = 8, MostPeople = 100, LongestText = 64;

    /// <summary>The caller's friend code, made the first time it is asked for.</summary>
    public async Task<string> CodeAsync(string userId)
    {
        for (int tries = 0; ; tries++)
        {
            var mine = await _context.FriendCodes.AsNoTracking().Where(c => c.UserId == userId).Select(c => c.Code).FirstOrDefaultAsync();
            if (mine != null) return mine;
            var made = new FriendCode { UserId = userId, Code = RandomNumberGenerator.GetString(CodeLetters, SocialPartyRules.CodeLength), CreatedAt = Now };
            _context.FriendCodes.Add(made);
            try
            {
                await _context.SaveChangesAsync();
                return made.Code;
            }
            catch (DbUpdateException) when (tries < 3)
            {
                // Two looks at once, or the code was somebody's: look again.
                _context.Entry(made).State = EntityState.Detached;
            }
        }
    }

    /// <summary>
    /// The players of this realm the caller has no tie with yet, so a friend can be asked without typing (a controller has no keys). Names
    /// only, as the co-op list shows them: who is online is for friends. Null when the caller doesn't play here.
    /// </summary>
    public async Task<List<SocialFoundDto>?> PeopleAsync(Guid realm, string userId)
    {
        if (!await PlaysAsync(realm, userId)) return null;
        var blocked = (await BlockedWithAsync(userId)).ToList();
        // Whoever said no stays away as long as a waiting ask would, or their coming back would tell of the no.
        var declinedSince = Now - Controllers.FriendshipController.AskAgainAfter;
        var people = await _context.Users.AsNoTracking()
            .Where(u => u.Id != userId && !blocked.Contains(u.Id) && _context.PlayerGameData.Any(p => p.GameInstanceId == realm && p.UserId == u.Id))
            .Where(u => !_context.Friendships.Any(f =>
                (f.RequesterId == userId && f.AddresseeId == u.Id && (f.Status != FriendshipStatus.Declined || f.UpdatedAt > declinedSince))
                || (f.AddresseeId == userId && f.RequesterId == u.Id && f.Status != FriendshipStatus.Declined)))
            .Select(u => new { u.Id, Name = u.DisplayName == null || u.DisplayName.Trim() == "" ? u.UserName : u.DisplayName })
            .OrderBy(u => u.Name!.ToLower()).ThenBy(u => u.Id).Take(MostPeople).ToListAsync();
        return people.Select(u => new SocialFoundDto(u.Id, (u.Name ?? "").Trim())).ToList();
    }

    /// <summary>
    /// Whoever a typed text could mean: the owner of a friend code, or players with that name in the realms the caller shares with them,
    /// where names are on view already. Nobody blocked either way. An empty list says no more than that nobody was found.
    /// </summary>
    public async Task<List<SocialFoundDto>> FindAsync(string userId, string? text)
    {
        text = text?.Trim() ?? "";
        if (text.Length < SocialPartyRules.ShortestName || text.Length > LongestText) return new();
        var blocked = await BlockedWithAsync(userId);
        string code = text.Replace("-", "").Replace(" ", "").ToUpperInvariant();
        var byCode = await _context.FriendCodes.AsNoTracking().Where(c => c.Code == code && c.UserId != userId).Select(c => c.UserId).FirstOrDefaultAsync();
        if (byCode != null && !blocked.Contains(byCode)) return new() { new SocialFoundDto(byCode, (await NamesAsync(new[] { byCode }))[byCode]) };

        string name = text.ToLowerInvariant();
        var myRealms = _context.PlayerGameData.Where(p => p.UserId == userId && p.GameInstance.DeletedAt == null).Select(p => p.GameInstanceId);
        var hidden = blocked.ToList();
        var found = await _context.Users.AsNoTracking()
            .Where(u => u.Id != userId && !hidden.Contains(u.Id) && _context.PlayerGameData.Any(p => p.UserId == u.Id && myRealms.Contains(p.GameInstanceId)))
            .Select(u => new { u.Id, Name = u.DisplayName == null || u.DisplayName.Trim() == "" ? u.UserName : u.DisplayName })
            .Where(u => u.Name != null && u.Name.ToLower().StartsWith(name))
            .OrderBy(u => u.Name!.Length).ThenBy(u => u.Name).ThenBy(u => u.Id).Take(MostFound).ToListAsync();
        return found.Select(u => new SocialFoundDto(u.Id, u.Name!.Trim())).ToList();
    }

    // -----------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------

    /// <summary>Whom to tell once a change is kept.</summary>
    private sealed class Told
    {
        public HashSet<string> Changed { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Invited { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>One change in the realm's turn: made and saved whole, or refused with nothing written. Then everyone it touches is told.</summary>
    private async Task<SocialAnswer> ChangeAsync(Guid realm, string userId, Func<Told, Task<string?>> change)
    {
        if (!await PlaysAsync(realm, userId)) return new(null, "You don't play in this realm.");
        if (await KeepAsync(realm, change, but: userId) is { } why) return new(null, why);   // they have the answer, so they are not told
        return new(await StateAsync(realm, userId));
    }

    private async Task<string?> KeepAsync(Guid realm, Func<Told, Task<string?>> change, string? but = null)
    {
        var (why, told) = await RealmLock.QueueAsync(_context, realm, async () =>
        {
            var told = new Told();   // made here, for the work may be run again
            var why = await change(told);
            if (why == null) await _context.SaveChangesAsync();
            return (why, told);
        });
        if (why != null)
        {
            _context.ChangeTracker.Clear();   // nothing half done may be saved by what follows
            return why;
        }
        if (but != null) told.Changed.Remove(but);
        foreach (var id in told.Invited) await PushAsync(_hub, _logger, id, Invited, realm);
        foreach (var id in told.Changed.Except(told.Invited)) await PushAsync(_hub, _logger, id, Changed, realm);
        return null;
    }

    /// <summary>Tells a player to look again. It carries the realm only: what they may see is read by their own request.</summary>
    internal static async Task PushAsync(IHubContext<GameHub> hub, ILogger? logger, string userId, string method, Guid realm)
    {
        try { await hub.Clients.User(userId).SendAsync(method, realm); }
        catch (Exception e) { logger?.LogWarning(e, "Party push {Method} failed.", method); }
    }

    private async Task LeaveCoreAsync(Guid realm, string userId, Told told)
    {
        // A loan ends with either of its two, or it would stand again if they came back.
        if (_rooms != null && await PartyOfAsync(realm, userId) is { } party && (userId == party.LeaderId || userId == _rooms.FightLeaderOf(party))) _rooms.TakeBack(party.Id);
        await LeaveCoreAsync(_context, realm, userId, told);
    }

    /// <summary>
    /// Takes a player out, and whoever no longer plays here: the longest-standing of the rest leads after a leader, and a party of one is
    /// none. With <paramref name="leaves"/> false the player stays and only the others are cleared.
    /// </summary>
    private static async Task LeaveCoreAsync(ApplicationDbContext context, Guid realm, string userId, Told told, bool leaves = true)
    {
        var row = await context.SocialPartyMembers.FirstOrDefaultAsync(m => m.GameInstanceId == realm && m.UserId == userId);
        if (row == null) return;
        var party = await context.SocialParties.Include(p => p.Members).FirstAsync(p => p.Id == row.PartyId);
        told.Changed.UnionWith(party.Members.Select(m => m.UserId));
        var players = await PlayersAmongAsync(context, realm, party.Members.Select(m => m.UserId).ToList());
        var rest = party.Members.Where(m => (!leaves || m.UserId != userId) && players.Contains(m.UserId)).OrderBy(m => m.JoinedAt).ThenBy(m => m.UserId, StringComparer.Ordinal).ToList();
        context.SocialPartyMembers.RemoveRange(party.Members.Except(rest).ToList());
        if (rest.Count < 2)
        {
            context.SocialPartyMembers.RemoveRange(rest);
            context.SocialParties.Remove(party);
        }
        else if (rest.All(m => m.UserId != party.LeaderId)) party.LeaderId = rest[0].UserId;
        // Saved here: the same player's new row, in a join, has this one's key.
        await context.SaveChangesAsync();
    }

    private async Task LeadAsync(SocialParty party, string userId)
    {
        var row = await _context.SocialParties.FirstAsync(p => p.Id == party.Id);
        row.LeaderId = userId;
    }

    /// <summary>The invites of someone who does not lead: nobody could join by them.</summary>
    private async Task DropSentAsync(Guid realm, string userId, Told told)
    {
        var sent = await _context.SocialPartyInvites.Where(i => i.GameInstanceId == realm && i.FromUserId == userId).ToListAsync();
        _context.SocialPartyInvites.RemoveRange(sent);
        told.Changed.UnionWith(sent.Select(i => i.ToUserId));
    }

    /// <summary>
    /// The party a player is in, with only the members who still play in the realm; null when fewer than two do. If its leader has gone,
    /// the longest-standing member is read as leading.
    /// </summary>
    internal static async Task<SocialParty?> PartyOfAsync(ApplicationDbContext context, Guid realm, string userId)
    {
        var party = await context.SocialParties.AsNoTracking().Include(p => p.Members)
            .FirstOrDefaultAsync(p => p.GameInstanceId == realm && p.Members.Any(m => m.UserId == userId));
        if (party == null) return null;
        var players = await PlayersAmongAsync(context, realm, party.Members.Select(m => m.UserId).ToList());
        party.Members.RemoveAll(m => !players.Contains(m.UserId));
        if (party.Members.Count < 2 || party.Members.All(m => m.UserId != userId)) return null;
        if (party.Members.All(m => m.UserId != party.LeaderId))
            party.LeaderId = party.Members.OrderBy(m => m.JoinedAt).ThenBy(m => m.UserId, StringComparer.Ordinal).First().UserId;
        return party;
    }

    private Task<SocialParty?> PartyOfAsync(Guid realm, string userId) => PartyOfAsync(_context, realm, userId);

    private static IEnumerable<SocialPartyMember> InOrder(SocialParty party) =>
        party.Members.OrderByDescending(m => m.UserId == party.LeaderId).ThenBy(m => m.JoinedAt).ThenBy(m => m.UserId, StringComparer.Ordinal);

    private Task<List<string>> PlayersAmongAsync(Guid realm, List<string> userIds) => PlayersAmongAsync(_context, realm, userIds);

    private static Task<List<string>> PlayersAmongAsync(ApplicationDbContext context, Guid realm, List<string> userIds) =>
        context.PlayerGameData.AsNoTracking()
            .Where(p => p.GameInstanceId == realm && p.GameInstance.DeletedAt == null && userIds.Contains(p.UserId))
            .Select(p => p.UserId).Distinct().ToListAsync();

    private async Task<bool> PlaysAsync(Guid realm, string userId) => (await PlayersAmongAsync(realm, new List<string> { userId })).Count > 0;

    private async Task<Dictionary<string, DateTime>> FriendsSinceAsync(string userId) =>
        (await _context.Friendships.AsNoTracking()
            .Where(f => f.Status == FriendshipStatus.Accepted && (f.RequesterId == userId || f.AddresseeId == userId))
            .Select(f => new { Id = f.RequesterId == userId ? f.AddresseeId : f.RequesterId, f.UpdatedAt }).ToListAsync())
        .GroupBy(f => f.Id).ToDictionary(g => g.Key, g => g.Min(f => f.UpdatedAt), StringComparer.Ordinal);

    private async Task<HashSet<string>> BlockedWithAsync(string userId) =>
        (await _context.UserBlocks.AsNoTracking().Where(b => b.BlockerId == userId || b.BlockedUserId == userId)
            .Select(b => b.BlockerId == userId ? b.BlockedUserId : b.BlockerId).ToListAsync()).ToHashSet(StringComparer.Ordinal);

    private async Task<Dictionary<string, string>> NamesAsync(IEnumerable<string> userIds)
    {
        var ids = userIds.Distinct(StringComparer.Ordinal).ToList();
        var known = await PlayerNames.OfAsync(_context, ids);
        return ids.ToDictionary(id => id, id => known.GetValueOrDefault(id) ?? "A player", StringComparer.Ordinal);
    }
}
