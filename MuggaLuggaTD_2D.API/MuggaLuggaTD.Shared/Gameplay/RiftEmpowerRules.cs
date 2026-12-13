using System;
using System.Collections.Generic;
using System.Linq;
using Enums;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// Empowering a Great Rift fight (Mike, 2026-12-12): before going in, a player may spend Dark crystals to make the fight
    /// harder and its win worth more. A dial from 0 to <see cref="MaxLevel"/>: each level adds the same to the enemies, the
    /// Breach a win takes (which is the player's own contribution) and the pay, and costs more than the last.
    ///
    /// <para>Paid on every entry, starting again included, and gone if the fight is lost: that is the risk. The enemies' own
    /// part is the client's to apply, as every combat number is. The high levels are meant to be brutal.</para>
    /// </summary>
    public static class RiftEmpowerRules
    {
        public const int MaxLevel = 10;

        /// <summary>What each level adds, as a share of the plain fight's.</summary>
        public const double HealthPerLevel = 0.20;
        /// <summary>Was 0.07: a party of level 23 cleared a level 25 Heart at empower 10 with ease (Mike, 2026-12-12).</summary>
        public const double DamagePerLevel = 0.12;
        public const double BreachPerLevel = 0.25;
        public const double PayPerLevel = 0.10;

        /// <summary>One more Rift Shard at every this many levels.</summary>
        public const int LevelsPerShard = 2;

        /// <summary>The Dark power in one crystal of each grade: what each is worth to the Bazaar's assay, 30, 120 and 450.</summary>
        public const int MinorPower = 1, MajorPower = 4, PerfectPower = 15;

        public static readonly string MinorCrystal = TavernRules.CrystalName(AffinityTypes.Dark, TavernRules.LureStrength.Minor);
        public static readonly string MajorCrystal = TavernRules.CrystalName(AffinityTypes.Dark, TavernRules.LureStrength.Major);
        public static readonly string PerfectCrystal = TavernRules.CrystalName(AffinityTypes.Dark, TavernRules.LureStrength.Perfect);

        /// <summary>Whether a fight can be fought at <paramref name="level"/>: 0 anywhere, more at a Great Rift alone.</summary>
        public static bool IsValid(RiftKind kind, int level) =>
            level == 0 || (kind == RiftKind.Great && level > 0 && level <= MaxLevel);

        private static int Clamped(int level) => Math.Max(0, Math.Min(MaxLevel, level));

        public static double HealthFactor(int level) => 1 + HealthPerLevel * Clamped(level);
        public static double DamageFactor(int level) => 1 + DamagePerLevel * Clamped(level);
        public static double BreachFactor(int level) => 1 + BreachPerLevel * Clamped(level);

        /// <summary>What the win's experience, gold and materials are multiplied by (Rift Shards have their own rule).</summary>
        public static double PayFactor(int level) => 1 + PayPerLevel * Clamped(level);

        /// <summary>A won rift fight's experience, gold or material count: the rift's own quarter, then the empowering.</summary>
        public static long Paid(long amount, int level) =>
            amount <= 0 ? 0 : (long)Math.Round(amount * RiftRules.RewardMultiplier * PayFactor(level));

        /// <summary>The chance of one more rift drop at <paramref name="level"/> (<see cref="RiftLoot.RollEmpowered"/>).</summary>
        public static double ItemChance(int level) => Clamped(level) / (double)MaxLevel;

        /// <summary>The Rift Shards empowering adds.</summary>
        public static int Shards(int level) => Clamped(level) / LevelsPerShard;

        /// <summary>The Dark power a fight at <paramref name="level"/> costs: level n adds n, so 1, 3, 6, 10, 15 ... 55.</summary>
        public static int Cost(int level) => Clamped(level) * (Clamped(level) + 1) / 2;

        /// <summary>The Dark power in these crystals.</summary>
        public static int Power(long minor, long major, long perfect) =>
            (int)Math.Min(int.MaxValue, Math.Max(0, minor) * MinorPower + Math.Max(0, major) * MajorPower + Math.Max(0, perfect) * PerfectPower);

        /// <summary>
        /// The crystals that pay for <paramref name="level"/> out of those held: the mix that wastes the least, and among
        /// those the one that keeps the better crystals. Empty for level 0; null when they hold too little.
        /// </summary>
        public static List<MaterialGrant> Payment(int level, long minorHeld, long majorHeld, long perfectHeld)
        {
            int cost = Cost(level);
            if (cost == 0) return new List<MaterialGrant>();

            (long Waste, long Perfect, long Major, long Minor)? best = null;
            for (long perfect = 0; perfect <= Math.Min(perfectHeld, (cost + PerfectPower - 1) / PerfectPower); perfect++)
            {
                long afterPerfect = Math.Max(0, cost - perfect * PerfectPower);
                for (long major = 0; major <= Math.Min(majorHeld, (afterPerfect + MajorPower - 1) / MajorPower); major++)
                {
                    long minor = Math.Max(0, afterPerfect - major * MajorPower);
                    if (minor > Math.Max(0, minorHeld)) continue;
                    var mix = (perfect * PerfectPower + major * MajorPower + minor * MinorPower - cost, perfect, major, minor);
                    if (best == null || mix.CompareTo(best.Value) < 0) best = mix;
                }
            }
            if (best == null) return null;

            return new[] { (MinorCrystal, best.Value.Minor), (MajorCrystal, best.Value.Major), (PerfectCrystal, best.Value.Perfect) }
                .Where(c => c.Item2 > 0)
                .Select(c => new MaterialGrant { MaterialName = c.Item1, Quantity = (int)c.Item2 })
                .ToList();
        }

        /// <summary>Why they cannot pay for <paramref name="level"/> on what they hold, or null.</summary>
        public static string WhyShort(int level, long minorHeld, long majorHeld, long perfectHeld) =>
            Payment(level, minorHeld, majorHeld, perfectHeld) != null ? null
                : $"Empower {level} takes {Cost(level)} Dark power and your Dark crystals hold {Power(minorHeld, majorHeld, perfectHeld)}. " +
                  $"A Minor is worth {MinorPower}, a Major {MajorPower}, a Perfect {PerfectPower}.";
    }
}
