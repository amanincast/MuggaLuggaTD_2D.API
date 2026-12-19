using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// Trouble against what you built (bases B8a, docs/design/bases.md §4.1, §8, Unity repo). What is pinned: what it marches on, that the walls
/// kill weak trouble and bare land never does, what breaks and how much in one absence, the same end however a replay is cut, a broken
/// work's pay, meeting it on the road once, what each end pays, and the one report.
/// </summary>
public class TroubleStrikeTests : IDisposable
{
    private const string Player = TestIds.Player, Rival = TestIds.Rival, Hero = "hero";
    private static readonly DateTime T0 = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly ApplicationDbContext _db = TestDb.Create();
    private readonly FakeGameContent _content = new();
    private readonly FakeSessionLog _log = new();
    private DateTime _now = DateTime.UtcNow.AddMinutes(-1);
    private Guid _realm;

    public void Dispose() => _db.Dispose();

    private LetterService Letters => new(_db, new FakeHubContext(), NullLogger<LetterService>.Instance, new FakeClock(_now));
    private MaterialWalletService Wallet => new(_db, _log, NullLogger<MaterialWalletService>.Instance);
    private GoldService Gold => new(_db, _log, NullLogger<GoldService>.Instance);
    private ItemLedgerService Items => new(_db, _log, NullLogger<ItemLedgerService>.Instance);
    private TavernService Tavern => new(_db, _content, Wallet, Gold, _log, NullLogger<TavernService>.Instance);
    private HiringService Hiring => new(_db, Wallet, Gold, _log) { Clock = () => _now };
    private AutoFightService Auto => new(_db, _content, Wallet, Gold, Items, _log, NullLogger<AutoFightService>.Instance, letters: Letters)
        { Clock = () => _now, RollRoad = (_, _, _) => null, Dice = new Random(3) };
    private RegionTendingService Tending => new(_db, null, Letters, null, Auto) { Clock = () => _now };
    private RegionBuildService Builds => new(_db, Wallet, new FakeHubContext(), _log, Hiring, Gold, tending: Tending) { Clock = () => _now };
    private WorldPveService Pve => new(_db, _content, Wallet, Gold, Tavern, NullLogger<WorldPveService>.Instance, Items, tending: Tending);

    private static WorldRegionData Land(string id = "r1", int at = 0)
    {
        var region = TestWorld.OwnedBy(Player, id, tier: 2);
        region.Hex = new[] { new HexCoord(4, 0), new HexCoord(0, 4), new HexCoord(-4, 0) }[at];
        region.RuleSet = WorldRuleSets.Bases;
        region.ClaimedAtUtcTicks = 0;
        return region;
    }

    private static BuiltPiece Piece(int id, BuildKind kind, int level = 1) =>
        new() { Id = id, Kind = kind, X = 40 + (id * 3), Y = 60, Level = level, PlacedAtUtcTicks = T0.AddDays(-9).Ticks };

    /// <summary>Towers no trouble of this land gets past but by the 5% no defence has.</summary>
    private static IEnumerable<BuiltPiece> Fortress(int from = 50) => Enumerable.Range(from, 12).Select(i => Piece(i, BuildKind.Ballista, 3));

    private static TendedRegion Tended(WorldRegionData region, params BuiltPiece[] pieces)
    {
        var land = new TendedRegion
        {
            Region = region, Layout = RegionGenerator.Generate(region), State = new TendingState { SettledToUtcTicks = T0.Ticks },
            InUse = new List<string>(), Pieces = pieces.ToList()
        };
        TroubleStrikes.Restamp(region, land.Pieces, T0);
        return land;
    }

    private static TroubleStanding Marching(TendedRegion land, int id, DateTime arrives, TroubleKind kind = TroubleKind.Raiders)
    {
        var place = HuntRules.Places(land.Region, land.Layout).ElementAt(id % 3);
        var trouble = new TroubleStanding { Id = id, Kind = kind, Level = place.Level, Tier = 2, SiteId = place.SiteId, ArrivesAtUtcTicks = arrives.Ticks };
        land.State.Troubles.Add(trouble);
        land.State.Arrivals = Math.Max(land.State.Arrivals, id);
        return trouble;
    }

    private static TroubleTimeline Line(IEnumerable<TendedRegion> lands, DateTime now, DateTime? from = null, DateTime? until = null, List<long>? broken = null) =>
        new("realm", lands, new List<long>(), from ?? DateTime.MinValue, until ?? DateTime.MinValue, now, brokenAway: broken);

    private static List<TroubleEvent> Strikes(TroubleTimeline line, DateTime to)
    {
        var all = new List<TroubleEvent>();
        while (line.Advance(to) is { } moment)
            if (moment.Strike != null) all.Add(moment);
        return all;
    }

    // ------------------------------------------------ the rules

