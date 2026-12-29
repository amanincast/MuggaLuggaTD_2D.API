using System.Net.WebSockets;
using System.Text.Json.Nodes;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Enums;
using Items.Models;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;
using MuggaLuggaTD_2D.API.Services.Coop;
using MuggaLuggaTD_2D.API.Tests.TestSupport;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// Friends in one fight (design co-op §4, party §6, Unity repo): the leader charged once or nobody, each paid for their own run and only
/// once it is stored as won, and every way a fight can end. What moves Glimmer runs on a real Postgres, since the promise is a
/// transaction's; the in-memory store has none.
/// </summary>
public partial class CoopTests
{
    private const string Host = "user-host", Guest = "user-guest", Stranger = "user-stranger", Fourth = "user-fourth";
    private static readonly string[] Players = { Host, Guest, Stranger, Fourth };

    /// <summary>The server as one realm's two friends meet it. Every call is its own request, with a context of its own.</summary>
    private sealed class Rig
    {
        public readonly Func<ApplicationDbContext> Db;
        public readonly FakeHubContext Hub = new();
        public readonly FakeClock Clock = new();
        public readonly RealmPresence Presence = new();
        public CoopRooms Rooms = new();
        public CoopSettings Settings = new(Enabled: true, Pays: true);
        public UnderworldSettings Underworld = new(true);
        public Guid Realm;
        public WorldRegionData HostLand = null!;
        public readonly Dictionary<string, Guid> Companies = new();
        private readonly FakeGameContent _content = new()
        {
            DroppableItems = new[] { new ItemTemplate { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon } }
        };

        private Rig(Func<ApplicationDbContext> db) => Db = db;

        public static async Task<Rig> CreateAsync(Func<ApplicationDbContext>? db = null)
        {
            string store = $"coop-{Guid.NewGuid()}";
            var rig = new Rig(db ?? (() => TestDb.Create(store)));
            await using (var seed = rig.Db())
            {
                var realm = await seed.AddInstanceAsync();
                realm.SeasonStartedAt = DateTime.UtcNow.AddDays(-1);   // before any fight a test sets back
                rig.Realm = realm.Id;
                var capitals = Players.Select((id, i) =>
                {
                    var capital = TestWorld.OwnedBy(id, $"r{i}");
                    capital.IsCapital = true;
                    return capital;
                }).ToArray();
                rig.HostLand = capitals[0];
                await seed.AddWorldAsync(rig.Realm, TestWorld.Blob(capitals));
                foreach (var id in Players) seed.Users.Add(new ApplicationUser { Id = id, UserName = id, DisplayName = NameOf(id) });
                seed.Friendships.Add(new Friendship { RequesterId = Guest, AddresseeId = Host, Status = FriendshipStatus.Accepted });
                await seed.SaveChangesAsync();
            }
            foreach (var id in Players) await rig.SeatAsync(id);
            await rig.PartyAsync(Host, Guest);
            return rig;
        }

        /// <summary>A party of these players, the first leading; any other they were in is gone.</summary>
        public async Task PartyAsync(params string[] members)
        {
            await using var db = Db();
            db.SocialPartyMembers.RemoveRange(db.SocialPartyMembers.Where(m => members.Contains(m.UserId)));
            db.SocialParties.RemoveRange(db.SocialParties.Where(p => members.Contains(p.LeaderId)));
            await db.SaveChangesAsync();
            var party = new SocialParty { GameInstanceId = Realm, LeaderId = members[0], CreatedAt = DateTime.UtcNow };
            party.Members.AddRange(members.Select((id, i) => new SocialPartyMember
                { GameInstanceId = Realm, UserId = id, PartyId = party.Id, JoinedAt = DateTime.UtcNow.AddMinutes(i) }));
            db.SocialParties.Add(party);
            await db.SaveChangesAsync();
        }

        public static string NameOf(string id) => id[5..6].ToUpperInvariant() + id[6..];
        public static List<string> HeroesOf(string id) => new() { $"{id}-1", $"{id}-2" };

        private async Task SeatAsync(string id)
        {
            await using var db = Db();
            var first = TestSave.Character($"{id}-1", 20);
            first.SpriteLibraryAssetLocation = "Sprites/../../secret";
            first.PrefabAssetLocation = "Prefabs/Characters/Archer";
            first.Equipment = new EquipmentSaveData { WeaponSlotItemId = $"{id}-sword" };
            var save = TestSave.Roster(first, TestSave.Character($"{id}-2", 20), TestSave.Character($"{id}-3", 20));
            save.ActiveCharacterIds = new List<string> { $"{id}-1", $"{id}-2", $"{id}-3" };
            save.InventoryItems = new List<ItemSaveData> { new() { Id = $"{id}-sword", ItemName = "Sword" }, new() { Id = $"{id}-spare", ItemName = "Spare" } };
            await db.AddPlayerSaveAsync(Realm, id, TestSave.ToJson(save));
            await new OtherWorldService(db, new FakeSessionLog()).UnlockAsync(Realm, id, OtherWorld.Earth, "test");
            var gold = new GoldService(db, new FakeSessionLog(), NullLogger<GoldService>.Instance);
            var tavern = new TavernService(db, _content, Wallet(db), gold, new FakeSessionLog(), NullLogger<TavernService>.Instance);
            var parties = new PartyService(db, tavern, _content, Wallet(db), gold, new FakeSessionLog(), NullLogger<PartyService>.Instance,
                new ItemLedgerService(db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance));
            var company = (await parties.ListAsync(Realm, id)).Item2!.Parties.First().Id;
            var party = await db.PlayerParties.SingleAsync(p => p.Id == company);
            party.WorldId = OtherWorldRules.Key(OtherWorld.Earth);
            party.State = CompanyState.Abroad;
            party.SiteId = null;
            await db.SaveChangesAsync();
            Companies[id] = company;
            await GlimmerAsync(id, 5);
            Presence.Joined($"c-{id}", Realm, id);
        }

        internal static MaterialWalletService Wallet(ApplicationDbContext db) => new(db, new FakeSessionLog(), NullLogger<MaterialWalletService>.Instance);

        public WorldPveService Pve(ApplicationDbContext db)
        {
            var gold = new GoldService(db, new FakeSessionLog(), NullLogger<GoldService>.Instance);
            var tavern = new TavernService(db, _content, Wallet(db), gold, new FakeSessionLog(), NullLogger<TavernService>.Instance);
            return new(db, _content, Wallet(db), gold, tavern, NullLogger<WorldPveService>.Instance,
                new ItemLedgerService(db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance),
                maps: new TreasureMapService(db, new FakeSessionLog(), NullLogger<TreasureMapService>.Instance),
                bounties: new BountyService(db, _content, NullLogger<BountyService>.Instance), rifts: Rifts(db),
                sovereign: new SovereignService(db, _content, new ItemLedgerService(db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance),
                    Wallet(db), new FakeSessionLog()),
                underworld: new UnderworldService(db, new FakeSessionLog(), Underworld),
                quests: !_counts ? null : new QuestService(db, _content, Items(db), gold, Wallet(db), new FakeSessionLog(),
                    goals: new RealmGoalService(db, _content, Items(db), new FakeSessionLog(), NullLogger<RealmGoalService>.Instance)));
        }

        public RiftService Rifts(ApplicationDbContext db) => new(db, _content, Items(db), new FakeSessionLog(), NullLogger<RiftService>.Instance, Hub, Presence, scores: Seasons(db));

        public SocialPartyService Parties(ApplicationDbContext db) =>
            new(db, Hub, Presence, new FakeSessionLog(), NullLogger<SocialPartyService>.Instance, Clock, Settings, Rooms);

        private bool _counts;

        /// <summary>From here on claims count toward the realm's goal: slay Goblins, who live everywhere.</summary>
        public async Task CountGoalsAsync()
        {
            _counts = true;
            _content.EnemyPeoples = new Dictionary<BiomeType, IReadOnlyList<string>> { [BiomeType.Grassland] = new[] { "Goblin" } };
            await using var db = Db();
            db.RealmGoals.Add(new RealmGoal { GameInstanceId = Realm, Day = RealmGoalRules.DayOf(DateTime.UtcNow), Kind = RealmGoalKind.Slay, Subject = "Goblin", Target = 1000 });
            await db.SaveChangesAsync();
        }

        private static ItemLedgerService Items(ApplicationDbContext db) => new(db, new FakeSessionLog(), NullLogger<ItemLedgerService>.Instance);

        public CoopService Service(ApplicationDbContext db)
        {
            return new CoopService(db, Rooms, Pve(db), Wallet(db), Seasons(db), _content, Hub, Presence, new FakeSessionLog(),
                NullLogger<CoopService>.Instance, Settings, Clock);
        }

        public SeasonScoreService Seasons(ApplicationDbContext db) =>
            new(db, new GoldService(db, new FakeSessionLog(), NullLogger<GoldService>.Instance),
                new WorldProvisioningService(db, NullLogger<WorldProvisioningService>.Instance), Hub, new FakeSessionLog(), NullLogger<SeasonScoreService>.Instance,
                coop: Rooms);

        public async Task<T> Ask<T>(Func<CoopService, Task<T>> ask)
        {
            await using var db = Db();
            return await ask(Service(db));
        }

        public async Task Do(Func<CoopService, Task> act)
        {
            await using var db = Db();
            await act(Service(db));
        }

        public async Task GlimmerAsync(string id, int quantity)
        {
            await using var db = Db();
            await Wallet(db).GrantAsync(Realm, id, new List<MaterialGrant> { new() { MaterialName = GlimmerRules.Name, Quantity = quantity } }, "test");
        }

        public async Task SpendAsync(string id, int quantity)
        {
            await using var db = Db();
            Assert.True((await Wallet(db).SpendAsync(Realm, id, new List<MaterialGrant> { new() { MaterialName = GlimmerRules.Name, Quantity = quantity } }, "test")).Succeeded);
        }

        public async Task<int> GlimmerOf(string id)
        {
            await using var db = Db();
            return (await Wallet(db).ReadAsync(Realm, id)).Where(m => m.MaterialName == GlimmerRules.Name).Sum(m => m.Quantity);
        }

        public async Task<int> BloodiedOf(string id)
        {
            await using var db = Db();
            return await db.BloodiedCharacters.CountAsync(b => b.UserId == id);
        }

        public async Task<List<PveRun>> RunsAsync()
        {
            await using var db = Db();
            return await db.PveRuns.AsNoTracking().ToListAsync();
        }

        public async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimAsync(string id, Guid? run, Dictionary<string, int>? kills = null)
        {
            await using var db = Db();
            var (outcome, response, _) = await Pve(db).ClaimAsync(Realm, id, NameOf(id), new PveClaimRequest(run!.Value, SharedContract.Version, kills, KillCount: 99));
            return (outcome, response);
        }

        public async Task<PveOutcome> BeginAloneAsync(string id)
        {
            await using var db = Db();
            if (Service(db).IsFighting(id)) return new PveOutcome(PveError.CoopFight);   // as PveController asks
            return (await Pve(db).BeginDelveAsync(Realm, id, new PveBeginRequest(DelveRules.SiteId(1), SharedContract.Version, PartyId: Companies[id]))).Outcome;
        }

        public CoopGame Game => new(SharedContract.Version, _content.Version, CoopRules.Protocol);

        public CoopOpenRequest Fight(int depth = 1) => new(null, null, depth, 0, Companies[Host], HeroesOf(Host), Game);

        public CoopOpenRequest Fight(string kind, string target, int empower = 0) => new(kind, target, 0, empower, Companies[Host], HeroesOf(Host), Game);

        public Task<CoopAnswer<CoopRoomDto>> OpenAsync(CoopOpenRequest? fight = null) => Ask(c => c.OpenAsync(Realm, Host, fight ?? Fight()));

        /// <summary>Every run so far grown too old to claim, so nothing won stands before the next fight.</summary>
        public async Task<bool> AgeRunsAsync()
        {
            await using var db = Db();
            foreach (var run in await db.PveRuns.ToListAsync()) run.StartedAt = DateTime.UtcNow - WorldPveService.RunExpiry - TimeSpan.FromMinutes(1);
            return await db.SaveChangesAsync() > 0;
        }

        public Task<CoopAnswer<CoopRoomDto>> JoinAsync(Guid room, string id = Guest) => Ask(c => c.JoinAsync(Realm, room, id, Game));

        /// <summary>The lobby of a whole party of these, each guest READY with as many heroes as they may bring.</summary>
        public async Task<CoopRoomDto> AllReadyAsync(CoopOpenRequest fight, params string[] guests)
        {
            await PartyAsync(guests.Prepend(Host).ToArray());
            var room = Good(await OpenAsync(fight));
            foreach (var id in guests) Good(await JoinAsync(room.Id, id));
            foreach (var id in guests)
                room = Good(await Ask(c => c.ReadyAsync(Realm, room.Id, id, Ready(room, id) with { HeroIds = HeroesOf(id).Take(room.GuestHeroes).ToList() })));
            return room;
        }

        /// <summary>A fight of the leader's whole company and these guests that is on, everyone's side of it, long enough ago to be claimed.</summary>
        public async Task<(Guid Room, Dictionary<string, CoopRunDto> Sides)> FightOfAsync(CoopOpenRequest fight, params string[] guests)
        {
            var room = await AllReadyAsync(fight with { HeroIds = new List<string> { $"{Host}-1", $"{Host}-2", $"{Host}-3" } }, guests);
            Good(await StartAsync(room));
            Clock.Advance(TimeSpan.FromMinutes(3));
            var sides = new Dictionary<string, CoopRunDto>();
            foreach (var id in guests.Prepend(Host)) sides[id] = Good(await Ask(c => c.RunAsync(Realm, room.Id, id)));
            await using var db = Db();
            foreach (var run in await db.PveRuns.Where(r => r.CoopFightId != null && r.ClaimedAt == null).ToListAsync()) run.StartedAt = DateTime.UtcNow.AddMinutes(-3);
            await db.SaveChangesAsync();
            return (room.Id, sides);
        }

        /// <summary>The lobby open and the guest in it, their heroes picked.</summary>
        public async Task<CoopRoomDto> GatherAsync(CoopOpenRequest? fight = null)
        {
            var room = Good(await OpenAsync(fight));
            Good(await JoinAsync(room.Id));
            return Good(await Ask(c => c.PickAsync(Realm, room.Id, Guest, new CoopPickRequest(Companies[Guest], HeroesOf(Guest)))));
        }

        public CoopReadyRequest Ready(CoopRoomDto room, string id = Guest) =>
            new(room.Kind, room.Target, room.Depth, room.Empower, Companies[id], HeroesOf(id), Game);

        public async Task<CoopRoomDto> ReadyAsync(CoopRoomDto room) => Good(await Ask(c => c.ReadyAsync(Realm, room.Id, Guest, Ready(room))));

        public Task<CoopAnswer<CoopRoomDto>> StartAsync(CoopRoomDto room, params string[] without) =>
            Ask(c => c.StartAsync(Realm, room.Id, Host, new CoopStartRequest(room.Glimmer, room.Crystals, without.ToList())));

        /// <summary>The host's company at rest at a cave of their own land: the site, for a fight of two there.</summary>
        public async Task<string> SiteForHostAsync()
        {
            string site = TestWorld.DungeonIn(HostLand);
            await using var db = Db();
            var party = await db.PlayerParties.SingleAsync(p => p.Id == Companies[Host]);
            party.WorldId = null;
            party.State = CompanyState.Idle;
            party.RegionId = HostLand.RegionId;
            party.SiteId = site;
            await db.SaveChangesAsync();
            return site;
        }

        /// <summary>A map to a cache in the host's land, the host's company at rest there: the cache's site id.</summary>
        public async Task<string> CacheForHostAsync()
        {
            await SiteForHostAsync();
            await using var db = Db();
            var map = (await new TreasureMapService(db, new FakeSessionLog(), NullLogger<TreasureMapService>.Instance)
                .GrantAsync(Realm, Host, "debug", null, regionId: HostLand.RegionId))!;
            return TreasureMapRules.SiteId(map.Id);
        }

