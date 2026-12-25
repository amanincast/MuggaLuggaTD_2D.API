using Enums;
using Items.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// The long road's chapters V to X (docs/design/long-road.md, Unity repo): they follow a finished path without unfinishing
/// it, each step is the server's to say, each chapter pays once, and what an account has learned outlives the season.
/// </summary>
public class LongRoadTests
{
    private const string Player = TestIds.Player;

    private readonly FakeGameContent _content = new()
    {
        DroppableItems = new[] { new ItemTemplate { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon } }
    };
    private readonly FakeSessionLog _log = new();

    private GoldService Gold(ApplicationDbContext db) => new(db, _log, NullLogger<GoldService>.Instance);
    private MaterialWalletService Wallet(ApplicationDbContext db) => new(db, _log, NullLogger<MaterialWalletService>.Instance);
    private FirstStepsService Steps(ApplicationDbContext db) => new(db, _content,
        new ItemLedgerService(db, _log, NullLogger<ItemLedgerService>.Instance), _log, Wallet(db), Gold(db));

    private static readonly string[] WholePath = GuidedPathRules.Steps.Select(s => s.Key).ToArray();

    private static WorldRegionData Seat(bool overrun = false)
    {
        var seat = TestWorld.OwnedBy(Player, "r0");
        seat.IsCapital = true;
        if (overrun) seat.Horde = HordeRules.NewHorde(1);
        return seat;
    }

    private static WorldRegionData Wild(string id, int q, int r, int broken = 0, bool cleansed = false)
    {
        var region = TestWorld.Region(id, q, r, tier: 1);
        region.Horde = HordeRules.NewWildHorde(1);
        if (broken > 0) region.Horde.Stakes.Add(new HordeStake { UserId = Player, Broken = broken });
        if (cleansed) region.Horde.ReclaimedAtUtcTicks = DateTime.UtcNow.Ticks;
        return region;
    }

    /// <summary>A realm whose player has walked the path and opened its chest, unless <paramref name="walked"/> is false.</summary>
    private static async Task<Guid> RealmAsync(ApplicationDbContext db, bool walked = true, int account = 4, string road = "",
        params WorldRegionData[] land)
    {
        var realm = await db.AddInstanceAsync();
        db.Users.Add(new ApplicationUser { Id = Player, UserName = "Player", RoadWalked = account });
        await db.AddWorldAsync(realm.Id, TestWorld.Blob(land.Length > 0 ? land : new[] { Seat() }));
        if (walked)
            db.FirstStepsProgress.Add(new FirstStepsProgress
            {
                GameInstanceId = realm.Id, UserId = Player, ChestOpenedAt = DateTime.UtcNow, Road = road,
                // The rewards of the path's own chapters were paid long ago.
                Done = string.Join(',', WholePath.Concat(GuidedPathRules.RewardedChapters.Select(GuidedPathRules.RewardKey))),
            });
        await db.SaveChangesAsync();
        return realm.Id;
    }

    private static string RoadTo(int chapter, bool bases = false) =>
        string.Join(',', RoadRules.StepsIn(bases).Where(s => s.Chapter <= chapter).Select(s => s.Key));

    private static async Task<int> HeldAsync(ApplicationDbContext db, string material) =>
        await db.PlayerMaterials.AsNoTracking().Where(m => m.UserId == Player && m.MaterialName == material).SumAsync(m => m.Quantity);

    private static async Task<FirstStepsProgress> RowAsync(ApplicationDbContext db) =>
        await db.FirstStepsProgress.AsNoTracking().SingleAsync(p => p.UserId == Player);

    // -----------------------------------------------------------------
    // The rules
    // -----------------------------------------------------------------

    [Fact]
    public void TheRoadIsItsOwnList_AndNoneOfItIsTheClientsWord()
    {
        foreach (var (key, _) in RoadRules.Steps)
        {
            Assert.False(GuidedPathRules.IsStep(key), key);
            Assert.False(GuidedPathRules.MayClientReport(key), key);
        }
        Assert.Equal(new[] { 5, 6, 7, 8, 9, 10, 11 }, RoadRules.Steps.Select(s => s.Chapter).Distinct());
        Assert.Equal((10, 11), (RoadRules.HeraldChapter, RoadRules.LastChapter));
        Assert.Null(GuidedPathRules.Current(WholePath));
    }

    [Fact]
    public void EveryStepButThoseOnlyARecordShows_IsReadFromTheRealm()
    {
        var all = RoadRules.Derived(new RoadRules.Facts
        {
            Land = new HashSet<string> { "a", "b", "c" }, Fortified = true, Founded = true, Patrolled = true, EarthOpen = true, CompanyInEarth = true,
            Deepest = RoadRules.ChampionAt, GreatWins = new HashSet<int> { 0, 1, 2 }, GemSet = true,
            WentBeyond = true, RoadFreed = 0b111111, FelledSovereign = true, StoodAgainstEcho = true, UnderworldFreed = 0b111111, FelledLord = true,
        });
        Assert.Equal(new[] { RoadRules.Walls, RoadRules.Marches, RoadRules.Geode }, RoadRules.Steps.Select(s => s.Key).Where(k => !all.Contains(k)));
        Assert.Empty(RoadRules.Derived(new RoadRules.Facts()));

        // A company may have been recalled: having gone down at all says it stepped through.
        Assert.Contains(RoadRules.Through, RoadRules.Derived(new RoadRules.Facts { Deepest = 1 }));
        Assert.DoesNotContain(RoadRules.Foreman, RoadRules.Derived(new RoadRules.Facts { Deepest = 9 }));
        foreach (int boss in new[] { RoadRules.ForemanAt, RoadRules.MatriarchAt, RoadRules.ChampionAt }) Assert.True(DelveRules.IsStratumBoss(boss));
    }

    [Fact]
    public void AChapterFinished_CountsOnlyWithNoneMissingBeforeIt()
    {
        var road = RoadTo(6).Split(',').ToList();
        Assert.Equal(6, RoadRules.Finished(WholePath, road));
        Assert.Equal(4, RoadRules.Finished(WholePath, road.Where(k => k != RoadRules.Marches).ToList()));
        Assert.Equal(2, RoadRules.Finished(GuidedPathRules.StepsOf(1).Concat(GuidedPathRules.StepsOf(2)).ToList(), road));
        Assert.Equal(0, RoadRules.Finished(null, null));
    }

    [Fact]
    public void ABasesRealm_FoundsAndBuilds_WhereTodaysFortifies()
    {
        Assert.Equal(new[] { "r-land", "r-fortify", "r-patrol", "r-marches" }, RoadRules.StepsOf(5, bases: false));
        Assert.Equal(new[] { "r-land", "r-found", "r-walls", "r-patrol", "r-marches" }, RoadRules.StepsOf(5, bases: true));
        foreach (int chapter in new[] { 6, 7, 8, 9, 10 }) Assert.Equal(RoadRules.StepsOf(chapter, false), RoadRules.StepsOf(chapter, true));

        var done = new List<string> { RoadRules.Land };
        Assert.Equal(RoadRules.Fortify, RoadRules.Current(done, bases: false, underworldOpen: false));
        Assert.Equal(RoadRules.Found, RoadRules.Current(done, bases: true, underworldOpen: false));
    }

    [Fact]
    public void AChapter_IsDoneByEitherList_AndNotByPartsOfBoth()
    {
        foreach (bool bases in new[] { false, true })
        {
            Assert.True(RoadRules.ChapterDone(5, RoadRules.StepsOf(5, bases).ToList()));
            Assert.Equal(8, RoadRules.Finished(WholePath, RoadTo(8, bases).Split(',')));
        }
        Assert.False(RoadRules.ChapterDone(5, new[] { RoadRules.Land, RoadRules.Found, RoadRules.Patrol, RoadRules.Marches }));
        Assert.False(RoadRules.ChapterDone(5, new[] { RoadRules.Land, RoadRules.Patrol, RoadRules.Marches }));
    }