    [Fact]
    public void ADefenceStopsMoreTheStrongerItIs_ButNeverWithNothing_AndNeverForCertain()
    {
        int strength = TroubleStrikes.StrengthOf(TroubleKind.Raiders, 2);
        Assert.Equal(0, TroubleStrikes.ChanceToStop(0, strength));
        Assert.Equal(0, TroubleStrikes.ChanceToStop(strength / 2, strength));
        Assert.Equal(TroubleStrikes.MostChance / 2, TroubleStrikes.ChanceToStop(strength, strength), 6);
        Assert.Equal(TroubleStrikes.MostChance, TroubleStrikes.ChanceToStop(strength * 9, strength));
        Assert.True(TroubleStrikes.StrengthOf(TroubleKind.Folk, 2) < strength && TroubleStrikes.StrengthOf(TroubleKind.Beast, 2) > strength);
        Assert.True(TroubleStrikes.StrengthOf(TroubleKind.Raiders, 3) > strength);
    }

    [Fact]
    public void ItMarchesOnWorksHallsAndTheKeep_NeverOnWhatIsBrokenOrStillGoingUp()
    {
        var rising = Piece(4, BuildKind.Barracks);
        rising.LevelFromUtcTicks = T0.AddHours(1).Ticks;
        var broken = Piece(5, BuildKind.Mine);
        broken.BrokenAtUtcTicks = T0.Ticks;
        var land = Tended(Land(), Piece(1, BuildKind.Farm), Piece(2, BuildKind.Storehouse), Piece(3, BuildKind.ArcherTower), rising, broken);
        var chosen = new Dictionary<int, int>();
        for (int id = 1; id <= 600; id++)
        {
            var trouble = new TroubleStanding { Id = id };
            TroubleStrikes.Aim("realm", land, trouble, T0);
            Assert.NotEqual(TroubleTarget.None, trouble.Target);
            Assert.Equal(trouble.Target == TroubleTarget.Keep, trouble.TargetId == 0);
            chosen[trouble.TargetId] = chosen.GetValueOrDefault(trouble.TargetId) + 1;
        }
        Assert.Equal(new[] { 0, 1, 2 }, chosen.Keys.OrderBy(k => k));
        Assert.All(chosen.Values, n => Assert.InRange(n, 150, 250));
    }

    [Fact]
    public void BareLandStopsNone_AndNothingBreaks_ItOnlySettles()
    {
        var land = Tended(Land());
        for (int id = 1; id <= 3; id++) Marching(land, id, T0.AddMinutes(id));
        var strikes = Strikes(Line(new[] { land }, T0.AddMinutes(10)), T0.AddMinutes(10));
        Assert.Equal(3, strikes.Count);
        Assert.All(strikes, s => Assert.False(s.Strike.Stopped));
        Assert.All(strikes, s => Assert.Null(s.Strike.Broke));
        Assert.All(land.State.Troubles, t => Assert.True(t.Judged && t.HasSettled(T0.AddMinutes(10))));
        Assert.True(TroubleRules.UnrestAt(land.State.Unrest, land.State.Troubles, T0.AddHours(5)) > 0);
    }

    [Fact]
    public void GoodWallsKillIt_AndWhatGetsThroughBreaksWhatItCameFor()
    {
        int stopped = 0;
        for (int id = 1; id <= 200; id++)
        {
            var land = Tended(Land(), Fortress().Append(Piece(1, BuildKind.Farm)).ToArray());
            Marching(land, id, T0.AddMinutes(1));
            var strike = Strikes(Line(new[] { land }, T0.AddMinutes(2)), T0.AddMinutes(2)).Single();
            if (strike.Strike.Stopped)
            {
                stopped++;
                Assert.Empty(land.State.Troubles);
                Assert.DoesNotContain(land.Pieces, p => p.IsBroken);
                continue;
            }
            var broke = Assert.Single(land.Pieces, p => p.IsBroken);
            Assert.Same(strike.Strike.Broke, broke);
            Assert.Equal(T0.AddMinutes(1).Ticks, broke.BrokenAtUtcTicks);
            // Its farm, or, sent at the Keep, one of the towers; and the region's own copy says so at once.
            Assert.Equal(strike.Trouble.Target == TroubleTarget.Keep ? BuildKind.Ballista : BuildKind.Farm, broke.Kind);
            if (broke.Kind == BuildKind.Farm) Assert.True(land.Region.Works.Single().BrokenAtUtcTicks > 0);
            else Assert.Equal(DefenceRules.Built(land.Pieces, 2, T0.AddMinutes(1)), land.Region.Built);
        }
        Assert.InRange(stopped, 180, 199);
    }

    [Fact]
    public void WhatItCameForGoneMeanwhile_ItTakesSomethingElse()
    {
        var land = Tended(Land(), Piece(1, BuildKind.Farm), Piece(2, BuildKind.Mine));
        var trouble = Marching(land, 1, T0.AddMinutes(1));
        (trouble.Target, trouble.TargetId, trouble.TargetKind) = (TroubleTarget.Piece, 1, BuildKind.Farm);
        land.Pieces.RemoveAll(p => p.Id == 1);
        Strikes(Line(new[] { land }, T0.AddMinutes(2)), T0.AddMinutes(2));
        Assert.NotEqual(1, trouble.TargetId);
        Assert.True(trouble.Judged);
    }

