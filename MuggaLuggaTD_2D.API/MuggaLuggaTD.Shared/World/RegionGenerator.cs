using System;
using System.Collections.Generic;
using MuggaLuggaTD.Shared.Gameplay;

namespace MuggaLuggaTD.Shared.World
{
    /// <summary>
    /// Turns a region's seed into its interior: the ground, and the sites standing on it (design 8a).
    ///
    /// <para><b>This runs on both sides and must agree exactly.</b> The client generates a region to
    /// draw it; the server generates the same region to decide whether the site a player claims to
    /// have cleared exists, is fightable, and is not already spent. Divergence would read as a
    /// cheating player rather than as a bug, so everything here is integer arithmetic driven by
    /// <see cref="DeterministicRandom"/> and nothing consults a clock, a culture or a platform.</para>
    ///
    /// <para>The terrain is coarse on purpose. It exists so both sides agree about where a site may
    /// legitimately stand; choosing which tile to paint for each class is the client's business.</para>
    /// </summary>
    public static class RegionGenerator
    {
        /// <summary>
        /// A region is 32x18 cells — deliberately 16:9, and deliberately 576 cells.
        ///
        /// <para>It was 24x24. A square region on a widescreen display cannot both be seen whole and
        /// fill the view: framed to fit its height it left more than half the screen empty on either
        /// side, and the territory read as a picture of a place rather than a place. 32/18 is exactly
        /// 16/9, so the land now reaches both edges.</para>
        ///
        /// <para>32 x 18 is the same 576 cells as 24 x 24, which is why this reshape carries no
        /// balance with it: the biome profiles cover the same fraction of ground, and the site budget
        /// has the same room to space itself in.</para>
        /// </summary>
        public const int Width = 32;
        public const int Height = 18;

        // Sites are pushed apart so a region reads as a place rather than a pile, and so markers do
        // not overlap once the client draws them.
        private const int MinimumSiteSpacing = 4;

        /// <summary>Generates the interior of a region. The same arguments always give the same result.</summary>
        /// <param name="ruleSet">The region's rules (<see cref="WorldRuleSets"/>): the ground is the same in both, the sites are not.</param>
        public static RegionLayout Generate(string regionId, int seed, BiomeType biome, int tier, int ruleSet = WorldRuleSets.Today)
        {
            var terrain = GenerateTerrain(seed, biome);
            if (RiftbornWorldRules.IsRoadRegion(regionId))
                return GeneratePath(regionId, seed, 0x21F7B0, terrain, RiftbornWorldRules.StrengthOf(tier).Level, RiftbornWorldRules.KindsOf);
            if (UnderworldRules.TryParseRegion(regionId, out int depth))
                return GeneratePath(regionId, seed, 0x0DEAD5, terrain, UnderworldRules.StrengthOf(depth).Level, UnderworldRules.KindsOf);
            var sites = PlaceSites(regionId, seed, biome, tier, terrain, ruleSet);
            // Both rule sets stand on the same ground (a realm can change rules at a season's bell), so the passes are cut to
            // every site of both: today's first, so the keep the passes start from is the same whichever set is asked for.
            var today = ruleSet == WorldRuleSets.Today ? sites : PlaceSites(regionId, seed, biome, tier, terrain, WorldRuleSets.Today);
            var bases = ruleSet == WorldRuleSets.Bases ? sites : PlaceSites(regionId, seed, biome, tier, terrain, WorldRuleSets.Bases);
            var both = new List<SiteSpec>(today);
            both.AddRange(bases);
            ConnectSites(terrain, both);
            return new RegionLayout(Width, Height, terrain, sites, ruleSet);
        }

        /// <summary>Convenience overload for a region that already exists.</summary>
        public static RegionLayout Generate(WorldRegionData region)
        {
            if (region == null) return null;
            var layout = Generate(region.RegionId, region.Seed, region.Biome, region.Tier, region.RuleSet);
            // A holder's works (bases B6) stand beside the land's sites, never among them: nothing generated moves for one.
            return region.Works == null || region.Works.Count == 0 ? layout : layout.WithWorks(Gameplay.WorksRules.SitesOf(region));
        }