        /// <summary>
        /// A wild region whose warbands the host broke (their stake), its warlord's lair open, the host's company at it: the lair's
        /// <c>horde:</c> site id. <paramref name="hostTries"/> tries at it before, which ease the warlord for the host.
        /// </summary>
        public async Task<(string Target, string RegionId)> LairForHostAsync(int hostTries = 0, string regionId = "r9", int q = 6)
        {
            var wild = TestWorld.Region(regionId, q: q, r: -3, tier: 2);
            wild.Horde = HordeRules.NewWildHorde(2);
            var node = WorldRegionBlob.FindRegion(TestWorld.Blob(wild), wild.RegionId)!.DeepClone();
            foreach (var pack in HordeRules.Packs(wild)) WorldRegionBlob.BreakHordePack(node, pack.Id, Host);
            for (int i = 0; i < hostTries; i++) WorldRegionBlob.TryLair(node, Host);
            var stored = WorldRegionBlob.ReadRegion(node);
            var lair = HordeRules.LairOf(stored, RegionGenerator.Generate(stored))!;
            await using (var db = Db())
            {
                // The map is changed as the game changes it: holding the realm.
                await RealmLock.RunAsync(db, Realm, async realm =>
                {
                    var world = (await realm.LoadMapAsync())!;
                    ((JsonArray)WorldRegionBlob.FindRegion(world, HostLand.RegionId)!.Parent!).Add(node);
                    await realm.SaveMapAsync(hub: null);
                });
            }
            await using (var db = Db())
            {
                var party = await db.PlayerParties.SingleAsync(p => p.Id == Companies[Host]);
                party.WorldId = null;
                party.State = CompanyState.Idle;
                party.RegionId = wild.RegionId;
                party.SiteId = lair.SiteId;
                await db.SaveChangesAsync();
            }
            return (HordeRules.SiteId(lair.SiteId), wild.RegionId);
        }

        /// <summary>The host's warlord of the Marches camped in their capital, their company at rest there: his site id.</summary>
        public async Task<string> MarchesForHostAsync()
        {
            await SiteForHostAsync();
            await using var db = Db();
            db.FirstStepsProgress.Add(new FirstStepsProgress
            {
                GameInstanceId = Realm, UserId = Host, ChestOpenedAt = DateTime.UtcNow, MarchesRegionId = HostLand.RegionId,
                Done = string.Join(',', GuidedPathRules.Steps.Select(s => s.Key).Concat(GuidedPathRules.RewardedChapters.Select(GuidedPathRules.RewardKey))),
                Road = string.Join(',', RoadRules.Land, RoadRules.Fortify, RoadRules.Patrol),
            });
            await db.SaveChangesAsync();
            return MarchesRules.SiteId(HostLand.RegionId);
        }

        /// <summary>
        /// A season three days old, a champion pinned in a region of the host's beside their capital (champions walk no capital), their
        /// company at rest there: its site id.
        /// </summary>
        public async Task<string> BountyForHostAsync()
        {
            var land = TestWorld.OwnedBy(Host, "r7");
            await using (var db = Db())
            {
                await RealmLock.RunAsync(db, Realm, async realm =>
                {
                    var world = (await realm.LoadMapAsync())!;
                    var node = WorldRegionBlob.FindRegion(TestWorld.Blob(land), land.RegionId)!.DeepClone();
                    ((JsonArray)WorldRegionBlob.FindRegion(world, HostLand.RegionId)!.Parent!).Add(node);
                    await realm.SaveMapAsync(hub: null);
                });
            }
            await using (var db = Db())
            {
                (await db.GameInstances.SingleAsync(g => g.Id == Realm)).SeasonStartedAt = DateTime.UtcNow.AddDays(-3);
                var party = await db.PlayerParties.SingleAsync(p => p.Id == Companies[Host]);
                party.WorldId = null;
                party.State = CompanyState.Idle;
                party.RegionId = land.RegionId;
                party.SiteId = TestWorld.DungeonIn(land);
                await db.SaveChangesAsync();
                Assert.Null(await new BountyService(db, _content, NullLogger<BountyService>.Instance).DebugPinAsync(Realm, land.RegionId));
            }
            return BountyRules.SiteId(BountyRules.LiveSlots(DateTime.UtcNow, DateTime.UtcNow.AddDays(-3)).Last());
        }

        /// <summary>The Riftborn's gate open (a Great Rift sealed this season), the host's company at rest in their capital: its first fight's id.</summary>
        public async Task<string> GateForHostAsync()
        {
            await using var db = Db();
            var now = DateTime.UtcNow;
            (await db.GameInstances.SingleAsync(g => g.Id == Realm)).SeasonStartedAt = now.AddDays(-3);
            db.Rifts.Add(new Rift
            {
                GameInstanceId = Realm, SeasonNumber = 1, Kind = RiftKind.Great, EventNumber = 1, RegionId = HostLand.RegionId, Stage = RiftStage.Open,
                OmenAt = now.AddHours(-2), OpensAt = now.AddHours(-1), ClosesAt = now.AddHours(1), BreachMax = 1, Breach = 1,
                SealedAt = now.AddMinutes(-20), SealedByUserId = Stranger,
            });
            var party = await db.PlayerParties.SingleAsync(p => p.Id == Companies[Host]);
            party.WorldId = null;
            party.State = CompanyState.Idle;
            party.RegionId = HostLand.RegionId;
            party.SiteId = null;
            await db.SaveChangesAsync();
            return RiftbornWorldRules.GateSiteId(0);
        }

        /// <summary>The host through the trial, given a road, their company abroad beyond the gate: a place of its first region (1 to 3; 0 is the seat).</summary>
        public async Task<string> RoadForHostAsync(int place = 1)
        {
            await GateForHostAsync();
            await using var db = Db();
            var riftborn = new RiftbornWorldService(db, new FakeSessionLog(), Hub);
            // Everyone may come: nobody is called past a door they have not opened.
            foreach (var id in Players) await riftborn.DebugSetWonAsync(Realm, id, RiftbornWorldRules.GatePlaces);
            int road = (await riftborn.RoadAsync(Realm, Host)).Road;
            var party = await db.PlayerParties.SingleAsync(p => p.Id == Companies[Host]);
            party.WorldId = OtherWorldRules.Key(OtherWorld.Riftborn);
            party.State = CompanyState.Abroad;
            await db.SaveChangesAsync();
            return RiftbornWorldRules.PlaceId(road, 1, place);
        }

        /// <summary>The host's road finished, their company abroad beyond the gate: the Sovereign itself.</summary>
        public async Task<string> SovereignForHostAsync()
        {
            await RoadForHostAsync();
            await using var db = Db();
            var traveller = await db.RiftbornTravellers.SingleAsync(t => t.UserId == Host);
            db.RiftbornRegions.Add(new RiftbornRegion { TravellerId = traveller.Id, Region = RiftbornWorldRules.RegionsPerRoad, FirstFreedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            return SovereignRules.FirstSiteId;
        }

        /// <summary>Every open run of a fight of two begun long enough ago for any claim's least time.</summary>
        public async Task LongAgoAsync()
        {
            await using var db = Db();
            foreach (var run in await db.PveRuns.Where(r => r.CoopFightId != null && r.ClaimedAt == null).ToListAsync()) run.StartedAt = DateTime.UtcNow.AddMinutes(-20);
            await db.SaveChangesAsync();
        }

        public async Task<WorldRegionData> RegionAsync(string regionId)
        {
            await using var db = Db();
            var row = await db.WorldViewGameData.AsNoTracking().SingleAsync(w => w.GameInstanceId == Realm);
            return WorldRegionBlob.ReadAllRegions(JsonNode.Parse(row.GameData)).Single(r => r.RegionId == regionId);
        }

        /// <summary>A fight of two of this kind that is on, both sides of it, long enough ago to be claimed.</summary>
        public async Task<(Guid Room, CoopRunDto Host, CoopRunDto Guest)> FightAtAsync(string kind, string target, int empower = 0)
        {
            var room = await ReadyAsync(await GatherAsync(Fight(kind, target, empower)));
            Good(await StartAsync(room));
            Clock.Advance(TimeSpan.FromMinutes(3));
            var sides = (room.Id, Good(await Ask(c => c.RunAsync(Realm, room.Id, Host))), Good(await Ask(c => c.RunAsync(Realm, room.Id, Guest))));
            await using var db = Db();
            foreach (var run in await db.PveRuns.Where(r => r.CoopFightId != null && r.ClaimedAt == null).ToListAsync()) run.StartedAt = DateTime.UtcNow.AddMinutes(-3);
            await db.SaveChangesAsync();
            return sides;
        }

        /// <summary>A rift open in the host's land, the host's company at rest there: the rift site's id.</summary>
        public async Task<string> RiftForHostAsync(RiftKind kind = RiftKind.Great, int index = 0)
        {
            await SiteForHostAsync();
            await using var db = Db();
            var now = DateTime.UtcNow;
            var rift = new Rift
            {
                GameInstanceId = Realm, SeasonNumber = 1, Kind = kind, EventNumber = 1, RegionId = HostLand.RegionId, Stage = RiftStage.Open,
                TargetUserId = kind == RiftKind.Lesser ? Host : null,
                OmenAt = now.AddMinutes(-30), OpensAt = now.AddMinutes(-10), ClosesAt = now.AddHours(1), BreachMax = 1, Breach = 1,
            };
            db.Rifts.Add(rift);
            await db.SaveChangesAsync();
            return RiftRules.SiteId(rift.Id.ToString(), index);
        }

        public async Task CrystalsAsync(string id, int minor)
        {
            await using var db = Db();
            await Wallet(db).GrantAsync(Realm, id, new List<MaterialGrant> { new() { MaterialName = RiftEmpowerRules.MinorCrystal, Quantity = minor } }, "test");
        }

        public async Task<int> CrystalsOf(string id)
        {
            await using var db = Db();
            return (await Wallet(db).ReadAsync(Realm, id)).Where(m => m.MaterialName == RiftEmpowerRules.MinorCrystal).Sum(m => m.Quantity);
        }

        /// <summary>A fight that is on, with both players' own sides of it, and long enough ago to be claimed.</summary>
        public async Task<(Guid Room, CoopRunDto Host, CoopRunDto Guest)> FightAsync(int depth = 1)
        {
            var room = await ReadyAsync(await GatherAsync(Fight(depth)));
            Good(await StartAsync(room));
            Clock.Advance(TimeSpan.FromMinutes(3));
            var sides = (room.Id, Good(await Ask(c => c.RunAsync(Realm, room.Id, Host))), Good(await Ask(c => c.RunAsync(Realm, room.Id, Guest))));
            await using var db = Db();
            foreach (var run in await db.PveRuns.ToListAsync()) run.StartedAt = DateTime.UtcNow.AddMinutes(-3);
            await db.SaveChangesAsync();
            return sides;
        }

        /// <param name="arrived">Whether the guests' games came to the fight: without it nobody but the host wins.</param>
        public Task<CoopAnswer<CoopRoomDto>> ResultAsync(Guid room, Guid fight, bool won, bool arrived = true)
        {
            if (arrived && Rooms.All.FirstOrDefault(r => r.Id == room) is { } on) foreach (var guest in on.Guests) guest.EverConnected = true;
            return Ask(c => c.ResultAsync(Realm, room, Host, new CoopResultRequest(fight, won, 30)));
        }

        public Task DropAsync(string id)
        {
            var room = Rooms.All.Single();
            room.SeatOf(id)!.EverConnected = true;
            return Do(c => c.DroppedAsync(room, room.SeatOf(id)!, room.FightId!.Value));
        }

        public string? LastOutcomeFor(string id) =>
            Hub.Sent.LastOrDefault(s => s.Group == id && s.Method == "CoopEnded").Args?[0] is CoopEndedNotification ended ? ended.Outcome : null;
    }

    private static T Good<T>(CoopAnswer<T> answer) where T : class
    {
        Assert.True(answer.Ok, answer.Message);
        return answer.Value!;
    }

    private static void Refused<T>(CoopAnswer<T> answer, string saying) where T : class
    {
        Assert.False(answer.Ok);
        Assert.Contains(saying, answer.Message);
    }

    // -----------------------------------------------------------------
    // Gathering
    // -----------------------------------------------------------------

    private static CoopCallDto CallOf(CoopRoomDto room, string id) => room.Calls.Single(c => c.UserId == id);

    [Fact]
    public async Task ALeadersGoIn_CallsTheParty_AndNobodyElseMayOpenOne()
    {
        var rig = await Rig.CreateAsync();
        Refused(await rig.Ask(c => c.OpenAsync(rig.Realm, Guest, rig.Fight())), "leader");
        Refused(await rig.Ask(c => c.OpenAsync(rig.Realm, Stranger, rig.Fight())), "no party");
        Refused(await rig.OpenAsync(rig.Fight(depth: 3)), "");

        var room = Good(await rig.OpenAsync());
        Assert.Equal((Host, true), (Assert.Single(room.Seats).UserId, room.Seats[0].Ready));
        Assert.Equal(CoopCallState.Waiting, Assert.Single(room.Calls).State);
        Assert.Contains(rig.Hub.Sent, s => s.Group == Guest && s.Method == "CoopCalled");
        Assert.DoesNotContain(rig.Hub.Sent, s => s.Group == Stranger);
        Assert.True(room.Level > 0);
        Assert.Equal(room.Id, (await rig.Ask(c => c.MineAsync(rig.Realm, Guest)))!.Id);   // for a push that was missed

        // A call is no seat: the guest's own fights go on, and the leader sees it.
        Assert.False(await Fighting(rig, Guest));
        rig.Presence.At($"c-{Guest}", PlayerPlaces.Fight);
        Assert.Equal(CoopCallState.Fighting, CallOf((await rig.Ask(c => c.MineAsync(rig.Realm, Host)))!, Guest).State);
        rig.Presence.Left($"c-{Guest}");
        Assert.Equal(CoopCallState.Away, CallOf((await rig.Ask(c => c.MineAsync(rig.Realm, Host)))!, Guest).State);
    }

    private static Task<bool> Fighting(Rig rig, string id) => rig.Ask(c => Task.FromResult(c.IsFighting(id)));

    [Fact]
    public async Task ALeaderShortOfTheCost_CallsNobody()
    {
        var rig = await Rig.CreateAsync();
        await rig.SpendAsync(Host, 5);
        Refused(await rig.OpenAsync(), "Glimmer");
        Assert.Empty(rig.Rooms.All);
        Assert.Empty(rig.Hub.Sent);
    }

    [Fact]
    public async Task NotThisTime_ShowsAtOnce_AndCallAgainAsksAgain()
    {
        var rig = await Rig.CreateAsync();
        var room = Good(await rig.OpenAsync());
        Good(await rig.Ask(c => c.LeaveAsync(rig.Realm, room.Id, Guest)));
        room = (await rig.Ask(c => c.MineAsync(rig.Realm, Host)))!;
        Assert.Equal(CoopCallState.Declined, CallOf(room, Guest).State);
        Assert.Null(await rig.Ask(c => c.MineAsync(rig.Realm, Guest)));

        Task<CoopAnswer<CoopRoomDto>> Again(string id) => rig.Ask(c => c.AgainAsync(rig.Realm, room.Id, id));
        int calls = rig.Hub.Sent.Count(s => s.Method == "CoopCalled");
        Good(await Again(Host));                                          // too soon after the last: nobody is called
        Assert.Equal(calls, rig.Hub.Sent.Count(s => s.Method == "CoopCalled"));
        rig.Clock.Advance(CoopService.CallAgainAfter);
        Assert.Equal(CoopCallState.Waiting, CallOf(Good(await Again(Host)), Guest).State);
        Assert.Equal(calls + 1, rig.Hub.Sent.Count(s => s.Method == "CoopCalled"));
        Assert.Equal(404, (await Again(Stranger)).Status);
        Good(await rig.JoinAsync(room.Id));
        Refused(await Again(Guest), "leader");
    }

    [Fact]
    public async Task WhoeverJoinsTheParty_IsCalled_AndWhoeverLeavesIt_IsOut()
    {
        var rig = await Rig.CreateAsync();
        var room = await rig.GatherAsync();
        await rig.PartyAsync(Host, Guest, Stranger);
        room = (await rig.Ask(c => c.MineAsync(rig.Realm, Host)))!;
        Assert.Equal(CoopCallState.Waiting, CallOf(room, Stranger).State);
        Assert.Equal(new[] { Host, Guest, Stranger }, Good(await rig.JoinAsync(room.Id, Stranger)).Seats.Select(s => s.UserId));
        Good(await rig.Ask(c => c.LeaveAsync(rig.Realm, room.Id, Stranger)));

        await rig.PartyAsync(Host, Stranger);
        room = (await rig.Ask(c => c.MineAsync(rig.Realm, Host)))!;
        Assert.Single(room.Seats);
        Assert.DoesNotContain(room.Calls, c => c.UserId == Guest);
        Assert.Equal("closed", ((CoopRoomDto)rig.Hub.Sent.Last(s => s.Group == Guest).Args[0]!).State);

        await rig.PartyAsync(Stranger, Host);                             // the lead passed on
        Assert.Null(await rig.Ask(c => c.MineAsync(rig.Realm, Host)));
        Assert.Empty(rig.Rooms.All);
    }

    [Fact]
    public async Task ABlockOrAnotherParty_KeepsThemOut_AtTheJoinAndAtTheStart()
    {
        var rig = await Rig.CreateAsync();
        var room = await rig.ReadyAsync(await rig.GatherAsync());
        await using (var db = rig.Db())
        {
            db.UserBlocks.Add(new UserBlock { BlockerId = Guest, BlockedUserId = Host });
            await db.SaveChangesAsync();
        }
        Refused(await rig.StartAsync(room), "party");
        Assert.False((await rig.Ask(c => c.MineAsync(rig.Realm, Host)))!.Seats[1].Ready);
        Good(await rig.Ask(c => c.LeaveAsync(rig.Realm, room.Id, Guest)));
        Refused(await rig.JoinAsync(room.Id), "party");
    }

    [Fact]
    public async Task StartWithout_IsWhatTheLeaderRead_AndAloneTheRoomOnlyCloses()
    {
        var rig = await Rig.CreateAsync();
        var room = await rig.GatherAsync();
        Refused(await rig.StartAsync(room), "not ready");
        room = await rig.ReadyAsync(room);
        Refused(await rig.StartAsync(room, Guest), "ready now");
        Refused(await rig.StartAsync(room with { Glimmer = 0 }), "has changed");
        Refused(await rig.Ask(c => c.StartAsync(rig.Realm, room.Id, Guest, new CoopStartRequest(room.Glimmer, 0))), "leader");

        rig.Presence.Left($"c-{Guest}");                                  // gone: no READY counts
        var alone = Good(await rig.StartAsync(room, Guest));
        Assert.Equal(("closed", "alone"), (alone.State, alone.End));
        Assert.Empty(rig.Rooms.All);
        Assert.Equal(5, await rig.GlimmerOf(Host));                       // nothing burned: the fight alone is begun as any other
        Assert.Empty(await rig.RunsAsync());
    }

    [Fact]
    public async Task AFightOfOnesOwn_GivesUpTheSeat()
    {
        var rig = await Rig.CreateAsync();
        var room = await rig.ReadyAsync(await rig.GatherAsync());
        await rig.Do(c => c.StandDownAsync(Guest));
        room = (await rig.Ask(c => c.MineAsync(rig.Realm, Host)))!;
        Assert.Single(room.Seats);
        Assert.Equal(CoopCallState.Waiting, CallOf(room, Guest).State);   // still called: they may come after it
        await rig.Do(c => c.StandDownAsync(Host));
        Assert.Empty(rig.Rooms.All);
    }

    [Fact]
    public async Task AReadyGuestInAFightOfTheirOwn_IsNotWaitedInto()
    {
        var rig = await Rig.CreateAsync();
        var room = await rig.ReadyAsync(await rig.GatherAsync());
        rig.Presence.At($"c-{Guest}", PlayerPlaces.Fight);                // a siege or a trial, begun without the lobby hearing of it
        Refused(await rig.StartAsync(room), "not ready");
        rig.Presence.At($"c-{Guest}", PlayerPlaces.Hall);
        Assert.True((await rig.Ask(c => c.MineAsync(rig.Realm, Host)))!.Seats[1].Ready);
    }

    [PostgresFact]
    public async Task ALeaderWhoseGameNeverOpenedTheFight_GetsTheirGlimmerBack_AtOnce()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        var room = Good(await rig.StartAsync(await rig.ReadyAsync(await rig.GatherAsync())));
        Assert.Equal(4, await rig.GlimmerOf(Host));
        Good(await rig.Ask(c => c.LeaveAsync(rig.Realm, room.Id, Host)));  // what the client says when it can't
        Assert.Equal(5, await rig.GlimmerOf(Host));
        Assert.Equal(("youLeft", "hostGone"), (rig.LastOutcomeFor(Host), rig.LastOutcomeFor(Guest)));
    }

