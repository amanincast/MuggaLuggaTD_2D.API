using System;
using System.Collections.Generic;
using System.Linq;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>The nameless guards a region's barracks sends, at one moment (<see cref="SoldierRules"/>).</summary>
    public sealed class Soldiers
    {
        public static readonly Soldiers None = new Soldiers();

        /// <summary>How many, the captain among them.</summary>
        public int Count;

        /// <summary>What each is worth against a bare hero of the fight's level, in health and in blows: 0.4 is two fifths.</summary>
        public double Strength;

        /// <summary>Whether one of them is a captain, as strong as such a hero.</summary>
        public bool Captain;
    }

    /// <summary>
    /// A barracks' soldiers (bases B9c, docs/design/bases.md §4.3 and §5.3, Unity repo): they defend the barracks' own region, beside its
    /// guarding company or alone, more and stronger with its level, and one of them a captain at V. A broken barracks sends none.
    /// Numbers are first ones, to tune.
    /// </summary>
    public static class SoldierRules
    {
        private static readonly int[] Counts = { 0, 2, 3, 4, 5, 6 };
        private static readonly double[] Strengths = { 0, 0.40, 0.45, 0.50, 0.55, 0.60 };

        /// <summary>In a tier 1 region, in party power, as a piece's own (<see cref="BuildInfo.Defence"/>): an archer tower is 75.</summary>
        private static readonly int[] Defences = { 0, 60, 110, 170, 240, 350 };

        private static int In(int level) => Math.Max(0, Math.Min(HallRules.MostLevel, level));

        /// <summary>Who a barracks working at <paramref name="level"/> sends; none at 0.</summary>
        public static Soldiers At(int level) =>
            In(level) == 0 ? Soldiers.None
            : new Soldiers { Count = Counts[In(level)], Strength = Strengths[In(level)], Captain = In(level) == HallRules.MostLevel };

        /// <summary>Who defends a region with these halls at <paramref name="at"/>: none while its barracks is broken or still going up.</summary>
        public static Soldiers Of(IEnumerable<HallStamp> halls, DateTime at) => At(LevelOf(halls, at));

        /// <summary>The level at which a region's barracks sends soldiers at <paramref name="at"/>; 0 for none.</summary>
        public static int LevelOf(IEnumerable<HallStamp> halls, DateTime at) => HallRules.WorkingLevel(halls, BuildKind.Barracks, at);

        /// <summary>What they add to the region's rating, before the land's factor (<see cref="DefenceRules.Built"/>).</summary>
        public static int Defence(int level) => Defences[In(level)];

        /// <summary>"2 soldiers" / "6 soldiers, one of them a captain"; null with none.</summary>
        public static string Describe(Soldiers soldiers) =>
            soldiers == null || soldiers.Count == 0 ? null : $"{soldiers.Count} soldiers{(soldiers.Captain ? ", one of them a captain" : "")}";
    }
}