        // -----------------------------------------------------------------
        // Terrain
        // -----------------------------------------------------------------

        private static TerrainClass[] GenerateTerrain(int seed, BiomeType biome)
        {
            var terrain = new TerrainClass[Width * Height];
            var random = DeterministicRandom.ForSubject((ulong)(uint)seed, 0x7E44A1);

            // Start from dry ground and grow features into it.
            for (int i = 0; i < terrain.Length; i++)
                terrain[i] = TerrainClass.Land;

            var profile = ProfileFor(biome);

            // Shared across all three classes: a wood should be pushed away from a lake as firmly as
            // from another wood, or the features pile into one corner and leave the rest blank.
            var seeds = new List<int>();

            Grow(terrain, ref random, TerrainClass.Water, profile.WaterBlobs, profile.WaterSize, seeds);
            Grow(terrain, ref random, TerrainClass.Mountain, profile.MountainBlobs, profile.MountainSize, seeds);
            Grow(terrain, ref random, TerrainClass.Forest, profile.ForestBlobs, profile.ForestSize, seeds);

            Tidy(terrain);

            return terrain;
        }

        /// <summary>
        /// Grows <paramref name="blobs"/> patches of one class by accretion, each of
        /// <paramref name="size"/> cells.
        ///
        /// <para>A cell joins the patch with a weight of <c>n²</c>, where <c>n</c> is how many of its
        /// four neighbours already belong to that class. Squaring is what makes the shapes read as
        /// terrain: a cell nestled in a concavity has three or four neighbours and is nine to sixteen
        /// times likelier to fill than a cell dangling off a tip with one, so hollows close and
        /// tendrils never get going. The randomness survives in <i>which</i> of the equally-nestled
        /// cells wins, which is what keeps an edge irregular.</para>
        ///
        /// <para>Squared rather than cubed, which was tried first: cubing made filling an edge evenly
        /// so dominant that patches converged on rectangles, and a rectangular forest looks more
        /// artificial than a ragged one. Squaring leaves enough room for a coastline to wander.</para>
        ///
        /// <para>This replaced a random walk. A walk paints a path, and a path one cell wide is all
        /// edge — the old regions measured 17-32% interior, so two thirds of every lake was shore,
        /// with single-cell spurs and pinholes throughout. Size here is a count of cells, not of
        /// steps, so a patch is also exactly as big as the profile asks.</para>
        /// </summary>
        private static void Grow(TerrainClass[] terrain, ref DeterministicRandom random, TerrainClass what, int blobs, int size, List<int> seeds)
        {
            if (blobs <= 0 || size <= 0) return;

            var frontier = new List<int>();
            var queued = new bool[Width * Height];
            var weights = new List<int>();

            for (int blob = 0; blob < blobs; blob++)
            {
                frontier.Clear();
                System.Array.Clear(queued, 0, queued.Length);

                int start = FindOpenCell(terrain, ref random, seeds);
                if (start < 0) return; // No dry ground left to start from.

                seeds.Add(start);

                terrain[start] = what;
                Enqueue(terrain, frontier, queued, start);

                for (int grown = 1; grown < size && frontier.Count > 0; grown++)
                {
                    weights.Clear();
                    for (int i = 0; i < frontier.Count; i++)
                    {
                        int n = CountNeighbours(terrain, frontier[i], what);
                        weights.Add(n * n);
                    }

                    int pick = random.NextWeighted(weights.ToArray());
                    int cell = frontier[pick];
                    frontier.RemoveAt(pick);

                    terrain[cell] = what;
                    Enqueue(terrain, frontier, queued, cell);
                }
            }
        }

        /// <summary>Adds a cell's dry neighbours to the frontier, each at most once.</summary>
        private static void Enqueue(TerrainClass[] terrain, List<int> frontier, bool[] queued, int cell)
        {
            int x = cell % Width;
            int y = cell / Width;

            if (x > 0) Offer(terrain, frontier, queued, cell - 1);
            if (x < Width - 1) Offer(terrain, frontier, queued, cell + 1);
            if (y > 0) Offer(terrain, frontier, queued, cell - Width);
            if (y < Height - 1) Offer(terrain, frontier, queued, cell + Width);
        }

