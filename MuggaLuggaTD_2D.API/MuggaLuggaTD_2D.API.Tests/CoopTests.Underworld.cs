using System.Text.Json;
using Enums;
using Items.Models;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Services.Coop;
using MuggaLuggaTD_2D.API.Tests.TestSupport;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// The grave gates with a party (design underworld §9, Unity repo): the host's place, step and prizes stay the host's, a guest is paid their
/// share of the host's fight, and the Deathless piece each rolled is paid once, whatever order fights and claims come in.
/// </summary>
public partial class CoopTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static RunDrop Deathless(string id) => new() { Kill = 1, Quantity = 1, Item = new ItemSaveData
        { Id = id, ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon, ItemCount = 1, Rarity = ItemRarityTypes.Deathless, PowerTier = ItemPowerTier.Tier5 } };

    /// <summary>The realm has felled the Sovereign and everyone's heroes are of this level; the host's company is beyond the grave gates.</summary>
    private static async Task GravesAsync(Rig rig, long level = 40)
    {
        await using var db = rig.Db();
        db.LordFalls.Add(new LordFall { GameInstanceId = rig.Realm, SeasonNumber = 1, World = "riftborn", UserId = Stranger, FellAt = DateTime.UtcNow.AddHours(-1) });
        (await db.GameInstances.SingleAsync(g => g.Id == rig.Realm)).WorldRaritiesFromSeason = 1;
        foreach (var id in Players) await LevelAsync(db, rig, id, level);
        var party = await db.PlayerParties.SingleAsync(p => p.Id == rig.Companies[Host]);
        (party.WorldId, party.State, party.RegionId, party.SiteId) = (OtherWorldRules.Key(OtherWorld.Underworld), CompanyState.Abroad, null, null);
        await db.SaveChangesAsync();
    }

    private static async Task LevelAsync(ApplicationDbContext db, Rig rig, string id, long level)
    {
        var row = await db.PlayerGameData.SingleAsync(p => p.GameInstanceId == rig.Realm && p.UserId == id);
        var save = Newtonsoft.Json.JsonConvert.DeserializeObject<UserSaveData>(row.GameData)!;
        foreach (var hero in save.Characters) hero.Level = level;
        row.GameData = TestSave.ToJson(save);
        await db.SaveChangesAsync();
    }

    private static async Task<UnderworldRegion> LandAsync(Rig rig, string id, int region, int step = 0, string? top = null, int place = 1, bool gravesFree = false)
    {
        await using var db = rig.Db();
        var rows = await UnderworldService.RegionsOfAsync(db, rig.Realm, 1, id, tracked: true);
        for (int n = 1; n < region; n++) UnderworldService.RowOf(db, rows, rig.Realm, 1, id, n, 30).FirstFreedAt ??= DateTime.UtcNow;
        var row = UnderworldService.RowOf(db, rows, rig.Realm, 1, id, region, 30);
        row.Step = step;
        if (gravesFree) row.Freed = 0b1110;   // only the Great Gate is left
        if (top != null) row.TopDropsJson = JsonSerializer.Serialize(new Dictionary<string, RunDrop?> { [$"0:{place}"] = Deathless(top) }, Web);
        await db.SaveChangesAsync();
        return row;
    }

    private static async Task<UnderworldRegion?> LandOfAsync(Rig rig, string id, int region)
    {
        await using var db = rig.Db();
        return await db.UnderworldRegions.AsNoTracking().SingleOrDefaultAsync(r => r.UserId == id && r.Region == region);
    }

    private static async Task<(PveOutcome Outcome, Guid Run)> AloneAsync(Rig rig, string id, string target)
    {
        await using var db = rig.Db();
        var party = await db.PlayerParties.SingleAsync(p => p.Id == rig.Companies[id]);
        (party.WorldId, party.State, party.RegionId, party.SiteId) = (OtherWorldRules.Key(OtherWorld.Underworld), CompanyState.Abroad, null, null);
        await db.SaveChangesAsync();
        var (outcome, run) = await rig.Pve(db).BeginUnderworldAsync(rig.Realm, id, new PveBeginRequest(target, MuggaLuggaTD.Shared.SharedContract.Version, PartyId: party.Id));
        if (outcome.Succeeded) (await db.PveRuns.SingleAsync(r => r.Id == run)).StartedAt = DateTime.UtcNow.AddMinutes(-20);
        await db.SaveChangesAsync();
        return (outcome, run);
    }

    private static async Task<List<RunDrop>> PlanAsync(Rig rig, Guid? run) =>
        WorldPveService.DropsOf((await rig.RunsAsync()).Single(r => r.Id == run))!;

    private static bool Holds(PveClaimResponse? paid, string item) => paid!.Items.Any(i => i.Id == item);

    private static string Graves(int region, int place = 1) => UnderworldRules.PlaceId(region, place);

    // -----------------------------------------------------------------
    // The fight and what it gives each
    // -----------------------------------------------------------------

    [Fact]
    public async Task AGateFightTogether_IsTheHostsPlace_AndAGuestWhoNeverWentThere_IsPaidTheirShare()
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        await LandAsync(rig, Host, 3, step: 4, gravesFree: true);
        string target = Graves(3, 0);

        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, target);

        Assert.Equal((3, 0, 4), (host.Underworld!.Region, host.Underworld.Place, host.Underworld.Step));
        Assert.Equal((host.Underworld.Level, host.Underworld.Gates, host.Underworld.Step), (guest.Underworld!.Level, guest.Underworld.Gates, guest.Underworld.Step));
        Assert.Null(guest.Rift);
        Assert.Equal(host.Pay!.Experience, guest.Pay!.Experience);

        await rig.LongAgoAsync();
        Good(await rig.ResultAsync(room, host.FightId, won: true));
        var (hostPaid, mine) = await rig.ClaimAsync(Host, host.RunId);
        Assert.True(hostPaid.Succeeded, hostPaid.Message);
        Assert.NotNull(mine!.Underworld);
        Assert.Equal(host.Pay.Experience, mine.Experience);
        Assert.NotNull((await LandOfAsync(rig, Host, 3))!.FirstFreedAt);

        var (guestPaid, theirs) = await rig.ClaimAsync(Guest, guest.RunId);
        Assert.True(guestPaid.Succeeded, guestPaid.Message);
        Assert.Null(theirs!.Underworld);
        Assert.Equal((mine.Experience, mine.Gold), (theirs.Experience, theirs.Gold));
        Assert.Null(await LandOfAsync(rig, Guest, 3));   // a land not open to them: nothing written, no banner
    }

    [Fact]
    public async Task TheLordFelledTogether_FallsForTheHostAlone()
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        await LandAsync(rig, Host, 6, gravesFree: true);
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, Graves(6, 0));
        await rig.LongAgoAsync();
        Good(await rig.ResultAsync(room, host.FightId, won: true));
        Assert.True((await rig.ClaimAsync(Host, host.RunId)).Outcome.Succeeded);
        Assert.True((await rig.ClaimAsync(Guest, guest.RunId)).Outcome.Succeeded);
        await using var db = rig.Db();
        Assert.Equal(Host, (await db.LordFalls.SingleAsync(f => f.World == "underworld")).UserId);
    }

    [Fact]
    public async Task ALoss_DropsTheHostsRegionOnly_AndGivingUpOutsideTheFightIsRefused()
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        await LandAsync(rig, Host, 2, step: 4);
        await LandAsync(rig, Guest, 2, step: 4);
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, Graves(2));
        await rig.LongAgoAsync();

        foreach (var (id, side) in new[] { (Host, host), (Guest, guest) })
        {
            await using var db = rig.Db();
            Assert.Equal(PveError.CoopFight, (await rig.Pve(db).LoseUnderworldAsync(rig.Realm, id, side.RunId!.Value)).Outcome.Error);
        }
        Assert.Equal(4, (await LandOfAsync(rig, Host, 2))!.Step);

        Good(await rig.ResultAsync(room, host.FightId, won: false));
        var lost = (await LandOfAsync(rig, Host, 2))!;
        Assert.Equal((PathRules.StepAfterLoss(4), 1), (lost.Step, PathRules.LossesAt(lost.Losses, 1)));
        var theirs = (await LandOfAsync(rig, Guest, 2))!;
        Assert.Equal((4, 0), (theirs.Step, PathRules.LossesAt(theirs.Losses, 1)));

        // Left unclosed, a guest's run is never a loss of their own land, whatever closes it.
        Assert.False((await rig.ClaimAsync(Guest, guest.RunId)).Outcome.Succeeded);
    }

    // -----------------------------------------------------------------
    // Who may
    // -----------------------------------------------------------------

    [Fact]
    public async Task TheHostNeedsWhatTheyNeedAlone_AndAGuestOnlyTheirHeroesLevel()
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        Assert.False((await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Underworld, Graves(2)))).Ok);         // region II not reached
        Assert.False((await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Underworld, Graves(1, 0)))).Ok);      // its gate opens last
        Assert.False((await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Underworld, Graves(1), empower: 1))).Ok);
        Assert.False((await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Underworld, "world:underworld:r01:1"))).Ok);
        foreach (var other in new[] { CoopRules.Kinds.Site, CoopRules.Kinds.Road, CoopRules.Kinds.Delve })
            Assert.False((await rig.OpenAsync(rig.Fight(other, Graves(1)))).Ok);
        rig.Underworld = new UnderworldSettings();
        Assert.False((await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Underworld, Graves(1)))).Ok);         // shut until its release
        rig.Underworld = new UnderworldSettings(true);

        await using (var db = rig.Db()) await LevelAsync(db, rig, Guest, UnderworldRules.LeastLevel - 1);
        var room = Good(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Underworld, Graves(1))));
        Good(await rig.JoinAsync(room.Id));
        var refused = await rig.Ask(c => c.ReadyAsync(rig.Realm, room.Id, Guest, new CoopReadyRequest(CoopRules.Kinds.Underworld, Graves(1), 0, 0, rig.Companies[Guest], Rig.HeroesOf(Guest), rig.Game)));
        Assert.False(refused.Ok);
        Assert.Contains("UNDER 25", refused.Message);
    }

    // -----------------------------------------------------------------
    // One Deathless roll, paid once
    // -----------------------------------------------------------------

    [Fact]
    public async Task EachOnesDeathlessPiece_IsWhole_AndTheirOwn()
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        await LandAsync(rig, Host, 1, top: "hosts-hit");
        await LandAsync(rig, Guest, 1, top: "guests-hit");
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, Graves(1));

        foreach (var (side, hit) in new[] { (host, "hosts-hit"), (guest, "guests-hit") })
        {
            var piece = (await PlanAsync(rig, side.RunId)).Single(d => d.InPlaceOf != null);
            Assert.Equal((hit, 0d), (piece.Item.Id, piece.Draw));   // never thinned to a share
            Assert.Contains(side.Drops!, d => d.Item?.Id == hit);
        }

        await rig.LongAgoAsync();
        Good(await rig.ResultAsync(room, host.FightId, won: true));
        Assert.True(Holds((await rig.ClaimAsync(Host, host.RunId)).Response, "hosts-hit"));
        Assert.True(Holds((await rig.ClaimAsync(Guest, guest.RunId)).Response, "guests-hit"));
        Assert.Contains("\"0:1\":null", (await LandOfAsync(rig, Guest, 1))!.TopDropsJson);   // spent
        Assert.True(PathRules.IsHeld((await LandOfAsync(rig, Guest, 1))!.Freed, 1));   // their place is still to free
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AGuestsRoll_IsPaidOnce_WhetherTheirOwnWinOrThePartysIsClaimedFirst(bool aloneFirst)
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        await LandAsync(rig, Guest, 1, top: "guests-hit");
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, Graves(1));
        await rig.LongAgoAsync();
        Good(await rig.ResultAsync(room, host.FightId, won: true));
        var (began, alone) = await AloneAsync(rig, Guest, Graves(1));
        Assert.True(began.Succeeded, began.Message);
        Assert.Contains(await PlanAsync(rig, alone), d => d.Item?.Id == "guests-hit");

        Guid?[] order = aloneFirst ? new Guid?[] { alone, guest.RunId } : new Guid?[] { guest.RunId, alone };
        var (first, paid) = await rig.ClaimAsync(Guest, order[0]);
        Assert.True(first.Succeeded, first.Message);
        Assert.True(Holds(paid, "guests-hit"));
        var (second, again) = await rig.ClaimAsync(Guest, order[1]);
        Assert.True(second.Succeeded, second.Message);
        Assert.False(Holds(again, "guests-hit"));
        Assert.DoesNotContain(again!.Items, i => i.Rarity == ItemRarityTypes.Deathless);
    }

    [Fact]
    public async Task AGuestsRoll_IsWrittenOnTheirOwnLand_AndKeptThoughTheyLeave()
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        await LandAsync(rig, Host, 1, step: 10);
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, Graves(1));
        var row = (await LandOfAsync(rig, Guest, 1))!;   // region I is open to everyone: the roll is theirs, and written down
        Assert.Equal(0, row.Step);
        // One roll, answered for every step; their own is the answer at their own step, not at the host's.
        var kept = JsonSerializer.Deserialize<Dictionary<string, RunDrop?>>(row.TopDropsJson!, Web)!;
        Assert.Equal(new[] { "0:1", "0:1:s0", "0:1:s10", "0:1:s5" }, kept.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(kept["0:1:s0"]?.Item.Id, kept["0:1"]?.Item.Id);

        // Left and tried again at the same fight: the same plan, piece for piece, and the same roll.
        var before = await PlanAsync(rig, guest.RunId);
        Good(await rig.ResultAsync(room, host.FightId, won: false));
        await LandAsync(rig, Host, 1, step: 10);
        await using (var db = rig.Db())
        {
            (await db.UnderworldRegions.SingleAsync(r => r.UserId == Host && r.Region == 1)).Losses = 0;
            await db.SaveChangesAsync();
        }
        var (_, _, again) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, Graves(1));
        Assert.Equal(before.Select(d => (d.Kill, d.Item?.Id, d.Draw)), (await PlanAsync(rig, again.RunId)).Select(d => (d.Kill, d.Item?.Id, d.Draw)));
        Assert.Equal(row.TopDropsJson, (await LandOfAsync(rig, Guest, 1))!.TopDropsJson);
    }

    /// <summary>A player's roll in region I as the server keeps it, one entry a key.</summary>
    private static async Task RollAsync(Rig rig, string id, params (string Key, string? Hit)[] kept)
    {
        await LandAsync(rig, id, 1);
        await using var db = rig.Db();
        (await db.UnderworldRegions.SingleAsync(r => r.UserId == id && r.Region == 1)).TopDropsJson =
            JsonSerializer.Serialize(kept.ToDictionary(k => k.Key, k => k.Hit == null ? null : Deathless(k.Hit)), Web);
        await db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(4, null)]
    [InlineData(5, "at-five")]
    [InlineData(10, "at-ten")]
    public async Task AGuestsRoll_IsReadAtTheStepOfTheFight(int step, string? hit)
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        await LandAsync(rig, Host, 1, step: step);
        await RollAsync(rig, Guest, ("0:1", null), ("0:1:s0", null), ("0:1:s5", "at-five"), ("0:1:s10", "at-ten"));

        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, Graves(1));
        Assert.Equal(hit, (await PlanAsync(rig, guest.RunId)).SingleOrDefault(d => d.InPlaceOf != null)?.Item.Id);

        await rig.LongAgoAsync();
        Good(await rig.ResultAsync(room, host.FightId, won: true));
        var (_, paid) = await rig.ClaimAsync(Guest, guest.RunId);
        if (hit == null) return;
        Assert.True(Holds(paid, hit));
        // Paid once: no step of it is left, for a friend's next fight or their own.
        var left = JsonSerializer.Deserialize<Dictionary<string, RunDrop?>>((await LandOfAsync(rig, Guest, 1))!.TopDropsJson!, Web)!;
        Assert.Equal(4, left.Count);
        Assert.All(left.Values, Assert.Null);
    }

    [Fact]
    public async Task AStrongerPlayersHit_InAnEasierFight_IsTheEasierFights()
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        await RollAsync(rig, Guest, ("0:1", "at-ten"), ("0:1:s0", "at-none"), ("0:1:s5", "at-five"), ("0:1:s10", "at-ten"));
        var (_, _, guest) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, Graves(1));
        Assert.Equal("at-none", (await PlanAsync(rig, guest.RunId)).Single(d => d.InPlaceOf != null).Item.Id);
    }

    [Fact]
    public async Task AHardFightLost_LeavesNothingBetterForTheirOwnEasyOne()
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        await LandAsync(rig, Host, 1, step: 10);
        await RollAsync(rig, Guest, ("0:1", null), ("0:1:s0", null), ("0:1:s5", "at-five"), ("0:1:s10", "at-ten"));
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, Graves(1));
        Assert.Contains(await PlanAsync(rig, guest.RunId), d => d.Item?.Id == "at-ten");
        Good(await rig.ResultAsync(room, host.FightId, won: false));

        var (began, alone) = await AloneAsync(rig, Guest, Graves(1));
        Assert.True(began.Succeeded, began.Message);
        Assert.DoesNotContain(await PlanAsync(rig, alone), d => d.InPlaceOf != null);
    }

    [Fact]
    public async Task ARollFromBeforeItWasKeptByStep_IsStillPaidOnce()
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        await LandAsync(rig, Host, 1, step: 10);
        await LandAsync(rig, Guest, 1, top: "the-old");
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, Graves(1));
        await rig.LongAgoAsync();
        Good(await rig.ResultAsync(room, host.FightId, won: true));
        Assert.True(Holds((await rig.ClaimAsync(Guest, guest.RunId)).Response, "the-old"));
        Assert.Contains("\"0:1\":null", (await LandOfAsync(rig, Guest, 1))!.TopDropsJson);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARollThatHitsAtTwoSteps_IsPaidAtOneOfThem(bool aloneFirst)
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        await LandAsync(rig, Host, 1, step: 10);
        await RollAsync(rig, Guest, ("0:1", "at-none"), ("0:1:s0", "at-none"), ("0:1:s5", "at-five"), ("0:1:s10", "at-ten"));
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, Graves(1));
        await rig.LongAgoAsync();
        Good(await rig.ResultAsync(room, host.FightId, won: true));
        var (began, alone) = await AloneAsync(rig, Guest, Graves(1));
        Assert.True(began.Succeeded, began.Message);

        var (first, second) = aloneFirst ? ((Guid?)alone, guest.RunId) : (guest.RunId, (Guid?)alone);
        Assert.True(Holds((await rig.ClaimAsync(Guest, first)).Response, aloneFirst ? "at-none" : "at-ten"));
        var (outcome, again) = await rig.ClaimAsync(Guest, second);
        Assert.True(outcome.Succeeded, outcome.Message);
        Assert.DoesNotContain(again!.Items, i => i.Rarity == ItemRarityTypes.Deathless);
    }

    [Fact]
    public async Task OneRoll_AnsweredForEveryStep_NeverGivesLessAtAHarderOne()
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        await LandAsync(rig, Host, 1);
        var (_, host, _) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, Graves(1));
        var templates = new[] { new ItemTemplate { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon } };
        int turned = 0;
        for (int n = 0; n < 400; n++)
        {
            var read = WorldPveService.TopReadings(host.Underworld!, new List<RunDrop>(), 40, templates, n / 1000.0, n);
            Assert.Equal(WorldPveService.TopSteps, read.Keys.OrderBy(k => k));
            int Rank(int step) => read[step] == null ? -1 : ItemRarityRules.Rank(read[step]!.Item.Rarity);
            Assert.True(Rank(0) <= Rank(5) && Rank(5) <= Rank(10), $"roll {n / 1000.0}: {Rank(0)}, {Rank(5)}, {Rank(10)}");
            Assert.True(read[10] == null || (int)read[10]!.Item.PowerTier >= UnderworldRules.LowestGearTier(1, 10));
            if (Rank(0) < Rank(5)) turned++;
        }
        Assert.True(turned > 0);   // some rolls are a hit only at the harder fight
    }

    /// <summary>The roll is kept for these steps only, so between them neither its chance nor its piece's tier may change.</summary>
    [Fact]
    public void ARollKeptForAStep_HoldsForEveryStepUpToTheNext()
    {
        for (int region = 1; region <= UnderworldRules.Regions; region++)
            for (int step = 0; step <= PathRules.MaxStep; step++)
            {
                int from = WorldPveService.TopSteps.Last(s => s <= step);
                Assert.Equal(UnderworldRules.DeathlessChance(region, from), UnderworldRules.DeathlessChance(region, step));
                Assert.Equal(UnderworldRules.LowestGearTier(region, from), UnderworldRules.LowestGearTier(region, step));
            }
    }

    [Fact]
    public async Task AGuestsPlan_IsNotCarriedToAFightAtAnotherStep()
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        await LandAsync(rig, Host, 1, step: 10);
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, Graves(1));
        var strong = (await PlanAsync(rig, guest.RunId)).Where(d => d.Item != null).Select(d => (d.InPlaceOf ?? d).Item?.Id).ToList();
        Good(await rig.ResultAsync(room, host.FightId, won: false));
        await LandAsync(rig, Host, 1, step: 0);
        var (_, _, again) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, Graves(1));
        Assert.DoesNotContain(await PlanAsync(rig, again.RunId), d => d.Item != null && strong.Contains(d.Item.Id));
    }

    [Fact]
    public async Task TheLobby_CallsAGreatGateTheRoadAsksFor_ItsLeadersDeedAlone()
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        await LandAsync(rig, Host, 1, gravesFree: true);
        var room = Good(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Underworld, Graves(1, 0))));
        Assert.Equal(new CoopWorthDto(PartyDeeds.Counts, RoadRules.Threshold), room.Seats[0].Worth);
        Assert.Equal(PartyDeeds.Pay, room.Calls.Single(c => c.UserId == Guest).Worth!.Worth);
        // A grave on the way is no deed.
        await LandAsync(rig, Host, 2);
        Assert.Null(Good(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Underworld, Graves(2)))).Seats[0].Worth);
    }

    // -----------------------------------------------------------------
    // A win left unclaimed
    // -----------------------------------------------------------------

    [Fact]
    public async Task AWinLeftUnclaimed_StopsTheNextTogether_AtAnyPlaceDownThere()
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        var (room, host, _) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, Graves(1));
        await rig.LongAgoAsync();
        Good(await rig.ResultAsync(room, host.FightId, won: true));
        foreach (int place in new[] { 1, 2 })
            Assert.False((await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Underworld, Graves(1, place)))).Ok);
        Assert.True((await rig.ClaimAsync(Host, host.RunId)).Outcome.Succeeded);
        Good(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Underworld, Graves(1, 2))));
    }

    [Fact]
    public async Task AWinLeftUnclaimedWhenTheSeasonClosed_StopsNobody()
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        var (room, host, _) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, Graves(1));
        await rig.LongAgoAsync();
        Good(await rig.ResultAsync(room, host.FightId, won: true));
        await using (var db = rig.Db())
        {
            (await db.GameInstances.SingleAsync()).SeasonStartedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        Good(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Underworld, Graves(1, 2))));
    }

    [Fact]
    public async Task AGuestsWinFromASeasonThatIsOver_OrWithTheWayShut_PaysNothing_AndIsGivenBack()
    {
        var rig = await Rig.CreateAsync();
        await GravesAsync(rig);
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Underworld, Graves(1));
        await rig.LongAgoAsync();
        Good(await rig.ResultAsync(room, host.FightId, won: true));
        rig.Underworld = new UnderworldSettings();
        Assert.False((await rig.ClaimAsync(Guest, guest.RunId)).Outcome.Succeeded);
        rig.Underworld = new UnderworldSettings(true);
        Assert.True((await rig.ClaimAsync(Guest, guest.RunId)).Outcome.Succeeded);
        Assert.False((await rig.ClaimAsync(Guest, guest.RunId)).Outcome.Succeeded);
    }
}