    [Fact]
    public async Task WhoeverIsNoLongerInALobby_IsNotToldWhoIs()
    {
        var rig = await Rig.CreateAsync();
        var room = await rig.GatherAsync();
        var left = Good(await rig.Ask(c => c.LeaveAsync(rig.Realm, room.Id, Guest)));
        Assert.Equal(("closed", "left"), (left.State, left.End));
        Assert.Empty(left.Seats);
        Assert.Empty(left.Calls);
    }

    [Fact]
    public async Task OneSeatAPlayer_WhateverTheyPress()
    {
        var rig = await Rig.CreateAsync();
        var first = Good(await rig.OpenAsync());
        var second = Good(await rig.OpenAsync());                         // GO IN again: the new lobby stands for the old
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(second.Id, Assert.Single(rig.Rooms.All).Id);
        Assert.Equal(404, (await rig.JoinAsync(first.Id)).Status);
        var joins = await Task.WhenAll(rig.JoinAsync(second.Id), rig.JoinAsync(second.Id));
        Assert.All(joins, j => Assert.Equal(2, Good(j).Seats.Count));
    }

    [Fact]
    public async Task ARoom_IsNobodyElses()
    {
        var rig = await Rig.CreateAsync();
        var room = await rig.GatherAsync();
        Assert.Equal(404, (await rig.Ask(c => c.LeaveAsync(rig.Realm, room.Id, Stranger))).Status);
        Assert.Equal(404, (await rig.Ask(c => c.RunAsync(Guid.NewGuid(), room.Id, Host))).Status);
        Assert.Null(await rig.Ask(c => c.MineAsync(rig.Realm, Stranger)));
        Assert.Equal(room.Id, (await rig.Ask(c => c.MineAsync(rig.Realm, Guest)))!.Id);
    }

    [Fact]
    public async Task TwoMayGoAsDeepAsTheShallowerOfThem_HoweverDeepThatIs()
    {
        var rig = await Rig.CreateAsync();
        await using (var db = rig.Db())
        {
            db.PlayerDelves.Add(new PlayerDelve { GameInstanceId = rig.Realm, UserId = Host, Deepest = 40, DeepestAt = DateTime.UtcNow });
            db.PlayerDelves.Add(new PlayerDelve { GameInstanceId = rig.Realm, UserId = Guest, Deepest = 23, DeepestAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        Assert.Contains("checkpoint", CallOf(Good(await rig.OpenAsync(rig.Fight(depth: 25))), Guest).WhyNot);   // not called, and the leader sees why

        var (_, host, guest) = await rig.FightAsync(24);
        Assert.Equal((24, 24), (host.Delve.Depth, guest.Delve.Depth));
        Assert.Equal((5 - 3, 5), (await rig.GlimmerOf(Host), await rig.GlimmerOf(Guest)));
    }

    [Fact]
    public async Task TheGlimmerCommand_GivesNothingUntilToldTo_AndOnlyToOnePlayer()
    {
        var rig = await Rig.CreateAsync();
        string realm;
        await using (var db = rig.Db()) realm = (await db.GameInstances.SingleAsync(i => i.Id == rig.Realm)).Name;
        var services = new ServiceCollection().AddScoped(_ => rig.Db()).AddSingleton<ISessionLog>(new FakeSessionLog())
            .AddLogging().AddScoped<MaterialWalletService>().BuildServiceProvider();
        Task<int> Run(params string[] more) => GiveGlimmerCommand.RunFromCommandLineAsync(services,
            new[] { GiveGlimmerCommand.Command, "--realm", realm, "--player", Rig.NameOf(Host) }.Concat(more).ToArray());

        Assert.Equal(0, await Run("--amount", "200"));
        Assert.Equal(5, await rig.GlimmerOf(Host));
        Assert.Equal(0, await Run("--amount", "200", "--yes"));
        Assert.Equal((205, 5), (await rig.GlimmerOf(Host), await rig.GlimmerOf(Guest)));
        foreach (var wrong in new[] { "0", "-5", "501", "lots" }) Assert.Equal(1, await Run("--amount", wrong, "--yes"));
        Assert.Equal(1, await GiveGlimmerCommand.RunFromCommandLineAsync(services,
            new[] { GiveGlimmerCommand.Command, "--realm", realm, "--player", "nobody", "--amount", "9", "--yes" }));
        Assert.Equal(205, await rig.GlimmerOf(Host));
    }

    [Fact]
    public async Task Ready_IsForExactlyThisFight_AndFallsOnlyWithOnesOwnPick()
    {
        var rig = await Rig.CreateAsync();
        var room = await rig.GatherAsync();
        var right = rig.Ready(room);
        foreach (var wrong in new[] { right with { Depth = 2 }, right with { Kind = CoopRules.Kinds.Rift }, right with { Target = DelveRules.SiteId(2) }, right with { Empower = 1 } })
            Refused(await rig.Ask(c => c.ReadyAsync(rig.Realm, room.Id, Guest, wrong)), "has changed");
        foreach (var wrong in new[] { right with { CompanyId = Guid.NewGuid() }, right with { HeroIds = null! }, right with { HeroIds = new List<string> { $"{Guest}-1", $"{Guest}-1" } },
                     right with { HeroIds = new List<string> { $"{Guest}-1", $"{Guest}-2", $"{Guest}-3" } }, right with { HeroIds = Rig.HeroesOf(Stranger) } })
            Refused(await rig.Ask(c => c.ReadyAsync(rig.Realm, room.Id, Guest, wrong)), "");
        foreach (var old in new[] { rig.Game with { Protocol = 0 }, rig.Game with { ContentVersion = "old" }, rig.Game with { SharedContractVersion = "1.0.0" }, null! })
        {
            Refused(await rig.Ask(c => c.ReadyAsync(rig.Realm, room.Id, Guest, right with { Game = old })), "same version");
            Refused(await rig.Ask(c => c.JoinAsync(rig.Realm, room.Id, Guest, old)), "same version");
            Refused(await rig.OpenAsync(rig.Fight() with { Game = old }), "same version");
        }

        room = await rig.ReadyAsync(room);
        rig.Clock.Advance(TimeSpan.FromMinutes(1.5));
        // The leader swaps a hero: nobody else's READY is touched, however long ago it was pressed.
        room = Good(await rig.Ask(c => c.PickAsync(rig.Realm, room.Id, Host, new CoopPickRequest(rig.Companies[Host], new List<string> { $"{Host}-3", $"{Host}-1" }))));
        Assert.All(room.Seats, s => Assert.True(s.Ready));
        room = Good(await rig.Ask(c => c.PickAsync(rig.Realm, room.Id, Guest, new CoopPickRequest(rig.Companies[Guest], new List<string> { $"{Guest}-1", $"{Guest}-3" }))));
        Assert.Equal(new[] { true, false }, room.Seats.Select(s => s.Ready));
    }

    [Fact]
    public async Task ALobby_LastsWhileItsLeaderLooks_AndClosesWhenTheyAreGone()
    {
        var rig = await Rig.CreateAsync();
        Good(await rig.OpenAsync());
        for (int i = 0; i < 5; i++)
        {
            rig.Clock.Advance(CoopService.LobbyQuiet - TimeSpan.FromSeconds(1));
            await rig.Ask(c => c.MineAsync(rig.Realm, Host));
            await rig.Do(c => c.SweepAsync());
        }
        Assert.Single(rig.Rooms.All);
        rig.Clock.Advance(CoopService.LobbyQuiet + TimeSpan.FromSeconds(1));
        await rig.Do(c => c.SweepAsync());
        Assert.Empty(rig.Rooms.All);
        foreach (var id in new[] { Host, Guest })                         // the one called too, or their card would stay up
            Assert.Equal(("closed", "quiet"), rig.Hub.Sent.Last(s => s.Group == id && s.Method == "CoopRoomChanged").Args[0] is CoopRoomDto r ? (r.State, r.End) : default);
        await rig.GatherAsync();   // both are free again
    }

    [Fact]
    public async Task WithPayOff_NothingIsBurned_AndNoRunIsOpened()
    {
        var rig = await Rig.CreateAsync();
        rig.Settings = rig.Settings with { Pays = false };
        var (room, host, guest) = await rig.FightAsync();
        Assert.Null(host.RunId);
        Assert.Null(guest.Pay);
        Assert.Empty(await rig.RunsAsync());
        Good(await rig.ResultAsync(room, host.FightId, true));
        Assert.Equal((5, 5), (await rig.GlimmerOf(Host), await rig.GlimmerOf(Guest)));
    }

    [Fact]
    public async Task WithCoopClosed_NobodyIsCalled()
    {
        var rig = await Rig.CreateAsync();
        rig.Settings = new CoopSettings(false, false);
        Refused(await rig.OpenAsync(), "closed for now");
    }

    [Theory]
    [InlineData("Sprites/Hero (2)/Archer_1", "Sprites/Hero (2)/Archer_1")]
    [InlineData("../x", "")]
    [InlineData("http://x", "")]
    [InlineData("a\\b", "")]
    [InlineData(null, "")]
    public void OnlyAPlainArtPath_ReachesTheOtherPc(string? sent, string kept) => Assert.Equal(kept, FighterCards.PlainPath(sent));

    // -----------------------------------------------------------------
    // Begin
    // -----------------------------------------------------------------

    [PostgresFact]
    public async Task Start_ChargesTheLeaderOnce_AndEachSeesOnlyTheirOwnRun()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        var room = await rig.ReadyAsync(await rig.GatherAsync());
        var both = await Task.WhenAll(rig.StartAsync(room), rig.StartAsync(room));
        Assert.All(both, b => Assert.Equal("fighting", Good(b).State));

        Assert.Equal((4, 5), (await rig.GlimmerOf(Host), await rig.GlimmerOf(Guest)));   // the leader pays for both (Mike, 2026-12-23)
        var runs = await rig.RunsAsync();
        Assert.Equal(new[] { Guest, Host }, runs.Select(r => r.UserId).Order());
        Assert.Single(runs.Select(r => r.CoopFightId).Distinct());
        Assert.All(runs, r => Assert.Equal(Rig.HeroesOf(r.UserId), MarchingArmy.ReadIds(r.FighterIdsJson)));

        var host = Good(await rig.Ask(c => c.RunAsync(rig.Realm, room.Id, Host)));
        var guest = Good(await rig.Ask(c => c.RunAsync(rig.Realm, room.Id, Guest)));
        Assert.Equal(("host", "guest"), (host.Role, guest.Role));
        Assert.Equal(runs.Single(r => r.UserId == Guest).Id, guest.RunId);
        Assert.NotEqual(host.Ticket, guest.Ticket);
        // Their share of a plan stored whole, and nothing of how it was drawn. (What a leg rolls is chance: the share can be empty.)
        var plan = WorldPveService.DropsOf(runs.Single(r => r.UserId == Guest))!;
        Assert.NotEmpty(plan);
        Assert.Equal(plan.Where(d => d.Draw < 0.5).Select(d => (d.Kill, d.Material, d.Item?.Id)), guest.Drops!.Select(d => (d.Kill, d.Material, d.Item?.Id)));
        Assert.All(guest.Drops!, d => Assert.Null(d.Draw));
        var partner = host.Partners.Single();
        Assert.Equal((0, 1, 1), (host.Seat, guest.Seat, partner.Seat));
        Assert.Equal(Rig.HeroesOf(Host).Concat(Rig.HeroesOf(Guest)), host.HeroIds.Concat(guest.HeroIds));
        Assert.Equal(Rig.HeroesOf(Guest), partner.Heroes.Select(p => p.Hero.Id));
        Assert.Equal($"{Guest}-sword", partner.Heroes[0].Items.Single().Id);   // what is worn, not the bags
        Assert.Equal(("Prefabs/Characters/Archer", ""), (partner.Heroes[0].Hero.PrefabAssetLocation, partner.Heroes[0].Hero.SpriteLibraryAssetLocation));
    }

    [PostgresFact]
    public async Task Start_WithTheLeaderShort_OpensNothing_AndTheGuestStaysReady()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        var room = await rig.ReadyAsync(await rig.GatherAsync());
        await rig.SpendAsync(Host, 5);   // since the lobby opened
        Refused(await rig.StartAsync(room), "Host:");
        Assert.True((await rig.Ask(c => c.MineAsync(rig.Realm, Host)))!.Seats[1].Ready);
        Assert.Equal((0, 5), (await rig.GlimmerOf(Host), await rig.GlimmerOf(Guest)));
        Assert.Empty(await rig.RunsAsync());
    }

    [PostgresFact]
    public async Task Start_FailingOnTheSecondRun_UndoesTheFirst()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        var room = await rig.ReadyAsync(await rig.GatherAsync());
        await using (var db = rig.Db())
            await db.Database.ExecuteSqlRawAsync(
                "CREATE FUNCTION no_host() RETURNS trigger AS $$ BEGIN IF NEW.\"UserId\" = 'user-host' THEN RAISE EXCEPTION 'no'; END IF; RETURN NEW; END $$ LANGUAGE plpgsql; " +
                "CREATE TRIGGER no_host BEFORE INSERT ON \"PveRuns\" FOR EACH ROW EXECUTE FUNCTION no_host();");
        await Assert.ThrowsAsync<DbUpdateException>(() => rig.StartAsync(room));
        Assert.Equal((5, 5), (await rig.GlimmerOf(Host), await rig.GlimmerOf(Guest)));
        Assert.Empty(await rig.RunsAsync());
        Assert.Equal("gathering", (await rig.Ask(c => c.MineAsync(rig.Realm, Host)))!.State);
    }

