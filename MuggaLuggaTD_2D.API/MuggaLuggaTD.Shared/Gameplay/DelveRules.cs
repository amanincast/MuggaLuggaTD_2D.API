using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// The Earth Kingdom's endless delve (design earth-kingdom §5, queue earth-kingdom #3): what every depth is. Pure
    /// functions of the depth (and, for the modifiers, the realm and the season), so the server's encounter and the
    /// client's fight cannot disagree, and everyone in a realm faces the same depth 23.
    /// <list type="bullet">
    /// <item><b>Depth</b> counts checkpoints. <b>Leg n</b> runs from checkpoint n−1 to n: one cave fight ending in the
    /// checkpoint's chamber. Clearing it reaches checkpoint n. A player may start from any checkpoint they have reached
    /// (0 is the gate).</item>
    /// <item>Every 5th checkpoint is a <b>boss</b>; every 10th ends a <b>stratum</b> (a look and a roster; four looks, then
    /// they come round again "Deeper", then "Deepest", Cowork 23f2).</item>
    /// <item>The curve (Mike's Q7, 2026-12-06): enemy level 8 + 2 per depth, no cap; wave tier II to depth 5, III to 10,
    /// then IV; modifiers 0, then 1 (6-10), 2 (11-20), 3 (21-30), one more every 10 after, at most 6.</item>
    /// </list>
    /// </summary>
    public static class DelveRules
    {
        /// <summary>The land the delve is in.</summary>
        public const OtherWorld World = OtherWorld.Earth;

        /// <summary>The kind of place a leg is: a dungeon, so the fight is a cave (<c>ArenaLevelTypes.For</c>).</summary>
        public const LocationType SiteType = LocationType.Dungeon;

        public const int LegsPerStratum = 10;
        public const int BossEvery = 5;
        public const int StrataLooks = 4;
        public const int MaxModifiers = 6;

        // -----------------------------------------------------------------
        // Ids
        // -----------------------------------------------------------------

        /// <summary>Leg <paramref name="depth"/>'s site: "world:earth:14", a place in the other world (its id is its seed).</summary>
        public static string SiteId(int depth) => OtherWorldRules.SiteId(World, depth);

        public static bool IsSiteId(string siteId) => TryParseSiteId(siteId, out _);

        /// <summary>The depth a leg's site names; false for anything else.</summary>
        public static bool TryParseSiteId(string siteId, out int depth)
        {
            depth = 0;
            if (!OtherWorldRules.TryParse(siteId, out var world) || world != World) return false;
            var place = OtherWorldRules.PlaceOf(siteId);
            if (place == null || place.Value < 1) return false;
            depth = place.Value;
            return true;
        }

        // -----------------------------------------------------------------
        // A depth
        // -----------------------------------------------------------------

        /// <summary>The enemies' level on leg <paramref name="depth"/>: 8 + 2d (10 at 1, 18 at 5, 28 at 10), no cap.</summary>
        public static int Level(int depth) => 8 + 2 * Math.Max(1, depth);

        /// <summary>The wave tier: II to depth 5, III to 10, then IV (the waves stop growing at IV; level does the rest).</summary>
        public static int Tier(int depth) => depth <= 5 ? 2 : depth <= 10 ? 3 : 4;

        /// <summary>A boss waits in this checkpoint's chamber: every 5th.</summary>
        public static bool IsBoss(int depth) => depth > 0 && depth % BossEvery == 0;

        /// <summary>The boss that ends a stratum: every 10th.</summary>
        public static bool IsStratumBoss(int depth) => depth > 0 && depth % LegsPerStratum == 0;

        /// <summary>The next boss at or after <paramref name="depth"/>.</summary>
        public static int NextBoss(int depth) => ((Math.Max(1, depth) + BossEvery - 1) / BossEvery) * BossEvery;

        /// <summary>How many elites guard the chamber: 2 to depth 5, 3 to 10, then one more every 5 (4 at 11-15), at most 8.</summary>
        public static int ChamberElites(int depth) =>
            depth <= 5 ? 2 : depth <= 10 ? 3 : Math.Min(8, 4 + (depth - 11) / 5);

        /// <summary>How many modifiers a leg carries: 0 to 5, 1 to 10, 2 to 20, 3 to 30, one more every 10, at most 6.</summary>
        public static int ModifierCount(int depth) =>
            depth <= 5 ? 0 : depth <= 10 ? 1 : depth <= 20 ? 2 : Math.Min(MaxModifiers, 3 + (depth - 21) / 10);

        /// <summary>
        /// The leg's modifiers: the realm's order for the season, the first <see cref="ModifierCount"/> of it, so they stack
        /// as the delve goes down (depth 11 keeps depth 6's and adds one). The rift mutators for now (the deep's own come
        /// with queue #12); Starless is left out, as in rifts.
        /// </summary>
        public static List<RiftMutator> Modifiers(string realmId, int season, int depth)
        {
            var pool = RiftRules.RiftRolledMutators.ToList();
            var random = DeterministicRandom.ForSubject(
                Naming.Hash((realmId ?? "").ToLowerInvariant()),
                Naming.Hash($"delve-modifiers:{season}"));
            random.Shuffle(pool);
            return pool.Take(Math.Min(pool.Count, ModifierCount(depth))).ToList();
        }

        // -----------------------------------------------------------------
        // Strata (Cowork 23d, 23f, 23f2)
        // -----------------------------------------------------------------

        /// <summary>The stratum a depth is in: 1 for 1-10, 2 for 11-20, and so on without end.</summary>
        public static int Stratum(int depth) => (Math.Max(1, depth) - 1) / LegsPerStratum + 1;

        public static int FirstOf(int stratum) => (Math.Max(1, stratum) - 1) * LegsPerStratum + 1;
        public static int LastOf(int stratum) => Math.Max(1, stratum) * LegsPerStratum;

        /// <summary>Which of the four looks a stratum wears: 0 Upper Workings, 1 Glimmer Deeps, 2 Sunken Kingdom, 3 Molten Root.</summary>
        public static int Look(int stratum) => (Math.Max(1, stratum) - 1) % StrataLooks;

        /// <summary>How many times the looks have come round: 0 the first, 1 "Deeper", 2 or more "Deepest".</summary>
        public static int Pass(int stratum) => (Math.Max(1, stratum) - 1) / StrataLooks;

        private static readonly string[] LookNames = { "The Upper Workings", "The Glimmer Deeps", "The Sunken Kingdom", "The Molten Root" };
        private static readonly string[] BossNames = { "the Foreman", "the Crystal Matriarch", "the Deposed King's Champion", "the Heart Wyrm" };

        /// <summary>"The Glimmer Deeps"; "The Upper Workings, Deeper" on the second pass; ", Deepest" after.</summary>
        public static string StratumName(int stratum)
        {
            string name = LookNames[Look(stratum)];
            int pass = Pass(stratum);
            return pass == 0 ? name : name + (pass == 1 ? ", Deeper" : ", Deepest");
        }

        /// <summary>The boss that ends a stratum: "the Foreman"; "the Elder Foreman" a pass later; "the Ancient Foreman" after.</summary>
        public static string StratumBossName(int stratum)
        {
            string name = BossNames[Look(stratum)];
            int pass = Pass(stratum);
            return pass == 0 ? name : name.Replace("the ", pass == 1 ? "the Elder " : "the Ancient ");
        }

        /// <summary>"I", "II", ... the stratum's number as the Shaft writes it.</summary>
        public static string Numeral(int number)
        {
            if (number <= 0) return "0";
            var values = new[] { 1000, 900, 500, 400, 100, 90, 50, 40, 10, 9, 5, 4, 1 };
            var symbols = new[] { "M", "CM", "D", "CD", "C", "XC", "L", "XL", "X", "IX", "V", "IV", "I" };
            var text = new System.Text.StringBuilder();
            for (int i = 0; i < values.Length; i++)
                while (number >= values[i]) { text.Append(symbols[i]); number -= values[i]; }
            return text.ToString();
        }

        // -----------------------------------------------------------------
        // Starting a leg
        // -----------------------------------------------------------------

        /// <summary>
        /// Why leg <paramref name="depth"/> cannot be begun, or null: the land must be open, the leg's start must be a
        /// checkpoint reached (any up to <paramref name="deepest"/>; 0 is the gate), and the company must be abroad in the
        /// Earth Kingdom and at rest.
        /// </summary>
        public static string WhyNotBegin(int depth, int deepest, bool unlocked, string companyName, string companyWorld,
            CompanyState state)
        {
            if (!unlocked) return "The way below is sealed.";
            if (depth < 1) return "There is no such leg.";
            if (depth - 1 > Math.Max(0, deepest))
                return $"You have not reached checkpoint {depth - 1} yet. Your deepest is {Math.Max(0, deepest)}.";
            if (string.IsNullOrEmpty(companyName)) return "Send a company through the portal first.";
            if (!string.Equals(companyWorld, OtherWorldRules.Key(World), StringComparison.Ordinal))
                return $"{companyName} is not in the Earth Kingdom. Send it through the portal first.";
            if (state != CompanyState.Abroad) return $"{companyName} is not ready to descend.";
            return null;
        }
    }
}
