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
        private const int MostKnown = 1024;

        /// <summary>
        /// The pieces standing on a faction's land; none on anyone else's. Every caller shares the list: never change a piece in it.
        /// </summary>
        /// <param name="regions">The realm's regions: a road leads out to each neighbour there is.</param>
        public static IReadOnlyList<BuiltPiece> PiecesOf(WorldRegionData region, IEnumerable<WorldRegionData> regions)
        {
            if (!Stands(region)) return Array.Empty<BuiltPiece>();
            var beside = new HashSet<HexCoord>((regions ?? Enumerable.Empty<WorldRegionData>())
                .Where(r => r != null && HexCoord.Distance(r.Hex, region.Hex) == 1).Select(r => r.Hex));
            string sides = string.Concat(region.Hex.Neighbours().Select(h => beside.Contains(h) ? '1' : '0'));
            string key = $"{region.RegionId}|{region.Seed}|{region.Biome}|{region.Tier}|{region.RuleSet}|{region.Faction}|{KeepLevelOf(region)}|{sides}";
            if (Known.TryGetValue(key, out var known)) return known;
            if (Known.Count >= MostKnown) Known.Clear();
            return Known[key] = Lay(region, BuildGrid.For(region, beside.Contains));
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
            int ring = RingOf(grid, door, Math.Min(MostRing, LeastRing + ((keep + region.Tier) / 4)));
            bool stone = keep >= plan.StoneFrom;
            var gates = new List<(GridCell At, int OutX, int OutY)>();

            // The gates first, each along its own side, wherever a road goes through it. Then wall in every square left.
            foreach (var (line, turned, outX, outY) in SidesOf(door, ring))
                for (int i = 0; i < line.Count; i++)
                {
                    if (grid.GroundAt(line[i].X, line[i].Y) != BuildGround.Road || standing.ContainsKey(line[i])) continue;
                    // The gate is two long: on from here, or back a square when the road runs along the last of the side.
                    int from = i + 1 < line.Count && Put(stone ? BuildKind.StoneGate : BuildKind.Gate, line[i].X, line[i].Y, turned) ? i
                        : i > 0 && Put(stone ? BuildKind.StoneGate : BuildKind.Gate, line[i - 1].X, line[i - 1].Y, turned) ? i - 1 : -1;
                    if (from >= 0) gates.Add((line[i], outX, outY));
                }
            foreach (var (line, _, _, _) in SidesOf(door, ring))
                foreach (var square in line) Put(stone ? BuildKind.StoneWall : BuildKind.Palisade, square.X, square.Y);

            // Towers stand just inside the wall: near the gates first, as whoever comes, comes that way.
            var inside = Inside(door, ring).ToList();
            random.Shuffle(inside);
            // A Keep hemmed in by water and rock has no room for them all: the rest stand wherever there is ground, the nearest first.
            var anywhere = Around(door, MostRing + 4).OrderBy(s => Steps(door, s)).ToList();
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

        /// <summary>The ring with the fewest squares nothing can stand on, the one nearest the size wanted among equals.</summary>
        private static int RingOf(BuildGrid grid, GridCell door, int wanted) =>
            Enumerable.Range(LeastRing, MostRing - LeastRing + 1)
                .OrderBy(r => SidesOf(door, r).Sum(s => s.Line.Count(c => grid.GroundAt(c.X, c.Y) == BuildGround.Blocked)))
                .ThenBy(r => Math.Abs(r - wanted)).ThenBy(r => r).First();

        /// <summary>The ring's four sides, each with its way out. The corners belong to the top and bottom.</summary>
        private static IEnumerable<(List<GridCell> Line, bool Turned, int OutX, int OutY)> SidesOf(GridCell door, int ring)
        {
            // The Keep reaches two squares behind its door and one before it, so its middle is half a square up.
            int left = door.X - ring, right = door.X + ring, bottom = door.Y - ring, top = door.Y + ring + 1;
            yield return (Enumerable.Range(left, right - left + 1).Select(x => new GridCell(x, bottom)).ToList(), false, 0, -1);
            yield return (Enumerable.Range(left, right - left + 1).Select(x => new GridCell(x, top)).ToList(), false, 0, 1);
            yield return (Enumerable.Range(bottom + 1, top - bottom - 1).Select(y => new GridCell(left, y)).ToList(), true, -1, 0);
            yield return (Enumerable.Range(bottom + 1, top - bottom - 1).Select(y => new GridCell(right, y)).ToList(), true, 1, 0);
        }

        private static IEnumerable<GridCell> Around(GridCell door, int reach)
        {
            for (int y = door.Y - reach; y <= door.Y + reach; y++)
                for (int x = door.X - reach; x <= door.X + reach; x++) yield return new GridCell(x, y);
        }

        /// <summary>The squares a square in from the wall, where towers and the barracks go: never against it, so its defenders can walk round.</summary>
        private static IEnumerable<GridCell> Inside(GridCell door, int ring)
        {
            for (int y = door.Y - ring + 2; y <= door.Y + ring - 1; y++)
                for (int x = door.X - ring + 2; x <= door.X + ring - 2; x++)
                    if (Math.Abs(x - door.X) > 3 || y < door.Y - 2 || y > door.Y + 3) yield return new GridCell(x, y);
        }
    }
}
