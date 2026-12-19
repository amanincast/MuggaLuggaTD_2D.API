using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Tests.TestSupport;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>What follows from a siege (bases B10b): the land bare and the attacker's, the loser paid their quarter once, and everyone where they should be.</summary>
public partial class BaseSiegeTests
{
    private BaseSiegeEndings Endings => EndingsOf(_db, _hub, () => _now);

    private async Task<BaseSiegeResultDto> WinAsync(params int[] broken)
    {
        var run = await BegunAsync();
        _now = _now.AddMinutes(10);
        return await ClaimAsync(run.SiegeId, true, broken);
    }

    private async Task<PlayerParty> HolderCompanyAsync(string name, Action<PlayerParty> place)
    {
        var party = new PlayerParty { GameInstanceId = _realm, UserId = Holder, Name = name, CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { "h-" + name }) };
        place(party);
        _db.PlayerParties.Add(party);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return party;
    }

    private Task<PlayerParty> CompanyAsync(Guid id) => _db.PlayerParties.AsNoTracking().SingleAsync(p => p.Id == id);
    private static string Keep(string id) => TestWorld.KeepIn(Land(Holder, id, id == "r1" ? 1 : 0, id == "r1" ? 0 : 1));

    [Fact]
    public async Task Taken_TheLandIsBare_ItsLoserPaidAQuarterOnce_AndThePriceStaysSpent()
    {
        await SetUpAsync();
        var purse = await PurseAsync();
        var won = await WinAsync(1);
        var land = await RegionAsync();
        Assert.Equal((1, 0, 0, 100, false), (land.Entrenchment, land.Built, land.Toughened, land.Resolve, GuardRules.IsGuarded(land)));
        Assert.Null(land.Works);
        Assert.True(SiegeRules.IsUnderTruce(land, _now.AddHours(3)));
        Assert.Empty(await _db.RegionBuilds.ToListAsync());

        // Four pieces at 40 timber: a quarter of it all, not of each rounded down.
        Assert.Equal(40, (await _db.PlayerMaterials.AsNoTracking().SingleAsync(m => m.UserId == Holder && m.MaterialName == ResourceNodeRules.Timber)).Quantity);
        var row = await RowAsync();
        Assert.Equal((BaseSiegeState.Won, false), (row.State, row.RefundDue));
        Assert.True((await PurseAsync()).Timber < purse.Timber);

        var after = await PurseAsync();
        Assert.Equal("Won", (await ClaimAsync(won.SiegeId, true, 1)).State);
        await SweepAsync();
        Assert.Equal(after.Timber, (await PurseAsync()).Timber);
        Assert.Equal(40, (await _db.PlayerMaterials.AsNoTracking().SingleAsync(m => m.UserId == Holder && m.MaterialName == ResourceNodeRules.Timber)).Quantity);
    }

    [Fact]
    public async Task Taken_TheAttackersStandAtTheKeep_AndTheLosersOthersWalkOffUnhurt()
    {
        await SetUpAsync();
        var resting = await HolderCompanyAsync("Second", p => { p.RegionId = "r1"; p.SiteId = Keep("r1"); });
        // It stood at the farm, which is gone by the time it leaves.
        var farming = await HolderCompanyAsync("Third", p => { p.RegionId = "r1"; p.SiteId = WorksRules.SiteIdOf("r1", Piece(3, BuildKind.Farm)); });
        var elsewhere = await HolderCompanyAsync("Fourth", p => { p.RegionId = "r2"; p.SiteId = Keep("r2"); });
        await WinAsync(1);

        var victors = await CompanyAsync(_company);
        Assert.Equal((CompanyState.Idle, "r1", Keep("r1")), (victors.State, victors.RegionId, victors.SiteId));
        foreach (var id in new[] { resting.Id, farming.Id })
        {
            var walks = await CompanyAsync(id);
            Assert.Equal((CompanyState.Travelling, "r2"), (walks.State, SiteSpec.RegionIdOf(walks.ToSiteId)));
        }
        Assert.Equal(CompanyState.Idle, (await CompanyAsync(elsewhere.Id)).State);
        Assert.Empty(await _db.BloodiedCharacters.AsNoTracking().Where(b => b.UserId == Holder && b.CharacterId.StartsWith("h-")).ToListAsync());
    }

    [Fact]
    public async Task Taken_OneBesiegingFromThere_IsLeftUntilItsSiegeIsOver()
    {
        await SetUpAsync();
        var away = await HolderCompanyAsync("Away", p => { p.RegionId = "r1"; p.SiteId = Keep("r1"); });
        var run = await BegunAsync();
        _db.BaseSieges.Add(new BaseSiege { GameInstanceId = _realm, SeasonNumber = (await RowAsync()).SeasonNumber, RegionId = "rx", AttackerUserId = Holder, DefenderUserId = "third", CompanyId = away.Id, BeganAt = _now, HoldEndsAt = _now.AddMinutes(17) });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        _now = _now.AddMinutes(10);
        await ClaimAsync(run.SiegeId, true, 1);
        Assert.Equal((CompanyState.Idle, "r1"), ((await CompanyAsync(away.Id)).State, (await CompanyAsync(away.Id)).RegionId));
    }

    [Fact]
    public async Task Taken_OnlyTheGuardIsBloodied_NotASecondUnderTheSameOrder()
    {
        await SetUpAsync();
        var guard = await _db.PlayerParties.SingleAsync(p => p.Name == "The Wardens");
        (guard.AutoMode, guard.AutoOrder, guard.AutoRegionId, guard.AutoGuardSince) = (true, AutoOrder.Guard, "r1", _now.AddHours(-3));
        var hunter = new PlayerParty { GameInstanceId = _realm, UserId = Holder, Name = "Hunters", CharacterIdsJson = MarchingArmy.WriteIds(new List<string> { "h1" }), RegionId = "r1", SiteId = Keep("r1"),
            AutoMode = true, AutoOrder = AutoOrder.Guard, AutoRegionId = "r1", AutoGuardSince = _now.AddHours(-1) };
        _db.PlayerParties.Add(hunter);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        await ChangeWorldAsync(world => WorldRegionBlob.CaptureRegion(WorldRegionBlob.FindRegion(world, "r1")!, Attacker, "Ann", _now));

        Assert.Equal(new[] { "g1", "g2" }, (await _db.BloodiedCharacters.AsNoTracking().Where(b => b.UserId == Holder).ToListAsync()).Select(b => b.CharacterId).Order());
        Assert.Equal(CompanyState.Travelling, (await CompanyAsync(hunter.Id)).State);
        Assert.EndsWith("|unhurt", (await _db.Letters.AsNoTracking().SingleAsync(l => l.SubjectId == hunter.Id.ToString())).Detail);
        Assert.DoesNotContain("unhurt", (await _db.Letters.AsNoTracking().SingleAsync(l => l.SubjectId == guard.Id.ToString())).Detail);
    }

    [Fact]
    public async Task TakenLand_NeedsASteward_BeyondTheSeatsRingOnly()
    {
        await SetUpAsync();
        await WinAsync(1);
        Assert.False((await RegionAsync()).StewardNeeded);   // it touches the seat

        await ChangeWorldAsync(world => WorldRegionBlob.FindRegion(world, "r0")!["IsCapital"] = false);
        _db.BaseSiegeHeroes.RemoveRange(await _db.BaseSiegeHeroes.ToListAsync());
        (await _db.PlayerParties.SingleAsync(p => p.Id == _company)).RegionId = "r0";
        (await _db.PlayerParties.SingleAsync(p => p.Id == _company)).SiteId = TestWorld.KeepIn(Land(Attacker, "r0", 0, 0));
        _db.KingdomTendings.RemoveRange(await _db.KingdomTendings.ToListAsync());
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        _now = _now.AddHours(9);
        var run = await BegunAsync("r2", "two");
        _now = _now.AddMinutes(10);
        await ClaimAsync(run.SiegeId, true);
        var land = await RegionAsync("r2");
        Assert.True(land.StewardNeeded && StewardRules.IsUnruly(land));
        Assert.Equal(0, SeasonScoreRules.RateFor(land));
    }

    [Fact]
    public async Task Points_OnceADayForTheTwoOfThem_TakingAndHoldingApart()
    {
        await SetUpAsync();
        await WinAsync(1);
        var first = await RowAsync();
        Assert.Equal((300, (int?)null), (first.AttackerPoints, first.DefenderPoints));

        BaseSiege Row(string attacker, string defender, BaseSiegeState state) => new()
        {
            GameInstanceId = _realm, SeasonNumber = first.SeasonNumber, RegionId = "r2", AttackerUserId = attacker, DefenderUserId = defender, CompanyId = Guid.NewGuid(),
            State = state, BrokenPieceIds = "[2]", BeganAt = _now, HoldEndsAt = _now
        };
        async Task<int?> EndAsync(BaseSiege siege, DateTime at)
        {
            siege.ResolvedAt = at;
            _db.BaseSieges.Add(siege);
            await _db.SaveChangesAsync();
            await RealmLock.RunAsync(_db, _realm, async realm =>
            {
                var tracked = await _db.BaseSieges.SingleAsync(s => s.Id == siege.Id);
                await EndingsOf(_db, _hub, () => at).ApplyAsync(realm, tracked, (await realm.LoadMapAsync())!, at);
                return 0;
            });
            _db.ChangeTracker.Clear();
            var row = await _db.BaseSieges.AsNoTracking().SingleAsync(s => s.Id == siege.Id);
            return siege.State == BaseSiegeState.Won ? row.AttackerPoints : row.DefenderPoints;
        }
        // The other way round, the same day: nothing. Holding is counted apart. A day later, both pay again.
        Assert.Equal(0, await EndAsync(Row(Holder, Attacker, BaseSiegeState.Won), _now.AddHours(5)));
        Assert.Equal(150, await EndAsync(Row(Attacker, Holder, BaseSiegeState.Held), _now.AddHours(6)));
        Assert.Equal(0, await EndAsync(Row(Holder, Attacker, BaseSiegeState.Held), _now.AddHours(7)));
        Assert.Equal(300, await EndAsync(Row(Attacker, Holder, BaseSiegeState.Won), _now.AddHours(25)));
    }

    [Fact]
    public async Task BothAreTold_OnceEach_AndMayReadTheReport_WhichHidesTrapsNeverMet()
    {
        await SetUpAsync();
        var build = await _db.RegionBuilds.SingleAsync();
        var document = RegionBuildDocument.Read(build.Document);
        document.Pieces.AddRange(new[] { Piece(5, BuildKind.FireTrap), Piece(6, BuildKind.Spikes) });
        build.Document = document.Write();
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var run = await BegunAsync();
        _now = _now.AddMinutes(10);
        var blows = new List<SiegeBlowDto> { new(1, 900), new(5, 1200), new(2, 50), new(77, 9), new(1, -4) };
        Assert.True((await Service.ClaimAsync(_realm, Attacker, run.SiegeId, new BaseSiegeClaimRequest(true, new List<int> { 2 }, blows))).Ok);
        _db.ChangeTracker.Clear();

        var letters = await _db.Letters.AsNoTracking().Where(l => l.SubjectId == run.SiegeId.ToString() && l.Kind != nameof(LetterKind.BaseBesieged)).ToListAsync();
        Assert.Equal(2, letters.Count);
        var lost = letters.Single(l => l.UserId == Holder);
        Assert.Equal((nameof(LetterKind.SiegeResultOnYou), "Ann"), (lost.Kind, lost.ActorName));
        var read = SiegeLetter.Read(lost.Detail);
        Assert.Equal((SiegeLetter.Lost, ResourceNodeRules.Timber, 60), (read.Outcome, read.Returned.Single().Good, read.Returned.Single().Quantity));
        Assert.Equal((nameof(LetterKind.YourSiegeResult), SiegeLetter.Won), (letters.Single(l => l.UserId == Attacker).Kind, letters.Single(l => l.UserId == Attacker).Detail));
        Assert.Equal(nameof(WarLogKind.SiegeWon), (await _db.WarLog.AsNoTracking().SingleAsync()).Kind);

        var theirs = (await Endings.ReportAsync(_realm, Attacker, run.SiegeId))!;
        Assert.Equal(new[] { 5, 1 }, theirs.Blows.Select(b => b.Id));   // a wall strikes nobody, and 77 never stood
        Assert.Equal(new[] { 2 }, theirs.Fell);
        Assert.Equal(300, theirs.Points);
        Assert.Contains(theirs.Pieces, p => p.Id == 5);
        Assert.DoesNotContain(theirs.Pieces, p => p.Id == 6);
        Assert.Contains((await Endings.ReportAsync(_realm, Holder, run.SiegeId))!.Pieces, p => p.Id == 6);
        Assert.Null(await Endings.ReportAsync(_realm, "somebody else", run.SiegeId));
    }

    [Fact]
    public async Task TheLosersWorkers_ArePaidByTheLandAsItWas_ThenGoHome()
    {
        await SetUpAsync();
        var build = await _db.RegionBuilds.SingleAsync();
        var document = RegionBuildDocument.Read(build.Document);
        document.Pieces.Add(Piece(7, BuildKind.Mine));
        build.Document = document.Write();
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        await ChangeWorldAsync(world => WorldRegionBlob.SetWorks(WorldRegionBlob.FindRegion(world, "r1")!, WorksRules.WorksOf("r1", document.Pieces)));
        string mine = WorksRules.SiteIdOf("r1", document.Pieces.Single(p => p.Id == 7));
        var run = await BegunAsync();
        _now = _now.AddMinutes(10);
        // Enough, at this rate, for the mine to turn up Glimmer: a mine that is gone turns up none.
        _db.HiredWorkers.Add(new HiredWorker { GameInstanceId = _realm, UserId = Holder, Name = "Digger", SiteId = mine, RatePerHour = GlimmerRules.MinedEvery * 4, AssignedAt = _now.AddHours(-1), LastSettledAt = _now.AddMinutes(-30) });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        await ClaimAsync(run.SiegeId, true, 1);

        Assert.Null((await _db.HiredWorkers.AsNoTracking().SingleAsync()).SiteId);
        var goods = await _db.PlayerMaterials.AsNoTracking().Where(m => m.UserId == Holder).ToDictionaryAsync(m => m.MaterialName, m => m.Quantity);
        Assert.True(goods.GetValueOrDefault(GlimmerRules.Name) > 0, string.Join(",", goods));
    }

    [Fact]
    public async Task Taken_OneWithNowhereToGo_Stays_AndIsNotSaidToWalk()
    {
        await SetUpAsync();
        var resting = await HolderCompanyAsync("Second", p => { p.RegionId = "r1"; p.SiteId = Keep("r1"); });
        await ChangeWorldAsync(world =>
        {
            foreach (var id in new[] { "r2", "r9" }) WorldRegionBlob.CaptureRegion(WorldRegionBlob.FindRegion(world, id)!, "third", "Third", _now);
        });
        var won = await WinAsync(1);
        Assert.Equal((CompanyState.Idle, "r1"), ((await CompanyAsync(resting.Id)).State, (await CompanyAsync(resting.Id)).RegionId));
        var letter = await _db.Letters.AsNoTracking().SingleAsync(l => l.SubjectId == won.SiegeId.ToString() && l.Kind == nameof(LetterKind.SiegeResultOnYou));
        Assert.Empty(SiegeLetter.Read(letter.Detail).Walked);
    }

    [Fact]
    public async Task CalledOff_BesiegersWhoseOwnLandFell_WalkHome()
    {
        await SetUpAsync();
        await ChangeWorldAsync(world => WorldRegionBlob.CaptureRegion(WorldRegionBlob.FindRegion(world, "r2")!, Attacker, "Ann", _now));
        await BegunAsync();
        await ChangeWorldAsync(world => WorldRegionBlob.CaptureRegion(WorldRegionBlob.FindRegion(world, "r0")!, "third", "Third", _now));
        Assert.Equal(CompanyState.Idle, (await CompanyAsync(_company)).State);
        await ChangeWorldAsync(world => WorldRegionBlob.CaptureRegion(WorldRegionBlob.FindRegion(world, "r1")!, "third", "Third", _now));
        Assert.Equal(BaseSiegeState.CalledOff, (await RowAsync()).State);
        var home = await CompanyAsync(_company);
        Assert.Equal((CompanyState.Travelling, "r2"), (home.State, SiteSpec.RegionIdOf(home.ToSiteId)));
    }

    /// <summary>The database refuses half an emoji, and the letters are written with the ending: a name cut there would keep the siege from ever being over.</summary>
    [PostgresFact]
    public async Task NamesThatAreCutInsideAnEmoji_KeepNoSiegeFromEnding()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm, company, siege;
        await using (var db = scratch.Context()) (realm, company) = await SeedAsync(db, _now);
        await using (var db = scratch.Context())
        {
            foreach (var user in await db.Users.Where(u => u.Id == Attacker || u.Id == Holder).ToListAsync()) user.DisplayName = new string('x', 63) + "\U0001F600 and more";
            await db.SaveChangesAsync();
        }
        async Task<Guid> Begin(string region, string request)
        {
            await using var db = scratch.Context();
            var begun = await Sieges(db, _hub, () => _now).BeginAsync(realm, Attacker, new BaseSiegeBeginRequest(region, company, request, MuggaLuggaTD.Shared.SharedContract.Version));
            Assert.True(begun.Ok, begun.Message);
            return begun.Value!.SiegeId;
        }
        siege = await Begin("r1", "one");
        _now = _now.AddMinutes(20);
        await using (var db = scratch.Context()) await Sieges(db, _hub, () => _now).SweepAsync();
        await using (var db = scratch.Context()) Assert.Equal(BaseSiegeState.Lapsed, (await db.BaseSieges.SingleAsync(s => s.Id == siege)).State);

        await using (var db = scratch.Context()) await Sieges(db, _hub, () => _now).RestedAsync(realm, Attacker);
        await using (var db = scratch.Context())
        {
            db.BloodiedCharacters.RemoveRange(await db.BloodiedCharacters.ToListAsync());
            await db.SaveChangesAsync();
        }
        siege = await Begin("r1", "two");
        _now = _now.AddMinutes(10);
        await using (var db = scratch.Context())
            Assert.Equal("Won", (await Sieges(db, _hub, () => _now).ClaimAsync(realm, Attacker, siege, new BaseSiegeClaimRequest(true, new List<int> { 2 }))).Value!.State);
        await using var check = scratch.Context();
        Assert.Equal(4, await check.Letters.CountAsync(l => l.Kind == nameof(LetterKind.SiegeResultOnYou) || l.Kind == nameof(LetterKind.YourSiegeResult)));
        Assert.Equal(2, await check.WarLog.CountAsync());
    }

    [PostgresFact]
    public async Task ToldWonManyTimesAtOnce_TheLoserIsPaidOnce()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        Guid realm, company, siege;
        await using (var db = scratch.Context()) (realm, company) = await SeedAsync(db, _now);
        await using (var db = scratch.Context())
            siege = (await Sieges(db, _hub, () => _now).BeginAsync(realm, Attacker, new BaseSiegeBeginRequest("r1", company, "one", MuggaLuggaTD.Shared.SharedContract.Version))).Value!.SiegeId;
        _now = _now.AddMinutes(10);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            await using var db = scratch.Context();
            Assert.Equal("Won", (await Sieges(db, new FakeHubContext(), () => _now).ClaimAsync(realm, Attacker, siege, new BaseSiegeClaimRequest(true, new List<int> { 2 }))).Value!.State);
        })));

        await using var check = scratch.Context();
        Assert.Equal(40, (await check.PlayerMaterials.SingleAsync(m => m.UserId == Holder && m.MaterialName == ResourceNodeRules.Timber)).Quantity);
        Assert.Equal(300, (await check.SeasonScores.SingleAsync(s => s.UserId == Attacker)).RaidingPoints, 0);
        Assert.Equal(2, await check.Letters.CountAsync(l => l.SubjectId == siege.ToString() && l.Kind != nameof(LetterKind.BaseBesieged)));
        Assert.Equal(1, await check.WarLog.CountAsync());
    }
}