    /// <summary>Over the whole kingdom, three pieces at most in one absence; while its owner is there, there is no such mercy.</summary>
    [Fact]
    public void ThreeBreakInOneAbsence_AndNoMoreHoweverItIsCut()
    {
        List<TendedRegion> Kingdom() => Enumerable.Range(0, 2).Select(n =>
        {
            var land = Tended(Land("r" + (n + 1), n), Enumerable.Range(1, 8).Select(i => Piece(i, BuildKind.Farm)).Append(Piece(20, BuildKind.ArcherTower)).ToArray());
            for (int id = 1; id <= 3; id++) Marching(land, id, T0.AddMinutes((id * 2) + n));
            return land;
        }).ToList();
        static int Broken(IEnumerable<TendedRegion> k) => k.Sum(l => l.Pieces.Count(p => p.IsBroken));

        var away = Kingdom();
        Strikes(Line(away, T0.AddMinutes(20)), T0.AddMinutes(20));
        Assert.Equal(TroubleStrikes.MostBroken, Broken(away));
        Assert.All(away.SelectMany(l => l.State.Troubles), t => Assert.True(t.Judged));

        var cut = Kingdom();
        var kept = new List<long>();
        for (int m = 1; m <= 20; m++) Strikes(Line(cut, T0.AddMinutes(m), broken: kept), T0.AddMinutes(m));
        Assert.Equal(TroubleStrikes.MostBroken, Broken(cut));

        var watched = Kingdom();
        Strikes(Line(watched, T0.AddMinutes(20), T0, T0.AddHours(1)), T0.AddMinutes(20));
        Assert.Equal(6, Broken(watched));
    }

    /// <summary>Settled a piece at a time or all at once: the same is stopped, the same breaks, the same stands.</summary>
    [Fact]
    public void ManySettlesJudgeAsOneDoes()
    {
        for (int seed = 0; seed < 40; seed++)
        {
            var random = new Random(seed);
            int towers = random.Next(0, 12), hours = random.Next(3, 40);
            DateTime from = T0.AddMinutes(random.Next(0, 600)), until = from.AddMinutes(random.Next(0, 600));
            List<TendedRegion> Kingdom() => Enumerable.Range(0, 2).Select(n => Tended(Land("r" + (n + 1), n),
                Enumerable.Range(30, towers).Select(i => Piece(i, BuildKind.ArcherTower, 2))
                    .Concat(Enumerable.Range(1, 5).Select(i => Piece(i, BuildKind.Farm))).Append(Piece(9, BuildKind.Barracks, 3)).ToArray())).ToList();
            static IEnumerable<string> Words(IEnumerable<TendedRegion> k) => k.SelectMany(l =>
                l.Pieces.Select(p => $"{p.Id}:{(p.BrokenAtUtcTicks + (TimeSpan.TicksPerSecond / 2)) / TimeSpan.TicksPerSecond}").Concat(l.State.Troubles.Select(t => $"{t.Id}:{t.SiteId}:{t.Judged}:{t.TargetId}")));

            var end = T0.AddHours(hours);
            var once = Kingdom();
            Strikes(new TroubleTimeline("realm", once, new List<long>(), from, until, end), end);
            var pieces = Kingdom();
            var (arrivals, broken) = (new List<long>(), new List<long>());
            foreach (var at in Enumerable.Range(0, random.Next(1, 40)).Select(_ => T0.AddSeconds(random.Next(1, hours * 3600))).OrderBy(t => t).Append(end))
                Strikes(new TroubleTimeline("realm", pieces, arrivals, from, until, at, brokenAway: broken), at);
            Assert.Equal(Words(once), Words(pieces));
        }
    }

    [Fact]
    public void AGuardsFightThatEndsAsTheMarchDoes_ComesFirst()
    {
        var at = T0.AddMinutes(5);
        var land = Tended(Land(), Piece(1, BuildKind.Farm));
        var trouble = Marching(land, 1, at);
        var line = Line(new[] { land }, at);
        // What is at that very moment waits for the guard, who wins.
        Assert.Null(line.Advance(at, upTo: true));
        Assert.True(TroubleRules.Clear(land.State, trouble.Id, at));
        Assert.Null(line.Advance(at));
        Assert.DoesNotContain(land.Pieces, p => p.IsBroken);

        // Cut there by a settle in between, and lost: judged in the next one, once.
        var lost = Marching(land, 2, at);
        Assert.Single(Strikes(Line(new[] { land }, at), at));
        Assert.True(lost.Judged);
        Assert.Empty(Strikes(Line(new[] { land }, at.AddMinutes(1)), at.AddMinutes(1)));
    }