        private static void Offer(TerrainClass[] terrain, List<int> frontier, bool[] queued, int cell)
        {
            // Only dry ground is up for grabs, so a later class cannot eat an earlier one and leave
            // it ragged. Squeezed-out patches come up short instead, which Tidy then cleans.
            if (queued[cell] || terrain[cell] != TerrainClass.Land) return;

            queued[cell] = true;
            frontier.Add(cell);
        }

        private static int CountNeighbours(TerrainClass[] terrain, int cell, TerrainClass what)
        {
            int x = cell % Width;
            int y = cell / Width;
            int n = 0;

            if (x > 0 && terrain[cell - 1] == what) n++;
            if (x < Width - 1 && terrain[cell + 1] == what) n++;
            if (y > 0 && terrain[cell - Width] == what) n++;
            if (y < Height - 1 && terrain[cell + Width] == what) n++;

            return n;
        }

        /// <summary>
        /// Picks a dry cell to start a patch from: inside a margin, so a blob has room to round out
        /// instead of being clipped by the border, and as far as it can manage from the patches
        /// already placed.
        ///
        /// <para>Best-candidate sampling — offer a handful of cells, keep the one whose nearest
        /// existing seed is furthest away. Purely random seeds clump, and a region is only six or so
        /// patches, which is few enough that one unlucky roll leaves half of it bare grass. Sampling
        /// rather than enforcing a minimum distance means this can never fail to place a patch; it
        /// just does the best it can in a crowded region.</para>
        /// </summary>
        private static int FindOpenCell(TerrainClass[] terrain, ref DeterministicRandom random, List<int> seeds)
        {
            const int margin = 3;
            const int samples = 12;

            int best = -1;
            int bestDistance = -1;

            for (int attempt = 0; attempt < samples; attempt++)
            {
                int x = random.Next(margin, Width - margin);
                int y = random.Next(margin, Height - margin);
                int cell = (y * Width) + x;

                if (terrain[cell] != TerrainClass.Land) continue;

                int nearest = NearestSeedDistanceSquared(cell, seeds);
                if (nearest <= bestDistance) continue;

                best = cell;
                bestDistance = nearest;
            }

            if (best >= 0) return best;

            // Crowded region: take the first dry cell anywhere rather than skipping the patch.
            for (int cell = 0; cell < terrain.Length; cell++)
                if (terrain[cell] == TerrainClass.Land) return cell;

            return -1;
        }

        /// <summary>How far the nearest already-placed patch is, squared. Large when nothing is near.</summary>
        private static int NearestSeedDistanceSquared(int cell, List<int> seeds)
        {
            if (seeds.Count == 0) return int.MaxValue;

            int x = cell % Width;
            int y = cell / Width;
            int nearest = int.MaxValue;

            for (int i = 0; i < seeds.Count; i++)
            {
                int dx = x - (seeds[i] % Width);
                int dy = y - (seeds[i] / Width);
                int distance = (dx * dx) + (dy * dy);

                if (distance < nearest) nearest = distance;
            }

            return nearest;
        }

        /// <summary>
        /// Shaves the leftovers accretion cannot avoid: cells clinging on by a single edge, and
        /// pinholes of ground surrounded by one feature.
        ///
        /// <para>Both are artefacts rather than terrain — a one-cell island in a lake reads as a
        /// mistake, and a one-cell spit reads as a stray tile. Shaving a spur can expose another, so
        /// this runs to a fixed point, capped so it always terminates.</para>
        /// </summary>
        private static void Tidy(TerrainClass[] terrain, bool fillPinholes = true)
        {
            const int maxPasses = 6;

            for (int pass = 0; pass < maxPasses; pass++)
            {
                bool changed = false;

                for (int cell = 0; cell < terrain.Length; cell++)
                {
                    var here = terrain[cell];

                    if (here == TerrainClass.Land)
                    {
                        if (!fillPinholes) continue;

                        // A pinhole: dry ground whose four neighbours are all one feature.
                        var surrounding = SurroundedBy(terrain, cell);
                        if (surrounding != TerrainClass.Land)
                        {
                            terrain[cell] = surrounding;
                            changed = true;
                        }

                        continue;
                    }

                    if (CountNeighbours(terrain, cell, here) <= 1)
                    {
                        terrain[cell] = TerrainClass.Land;
                        changed = true;
                    }
                }

                if (!changed) return;
            }
        }

