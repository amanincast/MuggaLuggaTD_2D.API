namespace MuggaLuggaTD.Shared.World
{
    /// <summary>
    /// Which rules a region is played by (bases, docs/design/bases.md §8). Every region carries it, since the server reads
    /// regions one at a time and most callers generate from one. The blob writes it for <see cref="Bases"/> only: absent means
    /// <see cref="Today"/>, as in every world made before bases.
    /// </summary>
    public static class WorldRuleSets
    {
        /// <summary>Regions as they have always been: their villages and resource sites found, raids, sieges, garrisons.</summary>
        public const int Today = 1;

        /// <summary>The region is the base: one village, no resource sites until somebody founds them.</summary>
        public const int Bases = 2;

        /// <summary>The set a stored or configured number means. Anything unknown is <see cref="Today"/>, which changes nothing.</summary>
        public static int Read(int stored) => stored == Bases ? Bases : Today;

        public static bool IsBases(WorldRegionData region) => region != null && region.RuleSet == Bases;

        /// <summary>
        /// How many rings out from the centre are uninhabitable in a bases world (bases §3, D3): the middle 19 regions. Nobody
        /// claims, builds or guards there; it is hard land, for levelling and loot.
        /// </summary>
        public const int UninhabitableRing = 2;

        /// <summary>How far a hex is from the centre of the map: its ring, 0 at the centre.</summary>
        public static int Ring(HexCoord hex) => HexCoord.Distance(new HexCoord(0, 0), hex);

        /// <summary>
        /// Whether anybody may hold this region: every region but a bases world's middle (bases §3). The one question
        /// everything that picks land asks: claiming, guarding, building, seats, factions, the Guided Path. Read from the
        /// hex and the stamped rule set, never stored.
        /// </summary>
        public static bool IsInhabitable(WorldRegionData region) =>
            region == null || !IsBases(region) || Ring(region.Hex) > UninhabitableRing;

        /// <summary>The words for anything refused in the middle; null where the land may be held.</summary>
        public const string UninhabitableWords = "Nobody can hold the wild middle of the map: it is too dangerous to settle.";

        public static string WhyUninhabitable(WorldRegionData region) => IsInhabitable(region) ? null : UninhabitableWords;
    }
}
