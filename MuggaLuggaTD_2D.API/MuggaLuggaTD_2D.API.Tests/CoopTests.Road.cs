using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>The party on THE ROAD (design party §7, Unity repo): what a win counts for, the doors, the lead lent for one fight, the party's next fight.</summary>
public partial class CoopTests
{
    /// <summary>The host's land made hard enough for its rift to count for the road.</summary>
    private static async Task HardLandAsync(Rig rig)
    {
        await using var db = rig.Db();
        await RealmLock.RunAsync(db, rig.Realm, async realm =>
        {
            var world = (await realm.LoadMapAsync())!;
            WorldRegionBlob.FindRegion(world, rig.HostLand.RegionId)!["Tier"] = RiftRules.GreatLeastTier;
            await realm.SaveMapAsync(hub: null);
        });
        Assert.Equal(RiftRules.GreatLeastTier, (await rig.RegionAsync(rig.HostLand.RegionId)).Tier);
    }

    /// <summary>The opening chapters walked, and the road's up to the end of <paramref name="chapter"/> with <paramref name="more"/> steps.</summary>
    private static async Task WalkedAsync(Rig rig, string id, int chapter, params string[] more)
    {
        await using var db = rig.Db();
        db.FirstStepsProgress.RemoveRange(db.FirstStepsProgress.Where(p => p.UserId == id));
        await db.SaveChangesAsync();
        db.FirstStepsProgress.Add(new FirstStepsProgress
        {
            GameInstanceId = rig.Realm, UserId = id, ChestOpenedAt = DateTime.UtcNow, Done = string.Join(',', GuidedPathRules.Steps.Select(s => s.Key)),
            Road = string.Join(',', RoadRules.Steps.Where(s => s.Chapter <= chapter).Select(s => s.Key).Concat(more)),
        });
        await db.SaveChangesAsync();
    }

    private static async Task ClearAsync(Rig rig, string id, string site)
    {
        await using var db = rig.Db();
        db.PlayerSiteClears.Add(new PlayerSiteClear { GameInstanceId = rig.Realm, UserId = id, SiteId = site, LastClearedAt = DateTime.UtcNow.AddHours(-1) });
        await db.SaveChangesAsync();
    }

    private static string PlaceOf(string riftSite, int place)
    {
        RiftRules.TryParseSiteId(riftSite, out var key, out _);
        return RiftRules.SiteId(key, place);
    }

    [Theory]
    [InlineData(RoadRules.Hollow, new[] { RoadRules.Breach }, RoadRules.Hollow, PartyDeeds.Counts)]
    [InlineData(RoadRules.Hollow, new string[0], RoadRules.Breach, PartyDeeds.Kept)]
    [InlineData(RoadRules.Hollow, new[] { RoadRules.Breach, RoadRules.Hollow }, RoadRules.Heart, PartyDeeds.Pay)]
    [InlineData(RoadRules.Hollow, new string[0], null, PartyDeeds.Kept)]                       // the road has not begun
    [InlineData(RoadRules.Matriarch, new[] { RoadRules.Beyond }, RoadRules.TierFive, PartyDeeds.Counts)]   // a chapter passed over pays whenever it is done
    [InlineData(null, new string[0], RoadRules.Breach, PartyDeeds.Pay)]
    public void Worth_IsWhatTheStepIsToThisPlayer(string? step, string[] done, string? current, string worth) =>
        Assert.Equal(worth, PartyDeeds.Worth(step, done, current));

    [Fact]
    public void EverySharedPlaceAndDepth_IsAStepOfTheRoad()
    {
        Assert.All(Enumerable.Range(0, RiftbornWorldRules.GatePlaces), p => Assert.Equal(7, RoadRules.ChapterOf(PartyDeeds.StepOfPlace(p))));
        Assert.Null(PartyDeeds.StepOfPlace(RiftbornWorldRules.GatePlaces));
        Assert.All(PartyDeeds.Depths, d => Assert.Contains(d.Step, RoadRules.Derived(new RoadRules.Facts { Deepest = d.Depth })));
        Assert.Null(PartyDeeds.StepOfDepth(7));
        Assert.All(Enumerable.Range(1, RiftbornWorldRules.RegionsPerRoad), n => Assert.Equal(9, RoadRules.ChapterOf(PartyDeeds.StepOfRoadRegion(n))));
    }