        /// <summary>
        /// The one feature class filling all four of a cell's neighbours, or Land if they disagree
        /// or the cell is on the border.
        /// </summary>
        private static TerrainClass SurroundedBy(TerrainClass[] terrain, int cell)
        {
            int x = cell % Width;
            int y = cell / Width;

            if (x == 0 || y == 0 || x == Width - 1 || y == Height - 1) return TerrainClass.Land;

            var left = terrain[cell - 1];
            if (left == TerrainClass.Land) return TerrainClass.Land;

            if (terrain[cell + 1] != left) return TerrainClass.Land;
            if (terrain[cell - Width] != left) return TerrainClass.Land;
            if (terrain[cell + Width] != left) return TerrainClass.Land;

            return left;
        }

        private struct BiomeProfile
        {
            public int WaterBlobs, WaterSize;
            public int MountainBlobs, MountainSize;
            public int ForestBlobs, ForestSize;
        }

        /// <summary>
        /// How much of each feature a biome gets. <b>Size is a count of cells</b>, not of walk steps
        /// as it used to be, so these numbers are far smaller than the ones they replaced and mean
        /// what they say: a region is 576 cells, and these profiles cover roughly a quarter to a
        /// third of one.
        ///
        /// <para>Fewer, larger patches on purpose. Splitting the same budget into more blobs spends
        /// it on perimeter, and perimeter is the thing that made the old regions look like noise.</para>
        /// </summary>
        private static BiomeProfile ProfileFor(BiomeType biome)
        {
            switch (biome)
            {
                case BiomeType.Lakeland:
                    return new BiomeProfile { WaterBlobs = 3, WaterSize = 40, MountainBlobs = 0, MountainSize = 0, ForestBlobs = 2, ForestSize = 26 };
                case BiomeType.Swamp:
                    return new BiomeProfile { WaterBlobs = 3, WaterSize = 36, MountainBlobs = 0, MountainSize = 0, ForestBlobs = 2, ForestSize = 24 };
                case BiomeType.Highland:
                    return new BiomeProfile { WaterBlobs = 1, WaterSize = 22, MountainBlobs = 3, MountainSize = 38, ForestBlobs = 1, ForestSize = 26 };
                case BiomeType.Volcanic:
                    return new BiomeProfile { WaterBlobs = 0, WaterSize = 0, MountainBlobs = 3, MountainSize = 46, ForestBlobs = 1, ForestSize = 22 };
                case BiomeType.Forest:
                    return new BiomeProfile { WaterBlobs = 1, WaterSize = 22, MountainBlobs = 1, MountainSize = 20, ForestBlobs = 3, ForestSize = 40 };
                case BiomeType.Desert:
                    // Mostly open sand: two mesas, one small oasis, a scrap of green beside it. The
                    // least covered biome on purpose — emptiness is what a desert looks like.
                    return new BiomeProfile { WaterBlobs = 1, WaterSize = 14, MountainBlobs = 2, MountainSize = 40, ForestBlobs = 1, ForestSize = 12 };
                default: // Grassland — the gentle one players start in.
                    return new BiomeProfile { WaterBlobs = 2, WaterSize = 28, MountainBlobs = 1, MountainSize = 20, ForestBlobs = 2, ForestSize = 26 };
            }
        }

        // -----------------------------------------------------------------
        // Sites
        // -----------------------------------------------------------------

