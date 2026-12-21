using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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
/// Friends in game (co-op, shared 2.62.0): asking writes a FriendAsked letter in every live realm the two share, at most once a
/// day per pair, needing the player while the request waits; accepting writes FriendAccepted to whoever asked; whoever was
/// turned down waits a day before asking again.
/// </summary>
public class FriendTests : IDisposable
{
    private const string Ann = "user-ann", Bo = "user-bo", Cy = "user-cy";

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeHubContext _hub = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc));
    private Guid _shared, _annOnly, _gone;

    public void Dispose() => _db.Dispose();

    private LetterService Letters => new(_db, _hub, NullLogger<LetterService>.Instance, _clock);

    private FriendshipController As(string userId) => new(_db, new FriendLetters(_db, Letters, _clock), _clock)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId) }, "test")),
            },
        },
    };

    private async Task WorldAsync()
    {
        _shared = (await _db.AddInstanceAsync()).Id;
        _annOnly = (await _db.AddInstanceAsync(ownerId: "owner-2")).Id;
        var gone = await _db.AddInstanceAsync(ownerId: "owner-3");
        gone.DeletedAt = _clock.UtcNow;
        _gone = gone.Id;
        foreach (var id in new[] { Ann, Bo, Cy }) _db.Users.Add(new ApplicationUser { Id = id, UserName = id, DisplayName = id[5..] });
        await _db.SaveChangesAsync();
        foreach (var id in new[] { Ann, Bo, Cy }) await _db.AddPlayerSaveAsync(_shared, id, "{}");
        await _db.AddPlayerSaveAsync(_annOnly, Ann, "{}");
        await _db.AddPlayerSaveAsync(_gone, Ann, "{}");
        await _db.AddPlayerSaveAsync(_gone, Bo, "{}");
    }

    private Task<List<Letter>> LettersOf(string user) =>
        _db.Letters.AsNoTracking().Where(l => l.UserId == user).OrderBy(l => l.OccurredAt).ToListAsync();

    private async Task<bool> Flagged(string user, Letter letter) =>
        (await Letters.FlagsAsync(letter.GameInstanceId, user, new[] { letter })).Contains(letter.Id);

    private async Task<Guid> AskAsync(string from, string to)
    {
        var result = await As(from).SendFriendRequest(new SendFriendRequestRequest(to));
        var created = Assert.IsType<CreatedAtActionResult>(result.Result);
        return ((FriendRequestResponse)created.Value!).Id;
    }

    [Fact]
    public void FriendLetters_AreTheRealms_AndOnlyTheAskNeedsYou()
    {
        Assert.Equal(LetterCategory.Realm, LetterRules.CategoryOf(LetterKind.FriendAsked));
        Assert.Equal(LetterCategory.Realm, LetterRules.CategoryOf(LetterKind.FriendAccepted));
        Assert.True(LetterRules.CanFlag(LetterKind.FriendAsked));
        Assert.False(LetterRules.FlagEndsWhenRead(LetterKind.FriendAsked));
        Assert.False(LetterRules.CanFlag(LetterKind.FriendAccepted));
    }

    [Fact]
    public async Task Asking_WritesInSharedLiveRealmsOnly_AndNeedsYouUntilAccepted()
    {
        await WorldAsync();
        var request = await AskAsync(Bo, Ann);

        var ask = Assert.Single(await LettersOf(Ann));
        Assert.Equal(_shared, ask.GameInstanceId);                 // not Ann's own realm, not the deleted one
        Assert.Equal(nameof(LetterKind.FriendAsked), ask.Kind);
        Assert.Equal(Bo, ask.SubjectId);
        Assert.Equal("bo", ask.ActorName);
        Assert.True(await Flagged(Ann, ask));

        Assert.IsType<OkObjectResult>((await As(Ann).AcceptFriendRequest(request)).Result);
        Assert.False(await Flagged(Ann, ask));
        var accepted = Assert.Single(await LettersOf(Bo));
        Assert.Equal(nameof(LetterKind.FriendAccepted), accepted.Kind);
        Assert.Equal(Ann, accepted.SubjectId);
        Assert.Equal("ann", accepted.ActorName);
    }

    [Fact]
    public async Task AskingAgainAndAgain_InOneDay_WritesOneLetter()
    {
        await WorldAsync();
        for (int i = 0; i < 3; i++)
        {
            var request = await AskAsync(Bo, Ann);
            Assert.IsType<NoContentResult>(await As(Bo).CancelFriendRequest(request));
        }
        var ask = Assert.Single(await LettersOf(Ann));
        Assert.False(await Flagged(Ann, ask));                     // taken back: nothing waits

        _clock.Advance(TimeSpan.FromDays(1));
        await AskAsync(Bo, Ann);
        var asks = await LettersOf(Ann);
        Assert.Equal(2, asks.Count);
        Assert.True(await Flagged(Ann, asks[^1]));
    }

    [Fact]
    public async Task Declined_WaitsADayToAskAgain_ButTheOneWhoDeclinedMayAskAtOnce()
    {
        await WorldAsync();
        var request = await AskAsync(Bo, Ann);
        Assert.IsType<OkObjectResult>((await As(Ann).DeclineFriendRequest(request)).Result);
        Assert.False(await Flagged(Ann, (await LettersOf(Ann)).Single()));

        Assert.IsType<BadRequestObjectResult>((await As(Bo).SendFriendRequest(new SendFriendRequestRequest(Ann))).Result);
        _clock.Advance(FriendshipController.AskAgainAfter);
        await AskAsync(Bo, Ann);
        Assert.IsType<OkObjectResult>((await As(Ann).DeclineFriendRequest(
            (await _db.Friendships.AsNoTracking().SingleAsync(f => f.RequesterId == Bo)).Id)).Result);

        await AskAsync(Ann, Bo);                                   // the one who declined changes their mind
        Assert.Contains(await LettersOf(Bo), l => l.Kind == nameof(LetterKind.FriendAsked) && l.SubjectId == Ann);
    }

    [Fact]
    public async Task ABlock_TakesTheFlagOff()
    {
        await WorldAsync();
        await AskAsync(Cy, Ann);
        var ask = (await LettersOf(Ann)).Single();
        _db.UserBlocks.Add(new UserBlock { BlockerId = Ann, BlockedUserId = Cy });
        await _db.SaveChangesAsync();
        Assert.False(await Flagged(Ann, ask));
    }

    [Fact]
    public void RelationOf_HidesADecline_FromWhoeverAsked()
    {
        var id = Guid.NewGuid();
        var now = _clock.UtcNow;
        Friendship Tie(string from, string to, FriendshipStatus status, double hoursAgo = 1) =>
            new() { Id = id, RequesterId = from, AddresseeId = to, Status = status, UpdatedAt = now.AddHours(-hoursAgo) };

        Assert.Equal((CoopRelation.None, (Guid?)null), CoopService.RelationOf(null, Ann, now));
        Assert.Equal((CoopRelation.Friend, (Guid?)null), CoopService.RelationOf(Tie(Bo, Ann, FriendshipStatus.Accepted), Ann, now));
        Assert.Equal((CoopRelation.AsksYou, (Guid?)id), CoopService.RelationOf(Tie(Bo, Ann, FriendshipStatus.Pending), Ann, now));
        Assert.Equal((CoopRelation.Asked, (Guid?)id), CoopService.RelationOf(Tie(Ann, Bo, FriendshipStatus.Pending), Ann, now));
        Assert.Equal((CoopRelation.Asked, (Guid?)null), CoopService.RelationOf(Tie(Ann, Bo, FriendshipStatus.Declined), Ann, now));
        Assert.Equal((CoopRelation.None, (Guid?)null), CoopService.RelationOf(Tie(Ann, Bo, FriendshipStatus.Declined, hoursAgo: 25), Ann, now));
        Assert.Equal((CoopRelation.None, (Guid?)null), CoopService.RelationOf(Tie(Bo, Ann, FriendshipStatus.Declined), Ann, now));
    }

    [Fact]
    public async Task ANo_LooksLikeAWait_AndOutlastsABlock()
    {
        await WorldAsync();
        var request = await AskAsync(Bo, Ann);
        await As(Ann).DeclineFriendRequest(request);
        var refused = Assert.IsType<BadRequestObjectResult>((await As(Bo).SendFriendRequest(new SendFriendRequestRequest(Ann))).Result);
        Assert.Contains(FriendshipController.PendingMessage, refused.Value!.ToString());

        var blocks = new UserBlockController(_db);
        blocks.ControllerContext = As(Bo).ControllerContext;
        await blocks.BlockUser(new BlockUserRequest(Ann));
        await blocks.UnblockUser(Ann);
        Assert.IsType<BadRequestObjectResult>((await As(Bo).SendFriendRequest(new SendFriendRequestRequest(Ann))).Result);
    }

    [Fact]
    public async Task NoMoreThanTwentyAsks_WaitAtOnce()
    {
        await WorldAsync();
        for (int i = 0; i < FriendshipController.MostWaiting; i++)
        {
            string id = $"user-x{i}";
            _db.Users.Add(new ApplicationUser { Id = id, UserName = id });
            _db.Friendships.Add(new Friendship { RequesterId = Ann, AddresseeId = id, Status = FriendshipStatus.Pending });
        }
        await _db.SaveChangesAsync();
        Assert.IsType<BadRequestObjectResult>((await As(Ann).SendFriendRequest(new SendFriendRequestRequest(Bo))).Result);
        Assert.Empty(await LettersOf(Bo));
    }
}
