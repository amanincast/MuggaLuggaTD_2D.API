using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// The Warlord of the Marches, the boss of the long road's chapter V (docs/design/long-road.md §5.2, Unity repo): a war camp
    /// on the player's own land that only they see, pitched once the chapter's other steps are done. Always there to be fought,
    /// whoever has taken the land around them, and paid once.
    /// </summary>
    public static class MarchesRules
    {
        public const string Suffix = ":marches";

        /// <summary>He is fought on the open field, as any warlord.</summary>
        public const LocationType SiteType = LocationType.Camp;

        /// <summary>A tier II warlord's strength and pay.</summary>
        public const int BaseLevel = 11, Tier = 2;

        /// <summary>Chapter V's reward, with his fall: a piece of this rarity at <see cref="BaseLevel"/>, and a lure.</summary>
        public const Enums.ItemRarityTypes ChestRarity = Enums.ItemRarityTypes.Rare;
        public const TavernRules.LureStrength Lure = TavernRules.LureStrength.Major;

        /// <summary>
        /// The camp's id: "r12:marches". The region stands first, as in a wandering giver's "r12:npc1", so that
        /// <see cref="SiteSpec.RegionIdOf"/> finds it.
        /// </summary>
        public static string SiteId(string regionId) => regionId + Suffix;

        public static bool IsSiteId(string siteId) =>
            siteId != null && siteId.Length > Suffix.Length && siteId.EndsWith(Suffix, StringComparison.Ordinal);

        /// <summary>The level he is fought at after <paramref name="tries"/>: easier after losses, as a lair's warlord is.</summary>
        /// <param name="nextFight">For the fight not yet begun; otherwise for the one under way, the last of the tries.</param>
        public static int LevelAt(int tries, bool nextFight = false) => BaseLevel - HordeRules.EaseAfter(tries, nextFight);

        /// <summary>
        /// The region his camp stands in: <paramref name="current"/> for as long as the player holds it, so a company on its way
        /// finds it there. Otherwise the region they hold farthest from their capital that is not overrun, or their capital when
        /// that is all they have. Null with no land at all: he waits until there is some.
        /// </summary>
        public static string PickRegion(IReadOnlyList<WorldRegionData> regions, string userId, string current)
        {
            var mine = (regions ?? Array.Empty<WorldRegionData>()).Where(r => r != null && r.IsOwnedByPlayer(userId)).ToList();
            if (mine.Any(r => r.RegionId == current)) return current;

            var capital = mine.FirstOrDefault(r => r.IsCapital);
            return mine.Where(r => !r.IsCapital && !HordeRules.IsOverrun(r))
                       .OrderByDescending(r => capital == null ? 0 : HexCoord.Distance(r.Hex, capital.Hex))
                       .ThenBy(r => r.RegionId, StringComparer.Ordinal)
                       .FirstOrDefault()?.RegionId
                   ?? (capital ?? mine.OrderBy(r => r.RegionId, StringComparer.Ordinal).FirstOrDefault())?.RegionId;
        }

        /// <summary>
        /// What his kind, his name and his field are drawn from: the same on every try, and another next season or for another
        /// player. Not from the camp's id, which would give everyone the same field every season.
        /// </summary>
        public static string SeedKey(string realmId, int season, string userId) => $"marches|{realmId}|{season}|{userId}";

        /// <summary>One draw of his, by <paramref name="subject"/> ("arena", "kind", "name").</summary>
        public static ulong Draw(string seedKey, string subject) =>
            DeterministicRandom.ForSubject(Naming.Hash(seedKey ?? ""), Naming.Hash(subject)).NextUInt64();

        public static int ArenaSeed(string seedKey) => (int)(Draw(seedKey, "arena") & 0x7FFFFFFF);
    }
}
