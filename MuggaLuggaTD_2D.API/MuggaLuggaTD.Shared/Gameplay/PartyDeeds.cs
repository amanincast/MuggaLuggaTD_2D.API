using System;
using System.Collections.Generic;
using System.Linq;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// What a fight won together does for each player's road (design party §7, Unity repo; Mike, 2026-12-23: a fight counts for each player as
    /// if they had fought it alone). Some deeds are everyone's in the fight: a Great Rift's places, the trial at the Riftborn's gate and the delve's
    /// checkpoints. Land, the Marches, each player's own Riftborn road, the Sovereign and the Underworld are the leader's. The lobby says it seat by seat before
    /// the fight, and the server credits by the same steps.
    /// </summary>
    public static class PartyDeeds
    {
        /// <summary>It moves this player on: their next step, or a new checkpoint. Kept: done early, for when their road gets there. Pay: nothing but the pay.</summary>
        public const string Counts = "counts", Kept = "kept", Pay = "pay";

        private static readonly string[] Places = { RoadRules.Breach, RoadRules.Hollow, RoadRules.Heart };

        /// <summary>The step a win at a Great Rift's place, or at the gate's, is; null for no such place.</summary>
        public static string StepOfPlace(int place) => place >= 0 && place < Places.Length ? Places[place] : null;

        /// <summary>The legs that are steps: the checkpoints the road asks for.</summary>
        public static readonly IReadOnlyList<(int Depth, string Step)> Depths = new[]
        {
            (RoadRules.DepthFiveAt, RoadRules.DepthFive), (RoadRules.ForemanAt, RoadRules.Foreman),
            (RoadRules.MatriarchAt, RoadRules.Matriarch), (RoadRules.ChampionAt, RoadRules.Champion),
        };

        public static string StepOfDepth(int depth) => Depths.FirstOrDefault(d => d.Depth == depth).Step;

        /// <summary>The step that frees a region of the Riftborn road, by its tier.</summary>
        public static string StepOfRoadRegion(int region)
        {
            switch (RiftbornWorldRules.TierOf(region))
            {
                case 5: return RoadRules.TierFive;
                case 6: return RoadRules.TierSix;
                default: return RoadRules.TierSeven;
            }
        }

        /// <summary>The step a win at a place of the Underworld may be, its leader's alone: a Great Gate the road asks for, or the Lord of Death; else null.</summary>
        public static string StepOfUnderworld(int region, int place) =>
            place != UnderworldRules.GreatGate ? null
            : UnderworldRules.IsLord(region, place) ? RoadRules.Lord
            : RoadRules.UnderworldRegions.FirstOrDefault(r => r.Region == region).Step;

        /// <summary>
        /// What <paramref name="step"/> won now is worth to a player: <see cref="Pay"/> once it is done; <see cref="Counts"/> when it is their next, or
        /// one their road went past (a chapter passed over pays whenever it is done); else <see cref="Kept"/>.
        /// </summary>
        /// <param name="done">The steps they have done.</param>
        /// <param name="current">Their road's next step; null when it has not begun, or is walked to its end.</param>
        public static string Worth(string step, ICollection<string> done, string current)
        {
            if (step == null || done != null && done.Contains(step)) return Pay;
            return current != null && IndexOf(step) <= IndexOf(current) ? Counts : Kept;
        }

        private static int IndexOf(string step)
        {
            for (int i = 0; i < RoadRules.Steps.Count; i++) if (RoadRules.Steps[i].Key == step) return i;
            return int.MaxValue;
        }

        /// <summary>Levels a player's heroes may be under the fight before their seat says so. Warned of, never stopped (Mike, 2026-12-23).</summary>
        public const int FarBelow = 4;

        public static bool IsFarBelow(int level, int fight) => level > 0 && fight - level >= FarBelow;
    }
}
