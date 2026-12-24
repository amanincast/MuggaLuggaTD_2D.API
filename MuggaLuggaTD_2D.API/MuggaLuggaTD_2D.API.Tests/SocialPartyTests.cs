using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Controllers;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// Parties of players (design party §4, Unity repo): friends are asked in, being in it is the permission after that, the lead passes on,
/// a block takes out whoever blocked, and nobody is ever in two.
/// </summary>
public class SocialPartyTests : IDisposable
{
    private const string Ann = "user-ann", Bo = "user-bo", Cy = "user-cy", Di = "user-di", Ed = "user-ed";
    private static readonly string[] All = { Ann, Bo, Cy, Di, Ed };

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeHubContext _hub = new();
    private readonly RealmPresence _presence = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc));
    private Guid _realm;

    public void Dispose() => _db.Dispose();

    private SocialPartyService On(ApplicationDbContext db) =>
        new(db, _hub, _presence, new FakeSessionLog(), NullLogger<SocialPartyService>.Instance, _clock);

    private SocialPartyService Parties => On(_db);

    /// <summary>Five players of one realm; Ann is everyone's friend, and nobody else is anyone's.</summary>
    private static async Task<Guid> SeedAsync(ApplicationDbContext db)
    {
        var realm = (await db.AddInstanceAsync()).Id;
        foreach (var id in All) db.Users.Add(new ApplicationUser { Id = id, UserName = id, DisplayName = id[5..] });
        await db.SaveChangesAsync();
        foreach (var id in All) await db.AddPlayerSaveAsync(realm, id, "{}");
        foreach (var id in All.Skip(1)) db.Friendships.Add(new Friendship { RequesterId = Ann, AddresseeId = id, Status = FriendshipStatus.Accepted });
        await db.SaveChangesAsync();
        return realm;
    }

    private async Task BefriendAsync(string a, string b)
    {
        _db.Friendships.Add(new Friendship { RequesterId = a, AddresseeId = b, Status = FriendshipStatus.Accepted });
        await _db.SaveChangesAsync();
    }

    private async Task<Guid> InviteAsync(string from, string to)
    {
        var answer = await Parties.InviteAsync(_realm, from, to);
        Assert.Null(answer.Why);
        return answer.State!.FromYou.Single(i => i.ToUserId == to).Id;
    }

    private async Task<SocialPartyDto> JoinAsync(string from, string to)
    {
        var answer = await Parties.JoinAsync(_realm, to, await InviteAsync(from, to));
        Assert.Null(answer.Why);
        _clock.Advance(TimeSpan.FromMinutes(1));   // so who has stood longest is plain
        return answer.State!.Party!;
    }

    private async Task<string[]> MembersAsync(string of) =>
        (await Parties.StateAsync(_realm, of))!.Party?.Members.Select(m => m.UserId).ToArray() ?? Array.Empty<string>();

    [Theory]
    [InlineData(1, new[] { 4 })]
    [InlineData(2, new[] { 2, 2 })]
    [InlineData(3, new[] { 2, 1, 1 })]
    [InlineData(4, new[] { 1, 1, 1, 1 })]
    public void HeroesFor_IsAlwaysFourInAll(int players, int[] each)
    {
        Assert.Equal(each, Enumerable.Range(0, players).Select(seat => SocialPartyRules.HeroesFor(players, seat)));
        Assert.Equal(0, SocialPartyRules.HeroesFor(players, players));
        Assert.Equal(0, SocialPartyRules.HeroesFor(players, -1));
    }

    [Fact]
    public void HeroesFor_NoSuchParty_IsNone()
    {
        Assert.Equal(0, SocialPartyRules.HeroesFor(0, 0));
        Assert.Equal(0, SocialPartyRules.HeroesFor(5, 0));
    }

    [Fact]
    public async Task AParty_IsMadeWhenSomeoneJoins_WithTheInviterLeading()
    {
        _realm = await SeedAsync(_db);
        await InviteAsync(Ann, Bo);
        Assert.Empty(await _db.SocialParties.ToListAsync());                 // an invite alone makes none
        var waiting = Assert.Single((await Parties.StateAsync(_realm, Bo))!.ForYou);
        Assert.Equal((Ann, "ann", 1), (waiting.FromUserId, waiting.FromName, waiting.Members));
        Assert.Contains(_hub.Sent, s => s.Group == Bo && s.Method == SocialPartyService.Invited);

        var party = await JoinAsync(Ann, Bo);
        Assert.Equal(Ann, party.LeaderId);
        Assert.Equal(new[] { Ann, Bo }, party.Members.Select(m => m.UserId));
        Assert.Empty((await Parties.StateAsync(_realm, Bo))!.ForYou);
        Assert.Contains(_hub.Sent, s => s.Group == Ann && s.Method == SocialPartyService.Changed);
    }

    [Fact]
    public async Task OnlyTheLeadersFriends_InTheRealm_AreAsked_AndOnlyByTheLeader()
    {
        _realm = await SeedAsync(_db);
        Assert.NotNull((await Parties.InviteAsync(_realm, Bo, Cy)).Why);     // no friends
        Assert.NotNull((await Parties.InviteAsync(_realm, Ann, Ann)).Why);
        await BefriendAsync(Bo, Cy);
        await JoinAsync(Ann, Bo);
        Assert.NotNull((await Parties.InviteAsync(_realm, Bo, Cy)).Why);     // a friend, but Ann leads
        Assert.NotNull((await Parties.InviteAsync(_realm, Ann, Bo)).Why);    // in it already

        _db.Users.Add(new ApplicationUser { Id = "user-far", UserName = "far" });
        await BefriendAsync(Ann, "user-far");
        Assert.NotNull((await Parties.InviteAsync(_realm, Ann, "user-far")).Why);
        Assert.Null((await Parties.InviteAsync(_realm, "user-far", Ann)).State);
    }

    [Fact]
    public async Task AFifth_IsRefused()
    {
        _realm = await SeedAsync(_db);
        var late = await InviteAsync(Ann, Ed);
        foreach (var id in new[] { Bo, Cy, Di }) await JoinAsync(Ann, id);
        Assert.NotNull((await Parties.JoinAsync(_realm, Ed, late)).Why);
        Assert.Equal(4, (await MembersAsync(Ann)).Length);
        Assert.Empty(await MembersAsync(Ed));
    }

    [Fact]
    public async Task AnInvite_IsOverAfterTenMinutes_AndAskingAgainStartsItOver()
    {
        _realm = await SeedAsync(_db);
        var invite = await InviteAsync(Ann, Bo);
        _clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(invite, await InviteAsync(Ann, Bo));                    // the same one, not a second card
        _clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Single((await Parties.StateAsync(_realm, Bo))!.ForYou);
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty((await Parties.StateAsync(_realm, Bo))!.ForYou);
        Assert.NotNull((await Parties.JoinAsync(_realm, Bo, invite)).Why);
    }

    [Fact]
    public async Task OnlyWhoeverWasAsked_CanJoin_AndEitherSideCanDropIt()
    {
        _realm = await SeedAsync(_db);
        var invite = await InviteAsync(Ann, Bo);
        Assert.NotNull((await Parties.JoinAsync(_realm, Cy, invite)).Why);
        await Parties.DropInviteAsync(_realm, Cy, invite);                   // not theirs to drop
        Assert.Single((await Parties.StateAsync(_realm, Bo))!.ForYou);
        await Parties.DropInviteAsync(_realm, Bo, invite);
        Assert.Empty(await _db.SocialPartyInvites.ToListAsync());
        await Parties.DropInviteAsync(_realm, Ann, await InviteAsync(Ann, Bo));
        Assert.Empty(await _db.SocialPartyInvites.ToListAsync());
    }

    [Fact]
    public async Task JoiningAnother_LeavesYourOwn()
    {
        _realm = await SeedAsync(_db);
        await BefriendAsync(Cy, Di);
        await JoinAsync(Ann, Bo);
        await JoinAsync(Ann, Di);
        var party = await JoinAsync(Cy, Di);
        Assert.Equal(new[] { Cy, Di }, party.Members.Select(m => m.UserId));
        Assert.Equal(new[] { Ann, Bo }, await MembersAsync(Ann));
    }

    [Fact]
    public async Task TheLeadPassesToWhoeverHasStoodLongest_AndOneAloneIsNoParty()
    {
        _realm = await SeedAsync(_db);
        await JoinAsync(Ann, Cy);
        await JoinAsync(Ann, Bo);
        await Parties.LeaveAsync(_realm, Ann);
        var party = (await Parties.StateAsync(_realm, Bo))!.Party!;
        Assert.Equal(Cy, party.LeaderId);                                    // no friend of Bo's, and the party stands
        Assert.Null(party.Members.Single(m => m.UserId == Cy).FriendsSince);
        await Parties.LeaveAsync(_realm, Bo);
        Assert.Empty(await MembersAsync(Cy));
        Assert.Empty(await _db.SocialParties.ToListAsync());
        Assert.Empty(await _db.SocialPartyMembers.ToListAsync());
    }

    [Fact]
    public async Task OnlyTheLeader_RemovesAndHandsOn()
    {
        _realm = await SeedAsync(_db);
        await JoinAsync(Ann, Bo);
        await JoinAsync(Ann, Cy);
        Assert.NotNull((await Parties.RemoveAsync(_realm, Bo, Cy)).Why);
        Assert.NotNull((await Parties.MakeLeaderAsync(_realm, Bo, Bo)).Why);
        Assert.NotNull((await Parties.MakeLeaderAsync(_realm, Ann, Di)).Why);
        Assert.Equal(Bo, (await Parties.MakeLeaderAsync(_realm, Ann, Bo)).State!.Party!.LeaderId);
        Assert.NotNull((await Parties.RemoveAsync(_realm, Ann, Cy)).Why);
        await Parties.RemoveAsync(_realm, Bo, Cy);
        Assert.Equal(new[] { Bo, Ann }, await MembersAsync(Ann));
    }

    [Fact]
    public async Task ABlock_TakesOutWhoeverBlocked()
    {
        _realm = await SeedAsync(_db);
        await JoinAsync(Ann, Bo);
        await JoinAsync(Ann, Cy);
        _db.UserBlocks.Add(new UserBlock { BlockerId = Cy, BlockedUserId = Bo });
        await _db.SaveChangesAsync();
        await Parties.BlockedAsync(Cy, Bo);
        Assert.Equal(new[] { Ann, Bo }, await MembersAsync(Ann));
        // Nor back in while the block stands, though Ann is a friend of both.
        Assert.NotNull((await Parties.JoinAsync(_realm, Cy, await InviteAsync(Ann, Cy))).Why);
        Assert.Empty((await Parties.StateAsync(_realm, Cy))!.ForYou);        // over, as it said
    }

    [Fact]
    public async Task ABlockInAFullParty_SaysTheSameAsAnyInviteThatIsOver()
    {
        _realm = await SeedAsync(_db);
        var asked = await InviteAsync(Ann, Ed);
        foreach (var id in new[] { Bo, Cy, Di }) await JoinAsync(Ann, id);
        _db.UserBlocks.Add(new UserBlock { BlockerId = Bo, BlockedUserId = Ed });
        await _db.SaveChangesAsync();
        Assert.Equal("That invite is over.", (await Parties.JoinAsync(_realm, Ed, asked)).Why);
    }

    [Fact]
    public async Task ABlockSaidAgain_LooksOnlyWhereTheTwoShareSomething()
    {
        _realm = await SeedAsync(_db);
        await JoinAsync(Ann, Bo);
        await JoinAsync(Ann, Cy);
        _db.UserBlocks.Add(new UserBlock { BlockerId = Cy, BlockedUserId = Bo });
        await _db.SaveChangesAsync();
        await Parties.BlockedAsync(Cy, Bo, again: true);
        Assert.Equal(new[] { Ann, Bo }, await MembersAsync(Ann));
        await InviteAsync(Ann, Cy);
        await Parties.BlockedAsync(Cy, Ann, again: true);
        Assert.Empty((await Parties.StateAsync(_realm, Cy))!.ForYou);
    }

    [Fact]
    public async Task LeavingTheRealm_LeavesTheParty()
    {
        _realm = await SeedAsync(_db);
        await JoinAsync(Ann, Bo);
        await JoinAsync(Ann, Cy);
        await InviteAsync(Ann, Di);
        var leaving = new RealmDepartureService(_db, new FakeSessionLog(), null, _hub);
        Assert.Equal(RealmLeaveOutcome.Left, await leaving.LeaveAsync(_realm, Ann));
        Assert.Equal(new[] { Bo, Cy }, await MembersAsync(Bo));
        Assert.Empty(await _db.SocialPartyInvites.ToListAsync());
    }

    [Fact]
    public async Task SomeoneAnOlderServerLetGo_IsNotCounted_AndMayJoinAgain()
    {
        _realm = await SeedAsync(_db);
        await JoinAsync(Ann, Bo);
        await JoinAsync(Ann, Cy);
        _db.PlayerGameData.Remove(await _db.PlayerGameData.SingleAsync(p => p.UserId == Ann));   // and no word to the party
        await _db.SaveChangesAsync();
        var party = (await Parties.StateAsync(_realm, Bo))!.Party!;
        Assert.Equal(Bo, party.LeaderId);
        Assert.Equal(new[] { Bo, Cy }, party.Members.Select(m => m.UserId));

        await _db.AddPlayerSaveAsync(_realm, Ann, "{}");
        await JoinAsync(Ann, Di);
        Assert.Contains(Di, await MembersAsync(Ann));
    }

    [Fact]
    public async Task LeavingAndComingBack_NeverMakesAFifth()
    {
        _realm = await SeedAsync(_db);
        foreach (var id in new[] { Bo, Cy, Di }) await JoinAsync(Ann, id);
        _db.PlayerGameData.Remove(await _db.PlayerGameData.SingleAsync(p => p.UserId == Bo));
        await _db.SaveChangesAsync();
        await JoinAsync(Ann, Ed);
        await _db.AddPlayerSaveAsync(_realm, Bo, "{}");
        Assert.Equal(new[] { Ann, Cy, Di, Ed }, await MembersAsync(Ann));
        Assert.Empty(await MembersAsync(Bo));
    }

    [Fact]
    public async Task InvitesEnd_WhenTheirSenderNoLongerLeads()
    {
        _realm = await SeedAsync(_db);
        await BefriendAsync(Bo, Cy);
        await InviteAsync(Bo, Cy);
        await JoinAsync(Ann, Bo);
        Assert.Empty((await Parties.StateAsync(_realm, Cy))!.ForYou);
        await InviteAsync(Ann, Di);
        Assert.Null((await Parties.MakeLeaderAsync(_realm, Ann, Bo)).Why);
        Assert.Empty((await Parties.StateAsync(_realm, Di))!.ForYou);
    }

    [Fact]
    public async Task ABlock_CountsInEveryRealm_AndCanBeRepeated()
    {
        var other = _realm = await SeedAsync(_db);
        await JoinAsync(Ann, Bo);
        var second = (await _db.AddInstanceAsync("owner-second")).Id;
        foreach (var id in new[] { Ann, Bo }) await _db.AddPlayerSaveAsync(second, id, "{}");
        _realm = second;
        await JoinAsync(Ann, Bo);
        _db.UserBlocks.Add(new UserBlock { BlockerId = Bo, BlockedUserId = Ann });
        await _db.SaveChangesAsync();
        _presence.Joined("c1", second, Bo, "bo", "Test Realm");
        Assert.False((await Parties.StateAsync(second, Ann))!.Party!.Members.Single(m => m.UserId == Bo).Online);   // before it is worked through
        await Parties.BlockedAsync(Bo, Ann);
        await Parties.BlockedAsync(Bo, Ann);
        Assert.Empty(await _db.SocialPartyMembers.Where(m => m.GameInstanceId == other || m.GameInstanceId == second).ToListAsync());
    }

    [Fact]
    public async Task OnlySoManyInvites_WaitAtOnce()
    {
        _realm = await SeedAsync(_db);
        for (int i = 0; i <= SocialPartyRules.MostInvites; i++)
        {
            string id = $"user-n{i}";
            _db.Users.Add(new ApplicationUser { Id = id, UserName = id });
            await _db.SaveChangesAsync();
            await _db.AddPlayerSaveAsync(_realm, id, "{}");
            await BefriendAsync(Ann, id);
            Assert.Equal(i == SocialPartyRules.MostInvites, (await Parties.InviteAsync(_realm, Ann, id)).Why != null);
        }
    }

    [PostgresFact]
    public async Task ABlockDuringAJoin_WaitsForIt_AndStillCounts()
    {
        var (scratch, invites) = await CrowdAsync(Bo, Cy);
        await using var _ = scratch;
        await using (var db = scratch.Context()) Assert.Null((await On(db).JoinAsync(_realm, Cy, invites[Cy])).Why);
        var joined = new TaskCompletionSource();
        var go = new TaskCompletionSource();
        await using var joining = scratch.Context();
        var join = RealmLock.QueueAsync(joining, _realm, async () =>
        {
            var answer = await On(joining).JoinAsync(_realm, Bo, invites[Bo]);
            joined.SetResult();
            await go.Task;   // made, and not kept yet
            return answer;
        });
        await joined.Task;
        await using var blocking = scratch.Context();
        blocking.UserBlocks.Add(new UserBlock { BlockerId = Cy, BlockedUserId = Bo });
        await blocking.SaveChangesAsync();
        var block = On(blocking).BlockedAsync(Cy, Bo);
        await Task.Delay(200);
        go.SetResult();
        Assert.Null((await join).Why);
        await block;
        await using var after = scratch.Context();
        Assert.Equal(new[] { Ann, Bo }, await after.SocialPartyMembers.OrderBy(m => m.UserId).Select(m => m.UserId).ToArrayAsync());
    }

    [Fact]
    public async Task Friends_SayWhereTheyAre_AndOnlyFriendsAreListed()
    {
        _realm = await SeedAsync(_db);
        _presence.Joined("c1", _realm, Bo, "bo", "Test Realm");
        _presence.At("c1", PlayerPlaces.Walk);
        _presence.At("c1", "r12");                                          // not a kind of screen: not kept
        var thorn = await _db.AddInstanceAsync("owner-thorn");
        thorn.AccessType = GameInstanceAccessType.Public;
        var hidden = await _db.AddInstanceAsync("owner-hidden");
        hidden.AccessType = GameInstanceAccessType.InviteOnly;
        await _db.SaveChangesAsync();
        _presence.Joined("c2", thorn.Id, Cy, "cy", "Thornreach");
        _presence.Joined("c3", hidden.Id, Di, "di", "A private realm");
        _presence.At("nobody", PlayerPlaces.Map);

        var friends = (await Parties.FriendsAsync(_realm, Ann))!;
        Assert.Equal(new[] { Bo, Cy, Di, Ed }, friends.Select(f => f.UserId));
        Assert.Equal((true, PlayerPlaces.Walk), (friends[0].Online, friends[0].Place));
        Assert.Equal((false, "Thornreach"), (friends[1].Online, friends[1].Elsewhere));
        Assert.Equal("Another realm", friends[2].Elsewhere);   // not mine to see
        Assert.Null(friends[3].Elsewhere);
        Assert.Equal(Ann, Assert.Single((await Parties.FriendsAsync(_realm, Bo))!).UserId);

        _presence.Left("c1");
        Assert.Null((await Parties.FriendsAsync(_realm, Ann))!.Single(f => f.UserId == Bo).Place);
    }

    [Fact]
    public async Task Finding_ByNameInARealmYouShare_OrByCode()
    {
        _realm = await SeedAsync(_db);
        Assert.Equal(new[] { Cy }, (await Parties.FindAsync(Bo, " CY ")).Select(f => f.UserId));
        Assert.Empty(await Parties.FindAsync(Bo, "c"));                      // too little to go by
        Assert.Empty(await Parties.FindAsync(Bo, "nobody"));

        _db.Users.Add(new ApplicationUser { Id = "user-far", UserName = "far", DisplayName = "far" });
        await _db.SaveChangesAsync();
        Assert.Empty(await Parties.FindAsync(Bo, "far"));                    // shares no realm: by code only
        var code = await Parties.CodeAsync("user-far");
        Assert.Equal(code, await Parties.CodeAsync("user-far"));
        Assert.Equal("user-far", Assert.Single(await Parties.FindAsync(Bo, $"{code[..4].ToLowerInvariant()}-{code[4..]}")).UserId);

        _db.UserBlocks.Add(new UserBlock { BlockerId = "user-far", BlockedUserId = Bo });
        await _db.SaveChangesAsync();
        Assert.Empty(await Parties.FindAsync(Bo, code));
    }

    [Fact]
    public async Task People_AreThoseOfTheRealm_WithNoTieYet()
    {
        _realm = await SeedAsync(_db);
        Assert.Empty((await Parties.PeopleAsync(_realm, Ann))!);             // friends with everyone
        _db.UserBlocks.Add(new UserBlock { BlockerId = Di, BlockedUserId = Bo });
        _db.Friendships.Add(new Friendship { RequesterId = Bo, AddresseeId = Cy, Status = FriendshipStatus.Pending });
        await _db.SaveChangesAsync();
        Assert.Equal(new[] { Ed }, (await Parties.PeopleAsync(_realm, Bo))!.Select(p => p.UserId));
        Assert.Null(await Parties.PeopleAsync(_realm, "user-far"));
    }

    [Fact]
    public async Task WhoeverSaidNo_StaysOffThePeople_ForAsLongAsAnAskWouldWait()
    {
        _realm = await SeedAsync(_db);
        var ask = new Friendship { RequesterId = Bo, AddresseeId = Cy, Status = FriendshipStatus.Declined, UpdatedAt = _clock.GetUtcNow().UtcDateTime };
        _db.Friendships.Add(ask);
        await _db.SaveChangesAsync();
        async Task<string[]> People(string of) => (await Parties.PeopleAsync(_realm, of))!.Select(p => p.UserId).ToArray();
        Assert.Equal(new[] { Di, Ed }, await People(Bo));                    // as if the ask still waited
        Assert.Equal(new[] { Bo, Di, Ed }, await People(Cy));                // who said no may still ask
        _clock.Advance(FriendshipController.AskAgainAfter + TimeSpan.FromMinutes(1));
        Assert.Equal(new[] { Cy, Di, Ed }, await People(Bo));
    }

    // ---- on real Postgres: several at once ----

    private async Task<(ScratchPostgres Scratch, Dictionary<string, Guid> Invites)> CrowdAsync(params string[] asked)
    {
        var scratch = await ScratchPostgres.CreateAsync();
        await using var db = scratch.Context();
        _realm = await SeedAsync(db);
        var invites = new Dictionary<string, Guid>();
        foreach (var id in asked)
            invites[id] = (await On(db).InviteAsync(_realm, Ann, id)).State!.FromYou.Single(i => i.ToUserId == id).Id;
        return (scratch, invites);
    }

    [PostgresFact]
    public async Task FourJoiningAtOnce_MakeOneParty_OfFour()
    {
        var (scratch, invites) = await CrowdAsync(Bo, Cy, Di, Ed);
        await using var _ = scratch;
        var answers = await Task.WhenAll(invites.Select(async i =>
        {
            await using var db = scratch.Context();
            return await On(db).JoinAsync(_realm, i.Key, i.Value);
        }));
        Assert.Single(answers, a => a.Why != null);
        await using var after = scratch.Context();
        Assert.Equal(1, await after.SocialParties.CountAsync());
        Assert.Equal(4, await after.SocialPartyMembers.CountAsync());
    }

    [PostgresFact]
    public async Task ARealmDeletedOutright_TakesItsPartiesWithIt()
    {
        var (scratch, invites) = await CrowdAsync(Bo, Cy);
        await using var _ = scratch;
        await using (var db = scratch.Context()) Assert.Null((await On(db).JoinAsync(_realm, Bo, invites[Bo])).Why);
        await using var gone = scratch.Context();
        await gone.GameInstances.Where(g => g.Id == _realm).ExecuteDeleteAsync();
        Assert.Equal(0, await gone.SocialParties.CountAsync() + await gone.SocialPartyMembers.CountAsync() + await gone.SocialPartyInvites.CountAsync());
    }

    [PostgresFact]
    public async Task Finding_ReadsOnPostgresToo()
    {
        var (scratch, _) = await CrowdAsync();
        await using var __ = scratch;
        await using (var people = scratch.Context()) Assert.Equal(3, (await On(people).PeopleAsync(_realm, Bo))!.Count);
        await using var db = scratch.Context();
        Assert.Equal(Cy, Assert.Single(await On(db).FindAsync(Bo, "cy")).UserId);
        Assert.Equal(8, (await On(db).CodeAsync(Bo)).Length);
        await On(db).BlockedAsync(Bo, Cy, again: true);
    }

    [Fact]
    public async Task Blocking_ThroughItsEndpoint_LeavesTheParty()
    {
        _realm = await SeedAsync(_db);
        await JoinAsync(Ann, Bo);
        var blocks = new UserBlockController(_db, Parties)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
            {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
                {
                    User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                        new[] { new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, Bo) }, "test")),
                },
            },
        };
        await blocks.BlockUser(new BlockUserRequest(Ann));
        Assert.Empty(await MembersAsync(Ann));
    }
}
