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
    /// <item>The curve (as retuned since Mike's Q7, 2026-12-06): enemy level 10 + depth/2, no cap (<see cref="Level"/>);
    /// wave tier II to depth 10, III to 20, then IV (<see cref="Tier"/>); modifiers 0 to depth 5, 1 to 20, 2 to 40, 3 to
    /// 80, then <see cref="MaxModifiers"/> (<see cref="ModifierCount"/>).</item>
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
        public const int MaxModifiers = 4;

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

        /// <summary>
        /// The enemies' level on leg <paramref name="depth"/>: 10 + d/2 (10 at 1, 15 at 10, 20 at 20, 30 at 40), no cap.
        /// Mike, 2026-12-07 (#12): a well-geared party at the level cap (30) pushes past depth 40, which is their even fight;
        /// past it the climb goes on for ever (enemy health is linear in level, so it never walls).
        /// </summary>
        public static int Level(int depth) => 10 + Math.Max(1, depth) / 2;

        /// <summary>The share of a run at its level and tier that leg 1 pays (<see cref="PayShare"/>).</summary>
        public const double FirstLegPayShare = 0.35;

        /// <summary>The depth from which a leg pays in full: the party cap's even fight (<see cref="Level"/> 30).</summary>
        public const int FullPayDepth = 40;

        /// <summary>
        /// The share of a run at its level and tier that leg <paramref name="depth"/> pays: its experience, gold, and the chance
        /// each planned piece and material is kept. 35% at leg 1, climbing evenly to all of it at <see cref="FullPayDepth"/>.
        /// Mike, 2026-12-20: the first co-op leg paid about two regions' experience and some 17 pieces with a Legendary each,
        /// because the curve starts at level 10 for a long cave. Glimmer, Geodes and a boss's influenced piece are not cut.
        /// </summary>
        public static double PayShare(int depth)
        {
            if (depth >= FullPayDepth) return 1.0;
            int d = Math.Max(1, depth);
            return FirstLegPayShare + (1.0 - FirstLegPayShare) * (d - 1) / (FullPayDepth - 1);
        }

        /// <summary>A leg's experience: <see cref="PayShare"/> of <paramref name="fullExperience"/>, a run at its level and tier.
        /// The claim and the pay shown before the fight both ask this, so they never disagree; gold follows from it.</summary>
        public static long PaidExperience(long fullExperience, int depth) => (long)Math.Round(fullExperience * PayShare(depth));

        /// <summary>
        /// The depths at which the delve's pieces reach each lowest gear tier (riftborn-world §8, D14: the same difficulty pays the
        /// same gear tier in both worlds). Tier 1 up to depth 34, as before.
        /// </summary>
        private static readonly (int Depth, int Tier)[] GearTierDepths =
            { (34, 1), (40, 2), (45, 3), (50, 4), (55, 5), (105, 6), (165, 7), (240, 8), (320, 9), (500, 10) };

        /// <summary>
        /// A piece's lowest gear tier on leg <paramref name="depth"/>: between two of <see cref="GearTierDepths"/> it takes the
        /// higher tier with a chance that grows with every depth (at 80, half way from 55 to 105, half the pieces have 6), so every
        /// leg pays a little better than the last. Asked per piece; no roll is made where nothing is in between.
        /// </summary>
        public static int LowestGearTier(int depth, Random random)
        {
            if (depth <= GearTierDepths[0].Depth) return 1;
            for (int i = 1; i < GearTierDepths.Length; i++)
            {
                var (to, tier) = GearTierDepths[i];
                if (depth >= to) continue;
                var (from, below) = GearTierDepths[i - 1];
                double share = (double)(depth - from) / (to - from);
                return random != null && random.NextDouble() < share ? tier : below;
            }
            return GearTierDepths[GearTierDepths.Length - 1].Tier;
        }

        /// <summary>The wave tier: II to depth 10, III to 20, then IV (the waves stop growing at IV; level does the rest).</summary>
        public static int Tier(int depth) => depth <= 10 ? 2 : depth <= 20 ? 3 : 4;

        /// <summary>A boss waits in this checkpoint's chamber: every 5th.</summary>
        public static bool IsBoss(int depth) => depth > 0 && depth % BossEvery == 0;

        /// <summary>The boss that ends a stratum: every 10th.</summary>
        public static bool IsStratumBoss(int depth) => depth > 0 && depth % LegsPerStratum == 0;

        /// <summary>The next boss at or after <paramref name="depth"/>.</summary>
        public static int NextBoss(int depth) => ((Math.Max(1, depth) + BossEvery - 1) / BossEvery) * BossEvery;

        /// <summary>How many elites guard the chamber: 2 to depth 10, 3 to 20, 4 to 40, then one more every 20, at most 8.</summary>
        public static int ChamberElites(int depth) =>
            depth <= 10 ? 2 : depth <= 20 ? 3 : depth <= 40 ? 4 : Math.Min(8, 5 + (depth - 41) / 20);

        /// <summary>How many modifiers a leg carries: 0 to 5, 1 to 20, 2 to 40, 3 to 80, then 4 (<see cref="MaxModifiers"/>).</summary>
        public static int ModifierCount(int depth) =>
            depth <= 5 ? 0 : depth <= 20 ? 1 : depth <= 40 ? 2 : depth <= 80 ? 3 : MaxModifiers;

        /// <summary>Plain stats, never irritating: the first modifier, from depth 6. Warded is shown as Hardened in the delve.</summary>
        public static readonly RiftMutator[] StatModifiers = { RiftMutator.Warded, RiftMutator.Hasted, RiftMutator.Splitting };

        /// <summary>Hazards to react to: the second modifier may be one (depth 21+), and a leg never has two.</summary>
        public static readonly RiftMutator[] ReactModifiers = { RiftMutator.Tremors, RiftMutator.CaveIn, RiftMutator.Unstable };

        /// <summary>Takes sight away: may roll from the third modifier on (depth 41+). Mike: Pitch Dark only past 40.</summary>
        public static readonly RiftMutator[] ControlModifiers = { RiftMutator.PitchDark };

        // The deep's hazards (Tremors, Cave-in), agreed with Mike 2026-12-07: slow and clearly warned, they hit enemies too,
        // their blow is a share of each one's own health (never scaled by depth), and they hold off while a boss winds up.
        // Allies do not dodge (they take the telegraphed half); revisit when the party dodges with the hero.
        public const float HazardWarningSeconds = 1.5f;
        public const float HazardHealthShare = 0.08f;
        public const float TremorEverySeconds = 15f;
        public const float TremorRadius = 3f;
        public const float CaveInEverySeconds = 10f;
        public const int CaveInLeastRocks = 2;
        public const int CaveInMostRocks = 3;
        public const float CaveInRockRadius = 1.1f;
        /// <summary>A rock lands this far from a hero at least, at most <see cref="CaveInFarthest"/>: near, never on one.</summary>
        public const float CaveInNearest = 1.6f;
        public const float CaveInFarthest = 4f;

        /// <summary>
        /// The leg's modifiers: the realm's order for the season, the first <see cref="ModifierCount"/> of it, so they stack
        /// as the delve goes down (depth 21 keeps depth 6's and adds one). Each place draws from what it may be: the first a
        /// stat (<see cref="StatModifiers"/>); the second a stat or a hazard (<see cref="ReactModifiers"/>); the third and fourth
        /// those or Pitch Dark (<see cref="ControlModifiers"/>). Never two hazards, never one twice. A place's pool depends only
        /// on the place, so a deeper leg never changes a shallower one's draw.
        /// </summary>
        public static List<RiftMutator> Modifiers(string realmId, int season, int depth)
        {
            var random = DeterministicRandom.ForSubject(
                Naming.Hash((realmId ?? "").ToLowerInvariant()),
                Naming.Hash($"delve-modifiers:{season}"));
            var chosen = new List<RiftMutator>();
            for (int place = 0; place < MaxModifiers; place++)
            {
                var pool = StatModifiers.ToList();
                if (place >= 1 && !chosen.Any(m => ReactModifiers.Contains(m))) pool.AddRange(ReactModifiers);
                if (place >= 2) pool.AddRange(ControlModifiers);
                pool.RemoveAll(chosen.Contains);
                chosen.Add(pool[random.Next(pool.Count)]);
            }
            return chosen.Take(ModifierCount(depth)).ToList();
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