        /// <summary>
        /// How many of each kind of site a region of a given tier holds. Richer regions are worth
        /// more and cost more to take, which is what gives the map somewhere to push toward.
        /// </summary>
        private static Dictionary<LocationType, int> BudgetFor(int tier, BiomeType biome, int ruleSet)
        {
            int t = tier < 1 ? 1 : (tier > 4 ? 4 : tier);

            var budget = new Dictionary<LocationType, int>
            {
                { LocationType.Castle, 1 },                 // the keep — every region has a seat
                { LocationType.Dungeon, 1 + t },            // 2..5
                { LocationType.NeutralHome, 1 + (t / 2) },  // 1..3 settlements
                { LocationType.ResourceNode, 1 + t },       // 2..5
                { LocationType.Ruin, t >= 3 ? 1 : 0 },
                { LocationType.Camp, 2 }                    // the quick fights (Mike, playtest 2026-10-09)
            };

            // A portal is the rarer, harder fight, and only worth placing where the land is already
            // dangerous — or, in the desert, where the Arcane is already leaking through.
            if (biome == BiomeType.Volcanic || biome == BiomeType.Highland || biome == BiomeType.Desert)
                budget[LocationType.Portal] = 1;

            // The desert is where the ruins are: it keeps what it buries. One from tier 2, a tier
            // earlier than anywhere else.
            if (biome == BiomeType.Desert && t >= 2)
                budget[LocationType.Ruin] = 1;

            if (ruleSet == WorldRuleSets.Bases)
            {
                budget[LocationType.NeutralHome] = 1;   // the region's own village
                budget.Remove(LocationType.ResourceNode); // works are founded by the holder, not found
            }

            return budget;
        }

        private static List<SiteSpec> PlaceSites(string regionId, int seed, BiomeType biome, int tier, TerrainClass[] terrain, int ruleSet)
        {
            var sites = new List<SiteSpec>();
            var random = DeterministicRandom.ForSubject((ulong)(uint)seed, 0x5175E5);

            var candidates = BuildableCells(terrain);
            random.Shuffle(candidates);

            var budget = BudgetFor(tier, biome, ruleSet);
            int index = 0;

            // A fixed order over the budget keeps placement deterministic: a Dictionary's own order
            // is not guaranteed, and the keep must be placed first so it takes the best ground.
            foreach (var type in PlacementOrder)
            {
                if (!budget.TryGetValue(type, out int count)) continue;

                for (int i = 0; i < count; i++)
                {
                    var cell = TakeSpacedCell(candidates, sites);
                    if (cell == null) return sites; // Region is full; better a smaller region than an overlap.

                    sites.Add(new SiteSpec
                    {
                        SiteId = regionId + ":" + index,
                        Type = type,
                        Cell = cell.Value,
                        Tier = TierForSite(type, tier, ref random),
                        Level = LevelForSite(type, tier, ref random)
                    });

                    index++;
                }
            }

            return sites;
        }

        // -----------------------------------------------------------------
        // Passes: no site walled off
        // -----------------------------------------------------------------

        /// <summary>What a pass costs to cut through one cell of rock, and of water: rock first, and never far. Changing them moves the passes (a SharedContract bump).</summary>
        private const int PassRockCost = 3, PassWaterCost = 5;

        /// <summary>
        /// Cuts a pass to any site that water and rock have shut off from the keep (or, with no keep, the first site).
        ///
        /// <para>The terrain grows its patches with no thought for the ground between them, and in a few regions in a
        /// hundred (Volcanic and Highland most) a ridge or a lake runs edge to edge with sites on both sides. Everything
        /// that walks treats water and rock as closed: the walk on foot, the roads, the horde's packs on them, the
        /// server's walking floor. A player could not reach a region's lair (Detriot Wallabies r44, 2026-12-20).</para>
        ///
        /// <para>This runs after the sites are placed, so not one moves: their ids, cells and levels, and all that is
        /// stored against them, stay good. A region that was whole is not touched at all. The pass is two cells wide
        /// (a path of 2x2 squares), as a one-cell neck can close on foot once the client rounds the land's edges; it is
        /// the cheapest such path, cutting rock before it fills water. Integer costs and an index tie-break keep it the
        /// same on both sides.</para>
        /// </summary>
        private static void ConnectSites(TerrainClass[] terrain, List<SiteSpec> sites)
        {
            if (sites.Count < 2) return;

            var root = sites[0];
            foreach (var site in sites)
                if (site.Type == LocationType.Castle) { root = site; break; }

            var area = OpenAreas(terrain);
            bool cut = false;
            foreach (var site in sites)
            {
                int rootArea = area[At(root.Cell)];
                int siteArea = area[At(site.Cell)];
                if (siteArea == rootArea) continue;

                CutPass(terrain, area, rootArea, siteArea);
                area = OpenAreas(terrain);
                cut = true;
            }

            // A pass can leave a spur of rock or a lone cell of water that Tidy would have shaved; on foot a lone rock cell
            // stands as a little plateau. Shaving only opens ground, so it cannot close the pass or cover a site, and it runs
            // only where a pass was cut, so a whole region is still not touched.
            if (cut) Tidy(terrain, fillPinholes: false);
        }

