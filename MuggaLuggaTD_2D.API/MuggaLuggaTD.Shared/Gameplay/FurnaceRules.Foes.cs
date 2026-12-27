using System;
using System.Collections.Generic;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>What walks the ash (furnace F8). Append, never renumber.</summary>
    public enum FurnaceFoe
    {
        Husk = 0,

        /// <summary>Thin, throws fire at towers, hunts heroes.</summary>
        AshCaller = 1,

        /// <summary>Slow, breaks walls.</summary>
        SlagBrute = 2,

        /// <summary>Small and quick, in packs.</summary>
        Sparkling = 3
    }

    /// <summary>The bosses, in the order they take their turns. Append, never renumber.</summary>
    public enum FurnaceBoss
    {
        KilnLord = 0,
        AshMother = 1,
        PaleFlame = 2,
        CinderOracle = 3
    }

    /// <summary>
    /// Who comes in a wave (docs/design/furnace.md §4.4, Unity repo). The other kinds take husks' places, so a wave's size, its lanes, its least
    /// time and its pay do not hang on this. How tough and quick each is, the content says. Its dice are its own: the lanes' are never touched.
    /// </summary>
    public static partial class FurnaceRules
    {
        /// <summary>The first wave of each kind, and its share of a wave then and at the last growing wave, in hundredths. <i>(tune)</i></summary>
        public const int FirstSparklingWave = 6, FirstSparklingPercent = 12, MostSparklingPercent = 25;
        public const int FirstCallerWave = 12, FirstCallerPercent = 4, MostCallerPercent = 12;
        public const int FirstBruteWave = 16, FirstBrutePercent = 3, MostBrutePercent = 8;

        /// <summary>Sparklings come one behind another in a lane, this many to a pack.</summary>
        public const int FewestInPack = 4, MostInPack = 6;

        /// <summary>A brute's blows on a wall or a ward, against its blows on a hero.</summary>
        public const double BruteWallBlows = 3;

        /// <summary>Whose turn it is at a boss wave.</summary>
        public static FurnaceBoss BossOf(int wave) => (FurnaceBoss)(((Math.Max(BossEvery, wave) / BossEvery) - 1) % 4);

        /// <summary>The first boss wave whose boss is worse than itself.</summary>
        public const int FirstModifierWave = 40;

        /// <summary>
        /// Which of the rift's modifiers a boss wave's boss has, on itself alone; null for none. Only these two: the others call foes the wave
        /// doesn't count, drop what the server never gave, or need a rift's ground. The same for a run that began at a checkpoint.
        /// </summary>
        public static RiftMutator? ModifierOf(int seed, int wave) =>
            wave < FirstModifierWave || wave % BossEvery != 0 ? (RiftMutator?)null
            : DeterministicRandom.ForSubject(Naming.Hash("furnace-boss:" + seed), (ulong)wave).Next(2) == 0 ? RiftMutator.Hasted : RiftMutator.Warded;

        /// <summary>Who comes in <paramref name="wave"/>, one for each of its husks' places: its lanes in order, each from its front.</summary>
        public static FurnaceFoe[] FoesOf(int seed, FurnaceWave wave)
        {
            var foes = new FurnaceFoe[wave.Husks];
            var dice = DeterministicRandom.ForSubject(Naming.Hash("furnace-foes:" + seed), (ulong)wave.Number);

            int sparklings = CountOf(wave.Number, foes.Length, FirstSparklingWave, FirstSparklingPercent, MostSparklingPercent);
            for (int tries = 0; sparklings >= FewestInPack && tries < 40; tries++)
            {
                int pack = Math.Min(sparklings, dice.Next(FewestInPack, MostInPack + 1));
                var (from, length) = LaneAt(wave, dice.Next(wave.Lanes.Count));
                if (length < pack) continue;
                int at = from + dice.Next(length - pack + 1);
                if (Array.FindIndex(foes, at, pack, f => f != FurnaceFoe.Husk) >= 0) continue;
                for (int i = 0; i < pack; i++) foes[at + i] = FurnaceFoe.Sparkling;
                sparklings -= pack;
            }
            Scatter(foes, FurnaceFoe.SlagBrute, CountOf(wave.Number, foes.Length, FirstBruteWave, FirstBrutePercent, MostBrutePercent), dice);
            Scatter(foes, FurnaceFoe.AshCaller, CountOf(wave.Number, foes.Length, FirstCallerWave, FirstCallerPercent, MostCallerPercent), dice);
            return foes;
        }

        private static int CountOf(int wave, int all, int first, int from, int to)
        {
            if (wave < first) return 0;
            int grown = Math.Min(wave, LastGrowingWave);
            return Math.Max(1, all * (from + ((to - from) * (grown - first) / (LastGrowingWave - first))) / 100);
        }

        private static (int From, int Length) LaneAt(FurnaceWave wave, int lane)
        {
            int from = 0;
            for (int i = 0; i < lane; i++) from += wave.Lanes[i].All;
            return (from, wave.Lanes[lane].All);
        }

        private static void Scatter(FurnaceFoe[] foes, FurnaceFoe foe, int count, DeterministicRandom dice)
        {
            var free = new List<int>();
            for (int i = 0; i < foes.Length; i++) if (foes[i] == FurnaceFoe.Husk) free.Add(i);
            for (; count > 0 && free.Count > 0; count--)
            {
                int pick = dice.Next(free.Count);
                foes[free[pick]] = foe;
                free.RemoveAt(pick);
            }
        }
    }
}
