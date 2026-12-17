using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// What players are told of a full season reset (season-reset.md §4 and D15, Unity repo): a letter in the season's last
/// three days, and an answer to "does this season end in one?" that the game's promises follow.
/// </summary>
public class SeasonNoticeTests : IDisposable
{
    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeSessionLog _log = new();
    private readonly FakeGameContent _content = new();

    public void Dispose() => _db.Dispose();

    private LetterService Letters => new(_db, new FakeHubContext(), NullLogger<LetterService>.Instance, TimeProvider.System);

    private SeasonScoreService Seasons(DateTime? fullResetFrom)
    {
        var items = new ItemLedgerService(_db, _log, NullLogger<ItemLedgerService>.Instance);
        var wallet = new MaterialWalletService(_db, _log, NullLogger<MaterialWalletService>.Instance);
        return new SeasonScoreService(_db, new GoldService(_db, _log, NullLogger<GoldService>.Instance),
            new WorldProvisioningService(_db, NullLogger<WorldProvisioningService>.Instance), new FakeHubContext(), _log,
            NullLogger<SeasonScoreService>.Instance, content: _content, items: items, letters: Letters,
            reset: new SeasonResetService(_db, _content, items, wallet, _log, NullLogger<SeasonResetService>.Instance),
            settings: new SeasonSettings(fullResetFrom));
    }

    private static readonly DateTime LongAgo = DateTime.UtcNow.AddYears(-1);

    /// <summary>A realm of two whose seven-day season ends in <paramref name="left"/>.</summary>
    private async Task<GameInstance> RealmAsync(TimeSpan left)
    {
        var realm = await _db.AddInstanceAsync();
        realm.SeasonLengthDays = 7;
        realm.SeasonStartedAt = DateTime.UtcNow.AddDays(-7) + left;
        await _db.SaveChangesAsync();
        await _db.AddWorldAsync(realm.Id, TestWorld.Blob(TestWorld.OwnedBy(TestIds.Player, "r1"), TestWorld.OwnedBy(TestIds.Owner, "r2")));
        foreach (var user in new[] { TestIds.Player, TestIds.Owner }) await _db.AddPlayerSaveAsync(realm.Id, user, "{}");
        return realm;
    }

    private Task<List<Letter>> NoticesAsync() =>
        _db.Letters.AsNoTracking().Where(l => l.Kind == nameof(LetterKind.SeasonEnding)).OrderBy(l => l.UserId).ToListAsync();

    [Fact]
    public async Task InTheLastThreeDays_EveryoneIsWrittenToOnce_WithWhenItEnds()
    {
        var realm = await RealmAsync(TimeSpan.FromHours(71));

        Assert.False(await Seasons(LongAgo).EnsureSeasonCurrentAsync(realm.Id));
        await Seasons(LongAgo).EnsureSeasonCurrentAsync(realm.Id);

        var letters = await NoticesAsync();
        Assert.Equal(new[] { TestIds.Player, TestIds.Owner }.Order(), letters.Select(l => l.UserId));
        Assert.All(letters, l => Assert.Equal("1", l.SubjectId));
        Assert.All(letters, l => Assert.Equal(realm.SeasonEndsAt, DateTime.Parse(l.Detail!, null, System.Globalization.DateTimeStyles.RoundtripKind), TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task BeforeThoseDays_OrWithNoResetToCome_NobodyIs()
    {
        var realm = await RealmAsync(TimeSpan.FromHours(73));
        await Seasons(LongAgo).EnsureSeasonCurrentAsync(realm.Id);
        Assert.Empty(await NoticesAsync());

        realm.SeasonStartedAt = realm.SeasonStartedAt.AddDays(-2);
        await _db.SaveChangesAsync();
        await Seasons(null).EnsureSeasonCurrentAsync(realm.Id);
        await Seasons(realm.SeasonEndsAt.AddMinutes(1)).EnsureSeasonCurrentAsync(realm.Id);   // it ends just before the date
        Assert.Empty(await NoticesAsync());

        await Seasons(realm.SeasonEndsAt.AddMinutes(-1)).EnsureSeasonCurrentAsync(realm.Id);
        Assert.Equal(2, (await NoticesAsync()).Count);
    }

    [Fact]
    public async Task TheLetterNeedsThePlayer_UntilReadOrTheSeasonIsOver()
    {
        var realm = await RealmAsync(TimeSpan.FromHours(10));
        await Seasons(LongAgo).EnsureSeasonCurrentAsync(realm.Id);
        Assert.True((await Letters.SummaryAsync(realm.Id, TestIds.Player)).Flagged);

        await Letters.MarkReadAsync(realm.Id, TestIds.Player, null, all: true);
        Assert.False((await Letters.SummaryAsync(realm.Id, TestIds.Player)).Flagged);

        realm.SeasonNumber = 2;
        await _db.SaveChangesAsync();
        var owners = await Letters.SummaryAsync(realm.Id, TestIds.Owner);
        Assert.Equal((1, false), (owners.Unread, owners.Flagged));
    }

    [Fact]
    public async Task TheStandings_SayWhetherThisSeasonEndsInAReset()
    {
        var realm = await RealmAsync(TimeSpan.FromDays(5));
        Assert.True((await Seasons(LongAgo).StandingsAsync(realm.Id)).FullReset);
        Assert.False((await Seasons(null).StandingsAsync(realm.Id)).FullReset);
        Assert.False((await Seasons(realm.SeasonEndsAt.AddMinutes(1)).StandingsAsync(realm.Id)).FullReset);
    }

    /// <summary>It is kept with the result: an old season's page, opened seasons later, still says what its end took.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASeasonsPage_SaysForGood_WhetherItsEndWasAReset(bool inFull)
    {
        var realm = await RealmAsync(TimeSpan.FromHours(-1));
        await Seasons(inFull ? LongAgo : null).EnsureSeasonCurrentAsync(realm.Id);
        Assert.Equal(2, (await _db.GameInstances.AsNoTracking().SingleAsync()).SeasonNumber);

        var live = await _db.GameInstances.SingleAsync();
        live.SeasonNumber = 5;
        live.FullResetSeason = inFull ? 0 : 5;
        await _db.SaveChangesAsync();
        Assert.Equal(inFull, (await Seasons(null).EndedForAsync(realm.Id, TestIds.Player, unseenOnly: false, 1))!.FullReset);
    }
}