        private static int At(GridCell cell) => (cell.Y * Width) + cell.X;

        private static bool IsOpen(TerrainClass terrain) => terrain != TerrainClass.Water && terrain != TerrainClass.Mountain;

        /// <summary>Numbers each four-way body of open ground from 1; closed cells are 0.</summary>
        private static int[] OpenAreas(TerrainClass[] terrain)
        {
            var area = new int[terrain.Length];
            var queue = new Queue<int>();
            int next = 0;
            for (int start = 0; start < terrain.Length; start++)
            {
                if (area[start] != 0 || !IsOpen(terrain[start])) continue;
                area[start] = ++next;
                queue.Enqueue(start);
                while (queue.Count > 0)
                {
                    int cell = queue.Dequeue();
                    int x = cell % Width, y = cell / Width;
                    if (x > 0) Spread(cell - 1);
                    if (x < Width - 1) Spread(cell + 1);
                    if (y > 0) Spread(cell - Width);
                    if (y < Height - 1) Spread(cell + Width);
                }

                void Spread(int cell)
                {
                    if (area[cell] != 0 || !IsOpen(terrain[cell])) return;
                    area[cell] = next;
                    queue.Enqueue(cell);
                }
            }
            return area;
        }

        /// <summary>
        /// The cheapest path of 2x2 squares from a square that touches <paramref name="from"/> to one that
        /// touches <paramref name="to"/>, every closed cell on it turned to land. A square is named by its lower-left cell.
        /// </summary>
        private static void CutPass(TerrainClass[] terrain, int[] area, int from, int to)
        {
            const int span = Width - 1, rows = Height - 1;
            int squares = span * rows;

            int Cell(int square, int corner) =>
                ((square / span) + (corner >> 1)) * Width + (square % span) + (corner & 1);

            int Cost(int square)
            {
                int cost = 0;
                for (int corner = 0; corner < 4; corner++)
                {
                    var here = terrain[Cell(square, corner)];
                    if (here == TerrainClass.Mountain) cost += PassRockCost;
                    else if (here == TerrainClass.Water) cost += PassWaterCost;
                }
                return cost;
            }

            bool Touches(int square, int which)
            {
                for (int corner = 0; corner < 4; corner++)
                    if (area[Cell(square, corner)] == which) return true;
                return false;
            }

            var distance = new int[squares];
            var cameFrom = new int[squares];
            var open = new SortedSet<(int Cost, int Square)>();
            for (int square = 0; square < squares; square++)
            {
                distance[square] = int.MaxValue;
                cameFrom[square] = -1;
                if (!Touches(square, from)) continue;
                distance[square] = Cost(square);
                open.Add((distance[square], square));
            }

            int reached = -1;
            while (open.Count > 0)
            {
                var (cost, square) = open.Min;
                open.Remove(open.Min);
                if (Touches(square, to)) { reached = square; break; }

                int x = square % span, y = square / span;
                if (x > 0) Step(square - 1);
                if (x < span - 1) Step(square + 1);
                if (y > 0) Step(square - span);
                if (y < rows - 1) Step(square + span);

                void Step(int next)
                {
                    int total = cost + 1 + Cost(next);
                    if (total >= distance[next]) return;
                    if (distance[next] != int.MaxValue) open.Remove((distance[next], next));
                    distance[next] = total;
                    cameFrom[next] = square;
                    open.Add((total, next));
                }
            }

            for (int square = reached; square >= 0; square = cameFrom[square])
                for (int corner = 0; corner < 4; corner++)
                {
                    int cell = Cell(square, corner);
                    if (!IsOpen(terrain[cell])) terrain[cell] = TerrainClass.Land;
                }
        }

