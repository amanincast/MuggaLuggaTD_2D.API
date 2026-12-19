using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// What a faction has built on the land it holds in a bases realm (B11, docs/design/bases.md §6, Unity repo): one ring of wall round its
    /// Keep with gates on the roads, towers and a barracks inside it, traps on the roads before the gates. Each faction has its own way
    /// of building. Worked out from the region's seed and never stored, as its sites are, so the server's rating, the dossier and the
    /// fight all read the same base. A change to any plan here changes every faction's base: bump <see cref="SharedContract.Version"/>.
    /// </summary>
    public static class FactionBaseRules
    {
        /// <summary>How a faction builds. Anything its Keep is too low for is built as the plainer kind.</summary>
        private sealed class Plan
        {
            /// <summary>The Keep's level its walls are stone from; over V for one that only ever builds in timber.</summary>
            public int StoneFrom;

            /// <summary>Its towers, in the order it puts them up, round and round.</summary>
            public BuildKind[] Towers;

            public BuildKind Trap;

            /// <summary>Traps at Keep I; one more for each level above it.</summary>
            public int Traps;

            /// <summary>Barracks levels above what the land asks for.</summary>
            public int Soldiers;
        }

        private const int Never = FortifyRules.MaxLevel + 1;

        private static readonly Dictionary<FactionId, Plan> Plans = new Dictionary<FactionId, Plan>
        {
            [FactionId.Grimjaw] = new Plan { StoneFrom = Never, Towers = new[] { BuildKind.ArcherTower }, Trap = BuildKind.Spikes, Traps = 4, Soldiers = 1 },
            [FactionId.Ashkin] = new Plan { StoneFrom = 2, Towers = new[] { BuildKind.MageTower, BuildKind.ArcherTower }, Trap = BuildKind.FireTrap, Traps = 3 },
            [FactionId.DrownedCourt] = new Plan { StoneFrom = 3, Towers = new[] { BuildKind.ArcherTower, BuildKind.MageTower }, Trap = BuildKind.Spikes, Traps = 3 },
            [FactionId.BoneSynod] = new Plan { StoneFrom = 2, Towers = new[] { BuildKind.MageTower }, Trap = BuildKind.Spikes, Traps = 1, Soldiers = 1 },
            [FactionId.Thornwood] = new Plan { StoneFrom = Never, Towers = new[] { BuildKind.ArcherTower, BuildKind.ArcherTower, BuildKind.MageTower }, Trap = BuildKind.Spikes, Traps = 6 },
            [FactionId.HornedKin] = new Plan { StoneFrom = 3, Towers = new[] { BuildKind.Ballista, BuildKind.ArcherTower }, Trap = BuildKind.Spikes, Traps = 1, Soldiers = 1 },
            [FactionId.Riftborn] = new Plan { StoneFrom = 2, Towers = new[] { BuildKind.MageTower, BuildKind.Ballista }, Trap = BuildKind.FireTrap, Traps = 4 },
        };

        /// <summary>Why a faction's Keep is no ordinary fight in a bases realm, or null: its land is taken by siege (<see cref="BaseSiegeRules"/>) and no other way.</summary>
        public static string WhyNotFought(WorldRegionData region, LocationType site) =>
            site == LocationType.Castle && Stands(region)
                ? $"{FactionCatalog.Of(region.Faction).Title} hold this Keep. Lay siege to it." : null;

        /// <summary>The share of its strength a siege costs a faction that held but had something broken. Its base stands whole again.</summary>
        public const double HeldCost = 0.05;

        private const int LeastRing = 5, MostRing = 8;

        /// <summary>Whether a faction's base stands here: its own land in a bases realm, and not the horde's.</summary>
        public static bool Stands(WorldRegionData region) =>
            region != null && WorldRuleSets.IsBases(region) && Plans.ContainsKey(region.Faction)
            && FactionStrengthRules.Holds(region.Faction, region) && !HordeRules.IsOverrun(region);

        /// <summary>The Keep's level, one higher for a faction with deep roots.</summary>
        public static int KeepLevelOf(WorldRegionData region) =>
            Math.Min(FortifyRules.MaxLevel, BuildingRules.KeepLevelOf(region)
                + (region != null && FactionSignatureRules.Has(region.Faction, FactionSignature.DeepRoots) ? 1 : 0));

        /// <summary>The barracks' level: the Keep's or the land's tier, the higher. No faction's land stands without soldiers.</summary>
        public static int BarracksLevelOf(WorldRegionData region) =>
            Math.Min(HallRules.MostLevel, Math.Max(KeepLevelOf(region), region.Tier) + Plans[region.Faction].Soldiers);

        /// <summary>How many towers, and their level.</summary>
        public static (int Count, int Level) TowersOf(WorldRegionData region) =>
            (1 + KeepLevelOf(region) + (Math.Max(0, region.Tier - 1) / 2), region.Tier >= 4 ? 3 : region.Tier >= 3 ? 2 : 1);

        // Asked for at every reading of a rating, and the roads under it are dear to lay. Emptied when full: it is only ever worked out again.
        private static readonly ConcurrentDictionary<string, IReadOnlyList<BuiltPiece>> Known = new ConcurrentDictionary<string, IReadOnlyList<BuiltPiece>>();
        private const int MostKnown = 8192;

        /// <summary>
        /// The pieces standing on a faction's land; none on anyone else's. Every caller shares the list: never change a piece in it.
        /// </summary>
        /// <param name="regions">The realm's regions: a road leads out to each neighbour there is.</param>
        public static IReadOnlyList<BuiltPiece> PiecesOf(WorldRegionData region, IEnumerable<WorldRegionData> regions)
        {
            if (!Stands(region)) return Array.Empty<BuiltPiece>();
            int sides = 0;
            foreach (var other in regions ?? Array.Empty<WorldRegionData>())
                if (other != null && HexCoord.Distance(other.Hex, region.Hex) == 1) sides |= 1 << DirectionOf(region.Hex, other.Hex);
            string key = $"{region.RegionId}|{region.Seed}|{region.Biome}|{region.Tier}|{region.RuleSet}|{region.Faction}|{KeepLevelOf(region)}|{sides}";
            if (Known.TryGetValue(key, out var known)) return known;
            if (Known.Count >= MostKnown) Known.Clear();
            return Known[key] = Lay(region, BuildGrid.For(region, hex => (sides & (1 << DirectionOf(region.Hex, hex))) != 0));
        }

        private static int DirectionOf(HexCoord from, HexCoord next)
        {
            for (int direction = 0; direction < 6; direction++)
                if (from.Neighbour(direction).Equals(next)) return direction;
            return 6;   // no neighbour: a side nobody sets
        }

        private static List<BuiltPiece> Lay(WorldRegionData region, BuildGrid grid)
        {
            var plan = Plans[region.Faction];
            int keep = KeepLevelOf(region);
            var random = DeterministicRandom.ForSubject(unchecked((ulong)region.Seed), 0xBA5E0000UL + (ulong)region.Faction);
            var pieces = new List<BuiltPiece>();
            var standing = new Dictionary<GridCell, BuiltPiece>();

            bool Put(BuildKind kind, int x, int y, bool turned = false, int level = 1)
            {
                if (BuildingRules.Refuses(grid, standing, kind, x, y, turned, out var givesWay) != null || givesWay.Count > 0) return false;
                var piece = new BuiltPiece { Id = pieces.Count + 1, Kind = kind, X = x, Y = y, Turned = turned, Level = level };
                pieces.Add(piece);
                foreach (var square in BuildingRules.SquaresOf(piece)) standing[square] = piece;
                return true;
            }

            var door = grid.KeepDoor;
            var wall = WallOf(region, grid, Math.Min(MostRing, LeastRing + ((keep + region.Tier) / 4)));
            bool stone = keep >= plan.StoneFrom;
            var gates = new List<(GridCell At, int OutX, int OutY)>();

            // The gates first, wherever a road goes through the wall. Then wall in every square left.
            foreach (var at in wall.Line.Where(s => grid.GroundAt(s.X, s.Y) == BuildGround.Road))
                foreach (bool turned in new[] { false, true })
                {
                    if (standing.ContainsKey(at)) break;
                    // The gate is two long, along the wall: on from here, or back a square.
                    int stepX = turned ? 0 : 1, stepY = turned ? 1 : 0;
                    foreach (int back in new[] { 0, 1 })
                    {
                        var from = new GridCell(at.X - (stepX * back), at.Y - (stepY * back));
                        if (!wall.On.Contains(from) || !wall.On.Contains(new GridCell(from.X + stepX, from.Y + stepY))) continue;
                        if (!Put(stone ? BuildKind.StoneGate : BuildKind.Gate, from.X, from.Y, turned)) continue;
                        int way = wall.Within.Contains(new GridCell(at.X + stepY, at.Y + stepX)) ? -1 : 1;
                        gates.Add((at, stepY * way, stepX * way));
                        break;
                    }
                }
            foreach (var square in wall.Line) Put(stone ? BuildKind.StoneWall : BuildKind.Palisade, square.X, square.Y);

            // Towers stand just inside the wall: near the gates first, as whoever comes, comes that way.
            var inside = Inside(door, wall).ToList();
            random.Shuffle(inside);
            // A Keep hemmed in by water and rock has no room for them all: the rest stand wherever there is ground, the nearest first.
            var anywhere = Around(door, MostRing + 12).OrderBy(s => Steps(door, s)).ToList();
            foreach (var square in inside.Concat(anywhere))
                if (Put(BuildKind.Barracks, square.X, square.Y, level: BarracksLevelOf(region))) break;

            var posts = inside.OrderBy(s => gates.Count == 0 ? 0 : gates.Min(g => Steps(g.At, s)) / 3).ToList();
            var (towers, towerLevel) = TowersOf(region);
            var up = new List<GridCell>();
            foreach (var (ground, apart) in new[] { (posts, 4), (posts, 2), (anywhere, 2), (anywhere, 1) })
                foreach (var square in ground)
                {
                    if (up.Count >= towers) break;
                    if (up.Any(u => Steps(u, square) < apart)) continue;
                    if (Put(Allowed(plan.Towers[up.Count % plan.Towers.Length], keep), square.X, square.Y, level: towerLevel)) up.Add(square);
                }

            // Traps on the road before each gate in turn, a square further out each time round.
            int traps = plan.Traps + keep - 1;
            for (int outward = 1; outward <= 4 && traps > 0; outward++)
                foreach (var (at, outX, outY) in gates)
                    for (int along = -1; along <= 1 && traps > 0; along++)
                    {
                        int x = at.X + (outX * outward) + (outX == 0 ? along : 0), y = at.Y + (outY * outward) + (outY == 0 ? along : 0);
                        if (Put(Allowed(plan.Trap, keep), x, y)) traps--;
                    }
            return pieces;
        }

        private static int Steps(GridCell a, GridCell b) => Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

        private static BuildKind Allowed(BuildKind kind, int keep) =>
            BuildingRules.Of(kind).KeepLevel <= keep ? kind : BuildingRules.Of(kind).IsTrap ? BuildKind.Spikes : BuildKind.ArcherTower;

        /// <summary>The land a wall shuts in, and the squares of it the wall stands on, from the bottom left.</summary>
        private sealed class Wall
        {
            public HashSet<GridCell> Within, On;
            public List<GridCell> Line;
        }

        /// <summary>
        /// The line round the Keep: a square ring, let out round any site it would run through, since nothing is built on one. Of the sizes
        /// there are, the one that leaves the least open, then the one nearest the size wanted.
        /// </summary>
        private static Wall WallOf(WorldRegionData region, BuildGrid grid, int wanted)
        {
            var layout = RegionGenerator.Generate(region);
            bool IsOpen(GridCell at) => grid.GroundAt(at.X, at.Y) == BuildGround.Blocked
                && layout.TerrainAt(at.X / BuildGrid.SquaresPerCell, at.Y / BuildGrid.SquaresPerCell) is var land && land != TerrainClass.Water && land != TerrainClass.Mountain;

            Wall best = null;
            (int Open, int Off, int Size) bestIs = default;
            for (int ring = LeastRing; ring <= MostRing; ring++)
            {
                var door = grid.KeepDoor;
                var within = new HashSet<GridCell>();
                // The Keep reaches two squares behind its door and one before it, so its middle is half a square up.
                Take(within, door.X - ring, door.Y - ring, door.X + ring, door.Y + ring + 1);
                var taken = new HashSet<SiteSpec>();
                Wall wall;
                while (true)
                {
                    wall = Edge(within);
                    var through = layout.Sites.FirstOrDefault(s => s.Type != LocationType.Castle && !taken.Contains(s)
                        && wall.Line.Any(w => Steps(BuildGrid.MiddleOf(s.Cell), w) <= 2));
                    if (through == null) break;
                    taken.Add(through);
                    var middle = BuildGrid.MiddleOf(through.Cell);
                    // Joined to the Keep's own land, or it would have a wall to itself.
                    Take(within, Math.Min(middle.X - 3, door.X), middle.Y - 3, Math.Max(middle.X + 3, door.X), middle.Y + 3);
                }
                var its = (wall.Line.Count(IsOpen), Math.Abs(ring - wanted), ring);
                if (best != null && its.CompareTo(bestIs) >= 0) continue;
                best = wall;
                bestIs = its;
            }
            return best;
        }

        /// <summary>Takes a rectangle in, as far as the last squares that can be built on near the region's edge.</summary>
        private static void Take(HashSet<GridCell> within, int left, int bottom, int right, int top)
        {
            for (int y = Math.Max(BuildGrid.EdgeClear, bottom); y <= Math.Min(BuildGrid.Height - BuildGrid.EdgeClear - 1, top); y++)
                for (int x = Math.Max(BuildGrid.EdgeClear, left); x <= Math.Min(BuildGrid.Width - BuildGrid.EdgeClear - 1, right); x++)
                    within.Add(new GridCell(x, y));
        }

        private static Wall Edge(HashSet<GridCell> within)
        {
            var line = new List<GridCell>();
            foreach (var at in within)
            {
                bool edge = false;
                for (int dy = -1; dy <= 1 && !edge; dy++)
                    for (int dx = -1; dx <= 1 && !edge; dx++) edge = !within.Contains(new GridCell(at.X + dx, at.Y + dy));
                if (edge) line.Add(at);
            }
            // A set keeps no order that both sides of the wire could count on.
            line = line.OrderBy(c => c.Y).ThenBy(c => c.X).ToList();
            return new Wall { Within = within, Line = line, On = new HashSet<GridCell>(line) };
        }

        private static IEnumerable<GridCell> Around(GridCell door, int reach)
        {
            for (int y = door.Y - reach; y <= door.Y + reach; y++)
                for (int x = door.X - reach; x <= door.X + reach; x++) yield return new GridCell(x, y);
        }

        /// <summary>The squares a square in from the wall and off the Keep, where towers and the barracks go: never against it, so its defenders can walk round.</summary>
        private static IEnumerable<GridCell> Inside(GridCell door, Wall wall) =>
            Around(door, MostRing).Where(s => wall.Within.Contains(s) && (Math.Abs(s.X - door.X) > 3 || s.Y < door.Y - 2 || s.Y > door.Y + 3)
                && !Around(s, 1).Any(wall.On.Contains));
    }
}
