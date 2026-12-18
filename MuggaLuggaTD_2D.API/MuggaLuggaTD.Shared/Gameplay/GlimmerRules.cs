using System;
using System.Collections.Generic;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// Glimmer, the delve's fuel (design earth-kingdom §6, queue #4): glowing stone that lights the way down. Every leg burns
    /// some (<see cref="Cost"/>), charged when it opens, after every other check. Mike's Q4: it is something the player goes
    /// out and gets, so it comes from two places only:
    /// <list type="bullet">
    /// <item><b>Mined:</b> workers at a Mine or a Quarry turn up one for every <see cref="MinedEvery"/> goods they bring in
    /// (<see cref="Mined"/>), counted on the worker's lifetime output so nothing new is stored.</item>
    /// <item><b>Found in caves:</b> a cleared cave (a <see cref="LocationType.Dungeon"/> site) drops some (<see cref="ForCave"/>);
    /// in the delve only the boss chambers do (<see cref="ForLeg"/>), so a push never pays for itself.</item>
    /// </list>
    /// Every number is a first pass (tune).
    /// </summary>
    public static class GlimmerRules
    {
        /// <summary>The material's name (MaterialData, <see cref="Enums.MaterialCategory.Fuel"/>).</summary>
        public const string Name = "Glimmer";

        /// <summary>A Mine or Quarry worker turns up one Glimmer for every this many goods.</summary>
        public const int MinedEvery = 40;

        /// <summary>What leg <paramref name="depth"/> burns: 1 to checkpoint 10, 2 to 20, then 3.</summary>
        public static int Cost(int depth) => depth <= 10 ? 1 : depth <= 20 ? 2 : 3;

        /// <summary>Why a leg cannot open on <paramref name="held"/> Glimmer, or null.</summary>
        public static string WhyShort(int depth, long held)
        {
            int cost = Cost(depth);
            return held >= cost ? null : $"Leg {depth} burns {cost} Glimmer and you hold {Math.Max(0, held)}. Mines, quarries and caves turn it up.";
        }

        /// <summary>Whether workers of this trade turn up Glimmer: miners and quarriers, who dig.</summary>
        public static bool MinedBy(ResourceTrade trade) => trade == ResourceTrade.Miner || trade == ResourceTrade.Quarrier;

        /// <summary>The Glimmer a digger turns up as their lifetime output goes from <paramref name="before"/> to <paramref name="after"/>.</summary>
        public static int Mined(long before, long after) =>
            after <= before ? 0 : (int)(Math.Max(0, after) / MinedEvery - Math.Max(0, before) / MinedEvery);

        /// <summary>
        /// As above, when something that never raises Glimmer (a workers' study, bases §5.1) multiplied the goods by <paramref name="lifted"/>:
        /// the finds lie that much further apart, so as many turn up in an hour as without it, however small each pay is.
        /// </summary>
        public static int Mined(long before, long after, double lifted)
        {
            if (lifted <= 1 || after <= before) return Mined(before, after);
            double every = MinedEvery * lifted;
            return (int)(Math.Floor(Math.Max(0, after) / every) - Math.Floor(Math.Max(0, before) / every));
        }

        /// <summary>The fewest and most a cleared cave of this tier drops: 1 to tier II, 1-2 at III, 2-3 from IV.</summary>
        public static (int Least, int Most) CaveRange(int tier) => tier <= 2 ? (1, 1) : tier == 3 ? (1, 2) : (2, 3);

        /// <summary>What a leg's chamber pays: 1 at a boss, 2 at a stratum boss, else none.</summary>
        public static int ForLeg(int depth) => DelveRules.IsStratumBoss(depth) ? 2 : DelveRules.IsBoss(depth) ? 1 : 0;

        /// <summary>A cleared cave's Glimmer, rolled, as drops for a fight of <paramref name="planned"/> kills.</summary>
        public static List<RunDrop> ForCave(int tier, int planned, Random random)
        {
            if (random == null) return new List<RunDrop>();
            var (least, most) = CaveRange(tier);
            return Drops(least + random.Next(most - least + 1), planned);
        }

        /// <summary>
        /// <paramref name="count"/> Glimmer placed early in the fight (15-45% of its kills): a cave ends at its chest and a
        /// claim pays only the kills made, so any real clear reaches them. (A Combat Debug win reports no kills, so none.)
        /// </summary>
        public static List<RunDrop> Drops(int count, int planned)
        {
            var drops = new List<RunDrop>();
            if (count <= 0 || planned <= 0) return drops;
            for (int i = 0; i < count; i++)
            {
                double share = 0.15 + 0.3 * (i + 1) / (count + 1);
                int kill = Math.Max(1, Math.Min(Math.Max(1, planned - 1), (int)Math.Round(planned * share)));
                drops.Add(new RunDrop { Kill = kill, Material = Name, Quantity = 1 });
            }
            return drops;
        }
    }
}