    [Fact]
    public void OnTheRoadItIsHeldOnce_AndGoesOnWhenTheFightEnds()
    {
        var region = Land();
        var trouble = new TroubleStanding { Id = 7, ArrivesAtUtcTicks = T0.AddMinutes(10).Ticks };
        Assert.Null(TroubleRoad.WhyNot(region, trouble, Player, T0));
        Assert.NotNull(TroubleRoad.WhyNot(region, trouble, Rival, T0));
        Assert.NotNull(TroubleRoad.WhyNot(region, trouble, Player, T0.AddMinutes(10)));

        TroubleRoad.Meet(trouble, T0.AddMinutes(9));
        Assert.False(trouble.HasSettled(T0.AddMinutes(20)));
        Assert.Null(TroubleRoad.WhyNot(region, trouble, Player, T0.AddMinutes(20)));   // the same fight, begun again
        TroubleRoad.Meet(trouble, T0.AddMinutes(20));
        Assert.Equal(T0.AddMinutes(9) + TroubleRoad.Hold, new DateTime(trouble.SettlesAtUtcTicks));

        TroubleRoad.LetGo(trouble, T0.AddMinutes(21));
        Assert.Equal(T0.AddMinutes(21).Ticks, trouble.SettlesAtUtcTicks);

        // Lost while it still had road to go: it isn't met twice, and gets there no sooner.
        var early = new TroubleStanding { Id = 8, ArrivesAtUtcTicks = T0.AddMinutes(10).Ticks };
        TroubleRoad.Meet(early, T0);
        TroubleRoad.LetGo(early, T0.AddMinutes(2));
        Assert.Equal(T0.AddMinutes(10).Ticks, early.SettlesAtUtcTicks);
        Assert.NotNull(TroubleRoad.WhyNot(region, early, Player, T0.AddMinutes(3)));

        var guarded = new TroubleStanding { Id = 9, ArrivesAtUtcTicks = T0.AddMinutes(10).Ticks, GuardUntilUtcTicks = T0.AddMinutes(6).Ticks };
        Assert.NotNull(TroubleRoad.WhyNot(region, guarded, Player, T0));
        Assert.Null(TroubleRoad.WhyNot(region, guarded, Player, T0.AddMinutes(6)));

        // One at a time in a land: the first is held, so the second waits; the first may be begun again.
        var (one, two) = (new TroubleStanding { Id = 10, ArrivesAtUtcTicks = T0.AddMinutes(10).Ticks }, new TroubleStanding { Id = 11, ArrivesAtUtcTicks = T0.AddMinutes(10).Ticks });
        region.Troubles = new List<TroubleStanding> { one, two };
        TroubleRoad.Meet(one, T0);
        Assert.Null(TroubleRoad.WhyNot(region, one, Player, T0.AddMinutes(1)));
        Assert.NotNull(TroubleRoad.WhyNot(region, two, Player, T0.AddMinutes(1)));
        TroubleRoad.LetGo(one, T0.AddMinutes(2));
        Assert.Null(TroubleRoad.WhyNot(region, two, Player, T0.AddMinutes(2)));

        Assert.True(TroubleRoad.TryRead(TroubleRoad.SiteIdOf("r40", 12), out var id, out int number));
        Assert.Equal(("r40", 12), (id, number));
        foreach (var bad in new[] { "trouble:", "trouble:r1", "trouble::t3", "trouble:r1:tx", "trouble:r1:t03", "trouble:r1:t-3", "r1:3", null }) Assert.False(TroubleRoad.TryRead(bad, out _, out _));
    }

    [Fact]
    public void TheReportReadsBackAsItWasWritten_AndAlwaysFitsItsLetter()
    {
        var report = new TroubleReport { Came = 7, AtTheWalls = 5, Standing = 1, Gold = 120, Goods = 34, Raiders = { FactionId.Grimjaw, FactionId.BoneSynod } };
        report.Beaten.Add(("The Vanguard", 1));
        report.Broken.Add(("r40", BuildKind.Farm));
        report.Places.Add((TroubleKind.Bandits, "r40:12"));
        var read = TroubleReport.Read(report.Write())!;
        Assert.Equal((7, 5, 1, 120L, 34L, false), (read.Came, read.AtTheWalls, read.Standing, read.Gold, read.Goods, read.Watched));
        Assert.Equal(report.Beaten, read.Beaten);
        Assert.Equal(report.Broken, read.Broken);
        Assert.Equal(report.Places, read.Places);

        for (int i = 0; i < 12; i++)
        {
            report.Beaten.Add((new string('W', 60) + i + ";|", i));
            report.Places.Add((TroubleKind.Beast, "r126:" + i));
        }
        var cut = report.Write();
        Assert.True(cut.Length <= TroubleReport.MostLength);
        Assert.Equal(7, TroubleReport.Read(cut)!.Came);
        Assert.Equal(report.Broken, TroubleReport.Read(cut)!.Broken);
        Assert.Equal(new[] { FactionId.Grimjaw, FactionId.BoneSynod }, TroubleReport.Read(cut)!.Raiders);
        Assert.Empty(TroubleReport.Read("0;1;0;1;0;0;;;0,r1:s1")!.Raiders);
        Assert.Null(TroubleReport.Read("1:1:r1"));
    }