    // -----------------------------------------------------------------
    // The end (the table in design co-op §4)
    // -----------------------------------------------------------------

    [PostgresFact]
    public async Task Won_PaysEachTheirOwnRun_OnceItIsStored_AtTheSharedRate()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        var (room, host, guest) = await rig.FightAsync();
        Assert.Equal(PveError.CoopFight, (await rig.ClaimAsync(Guest, guest.RunId)).Outcome.Error);

        var after = Good(await rig.ResultAsync(room, host.FightId, true));
        Assert.Equal(("closed", "over"), (after.State, after.End));       // the party outlives it; its next fight calls again
        Assert.Empty(rig.Rooms.All);
        Assert.Equal(("won", "won"), (rig.LastOutcomeFor(Host), rig.LastOutcomeFor(Guest)));

        var hostPaid = await rig.ClaimAsync(Host, host.RunId);
        Assert.True(hostPaid.Outcome.Succeeded, hostPaid.Outcome.Message);
        Assert.Equal(host.Pay!.Experience, hostPaid.Response!.Experience);

        // The host and the server may both be gone by the time the guest claims.
        rig.Rooms = new CoopRooms();
        await rig.Do(c => c.SettleAfterRestartAsync(DateTime.UtcNow));
        var guestPaid = await rig.ClaimAsync(Guest, guest.RunId);
        Assert.True(guestPaid.Outcome.Succeeded, guestPaid.Outcome.Message);
        Assert.Equal(1, guestPaid.Response!.Delve!.Deepest);
        Assert.Equal(PveError.RunAlreadyClaimed, (await rig.ClaimAsync(Guest, guest.RunId)).Outcome.Error);
    }

    [PostgresFact]
    public async Task EveryOtherEnding_FollowsTheTable()
    {
        // name, how it ends, what each has of 5 Glimmer after, who is Bloodied, what each is told
        var endings = new (string Name, Func<Rig, Guid, Guid, Task> End, int HostHas, int GuestHas, bool HostHurt, bool GuestHurt, string? HostTold, string? GuestTold)[]
        {
            ("lost", (r, room, fight) => r.ResultAsync(room, fight, false), 4, 5, false, false, "lost", "lost"),
            ("host quits", (r, room, _) => { r.Rooms.All.Single().Host.EverConnected = true; return r.Ask(c => c.LeaveAsync(r.Realm, room, Host)); }, 4, 5, false, false, "youLeft", "hostGone"),   // leaving Bloodies nobody (Mike, 2026-12-21)
            ("host drops", (r, _, _) => r.DropAsync(Host), 4, 5, false, false, "dropped", "hostGone"),
            ("server restarts", (r, _, _) => { r.Rooms = new CoopRooms(); return r.Do(c => c.SettleAfterRestartAsync(DateTime.UtcNow)); }, 5, 5, false, false, null, null),
            ("nobody arrives", (r, _, _) => { r.Clock.Advance(CoopService.ArriveWithin + TimeSpan.FromSeconds(1)); return r.Do(c => c.SweepAsync()); }, 5, 5, false, false, "dropped", "hostGone"),
        };
        foreach (var e in endings)
        {
            await using var scratch = await ScratchPostgres.CreateAsync();
            var rig = await Rig.CreateAsync(scratch.Context);
            var (room, host, guest) = await rig.FightAsync();
            await e.End(rig, room, host.FightId);
            Assert.Equal((e.Name, e.HostHas, e.GuestHas), (e.Name, await rig.GlimmerOf(Host), await rig.GlimmerOf(Guest)));
            Assert.Equal((e.Name, e.HostHurt, e.GuestHurt), (e.Name, await rig.BloodiedOf(Host) > 0, await rig.BloodiedOf(Guest) > 0));
            Assert.Equal((e.Name, e.HostTold, e.GuestTold), (e.Name, rig.LastOutcomeFor(Host), rig.LastOutcomeFor(Guest)));
            foreach (var (id, run) in new[] { (Host, host.RunId), (Guest, guest.RunId) })
                Assert.Equal(PveError.RunAlreadyClaimed, (await rig.ClaimAsync(id, run)).Outcome.Error);
            // Nothing is left to hand back twice.
            await rig.Do(c => c.SettleAfterRestartAsync(DateTime.UtcNow));
            Assert.Equal((e.HostHas, e.GuestHas), (await rig.GlimmerOf(Host), await rig.GlimmerOf(Guest)));
        }
    }

    [PostgresFact]
    public async Task WhenTheGuestGoes_TheHostFightsOn_AndIsPaid()
    {
        foreach (bool quits in new[] { true, false })
        {
            await using var scratch = await ScratchPostgres.CreateAsync();
            var rig = await Rig.CreateAsync(scratch.Context);
            var (room, host, guest) = await rig.FightAsync();
            if (quits) Good(await rig.Ask(c => c.LeaveAsync(rig.Realm, room, Guest)));
            else await rig.DropAsync(Guest);
            Assert.Equal((4, 5), (await rig.GlimmerOf(Host), await rig.GlimmerOf(Guest)));
            Assert.Equal(0, await rig.BloodiedOf(Guest));   // leaving Bloodies nobody (Mike, 2026-12-21)
            Assert.Equal((quits ? "youLeft" : "dropped", "partnerLeft"), (rig.LastOutcomeFor(Guest), rig.LastOutcomeFor(Host)));
            Assert.Equal(404, (await rig.Ask(c => c.LeaveAsync(rig.Realm, room, Guest))).Status);

            Good(await rig.ResultAsync(room, host.FightId, true));
            Assert.True((await rig.ClaimAsync(Host, host.RunId)).Outcome.Succeeded);
            Assert.Equal(PveError.RunAlreadyClaimed, (await rig.ClaimAsync(Guest, guest.RunId)).Outcome.Error);
            Assert.Empty(rig.Rooms.All);
        }
    }

