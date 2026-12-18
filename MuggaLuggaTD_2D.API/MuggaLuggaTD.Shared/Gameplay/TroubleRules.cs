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
    /// A trouble in a region, as the map carries it for everyone to see (bases §8). It comes in by a road and reaches its place at
    /// <see cref="ArrivesAtUtcTicks"/>; from then it has settled there. Settled is never stored: it is worked out from the time.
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
        /// <summary>When it reaches its place, <see cref="TroubleRules.MarchTime"/> after it came in by the road.</summary>
        public long ArrivesAtUtcTicks;

        public bool HasSettled(DateTime now) => ArrivesAtUtcTicks <= now.Ticks;
        public DateTime CameAt => new DateTime(ArrivesAtUtcTicks, DateTimeKind.Utc) - TroubleRules.MarchTime;
    }

    /// <summary>A region's unrest at one moment; from there it is worked out from the troubles standing (<see cref="TroubleRules.UnrestAt"/>).</summary>
    public sealed class UnrestAnchor
    {
        public double Value;
        public long AtUtcTicks;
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
    }

    /// <summary>One region of a kingdom, given to <see cref="TroubleRules.Settle"/>.</summary>
    public sealed class TendedRegion
    {
        public WorldRegionData Region;
        public RegionLayout Layout;
        public TendingState State;
        /// <summary>Places the owner holds otherwise: their hunts (offered or open) and places they have just cleared.</summary>
        public ICollection<string> InUse;
    }

    /// <summary>
    /// Trouble (bases B3c, docs/design/bases.md §4.1, §4.4, §8; D18, D27). In each region a player holds, cleansed and in a bases realm,
    /// trouble comes about once an hour while they are online and once every two hours away, never more than <see cref="MostInRegion"/>
    /// at once, and at most <see cref="KingdomPerHour"/> an hour across their land (<see cref="KingdomPerHourAway"/> away). It comes in by a
    /// road and settles in one of the region's places, which then stands open to the owner alone until they clear it. While it stands,
    /// unrest rises; with none standing it drains. The server replays it all lazily with <see cref="Settle"/>.
    /// Until B8a nothing meets it on the road and nothing breaks; until B8b unrest starts no horde.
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
            var settles = (troubles ?? Enumerable.Empty<TroubleStanding>()).Select(t => t.ArrivesAtUtcTicks).OrderBy(t => t).ToList();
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
            state.Unrest = new UnrestAnchor { Value = UnrestAt(state.Unrest, state.Troubles, at), AtUtcTicks = at.Ticks };
        }

        /// <summary>Clears a trouble from a region's state (it was beaten): unrest is anchored first.</summary>
        public static bool Clear(TendingState state, int troubleId, DateTime at)
        {
            var trouble = state.Troubles.FirstOrDefault(t => t.Id == troubleId);
            if (trouble == null) return false;
            AnchorAt(state, at);
            state.Troubles.Remove(trouble);
            return true;
        }

        /// <summary>The land is no longer tended (lost, overrun): nothing stands, nothing is due, unrest is gone.</summary>
        public static void Reset(TendingState state, DateTime at)
        {
            state.Troubles.Clear();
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
            var online = new Online(onlineFrom, onlineUntil);
            var came = new List<(TendedRegion, TroubleStanding)>();
            var floor = (now - MostReplayed).Ticks;
            var live = new List<TendedRegion>();
            foreach (var r in regions.OrderBy(r => r.Region.RegionId, StringComparer.Ordinal))
            {
                var s = r.State;
                if (!IsTended(r.Region, r.Layout)) { Reset(s, now); continue; }
                long since = TendedSinceTicks(r.Region);
                // The land became this holder's, or clear, after it was last settled: what stood before is gone.
                if (since > s.SettledToUtcTicks) Reset(s, new DateTime(Math.Min(since, now.Ticks), DateTimeKind.Utc));
                if (s.SettledToUtcTicks < floor) s.SettledToUtcTicks = floor;
                if (s.SettledToUtcTicks > now.Ticks) s.SettledToUtcTicks = now.Ticks;
                live.Add(r);
            }

            var blocked = new HashSet<TendedRegion>();
            while (true)
            {
                TendedRegion next = null;
                long nextAt = long.MaxValue, nextKey = long.MaxValue;
                foreach (var r in live)
                {
                    if (blocked.Contains(r)) continue;
                    long due = DueAt(r.State, online);
                    if (due > now.Ticks) continue;
                    // Oldest due first (a waiting one by when it first became due); ties by region id (live is in id order).
                    long key = r.State.DueSinceUtcTicks != 0 ? r.State.DueSinceUtcTicks : due;
                    if (next == null || key < nextKey) { next = r; nextAt = due; nextKey = key; }
                }
                if (next == null) break;

                var at = new DateTime(nextAt, DateTimeKind.Utc);
                kingdomArrivals.RemoveAll(t => t <= (at - CapWindow).Ticks);
                int cap = online.Contains(at) ? capOnline : capAway;
                if (kingdomArrivals.Count(t => t <= at.Ticks) >= cap)
                {
                    // Full this hour: it waits for the oldest arrival to leave the window.
                    long free = kingdomArrivals.Where(t => t <= at.Ticks).Min() + CapWindow.Ticks;
                    MarkDue(next.State, at);
                    next.State.SettledToUtcTicks = Math.Min(free, now.Ticks);
                    if (free > now.Ticks) blocked.Add(next);
                    continue;
                }

                var trouble = Roll(realmId, next, at);
                if (trouble == null)
                {
                    // The region is full, or no place is free: it waits, due, until one is.
                    MarkDue(next.State, at);
                    blocked.Add(next);
                    continue;
                }
                next.State.Troubles.Add(trouble);
                next.State.Arrivals++;
                next.State.Progress = 0;
                next.State.DueSinceUtcTicks = 0;
                next.State.SettledToUtcTicks = at.Ticks;
                kingdomArrivals.Add(at.Ticks);
                came.Add((next, trouble));
            }

            foreach (var r in live)
            {
                var s = r.State;
                // Anything that came due by now was taken above, so a region not waiting is still short of 1 here.
                if (s.DueSinceUtcTicks == 0)
                    s.Progress = Math.Min(1, s.Progress + Gained(new DateTime(s.SettledToUtcTicks, DateTimeKind.Utc), now, online));
                s.SettledToUtcTicks = now.Ticks;
            }
            return came;
        }

        private static void MarkDue(TendingState state, DateTime at)
        {
            state.Progress = 1;
            if (state.DueSinceUtcTicks == 0) state.DueSinceUtcTicks = at.Ticks;
        }

        /// <summary>The one stretch the owner is counted online in a replay; every other moment is away.</summary>
        private readonly struct Online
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
        private static long DueAt(TendingState state, Online online)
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
        private static double Gained(DateTime from, DateTime to, Online online)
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
        /// trouble is looked at again in a few minutes.
        /// </summary>
        public static DateTime NextAt(TendingState state, DateTime now)
        {
            if (state.Progress >= 1 || state.DueSinceUtcTicks != 0) return now + TimeSpan.FromMinutes(5);
            var from = new DateTime(Math.Max(state.SettledToUtcTicks, 0), DateTimeKind.Utc);
            return from + TimeSpan.FromHours((1 - state.Progress) / RatePerHourOnline);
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
            return new TroubleStanding
            {
                Id = state.Arrivals + 1,
                Kind = kind,
                Level = Math.Max(1, place.Level),
                Tier = place.Tier,
                SiteId = place.SiteId,
                ArrivesAtUtcTicks = (at + MarchTime).Ticks
            };
        }

        /// <summary>Its name in a sentence: "raiders", "a beast".</summary>
        public static string Words(TroubleKind kind) =>
            kind == TroubleKind.Beast ? "a beast" : kind == TroubleKind.Bandits ? "bandits" : kind == TroubleKind.Folk ? "angry folk" : "raiders";
    }
}