    [Fact]
    public void TheMapCarriesATroubleAndABrokenWorkWhole()
    {
        var region = Land();
        var blob = TestWorld.Blob(region);
        var node = WorldRegionBlob.FindRegion(blob, "r1")!;
        var trouble = new TroubleStanding
        {
            Id = 3, Kind = TroubleKind.Beast, Level = 12, Tier = 2, SiteId = "r1:4", ArrivesAtUtcTicks = T0.Ticks, Target = TroubleTarget.Piece, TargetId = 8,
            TargetKind = BuildKind.Mine, TargetX = 31, TargetY = 42, MetUntilUtcTicks = T0.Ticks + 11, GuardUntilUtcTicks = T0.Ticks + 12, Judged = true
        };
        WorldRegionBlob.SetTending(node, new[] { trouble }, null);
        var work = Piece(8, BuildKind.Mine);
        work.BrokenAtUtcTicks = 99;
        WorldRegionBlob.SetWorks(node, WorksRules.WorksOf("r1", new[] { work }));

        var read = WorldRegionBlob.ReadRegion(node);
        Assert.Equivalent(trouble, read.Troubles.Single(), strict: true);

        // Where a hall stands is not for everyone to read.
        trouble.TargetKind = BuildKind.Storehouse;
        WorldRegionBlob.SetTending(node, new[] { trouble }, null);
        var hall = WorldRegionBlob.ReadRegion(node).Troubles.Single();
        Assert.Equal((8, BuildKind.Storehouse, 0, 0), (hall.TargetId, hall.TargetKind, hall.TargetX, hall.TargetY));
        Assert.Equal(99, read.Works.Single().BrokenAtUtcTicks);
    }

    // ------------------------------------------------ the service

    private async Task RealmAsync(params BuiltPiece[] pieces)
    {
        var region = Land();
        TroubleStrikes.Restamp(region, pieces, _now);
        _realm = (await _db.AddInstanceAsync(TestIds.Owner, TestIds.Owner)).Id;
        var blob = TestWorld.Blob(region);
        var node = WorldRegionBlob.FindRegion(blob, "r1")!;
        WorldRegionBlob.SetWorks(node, region.Works);
        WorldRegionBlob.SetHalls(node, region.Halls);
        WorldRegionBlob.SetBuilt(node, region.Built, region.Toughened);
        await _db.AddWorldAsync(_realm, blob);
        foreach (var user in new[] { Player, Rival })
            await _db.AddPlayerSaveAsync(_realm, user, TestSave.ToJson(TestSave.Roster(TestSave.Character(Hero, 20))));
        if (pieces.Length > 0)
            _db.RegionBuilds.Add(new RegionBuild
            {
                GameInstanceId = _realm, RegionId = "r1", OwnerUserId = Player, RegionSeed = region.Seed, CreatedAt = _now, UpdatedAt = _now,
                Document = new RegionBuildDocument { NextId = 100, Pieces = pieces.ToList() }.Write()
            });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        await SettleAsync();
    }

    private async Task SettleAsync()
    {
        await Tending.SettleIfDueAsync(_realm, Player);
        _db.ChangeTracker.Clear();
    }

    private Task SeenAsync() => RegionTendingService.SeenAsync(_db, _realm, Player, _now);

