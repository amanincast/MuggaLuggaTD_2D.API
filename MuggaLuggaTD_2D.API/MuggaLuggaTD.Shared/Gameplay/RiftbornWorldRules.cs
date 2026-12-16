using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// The Riftborn's home world (design riftborn-world, Unity repo): how hard each of its tiers is, and the Sovereign
    /// Beyond's clock. So far only Combat Debug asks (step 1, "is it fun and fair?"): no real fight reads this yet, so
    /// nothing a player does changes with it.
    ///
    /// <list type="bullet">
    /// <item><b>Four tiers, V to VIII.</b> Level alone can't carry them (past 30 health and damage grow slowly), so each also
    /// stands at an empower level of its own (<see cref="RiftEmpowerRules"/>), given by the land instead of bought.</item>
    /// <item><b>Steps.</b> A freed region refills a step stronger, to <see cref="MaxStep"/>: one more empower level each. They pass
    /// a rift's most (<see cref="RiftEmpowerRules.MaxLevel"/>), so the factors here are this world's own and stop nowhere.</item>
    /// <item><b>The waves</b> are tier IV's: no table of the game's knows a tier above it (<see cref="WaveTier"/>).</item>
    /// </list>
    /// </summary>
    public static class RiftbornWorldRules
    {
        public const int LowestTier = 5, HighestTier = 8;

        /// <summary>The Sovereign's own tier, at the centre.</summary>
        public const int SovereignTier = HighestTier;

        /// <summary>The tier every table that stops at IV is asked for: waves, elites, drops, a boss's patterns.</summary>
        public const int WaveTier = RiftRules.HighestTier;

        /// <summary>How many steps stronger a region can come back. The Sovereign has none: it wakes stronger by a rule of its own.</summary>
        public const int MaxStep = 10;

        /// <summary>How hard one fight is.</summary>
        public readonly struct Strength
        {
            public Strength(int level, int empower, int modifiers, int signatures)
            {
                Level = level;
                Empower = empower;
                Modifiers = modifiers;
                Signatures = signatures;
            }

            /// <summary>The enemies' level.</summary>
            public int Level { get; }

            /// <summary>The empower level they stand at, the step's included.</summary>
            public int Empower { get; }

            /// <summary>How many rift modifiers the fight has.</summary>
            public int Modifiers { get; }

            /// <summary>How many signatures its lord takes turns with.</summary>
            public int Signatures { get; }

            public double HealthFactor => 1 + RiftEmpowerRules.HealthPerLevel * Empower;
            public double DamageFactor => 1 + RiftEmpowerRules.DamagePerLevel * Empower;
        }

        /// <summary>A tier's strength at a step (design §7). A tier outside V to VIII, or a step outside 0 to 10, takes the nearest.</summary>
        public static Strength StrengthOf(int tier, int step = 0)
        {
            int at = tier >= SovereignTier ? 0 : Math.Max(0, Math.Min(MaxStep, step));
            if (tier <= 5) return new Strength(30, 1 + at, 2, 1);
            if (tier == 6) return new Strength(33, 4 + at, 3, 2);
            if (tier == 7) return new Strength(36, 7 + at, 3, 2);
            return new Strength(40, 10, 2, 2);
        }

        /// <summary>The modifiers of one fight: the first of <paramref name="key"/>'s own shuffle, as a rift draws its own.</summary>
        public static List<RiftMutator> Modifiers(string key, int tier)
        {
            var pool = RiftRules.RiftRolledMutators.ToList();
            var random = DeterministicRandom.ForSubject(Naming.Hash((key ?? "").ToLowerInvariant()), Naming.Hash("riftborn-world-modifiers"));
            random.Shuffle(pool);
            return pool.Take(StrengthOf(tier).Modifiers).ToList();
        }

        // -----------------------------------------------------------------
        // The Sovereign Beyond (design §9.2)
        // -----------------------------------------------------------------

        /// <summary>What gets through to it of everything that hurts it.</summary>
        public const double SovereignTakes = 0.5;

        /// <summary>
        /// The pulses: from <see cref="PulsesFrom"/> seconds into the fight, every <see cref="PulseEvery"/>, each standing hero
        /// loses this share of their full health, and as much again more every <see cref="PulseGrowsEvery"/>. Nothing avoids
        /// them, so every party falls in the end.
        /// </summary>
        public const double PulsesFrom = 60, PulseEvery = 4, PulseGrowsEvery = 20, PulseShare = 0.04;

        /// <summary>How many pulses have come by <paramref name="seconds"/> into the fight.</summary>
        public static int PulsesBy(double seconds) =>
            seconds < PulsesFrom ? 0 : 1 + (int)Math.Floor((seconds - PulsesFrom) / PulseEvery);

        /// <summary>What pulse number <paramref name="pulse"/> (from 1) takes, as a share of a hero's full health; at most all of it.</summary>
        public static double PulseTakes(int pulse)
        {
            if (pulse < 1) return 0;
            double after = (pulse - 1) * PulseEvery;
            return Math.Min(1, PulseShare * (1 + Math.Floor(after / PulseGrowsEvery)));
        }
    }
}
