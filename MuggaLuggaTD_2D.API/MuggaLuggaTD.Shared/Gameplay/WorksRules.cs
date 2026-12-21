using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>A work founded in a region, as the world map carries it (<see cref="WorldRegionData.Works"/>): enough to draw it and hire for it.</summary>
    [Serializable]
    public class FoundedWork
    {
        /// <summary>Its site id (<see cref="WorksRules.SiteIdOf"/>).</summary>
        public string Id;

        public BuildKind Kind;

        /// <summary>Its square on the region's build grid (<see cref="BuildGrid"/>).</summary>
        public int X, Y;

        /// <summary>As on <see cref="BuiltPiece"/>: the level from <see cref="LevelFromUtcTicks"/> on, one lower before.</summary>
        public int Level = 1;

        public long LevelFromUtcTicks;

        /// <summary>When it was broken; 0 while whole. Its workers are paid up to then, and again from its mending.</summary>
        public long BrokenAtUtcTicks;
    }

    /// <summary>
    /// Works in a bases realm (B6, docs/design/bases.md §5.1, Unity repo): farms, mines, quarries, timber stands and trapping
    /// grounds that the holder founds with gold and raises with goods, in place of the resource sites the land used to have.
    ///
    /// <para><b>A work is a site of its own,</b> kept apart from the land's (<see cref="RegionLayout.Works"/>), so nothing
    /// generated from the seed moves when one is founded: not a road, a pack or a held site. Its id carries its trade, so
    /// everything that asks a resource site its trade (<see cref="ResourceNodeRules.TradeOf"/>) gets the right one, even after
    /// it was taken down.</para>
    /// </summary>
    public static class WorksRules
    {
        /// <summary>The most land a work's surroundings lift it by (D: up to +25%).</summary>
        public const int MostFitBonus = 25;

        /// <summary>How far round its cell a work looks for its land, in region cells.</summary>
        public const int FitReach = 2;

        private const int SquaresPerCell = BuildGrid.SquaresPerCell;

        public static bool IsWork(BuildKind kind) => BuildingRules.Of(kind)?.Group == BuildGroup.Work;

        /// <summary>The trade a kind of work is worked by.</summary>
        public static ResourceTrade? TradeOf(BuildKind kind) => BuildingRules.Of(kind)?.Trade;

        // ------------------------------------------------ how many

        /// <summary>
        /// How many works a region may hold: 5 at Keep level 1, one of each trade, then one more a level, 9 at level 5 (Mike, 2026-12-21:
        /// chapter V founds one of each; it was 2 to 6, D30).
        /// </summary>
        public static int Cap(int keepLevel) => Math.Max(1, Math.Min(FortifyRules.MaxLevel, keepLevel)) + 4;

        public static int CountIn(IEnumerable<BuiltPiece> pieces) => (pieces ?? Enumerable.Empty<BuiltPiece>()).Count(p => IsWork(p.Kind));

        /// <summary>Why one more work cannot be founded in a region, in words for the player; null when it can.</summary>
        /// <param name="keepWaits">The Keep can't be raised now (chapter V's lock, <see cref="RoadRules.BuildLock"/>): say what can be done instead.</param>
        public static string Refuses(WorldRegionData region, IEnumerable<BuiltPiece> pieces, int founding = 1, bool keepWaits = false)
        {
            int cap = Cap(BuildingRules.KeepLevelOf(region));
            return CountIn(pieces) + founding <= cap ? null
                : keepWaits ? $"This region holds {cap} works. Take one down, or found it on other land you hold."
                : cap >= Cap(FortifyRules.MaxLevel) ? $"A region holds no more than {cap} works."
                : $"The Keep allows {cap} works here. Raise it for more.";
        }

        /// <summary>
        /// Whether a work of this kind founded in a region comes free. Under the old rules (<see cref="FirstStepsRules.IsLegacy"/>): the
        /// capital's first work, while <see cref="FirstStepsRules.FreeWork"/> is unused. Otherwise the first of each trade, anywhere
        /// (<see cref="FirstStepsRules.FreeWorkKey"/>). The server decides; the client only shows it.
        /// </summary>
        public static bool FreeWorkDue(WorldRegionData region, BuildKind kind, ICollection<string> marks)
        {
            if (region == null || !(TradeOf(kind) is ResourceTrade trade)) return false;
            marks = marks ?? Array.Empty<string>();
            return FirstStepsRules.IsLegacy(marks) ? region.IsCapital && !marks.Contains(FirstStepsRules.FreeWork)
                : !marks.Contains(FirstStepsRules.FreeWorkKey(trade));
        }

        /// <summary>The mark a free work writes, by the rules the player is under.</summary>
        public static string FreeWorkMark(BuildKind kind, ICollection<string> marks) =>
            FirstStepsRules.IsLegacy(marks) || !(TradeOf(kind) is ResourceTrade trade) ? FirstStepsRules.FreeWork : FirstStepsRules.FreeWorkKey(trade);

        /// <summary>The land a kind of work is best beside, in words: "water", "mountains".</summary>
        public static string LandOf(BuildKind kind)
        {
            switch (TradeOf(kind))
            {
                case ResourceTrade.Farmer: return "water";
                case ResourceTrade.Miner:
                case ResourceTrade.Quarrier: return "mountains";
                case ResourceTrade.Forester: return "woods";
                default: return "woods or marsh";
            }
        }

        /// <summary>How many workers a work takes at a level: 2, and one more a level.</summary>
        public static int PlacesAt(int level) => 1 + Math.Max(1, level);

        // ------------------------------------------------ fitting land

        /// <summary>Whether a region cell is the land a kind of work fits beside.</summary>
        public static bool Fits(BuildKind kind, TerrainClass terrain, BiomeType biome)
        {
            switch (TradeOf(kind))
            {
                case ResourceTrade.Miner:
                case ResourceTrade.Quarrier: return terrain == TerrainClass.Mountain;
                case ResourceTrade.Forester: return terrain == TerrainClass.Forest;
                case ResourceTrade.Farmer: return terrain == TerrainClass.Water;
                // There is no marsh on the ground: in a swamp its water is the marsh.
                case ResourceTrade.Trapper: return terrain == TerrainClass.Forest || (biome == BiomeType.Swamp && terrain == TerrainClass.Water);
                default: return false;
            }
        }

        /// <summary>
        /// What its surroundings add to a work's output, in whole percent: the share of the region cells round its own that are
        /// its land, of <see cref="MostFitBonus"/>. Worked out from the seed's ground every time, never stored.
        /// </summary>
        public static int FitBonus(RegionLayout layout, BiomeType biome, BuildKind kind, int squareX, int squareY)
        {
            if (layout == null || !IsWork(kind)) return 0;
            int cx = squareX / SquaresPerCell, cy = squareY / SquaresPerCell, around = 0, fitting = 0;
            for (int dy = -FitReach; dy <= FitReach; dy++)
                for (int dx = -FitReach; dx <= FitReach; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    around++;
                    // Off the edge reads as water (RegionLayout.TerrainAt), which would lift a farm by the border: not counted.
                    int x = cx + dx, y = cy + dy;
                    if (x < 0 || y < 0 || x >= layout.Width || y >= layout.Height) continue;
                    if (Fits(kind, layout.TerrainAt(x, y), biome)) fitting++;
                }
            return around == 0 ? 0 : fitting * MostFitBonus / around;
        }

        // ------------------------------------------------ the work as a site

        /// <summary>
        /// A work's site id: "{region}:b{piece}t{placed}-{trade}". It names its region like every site id, the moment it was
        /// placed so a number given again after the land was lost names another work, and its trade so the goods its workers
        /// gathered are known when it is gone.
        /// </summary>
        public static string SiteIdOf(string regionId, BuiltPiece piece)
        {
            var trade = TradeOf(piece.Kind) ?? ResourceTrade.Miner;
            long placed = piece.PlacedAtUtcTicks / TimeSpan.TicksPerSecond;
            return string.Format(CultureInfo.InvariantCulture, "{0}:b{1}t{2}-{3}", regionId, piece.Id, placed, (int)trade);
        }

        /// <summary>The trade a work's site id carries, or null when it is not a work's.</summary>
        public static ResourceTrade? TradeIn(string siteId)
        {
            if (!IsWorkId(siteId)) return null;
            int dash = siteId.LastIndexOf('-');
            return int.TryParse(siteId.Substring(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int trade)
                   && Enum.IsDefined(typeof(ResourceTrade), (short)trade) ? (ResourceTrade)trade : (ResourceTrade?)null;
        }

        /// <summary>Whether a site id names a founded work.</summary>
        public static bool IsWorkId(string siteId)
        {
            if (string.IsNullOrEmpty(siteId)) return false;
            int colon = siteId.LastIndexOf(':');
            return colon > 0 && colon + 1 < siteId.Length && siteId[colon + 1] == 'b' && siteId.IndexOf('-', colon) > colon;
        }

        /// <summary>What the map carries of a region's works.</summary>
        public static List<FoundedWork> WorksOf(string regionId, IEnumerable<BuiltPiece> pieces) =>
            (pieces ?? Enumerable.Empty<BuiltPiece>()).Where(p => IsWork(p.Kind)).OrderBy(p => p.Id).Select(p => new FoundedWork
            {
                Id = SiteIdOf(regionId, p), Kind = p.Kind, X = p.X, Y = p.Y, Level = p.Level, LevelFromUtcTicks = p.LevelFromUtcTicks,
                BrokenAtUtcTicks = p.BrokenAtUtcTicks
            }).ToList();

        public static FoundedWork Find(WorldRegionData region, string siteId) =>
            region?.Works?.FirstOrDefault(w => string.Equals(w.Id, siteId, StringComparison.Ordinal));

        /// <summary>The level a work stands at now, as <see cref="BuildingRules.LevelAt"/>.</summary>
        public static int LevelAt(FoundedWork work, DateTime now) => BuildingRules.LevelAt(work.Level, work.LevelFromUtcTicks, now);

        /// <summary>The cell a work stands in, as a site.</summary>
        public static GridCell CellOf(FoundedWork work) => new GridCell(work.X / SquaresPerCell, work.Y / SquaresPerCell);

        /// <summary>The works as sites, for <see cref="RegionLayout.Works"/>.</summary>
        public static List<SiteSpec> SitesOf(WorldRegionData region) =>
            (region?.Works ?? new List<FoundedWork>()).Select(w => new SiteSpec
            {
                SiteId = w.Id, Type = LocationType.ResourceNode, Cell = CellOf(w), Tier = region.Tier, Level = 1
            }).ToList();

        /// <summary>
        /// The one work in a region whose diggers turn up Glimmer: its first mine or quarry still standing (§5.1). Null when it
        /// has none.
        /// </summary>
        public static string GlimmerWork(WorldRegionData region) =>
            region?.Works?.Where(w => w.Kind == BuildKind.Mine || w.Kind == BuildKind.Quarry)
                .OrderBy(w => PieceIdOf(w.Id)).Select(w => w.Id).FirstOrDefault();

        private static int PieceIdOf(string siteId)
        {
            int colon = siteId.LastIndexOf(':'), t = siteId.IndexOf('t', colon);
            return t > colon + 2 && int.TryParse(siteId.Substring(colon + 2, t - colon - 2), NumberStyles.None, CultureInfo.InvariantCulture, out int id)
                ? id : int.MaxValue;
        }
    }
}