    private async Task ForceAsync(string what)
    {
        await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            var world = await realm.LoadMapAsync();
            await Tending.ForceAsync(_realm, Player, world!, "r1", what, _now);
            await realm.SaveMapAsync(null);
            return 0;
        });
        _db.ChangeTracker.Clear();
    }

    /// <summary>Sends a trouble at one piece, in the row, as if it had rolled so.</summary>
    private async Task<TroubleStanding> ComesForAsync(int pieceId)
    {
        await ForceAsync("arrive");
        var row = await _db.RegionTendings.SingleAsync();
        var doc = JsonNode.Parse(row.State)!;
        var last = doc["s"]!["Troubles"]!.AsArray().Last()!;
        last["Target"] = (int)(pieceId == 0 ? TroubleTarget.Keep : TroubleTarget.Piece);
        last["TargetId"] = pieceId;
        row.State = doc.ToJsonString();
        var trouble = RegionTendingService.ReadState(row.State)!.Troubles.Last();
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return trouble;
    }

    private async Task<WorldRegionData> RegionAsync() => TestWorld.ReadRegion(await _db.ReadWorldAsync(_realm), "r1");
    private async Task<List<BuiltPiece>> PiecesAsync() => RegionBuildDocument.Read((await _db.RegionBuilds.AsNoTracking().SingleAsync()).Document).Pieces;

    private async Task<Guid> CompanyAsync(string userId = Player)
    {
        var party = new PlayerParty
        {
            GameInstanceId = _realm, UserId = userId, Name = "The Vanguard", CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { Hero }),
            State = CompanyState.Idle, RegionId = "r1", SiteId = TestWorld.KeepIn(await RegionAsync())
        };
        _db.PlayerParties.Add(party);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return party.Id;
    }

    [Fact]
    public async Task ItsWorkersArePaidUpToTheBreak_AndAgainFromTheMending()
    {
        var farm = Piece(1, BuildKind.Farm);
        await RealmAsync(farm);
        var trouble = await ComesForAsync(1);
        var from = _now;
        _db.HiredWorkers.Add(new HiredWorker
        {
            GameInstanceId = _realm, UserId = Player, Name = "Tam", Trade = ResourceTrade.Farmer, Tier = WorkerTier.Local, HiredAt = from,
            SiteId = WorksRules.SiteIdOf("r1", farm), AssignedAt = from, RatePerHour = 600, LastSettledAt = from
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        async Task<HiredWorker> TamAsync() => await _db.HiredWorkers.AsNoTracking().SingleAsync();

        // Long after it got there, with nobody to judge it yet: paid only as far as is certain.
        _now = new DateTime(trouble.ArrivesAtUtcTicks, DateTimeKind.Utc).AddHours(3);
        await Hiring.SettlePlayerAsync(_realm, Player);
        _db.ChangeTracker.Clear();
        Assert.Equal(trouble.ArrivesAtUtcTicks, (await TamAsync()).LastSettledAt.Ticks);
        int upTo = (await TamAsync()).LifetimeOutput is var n ? (int)n : 0;
        Assert.InRange(upTo, 100, 400);   // twenty minutes at 600 an hour, give or take his rates

        await SettleAsync();
        Assert.Equal(trouble.ArrivesAtUtcTicks, (await PiecesAsync()).Single().BrokenAtUtcTicks);
        Assert.Equal(trouble.ArrivesAtUtcTicks, (await RegionAsync()).Works.Single().BrokenAtUtcTicks);
        await Hiring.SettlePlayerAsync(_realm, Player);
        _db.ChangeTracker.Clear();
        Assert.Equal(upTo, (await TamAsync()).LifetimeOutput);
        Assert.Equal(_now, (await TamAsync()).LastSettledAt);

        // Mended, he works again from then: nothing for the hours it lay broken.
        await Wallet.GrantAsync(_realm, Player, new[] { "Timber", "Stone", "Ore", "Hides", "Grain" }.Select(g => new MaterialGrant { MaterialName = g, Quantity = 500 }).ToList(), "test");
        var mended = await Builds.MendAsync(_realm, Player, "r1", new[] { 1 });
        Assert.True(mended.Succeeded, mended.Message);
        _db.ChangeTracker.Clear();
        Assert.Equal(0, (await RegionAsync()).Works.Single().BrokenAtUtcTicks);
        Assert.Equal(upTo, (await TamAsync()).LifetimeOutput);
        await ForceAsync("settle");
        _now = _now.AddMinutes(15);
        await Hiring.SettlePlayerAsync(_realm, Player);
        Assert.InRange((await TamAsync()).LifetimeOutput, upTo + 1, upTo + 400);
    }

    [Fact]
    public async Task AnOrderJudgesWhatIsDueFirst_AndKeepsItEvenWhenRefused()
    {
        await RealmAsync(Piece(1, BuildKind.Farm));
        await ComesForAsync(1);
        _now = _now.AddMinutes(25);
        // Nothing to pay with: refused, but what broke before it is broken, on the row and on the map.
        var refused = await Builds.PlaceAsync(_realm, Player, "r1", new[] { new PlacePiece(BuildKind.ArcherTower, 200, 200, false) });
        Assert.False(refused.Succeeded);
        _db.ChangeTracker.Clear();
        Assert.True((await PiecesAsync()).Single().IsBroken);
        Assert.True((await RegionAsync()).Works.Single().BrokenAtUtcTicks > 0);
        Assert.True((await RegionAsync()).Troubles.Single().Judged);
    }

    [Fact]
    public async Task TheWallsKill_AndItIsPaidAThird_InTheOneReport()
    {
        await RealmAsync(Fortress().Append(Piece(1, BuildKind.Farm)).ToArray());
        long had = await Gold.BalanceAsync(_realm, Player, _now);
        for (int i = 0; i < 4; i++)
        {
            await ForceAsync("arrive");
            _now = _now.AddMinutes(21);
            await SettleAsync();
        }
        Assert.Empty(await _db.Letters.ToListAsync());
        await SeenAsync();
        _db.ChangeTracker.Clear();
        await SettleAsync();
        await SettleAsync();

        var letter = await _db.Letters.SingleAsync();
        Assert.Equal(nameof(LetterKind.TroubleReport), letter.Kind);
        var report = TroubleReport.Read(letter.Detail)!;
        Assert.False(report.Watched);
        Assert.InRange(report.Came, 4, 5);
        Assert.InRange(report.AtTheWalls, 1, 5);   // the realm is new each time, and so are its dice
        Assert.True(report.Gold > 0);
        Assert.Equal(had + report.Gold, await Gold.BalanceAsync(_realm, Player, _now));
        Assert.Empty(await _db.AutoFightReports.ToListAsync());
    }

    [Fact]
    public async Task SomethingBrokenWhileTheyAreThere_IsToldAtOnce()
    {
        await RealmAsync(Piece(1, BuildKind.Farm));
        await SeenAsync();
        _db.ChangeTracker.Clear();
        await ComesForAsync(1);
        _now = _now.AddMinutes(4);
        await SeenAsync();
        _db.ChangeTracker.Clear();
        await ForceAsync("settle");
        var letter = await _db.Letters.SingleAsync(l => l.Kind == nameof(LetterKind.TroubleReport));
        var report = TroubleReport.Read(letter.Detail)!;
        Assert.True(report.Watched);
        Assert.Equal(("r1", BuildKind.Farm), Assert.Single(report.Broken));
        Assert.Equal(1, report.Standing);
    }

    [Fact]
    public async Task ARowFromBeforeTroubleWasJudged_KeepsWhatStands_AndAimsWhatMarches()
    {
        await RealmAsync(Piece(1, BuildKind.Farm));
        var region = await RegionAsync();
        var places = HuntRules.Places(region, RegionGenerator.Generate(region)).Take(2).ToList();
        var row = await _db.RegionTendings.SingleAsync();
        row.State = "{\"v\":1,\"s\":{\"Progress\":0,\"DueSinceUtcTicks\":0,\"SettledToUtcTicks\":" + _now.Ticks + ",\"Arrivals\":2,\"Troubles\":[" +
            $"{{\"Id\":1,\"Kind\":0,\"Level\":5,\"Tier\":2,\"SiteId\":\"{places[0].SiteId}\",\"ArrivesAtUtcTicks\":{_now.AddHours(-1).Ticks}}}," +
            $"{{\"Id\":2,\"Kind\":0,\"Level\":5,\"Tier\":2,\"SiteId\":\"{places[1].SiteId}\",\"ArrivesAtUtcTicks\":{_now.AddMinutes(5).Ticks}}}]," +
            $"\"Unrest\":{{\"Value\":4,\"AtUtcTicks\":{_now.Ticks}}}}}}}";
        row.NextAt = _now;
        var kingdom = await _db.KingdomTendings.SingleAsync();
        kingdom.Arrivals = "{\"v\":1,\"Recent\":[" + _now.AddMinutes(-15).Ticks + "],\"Untold\":[{\"RegionId\":\"r1\",\"Id\":1}]}";
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        await SettleAsync();
        var troubles = (await RegionAsync()).Troubles;
        Assert.True(troubles.Single(t => t.Id == 1).Judged);
        Assert.False((await PiecesAsync()).Single().IsBroken);
        Assert.NotEqual(TroubleTarget.None, troubles.Single(t => t.Id == 2).Target);
        // Its kingdom's hour and what is still to be told came through.
        var after = JsonNode.Parse((await _db.KingdomTendings.AsNoTracking().SingleAsync()).Arrivals)!;
        Assert.Single(after["Untold"]!.AsArray());
        Assert.Single(after["Recent"]!.AsArray());
    }

    // ------------------------------------------------ on the road

    private async Task<(PveOutcome Outcome, Guid RunId)> MeetAsync(TroubleStanding trouble, Guid company, string user = Player)
    {
        var begun = await Pve.BeginTroubleAsync(_realm, user, new PveBeginRequest(TroubleRoad.SiteIdOf("r1", trouble.Id), SharedContract.Version, null, company));
        _db.ChangeTracker.Clear();
        return begun;
    }

    private async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimAsync(Guid run)
    {
        var (outcome, response, _) = await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            var claimed = await Pve.ClaimAsync(_realm, Player, "p", new PveClaimRequest(run, SharedContract.Version));
            if (claimed.Outcome.Succeeded) await realm.SaveMapAsync(null);   // as the controller does
            return claimed;
        });
        _db.ChangeTracker.Clear();
        return (outcome, response);
    }

    /// <summary>The fight was begun that long ago, by the clock and by the run.</summary>
    private async Task LaterAsync(TimeSpan by)
    {
        _now += by;
        foreach (var run in await _db.PveRuns.ToListAsync()) run.StartedAt = run.StartedAt < _now - by ? run.StartedAt : _now - by;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task MetAndBeatenOnTheRoad_ItIsGone_PaysMoreThanAClear_AndBreaksNothing()
    {
        _now = DateTime.UtcNow.AddMinutes(-25);
        await RealmAsync(Piece(1, BuildKind.Farm));
        var trouble = await ComesForAsync(1);
        _now = _now.AddMinutes(18);
        var (begun, run) = await MeetAsync(trouble, await CompanyAsync());
        Assert.True(begun.Succeeded, begun.Message);
        Assert.True((await RegionAsync()).Troubles.Single().IsHeldByPlayer(_now));
        var quoted = await Pve.PayOfAsync(_realm, TroubleRoad.SiteIdOf("r1", trouble.Id), null, null, null, null, null);

        // Past the end of its march, the fight still on: nothing is judged.
        await LaterAsync(TimeSpan.FromMinutes(5));
        await SettleAsync();
        Assert.False((await PiecesAsync()).Single().IsBroken);

        var (won, paid) = await ClaimAsync(run);
        Assert.True(won.Succeeded, won.Message);
        Assert.Null((await RegionAsync()).Troubles);
        Assert.False((await PiecesAsync()).Single().IsBroken);
        Assert.Equal(quoted!.Experience, paid!.Experience);
        Assert.Equal(quoted.Gold, paid.Gold);
        var region = await RegionAsync();
        var type = RegionGenerator.Generate(region).FindSite(trouble.SiteId)!.Type;
        var clear = RunRewardCalculator.Calculate(trouble.Level, trouble.Tier, _content.RunTuning, null, Random.Shared, site: type);
        Assert.Equal((long)Math.Round(clear.Experience * TroubleRoad.Pay), paid.Experience);
        Assert.False(paid.WorldRewards);
        Assert.Empty(await _db.PlayerSiteClears.ToListAsync());

        var (again, _) = await ClaimAsync(run);
        Assert.Equal(PveError.RunAlreadyClaimed, again.Error);
    }

    [Fact]
    public async Task AFactionsRaidBeatenOnTheRoad_ChargesTheFaction()
    {
        _now = DateTime.UtcNow.AddMinutes(-25);
        await RealmAsync(Piece(1, BuildKind.Farm));
        _db.FactionStates.Add(new FactionState { GameInstanceId = _realm, Faction = FactionId.Grimjaw, Strength = 1000, SettledAtUtc = _now });
        await _db.SaveChangesAsync();
        await RealmLock.RunAsync(_db, _realm, async realm =>
        {
            var world = await realm.LoadMapAsync();
            Assert.True(await Tending.SendRaidAsync(_realm, Player, world!, "r1", new RaidOrder { Faction = FactionId.Grimjaw, From = -1, Share = 1, March = 400 }));
            await realm.SaveMapAsync(null);
            return 0;
        });
        _db.ChangeTracker.Clear();
        var trouble = (await RegionAsync()).Troubles.Single(t => t.Faction == FactionId.Grimjaw);
        _now = _now.AddMinutes(18);
        var (begun, run) = await MeetAsync(trouble, await CompanyAsync());
        Assert.True(begun.Succeeded, begun.Message);
        await LaterAsync(TimeSpan.FromMinutes(5));
        Assert.Null((await _db.FactionStates.AsNoTracking().SingleAsync()).BloodiedUntilUtc);
        var (won, _) = await ClaimAsync(run);
        Assert.True(won.Succeeded, won.Message);
        Assert.NotNull((await _db.FactionStates.AsNoTracking().SingleAsync()).BloodiedUntilUtc);
    }

    [Fact]
    public async Task GivenUp_ItGoesOnToWhatItCameFor_BloodiesTheParty_AndIsNotMetTwice()
    {
        await RealmAsync(Piece(1, BuildKind.Farm));
        var trouble = await ComesForAsync(1);
        _now = _now.AddMinutes(18);
        var company = await CompanyAsync();
        var (_, run) = await MeetAsync(trouble, company);
        await LaterAsync(TimeSpan.FromMinutes(5));
        var (gave, lost) = await Pve.AbandonAsync(_realm, Player, new PveAbandonRequest(run, SharedContract.Version));
        _db.ChangeTracker.Clear();
        Assert.True(gave.Succeeded, gave.Message);
        Assert.NotEmpty(lost!.Bloodied);
        Assert.True((await PiecesAsync()).Single().IsBroken);
        Assert.Equal(_now.Ticks, (await PiecesAsync()).Single().BrokenAtUtcTicks);
        Assert.False((await MeetAsync(trouble, company)).Outcome.Succeeded);
        Assert.False((await ClaimAsync(run)).Outcome.Succeeded);
    }

    [Fact]
    public async Task AFightThatOutlastsItsHold_IsNotPaid()
    {
        _now = DateTime.UtcNow.AddMinutes(-50);
        await RealmAsync(Piece(1, BuildKind.Farm));
        var trouble = await ComesForAsync(1);
        _now = _now.AddMinutes(18);
        var (_, run) = await MeetAsync(trouble, await CompanyAsync());
        await LaterAsync(TroubleRoad.Hold + TimeSpan.FromMinutes(1));
        var (late, _) = await ClaimAsync(run);
        Assert.Equal(PveError.SiteClosed, late.Error);
        Assert.True((await PiecesAsync()).Single().IsBroken);
        Assert.True((await RegionAsync()).Troubles.Single().Judged);
    }

    [Fact]
    public async Task OnlyItsHolderMeetsIt_WithACompanyInTheLand_AndNotInAnInstant()
    {
        await RealmAsync(Piece(1, BuildKind.Farm));
        var trouble = await ComesForAsync(1);
        Assert.Equal(PveError.SiteClosed, (await MeetAsync(trouble, await CompanyAsync(Rival), Rival)).Outcome.Error);
        Assert.Equal(PveError.NoCompanyThere, (await MeetAsync(trouble, Guid.NewGuid())).Outcome.Error);
        var mine = await CompanyAsync();
        var (begun, run) = await MeetAsync(trouble, mine);
        Assert.True(begun.Succeeded, begun.Message);
        // Begun again inside the hold (the game restarted): one open run, the same hold.
        var hold = (await RegionAsync()).Troubles.Single().MetUntilUtcTicks;
        _now = _now.AddMinutes(1);
        (begun, run) = await MeetAsync(trouble, mine);
        Assert.True(begun.Succeeded, begun.Message);
        Assert.Single(await _db.PveRuns.ToListAsync());
        Assert.Equal(hold, (await RegionAsync()).Troubles.Single().MetUntilUtcTicks);
        var (soon, _) = await ClaimAsync(run);
        Assert.Equal(PveError.RunTooFast, soon.Error);
    }
}