        // -----------------------------------------------------------------
        // A region of a core world's path: the Riftborn's roads (design riftborn-world §6.1), the Underworld (underworld §5)
        // -----------------------------------------------------------------

        /// <summary>The least cells between two places of a road region while there is room: four have far more than a home's dozen.</summary>
        private const int RoadSpacing = 9;

        /// <summary>The least ground a road region may stand on. A wetter or rockier one gets a band of open land across its middle.</summary>
        private const int LeastRoadGround = 60;

        /// <summary>The kinds of a region's held places, in the order of their indexes, drawn from the land's own stream if they vary.</summary>
        private delegate List<LocationType> HeldKinds(ref DeterministicRandom random);

        /// <summary>
        /// The same ground as a home's with four places of its own: the lord's seat toward the far (east) side, three held
        /// places, and the way in from the west. Always all four, since the seat opens on the other three, and all on one body
        /// of ground that is nowhere a single cell wide: the client rounds the land's edges, and a one-cell neck could close
        /// on foot. Each world's random stream is its own (<paramref name="stream"/>), so nothing here moves a home region or the other world.
        /// </summary>
        private static RegionLayout GeneratePath(string regionId, int seed, ulong stream, TerrainClass[] terrain, int level, HeldKinds heldKinds)
        {
            var random = DeterministicRandom.ForSubject((ulong)(uint)seed, stream);
            var ground = WidestGround(terrain);
            if (ground.Count < LeastRoadGround)
            {
                for (int y = Height / 2 - 2; y <= Height / 2 + 1; y++)
                    for (int x = 0; x < Width; x++)
                        terrain[(y * Width) + x] = TerrainClass.Land;
                ground = WidestGround(terrain);
            }

            // In from the west: the westernmost cell, the one nearest the middle of that side.
            var entrance = ground[0];
            int farthest = 0;
            foreach (var cell in ground)
            {
                farthest = Math.Max(farthest, cell.X);
                if (cell.X < entrance.X || (cell.X == entrance.X && FromMiddle(cell) < FromMiddle(entrance))) entrance = cell;
            }
            ground.Remove(entrance);
            random.Shuffle(ground);

            var kinds = heldKinds(ref random);
            // The seat stands on the far third of the ground, the rest as far apart as the ground lets them.
            var seat = ground.Find(c => (c.X - entrance.X) * 3 >= (farthest - entrance.X) * 2);
            var cells = new List<GridCell>();
            for (int spacing = RoadSpacing; cells.Count < PathRules.Places && spacing >= 1; spacing--)
            {
                cells.Clear();
                cells.Add(seat);
                foreach (var cell in ground)
                {
                    if (cells.Count == PathRules.Places) break;
                    if (DistanceSquared(cell, entrance) * 2 < spacing * spacing) continue;
                    if (cells.TrueForAll(c => DistanceSquared(c, cell) >= spacing * spacing)) cells.Add(cell);
                }
            }

            var sites = new List<SiteSpec>();
            for (int i = 0; i < cells.Count; i++)
                sites.Add(new SiteSpec
                {
                    SiteId = $"{regionId}:{i}",
                    Type = i == PathRules.SeatIndex ? LocationType.Portal : kinds[i - 1],
                    Cell = cells[i],
                    // What the waves are asked for, as no table knows a tier above IV. The land's own tier is the region's.
                    Tier = RiftRules.HighestTier,
                    Level = level,
                });
            return new RegionLayout(Width, Height, terrain, sites, entrance: entrance);
        }

        private static int FromMiddle(GridCell cell) => Math.Abs(cell.Y - Height / 2);

        private static int DistanceSquared(GridCell a, GridCell b) =>
            (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y);

