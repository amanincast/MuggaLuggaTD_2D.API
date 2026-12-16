using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// How a company gets from one site to another - in a region or across several - and how long it takes
    /// (<c>docs/design/parties-and-travel.md</c> §3, Unity repo).
    ///
    /// <para><b>A journey is an order, not a walk.</b> The server finds the route and stamps when it
    /// left and when it arrives; where the company is at any moment is worked out from the clock
    /// (<see cref="Progress"/>). Nothing ticks.</para>
    ///
    /// <para><b>The road and the march are two things.</b> The <b>road</b> (<see cref="Plan(RegionRoadNetwork, GridCell, GridCell)"/>,
    /// <see cref="PlanRoute(Func{HexCoord, WorldRegionData}, WorldRegionData, GridCell, WorldRegionData, GridCell)"/>) is how far it
    /// is: one to five minutes a region by the ground (a road quickest, open land slower, woods slowest). Workers, companies in
    /// auto mode and the odds of an ambush go by it. The <b>march</b> (<see cref="Marched"/>) is how long a company its player
    /// sends takes over that road: a quarter of it, never more than three minutes, and one minute home (Mike, 2026-12-12:
    /// the old pace was too slow for anyone actively playing).</para>
    ///
    /// <para>Shared so the region view walks the company along the very route the server timed.</para>
    /// </summary>
    public static class TravelRules
    {
        /// <summary>Seconds to cross one region cell by road, over open land, and through woods.</summary>
        public const double RoadSecondsPerCell = 5;
        public const double LandSecondsPerCell = 11;
        public const double ForestSecondsPerCell = 18;

        /// <summary>One region's road is never counted shorter or longer than this. Not how long a march takes: see <see cref="Marched"/>.</summary>
        public static readonly TimeSpan MinimumJourney = TimeSpan.FromMinutes(1);
        public static readonly TimeSpan MaximumJourney = TimeSpan.FromMinutes(5);

        /// <summary>How many times faster than the road's own time a company its player sends marches.</summary>
        public const double PaceFactor = 4;

        /// <summary>The longest any march takes, however far.</summary>
        public static readonly TimeSpan LongestMarch = TimeSpan.FromMinutes(3);

        /// <summary>The longest a march home takes: into the player's own capital region (<see cref="IsHome"/>).</summary>
        public static readonly TimeSpan LongestMarchHome = TimeSpan.FromMinutes(1);

        /// <summary>
        /// The quickest walk between two cells of a region, or null if none (water or rock between).
        /// Roads are preferred because they are quicker, not because the walk is told to keep to them.
        /// </summary>
        public static Journey Plan(RegionRoadNetwork roads, GridCell from, GridCell to) => Plan(roads, from, to, 0);

        /// <summary>
        /// Seconds spent crossing from one region into the next: the edge of one map to the edge of
        /// the other. Not walked on either map; the company is between them.
        /// </summary>
        public const double CrossingSeconds = 20;

        /// <summary>
        /// <paramref name="route"/> walked faster, so it takes no longer than <paramref name="most"/>: every stamp scaled
        /// alike, so the company still walks the same road and crosses at the same places. A route already as short is
        /// returned as it is. The Guided Path's march out (<see cref="GuidedPathRules.MarchSeconds"/>) is one.
        /// </summary>
        public static RoutePlan Hurried(RoutePlan route, TimeSpan most)
        {
            if (route == null || route.Duration <= most || route.Duration.TotalSeconds <= 0) return route;
            double scale = most.TotalSeconds / route.Duration.TotalSeconds;
            return new RoutePlan(route.Legs.Select(leg => new RouteLeg
            {
                RegionId = leg.RegionId,
                Cells = leg.Cells.Select(c => (int[])c.Clone()).ToList(),
                Seconds = leg.Seconds.Select(t => Math.Round(t * scale, 2)).ToList(),
            }).ToList());
        }

        /// <summary>
        /// <paramref name="road"/> as a company its player sends marches it: <see cref="PaceFactor"/> times faster, at most
        /// <see cref="LongestMarch"/>, or <see cref="LongestMarchHome"/> when it is <paramref name="home"/> it goes. Every
        /// stamp is scaled alike, so a storm or a caravan's slower pace shows until a cap is reached. Ambush odds are worked
        /// out from the road, not from this: marching faster makes it no safer.
        /// </summary>
        public static RoutePlan Marched(RoutePlan road, bool home)
        {
            if (road == null) return null;
            double most = (home ? LongestMarchHome : LongestMarch).TotalSeconds;
            return Hurried(road, TimeSpan.FromSeconds(Math.Min(road.Duration.TotalSeconds / PaceFactor, most)));
        }

        /// <summary>Whether <paramref name="region"/> is <paramref name="userId"/>'s own capital, so a march there is a march home.</summary>
        public static bool IsHome(WorldRegionData region, string userId) =>
            region != null && region.IsCapital && region.IsOwnedByPlayer(userId);

        /// <summary>
        /// A journey from a cell of one region to a cell of another - or of the same one - across the
        /// world (§6, phase 4). The regions are found hex by hex (fewest crossings; a hex with no region
        /// cannot be crossed), and each is walked on its own roads: in by the road from the region
        /// behind, out by the road toward the region ahead, <see cref="CrossingSeconds"/> between them.
        /// Every region's walk is its own one to five minutes. Null if there is no way.
        /// </summary>
        public static RoutePlan PlanRoute(Func<HexCoord, WorldRegionData> regionAt,
            WorldRegionData fromRegion, GridCell from, WorldRegionData toRegion, GridCell to)
            => PlanRoute(regionAt, fromRegion, from, toRegion, to, null);

        /// <summary>
        /// As above, each region's walk stretched by <paramref name="walkFactor"/> (its region id to a factor, 1 for
        /// none): a Storm's ×1.5 (<see cref="RegionConditionRules.TravelFactors"/>), judged by the hour the company
        /// sets out. The walk is stretched after its one-to-five-minute bounds, so a storm slows even a short hop;
        /// the crossings between regions are not stretched. Null <paramref name="walkFactor"/> is fair weather.
        /// </summary>
        public static RoutePlan PlanRoute(Func<HexCoord, WorldRegionData> regionAt,
            WorldRegionData fromRegion, GridCell from, WorldRegionData toRegion, GridCell to,
            Func<string, double> walkFactor)
        {
            if (regionAt == null || fromRegion == null || toRegion == null) return null;

            var regions = RegionPath(regionAt, fromRegion, toRegion);
            if (regions == null) return null;

            var legs = new List<RouteLeg>();
            double clock = 0;
            for (int i = 0; i < regions.Count; i++)
            {
                var region = regions[i];
                var roads = RegionRoadNetwork.For(region, hex => regionAt(hex) != null);
                if (roads.Layout == null) return null;

                GridCell? start = i == 0 ? from : GateToward(roads, DirectionTo(region, regions[i - 1]));
                GridCell? end = i == regions.Count - 1 ? to : GateToward(roads, DirectionTo(region, regions[i + 1]));
                if (start == null || end == null) return null;

                if (i > 0) clock += CrossingSeconds;

                List<GridCell> cells;
                double[] seconds;
                if (start.Value == end.Value)
                {
                    // In at the very door it leaves by (or already standing at the gate): a moment.
                    cells = new List<GridCell> { start.Value };
                    seconds = new[] { 0.0 };
                }
                else
                {
                    var walk = Plan(roads, start.Value, end.Value, 0);
                    if (walk == null) return null;
                    cells = walk.Cells;
                    seconds = walk.CumulativeSeconds;
                    double stretch = walkFactor?.Invoke(region.RegionId) ?? 1.0;
                    if (stretch > 0 && Math.Abs(stretch - 1.0) > 1e-9)
                    {
                        seconds = (double[])seconds.Clone();
                        for (int s = 0; s < seconds.Length; s++) seconds[s] *= stretch;
                    }
                }

                var leg = new RouteLeg { RegionId = region.RegionId };
                for (int c = 0; c < cells.Count; c++)
                {
                    leg.Cells.Add(new[] { cells[c].X, cells[c].Y });
                    leg.Seconds.Add(Math.Round(clock + seconds[c], 2));
                }
                legs.Add(leg);
                clock = leg.Seconds[leg.Seconds.Count - 1];
            }

            // A walk of no length (to the cell it stands on) is not a journey.
            if (clock <= 0) return null;
            return new RoutePlan(legs);
        }

        /// <summary>The regions a journey passes through, first to last, by fewest crossings; null if cut off.</summary>
        public static List<WorldRegionData> RegionPath(Func<HexCoord, WorldRegionData> regionAt,
            WorldRegionData from, WorldRegionData to)
        {
            if (from == null || to == null) return null;
            if (from.RegionId == to.RegionId) return new List<WorldRegionData> { from };

            var cameFrom = new Dictionary<HexCoord, HexCoord> { [from.Hex] = from.Hex };
            var queue = new Queue<HexCoord>();
            queue.Enqueue(from.Hex);
            while (queue.Count > 0)
            {
                var here = queue.Dequeue();
                if (here == to.Hex) break;
                for (int d = 0; d < 6; d++)
                {
                    var next = here.Neighbour(d);
                    if (cameFrom.ContainsKey(next) || regionAt(next) == null) continue;
                    cameFrom[next] = here;
                    queue.Enqueue(next);
                }
            }
            if (!cameFrom.ContainsKey(to.Hex)) return null;

            var path = new List<WorldRegionData>();
            for (var hex = to.Hex; ; hex = cameFrom[hex])
            {
                path.Add(regionAt(hex));
                if (hex == from.Hex) break;
            }
            path.Reverse();
            return path;
        }

        /// <summary>The hex direction from <paramref name="here"/> to its neighbour <paramref name="there"/>.</summary>
        public static int DirectionTo(WorldRegionData here, WorldRegionData there)
        {
            for (int d = 0; d < 6; d++)
                if (here.Hex.Neighbour(d) == there.Hex) return d;
            return 0;
        }

        /// <summary>
        /// Where a road toward hex direction <paramref name="direction"/> meets the edge: that road, else
        /// one leaving by the same side, else any road out, else the keep.
        /// </summary>
        public static GridCell? GateToward(RegionRoadNetwork roads, int direction)
        {
            var exit = roads.ExitToward(direction);
            if (exit == null)
            {
                var side = RegionRoadNetwork.SideOf(direction);
                foreach (var e in roads.Exits) if (e.Side == side) { exit = e; break; }
            }
            if (exit == null && roads.Exits.Count > 0) exit = roads.Exits[0];
            if (exit != null && exit.Path.Count > 0) return exit.Path[0];

            foreach (var site in roads.Layout.Sites)
                if (site.Type == LocationType.Castle) return site.Cell;
            return roads.Layout.Sites.Count > 0 ? roads.Layout.Sites[0].Cell : (GridCell?)null;
        }

        private static Journey Plan(RegionRoadNetwork roads, GridCell from, GridCell to, double leadSeconds)
        {
            if (roads?.Layout == null) return null;
            if (from == to) return null;

            var layout = roads.Layout;
            // The site cells themselves are always enterable: a site may stand at the edge of woods.
            bool rough = false;
            float StepCost(int x, int y)
            {
                var cell = new GridCell(x, y);
                if (cell == to || cell == from) return (float)RoadSecondsPerCell;
                double open = SecondsFor(layout, roads, cell);
                return (float)(open <= 0 && rough ? RoughSecondsPerCell : open);
            }

            var path = roads.Search(from, cell => cell == to, StepCost);
            if (path == null)
            {
                // A few sites are ringed by water or rock. No company is refused one, or left standing in one: it fords or
                // climbs the little it must (Mike, 2026-12-12: a march is never stopped by the land on the way).
                rough = true;
                path = roads.Search(from, cell => cell == to, StepCost);
            }
            if (path == null || path.Count < 2) return null;

            // Cumulative seconds at each cell, by the same costs the search used.
            var seconds = new double[path.Count];
            seconds[0] = leadSeconds;
            for (int i = 1; i < path.Count; i++)
            {
                var a = path[i - 1];
                var b = path[i];
                double step = StepCost(b.X, b.Y);
                if (a.X != b.X && a.Y != b.Y) step *= 1.414;
                seconds[i] = seconds[i - 1] + step;
            }

            // Stretch or squeeze to the bounds, keeping the shape of the walk: the company still
            // slows in the woods and quickens on the road.
            double total = seconds[path.Count - 1];
            double target = Math.Max(MinimumJourney.TotalSeconds, Math.Min(MaximumJourney.TotalSeconds, total));
            double scale = total > 0 ? target / total : 1;
            for (int i = 0; i < seconds.Length; i++) seconds[i] *= scale;

            return new Journey(path, seconds);
        }

        /// <summary>
        /// The leg and the cell a company on <paramref name="legs"/> has reached <paramref name="seconds"/> after setting
        /// out, or null if the route is unknown.
        /// </summary>
        public static (int Leg, GridCell Cell)? CellAlong(IReadOnlyList<RouteLeg> legs, double seconds)
        {
            int leg = RoutePlan.LegAt(legs, seconds);
            if (leg < 0 || legs[leg].Cells.Count == 0) return null;
            var walk = legs[leg];
            int at = 0;
            for (int c = 0; c < walk.Seconds.Count && c < walk.Cells.Count; c++)
                if (walk.Seconds[c] <= seconds) at = c;
            var cell = walk.Cells[at];
            return (leg, new GridCell(cell[0], cell[1]));
        }

        /// <summary>
        /// Where a company HALTed on the road stops (testers; Mike, 2026-12-06: "let them stop where they made it"):
        /// the site nearest <paramref name="at"/> in the region it has reached. Never the one it was bound for,
        /// <paramref name="boundFor"/>, unless that is the only one. A long march is quicker per region than a short one (the
        /// caps of <see cref="Marched"/>), so halting one can reach a place on its way a little sooner. Null if the region has none.
        /// </summary>
        /// <param name="region">The region, so a village that is not there yet is never the place (<see cref="HordeRules.IsStanding"/>).</param>
        public static SiteSpec HaltSite(RegionLayout layout, GridCell at, string boundFor, WorldRegionData region = null)
        {
            if (layout?.Sites == null) return null;
            SiteSpec best = null;
            long bestDistance = long.MaxValue;
            foreach (var site in layout.Sites)
            {
                if (!HordeRules.IsStanding(region, site) || string.Equals(site.SiteId, boundFor, StringComparison.Ordinal)) continue;
                long dx = site.Cell.X - at.X, dy = site.Cell.Y - at.Y, d = dx * dx + dy * dy;
                if (d < bestDistance) { best = site; bestDistance = d; }
            }
            return best ?? layout.Sites.FirstOrDefault(s => HordeRules.IsStanding(region, s));
        }

        /// <summary>
        /// Seconds to ford or climb a cell that can't otherwise be crossed, only where there is no open way at all. Dear enough
        /// that as few of them as can be are crossed.
        /// </summary>
        private const double RoughSecondsPerCell = 120;

        /// <summary>Seconds to cross <paramref name="cell"/>, or 0 if it cannot be crossed.</summary>
        public static double SecondsFor(RegionLayout layout, RegionRoadNetwork roads, GridCell cell)
        {
            var terrain = layout.TerrainAt(cell);
            if (terrain == TerrainClass.Water || terrain == TerrainClass.Mountain) return 0;
            if (roads != null && roads.IsRoad(cell)) return RoadSecondsPerCell;
            return terrain == TerrainClass.Forest ? ForestSecondsPerCell : LandSecondsPerCell;
        }

        /// <summary>
        /// How far along a journey is at <paramref name="now"/>, as a fractional index into its cells:
        /// 0 at the start, <c>Cells.Count - 1</c> on arrival. Walks the cumulative seconds, so a company
        /// visibly slows through woods.
        /// </summary>
        public static double Progress(IReadOnlyList<double> cumulativeSeconds, DateTime departedAt, DateTime now)
        {
            if (cumulativeSeconds == null || cumulativeSeconds.Count == 0) return 0;
            double t = (now - departedAt).TotalSeconds;
            if (t <= cumulativeSeconds[0]) return 0;
            int last = cumulativeSeconds.Count - 1;
            if (t >= cumulativeSeconds[last]) return last;

            for (int i = 1; i <= last; i++)
            {
                if (t > cumulativeSeconds[i]) continue;
                double span = cumulativeSeconds[i] - cumulativeSeconds[i - 1];
                return i - 1 + (span > 0 ? (t - cumulativeSeconds[i - 1]) / span : 1);
            }
            return last;
        }
    }

    /// <summary>A planned walk: the cells, and the seconds since departure at which each is reached.</summary>
    public sealed class Journey
    {
        public List<GridCell> Cells { get; }
        public double[] CumulativeSeconds { get; }
        public TimeSpan Duration => TimeSpan.FromSeconds(CumulativeSeconds[CumulativeSeconds.Length - 1]);

        public Journey(List<GridCell> cells, double[] cumulativeSeconds)
        {
            Cells = cells;
            CumulativeSeconds = cumulativeSeconds;
        }
    }

    /// <summary>
    /// One region's stretch of a journey: the region, its cells as [x, y], and the seconds after
    /// departure at which each is reached. Between two legs is a border crossing, walked on no map.
    /// Stored as it is (the server's <c>RouteJson</c>) and sent as it is, so both sides walk the same.
    /// </summary>
    public sealed class RouteLeg
    {
        public string RegionId { get; set; }
        public List<int[]> Cells { get; set; } = new List<int[]>();
        public List<double> Seconds { get; set; } = new List<double>();
    }

    /// <summary>A journey across one region or several, leg by leg.</summary>
    public sealed class RoutePlan
    {
        public List<RouteLeg> Legs { get; }

        public TimeSpan Duration
        {
            get
            {
                var last = Legs.Count > 0 ? Legs[Legs.Count - 1] : null;
                return TimeSpan.FromSeconds(last == null || last.Seconds.Count == 0 ? 0 : last.Seconds[last.Seconds.Count - 1]);
            }
        }

        public RoutePlan(List<RouteLeg> legs) => Legs = legs ?? new List<RouteLeg>();

        /// <summary>The leg a company is on <paramref name="seconds"/> after setting out: the last one begun.</summary>
        public static int LegAt(IReadOnlyList<RouteLeg> legs, double seconds)
        {
            if (legs == null || legs.Count == 0) return -1;
            int at = 0;
            for (int i = 0; i < legs.Count; i++)
                if (legs[i].Seconds.Count > 0 && legs[i].Seconds[0] <= seconds) at = i;
            return at;
        }
    }
}
