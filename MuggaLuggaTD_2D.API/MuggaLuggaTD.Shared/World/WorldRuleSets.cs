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
    }
}