    [Fact]
    public void WhatStandsInOneRegion_ShowsOneOfEachWork_AndATower()
    {
        static List<string> Shown(params BuildKind[] kinds) => RoadRules.BuildingSteps(kinds.Select(k => new BuiltPiece { Kind = k, Level = 1 }));
        Assert.Empty(Shown());
        Assert.Empty(RoadRules.BuildingSteps(null));
        Assert.Empty(Shown(BuildKind.Palisade, BuildKind.Gate, BuildKind.Barracks, BuildKind.Spikes));
        // A tower alone is the step (2.68.0: a single wall made no sense).
        Assert.Equal(new[] { RoadRules.Walls }, Shown(BuildKind.ArcherTower, BuildKind.Quarry));
        Assert.Equal(new[] { RoadRules.Walls }, Shown(BuildKind.ArcherTower));
        // One of each work, and nothing less.
        Assert.Empty(Shown(BuildKind.Farm, BuildKind.Mine));
        Assert.Empty(Shown(BuildKind.Farm, BuildKind.Mine, BuildKind.Quarry, BuildKind.TimberStand, BuildKind.TimberStand));
        Assert.Equal(new[] { RoadRules.Found }, Shown(RoadRules.FoundKinds.ToArray()));
        Assert.Equal(new[] { RoadRules.Found, RoadRules.Walls }, Shown(RoadRules.FoundKinds.Append(BuildKind.Palisade).Append(BuildKind.ArcherTower).ToArray()));
    }

    // -----------------------------------------------------------------
    // Chapters IX and X, and passing over VIII (R7)
    // -----------------------------------------------------------------

    /// <summary>A road walked to the end of <paramref name="chapter"/>, but for chapter VIII.</summary>
    private static LordFall Fall(Guid realm, int season, string user = Player, bool givenUp = false) => new()
    {
        GameInstanceId = realm, SeasonNumber = season, World = OtherWorldRules.Key(OtherWorld.Riftborn), UserId = user, FellAt = DateTime.UtcNow, GivenUp = givenUp,
    };

    private static string Skipping(int chapter) =>
        string.Join(',', RoadRules.StepsIn(false).Where(s => s.Chapter <= chapter && s.Chapter != RoadRules.PassedOver).Select(s => s.Key));

    [Fact]
    public void TheBar_GoesOnWithoutChapterVIII_OnlyOnceOneHasGoneBeyond_AndComesBackLast()
    {
        var done = RoadTo(7).Split(',').ToList();
        Assert.Equal(RoadRules.Matriarch, RoadRules.Current(done, false, false));

        // Attempts at the Sovereign are no deed of chapter IX: they alone pass nothing over.
        Assert.Equal(RoadRules.Matriarch, RoadRules.Current(done.Append(RoadRules.Stand).ToList(), false, false));

        done.Add(RoadRules.Beyond);
        Assert.Equal(RoadRules.TierFive, RoadRules.Current(done, false, false));
        done = Skipping(9).Split(',').ToList();
        Assert.Equal(RoadRules.Stand, RoadRules.Current(done, false, false));
        done = Skipping(10).Split(',').Append(RoadRules.Matriarch).ToList();
        Assert.Equal(RoadRules.Gem, RoadRules.Current(done, false, false));
        done.AddRange(new[] { RoadRules.Gem, RoadRules.Champion });
        Assert.Null(RoadRules.Current(done, false, false));
    }

    /// <summary>Chapter XI begun while something is left of others: what holds the bar next, chapter by chapter (underworld #12).</summary>
    [Theory]
    [InlineData(4, false, "r-land")]        // nothing of the road done but its first deed below: V to VII come first
    [InlineData(6, false, "r-breach")]
    [InlineData(7, false, "r-threshold")]   // then XI, before VIII to X
    [InlineData(8, false, "r-threshold")]
    [InlineData(9, true, "r-threshold")]
    public void ChapterXI_Begun_GoesBeforeWhatIsLeftOfVIIIToX(int walked, bool skipping, string next)
    {
        var done = (skipping ? Skipping(walked) : RoadTo(walked)).Split(',', StringSplitOptions.RemoveEmptyEntries).Append(RoadRules.Gates).ToList();
        Assert.Equal(next, RoadRules.Current(done, false, underworldOpen: true));
    }

    [Fact]
    public void WhatIsLeftBehindChapterXI_ComesBackInTheRoadsOrder_AndVIIILastOnceIXIsBegun()
    {
        var whole = RoadRules.StepsOf(11, false).ToList();
        List<string> After(string done) => done.Split(',').Concat(whole).ToList();
        Assert.Equal(RoadRules.Matriarch, RoadRules.Current(After(RoadTo(7)), false, true));
        Assert.Equal(RoadRules.TierFive, RoadRules.Current(After(Skipping(7) + "," + RoadRules.Beyond), false, true));
        Assert.Equal(RoadRules.Matriarch, RoadRules.Current(After(Skipping(10)), false, true));
        Assert.Null(RoadRules.Current(After(RoadTo(10)), false, true));
    }

    [Fact]
    public void OnceTheSovereignIsFelled_TheGatesOfTheDeadGoBeforeTheWaitForItsEcho()
    {
        var felled = Skipping(9).Split(',').Append(RoadRules.Stand).Append(RoadRules.Fall).ToList();
        Assert.Equal(RoadRules.Gates, RoadRules.Current(felled, false, underworldOpen: true));
        Assert.Equal(RoadRules.Echo, RoadRules.Current(felled, false, underworldOpen: false));
        Assert.True(RoadRules.IsPassedOver(10, felled, true));
        Assert.False(RoadRules.IsPassedOver(9, felled, true));
        // Not begun, and the Sovereign standing: the road goes on as it did.
        Assert.Equal(RoadRules.Stand, RoadRules.Current(Skipping(9).Split(','), false, underworldOpen: true));
    }

    [Fact]
    public void WhileTheUnderworldIsShut_ItsChapterIsNoPartOfTheRoad()
    {
        Assert.Null(RoadRules.Current(RoadTo(10).Split(','), false, underworldOpen: false));
        Assert.Equal(RoadRules.Gates, RoadRules.Current(RoadTo(10).Split(','), false, underworldOpen: true));
        // Begun in a season it was open, and shut again: its deeds move nothing.
        Assert.Equal(RoadRules.Matriarch, RoadRules.Current(RoadTo(7).Split(',').Append(RoadRules.Gates).ToList(), false, false));
        Assert.False(RoadRules.IsPassedOver(8, RoadTo(7).Split(',').Append(RoadRules.Gates).ToList(), false));
    }

    [Fact]
    public void ChapterXI_ClosesOnceVIIIsDone_AndMovesNobodysChapterByItself()
    {
        var eleven = RoadRules.StepsOf(11, false).ToList();
        List<string> With(int chapter) => RoadTo(chapter).Split(',').Concat(eleven).ToList();
        Assert.False(RoadRules.Closed(11, WholePath, With(6)));
        Assert.True(RoadRules.Closed(11, WholePath, With(7)));
        Assert.False(RoadRules.Closed(11, WholePath, With(7).Where(k => k != RoadRules.Lord).ToList()));
        Assert.Equal((7, 7), (RoadRules.Finished(WholePath, With(7)), RoadRules.Learned(WholePath, With(7))));
        Assert.Equal((11, 11), (RoadRules.Finished(WholePath, With(10)), RoadRules.Learned(WholePath, With(10))));
        Assert.Equal(RoadRules.HeraldTitle, RoadRules.TitleFor(11, null));
    }

