using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>What comes into a region as trouble (bases §4.1).</summary>
    public enum TroubleKind
    {
        Raiders = 0,
        Beast = 1,
        Bandits = 2,
        Folk = 3
    }

    /// <summary>
    /// A trouble in a region, as the map carries it for everyone to see (bases §8). It comes in by a road and marches on something built
    /// (<see cref="Target"/>). At <see cref="SettlesAtUtcTicks"/> it is weighed against what stands there (<see cref="TroubleStrikes"/>), and if it
    /// gets through it has settled in its place from then. Settled is never stored: it is worked out from the time.
    /// </summary>
    public sealed class TroubleStanding
    {
        /// <summary>The region's arrival number: unique in the region for the season's land.</summary>
        public int Id;
        public TroubleKind Kind;
        public int Level;
        public int Tier;
        /// <summary>The place it settles in.</summary>
        public string SiteId;
        /// <summary>When its march ends, <see cref="TroubleRules.MarchTime"/> after it came in by the road, unless a fight holds it.</summary>
        public long ArrivesAtUtcTicks;

        /// <summary>What it marches on, and for a work or a hall which one and where (its build square).</summary>
        public TroubleTarget Target;
        public int TargetId;
        public BuildKind TargetKind;
        public int TargetX, TargetY;

        /// <summary>
        /// Its owner went out to meet it and holds it until then (<see cref="TroubleRoad"/>); 0 when they never did. Moved to the moment the fight
        /// is lost or given up, never cleared: they may meet it once.
        /// </summary>
        public long MetUntilUtcTicks;

        /// <summary>The company that guards the land is fighting it until then: it is judged only after.</summary>
        public long GuardUntilUtcTicks;

        /// <summary>It has been weighed against what is built: it stands in its place.</summary>
        public bool Judged;

        /// <summary>The faction that sent it (bases B11b); None for trouble of the land's own.</summary>
        public FactionId Faction;

        /// <summary>
        /// The side it comes from (0-5, <see cref="HexCoord.Direction"/>), kept since borders move under it; -1 when no border of theirs is meant.
        /// Only read with a <see cref="Faction"/>.
        /// </summary>
        public int From = -1;

        /// <summary>Its share of a raid's strength: less than 1 for a warband that rode on.</summary>
        public double Share = 1;

        /// <summary>What the faction marched with, for what losing it costs them. The server's own: never on the map.</summary>
        public double March;

        /// <summary>The Grimjaw have ridden on from it, or may not.</summary>
        public bool RodeOn;

        /// <summary>When it gets there, or got there: the march's end, or the end of the fight that held it longer.</summary>
        public long SettlesAtUtcTicks => Math.Max(ArrivesAtUtcTicks, Math.Max(MetUntilUtcTicks, GuardUntilUtcTicks));

        public bool HasSettled(DateTime now) => SettlesAtUtcTicks <= now.Ticks;

        /// <summary>Whether its owner is fighting it on the road then.</summary>
        public bool IsHeldByPlayer(DateTime at) => !Judged && at.Ticks < MetUntilUtcTicks;
        public DateTime CameAt => new DateTime(ArrivesAtUtcTicks, DateTimeKind.Utc) - TroubleRules.MarchTime;
    }

    /// <summary>A region's unrest at one moment; from there it is worked out from the troubles standing (<see cref="TroubleRules.UnrestAt"/>).</summary>
    public sealed class UnrestAnchor
    {
        public double Value;
        public long AtUtcTicks;
    }

    /// <summary>A faction's raid on its way into a region (bases B11b): it comes in at once, as trouble.</summary>
    public sealed class RaidOrder
    {
        public FactionId Faction;
        public int From = -1;
        public double Share = 1;
        public double March;
    }

    /// <summary>
    /// One region's tending as the server keeps it (the <c>RegionTending</c> row): what is on its way, progress towards the next, and
    /// the unrest so far. <see cref="TroubleRules.Settle"/> moves it on; nothing ticks.
    /// </summary>
    public sealed class TendingState
    {
        /// <summary>0 to 1: at 1 a trouble is due.</summary>
        public double Progress;
        /// <summary>When the due trouble became due and could not come (the kingdom's limit, a full region, no free place); 0 when none.</summary>
        public long DueSinceUtcTicks;
        /// <summary>The moment <see cref="Progress"/> was worked out to.</summary>
        public long SettledToUtcTicks;
        /// <summary>How many have come into the region this season: the roll's counter and the next trouble's id.</summary>
        public int Arrivals;
        public List<TroubleStanding> Troubles = new List<TroubleStanding>();
        public UnrestAnchor Unrest = new UnrestAnchor();

        /// <summary>
        /// A faction's raid that comes in at the next settle, in place of the land's own next trouble: the kingdom's hour doesn't hold it up, but counts
        /// it. With no room in the region it never comes.
        /// </summary>
        public RaidOrder Raid;
    }

    /// <summary>One region of a kingdom, given to <see cref="TroubleRules.Settle"/>.</summary>
    public sealed class TendedRegion
    {
        public WorldRegionData Region;
        public RegionLayout Layout;
        public TendingState State;
        /// <summary>Places the owner holds otherwise: their hunts (offered or open) and places they have just cleared.</summary>
        public ICollection<string> InUse;

        /// <summary>What is built there, the very pieces the server keeps: a strike breaks them. None: bare land.</summary>
        public List<BuiltPiece> Pieces = new List<BuiltPiece>();
    }

    /// <summary>
    /// Trouble (bases B3c, docs/design/bases.md §4.1, §4.4, §8; D18, D27). In each region a player holds, cleansed and in a bases realm,
    /// trouble comes about once an hour while they are online and once every two hours away, never more than <see cref="MostInRegion"/>
    /// at once, and at most <see cref="KingdomPerHour"/> an hour across their land (<see cref="KingdomPerHourAway"/> away). It comes in by a
    /// road and settles in one of the region's places, which then stands open to the owner alone until they clear it. While it stands,
    /// unrest rises; with none standing it drains. The server replays it all lazily with <see cref="Settle"/>.
    /// What happens when it gets there is <see cref="TroubleStrikes"/>. Full unrest gathers a horde (<see cref="HordeReturnRules"/>).
    /// </summary>
    public static class TroubleRules
    {
        /// <summary>Progress a hour towards the next trouble, online and away.</summary>
        public const double RatePerHourOnline = 1.0;
        public const double RatePerHourAway = 0.5;

        /// <summary>Seen within this long counts as online.</summary>
        public static readonly TimeSpan OnlineFor = TimeSpan.FromMinutes(5);

        /// <summary>Most trouble standing in a region at once, on its way or settled.</summary>
        public const int MostInRegion = 3;

        /// <summary>Most arrivals in an hour across a kingdom (D27): server settings, these are the defaults.</summary>
        public const int KingdomPerHour = 3;
        public const int KingdomPerHourAway = 2;
        public static readonly TimeSpan CapWindow = TimeSpan.FromHours(1);

        /// <summary>How long it takes to come in by the road to its place.</summary>
        public static readonly TimeSpan MarchTime = TimeSpan.FromMinutes(20);

        /// <summary>The longest stretch one settle replays (§8: one shared limit of 48 h).</summary>
        public static readonly TimeSpan MostReplayed = TimeSpan.FromHours(48);

        /// <summary>Unrest, 0 to <see cref="Full"/>: a hour per settled trouble standing, and drained a hour with none (§4.4: three left
        /// standing fill it in about two days) *(tune)*.</summary>
        public const double Full = 100;
        public const double RisePerHour = 0.75;
        public const double DrainPerHour = 2;

        /// <summary>
        /// What clearing a trouble that had settled takes off at once (bases B8b) *(tune)*: draining alone, full unrest could not fall by half in the
        /// eight hours a horde gathers.
        /// </summary>
        public const double ClearDrops = 20;

        /// <summary>Whether trouble comes to this region for its holder: a bases region held by a player, inhabitable, cleansed.</summary>
        public static bool IsTended(WorldRegionData region, RegionLayout layout) =>
            region != null && WorldRuleSets.IsBases(region) && WorldRuleSets.IsInhabitable(region)
            && region.Ownership == LocationOwnership.Player && !string.IsNullOrEmpty(region.OwnerUserId)
            && !HordeRules.IsOverrun(region) && layout != null && HordeRules.StandingVillage(region, layout) != null;

        /// <summary>
        /// The moment trouble may first be counted from in this region: its claim or its reclaiming, whichever is later. Before it the
        /// land was not this holder's, or not clear.
        /// </summary>
        public static long TendedSinceTicks(WorldRegionData region) =>
            Math.Max(region?.ClaimedAtUtcTicks ?? 0, region?.Horde?.ReclaimedAtUtcTicks ?? 0);

        /// <summary>A settled trouble standing on a place, or null.</summary>
        public static TroubleStanding SettledAt(WorldRegionData region, string siteId, DateTime now) =>
            region?.Troubles?.FirstOrDefault(t => t.SiteId == siteId && t.HasSettled(now));

        /// <summary>Every place trouble holds in a region, on its way or settled: no hunt is given one (§8).</summary>
        public static IEnumerable<string> PlacesHeld(WorldRegionData region) =>
            region?.Troubles?.Select(t => t.SiteId) ?? Enumerable.Empty<string>();

        // -----------------------------------------------------------------
        // Unrest
        // -----------------------------------------------------------------

        /// <summary>A region's unrest at <paramref name="now"/>, from its anchor and the troubles standing, piecewise. Nothing ticks.</summary>
        public static double UnrestAt(UnrestAnchor anchor, IEnumerable<TroubleStanding> troubles, DateTime now)
        {
            double value = anchor?.Value ?? 0;
            long from = anchor?.AtUtcTicks ?? now.Ticks;
            if (now.Ticks <= from) return Clamp(value);
            var settles = (troubles ?? Enumerable.Empty<TroubleStanding>()).Select(t => t.SettlesAtUtcTicks).OrderBy(t => t).ToList();
            long at = from;
            int standing = settles.Count(t => t <= at);
            foreach (var next in settles.Where(t => t > at && t < now.Ticks).Concat(new[] { now.Ticks }))
            {
                value = Step(value, standing, TimeSpan.FromTicks(next - at).TotalHours);
                at = next;
                standing++;
            }
            return Clamp(value);
        }

        /// <summary>The same for a region off the map.</summary>
        public static double UnrestAt(WorldRegionData region, DateTime now) => UnrestAt(region?.Unrest, region?.Troubles, now);

        /// <summary>Whether unrest is climbing: any trouble settled and standing.</summary>
        public static bool IsRising(WorldRegionData region, DateTime now) => region?.Troubles?.Any(t => t.HasSettled(now)) == true;

        private static double Step(double value, int standing, double hours) =>
            standing > 0 ? Clamp(value + (standing * RisePerHour * hours)) : Clamp(value - (DrainPerHour * hours));

        private static double Clamp(double value) => Math.Max(0, Math.Min(Full, value));

        /// <summary>Takes a region's unrest to <paramref name="at"/> before a trouble is taken away, so the change counts from then.</summary>
        public static void AnchorAt(TendingState state, DateTime at)
        {
            // Never moved back: the hours since would count twice.
            if (state.Unrest != null && state.Unrest.AtUtcTicks >= at.Ticks) return;
            state.Unrest = new UnrestAnchor { Value = UnrestAt(state.Unrest, state.Troubles, at), AtUtcTicks = at.Ticks };
        }

        /// <summary>
        /// Clears a trouble from a region's state (it was beaten): unrest is anchored first, and drops when it had settled, by
        /// <paramref name="drop"/> (<see cref="StewardBonusRules.UnrestDrop"/>) or <see cref="ClearDrops"/>.
        /// By <see cref="TroubleStanding.Judged"/>, not the time: one killed at the walls, or on the road as its march ends, never settled.
        /// </summary>
        public static bool Clear(TendingState state, int troubleId, DateTime at, double drop = ClearDrops)
        {
            var trouble = state.Troubles.FirstOrDefault(t => t.Id == troubleId);
            if (trouble == null) return false;
            AnchorAt(state, at);
            // A new anchor, never the old one changed: the map's copy may be that very object.
            if (trouble.Judged) state.Unrest = new UnrestAnchor { Value = Clamp(state.Unrest.Value - drop), AtUtcTicks = state.Unrest.AtUtcTicks };
            state.Troubles.Remove(trouble);
            return true;
        }

        /// <summary>The land is no longer tended (lost, overrun): nothing stands, nothing is due, unrest is gone.</summary>
        public static void Reset(TendingState state, DateTime at)
        {
            state.Troubles.Clear();
            state.Raid = null;
            state.Progress = 0;
            state.DueSinceUtcTicks = 0;
            state.SettledToUtcTicks = at.Ticks;
            state.Unrest = new UnrestAnchor { Value = 0, AtUtcTicks = at.Ticks };
        }

        // -----------------------------------------------------------------
        // Settling a kingdom
        // -----------------------------------------------------------------

        /// <summary>
        /// Replays a kingdom's trouble from where each region was left to <paramref name="now"/>, in order of time: progress at the
        /// online rate from <paramref name="onlineFrom"/> to <paramref name="onlineUntil"/> and the away rate otherwise, arrivals within the kingdom's hourly limit (oldest due
        /// first, then region id), the region's limit and a free place. <paramref name="kingdomArrivals"/> is the last hour's arrival
        /// times across the kingdom and is updated. Returns the troubles that came. Regions not tended are reset. Pure: the same state
        /// replayed again gives the same result.
        /// </summary>
        public static List<(TendedRegion Region, TroubleStanding Trouble)> Settle(string realmId, IList<TendedRegion> regions,
            List<long> kingdomArrivals, DateTime onlineFrom, DateTime onlineUntil, DateTime now,
            int capOnline = KingdomPerHour, int capAway = KingdomPerHourAway)
        {
            var timeline = new TroubleTimeline(realmId, regions, kingdomArrivals, onlineFrom, onlineUntil, now, capOnline, capAway);
            var came = new List<(TendedRegion, TroubleStanding)>();
            while (timeline.Advance(now) is { } moment)
                if (moment.Strike == null) came.Add((moment.Region, moment.Trouble));
            return came;
        }

        /// <summary>The one stretch the owner is counted online in a replay; every other moment is away.</summary>
        internal readonly struct Online
        {
            public readonly DateTime From, Until;
            public Online(DateTime from, DateTime until) { From = from; Until = until > from ? until : from; }
            public bool Contains(DateTime at) => at >= From && at < Until;

            /// <summary>From <paramref name="at"/> on, the stretches at one rate: (end, rate), the last one open.</summary>
            public IEnumerable<(DateTime End, double Rate)> Stretches(DateTime at)
            {
                if (at < From) yield return (From, RatePerHourAway);
                if (at < Until) yield return (Until, RatePerHourOnline);
                yield return (DateTime.MaxValue, RatePerHourAway);
            }
        }

        /// <summary>When a region's next trouble is due: at once if it is waiting, else when its progress reaches 1.</summary>
        internal static long DueAt(TendingState state, Online online)
        {
            var at = new DateTime(state.SettledToUtcTicks, DateTimeKind.Utc);
            if (state.Progress >= 1) return at.Ticks;
            double left = 1 - state.Progress;
            foreach (var (end, rate) in online.Stretches(at))
            {
                double hours = end == DateTime.MaxValue ? double.MaxValue : (end - at).TotalHours;
                if (hours * rate >= left) return (at + TimeSpan.FromHours(left / rate)).Ticks;
                left -= hours * rate;
                at = end;
            }
            return long.MaxValue;
        }

        /// <summary>Progress gained from <paramref name="from"/> to <paramref name="to"/>.</summary>
        internal static double Gained(DateTime from, DateTime to, Online online)
        {
            double gained = 0;
            var at = from;
            foreach (var (end, rate) in online.Stretches(from))
            {
                if (at >= to) break;
                var stop = end < to ? end : to;
                gained += (stop - at).TotalHours * rate;
                at = stop;
            }
            return gained;
        }

        /// <summary>
        /// The moment a kingdom's region next needs settling, taken at the online rate (so never late): the sweep reads it. Waiting
        /// trouble is looked at again in a few minutes, and one on the march is judged as it gets there.
        /// </summary>
        public static DateTime NextAt(TendingState state, DateTime now)
        {
            var from = new DateTime(Math.Max(state.SettledToUtcTicks, 0), DateTimeKind.Utc);
            var next = state.Progress >= 1 || state.DueSinceUtcTicks != 0 ? now + TimeSpan.FromMinutes(5)
                : from + TimeSpan.FromHours((1 - state.Progress) / RatePerHourOnline);
            foreach (var t in state.Troubles.Where(t => !t.Judged && t.SettlesAtUtcTicks < next.Ticks)) next = new DateTime(t.SettlesAtUtcTicks, DateTimeKind.Utc);
            return next;
        }

        /// <summary>
        /// The trouble that comes to a region at <paramref name="at"/>, or null when it is full or no place is free. Seeded by the realm,
        /// the region and its seed, and the arrival number, so a replay never rolls differently.
        /// </summary>
        public static TroubleStanding Roll(string realmId, TendedRegion tended, DateTime at)
        {
            var state = tended.State;
            if (state.Troubles.Count >= MostInRegion) return null;
            var taken = new HashSet<string>(tended.InUse ?? new List<string>(), StringComparer.Ordinal);
            foreach (var t in state.Troubles) taken.Add(t.SiteId);
            var places = HuntRules.Places(tended.Region, tended.Layout)
                .Where(s => !taken.Contains(s.SiteId)).OrderBy(s => s.SiteId, StringComparer.Ordinal).ToList();
            if (places.Count == 0) return null;

            var random = DeterministicRandom.ForSubject(
                Naming.Hash("trouble:" + realmId),
                Naming.Hash(tended.Region.RegionId + ":" + tended.Region.Seed + ":" + state.Arrivals));
            var place = places[random.Next(places.Count)];
            var kind = (TroubleKind)random.Next(4);
            var trouble = new TroubleStanding
            {
                Id = state.Arrivals + 1,
                Kind = kind,
                Level = Math.Max(1, place.Level),
                Tier = place.Tier,
                SiteId = place.SiteId,
                ArrivesAtUtcTicks = (at + MarchTime).Ticks
            };
            if (state.Raid is RaidOrder raid)
            {
                trouble.Kind = TroubleKind.Raiders;
                trouble.Faction = raid.Faction;
                trouble.From = raid.From;
                trouble.Share = raid.Share;
                trouble.March = raid.March;
                // One that rode on goes no further, and is easier met by those who fight it.
                trouble.RodeOn = raid.Share < 1;
                trouble.Level = Math.Max(1, (int)Math.Round(trouble.Level * (1 + raid.Share) / 2, MidpointRounding.AwayFromZero));
            }
            return trouble;
        }

        /// <summary>Its name in a sentence: "raiders", "a beast".</summary>
        public static string Words(TroubleKind kind) =>
            kind == TroubleKind.Beast ? "a beast" : kind == TroubleKind.Bandits ? "bandits" : kind == TroubleKind.Folk ? "angry folk" : "raiders";
    }
}
