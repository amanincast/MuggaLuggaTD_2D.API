using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>How hard a hunt is, against the place it opens.</summary>
    public enum HuntDifficulty
    {
        Easy = 0,
        AtLevel = 1,
        Hard = 2
    }

    /// <summary>A hunt the server rolled: the place it opens, at what level. Its tier is always the place's, so it pays and drops what
    /// that place does (§4.2); only the level, and with it the experience, moves.</summary>
    public sealed class HuntRoll
    {
        public string SiteId;
        public HuntDifficulty Difficulty;
        public int Level;
        public int Tier;
    }

    /// <summary>
    /// Hunts from the village (bases B3b, docs/design/bases.md §4.2, D19). In a bases region cleansed land is clear: its caves, ruins,
    /// camps and portals stand closed. The village offers three hunts, one per <see cref="HuntDifficulty"/>; taking one opens one of
    /// those places for that player alone until they clear it. Offered and open hunts share the three slots, and a slot fills again
    /// <see cref="Refill"/> after its hunt is cleared or dropped, so nobody shops for loot. The server rolls them and keeps them.
    /// </summary>
    public static class HuntRules
    {
        /// <summary>One slot per difficulty.</summary>
        public const int Slots = 3;

        /// <summary>How long a slot stands empty after its hunt was cleared or dropped.</summary>
        public static readonly TimeSpan Refill = TimeSpan.FromMinutes(10);

        /// <summary>How far an easy hunt's level sits below its place's, and a hard one's above it *(tune)*.</summary>
        public const int EasyLevelsBelow = 3;
        public const int HardLevelsAbove = 4;

        /// <summary>The slot's difficulty: slot 0 is easy, 1 at the region's level, 2 hard.</summary>
        public static HuntDifficulty DifficultyOf(int slot) => (HuntDifficulty)Math.Max(0, Math.Min(Slots - 1, slot));

        /// <summary>
        /// Whether this region's village offers hunts to <paramref name="userId"/>: a bases region they hold, cleansed (its village
        /// stands, so the horde is gone).
        /// </summary>
        public static bool IsOffered(WorldRegionData region, RegionLayout layout, string userId) =>
            WorldRuleSets.IsBases(region)
            && region.IsOwnedByPlayer(userId)
            && !HordeRules.IsOverrun(region)
            && HordeRules.StandingVillage(region, layout) != null;

        /// <summary>The places a hunt may open: every fightable place of the land that stands.</summary>
        public static List<SiteSpec> Places(WorldRegionData region, RegionLayout layout) =>
            HordeRules.StandingSites(region, layout).Where(s => s.IsFightable).ToList();

        /// <summary>
        /// Rolls the hunt for a slot: a place of the land none of <paramref name="inUse"/> holds, at the slot's difficulty. Seeded by
        /// the realm, the player, the region (with its seed, as ids repeat every season), the slot and how many rolls it has had, so
        /// asking again never re-rolls. Null when every place is in use.
        /// </summary>
        public static HuntRoll Roll(string realmId, string userId, WorldRegionData region, RegionLayout layout, int slot, int rollNumber,
            IEnumerable<string> inUse)
        {
            var taken = new HashSet<string>(inUse ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            var places = Places(region, layout).Where(s => !taken.Contains(s.SiteId)).OrderBy(s => s.SiteId, StringComparer.Ordinal).ToList();
            if (places.Count == 0) return null;

            var random = DeterministicRandom.ForSubject(
                Naming.Hash("hunt:" + realmId + ":" + userId),
                Naming.Hash(region.RegionId + ":" + region.Seed + ":" + slot + ":" + rollNumber));
            var place = places[random.Next(places.Count)];
            var difficulty = DifficultyOf(slot);
            return new HuntRoll
            {
                SiteId = place.SiteId,
                Difficulty = difficulty,
                Level = LevelOf(place.Level, difficulty),
                Tier = place.Tier
            };
        }

        /// <summary>A hunt's level, from its place's.</summary>
        public static int LevelOf(int placeLevel, HuntDifficulty difficulty) =>
            difficulty == HuntDifficulty.Easy ? Math.Max(1, placeLevel - EasyLevelsBelow)
            : difficulty == HuntDifficulty.Hard ? placeLevel + HardLevelsAbove
            : Math.Max(1, placeLevel);

        /// <summary>When an emptied slot fills again.</summary>
        public static DateTime RefillAt(DateTime emptiedAtUtc) => emptiedAtUtc + Refill;
    }

    /// <summary>
    /// Whether a place stands open to a player (bases §8: "one IsOpen that auto mode, quests and the cards all ask"). In a bases region
    /// cleansed land is clear (D15): a cave, ruin, camp or portal is open only while the horde holds the land (it is fought to
    /// reclaim it) or the player has an open hunt there. Trouble that has settled opens its place too, to the land's owner alone
    /// (B3c, <see cref="TroubleRules"/>). Realms on today's rules are unchanged: every place is open.
    /// </summary>
    public static class UnrestRules
    {
        /// <summary>
        /// Whether a place stands open to <paramref name="userId"/> at <paramref name="now"/>: as <see cref="IsOpen(WorldRegionData, SiteSpec, ICollection{string})"/>,
        /// or a settled trouble stands there and the land is theirs.
        /// </summary>
        public static bool IsOpen(WorldRegionData region, SiteSpec site, string userId, ICollection<string> myOpenHunts, DateTime now) =>
            IsOpen(region, site, myOpenHunts)
            || (site != null && region != null && !string.IsNullOrEmpty(userId) && region.IsOwnedByPlayer(userId)
                && TroubleRules.SettledAt(region, site.SiteId, now) != null);

        /// <summary>
        /// Whether a place stands open, leaving trouble out: a horde's land, the wild middle or the player's open hunt. Auto mode asks
        /// this one, so a company on ROAM never fights trouble (it is the owner's to clear, and GUARD takes it on in B3d).
        /// </summary>
        public static bool IsOpen(WorldRegionData region, SiteSpec site, ICollection<string> myOpenHunts)
        {
            if (site == null) return false;
            if (!WorldRuleSets.IsBases(region) || !site.IsFightable) return true;
            // The wild middle is not cleansed land: nobody holds it, and its places are always awake (bases B2, §3).
            if (!WorldRuleSets.IsInhabitable(region)) return true;
            if (HordeRules.IsOverrun(region)) return true;
            return myOpenHunts != null && myOpenHunts.Contains(site.SiteId);
        }
    }
}