    [Fact]
    public void ChapterXIsDeeds_AreTheFirstFreeingsOfThreeRegions_AndHisFall()
    {
        Assert.Empty(RoadRules.Derived(new RoadRules.Facts()));
        Assert.Equal(new[] { RoadRules.Gates }, RoadRules.Derived(new RoadRules.Facts { WentBelow = true }));
        Assert.Equal(new[] { RoadRules.Gates, RoadRules.Threshold, RoadRules.River }, RoadRules.Derived(new RoadRules.Facts { UnderworldFreed = 0b0111 }));
        Assert.Equal(new[] { RoadRules.Gates, RoadRules.Lord }, RoadRules.Derived(new RoadRules.Facts { FelledLord = true }));
        Assert.Equal(RoadRules.StepsOf(11, false).ToHashSet(), RoadRules.Derived(new RoadRules.Facts { UnderworldFreed = 0b11111, FelledLord = true }));

        Assert.Equal(RoadRules.Threshold, PartyDeeds.StepOfUnderworld(1, UnderworldRules.GreatGate));
        Assert.Equal(RoadRules.Lord, PartyDeeds.StepOfUnderworld(UnderworldRules.Regions, UnderworldRules.GreatGate));
        Assert.Null(PartyDeeds.StepOfUnderworld(1, 1));
        Assert.Null(PartyDeeds.StepOfUnderworld(2, UnderworldRules.GreatGate));
    }