    [Fact]
    public async Task TheLobby_SaysWhatAWinDoes_SeatBySeat()
    {
        var rig = await Rig.CreateAsync();
        await HardLandAsync(rig);
        string breach = await rig.RiftForHostAsync();
        string hollow = PlaceOf(breach, 1);
        await ClearAsync(rig, Host, breach);
        await ClearAsync(rig, Fourth, hollow);
        await WalkedAsync(rig, Host, 6);
        await WalkedAsync(rig, Guest, 6);
        await WalkedAsync(rig, Fourth, 6);
        await rig.PartyAsync(Host, Guest, Stranger, Fourth);

        var room = Good(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Rift, hollow)));
        Assert.Equal(new CoopWorthDto(PartyDeeds.Counts, RoadRules.Hollow, RoadRules.Hollow), room.Seats[0].Worth);
        Assert.Equal(new CoopWorthDto(PartyDeeds.Kept, RoadRules.Hollow, RoadRules.Breach), CallOf(room, Guest).Worth);
        Assert.Equal((PartyDeeds.Kept, RoadRules.Hollow), (CallOf(room, Stranger).Worth!.Worth, CallOf(room, Stranger).Worth!.Step));   // still in the opening chapters
        Assert.False(RoadRules.IsStep(CallOf(room, Stranger).Worth!.Current));
        Assert.Equal(new CoopWorthDto(PartyDeeds.Pay, RoadRules.Hollow, RoadRules.Breach), CallOf(room, Fourth).Worth);
        room = Good(await rig.JoinAsync(room.Id));
        Assert.Equal(PartyDeeds.Kept, room.Seats[1].Worth!.Worth);   // it goes with them to their seat
    }

    [Fact]
    public async Task WhatIsTheLeadersAlone_IsPayOnlyForTheRest()
    {
        var rig = await Rig.CreateAsync();
        async Task Is(string kind, string target, CoopWorthDto? leader)
        {
            var room = Good(await rig.OpenAsync(rig.Fight(kind, target)));
            Assert.Equal(leader, room.Seats[0].Worth);
            Assert.Equal(new CoopWorthDto(PartyDeeds.Pay), CallOf(room, Guest).Worth);
        }
        await Is(CoopRules.Kinds.Site, await rig.SiteForHostAsync(), null);
        await Is(CoopRules.Kinds.Rift, await rig.RiftForHostAsync(), null);   // land too easy for the road
        await Is(CoopRules.Kinds.Marches, await rig.MarchesForHostAsync(), new CoopWorthDto(PartyDeeds.Counts, RoadRules.Marches));
        await Is(CoopRules.Kinds.Road, await rig.RoadForHostAsync(), new CoopWorthDto(PartyDeeds.Counts, RoadRules.TierFive));
        await Is(CoopRules.Kinds.Sovereign, await FirstSiteAsync(rig), new CoopWorthDto(PartyDeeds.Counts, RoadRules.Fall));
    }

    [Fact]
    public async Task AHeartWorthNoStep_StillSaysTheChestIsTheirs_UntilTheyHaveIt()
    {
        var rig = await Rig.CreateAsync();
        await rig.PartyAsync(Host, Guest, Stranger);
        string heart = await rig.RiftForHostAsync(index: RiftRules.HeartIndex);
        foreach (int place in new[] { 0, 1 }) await ClearAsync(rig, Host, PlaceOf(heart, place));
        Assert.True(RiftRules.TryParseSiteId(heart, out var id, out _));
        await using (var db = rig.Db())
        {
            db.RiftContributions.Add(new RiftContribution { RiftId = Guid.Parse(id), UserId = Stranger, ChestRarity = Enums.ItemRarityTypes.Rare });
            await db.SaveChangesAsync();
        }
        var room = Good(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Rift, heart)));   // land too easy for the road
        Assert.Equal(new CoopWorthDto(PartyDeeds.Pay, Chest: true), CallOf(room, Guest).Worth);
        Assert.Equal(new CoopWorthDto(PartyDeeds.Pay), CallOf(room, Stranger).Worth);
    }

    [Fact]
    public async Task ALegBetweenTheRoadsCheckpoints_CountsForWhoeverHasNotBeenThere()
    {
        var rig = await Rig.CreateAsync();
        await using (var db = rig.Db())
        {
            db.PlayerDelves.Add(new PlayerDelve { GameInstanceId = rig.Realm, UserId = Guest, Deepest = 2 });
            await db.SaveChangesAsync();
        }
        var room = Good(await rig.OpenAsync(rig.Fight(1)));
        Assert.Equal(new CoopWorthDto(PartyDeeds.Counts), room.Seats[0].Worth);
        Assert.Equal(new CoopWorthDto(PartyDeeds.Pay), CallOf(room, Guest).Worth);
    }

    [Fact]
    public async Task NobodyIsCalledPastADoorTheyHaveNotOpened_AndTheHeroesAreSplitWithoutThem()
    {
        var rig = await Rig.CreateAsync();
        await rig.PartyAsync(Host, Guest, Stranger);
        string road = await rig.RoadForHostAsync();
        await using (var db = rig.Db())
        {
            await new RiftbornWorldService(db, new FakeSessionLog(), rig.Hub).DebugSetWonAsync(rig.Realm, Guest, 2);   // the Heart is left
            db.PlayerOtherWorlds.RemoveRange(db.PlayerOtherWorlds.Where(w => w.UserId == Guest));
            await db.SaveChangesAsync();
        }
        rig.Hub.Sent.Clear();
        var room = Good(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Road, road)));
        var shut = CallOf(room, Guest);
        Assert.Equal((CoopCallState.Cannot, true, (CoopWorthDto?)null), (shut.State, shut.Door, shut.Worth));
        Assert.Contains("Riftborn", shut.WhyNot);
        Assert.False(CallOf(room, Stranger).Door);
        Assert.Equal(2, room.GuestHeroes);   // two can fight, so two each
        Assert.DoesNotContain(rig.Hub.Sent, s => s.Group == Guest && s.Method == "CoopCalled");
        Refused(await rig.JoinAsync(room.Id, Guest), "Riftborn");

        Assert.True(CallOf(Good(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Sovereign, await FirstSiteAsync(rig)))), Guest).Door);
        // The gate itself is no such door: whoever still needs the trial is who should come.
        await using (var db = rig.Db()) await new RiftbornWorldService(db, new FakeSessionLog(), rig.Hub).DebugSetWonAsync(rig.Realm, Host, 0);
        await AtHomeAsync(rig);
        Assert.Null(CallOf(Good(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Gate, RiftbornWorldRules.GateSiteId(0)))), Guest).WhyNot);
        // And the Earth Kingdom is one.
        await using (var db = rig.Db())
        {
            var party = await db.PlayerParties.SingleAsync(p => p.Id == rig.Companies[Host]);
            (party.WorldId, party.State, party.RegionId) = (OtherWorldRules.Key(OtherWorld.Earth), CompanyState.Abroad, null);
            await db.SaveChangesAsync();
        }
        Assert.True(CallOf(Good(await rig.OpenAsync(rig.Fight(1))), Guest).Door);
    }

    private static async Task<string> FirstSiteAsync(Rig rig)
    {
        await using var db = rig.Db();
        var traveller = await db.RiftbornTravellers.SingleAsync(t => t.UserId == Host);
        db.RiftbornRegions.Add(new RiftbornRegion { TravellerId = traveller.Id, Region = RiftbornWorldRules.RegionsPerRoad, FirstFreedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return SovereignRules.FirstSiteId;
    }

    private static async Task AtHomeAsync(Rig rig)
    {
        await using var db = rig.Db();
        var party = await db.PlayerParties.SingleAsync(p => p.Id == rig.Companies[Host]);
        (party.WorldId, party.State, party.RegionId, party.SiteId) = (null, CompanyState.Idle, rig.HostLand.RegionId, null);
        await db.SaveChangesAsync();
    }

    [PostgresFact]
    public async Task AHeartWonTogether_GivesEachTheirFirstChest_AndOnlyTheLeaderSealsIt()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        await HardLandAsync(rig);
        string breach = await rig.RiftForHostAsync();
        foreach (int place in new[] { 0, 1 }) await ClearAsync(rig, Host, PlaceOf(breach, place));
        string heart = PlaceOf(breach, RiftRules.HeartIndex);

        async Task<(PveClaimResponse Mine, PveClaimResponse Theirs)> WinAsync()
        {
            var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Rift, heart);
            Good(await rig.ResultAsync(room, host.FightId, true));
            // The helper claims first: the rift is not sealed by it.
            var (guestPaid, theirs) = await rig.ClaimAsync(Guest, guest.RunId);
            Assert.True(guestPaid.Succeeded, guestPaid.Message);
            var (hostPaid, mine) = await rig.ClaimAsync(Host, host.RunId);
            Assert.True(hostPaid.Succeeded, hostPaid.Message);
            return (mine!, theirs!);
        }

        var (mine, theirs) = await WinAsync();
        Assert.Equal((false, RiftRules.GreatChest(0)), (theirs.Rift!.SealedByMe, theirs.Rift.Chest));
        Assert.Equal((true, RiftRules.GreatChest(0)), (mine.Rift!.SealedByMe, mine.Rift.Chest));
        await using (var db = rig.Db())
        {
            Assert.Equal(Host, (await db.Rifts.SingleAsync()).SealedByUserId);
            var points = await db.SeasonScores.ToDictionaryAsync(s => s.UserId, s => s.SettledPoints);
            Assert.Equal(RiftRules.GreatHeartPoints, points[Guest], 0);
            Assert.Equal(RiftRules.GreatHeartPoints + RiftRules.GreatSealPoints, points[Host], 0);
            db.PlayerSiteClears.RemoveRange(db.PlayerSiteClears.Where(c => c.SiteId == heart));   // the lockout, past
            await db.SaveChangesAsync();
        }

        // Again at the same rift: the pay, and no second chest or points.
        (mine, theirs) = await WinAsync();
        Assert.Equal((null, null), (theirs.Rift!.Chest, mine.Rift!.Chest));
        await using (var db = rig.Db())
            Assert.Equal(RiftRules.GreatHeartPoints, (await db.SeasonScores.SingleAsync(s => s.UserId == Guest)).SettledPoints, 0);
    }

    [PostgresFact]
    public async Task AGuestsPlace_IsStampedWithTheFightsEnd_HoweverLateTheyClaim_SoALaterWinOfTheirOwnStands()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        string site = await rig.RiftForHostAsync();
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Rift, site);
        Good(await rig.ResultAsync(room, host.FightId, true));
        // An hour on, a win of the guest's own stands there.
        var since = DateTime.UtcNow.AddHours(1);
        await using (var db = rig.Db())
        {
            (await db.PlayerSiteClears.SingleAsync(c => c.UserId == Guest)).LastClearedAt = since;
            await db.SaveChangesAsync();
        }
        Assert.True((await rig.ClaimAsync(Guest, guest.RunId)).Outcome.Succeeded);
        Assert.True((await rig.ClaimAsync(Host, host.RunId)).Outcome.Succeeded);
        await using (var db = rig.Db())
        {
            Assert.Equal(since, (await db.PlayerSiteClears.SingleAsync(c => c.UserId == Guest)).LastClearedAt, TimeSpan.FromSeconds(1));
            var ended = (await db.PveRuns.SingleAsync(r => r.Id == host.RunId)).CoopEndedAt!.Value;
            Assert.Equal(ended, (await db.PlayerSiteClears.SingleAsync(c => c.UserId == Host)).LastClearedAt, TimeSpan.FromSeconds(1));   // the host's claim moves it neither
        }
    }

    // -----------------------------------------------------------------
    // LEAD THIS
    // -----------------------------------------------------------------

    private static async Task<SocialStateDto> AskParty(Rig rig, Func<SocialPartyService, Task<SocialAnswer>> ask)
    {
        await using var db = rig.Db();
        var answer = await ask(rig.Parties(db));
        Assert.Null(answer.Why);
        return answer.State!;
    }

    private static CoopOpenRequest LegOf(Rig rig, string id) => new(null, null, 1, 0, rig.Companies[id], Rig.HeroesOf(id), rig.Game);

    [Fact]
    public async Task ALentLead_CallsThePartyToOneFight_AndGoesBackAfterItsResult()
    {
        var rig = await Rig.CreateAsync();
        await rig.PartyAsync(Host, Guest, Stranger);
        Assert.Equal(Guest, (await AskParty(rig, p => p.LendAsync(rig.Realm, Host, Guest))).Party!.LentTo);
        Assert.Equal(Host, (await AskParty(rig, p => p.LendAsync(rig.Realm, Host, Guest))).Party!.LeaderId);
        Refused(await rig.OpenAsync(), "Only the party's leader");

        var room = Good(await rig.Ask(c => c.OpenAsync(rig.Realm, Guest, LegOf(rig, Guest))));
        Assert.Equal((Host, 2), (room.LentBy, room.Calls.Count));
        Good(await rig.JoinAsync(room.Id, Host));
        Good(await rig.Ask(c => c.ReadyAsync(rig.Realm, room.Id, Host, rig.Ready(room, Host) with { HeroIds = Rig.HeroesOf(Host).Take(1).ToList() })));
        var begun = Good(await rig.Ask(c => c.StartAsync(rig.Realm, room.Id, Guest, new CoopStartRequest(room.Glimmer, room.Crystals, new List<string>()))));
        var side = Good(await rig.Ask(c => c.RunAsync(rig.Realm, begun.Id, Guest)));
        Assert.Equal("host", side.Role);
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Hub.Sent.Clear();
        Good(await rig.Ask(c => c.ResultAsync(rig.Realm, begun.Id, Guest, new CoopResultRequest(side.FightId, false, 3))));

        Assert.All(new[] { Host, Guest, Stranger }, id => Assert.Contains(rig.Hub.Sent, s => s.Group == id && s.Method == SocialPartyService.Changed));
        await using var db = rig.Db();
        Assert.Null((await rig.Parties(db).StateAsync(rig.Realm, Stranger))!.Party!.LentTo);
        Assert.Equal(Gathering, Good(await rig.OpenAsync()).State);
    }

    private const string Gathering = "gathering";

    [Fact]
    public async Task ALentLead_IsForTheFightOnly_AndEitherOfThemEndsItEarly()
    {
        var rig = await Rig.CreateAsync();
        await rig.PartyAsync(Host, Guest, Stranger);
        await using (var db = rig.Db())
        {
            var parties = rig.Parties(db);
            Assert.NotNull((await parties.LendAsync(rig.Realm, Guest, Stranger)).Why);     // not theirs to lend
            Assert.NotNull((await parties.LendAsync(rig.Realm, Host, Fourth)).Why);        // not in the party
            Assert.NotNull((await parties.TakeBackAsync(rig.Realm, Stranger)).Why);
            await parties.LendAsync(rig.Realm, Host, Guest);
            Assert.NotNull((await parties.LendAsync(rig.Realm, Guest, Stranger)).Why);     // nor to pass on
            Assert.NotNull((await parties.MakeLeaderAsync(rig.Realm, Guest, Stranger)).Why);
            Assert.NotNull((await parties.RemoveAsync(rig.Realm, Guest, Stranger)).Why);
            db.Friendships.Add(new Friendship { RequesterId = Guest, AddresseeId = Fourth, Status = FriendshipStatus.Accepted });
            await db.SaveChangesAsync();
            Assert.NotNull((await parties.InviteAsync(rig.Realm, Guest, Fourth)).Why);
        }
        // Taken back while their lobby stands: it closes at its next look, and could not start before.
        var room = Good(await rig.Ask(c => c.OpenAsync(rig.Realm, Guest, LegOf(rig, Guest))));
        Good(await rig.JoinAsync(room.Id, Stranger));
        Assert.Null((await AskParty(rig, p => p.TakeBackAsync(rig.Realm, Host))).Party!.LentTo);
        Good(await rig.Ask(c => c.ReadyAsync(rig.Realm, room.Id, Stranger, rig.Ready(room, Stranger) with { HeroIds = Rig.HeroesOf(Stranger).Take(1).ToList() })));
        Refused(await rig.Ask(c => c.StartAsync(rig.Realm, room.Id, Guest, new CoopStartRequest(room.Glimmer, room.Crystals, new List<string>()))), "Only a party");
        Assert.Null(await rig.Ask(c => c.MineAsync(rig.Realm, Guest)));

        // Given back by whoever holds it; and one who leaves the party holds nothing.
        await AskParty(rig, p => p.LendAsync(rig.Realm, Host, Guest));
        Assert.Null((await AskParty(rig, p => p.TakeBackAsync(rig.Realm, Guest))).Party!.LentTo);
        await AskParty(rig, p => p.LendAsync(rig.Realm, Host, Guest));
        await AskParty(rig, p => p.LeaveAsync(rig.Realm, Guest));
        await using (var db = rig.Db()) Assert.Null((await rig.Parties(db).StateAsync(rig.Realm, Host))!.Party!.LentTo);
        Good(await rig.OpenAsync());

        // Back in the party, they lead nothing they were not lent again; nor after the lead went round and came back.
        await rig.PartyAsync(Host, Guest, Stranger);
        await using (var db = rig.Db()) Assert.Null((await rig.Parties(db).StateAsync(rig.Realm, Host))!.Party!.LentTo);
        await AskParty(rig, p => p.LendAsync(rig.Realm, Host, Guest));
        await AskParty(rig, p => p.MakeLeaderAsync(rig.Realm, Host, Stranger));
        Assert.Null((await AskParty(rig, p => p.MakeLeaderAsync(rig.Realm, Stranger, Host))).Party!.LentTo);
    }

    [Fact]
    public async Task AGuestWhoseGameNeverCame_WinsNothing()
    {
        var rig = await Rig.CreateAsync();
        string heart = await rig.RiftForHostAsync(index: RiftRules.HeartIndex);
        await using (var db = rig.Db())
        {
            foreach (int place in new[] { 0, 1 })
                db.PlayerSiteClears.Add(new PlayerSiteClear { GameInstanceId = rig.Realm, UserId = Host, SiteId = heart[..^1] + place, LastClearedAt = DateTime.UtcNow.AddHours(-1) });
            await db.SaveChangesAsync();
        }
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Rift, heart);
        Good(await rig.ResultAsync(room, host.FightId, won: true, arrived: false));
        Assert.Equal("dropped", rig.LastOutcomeFor(Guest));
        Assert.Equal("won", rig.LastOutcomeFor(Host));
        await using var after = rig.Db();
        Assert.Equal(CoopOutcome.YouDropped, (await after.PveRuns.SingleAsync(r => r.Id == guest.RunId)).CoopOutcome);
        Assert.False(await after.PlayerSiteClears.AnyAsync(c => c.UserId == Guest && c.SiteId == heart));
        Assert.True(await after.PlayerSiteClears.AnyAsync(c => c.UserId == Host && c.SiteId == heart));
    }

    // -----------------------------------------------------------------
    // The party's page
    // -----------------------------------------------------------------

    [Fact]
    public async Task ThePartysRoad_ShowsEachNextStep_AndTheFightThatCountsForTheMost()
    {
        var rig = await Rig.CreateAsync();
        async Task<SocialRoadDto> RoadAsync(string id = Host)
        {
            await using var db = rig.Db();
            return (await rig.Parties(db).RoadAsync(rig.Realm, id))!;
        }
        await rig.PartyAsync(Host, Guest, Stranger, Fourth);
        await WalkedAsync(rig, Host, 6, RoadRules.Breach);
        await WalkedAsync(rig, Guest, 6);
        await WalkedAsync(rig, Fourth, 7);
        var road = await RoadAsync();
        Assert.Equal(new[] { RoadRules.Hollow, RoadRules.Breach, GuidedPathRules.Steps[0].Key, RoadRules.Matriarch }, road.Members.Select(m => m.Step));
        Assert.All(road.Members, m => Assert.Equal(20, m.BestLevel));
        // Only the delve is open: its fifth checkpoint is behind nobody by the record, but too deep for them all.
        Assert.Null(road.Next);

        await HardLandAsync(rig);
        string breach = await rig.RiftForHostAsync();
        // The host has won the Breach here: the Hollow is their own step, and kept for the two who have not got there.
        await ClearAsync(rig, Host, breach);
        var next = (await RoadAsync(Guest)).Next!;   // the same for whoever asks
        Assert.Equal((CoopRules.Kinds.Rift, PlaceOf(breach, 1), RoadRules.Hollow, rig.HostLand.RegionId), (next.Kind, next.Target, next.Step, next.RegionId));
        Assert.Equal(new[] { Host }, next.Now);
        Assert.Equal(new[] { Guest, Stranger }, next.Later);

        // Lent the lead, the guest can take it only to the Breach, which counts for the two of them who lack it.
        await AskParty(rig, p => p.LendAsync(rig.Realm, Host, Guest));
        next = (await RoadAsync()).Next!;
        Assert.Equal((PlaceOf(breach, 0), 1, 1), (next.Target, next.Now.Count, next.Later.Count));

        await rig.PartyAsync(Host, Fourth);
        Assert.Null((await RoadAsync()).Next);   // it would help one of them only
        await using var end = rig.Db();
        Assert.Null(await rig.Parties(end).RoadAsync(rig.Realm, Stranger));
    }
}
