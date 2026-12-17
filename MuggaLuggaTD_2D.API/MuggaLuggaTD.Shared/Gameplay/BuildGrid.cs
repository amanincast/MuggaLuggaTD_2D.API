using System;
using System.Collections.Generic;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>What a square of a region lets stand on it.</summary>
    public enum BuildGround
    {
        Open = 0,

        /// <summary>A road: only a gate or a trap may stand on it, so a wall closes it with a gate.</summary>
        Road = 1,

        Blocked = 2
    }

    /// <summary>
    /// The squares of a region that can be built on (bases B4, docs/design/bases.md §5, Unity repo): three to a side of each
    /// region cell, each two fight cells wide, counted from the bottom left. Worked out from the region's seed and its
    /// neighbours' places, so the server refuses exactly what the client greys out; nothing of it is stored.
    ///
    /// <para>Woods are open ground: the trees are cleared under what is built.</para>
    /// </summary>
    public sealed class BuildGrid
    {
        public const int SquaresPerCell = 3;
        public const int Width = RegionGenerator.Width * SquaresPerCell;
        public const int Height = RegionGenerator.Height * SquaresPerCell;

        /// <summary>Squares along the region's edge left clear, so whoever comes in from next door does not arrive inside a wall.</summary>
        public const int EdgeClear = 4;

        private readonly BuildGround[] _ground = new BuildGround[Width * Height];

        /// <summary>The square before the Keep's door, in the middle of its cell.</summary>
        public GridCell KeepDoor { get; private set; }

        private BuildGrid() { }

        /// <summary>A region's squares. <paramref name="regionAt"/> says whether the world has a region at a hex: a road leads out to each.</summary>
        public static BuildGrid For(WorldRegionData region, Func<HexCoord, bool> regionAt)
        {
            if (region == null) return null;
            var roads = RegionRoadNetwork.For(region, regionAt);
            var layout = roads.Layout;
            var grid = new BuildGrid();

            foreach (var path in roads.SitePaths) grid.LayRoad(path);
            foreach (var exit in roads.Exits) grid.LayRoad(exit.Path);

            for (int y = 0; y < Height; y++)
                for (int x = 0; x < Width; x++)
                {
                    var land = layout.TerrainAt(x / SquaresPerCell, y / SquaresPerCell);
                    if (land == TerrainClass.Water || land == TerrainClass.Mountain
                        || x < EdgeClear || y < EdgeClear || x >= Width - EdgeClear || y >= Height - EdgeClear)
                        grid.Block(x, y);
                }

            foreach (var site in layout.Sites)
            {
                var middle = MiddleOf(site.Cell);
                if (site.Type == LocationType.Castle)
                {
                    grid.KeepDoor = middle;
                    foreach (var square in KeepSquares(middle)) grid.Block(square.X, square.Y);
                    continue;
                }
                // Its own cell and the square round it, whether it is awake or not: a hunt or trouble may open there later.
                for (int dy = -2; dy <= 2; dy++)
                    for (int dx = -2; dx <= 2; dx++)
                        grid.Block(middle.X + dx, middle.Y + dy);
            }
            return grid;
        }

        /// <summary>The middle square of a region cell.</summary>
        public static GridCell MiddleOf(GridCell cell) =>
            new GridCell((cell.X * SquaresPerCell) + 1, (cell.Y * SquaresPerCell) + 1);

        /// <summary>The squares the Keep takes: two to each side of its door, one before it and two behind.</summary>
        public static IEnumerable<GridCell> KeepSquares(GridCell door)
        {
            for (int y = -1; y <= 2; y++)
                for (int x = -2; x <= 2; x++) yield return new GridCell(door.X + x, door.Y + y);
        }

        private static bool Has(int x, int y) => x >= 0 && y >= 0 && x < Width && y < Height;

        public BuildGround GroundAt(int x, int y) => Has(x, y) ? _ground[(y * Width) + x] : BuildGround.Blocked;

        private void Block(int x, int y)
        {
            if (Has(x, y)) _ground[(y * Width) + x] = BuildGround.Blocked;
        }

        /// <summary>
        /// The squares from the middle of each cell to the middle of the next, one wide. A slanting stretch is not thickened,
        /// or no gate, two squares long, could close it.
        /// </summary>
        private void LayRoad(IReadOnlyList<GridCell> path)
        {
            for (int i = 0; i < path.Count; i++)
            {
                var at = MiddleOf(path[i]);
                var next = MiddleOf(path[Math.Min(i + 1, path.Count - 1)]);
                int dx = Math.Sign(next.X - at.X), dy = Math.Sign(next.Y - at.Y);
                for (int step = 0; step < SquaresPerCell; step++)
                    _ground[((at.Y + (dy * step)) * Width) + at.X + (dx * step)] = BuildGround.Road;
            }
        }
    }
}