    [Fact]
    public void AChapterPassedOver_HoldsNobodyBack_ButIsNotDone_NorLearned()
    {
        var part = Skipping(7).Split(',').Append(RoadRules.Beyond).ToList();
        Assert.Equal(7, RoadRules.Finished(WholePath, part)); // not past it until the next is whole

        var road = Skipping(9).Split(',');
        Assert.Equal(9, RoadRules.Finished(WholePath, road));
        Assert.Equal(7, RoadRules.Learned(WholePath, road));
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7, 9 }, Enumerable.Range(0, 12).Where(c => RoadRules.Closed(c, WholePath, road)));
        Assert.Equal(10, RoadRules.Finished(WholePath, Skipping(10).Split(',')));

        var whole = RoadTo(10).Split(',');
        Assert.Equal((10, 10), (RoadRules.Finished(WholePath, whole), RoadRules.Learned(WholePath, whole)));
        Assert.True(RoadRules.Closed(8, WholePath, whole));
        Assert.Equal((8, 8), (RoadRules.Finished(WholePath, RoadTo(8).Split(',')), RoadRules.Learned(WholePath, RoadTo(8).Split(','))));
        Assert.False(RoadRules.Closed(8, WholePath, RoadTo(8).Split(',').Where(k => k != RoadRules.Marches).ToList()), "one missing before it");
    }

    [Theory]
    [InlineData(0b000001, 5, false)]
    [InlineData(0b000011, 5, true)]
    [InlineData(0b000111, 6, false)]
    [InlineData(0b001100, 6, true)]
    [InlineData(0b110000, 7, true)]
    public void ATier_IsBothItsRegions(int freed, int tier, bool all) => Assert.Equal(all, RoadRules.TierFreed(freed, tier));

    private static async Task<RiftbornTraveller> TravellerAsync(ApplicationDbContext db, Guid realm, int season, params int[] freed)
    {
        var traveller = new RiftbornTraveller { GameInstanceId = realm, SeasonNumber = season, UserId = Player, Road = 1 };
        db.RiftbornTravellers.Add(traveller);
        foreach (int region in freed)
            db.RiftbornRegions.Add(new RiftbornRegion { TravellerId = traveller.Id, Region = region, FirstFreedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return traveller;
    }

    private static RiftbornWaking Waking(Guid realm, int season, int number, bool fell) => new()
    {
        GameInstanceId = realm, SeasonNumber = season, Number = number, Pool = 1000, Left = fell ? 0 : 1000, WokeAt = DateTime.UtcNow,
        FellAt = fell ? DateTime.UtcNow : null,
    };

    private static RiftbornAttempt Attempt(RiftbornWaking waking, long total, string user = Player) => new()
    {
        GameInstanceId = waking.GameInstanceId, WakingId = waking.Id, UserId = user, RunId = Guid.NewGuid(), BeganAt = DateTime.UtcNow, Total = total,
    };

    private static List<string> Beyond(FirstStepsService.PathState path) => path.Road.Where(k => RoadRules.ChapterOf(k) > 8).ToList();

    [Fact]
    public async Task ACompanyThrough_IsEnough_WithNoRoadReadYet()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db, road: RoadTo(7));
        Assert.Equal(RoadRules.Matriarch, (await Steps(db).PathAsync(realm, Player)).RoadCurrent);
        db.PlayerParties.Add(new PlayerParty
        {
            GameInstanceId = realm, UserId = Player, Name = "The Vanguard", State = CompanyState.Abroad, WorldId = OtherWorldRules.Key(OtherWorld.Earth),
        });
        await db.SaveChangesAsync();
        Assert.Empty(Beyond(await Steps(db).PathAsync(realm, Player)));

        (await db.PlayerParties.SingleAsync()).WorldId = OtherWorldRules.Key(OtherWorld.Riftborn);
        await db.SaveChangesAsync();
        var path = await Steps(db).PathAsync(realm, Player);
        Assert.Equal(new[] { RoadRules.Beyond }, Beyond(path));
        Assert.Equal(RoadRules.TierFive, path.RoadCurrent);
    }

    [Fact]
    public async Task TheRoadsRegions_CountByTier_ThisSeasonOnly()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db, road: RoadTo(8));
        await TravellerAsync(db, realm, season: 2, 1, 2, 3, 4, 5, 6);
        Assert.Empty(Beyond(await Steps(db).PathAsync(realm, Player)));

        var traveller = await TravellerAsync(db, realm, season: 1, 1, 2, 3);
        db.RiftbornRegions.Add(new RiftbornRegion { TravellerId = traveller.Id, Region = 4, Freed = 0b0110 }); // begun, its lord stands
        await db.SaveChangesAsync();
        var path = await Steps(db).PathAsync(realm, Player);
        Assert.Equal(new[] { RoadRules.Beyond, RoadRules.TierFive }, Beyond(path));
        Assert.Equal(RoadRules.TierSix, path.RoadCurrent);
    }

    [Fact]
    public async Task TheSovereignsSteps_AreTheirOwnWin_AndAnAttemptAtTheEcho_ThisSeason()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db, road: RoadTo(9));
        var old = Waking(realm, 2, 1, fell: true);
        var echo = Waking(realm, 1, 1, fell: false);
        db.AddRange(old, echo, Attempt(old, 1000), Attempt(echo, 1000, TestIds.Rival), Fall(realm, 2), Fall(realm, 1, TestIds.Rival), Fall(realm, 1, givenUp: true));
        await db.SaveChangesAsync();
        Assert.Equal(RoadRules.Stand, (await Steps(db).PathAsync(realm, Player)).RoadCurrent); // another season's, another player's, one given up

        // The old "a part of one waking" is no step any more, and the realm's fight alone is not the player's own win.
        await RoadRecord.NoteAsync(db, realm, Player, "r-share");
        db.Add(Attempt(echo, 0));
        await db.SaveChangesAsync();
        var stood = await Steps(db).PathAsync(realm, Player);
        Assert.Equal(new[] { RoadRules.Echo }, Beyond(stood).Skip(4));
        Assert.Equal(RoadRules.Stand, stood.RoadCurrent);

        (await db.LordFalls.SingleAsync(f => f.GivenUp)).GivenUp = false;
        await db.SaveChangesAsync();
        var path = await Steps(db).PathAsync(realm, Player);
        Assert.Null(path.RoadCurrent);
        Assert.Equal(RoadRules.HeraldChapter, await RoadRecord.WalkedAsync(db, Player));
    }

    [Fact]
    public async Task ChapterVIII_PaysLate_AndNeverForBeingPassed()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db, road: Skipping(10));

        var path = await Steps(db).PathAsync(realm, Player);
        Assert.Equal(RoadRules.Matriarch, path.RoadCurrent);
        Assert.Equal(RoadRules.ChapterSixGlimmer, await HeldAsync(db, GlimmerRules.Name));
        Assert.Equal(0, await HeldAsync(db, GemRules.DeepGeode));
        Assert.Equal(7, await RoadRecord.WalkedAsync(db, Player)); // next season still explains it

        db.PlayerDelves.Add(new PlayerDelve { GameInstanceId = realm, UserId = Player, Deepest = RoadRules.ChampionAt });
        await RoadRecord.NoteAsync(db, realm, Player, RoadRules.Gem);
        await db.SaveChangesAsync();
        Assert.Null((await Steps(db).PathAsync(realm, Player)).RoadCurrent);
        await Steps(db).PathAsync(realm, Player);
        Assert.Equal(1, await HeldAsync(db, GemRules.DeepGeode));
        Assert.Equal(RoadRules.HeraldChapter, await RoadRecord.WalkedAsync(db, Player));
    }

    [Fact]
    public async Task JoiningAgain_WalksChaptersIXAndXAnew()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db, road: RoadTo(7), land: new[] { Seat(), TestWorld.OwnedBy(Player, "r1") });
        await db.AddPlayerSaveAsync(realm, Player, "{}");
        (await db.GameInstances.SingleAsync()).AccessType = GameInstanceAccessType.Public;
        await TravellerAsync(db, realm, 1, 1, 2, 3, 4, 5, 6);
        var waking = Waking(realm, 1, 1, fell: true);
        db.AddRange(waking, Attempt(waking, 1000), Fall(realm, 1),
            new RiftbornShare { WakingId = waking.Id, UserId = Player, Amount = 1000, Attempts = 1 });
        await db.SaveChangesAsync();
        Assert.Equal(RoadRules.StepsIn(false).Where(s => s.Chapter is 9 or 10).Select(s => s.Key), Beyond(await Steps(db).PathAsync(realm, Player)));

        Assert.Equal(RealmLeaveOutcome.Left, await new RealmDepartureService(db, _log, Gold(db), new FakeHubContext()).LeaveAsync(realm, Player));
        Assert.Equal(JoinOutcome.Joined, await new RealmMembershipService(db).JoinAsync(realm, Player));
        Assert.Single(await db.RiftbornShares.ToListAsync()); // what they did to it stays done
        await RoadRecord.NoteAsync(db, realm, Player, RoadTo(7).Split(','));
        (await db.FirstStepsProgress.SingleAsync()).Done += "," + string.Join(',', WholePath);
        await TravellerAsync(db, realm, 1); // the gate's first fight, or the first read of the road, makes a new row

        var path = await Steps(db).PathAsync(realm, Player);
        Assert.Empty(Beyond(path));
        Assert.Equal(RoadRules.Matriarch, path.RoadCurrent);
    }

    [Fact]
    public async Task Debug_CanLeaveChapterVIIIOpen()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db);
        await Steps(db).DebugCompleteToAsync(realm, Player, RoadRules.Beyond, passOver: true);
        Assert.Equal(RoadRules.TierFive, (await Steps(db).PathAsync(realm, Player)).RoadCurrent);
        await Steps(db).DebugCompleteToAsync(realm, Player, RoadRules.Matriarch, passOver: true);
        Assert.Equal(new[] { RoadRules.Matriarch }, (await RowAsync(db)).RoadKeys.Where(k => RoadRules.ChapterOf(k) == 8));
    }

    [PostgresFact]
    public async Task ChapterX_FinishedButNeverRead_GivesTheTitle_ThisSeasonAndTheNext()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var db = scratch.Context())
        {
            realm = await RealmAsync(db, road: Skipping(9));
            var waking = Waking(realm, 1, 1, fell: true);
            db.AddRange(waking, Attempt(waking, 1000), Fall(realm, 1));
            await db.AddPlayerSaveAsync(realm, Player, """{"Characters":[{"Id":"a","Level":3}]}""");
            var instance = await db.GameInstances.SingleAsync();
            instance.SeasonLengthDays = 7;
            instance.SeasonStartedAt = DateTime.UtcNow.AddDays(-8);
            db.SeasonScores.Add(new SeasonScore { GameInstanceId = realm, UserId = Player, SeasonNumber = 1, SettledPoints = 10, JoinedAt = instance.SeasonStartedAt });
            await db.SaveChangesAsync();
        }
        SeasonScoreService Scores(ApplicationDbContext db) => new(db, Gold(db), new WorldProvisioningService(db, NullLogger<WorldProvisioningService>.Instance),
            new FakeHubContext(), _log, NullLogger<SeasonScoreService>.Instance);
        await using (var db = scratch.Context()) Assert.True(await Scores(db).EnsureSeasonCurrentAsync(realm));

        await using var check = scratch.Context();
        Assert.Equal(10, (await check.SeasonResults.SingleAsync(r => r.UserId == Player)).RoadChapter);
        Assert.Equal(7, await RoadRecord.WalkedAsync(check, Player));
        Assert.Empty(await check.RiftbornAttempts.ToListAsync());
        Assert.Empty(await check.LordFalls.ToListAsync());
        var mine = Assert.Single((await Scores(check).StandingsAsync(realm)).Standings, e => e.UserId == Player);
        Assert.Equal((0, RoadRules.HeraldTitle), (mine.Chapter, mine.Title));
    }

    private static WorldRegionData InBases(WorldRegionData region)
    {
        region.RuleSet = WorldRuleSets.Bases;
        return region;
    }

    private static WorldRegionData[] ThreeOfBases() => new[]
    {
        InBases(Seat()), InBases(TestWorld.OwnedBy(Player, "won-1")), InBases(TestWorld.OwnedBy(Player, "won-2")),
    };

    [Fact]
    public async Task InABasesRealm_TheCampWaitsForItsOwnSteps()
    {
        using var db = TestDb.Create();
        var realm = await RealmAsync(db, road: "r-patrol", land: ThreeOfBases());

        var path = await Steps(db).PathAsync(realm, Player);
        Assert.True(path.Bases);
        Assert.Equal(new[] { RoadRules.Land, RoadRules.Patrol }, path.Road);
        Assert.Equal(RoadRules.Found, path.RoadCurrent);
        Assert.Null(path.Marches);

        await RoadRecord.NoteAsync(db, realm, Player, RoadRules.Found);
        await db.SaveChangesAsync();
        Assert.Equal(RoadRules.Walls, (await Steps(db).PathAsync(realm, Player)).RoadCurrent);

        await RoadRecord.NoteAsync(db, realm, Player, RoadRules.Walls);
        await db.SaveChangesAsync();
        path = await Steps(db).PathAsync(realm, Player);
        Assert.Equal(RoadRules.Marches, path.RoadCurrent);
        Assert.NotNull(path.Marches);
    }

    [Fact]
    public async Task TheWallsStep_BringsItsGoods_Once_EvenToWhoeverLeavesAndComesBack()
    {
        using var db = TestDb.Create();
        var realm = await RealmAsync(db, land: ThreeOfBases());
        await Steps(db).PathAsync(realm, Player);
        Assert.Equal(0, await HeldAsync(db, "Timber")); // the farm and the mine come first

        await RoadRecord.NoteAsync(db, realm, Player, RoadRules.Found);
        await db.SaveChangesAsync();
        for (int read = 0; read < 2; read++)
            Assert.Equal(RoadRules.Walls, (await Steps(db).PathAsync(realm, Player)).RoadCurrent);
        Assert.Equal(100, await HeldAsync(db, "Timber"));
        Assert.Equal(40, await HeldAsync(db, "Stone"));

        await RoadRecord.StripAsync(db, realm, Player);
        await db.SaveChangesAsync();
        Assert.Contains(FirstStepsService.WallsGoodsKey, (await RowAsync(db)).RoadKeys);
    }

    [Fact]
    public async Task TheWallsGoods_AreNotForWhoeverHasBuiltThem_NorForARealmWithoutBases()
    {
        using var db = TestDb.Create();
        var realm = await RealmAsync(db, road: $"{RoadRules.Found},{RoadRules.Walls}", land: ThreeOfBases());
        await Steps(db).PathAsync(realm, Player);
        Assert.Equal(0, await HeldAsync(db, "Timber"));

        using var old = TestDb.Create();
        var land = ThreeOfBases();
        foreach (var region in land) region.RuleSet = default;
        realm = await RealmAsync(old, road: RoadRules.Found, land: land);
        await Steps(old).PathAsync(realm, Player);
        Assert.Equal(0, await HeldAsync(old, "Timber"));
    }

    [Fact]
    public void TheWallsGoods_PayForAGate_SomePalisade_AndATower_WithAFarmRaised()
    {
        var bill = new Dictionary<string, int>();
        foreach (var kind in new[] { BuildKind.Gate, BuildKind.Palisade, BuildKind.Palisade, BuildKind.Palisade, BuildKind.ArcherTower })
            BuildingRules.Add(bill, BuildingRules.PriceOf(kind, 0));
        BuildingRules.Add(bill, BuildingRules.CostToRaise(BuildKind.Farm, 2, 0));
        Assert.All(bill, b => Assert.True(FirstStepsService.WallsGoods.Single(g => g.MaterialName == b.Key).Quantity >= b.Value, $"{b.Key} {b.Value}"));
    }

    [Fact]
    public async Task OneOfEachWorkOnTheMap_CountsInABasesRealmOnly_SpreadOverRegions()
    {
        foreach (var (bases, all) in new[] { (true, true), (true, false), (false, true) })
        {
            using var db = TestDb.Create();
            var land = ThreeOfBases();
            if (!bases) foreach (var region in land) region.RuleSet = default;
            var realm = await RealmAsync(db, land: land);
            await RealmLock.RunAsync(db, realm, async it =>
            {
                WorldRegionBlob.SetWorks(WorldRegionBlob.FindRegion(await it.LoadMapAsync(), "won-1")!, new[]
                {
                    new FoundedWork { Id = "won-1:w1", Kind = BuildKind.Farm }, new FoundedWork { Id = "won-1:w2", Kind = BuildKind.Mine },
                });
                if (all) WorldRegionBlob.SetWorks(WorldRegionBlob.FindRegion(await it.LoadMapAsync(), "won-2")!, new[]
                {
                    new FoundedWork { Id = "won-2:w1", Kind = BuildKind.Quarry }, new FoundedWork { Id = "won-2:w2", Kind = BuildKind.TimberStand },
                    new FoundedWork { Id = "won-2:w3", Kind = BuildKind.TrappingGround },
                });
                await it.SaveMapAsync(null);
            });
            Assert.Equal(!bases ? RoadRules.Fortify : all ? RoadRules.Walls : RoadRules.Found, (await Steps(db).PathAsync(realm, Player)).RoadCurrent);
        }
    }

    [Fact]
    public async Task Debug_JumpsAlongTheRealmsOwnRoad()
    {
        using var db = TestDb.Create();
        var realm = await RealmAsync(db, land: ThreeOfBases());
        Assert.Equal(0, await Steps(db).DebugCompleteToAsync(realm, Player, RoadRules.Fortify));
        Assert.Equal(4, await Steps(db).DebugCompleteToAsync(realm, Player, RoadRules.Patrol));
        Assert.Equal(new[] { RoadRules.Land, RoadRules.Found, RoadRules.Walls, RoadRules.Patrol }, (await RowAsync(db)).RoadKeys);
    }

    [Fact]
    public void TheRewards_AreMaterialsThatHelpWithTheNextChapter()
    {
        var dark = RoadRules.Reward(7);
        Assert.Equal(RiftEmpowerRules.Cost(3), RiftEmpowerRules.Power(
            dark.Single(g => g.MaterialName == RiftEmpowerRules.MinorCrystal).Quantity, dark.Single(g => g.MaterialName == RiftEmpowerRules.MajorCrystal).Quantity, 0));
        foreach (int chapter in RoadRules.RewardedChapters)
            Assert.All(RoadRules.Reward(chapter), g => Assert.True(g.Quantity > 0, g.MaterialName));
        Assert.Empty(RoadRules.Reward(5)); // with the Marches' win
    }

    [Fact]
    public void ThingsAppearWithTheirChapter_NeverTakenFromWhoeverHadThem()
    {
        Assert.True(RoadRules.IsHidden(RoadRules.GreatRifts, finished: 5, finishedBefore: 0, keepsAll: false));
        Assert.False(RoadRules.IsHidden(RoadRules.GreatRifts, 6, 0, false));
        Assert.False(RoadRules.IsHidden(RoadRules.GreatRifts, 0, 6, false), "a chapter finished in another season shows what it opens");
        Assert.False(RoadRules.IsHidden(RoadRules.GreatRifts, 0, 0, keepsAll: true));
        Assert.False(RoadRules.IsHidden(RoadRules.Fortifying, 4, 0, false));
        Assert.True(RoadRules.IsHidden(RoadRules.Fortifying, 3, 0, false));
        Assert.False(RoadRules.IsHidden("letters", 0, 0, false));
    }

    // -----------------------------------------------------------------
    // Reading it
    // -----------------------------------------------------------------

    [Fact]
    public async Task AFinishedPath_StaysFinished_AndTheRoadBeginsWhereItStops()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db);

        var path = await Steps(db).PathAsync(realm, Player);

        Assert.Null(path.Current);
        Assert.True(path.ChestOpened);
        Assert.Equal(WholePath, path.Done);
        Assert.Empty(path.Road);
        Assert.Equal(RoadRules.Land, path.RoadCurrent);
        Assert.Equal(1, path.RoadLand);
    }

    [Fact]
    public async Task UntilThePathIsDone_TheRoadIsNotAskedFor_ButWhatWasDoneEarlyIsKept()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db, walked: false, account: 0, land: new[] { Seat(overrun: true) });
        db.PlayerOtherWorlds.Add(new PlayerOtherWorld { GameInstanceId = realm, UserId = Player, World = "earth" });
        await RoadRecord.NoteAsync(db, realm, Player, RoadRules.Geode);
        await db.SaveChangesAsync();

        var path = await Steps(db).PathAsync(realm, Player);

        Assert.Equal(GuidedPathRules.WalkSeat, path.Current);
        Assert.Null(path.RoadCurrent);
        Assert.Equal(new[] { RoadRules.Geode }, path.Road);
    }

    [Fact]
    public async Task EveryFact_IsReadFromWhatTheSeasonHolds_AndWrittenDown()
    {
        await using var db = TestDb.Create();
        var hard = TestWorld.Region("r9", 3, 0, tier: 3);
        var realm = await RealmAsync(db, land: new[] { Seat(), TestWorld.OwnedBy(Player, "r1"), Wild("r2", 1, 0, broken: 2, cleansed: true), hard });
        string earth = OtherWorldRules.Key(OtherWorld.Earth);
        var rift = new Rift { GameInstanceId = realm, SeasonNumber = 1, Kind = RiftKind.Great, RegionId = "r9" };
        db.AddRange(rift,
            new RegionFortification { GameInstanceId = realm, UserId = Player, RegionId = "r0" },
            new PlayerParty { GameInstanceId = realm, UserId = Player, Name = "Roads", AutoMode = true, AutoOrder = AutoOrder.Patrol },
            new PlayerOtherWorld { GameInstanceId = realm, UserId = Player, World = earth },
            new PlayerDelve { GameInstanceId = realm, UserId = Player, Deepest = 20 });
        for (int place = 0; place <= RiftRules.HeartIndex; place++)
            db.PlayerSiteClears.Add(new PlayerSiteClear { GameInstanceId = realm, UserId = Player, SiteId = RiftRules.SiteId(rift.Id.ToString(), place) });
        await db.SaveChangesAsync();
        var piece = new StateManagement.Models.ItemSaveData
        {
            Id = "blade", ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon, ItemCount = 1,
            ExplicitAttributes = new List<ItemExplicitAttribute> { GemRules.LineOf("Garnet") },
        };
        await new ItemLedgerService(db, _log, NullLogger<ItemLedgerService>.Instance).GrantAsync(realm, Player, new[] { piece }, "test");

        var path = await Steps(db).PathAsync(realm, Player);

        Assert.False(path.Bases);
        Assert.Equal(RoadRules.StepsIn(bases: false).Where(s => s.Chapter <= 8).Select(s => s.Key)
            .Except(new[] { RoadRules.Marches, RoadRules.Geode, RoadRules.Champion }), path.Road);
        Assert.Equal(RoadRules.Marches, path.RoadCurrent);
        Assert.Equal(RoadRules.LandNeeded, path.RoadLand);

        // It stays, whatever the realm shows afterwards.
        db.PlayerParties.RemoveRange(db.PlayerParties);
        db.PlayerOtherWorlds.RemoveRange(db.PlayerOtherWorlds);
        db.PlayerSiteClears.RemoveRange(db.PlayerSiteClears);
        await db.SaveChangesAsync();
        Assert.Equal(path.Road, (await Steps(db).PathAsync(realm, Player)).Road);
    }

    [Theory]
    [InlineData("{\"Gem\":\"Garnet\"}", 20, true)]
    [InlineData("{\"Gem\": \"Garnet\"}", 20, true)] // as Postgres writes a piece that a migration changed
    [InlineData("{\"Gem\":null}", 20, false)]
    [InlineData("{\"Gem\":\"Garnet\"}", 19, false)] // not asked until the Matriarch has fallen
    public async Task AGemSetBeforeTheRoad_IsFoundInTheLedger(string item, int deepest, bool found)
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db);
        db.PlayerDelves.Add(new PlayerDelve { GameInstanceId = realm, UserId = Player, Deepest = deepest });
        db.ItemGrants.Add(new ItemGrant { GameInstanceId = realm, UserId = Player, ItemId = "blade", ItemJson = item });
        await db.SaveChangesAsync();

        Assert.Equal(found, (await Steps(db).PathAsync(realm, Player)).Road.Contains(RoadRules.Gem));
    }

    [Fact]
    public async Task AFightWonAtTheRiftbornsGate_CountsAsTheGreatRiftsOwn()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db);
        db.RiftbornTravellers.Add(new RiftbornTraveller { GameInstanceId = realm, SeasonNumber = 1, UserId = Player, GateWon = 0b011 });
        await db.SaveChangesAsync();

        Assert.Equal(new[] { RoadRules.Breach, RoadRules.Hollow }, (await Steps(db).PathAsync(realm, Player)).Road);
    }

    [Fact]
    public async Task ALesserRift_OrOneOnSoftLand_IsNoBreach()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db, land: new[] { Seat(), TestWorld.Region("r9", 3, 0, tier: 2), TestWorld.Region("r8", 4, 0, tier: 4) });
        foreach (var rift in new[]
                 {
                     new Rift { GameInstanceId = realm, SeasonNumber = 1, Kind = RiftKind.Great, RegionId = "r9" },
                     new Rift { GameInstanceId = realm, SeasonNumber = 1, Kind = RiftKind.Lesser, RegionId = "r8" },
                 })
        {
            db.Rifts.Add(rift);
            db.PlayerSiteClears.Add(new PlayerSiteClear { GameInstanceId = realm, UserId = Player, SiteId = RiftRules.SiteId(rift.Id.ToString(), 0) });
        }
        await db.SaveChangesAsync();

        Assert.Empty((await Steps(db).PathAsync(realm, Player)).Road);
    }

    [Fact]
    public async Task LandLostOrGrownWild_StillCounts()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db, land: new[] { Seat(), TestWorld.OwnedBy(Player, "r1"), TestWorld.OwnedBy(Player, "r2") });
        await Steps(db).PathAsync(realm, Player); // three held: but suppose they were lost before anybody looked
        (await db.FirstStepsProgress.SingleAsync()).Road = "";
        await db.SaveChangesAsync();

        await RealmLock.RunAsync(db, realm, async held =>
        {
            var map = await held.LoadMapAsync();
            WorldRegionBlob.CaptureWrecked(WorldRegionBlob.FindRegion(map, "r1")!, TestIds.Rival, "Rival", DateTime.UtcNow);
            WorldRegionBlob.Lapse(WorldRegionBlob.FindRegion(map, "r2")!, 1);
            await held.SaveMapAsync(null);
        });

        Assert.Equal(new[] { "r1", "r2" }, RoadRules.LandIn((await RowAsync(db)).RoadKeys).Order());
        var path = await Steps(db).PathAsync(realm, Player);
        Assert.Contains(RoadRules.Land, path.Road);
        Assert.DoesNotContain(path.Road, k => !RoadRules.IsStep(k));
    }

    // -----------------------------------------------------------------
    // Paying it
    // -----------------------------------------------------------------

    [Fact]
    public async Task AChapter_IsPaidOnce_InItsTurn()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db, road: RoadTo(6).Replace(RoadRules.Marches + ",", ""));

        await Steps(db).PathAsync(realm, Player);
        Assert.Equal(0, await HeldAsync(db, GlimmerRules.Name)); // chapter VI is done, but V is not

        await RoadRecord.NoteAsync(db, realm, Player, RoadRules.Marches);
        await db.SaveChangesAsync();
        await Steps(db).PathAsync(realm, Player);
        await Steps(db).PathAsync(realm, Player);

        Assert.Equal(RoadRules.ChapterSixGlimmer, await HeldAsync(db, GlimmerRules.Name));
        Assert.Equal(6, await RoadRecord.WalkedAsync(db, Player));
    }

    [PostgresFact]
    public async Task TwoReadsAtOnce_PayAChapterOnce_OnPostgres()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await RealmAsync(seed, road: RoadTo(8));

        await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            await using var db = scratch.Context();
            await Steps(db).PathAsync(realm, Player);
        }));

        await using var check = scratch.Context();
        Assert.Equal(RoadRules.ChapterSixGlimmer, await HeldAsync(check, GlimmerRules.Name));
        Assert.Equal(1, await HeldAsync(check, GemRules.DeepGeode));
        Assert.Equal(RoadRules.ChapterEightShards, await HeldAsync(check, RiftLoot.ShardName));
        Assert.Equal(8, await RoadRecord.WalkedAsync(check, Player));
    }

    [PostgresFact]
    public async Task AGrantThatFails_LeavesNothingWritten_AndTheNextReadPays()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await RealmAsync(seed, road: RoadTo(6));

        // The first save writes the key down, the second is the grant.
        await using (var db = scratch.Context(new FailsAt(2)))
            Assert.Equal(RoadRules.Breach, (await Steps(db).PathAsync(realm, Player)).RoadCurrent);
        await using (var between = scratch.Context())
        {
            Assert.Equal(0, await HeldAsync(between, GlimmerRules.Name));
            Assert.DoesNotContain(RoadRules.RewardKey(6), (await RowAsync(between)).RoadKeys);
        }

        await using var next = scratch.Context();
        await Steps(next).PathAsync(realm, Player);
        Assert.Equal(RoadRules.ChapterSixGlimmer, await HeldAsync(next, GlimmerRules.Name));
    }

    [PostgresFact]
    public async Task AChestWhoseGrantFails_IsNotOpened()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context())
        {
            realm = await RealmAsync(seed);
            (await seed.FirstStepsProgress.SingleAsync()).ChestOpenedAt = null;
            await seed.SaveChangesAsync();
        }

        await using (var db = scratch.Context(new FailsAt(2)))
            await Assert.ThrowsAsync<InvalidOperationException>(() => Steps(db).OpenChestAsync(realm, Player));
        await using var again = scratch.Context();
        Assert.Equal(FirstStepsError.None, (await Steps(again).OpenChestAsync(realm, Player)).Error);
        Assert.Equal(FirstStepsError.AlreadyOpened, (await Steps(again).OpenChestAsync(realm, Player)).Error);
        Assert.Equal(1, await again.ItemGrants.CountAsync());
    }

    [PostgresFact]
    public async Task ALogin_DoesNotPutAnOlderNumberBack()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        await using (var seed = scratch.Context()) await RealmAsync(seed);
        await using var login = scratch.Context();
        var account = await login.Users.SingleAsync(u => u.Id == Player);
        await using (var road = scratch.Context()) await RoadRecord.RaiseAsync(road, Player, 7);

        // What UserManager does: the whole account, as it was read.
        account.LastLoginAt = DateTime.UtcNow;
        login.Users.Update(account);
        await login.SaveChangesAsync();

        await using var check = scratch.Context();
        Assert.Equal(7, await RoadRecord.WalkedAsync(check, Player));
        await RoadRecord.RaiseAsync(check, Player, 5);
        Assert.Equal(7, await RoadRecord.WalkedAsync(check, Player));
    }

    // -----------------------------------------------------------------
    // Lessons are learned once
    // -----------------------------------------------------------------

    [Fact]
    public async Task AReturningPlayer_HasOnlyTheDeedsLeft_AndIsPaidAsThoseAreDone()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db, walked: false, account: 6, land: new[] { Seat(overrun: true), Wild("r1", 1, 0) });

        var path = await Steps(db).PathAsync(realm, Player);
        Assert.Equal(6, path.ChaptersBefore);
        Assert.False(path.KeepsAll);
        Assert.Equal(GuidedPathRules.Deeds, WholePath.Except(path.Done));
        Assert.Equal(GuidedPathRules.Reclaim, path.Current);
        Assert.Equal(0, await HeldAsync(db, ResourceNodeRules.Grain)); // not for nothing, in a realm just entered

        await Steps(db).RecordAsync(realm, Player, GuidedPathRules.Reclaim);
        Assert.Equal(GuidedPathRules.Claim, (await Steps(db).PathAsync(realm, Player)).Current);
        Assert.Equal(GuidedPathRules.ChapterTwoGrain, await HeldAsync(db, ResourceNodeRules.Grain));

        await Steps(db).RecordAsync(realm, Player, GuidedPathRules.Claim);
        Assert.Equal(GuidedPathRules.Chest, (await Steps(db).PathAsync(realm, Player)).Current);
        Assert.Equal(FirstStepsError.None, (await Steps(db).OpenChestAsync(realm, Player)).Error);
        Assert.Equal(RoadRules.Land, (await Steps(db).PathAsync(realm, Player)).RoadCurrent);
    }

    [Fact]
    public async Task FinishingAChapterElsewhere_ChangesNothingHalfwayThroughThisOne()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db, walked: false, account: 0, land: new[] { Seat(overrun: true) });
        await Steps(db).RecordAsync(realm, Player, GuidedPathRules.WalkSeat);
        await RoadRecord.RaiseAsync(db, Player, 5);

        var path = await Steps(db).PathAsync(realm, Player);
        Assert.Equal(0, path.ChaptersBefore);
        Assert.Equal(GuidedPathRules.SeatBands, path.Current);
    }

    [Fact]
    public async Task ACrossingSeen_IsKeptOnce_AndTheNextSeasonPlaysItAgain()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db, road: RoadTo(6), land: new[] { Seat() });
        Assert.Empty((await Steps(db).PathAsync(realm, Player)).Seen!);

        await Steps(db).SawAsync(realm, Player, OtherWorld.Riftborn);
        await Steps(db).SawAsync(realm, Player, OtherWorld.Riftborn);
        var path = await Steps(db).PathAsync(realm, Player);
        Assert.Equal(new[] { OtherWorldRules.Key(OtherWorld.Riftborn) }, path.Seen);
        Assert.Contains(RoadRules.Land, path.Road);   // nothing else of the record is touched

        await FirstStepsService.ResetRealmAsync(db, realm);
        await db.SaveChangesAsync();
        Assert.Empty((await Steps(db).PathAsync(realm, Player)).Seen!);
    }

    [Fact]
    public void WhatAChapterFinishedBeforeOpens_IsOpen()
    {
        Assert.True(GuidedPathRules.IsLocked(GuidedPathRules.Tavern, Array.Empty<string>()));
        Assert.False(GuidedPathRules.IsLocked(GuidedPathRules.Tavern, Array.Empty<string>(), chaptersBefore: 2));
        Assert.True(GuidedPathRules.IsLocked(GuidedPathRules.Raids, Array.Empty<string>(), chaptersBefore: 3));
        Assert.False(GuidedPathRules.IsLocked(GuidedPathRules.Raids, Array.Empty<string>(), chaptersBefore: 4));
    }

    [Fact]
    public async Task LeavingAndJoiningAgain_StartsTheRoadOver_AndPaysNothingTwice()
    {
        await using var db = TestDb.Create();
        var realm = await RealmAsync(db, road: RoadTo(6), land: new[] { Seat(), TestWorld.OwnedBy(Player, "r1") });
        await db.AddPlayerSaveAsync(realm, Player, "{}");
        (await db.GameInstances.SingleAsync()).AccessType = GameInstanceAccessType.Public;
        (await db.FirstStepsProgress.SingleAsync()).KeepsAll = true;
        await db.SaveChangesAsync();
        await Steps(db).PathAsync(realm, Player);
        Assert.Equal(RoadRules.ChapterSixGlimmer, await HeldAsync(db, GlimmerRules.Name));
        await Steps(db).SawAsync(realm, Player, OtherWorld.Riftborn);

        Assert.Equal(RealmLeaveOutcome.Left, await new RealmDepartureService(db, _log, Gold(db), new FakeHubContext()).LeaveAsync(realm, Player));

        var left = await RowAsync(db);
        // A crossing seen stays seen: joining again does not play it over.
        Assert.Equal(new[] { RoadRules.RewardKey(6), RoadRecord.SeenKey(OtherWorld.Riftborn) }, left.RoadKeys); // nor the land they left behind
        Assert.Equal(GuidedPathRules.RewardedChapters.Select(GuidedPathRules.RewardKey), left.DoneSteps);
        Assert.NotNull(left.ChestOpenedAt);

        Assert.Equal(JoinOutcome.Joined, await new RealmMembershipService(db).JoinAsync(realm, Player));
        var back = await RowAsync(db);
        Assert.Equal((6, false), (back.ChaptersBefore, back.KeepsAll));

        await RoadRecord.NoteAsync(db, realm, Player, RoadTo(6).Split(','));
        (await db.FirstStepsProgress.SingleAsync()).Done += "," + string.Join(',', WholePath);
        await db.SaveChangesAsync();
        await Steps(db).PathAsync(realm, Player);
        Assert.Equal(0, await HeldAsync(db, GlimmerRules.Name)); // what they were paid went with the realm, and is not paid again
        Assert.Equal(FirstStepsError.AlreadyOpened, (await Steps(db).OpenChestAsync(realm, Player)).Error);
    }

    [PostgresFact]
    public async Task JoiningAgainTwiceAtOnce_IsNoError()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context())
        {
            realm = await RealmAsync(seed);
            (await seed.GameInstances.SingleAsync()).AccessType = GameInstanceAccessType.Public;
            (await seed.FirstStepsProgress.SingleAsync()).KeepsAll = true; // so that both change the row they left behind
            await seed.SaveChangesAsync();
        }
        async Task<JoinOutcome> JoinAsync()
        {
            await using var db = scratch.Context();
            return await new RealmMembershipService(db).JoinAsync(realm, Player);
        }

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(JoinAsync)));

        Assert.Single(outcomes, JoinOutcome.Joined);
        Assert.Equal(3, outcomes.Count(o => o == JoinOutcome.AlreadyMember));
    }

    // -----------------------------------------------------------------
    // The season's close
    // -----------------------------------------------------------------

    [PostgresFact]
    public async Task TheClose_ReadsTheOpenEarthKingdomForTheRoad_ThenLocksItAgain()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var db = scratch.Context())
        {
            // The Envoy talked to, the gate open, and the step never read: the close counts it from the open kingdom.
            realm = await RealmAsync(db, road: RoadTo(6).Replace("," + RoadRules.Envoy, ""));
            db.PlayerDelves.Add(new PlayerDelve { GameInstanceId = realm, UserId = Player, Deepest = 10 });
            db.PlayerOtherWorlds.Add(new PlayerOtherWorld { GameInstanceId = realm, UserId = Player, World = OtherWorldRules.Key(OtherWorld.Earth) });
            await db.AddPlayerSaveAsync(realm, Player, """{"Characters":[{"Id":"a","Level":3}]}""");
            var instance = await db.GameInstances.SingleAsync();
            instance.SeasonLengthDays = 7;
            instance.SeasonStartedAt = DateTime.UtcNow.AddDays(-8);
            db.SeasonScores.Add(new SeasonScore { GameInstanceId = realm, UserId = Player, SeasonNumber = 1, SettledPoints = 10, JoinedAt = instance.SeasonStartedAt });
            await db.SaveChangesAsync();
        }

        await using (var db = scratch.Context())
            Assert.True(await new SeasonScoreService(db, Gold(db), new WorldProvisioningService(db, NullLogger<WorldProvisioningService>.Instance),
                new FakeHubContext(), _log, NullLogger<SeasonScoreService>.Instance).EnsureSeasonCurrentAsync(realm));

        await using var check = scratch.Context();
        var result = await check.SeasonResults.SingleAsync(r => r.UserId == Player);
        Assert.False(result.FullReset);
        Assert.Equal(6, result.RoadChapter);
        // Even an ordinary close locks it again: each season it is earned again (Mike, 2026-12-18, long-road §8).
        Assert.Empty(await check.PlayerOtherWorlds.ToListAsync());
    }

    [PostgresFact]
    public async Task TheStandings_ShowHowFarEachPlayerHasCome_ByTheRecord()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var db = scratch.Context())
        {
            realm = await RealmAsync(db, road: RoadTo(5));
            await db.AddPlayerSaveAsync(realm, Player, """{"Characters":[{"Id":"a","Level":3}]}""");
            db.SeasonScores.Add(new SeasonScore { GameInstanceId = realm, UserId = Player, SeasonNumber = 1, SettledPoints = 10, JoinedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        await using var read = scratch.Context();
        var standings = await new SeasonScoreService(read, Gold(read), new WorldProvisioningService(read, NullLogger<WorldProvisioningService>.Instance),
            new FakeHubContext(), _log, NullLogger<SeasonScoreService>.Instance).StandingsAsync(realm);
        var mine = Assert.Single(standings.Standings, e => e.UserId == Player);
        Assert.Equal(5, mine.Chapter);
        Assert.Null(mine.Title);
        Assert.All(standings.Standings.Where(e => e.UserId != Player), e => Assert.Equal(0, e.Chapter));
    }

    [Fact]
    public void TheTitle_IsForChapterX_ThisSeasonOrTheLast()
    {
        Assert.Null(RoadRules.TitleFor(RoadRules.HeraldChapter - 1, null));
        Assert.Equal(RoadRules.HeraldTitle, RoadRules.TitleFor(RoadRules.HeraldChapter, null));
        Assert.Equal(RoadRules.HeraldTitle, RoadRules.TitleFor(0, RoadRules.HeraldChapter));
        Assert.Null(RoadRules.TitleFor(3, 9));
    }

    [PostgresFact]
    public async Task TheClose_KeepsHowFarTheRoadWent_ReadOrNot()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var db = scratch.Context())
        {
            // Chapter VI's last step is at checkpoint 10, reached just before the bell and never read.
            realm = await RealmAsync(db, road: RoadTo(6).Replace("," + RoadRules.Foreman, ""));
            db.PlayerDelves.Add(new PlayerDelve { GameInstanceId = realm, UserId = Player, Deepest = 10 });
            db.FirstStepsProgress.Add(new FirstStepsProgress { GameInstanceId = realm, UserId = TestIds.Owner, Done = string.Join(',', GuidedPathRules.StepsOf(1)) });
            foreach (var user in new[] { Player, TestIds.Owner }) await db.AddPlayerSaveAsync(realm, user, """{"Characters":[{"Id":"a","Level":3}]}""");
            var instance = await db.GameInstances.SingleAsync();
            instance.SeasonLengthDays = 7;
            instance.SeasonStartedAt = DateTime.UtcNow.AddDays(-8);
            foreach (var user in new[] { Player, TestIds.Owner })
                db.SeasonScores.Add(new SeasonScore { GameInstanceId = realm, UserId = user, SeasonNumber = 1, SettledPoints = 10, JoinedAt = instance.SeasonStartedAt });
            await db.SaveChangesAsync();
        }

        await using (var db = scratch.Context())
            Assert.True(await new SeasonScoreService(db, Gold(db), new WorldProvisioningService(db, NullLogger<WorldProvisioningService>.Instance),
                new FakeHubContext(), _log, NullLogger<SeasonScoreService>.Instance).EnsureSeasonCurrentAsync(realm));

        await using var check = scratch.Context();
        Assert.Equal(6, (await check.SeasonResults.SingleAsync(r => r.UserId == Player)).RoadChapter);
        Assert.Equal(1, (await check.SeasonResults.SingleAsync(r => r.UserId == TestIds.Owner)).RoadChapter);
        Assert.Equal(6, await RoadRecord.WalkedAsync(check, Player));
        Assert.Empty(await check.FirstStepsProgress.ToListAsync());

        // The new season: nothing of the old road, and no lessons.
        var path = await Steps(check).PathAsync(realm, Player);
        Assert.Equal((6, 0), (path.ChaptersBefore, path.Road.Count));
    }

    [PostgresFact]
    public async Task AReadThatMeetsTheBell_WritesNothingIntoTheNewSeason()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm;
        await using (var seed = scratch.Context()) realm = await RealmAsync(seed, walked: false, account: 0);
        await using var db = scratch.Context();
        db.AskedIn = (realm, 1); // as the season's filter marks a request
        await using (var close = scratch.Context())
        {
            (await close.GameInstances.SingleAsync()).SeasonNumber = 2;
            await close.SaveChangesAsync();
        }

        await Assert.ThrowsAsync<SeasonTurnedException>(() => Steps(db).PathAsync(realm, Player));
        await using var check = scratch.Context();
        Assert.Empty(await check.FirstStepsProgress.ToListAsync());
    }
}