        /// <summary>
        /// The buildable cells of the largest body of dry ground that is two cells wide throughout: squares of 2x2 dry cells,
        /// each sharing a side with the next. In reading order.
        /// </summary>
        private static List<GridCell> WidestGround(TerrainClass[] terrain)
        {
            var seen = new bool[terrain.Length];   // a square is named by its lower-left cell

            bool Dry(int at) => terrain[at] == TerrainClass.Land || terrain[at] == TerrainClass.Forest;

            void Reach(int x, int y, List<int> body)
            {
                if (x < 0 || y < 0 || x >= Width - 1 || y >= Height - 1) return;
                int at = (y * Width) + x;
                if (seen[at] || !Dry(at) || !Dry(at + 1) || !Dry(at + Width) || !Dry(at + Width + 1)) return;
                seen[at] = true;
                body.Add(at);
            }

            var best = new List<int>();
            for (int start = 0; start < terrain.Length; start++)
            {
                var body = new List<int>();
                Reach(start % Width, start / Width, body);
                for (int i = 0; i < body.Count; i++)
                {
                    int x = body[i] % Width, y = body[i] / Width;
                    Reach(x - 1, y, body);
                    Reach(x + 1, y, body);
                    Reach(x, y - 1, body);
                    Reach(x, y + 1, body);
                }
                if (body.Count > best.Count) best = body;
            }

            var inside = new bool[terrain.Length];
            foreach (int at in best)
                inside[at] = inside[at + 1] = inside[at + Width] = inside[at + Width + 1] = true;
            var cells = new List<GridCell>();
            for (int at = 0; at < inside.Length; at++)
                if (inside[at] && RegionLayout.IsBuildable(terrain[at])) cells.Add(new GridCell(at % Width, at / Width));
            return cells;
        }

        private static readonly LocationType[] PlacementOrder =
        {
            LocationType.Castle,
            LocationType.Portal,
            LocationType.Dungeon,
            LocationType.NeutralHome,
            LocationType.ResourceNode,
            LocationType.Ruin,
            // Last, always: a region placed before camps existed keeps every site where it stood and
            // simply gains its camps on the ground left over.
            LocationType.Camp
        };

        private static List<GridCell> BuildableCells(TerrainClass[] terrain)
        {
            var cells = new List<GridCell>();
            for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                if (RegionLayout.IsBuildable(terrain[(y * Width) + x]))
                    cells.Add(new GridCell(x, y));
            }

            return cells;
        }

        /// <summary>Takes the first shuffled cell far enough from everything placed so far.</summary>
        private static GridCell? TakeSpacedCell(List<GridCell> candidates, List<SiteSpec> placed)
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                var cell = candidates[i];
                if (!IsClearOf(cell, placed)) continue;

                candidates.RemoveAt(i);
                return cell;
            }

            return null;
        }

        private static bool IsClearOf(GridCell cell, List<SiteSpec> placed)
        {
            for (int i = 0; i < placed.Count; i++)
            {
                var other = placed[i].Cell;
                int dx = cell.X - other.X;
                int dy = cell.Y - other.Y;
                if ((dx * dx) + (dy * dy) < MinimumSiteSpacing * MinimumSiteSpacing)
                    return false;
            }

            return true;
        }

        private static int TierForSite(LocationType type, int regionTier, ref DeterministicRandom random)
        {
            if (type == LocationType.Portal)
                return regionTier; // The region's hardest fight.

            if (type == LocationType.Dungeon)
                return random.Next(1, regionTier + 1); // Somewhere up to the region's own tier.

            if (type == LocationType.Camp)
                return 1; // The quick fight: a tier-1 run's waves and no boss, at the region's level.

            return regionTier;
        }

        private static int LevelForSite(LocationType type, int regionTier, ref DeterministicRandom random)
        {
            // Enemy level tracks the region's tier with a little spread, so neighbouring dungeons in
            // one region are not identical fights.
            int baseLevel = (regionTier * 5) - 4;      // tier 1 -> 1, tier 4 -> 16
            if (type == LocationType.Portal)
                return baseLevel + 4;

            return baseLevel + random.Next(0, 4);
        }
    }
}