    [PostgresFact]
    public async Task AResultAndADroppedLine_AtOnce_NeverPayAndRefundTheSameRun()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        foreach (var id in new[] { Host, Guest }) await rig.GlimmerAsync(id, 10);
        for (int n = 0; n < 6; n++)
        {
            int before = await rig.GlimmerOf(Host);
            var (room, host, _) = await rig.FightAsync();
            var open = rig.Rooms.All.Single();
            var seat = open.SeatOf(Guest)!;
            // The sweep after a restart takes no room's lock, only the fight's: the worst case.
            await Task.WhenAll(rig.ResultAsync(room, host.FightId, true),
                rig.Do(c => c.DroppedAsync(open, seat, host.FightId)),
                rig.Do(c => c.SettleAfterRestartAsync(DateTime.UtcNow)));
            bool paid = (await rig.ClaimAsync(Host, host.RunId)).Outcome.Succeeded;
            int refunded = await rig.GlimmerOf(Host) - (before - 1);
            Assert.Equal(paid ? 0 : 1, refunded);
            Assert.Equal(15, await rig.GlimmerOf(Guest));                 // who paid nothing is given nothing back
            rig.Rooms = new CoopRooms();
        }
    }

    [PostgresFact]
    public async Task ALegWonTogether_OpensTheNext_AndReadySendsTheHeroesAsTheyAreNow()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        var (room, host, guest) = await rig.FightAsync();
        Good(await rig.ResultAsync(room, host.FightId, true));
        Assert.True((await rig.ClaimAsync(Host, host.RunId)).Outcome.Succeeded);
        Assert.NotNull(CallOf(Good(await rig.OpenAsync(rig.Fight(2))), Guest).WhyNot);   // their win is not claimed yet
        Assert.True((await rig.ClaimAsync(Guest, guest.RunId)).Outcome.Succeeded);
        var next = await rig.GatherAsync(rig.Fight(2));
        Assert.Equal((2, 20L), (next.Depth, next.Seats[1].Heroes[0].Level));

        await using (var db = rig.Db())
        {
            var row = await db.PlayerGameData.SingleAsync(p => p.GameInstanceId == rig.Realm && p.UserId == Guest);
            row.GameData = System.Text.RegularExpressions.Regex.Replace(row.GameData, "(?i)(\"level\":\\s*)20", "${1}21");
            await db.SaveChangesAsync();
        }
        Assert.Equal(21, (await rig.ReadyAsync(next)).Seats[1].Heroes[0].Level);
    }

    [PostgresFact]
    public async Task TwoPlayersAwardedInTheSameMoment_BothKeepTheirPoints()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        async Task Award(string id)
        {
            await using var db = rig.Db();
            await rig.Seasons(db).AwardAsync(rig.Realm, id, SeasonDeed.DelveBossDefeated, 40);
        }
        await using (var db = rig.Db()) await rig.Seasons(db).SettleAllAsync(rig.Realm);
        for (int i = 0; i < 20; i++) await Task.WhenAll(Award(Host), Award(Guest));

        await using var after = rig.Db();
        foreach (var score in await after.SeasonScores.Where(s => s.UserId == Host || s.UserId == Guest).ToListAsync())
            Assert.InRange(score.SettledPoints, 800, 900);
    }

    [PostgresFact]
    public async Task ALegBegunAlone_WaitsForTheFight_AndKeepsAWonRunWaiting()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        var (room, host, guest) = await rig.FightAsync();
        Assert.Equal(PveError.CoopFight, (await rig.BeginAloneAsync(Host)).Error);
        Assert.Null(rig.LastOutcomeFor(Guest));
        Good(await rig.ResultAsync(room, host.FightId, true));
        Assert.True((await rig.BeginAloneAsync(Guest)).Succeeded);
        Assert.True((await rig.ClaimAsync(Guest, guest.RunId)).Outcome.Succeeded);
    }

    [PostgresFact]
    public async Task ABossWonTwiceBeforeTheClaim_PaysItsFirstWinGlimmerOnce_ToEachPlayer()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        await using (var db = rig.Db())
            foreach (var id in new[] { Host, Guest }) await DelveService.ReachAsync(db, rig.Realm, id, 9, DateTime.UtcNow);
        var runs = new List<(string Id, Guid Run)>();
        for (int n = 0; n < 2; n++)
        {
            var (room, host, guest) = await rig.FightAsync(depth: 10);
            Good(await rig.ResultAsync(room, host.FightId, true));
            runs.Add((Host, host.RunId!.Value));
            runs.Add((Guest, guest.RunId!.Value));
        }
        Assert.Equal((3, 5), (await rig.GlimmerOf(Host), await rig.GlimmerOf(Guest)));
        foreach (var (id, run) in runs) Assert.True((await rig.ClaimAsync(id, run)).Outcome.Succeeded);
        Assert.Equal((3 + GlimmerRules.ForLeg(10), 5 + GlimmerRules.ForLeg(10)), (await rig.GlimmerOf(Host), await rig.GlimmerOf(Guest)));
    }

    [PostgresFact]
    public async Task ARunGoneUnderTheFight_IsNotCalledWon()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        var (room, host, guest) = await rig.FightAsync();
        await using (var db = rig.Db()) await db.PveRuns.Where(r => r.UserId == Guest).ExecuteDeleteAsync();   // as the season's end does
        Good(await rig.ResultAsync(room, host.FightId, true));
        Assert.Equal(("won", "gone"), (rig.LastOutcomeFor(Host), rig.LastOutcomeFor(Guest)));
    }

    [PostgresFact]
    public async Task AFightBegunWhileAnotherRequestClosesTheSeason_IsNotOpened()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        var room = await rig.ReadyAsync(await rig.GatherAsync());
        await using (var db = rig.Db())
        {
            var realm = await db.GameInstances.SingleAsync();
            realm.SeasonStartedAt = DateTime.UtcNow.AddDays(-1 - realm.SeasonLengthDays);
            await db.SaveChangesAsync();
        }

        await using var closing = rig.Db();
        Task<bool>? close = null;
        Task<CoopAnswer<CoopRoomDto>>? begin = null;
        await BazaarService.OneTradeAtATimeAsync(async () =>   // the close has its realm and waits here, and the fight waits for it
        {
            close = rig.Seasons(closing).EnsureSeasonCurrentAsync(rig.Realm);
            await Task.Delay(300);
            begin = rig.StartAsync(room);
            await Task.Delay(300);
            return 0;
        });
        Assert.True(await close!);
        Refused(await begin!, "new season");
        Assert.Empty(await rig.RunsAsync());
        Assert.Empty(rig.Rooms.All);
    }

    [Fact]
    public async Task ALobbyThatCannotOpen_KeepsTheOneYouHave()
    {
        var rig = await Rig.CreateAsync();
        var room = Good(await rig.OpenAsync());
        Refused(await rig.OpenAsync(rig.Fight(depth: 9)), "");
        Assert.Equal(room.Id, Assert.Single(rig.Rooms.All).Id);
    }

    // -----------------------------------------------------------------
    // The relay
    // -----------------------------------------------------------------

    /// <summary>Who a test client says it is, as the login would.</summary>
    private sealed class TestLogin(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logs, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logs, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            string user = Request.Headers["X-User"].ToString();
            if (user == "") return Task.FromResult(AuthenticateResult.NoResult());
            var who = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, user) }, "test"));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(who, "test")));
        }
    }

    private static async Task<(WebApplication App, Uri Url)> RelayAsync(Rig rig)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, TestLogin>("test", _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(rig.Rooms);
        builder.Services.AddSingleton<TimeProvider>(rig.Clock);
        builder.Services.AddScoped(_ => rig.Db());
        builder.Services.AddScoped(s => rig.Service(s.GetRequiredService<ApplicationDbContext>()));
        var app = builder.Build();
        app.UseWebSockets();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapCoopRelay();
        await app.StartAsync();
        string at = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return (app, new Uri(at.Replace("http", "ws") + CoopRelay.Path));
    }

    private static async Task<ClientWebSocket> ConnectAsync(Uri url, string user, string ticket)
    {
        var socket = new ClientWebSocket();
        if (user != "") socket.Options.SetRequestHeader("X-User", user);
        socket.Options.SetRequestHeader(CoopRelay.TicketHeader, ticket);
        await socket.ConnectAsync(url, Within());
        return socket;
    }

    private static CancellationToken Within(int seconds = 10) => new CancellationTokenSource(TimeSpan.FromSeconds(seconds)).Token;
    private static Task SayAsync(WebSocket socket, params byte[] bytes) => socket.SendAsync(bytes, WebSocketMessageType.Binary, true, Within());

    private static async Task<byte[]> HearAsync(WebSocket socket)
    {
        var buffer = new byte[64];
        var got = await socket.ReceiveAsync(buffer, Within());
        return got.MessageType == WebSocketMessageType.Close ? Array.Empty<byte>() : buffer[..got.Count];
    }

    [Fact]
    public async Task TheRelay_LetsInOnlyTheTicketsHolder_Once_AndCarriesBothWays()
    {
        var rig = await Rig.CreateAsync();
        var (room, host, guest) = await rig.FightAsync();
        var (app, url) = await RelayAsync(rig);
        await using var _ = app;

        await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync(url, "", host.Ticket));
        await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync(url, Host, guest.Ticket));
        await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync(url, Stranger, host.Ticket));
        using var h = await ConnectAsync(url, Host, host.Ticket);
        using var g = await ConnectAsync(url, Guest, guest.Ticket);
        await Assert.ThrowsAsync<WebSocketException>(() => ConnectAsync(url, Host, host.Ticket));

        await SayAsync(h, 1, CoopRelay.Everyone, 3);
        Assert.Equal(new byte[] { 1, 0, 3 }, await HearAsync(g));   // from the leader's seat, whatever they wrote
        await SayAsync(g, CoopRelay.Won, 0);   // the server's own byte: not passed on
        await SayAsync(g, 1);                  // a sign of life: nor this
        await SayAsync(g, 1, 0, 9);
        Assert.Equal(new byte[] { 1, 1, 9 }, await HearAsync(h));

        // Told over the relay that it is won, and only after both runs say so.
        Good(await rig.ResultAsync(room, host.FightId, true));
        Assert.Equal(new[] { CoopRelay.Won }, await HearAsync(g));
        Assert.All(await rig.RunsAsync(), r => Assert.Equal(CoopOutcome.Won, r.CoopOutcome));
        // Closing after the end costs nobody anything.
        await h.CloseAsync(WebSocketCloseStatus.NormalClosure, null, Within());
        await Task.Delay(200);
        Assert.All(await rig.RunsAsync(), r => Assert.Equal(CoopOutcome.Won, r.CoopOutcome));
    }

    [Fact]
    public async Task APlayerWhoNeverReads_IsCut_SoonAfterTheFight()
    {
        var rig = await Rig.CreateAsync();
        var (room, host, guest) = await rig.FightAsync();
        var (app, url) = await RelayAsync(rig);
        await using var _ = app;
        using var h = await ConnectAsync(url, Host, host.Ticket);
        using var g = await ConnectAsync(url, Guest, guest.Ticket);
        var line = rig.Rooms.All.Single().SeatOf(Guest)!.Line!;
        for (int i = 0; i < 25; i++) await h.SendAsync(Enumerable.Repeat((byte)1, 30_000).ToArray(), WebSocketMessageType.Binary, true, Within());
        await h.CloseAsync(WebSocketCloseStatus.NormalClosure, null, Within(20));
        for (int i = 0; i < 120 && !line.Cut.IsCancellationRequested; i++) await Task.Delay(100);
        Assert.True(line.Cut.IsCancellationRequested);
    }

    [Fact]
    public async Task AHostWhoseConnectionGoes_EndsIt_AndTheGuestHearsSo()
    {
        var rig = await Rig.CreateAsync();
        var (_, host, guest) = await rig.FightAsync();
        var (app, url) = await RelayAsync(rig);
        await using var _ = app;
        var h = await ConnectAsync(url, Host, host.Ticket);
        using var g = await ConnectAsync(url, Guest, guest.Ticket);
        h.Abort();
        Assert.Equal(new byte[] { CoopRelay.PartnerGone, 0 }, await HearAsync(g));
        Assert.Empty(await HearAsync(g));   // and the line is closed after the news, not before it
        Assert.Equal((4, 5), (await rig.GlimmerOf(Host), await rig.GlimmerOf(Guest)));
    }

    [Fact]
    public async Task AServerGoingDown_IsNobodysDrop()
    {
        var rig = await Rig.CreateAsync();
        var (_, host, guest) = await rig.FightAsync();
        var (app, url) = await RelayAsync(rig);
        await using var _ = app;
        using var h = await ConnectAsync(url, Host, host.Ticket);
        using var g = await ConnectAsync(url, Guest, guest.Ticket);
        app.Lifetime.StopApplication();
        h.Abort();
        g.Abort();
        await Task.Delay(500);
        Assert.Equal((4, 5), (await rig.GlimmerOf(Host), await rig.GlimmerOf(Guest)));   // not settled yet
        rig.Rooms = new CoopRooms();
        await rig.Do(c => c.SettleAfterRestartAsync(DateTime.UtcNow));
        Assert.Equal((5, 5), (await rig.GlimmerOf(Host), await rig.GlimmerOf(Guest)));
    }

    // -----------------------------------------------------------------
    // Fights beyond the delve (design coop-fights #2): kinds, the split, whose run is whose
    // -----------------------------------------------------------------

    [Fact]
    public void AParty_EarnsWhatOneRunWould()
    {
        for (int players = 1; players <= CoopRules.MostPlayers; players++)
        {
            Assert.Equal(1.0, players * CoopRules.Share(players), 6);
            Assert.Equal(1200, players * CoopRules.GoldFor(1200, players));
            var heroes = Enumerable.Range(0, players).Select(seat => SocialPartyRules.HeroesFor(players, seat)).ToList();
            Assert.Equal(CoopRules.HeroesInFight, heroes.Sum());
            Assert.Equal(1200, heroes.Sum(h => CoopRules.ExperienceFor(1200, h, 4)));   // a hero's part is the same whoever brought it
        }
        Assert.Equal(600, CoopRules.ExperienceFor(1200, 1, 2));   // a small company: fewer to share it
        Assert.Equal((0L, 1L, 1L, 0L), (CoopRules.GoldFor(0, 2), CoopRules.GoldFor(1, 4), CoopRules.GoldFor(3, 2), CoopRules.GoldFor(-5, 2)));
        Assert.True(CoopRules.Kinds.IsKnown(CoopRules.Kinds.Delve));
        Assert.False(CoopRules.Kinds.IsKnown("siege"));
    }

    [PostgresFact]
    public async Task Won_PaysEachHalfTheGold_TheFigureAndTheClaimAgreeing()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        var (room, host, guest) = await rig.FightAsync();
        PvePayDto alone;
        await using (var db = rig.Db()) alone = (await rig.Pve(db).PayOfAsync(rig.Realm, DelveRules.SiteId(1), null, null, null, null, host.Delve))!;
        Assert.Equal((CoopRules.ExperienceFor(alone.Experience, 2, 4), CoopRules.GoldFor(alone.Gold, 2)), (host.Pay!.Experience, host.Pay.Gold));
        Assert.Equal(host.Pay, guest.Pay);

        Good(await rig.ResultAsync(room, host.FightId, true));
        foreach (var (id, run, pay) in new[] { (Host, host.RunId, host.Pay), (Guest, guest.RunId, guest.Pay) })
        {
            var paid = await rig.ClaimAsync(id, run);
            Assert.True(paid.Outcome.Succeeded, paid.Outcome.Message);
            Assert.Equal((pay.Experience, pay.Gold), (paid.Response!.Experience, paid.Response.Gold));
            Assert.False(paid.Response.CoopHelper);   // a leg's guest claims as alone: their checkpoint is their own
        }
    }

    [PostgresFact]
    public async Task EachRun_KnowsWhoseItIs()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        var (_, host, guest) = await rig.FightAsync();
        var runs = await rig.RunsAsync();
        Assert.Equal(false, runs.Single(r => r.Id == host.RunId).CoopGuest);
        Assert.Equal(true, runs.Single(r => r.Id == guest.RunId).CoopGuest);
        Assert.Equal((CoopRules.Kinds.Delve, DelveRules.SiteId(1)), (host.Kind, host.Target));
        Assert.NotNull(guest.Delve);
        Assert.Null(guest.Rift);
    }

    [Fact]
    public async Task ALobby_SaysWhichFight_AndOnlyKindsThatCanBeSharedOpenOne()
    {
        var rig = await Rig.CreateAsync();
        Refused(await rig.OpenAsync(rig.Fight("siege", "anything")), CoopService.NotShared);
        Refused(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Rift, "rift:x:0")), CoopService.NotShared);
        Refused(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Site, new string('x', 500))), CoopService.NotShared);
        var room = await rig.GatherAsync();
        Assert.Equal((CoopRules.Kinds.Delve, DelveRules.SiteId(1), 0, 0), (room.Kind, room.Target, room.Empower, room.Crystals));
        Assert.Contains("leg 1", room.TargetName);
    }


    // -----------------------------------------------------------------
    // Ordinary sites and caches with a friend (coop-fights #8)
    // -----------------------------------------------------------------

    [PostgresFact]
    public async Task ACaveWonTogether_IsClearedForTheHost_AndPaysTheHelperTheirShareOnly()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        string cave = await rig.SiteForHostAsync();
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Site, cave);
        Assert.Equal((CoopRules.Kinds.Site, cave), (guest.Kind, guest.Target));
        Assert.NotNull(guest.FightLevel);

        var runs = await rig.RunsAsync();
        var hostRun = runs.Single(r => r.Id == host.RunId);
        var guestRun = runs.Single(r => r.Id == guest.RunId);
        Assert.Equal((false, true), (hostRun.CoopGuest, guestRun.CoopGuest));
        Assert.Equal(hostRun.FightLevel, guestRun.FightLevel);       // both fight at the host's level
        Assert.Equal(guest.FightLevel, guestRun.FightLevel);
        Assert.Equal(Rig.HeroesOf(Guest), MarchingArmy.ReadIds(guestRun.FighterIdsJson));

        Good(await rig.ResultAsync(room, host.FightId, true));
        var guestPaid = await rig.ClaimAsync(Guest, guest.RunId);
        Assert.True(guestPaid.Outcome.Succeeded, guestPaid.Outcome.Message);
        Assert.True(guestPaid.Response!.CoopHelper);
        Assert.Equal((guest.Pay!.Experience, guest.Pay.Gold), (guestPaid.Response.Experience, guestPaid.Response.Gold));
        Assert.Equal(PveError.RunAlreadyClaimed, (await rig.ClaimAsync(Guest, guest.RunId)).Outcome.Error);

        var hostPaid = await rig.ClaimAsync(Host, host.RunId);
        Assert.True(hostPaid.Outcome.Succeeded, hostPaid.Outcome.Message);
        Assert.False(hostPaid.Response!.CoopHelper);
        Assert.Equal((host.Pay!.Experience, host.Pay.Gold), (hostPaid.Response.Experience, hostPaid.Response.Gold));

        await using var db = rig.Db();
        var clears = await db.PlayerSiteClears.AsNoTracking().Where(c => c.SiteId == cave).Select(c => c.UserId).ToListAsync();
        Assert.Equal(new[] { Host }, clears);                         // the clear is the host's alone
    }

    [Fact]
    public async Task AKeep_OrATargetOfAnotherKind_IsNotSharedAsASite()
    {
        var rig = await Rig.CreateAsync();
        await rig.SiteForHostAsync();
        Assert.NotEqual(200, (await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Site, TestWorld.KeepIn(rig.HostLand)))).Status);
        Refused(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Site, DelveRules.SiteId(1))), CoopService.NotShared);
        Refused(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Cache, TestWorld.DungeonIn(rig.HostLand))), CoopService.NotShared);
    }

    [Fact]
    public async Task OnlyTheHostNeedsToStandAtTheSite()
    {
        var rig = await Rig.CreateAsync();
        string cave = TestWorld.DungeonIn(rig.HostLand);
        Refused(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Site, cave)), "not standing there");
        await rig.SiteForHostAsync();
        var room = Good(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Site, cave)));
        // The helper's company is beyond the map: their two heroes are enough.
        Good(await rig.JoinAsync(room.Id));
        await rig.ReadyAsync(room);
    }

    [PostgresFact]
    public async Task ASiteLeftAndTriedAgain_KeepsWhatItWasGoingToDrop_AndASoloBeginLeavesTheFightOfTwo()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        string cave = await rig.SiteForHostAsync();
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Site, cave);
        string? hostPlan = (await rig.RunsAsync()).Single(r => r.Id == host.RunId).DropsJson;
        string? guestPlan = (await rig.RunsAsync()).Single(r => r.Id == guest.RunId).DropsJson;
        Good(await rig.Ask(c => c.LeaveAsync(rig.Realm, room, Guest)));   // the helper leaves: no free reroll for either
        Good(await rig.Ask(c => c.LeaveAsync(rig.Realm, room, Host)));
        rig.Rooms = new CoopRooms();

        var (_, host2, guest2) = await rig.FightAtAsync(CoopRules.Kinds.Site, cave);
        var runs = await rig.RunsAsync();
        Assert.Equal(hostPlan, runs.Single(r => r.Id == host2.RunId).DropsJson);
        Assert.Equal(guestPlan, runs.Single(r => r.Id == guest2.RunId).DropsJson);
    }

    [PostgresFact]
    public async Task ACacheDugTogether_OpensForTheHost_AndPaysTheHelperWithoutAMap()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        string cache = await rig.CacheForHostAsync();
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Cache, cache);
        Assert.NotNull(guest.Cache);
        Assert.Equal(host.Cache, guest.Cache);

        Good(await rig.ResultAsync(room, host.FightId, true));
        var hostPaid = await rig.ClaimAsync(Host, host.RunId);
        Assert.True(hostPaid.Outcome.Succeeded, hostPaid.Outcome.Message);
        Assert.NotNull(hostPaid.Response!.Cache);                     // the chest and any next map are the host's
        Assert.Equal(host.Pay!.Gold, hostPaid.Response.Gold);

        var guestPaid = await rig.ClaimAsync(Guest, guest.RunId);     // after the host opened it
        Assert.True(guestPaid.Outcome.Succeeded, guestPaid.Outcome.Message);
        Assert.True(guestPaid.Response!.CoopHelper);
        Assert.Null(guestPaid.Response.Cache);
        Assert.Equal((guest.Pay!.Experience, guest.Pay.Gold), (guestPaid.Response.Experience, guestPaid.Response.Gold));
    }


    [PostgresFact]
    public async Task AWinNotClaimed_IsClaimedBeforeTheNextFightThere()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        string cave = await rig.SiteForHostAsync();
        var (room, host, _) = await rig.FightAtAsync(CoopRules.Kinds.Site, cave);
        Good(await rig.ResultAsync(room, host.FightId, true));
        Refused(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Site, cave)), "a won fight to claim first");
    }

    [PostgresFact]
    public async Task OneClearPaysOnce_ASoloRunBesideAFightOfTwoIsNotClaimedToo()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        string cave = await rig.SiteForHostAsync();
        Guid solo;
        await using (var db = rig.Db())
        {
            var (began, run) = await rig.Pve(db).BeginAsync(rig.Realm, Host, new PveBeginRequest(cave, SharedContract.Version, PartyId: rig.Companies[Host]));
            Assert.True(began.Succeeded, began.Message);
            solo = run;
        }
        var (room, host, _) = await rig.FightAtAsync(CoopRules.Kinds.Site, cave);
        Assert.Contains(await rig.RunsAsync(), r => r.Id == solo && r.ClaimedAt == null);   // the fight of two leaves it open
        Good(await rig.ResultAsync(room, host.FightId, true));
        Assert.True((await rig.ClaimAsync(Host, host.RunId)).Outcome.Succeeded);
        await using (var db = rig.Db())
        {
            var older = await db.PveRuns.SingleAsync(r => r.Id == solo);
            older.StartedAt = DateTime.UtcNow.AddMinutes(-4);   // begun before the clear, and long enough ago to be claimed
            await db.SaveChangesAsync();
        }
        Assert.Equal(PveError.SiteLocked, (await rig.ClaimAsync(Host, solo)).Outcome.Error);
    }

    [PostgresFact]
    public async Task ACachePaysEachHelperOnce()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        string cache = await rig.CacheForHostAsync();
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Cache, cache);
        Good(await rig.ResultAsync(room, host.FightId, true));
        Assert.True((await rig.ClaimAsync(Guest, guest.RunId)).Outcome.Succeeded);
        // The host never opens it, and their win grows too old to claim: the map is still theirs to dig, but not with this helper.
        Assert.True(await rig.AgeRunsAsync());
        var again = Good(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Cache, cache)));
        Assert.Contains("already helped dig this cache", CallOf(again, Guest).WhyNot);
        Refused(await rig.JoinAsync(again.Id), "already helped dig this cache");
    }


    [PostgresFact]
    public async Task AWarlordFelledTogether_CleansesForTheHost_AndPaysTheHelperTheirShareOnly()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        var (lair, regionId) = await rig.LairForHostAsync();
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Horde, lair);
        Assert.Equal((CoopRules.Kinds.Horde, lair), (guest.Kind, guest.Target));
        Assert.True(guest.Horde!.IsLair);
        Assert.Equal(host.Horde!.Level, guest.Horde.Level);

        var runs = await rig.RunsAsync();
        var (hostRun, guestRun) = (runs.Single(r => r.Id == host.RunId), runs.Single(r => r.Id == guest.RunId));
        Assert.Equal((false, true), (hostRun.CoopGuest, guestRun.CoopGuest));
        Assert.Equal((guest.Horde.Level, guest.Horde.Level), (hostRun.FightLevel ?? 0, guestRun.FightLevel ?? 0));
        Assert.Equal(Rig.HeroesOf(Guest), MarchingArmy.ReadIds(guestRun.FighterIdsJson));
        // The try is the host's, on their stake; the helper has none.
        var land = await rig.RegionAsync(regionId);
        Assert.Equal(1, HordeRules.StakeOf(land, Host)!.LairTries);
        Assert.Null(HordeRules.StakeOf(land, Guest));

        Good(await rig.ResultAsync(room, host.FightId, true));
        var guestPaid = await rig.ClaimAsync(Guest, guest.RunId);
        Assert.True(guestPaid.Outcome.Succeeded, guestPaid.Outcome.Message);
        Assert.True(guestPaid.Response!.CoopHelper);
        Assert.Null(guestPaid.Response.Horde);
        Assert.Equal((guest.Pay!.Experience, guest.Pay.Gold), (guestPaid.Response.Experience, guestPaid.Response.Gold));
        Assert.False(HordeRules.IsCleansed(await rig.RegionAsync(regionId)));   // the helper's claim touched no land

        var hostPaid = await rig.ClaimAsync(Host, host.RunId);
        Assert.True(hostPaid.Outcome.Succeeded, hostPaid.Outcome.Message);
        var win = hostPaid.Response!.Horde!;
        Assert.True(win.Cleansed);
        Assert.Equal(new[] { Host }, win.Sharers);                       // the chest is the stakeholders', and the helper has no stake
        Assert.Equal(host.Pay!.Experience, hostPaid.Response.Experience);  // the fight's own pay, at a pair's share
    }

    [PostgresFact]
    public async Task BothFightAtTheHostsEase_AndALossCountsOnlyTheHostsTry()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        var (lair, regionId) = await rig.LairForHostAsync(hostTries: 5);
        var before = await rig.RegionAsync(regionId);
        var layout = RegionGenerator.Generate(before);
        int eased = HordeRules.LevelAt(before, layout, HordeRules.TargetOf(lair)!, nextFight: true, userId: Host);
        Assert.True(eased < HordeRules.LevelAt(before, layout, HordeRules.TargetOf(lair)!, nextFight: true, userId: Guest));

        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Horde, lair);
        Assert.Equal((eased, eased), (host.Horde!.Level, guest.Horde!.Level));
        Assert.All(await rig.RunsAsync(), r => Assert.Equal(eased, r.FightLevel));

        Good(await rig.ResultAsync(room, host.FightId, false));
        var land = await rig.RegionAsync(regionId);
        Assert.Equal(6, HordeRules.StakeOf(land, Host)!.LairTries);
        Assert.Null(HordeRules.StakeOf(land, Guest));
        Assert.False((await rig.ClaimAsync(Guest, guest.RunId)).Outcome.Succeeded);   // a lost fight pays nobody
    }


    [PostgresFact]
    public async Task AHordeWinNotClaimed_IsClaimedBeforeTheHostLeadsAnotherHordeFight_Anywhere()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        var (lair, _) = await rig.LairForHostAsync();
        var (room, host, _) = await rig.FightAtAsync(CoopRules.Kinds.Horde, lair);
        Good(await rig.ResultAsync(room, host.FightId, true));

        // The host stands at another warlord's lair, in another land, and asks again: the one they beat is still on the map.
        var (target, _) = await rig.LairForHostAsync(regionId: "r10", q: 8);
        Refused(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Horde, target)), "a won fight to claim first");
    }

    // -----------------------------------------------------------------
    // Rifts with a friend (coop-fights #4)
    // -----------------------------------------------------------------

    [Fact]
    public async Task TheWarlordOfTheMarchesFelledTogether_IsTheHostsRoad_AndTheHelperIsPaidTheirShareOnly()
    {
        var rig = await Rig.CreateAsync();
        string target = await rig.MarchesForHostAsync();
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Marches, target);

        // Both at the host's level, with this try counted; one try, the host's.
        Assert.Equal(MarchesRules.LevelAt(1), host.Marches!.Level);
        Assert.Equal(host.Marches.SeedKey, guest.Marches!.SeedKey);
        var runs = await rig.RunsAsync();
        Assert.All(runs.Where(r => r.CoopFightId != null), r => Assert.Equal(MarchesRules.LevelAt(1), r.FightLevel));
        await using (var db = rig.Db())
        {
            Assert.Equal(1, (await db.FirstStepsProgress.SingleAsync(p => p.UserId == Host)).MarchesTries);
            Assert.False(await db.FirstStepsProgress.AnyAsync(p => p.UserId == Guest));
        }

        Good(await rig.ResultAsync(room, host.FightId, won: true));
        var (hostPaid, mine) = await rig.ClaimAsync(Host, host.RunId);
        Assert.True(hostPaid.Succeeded, hostPaid.Message);
        Assert.NotNull(mine!.Marches);
        var (guestPaid, theirs) = await rig.ClaimAsync(Guest, guest.RunId);
        Assert.True(guestPaid.Succeeded, guestPaid.Message);
        Assert.Null(theirs!.Marches);
        Assert.True(theirs.Experience > 0);
        Assert.DoesNotContain(theirs.Items, i => i.Id == mine.Marches.RewardItemId);
        await using (var db = rig.Db())
        {
            Assert.Contains(RoadRules.Marches, (await db.FirstStepsProgress.SingleAsync(p => p.UserId == Host)).RoadKeys);
            Assert.False(await db.FirstStepsProgress.AnyAsync(p => p.UserId == Guest));
        }
    }

    [Fact]
    public async Task AChampionHuntedTogether_IsTheHostsClaim_TheHelperGetsTheOtherHalf_AndKeepsTheirHour()
    {
        var rig = await Rig.CreateAsync();
        string target = await rig.BountyForHostAsync();
        var (room, host, _guest) = await rig.FightAtAsync(CoopRules.Kinds.Bounty, target);
        long bounty = host.Bounty!.Gold;
        Assert.True(bounty > 0);

        await using (var db = rig.Db())
        {
            var hunts = new BountyService(db, new FakeGameContent(), NullLogger<BountyService>.Instance);
            Assert.NotNull(await hunts.LastAttemptAsync(rig.Realm, Host, target, DateTime.UtcNow));
            Assert.Null(await hunts.LastAttemptAsync(rig.Realm, Guest, target, DateTime.UtcNow));
        }

        Good(await rig.ResultAsync(room, host.FightId, won: true));
        var (hostPaid, mine) = await rig.ClaimAsync(Host, host.RunId);
        Assert.True(hostPaid.Succeeded, hostPaid.Message);
        Assert.True(mine!.Bounty!.First);
        Assert.Equal(CoopRules.GoldFor(bounty, 2), mine.Gold);   // split (Mike, 2026-12-22)
        var (guestPaid, theirs) = await rig.ClaimAsync(Guest, _guest.RunId);
        Assert.True(guestPaid.Succeeded, guestPaid.Message);
        Assert.Null(theirs!.Bounty);
        Assert.Equal(CoopRules.GoldFor(bounty, 2), theirs.Gold);
        await using (var db = rig.Db()) Assert.Equal(Host, (await db.Bounties.SingleAsync()).ClaimedByUserId);
    }

    [Fact]
    public async Task AFightAtTheGateWonTogether_IsEachPlayersPlace_WhateverTheHelperHadWon()
    {
        var rig = await Rig.CreateAsync();
        await rig.GateForHostAsync();
        await using (var db = rig.Db()) await new RiftbornWorldService(db, new FakeSessionLog(), rig.Hub).DebugSetWonAsync(rig.Realm, Host, 1);
        // The second place, which the helper could not begin alone: it is kept for them.
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Gate, RiftbornWorldRules.GateSiteId(1));
        Assert.Equal(host.Rift!.Level, guest.Rift!.Level);
        await rig.LongAgoAsync();

        Good(await rig.ResultAsync(room, host.FightId, won: true));
        var (hostPaid, mine) = await rig.ClaimAsync(Host, host.RunId);
        Assert.True(hostPaid.Succeeded, hostPaid.Message);
        Assert.Equal(0b11, mine!.Gate!.Won);
        var (guestPaid, theirs) = await rig.ClaimAsync(Guest, guest.RunId);
        Assert.True(guestPaid.Succeeded, guestPaid.Message);
        Assert.Equal((1, 0b10, false), (theirs!.Gate!.Place, theirs.Gate.Won, theirs.Gate.Passed));
        Assert.True(theirs.Experience > 0);
        await using var after = rig.Db();
        Assert.Equal(0b11, (await after.RiftbornTravellers.SingleAsync(t => t.UserId == Host)).GateWon);
        Assert.Equal(0b10, (await after.RiftbornTravellers.SingleAsync(t => t.UserId == Guest)).GateWon);
    }

    [Fact]
    public async Task TheSovereignFelledTogether_IsTheHostsWin_AndPaysTheHelperHalf()
    {
        var rig = await Rig.CreateAsync();
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Sovereign, await rig.SovereignForHostAsync());
        Assert.Equal(host.Rift!.Key, guest.Rift!.Key);
        await rig.LongAgoAsync();

        Good(await rig.ResultAsync(room, host.FightId, won: true));
        var (hostPaid, mine) = await rig.ClaimAsync(Host, host.RunId);
        Assert.True(hostPaid.Succeeded, hostPaid.Message);
        Assert.True(mine!.Sovereign!.First);
        Assert.NotEmpty(mine.Sovereign.ChestItemIds);
        var (guestPaid, theirs) = await rig.ClaimAsync(Guest, guest.RunId);
        Assert.True(guestPaid.Succeeded, guestPaid.Message);
        Assert.Null(theirs!.Sovereign);
        Assert.Empty(theirs.Items);
        Assert.Equal((mine.Experience, mine.Gold), (theirs.Experience, theirs.Gold));
        await using var db = rig.Db();
        Assert.Equal(Host, (await db.LordFalls.SingleAsync()).UserId);
        Assert.False(await db.FirstStepsProgress.AnyAsync(p => p.UserId == Guest && p.Road.Contains(RoadRules.Stand)));
    }

    [Fact]
    public async Task TheEcho_IsNoFightForTwo()
    {
        var rig = await Rig.CreateAsync();
        await rig.SovereignForHostAsync();
        foreach (var kind in new[] { CoopRules.Kinds.Sovereign, CoopRules.Kinds.Site })
            Assert.False((await rig.OpenAsync(rig.Fight(kind, SovereignRules.SiteId))).Ok);
    }

    [Fact]
    public async Task ARoadPlaceWonTogether_IsFreedForTheHost_AndALossOfTheirsCountsOnTheirRoadOnly()
    {
        var rig = await Rig.CreateAsync();
        string target = await rig.RoadForHostAsync();
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Road, target);
        Assert.Equal(host.Rift!.Level, guest.Rift!.Level);
        Assert.Equal(target, guest.Rift.SiteId);
        await rig.LongAgoAsync();
        // Each has a roll of their own for the world's rarity, both kept with the host's place (worlds-story §6.1).
        await using (var db = rig.Db())
        {
            var place = await db.RiftbornRegions.AsNoTracking().SingleAsync();
            Assert.Contains("\"0:1\":", place.TopDropsJson);
            Assert.Contains($"\"0:1:{Guest}\":", place.TopDropsJson);
        }

        Good(await rig.ResultAsync(room, host.FightId, won: true));
        var (hostPaid, mine) = await rig.ClaimAsync(Host, host.RunId);
        Assert.True(hostPaid.Succeeded, hostPaid.Message);
        Assert.False(RiftbornWorldRules.IsHeld(mine!.Road!.Freed, 1));
        var (guestPaid, theirs) = await rig.ClaimAsync(Guest, guest.RunId);
        Assert.True(guestPaid.Succeeded, guestPaid.Message);
        Assert.Null(theirs!.Road);
        Assert.True(theirs.Experience > 0);

        // The next place, lost: given up through pve/abandon is refused (it is left instead), and the loss is the host's.
        RiftbornWorldRules.TryParseRoadPlace(target, out int road, out _, out _);
        string next = RiftbornWorldRules.PlaceId(road, 1, 2);
        var (again, hostAgain, _) = await rig.FightAtAsync(CoopRules.Kinds.Road, next);
        await rig.LongAgoAsync();
        await using (var db = rig.Db())
            Assert.Equal(PveError.CoopFight, (await rig.Pve(db).LoseRoadAsync(rig.Realm, Host, hostAgain.RunId!.Value)).Outcome.Error);
        Good(await rig.ResultAsync(again, hostAgain.FightId, won: false));
        await using (var db = rig.Db())
        {
            var row = await db.RiftbornRegions.SingleAsync();
            Assert.Equal(1, RiftbornWorldRules.LossesAt(row.Losses, 2));
            Assert.Equal(0, (await db.RiftbornTravellers.SingleAsync(t => t.UserId == Guest)).Road);   // no road of theirs was touched
        }
    }

    /// <summary>
    /// The world's piece each rolled at the host's place is in each one's plan, to be paid at their share like the rest; and it
    /// is the host's own row that keeps it, though another player is on the same road.
    /// </summary>
    [Fact]
    public async Task ARoadPlaceWonTogether_KeepsEachOnesRiftforgedPiece_OnTheHostsOwnRoad()
    {
        var rig = await Rig.CreateAsync();
        string target = await rig.RoadForHostAsync();
        RiftbornWorldRules.TryParseRoadPlace(target, out int road, out int region, out _);
        RunDrop Hit(string id) => new() { Kill = 1, Quantity = 1, Item = new ItemSaveData
            { Id = id, ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon, ItemCount = 1, Rarity = ItemRarityTypes.Riftforged, PowerTier = ItemPowerTier.Tier5 } };
        await using (var db = rig.Db())
        {
            var host = await db.RiftbornTravellers.SingleAsync(t => t.UserId == Host);
            // First by any order there is, on the same road.
            var other = new RiftbornTraveller { Id = new Guid(1, 0, 0, new byte[8]), GameInstanceId = host.GameInstanceId, SeasonNumber = host.SeasonNumber,
                UserId = "another-traveller", Road = road };
            db.RiftbornTravellers.Add(other);
            var row = await RiftbornWorldService.RegionRowAsync(db, host, region, 30);
            row.TopDropsJson = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, RunDrop?> { ["0:1"] = Hit("hosts-hit"), [$"0:1:{Guest}"] = Hit("guests-hit") },
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            await db.SaveChangesAsync();
        }

        var (_, hostRun, guestRun) = await rig.FightAtAsync(CoopRules.Kinds.Road, target);

        var runs = await rig.RunsAsync();
        Assert.Contains("hosts-hit", runs.Single(r => r.Id == hostRun.RunId).DropsJson);
        Assert.Contains("guests-hit", runs.Single(r => r.Id == guestRun.RunId).DropsJson);
        await using (var db = rig.Db())
        {
            var host = await db.RiftbornTravellers.SingleAsync(t => t.UserId == Host);
            Assert.Equal(host.Id, (await db.RiftbornRegions.SingleAsync()).TravellerId);   // none made for the other traveller
        }
    }

    [Fact]
    public async Task AGateWinLeftUnclaimed_IsNeverLedAgain_EvenAfterTheClaimsOwnWindow()
    {
        var rig = await Rig.CreateAsync();
        string target = await rig.GateForHostAsync();
        var (room, host, _) = await rig.FightAtAsync(CoopRules.Kinds.Gate, target);
        Good(await rig.ResultAsync(room, host.FightId, won: true));
        await using (var db = rig.Db())
        {
            // Older than a claim may be: the claim-first guard no longer sees it.
            foreach (var run in await db.PveRuns.ToListAsync()) run.StartedAt = DateTime.UtcNow - WorldPveService.RunExpiry - TimeSpan.FromHours(1);
            await db.SaveChangesAsync();
        }
        Refused(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Gate, target)), "won here with your party already");   // before anyone is called
    }

    [Fact]
    public async Task AHelper_IsPaidForAChampionOnce()
    {
        var rig = await Rig.CreateAsync();
        string target = await rig.BountyForHostAsync();
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Bounty, target);
        Good(await rig.ResultAsync(room, host.FightId, won: true));
        Assert.True((await rig.ClaimAsync(Guest, guest.RunId)).Outcome.Succeeded);
        await using var db = rig.Db();
        Assert.Contains("helped bring this champion down already", (await new BountyKind().WhyNotFriendAsync(
            new CoopCtx(db, rig.Pve(db), Rig.Wallet(db), rig.Realm, true), new CoopTerms(CoopRules.Kinds.Bounty, target, 0, 0), Guest, "Guest"))!.Why);
    }

    [Fact]
    public async Task AHostWhoNeverReachedARoadFight_IsNotChargedItsLoss()
    {
        var rig = await Rig.CreateAsync();
        string target = await rig.RoadForHostAsync();
        var (room, host, _) = await rig.FightAtAsync(CoopRules.Kinds.Road, target);
        await rig.LongAgoAsync();
        var held = rig.Rooms.All.Single();
        await rig.Do(c => c.DroppedAsync(held, held.SeatOf(Host)!, host.FightId));
        await using var db = rig.Db();
        Assert.All(await db.RiftbornRegions.ToListAsync(), row => Assert.Equal(0, RiftbornWorldRules.LossesAt(row.Losses, 1)));
        Assert.NotNull((await db.PveRuns.SingleAsync(r => r.Id == host.RunId)).ClaimedAt);
    }

    [PostgresFact]
    public async Task ARiftWonTogether_IsEachPlayersPlace_LocksBoth_AndPaysEachTheirShare()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        string site = await rig.RiftForHostAsync();
        await rig.CrystalsAsync(Host, 10);
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Rift, site, empower: 2);
        Assert.NotNull(guest.Rift);
        Assert.Equal(host.Rift, guest.Rift);                         // the host's rift, at the host's empower level
        Assert.Equal(2, guest.Rift!.Empower);
        Assert.Equal(10 - RiftEmpowerRules.Cost(2), await rig.CrystalsOf(Host));   // the host paid
        var runs = await rig.RunsAsync();
        var guestRun = runs.Single(r => r.Id == guest.RunId);
        Assert.Equal(2, guestRun.RiftEmpower);
        Assert.Null(guestRun.RiftEmpowerPaidJson);                     // never a record of crystals the helper did not pay
        Assert.NotNull(runs.Single(r => r.Id == host.RunId).RiftEmpowerPaidJson);

        Good(await rig.ResultAsync(room, host.FightId, true));
        await using (var db = rig.Db())
        {
            // Written as the win is stored, before anyone claims, and stamped with the fight's end.
            var cleared = await db.PlayerSiteClears.AsNoTracking().Where(c => c.SiteId == site).OrderBy(c => c.UserId).ToListAsync();
            Assert.Equal(new[] { Guest, Host }, cleared.Select(c => c.UserId));
            var ended = (await db.PveRuns.AsNoTracking().SingleAsync(r => r.Id == guest.RunId)).CoopEndedAt!.Value;
            Assert.All(cleared, c => Assert.Equal(ended, c.LastClearedAt, TimeSpan.FromSeconds(1)));
            var rift = await db.Rifts.AsNoTracking().SingleAsync();
            Assert.Equal(new[] { 0 }, await RiftService.GreatPlacesWonAsync(db, rig.Realm, rift.SeasonNumber, Guest,
                WorldRegionBlob.ReadAllRegions(System.Text.Json.Nodes.JsonNode.Parse((await db.WorldViewGameData.AsNoTracking().SingleAsync()).GameData)), rift.Id));
        }
        await using (var db = rig.Db()) Assert.Contains("too lately", (await new RiftCoopKind().WhyNotFriendAsync(
            new CoopCtx(db, rig.Pve(db), Rig.Wallet(db), rig.Realm, true), new CoopTerms(CoopRules.Kinds.Rift, site, 0, 0), Guest, "Guest"))!.Why);

        var guestPaid = await rig.ClaimAsync(Guest, guest.RunId);
        Assert.True(guestPaid.Outcome.Succeeded, guestPaid.Outcome.Message);
        Assert.True(guestPaid.Response!.CoopHelper);
        Assert.Equal((0, false, null), (guestPaid.Response.Rift!.SiteIndex, guestPaid.Response.Rift.SealedByMe, guestPaid.Response.Rift.Chest));
        Assert.Equal((guest.Pay!.Experience, guest.Pay.Gold), (guestPaid.Response.Experience, guestPaid.Response.Gold));

        var hostPaid = await rig.ClaimAsync(Host, host.RunId);
        Assert.True(hostPaid.Outcome.Succeeded, hostPaid.Outcome.Message);
        Assert.NotNull(hostPaid.Response!.Rift);
        Assert.Equal((host.Pay!.Experience, host.Pay.Gold), (hostPaid.Response.Experience, hostPaid.Response.Gold));
        Assert.Equal(10 - RiftEmpowerRules.Cost(2), await rig.CrystalsOf(Host));   // a win keeps what was spent
    }

    [PostgresFact]
    public async Task ARiftFightThatNeverRan_GivesTheHostTheirCrystalsOnce_AndTheHelperNone()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        string site = await rig.RiftForHostAsync();
        await rig.CrystalsAsync(Host, 10);
        await rig.FightAtAsync(CoopRules.Kinds.Rift, site, empower: 2);
        await rig.Do(c => c.SettleAfterRestartAsync(DateTime.UtcNow));
        await rig.Do(c => c.SettleAfterRestartAsync(DateTime.UtcNow));
        Assert.Equal(10, await rig.CrystalsOf(Host));
        Assert.Equal(0, await rig.CrystalsOf(Guest));
    }

    [Fact]
    public async Task ARift_TheHelperNeedsOnlyTheirOwnLockoutPast_TheHostEverythingAlone()
    {
        var rig = await Rig.CreateAsync();
        string site = await rig.RiftForHostAsync(RiftKind.Lesser);
        await using (var db = rig.Db())
        {
            db.PlayerSiteClears.Add(new PlayerSiteClear { GameInstanceId = rig.Realm, UserId = Guest, SiteId = site, LastClearedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        Assert.Contains("too lately", CallOf(Good(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Rift, site))), Guest).WhyNot);

        // Empowering is a Great Rift's; a Lesser one's lord is the host here, so the helper's company may stand anywhere.
        await using (var db = rig.Db())
        {
            db.PlayerSiteClears.RemoveRange(db.PlayerSiteClears);
            await db.SaveChangesAsync();
        }
        Refused(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Rift, site, 1)),
            "Only a Great Rift's fight can be empowered");
        var room = Good(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Rift, site)));
        Assert.Equal((CoopRules.Kinds.Rift, 0), (room.Kind, room.Crystals));
        Assert.Contains("Lesser", room.TargetName);
        Good(await rig.JoinAsync(room.Id));
        await rig.ReadyAsync(room);
    }

    [Fact]
    public async Task ARift_IsSharedOnlyUnderItsSitesOneTrueId()
    {
        var rig = await Rig.CreateAsync();
        string site = await rig.RiftForHostAsync();
        RiftRules.TryParseSiteId(site, out var key, out _);
        foreach (var spelling in new[] { RiftRules.SiteId(key.ToUpperInvariant(), 0), $"rift:{key}:00", $"rift:{{{key}}}:0" })
            Refused(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Rift, spelling)), CoopService.NotShared);
        Good(await rig.OpenAsync(rig.Fight(CoopRules.Kinds.Rift, site)));
    }

    [PostgresFact]
    public async Task ARiftWonSoonerThanItCanBe_IsNobodysPlace_AndTheFightIsOverForAll()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        string site = await rig.RiftForHostAsync();
        var room = await rig.ReadyAsync(await rig.GatherAsync(rig.Fight(CoopRules.Kinds.Rift, site)));
        var begun = Good(await rig.StartAsync(room));
        var host = Good(await rig.Ask(c => c.RunAsync(rig.Realm, begun.Id, Host)));
        double least = RiftRules.MinimumFightSeconds(new FakeGameContent().RunTuning, host.Rift!.Tier);
        Assert.True(least > WorldPveService.MinimumRunDuration.TotalSeconds);
        rig.Clock.Advance(TimeSpan.FromSeconds(least - 1));
        Good(await rig.ResultAsync(begun.Id, host.FightId, true));
        Assert.Equal(("tooFast", "tooFast"), (rig.LastOutcomeFor(Host), rig.LastOutcomeFor(Guest)));
        Assert.All(await rig.RunsAsync(), r => Assert.Equal((CoopOutcome.TooFast, true), (r.CoopOutcome!.Value, r.ClaimedAt != null)));
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Null((await rig.ResultAsync(begun.Id, host.FightId, true)).Value);   // waiting makes it no slower
        await using (var db = rig.Db()) Assert.False(await db.PlayerSiteClears.AnyAsync());
    }

    [PostgresFact]
    public async Task OneRiftWinPerLockout_ASoloRunBesideAFightOfTwoIsNotClaimedToo()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        string site = await rig.RiftForHostAsync();
        Guid solo;
        await using (var db = rig.Db())
        {
            var (began, run, _) = await rig.Pve(db).BeginRiftAsync(rig.Realm, Host, new PveBeginRequest(site, SharedContract.Version, PartyId: rig.Companies[Host]));
            Assert.True(began.Succeeded, began.Message);
            solo = run;
        }
        var (room, host, _) = await rig.FightAtAsync(CoopRules.Kinds.Rift, site);
        Assert.Contains(await rig.RunsAsync(), r => r.Id == solo && r.ClaimedAt == null);   // the fight of two leaves it open
        Good(await rig.ResultAsync(room, host.FightId, true));
        Assert.True((await rig.ClaimAsync(Host, host.RunId)).Outcome.Succeeded);
        await using (var db = rig.Db())
        {
            var older = await db.PveRuns.SingleAsync(r => r.Id == solo);
            older.StartedAt = DateTime.UtcNow.AddMinutes(-4);   // begun before the win, and long enough ago to be claimed
            await db.SaveChangesAsync();
        }
        Assert.Equal(PveError.SiteLocked, (await rig.ClaimAsync(Host, solo)).Outcome.Error);
    }

    // -----------------------------------------------------------------
    // Three and four in a fight (design party §6)
    // -----------------------------------------------------------------

    [Fact]
    public async Task TheFourHeroes_AreSplitByWhoCanStillCome_AndTheLeaderFillsTheRest()
    {
        var rig = await Rig.CreateAsync();
        await rig.PartyAsync(Host, Guest, Stranger, Fourth);
        rig.Presence.Left($"c-{Fourth}");
        var whole = new List<string> { $"{Host}-2", $"{Host}-1", $"{Host}-3" };
        var room = Good(await rig.OpenAsync(rig.Fight() with { HeroIds = whole }));
        Assert.Equal((1, 2), (room.GuestHeroes, room.Seats[0].Heroes.Count));                    // 2 + 1 + 1: the one who is away is not counted
        Assert.Equal(whole.Take(2), room.Seats[0].Heroes.Select(h => h.Id));                      // in the leader's own order

        Good(await rig.Ask(c => c.LeaveAsync(rig.Realm, room.Id, Stranger)));                     // NOT THIS TIME: 2 + 2
        Good(await rig.JoinAsync(room.Id));
        room = Good(await rig.Ask(c => c.ReadyAsync(rig.Realm, room.Id, Guest, rig.Ready(room))));
        Assert.Equal((2, 2, 2), (room.GuestHeroes, room.Seats[0].Heroes.Count, room.Seats[1].Heroes.Count));

        // Someone comes after all: the ready guest brings the first they picked, and stays ready.
        room = Good(await rig.JoinAsync(room.Id, Stranger));
        Assert.Equal(new[] { $"{Guest}-1" }, room.Seats[1].Heroes.Select(h => h.Id));
        Assert.True(room.Seats[1].Ready);
        Refused(await rig.Ask(c => c.ReadyAsync(rig.Realm, room.Id, Stranger, rig.Ready(room, Stranger))), "has changed");   // two, as they read it before
        room = Good(await rig.Ask(c => c.PickAsync(rig.Realm, room.Id, Stranger, new CoopPickRequest(rig.Companies[Stranger], Rig.HeroesOf(Stranger)))));
        Assert.Equal((2, 1, 1), (room.Seats[0].Heroes.Count, room.Seats[1].Heroes.Count, room.Seats[2].Heroes.Count));

        // START WITHOUT them: what they would have brought is the leader's, 3 + 1.
        Good(await rig.StartAsync(room, Stranger));
        var runs = await rig.RunsAsync();
        Assert.Equal(whole, MarchingArmy.ReadIds(runs.Single(r => r.UserId == Host).FighterIdsJson));
        Assert.Equal(new[] { $"{Guest}-1" }, MarchingArmy.ReadIds(runs.Single(r => r.UserId == Guest).FighterIdsJson));
        Assert.All(runs, r => Assert.Equal((2, 4), (r.CoopPlayers, r.CoopHeroes)));
        var guest = Good(await rig.Ask(c => c.RunAsync(rig.Realm, room.Id, Guest)));
        Assert.Equal(3, guest.Partners.Single().Heroes.Count);
        var host = Good(await rig.Ask(c => c.RunAsync(rig.Realm, room.Id, Host)));
        Assert.Equal((host.Pay!.Gold, true), (guest.Pay!.Gold, host.Pay.Experience > 2 * guest.Pay.Experience));   // gold by player, XP by hero
    }

    [PostgresTheory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task MorePlayers_EachPaidTheirShare_AddingUpToOneRun(int players)
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        string cave = await rig.SiteForHostAsync();
        var (room, sides) = await rig.FightOfAsync(rig.Fight(CoopRules.Kinds.Site, cave), Players.Skip(1).Take(players - 1).ToArray());
        PvePayDto alone;
        await using (var db = rig.Db()) alone = (await rig.Pve(db).PayOfAsync(rig.Realm, cave, null, null, null, null, null, siteLevel: sides[Host].FightLevel))!;

        Assert.Equal(Enumerable.Range(0, players), sides.Values.Select(s => s.Seat));
        Assert.All(sides.Values, s => Assert.Equal(Enumerable.Range(0, players).Where(n => n != s.Seat), s.Partners.Select(p => p.Seat)));
        Assert.All(sides.Values, s => Assert.Equal(4, s.Partners.Sum(p => p.Heroes.Count) + SocialPartyRules.HeroesFor(players, s.Seat)));
        Good(await rig.ResultAsync(room, sides[Host].FightId, true));
        long gold = 0, experience = 0;
        foreach (var (id, side) in sides)
        {
            var (outcome, paid) = await rig.ClaimAsync(id, side.RunId);
            Assert.True(outcome.Succeeded, outcome.Message);
            Assert.Equal((side.Pay!.Experience, side.Pay.Gold), (paid!.Experience, paid.Gold));
            gold += paid.Gold;
            experience += paid.Experience;
        }
        Assert.InRange(gold, alone.Gold - players, alone.Gold);
        Assert.InRange(experience, alone.Experience - players, alone.Experience);
    }

    /// <summary>Leaving, or a fight that never ran, and going in again with more or fewer players: the same pieces, the same draws.</summary>
    [PostgresTheory]
    [InlineData(CoopRules.Kinds.Delve)]
    [InlineData(CoopRules.Kinds.Site)]
    [InlineData(CoopRules.Kinds.Gate)]
    [InlineData(CoopRules.Kinds.Road)]
    [InlineData(CoopRules.Kinds.Horde)]
    [InlineData(CoopRules.Kinds.Marches)]
    [InlineData(CoopRules.Kinds.Rift)]
    public async Task GoingInAgain_WithAnotherNumberOfPlayers_NeverRollsAgain(string kind)
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        var fight = kind == CoopRules.Kinds.Delve ? rig.Fight() : rig.Fight(kind, kind switch
        {
            CoopRules.Kinds.Site => await rig.SiteForHostAsync(),
            CoopRules.Kinds.Gate => await rig.GateForHostAsync(),
            CoopRules.Kinds.Road => await rig.RoadForHostAsync(),
            CoopRules.Kinds.Marches => await rig.MarchesForHostAsync(),
            CoopRules.Kinds.Horde => (await rig.LairForHostAsync()).Target,
            _ => await rig.RiftForHostAsync(),
        });
        // Quitting a road fight is a loss, which eases the next: a fight of another strength. One nobody reached is none.
        async Task<Dictionary<string, List<RunDrop>>> PlansAsync(params string[] guests)
        {
            var (room, sides) = await rig.FightOfAsync(fight, guests);
            var runs = await rig.RunsAsync();
            var plans = sides.ToDictionary(s => s.Key, s => WorldPveService.DropsOf(runs.Single(r => r.Id == s.Value.RunId))!);
            foreach (var (id, side) in sides)
                Assert.Equal(plans[id].Where(d => d.Empower == 0 && d.Draw < 1.0 / sides.Count).Select(Of), side.Drops!.Select(Of));
            foreach (var id in guests.Append(Host)) Good(await rig.Ask(c => c.LeaveAsync(rig.Realm, room, id)));
            rig.Rooms = new CoopRooms();
            return plans;
        }
        static (int, string?, string?) Of(RunDrop d) => (d.Kill, d.Material, d.Item?.Id);

        var two = await PlansAsync(Guest);
        var four = await PlansAsync(Guest, Stranger, Fourth);
        // A roll may be empty (about 1 Marches roll in 2,700), so that is not asked: AnEmptyRoll_IsKept_AndNeverRolledAgain has that case.
        foreach (var id in new[] { Host, Guest })
            Assert.Equal(two[id].Select(d => (Of(d), d.Draw)), four[id].Select(d => (Of(d), d.Draw)));
    }

    /// <summary>A fight that rolled nothing keeps that too: taken for "not rolled yet", going in again would be a free reroll. (A rift always drops something.)</summary>
    [PostgresTheory]
    [InlineData(CoopRules.Kinds.Delve)]
    [InlineData(CoopRules.Kinds.Site)]
    [InlineData(CoopRules.Kinds.Marches)]
    public async Task AnEmptyRoll_IsKept_AndNeverRolledAgain(string kind)
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        var fight = kind == CoopRules.Kinds.Delve ? rig.Fight() : rig.Fight(kind, kind switch
        {
            CoopRules.Kinds.Site => await rig.SiteForHostAsync(),
            _ => await rig.MarchesForHostAsync(),
        });
        var (room, _) = await rig.FightOfAsync(fight, Guest);
        await using (var db = rig.Db())
        {
            foreach (var run in await db.PveRuns.ToListAsync()) WorldPveService.StoreDrops(run, new List<RunDrop>());
            await db.SaveChangesAsync();
        }
        foreach (var id in new[] { Guest, Host }) Good(await rig.Ask(c => c.LeaveAsync(rig.Realm, room, id)));
        rig.Rooms = new CoopRooms();

        var (_, sides) = await rig.FightOfAsync(fight, Guest);
        var runs = await rig.RunsAsync();

        foreach (var side in sides.Values) Assert.Empty(WorldPveService.DropsOf(runs.Single(r => r.Id == side.RunId))!);
    }

    /// <summary>The realm's goal counts a party's kills once, whatever the fight; each player's own share of the day grows by theirs.</summary>
    [PostgresTheory]
    [InlineData(CoopRules.Kinds.Delve)]
    [InlineData(CoopRules.Kinds.Site)]
    [InlineData(CoopRules.Kinds.Cache)]
    [InlineData(CoopRules.Kinds.Rift)]
    [InlineData(CoopRules.Kinds.Horde)]
    [InlineData(CoopRules.Kinds.Marches)]
    [InlineData(CoopRules.Kinds.Bounty)]
    [InlineData(CoopRules.Kinds.Gate)]
    [InlineData(CoopRules.Kinds.Road)]
    [InlineData(CoopRules.Kinds.Sovereign)]
    public async Task APartysKills_CountOnceForTheRealm_AndForEachOfThemsShare(string kind)
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        await rig.CountGoalsAsync();
        var fight = kind == CoopRules.Kinds.Delve ? rig.Fight() : rig.Fight(kind, kind switch
        {
            CoopRules.Kinds.Site => await rig.SiteForHostAsync(),
            CoopRules.Kinds.Cache => await rig.CacheForHostAsync(),
            CoopRules.Kinds.Gate => await rig.GateForHostAsync(),
            CoopRules.Kinds.Road => await rig.RoadForHostAsync(),
            CoopRules.Kinds.Marches => await rig.MarchesForHostAsync(),
            CoopRules.Kinds.Bounty => await rig.BountyForHostAsync(),
            CoopRules.Kinds.Sovereign => await rig.SovereignForHostAsync(),
            CoopRules.Kinds.Horde => (await rig.LairForHostAsync()).Target,
            _ => await rig.RiftForHostAsync(),
        });
        var (room, sides) = await rig.FightOfAsync(fight, Guest);
        Good(await rig.ResultAsync(room, sides[Host].FightId, true));
        foreach (var id in new[] { Guest, Host })
        {
            var outcome = (await rig.ClaimAsync(id, sides[id].RunId, new() { ["Goblin"] = 1 })).Outcome;
            Assert.True(outcome.Succeeded, outcome.Message);
        }

        await using var db = rig.Db();
        Assert.Equal(1, (await db.RealmGoals.SingleAsync()).Count);
        Assert.Equal(new[] { (Guest, 1), (Host, 1) }, (await db.RealmGoalShares.ToListAsync()).Select(s => (s.UserId, s.Count)).OrderBy(s => s.UserId, StringComparer.Ordinal));
    }

    /// <summary>
    /// A road place's plan is kept on the leader's record. One settled alone, or before draws were stored, gets its draws once: else each try
    /// together would draw again which pieces the share holds.
    /// </summary>
    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARoadPlanSettledAlone_IsDrawnOnce_ForEveryTryTogether(bool fromBefore)
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        string target = await rig.RoadForHostAsync();
        await using (var db = rig.Db())
        {
            var (outcome, runId, _) = await rig.Pve(db).BeginRoadAsync(rig.Realm, Host, new PveBeginRequest(target, SharedContract.Version, PartyId: rig.Companies[Host]));
            Assert.True(outcome.Succeeded, outcome.Message);
            db.PveRuns.Remove(await db.PveRuns.SingleAsync(r => r.Id == runId));
            if (fromBefore)
                foreach (var region in await db.RiftbornRegions.Where(r => r.DropsJson != null).ToListAsync())
                    region.DropsJson = System.Text.RegularExpressions.Regex.Replace(region.DropsJson!, ",?\"draw\":[0-9.eE+-]+", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            await db.SaveChangesAsync();
        }
        async Task<List<double?>> TryAsync()
        {
            var (room, sides) = await rig.FightOfAsync(rig.Fight(CoopRules.Kinds.Road, target), Guest);
            var plan = WorldPveService.DropsOf((await rig.RunsAsync()).Single(r => r.Id == sides[Host].RunId))!;
            foreach (var id in new[] { Guest, Host }) Good(await rig.Ask(c => c.LeaveAsync(rig.Realm, room, id)));
            rig.Rooms = new CoopRooms();
            return plan.Select(d => d.Draw).ToList();
        }
        var first = await TryAsync();
        Assert.NotEmpty(first);
        Assert.Equal(first, await TryAsync());
    }

    [PostgresFact]
    public async Task ARunFromBeforePartySizes_IsPaidAsAPair_AndItsHalvedPlanIsNotCarried()
    {
        await using var scratch = await ScratchPostgres.CreateAsync();
        var rig = await Rig.CreateAsync(scratch.Context);
        string cave = await rig.SiteForHostAsync();
        var (room, host, guest) = await rig.FightAtAsync(CoopRules.Kinds.Site, cave);
        await using (var db = rig.Db())
        {
            foreach (var run in await db.PveRuns.ToListAsync())
            {
                run.CoopPlayers = run.CoopHeroes = null;
                run.DropsJson = """[{"kill":1,"material":"Old Iron","quantity":1}]""";   // already cut to its half: no draws
            }
            await db.SaveChangesAsync();
        }
        Good(await rig.ResultAsync(room, host.FightId, true));
        var (_, paid) = await rig.ClaimAsync(Guest, guest.RunId);
        Assert.Equal((guest.Pay!.Experience, guest.Pay.Gold), (paid!.Experience, paid.Gold));
        Assert.Equal("Old Iron", Assert.Single(paid.Materials!).MaterialName);

        await using (var db = rig.Db())
        {
            foreach (var run in await db.PveRuns.ToListAsync()) run.CoopOutcome = CoopOutcome.Lost;
            await db.SaveChangesAsync();
        }
        var (_, _, again) = await rig.FightAtAsync(CoopRules.Kinds.Site, cave);
        Assert.DoesNotContain("Old Iron", (await rig.RunsAsync()).Single(r => r.Id == again.RunId).DropsJson);
    }

    [Fact]
    public async Task ABounty_IsSplitByPlayer_HoweverManyHunt()
    {
        var rig = await Rig.CreateAsync();
        string target = await rig.BountyForHostAsync();
        var (room, sides) = await rig.FightOfAsync(rig.Fight(CoopRules.Kinds.Bounty, target), Guest, Stranger, Fourth);
        Good(await rig.ResultAsync(room, sides[Host].FightId, true));
        long paid = 0;
        foreach (var (id, side) in sides) paid += (await rig.ClaimAsync(id, side.RunId)).Response!.Gold;
        Assert.InRange(paid, sides[Host].Bounty!.Gold - 3, sides[Host].Bounty!.Gold);
    }

    [Fact]
    public async Task ABountyAnotherHunterHadFirst_LeavesTheConsolation_ForEveryoneToSplit()
    {
        var rig = await Rig.CreateAsync();
        string target = await rig.BountyForHostAsync();
        var (room, sides) = await rig.FightOfAsync(rig.Fight(CoopRules.Kinds.Bounty, target), Guest, Stranger);
        Good(await rig.ResultAsync(room, sides[Host].FightId, true));
        await using (var db = rig.Db())
        {
            BountyRules.TryParseSiteId(target, out long slot);
            int season = (await db.GameInstances.SingleAsync(g => g.Id == rig.Realm)).SeasonNumber;
            Assert.True(await new BountyService(db, new FakeGameContent(), NullLogger<BountyService>.Instance)
                .TryClaimAsync(rig.Realm, season, slot, Fourth, sides[Host].Bounty!.RegionId));
        }
        long each = CoopRules.GoldFor(BountyRules.Consolation(sides[Host].Bounty!.Gold), 3);
        foreach (var (id, side) in sides) Assert.Equal(each, (await rig.ClaimAsync(id, side.RunId)).Response!.Gold);
    }

    /// <summary>A guest lost before the others were on the relay: the word was sent to nobody, and the host would wait for them for good.</summary>
    [Fact]
    public async Task WhoWentBeforeALineWasUp_IsToldAsItComesUp()
    {
        var rig = await Rig.CreateAsync();
        var (room, sides) = await rig.FightOfAsync(rig.Fight(), Guest, Stranger);
        Good(await rig.Ask(c => c.LeaveAsync(rig.Realm, room, Guest)));
        var (app, url) = await RelayAsync(rig);
        await using var _ = app;
        using var h = await ConnectAsync(url, Host, sides[Host].Ticket);
        using var s = await ConnectAsync(url, Stranger, sides[Stranger].Ticket);
        Assert.Equal(new byte[] { CoopRelay.PartnerGone, 1 }, await HearAsync(h));
        Assert.Equal(new byte[] { CoopRelay.PartnerGone, 1 }, await HearAsync(s));
    }

    [Fact]
    public async Task OneOfFourGoes_TheOthersHearWho_AndFightOn_AndTheHostsGoingEndsItForAll()
    {
        var rig = await Rig.CreateAsync();
        var (room, sides) = await rig.FightOfAsync(rig.Fight(), Guest, Stranger, Fourth);
        Assert.Equal((4, 5, 5, 5), (await rig.GlimmerOf(Host), await rig.GlimmerOf(Guest), await rig.GlimmerOf(Stranger), await rig.GlimmerOf(Fourth)));
        rig.Hub.Sent.Clear();
        Good(await rig.Ask(c => c.LeaveAsync(rig.Realm, room, Stranger)));
        foreach (var id in new[] { Host, Guest, Fourth })
        {
            var word = (CoopEndedNotification)rig.Hub.Sent.Single(s => s.Group == id && s.Method == "CoopEnded").Args[0]!;
            Assert.Equal(("partnerLeft", Rig.NameOf(Stranger)), (word.Outcome, word.Who));
        }
        Assert.Equal("youLeft", rig.LastOutcomeFor(Stranger));

        await rig.DropAsync(Host);
        Assert.Equal(("dropped", "hostGone", "hostGone", "youLeft"),
            (rig.LastOutcomeFor(Host), rig.LastOutcomeFor(Guest), rig.LastOutcomeFor(Fourth), rig.LastOutcomeFor(Stranger)));
        Assert.All(await rig.RunsAsync(), r => Assert.NotNull(r.ClaimedAt));
        Assert.Empty(rig.Rooms.All);
    }

    [Fact]
    public async Task TheRelay_CarriesTheHostsWordToAllOrOne_AndAGuestsToTheHostOnly()
    {
        var rig = await Rig.CreateAsync();
        var (_, sides) = await rig.FightOfAsync(rig.Fight(), Guest, Stranger);
        var (app, url) = await RelayAsync(rig);
        await using var _ = app;
        using var h = await ConnectAsync(url, Host, sides[Host].Ticket);
        using var one = await ConnectAsync(url, Guest, sides[Guest].Ticket);
        using var two = await ConnectAsync(url, Stranger, sides[Stranger].Ticket);

        await SayAsync(h, 1, 2, 7);                       // for seat 2 alone
        await SayAsync(h, 1, CoopRelay.Everyone, 8);
        Assert.Equal(new byte[] { 1, 0, 8 }, await HearAsync(one));
        Assert.Equal(new byte[] { 1, 0, 7 }, await HearAsync(two));
        Assert.Equal(new byte[] { 1, 0, 8 }, await HearAsync(two));

        await SayAsync(two, 1, 1, 9);                     // a guest can't reach another, nor say it is somebody else
        Assert.Equal(new byte[] { 1, 2, 9 }, await HearAsync(h));
        two.Abort();
        Assert.Equal(new byte[] { CoopRelay.PartnerGone, 2 }, await HearAsync(h));
        Assert.Equal(new byte[] { CoopRelay.PartnerGone, 2 }, await HearAsync(one));
    }
}
