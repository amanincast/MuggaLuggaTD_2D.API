using System;
using System.Collections.Generic;
using System.Linq;
using Enums;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// A core world's own rarity (docs/design/worlds-story.md §6.1, Unity repo): one roll a fight, not one a piece, as a cave drops
    /// three times what an outpost does. When it hits, one of the fight's pieces is of that rarity.
    /// <para>The server rolls it once for each place and refill and keeps the answer until the place is won, through losses and a
    /// region's step down, so nobody can fish for it by losing. A fight together thins it like other loot (Mike, 2026-12-23): it takes the draw
    /// of the piece whose place it takes.</para>
    /// </summary>
    public static class TopRarityRules
    {
        /// <summary>The Riftborn's world falls its own rarity in this share of its fights, by road tier; a tier VII region from step 5 counts as VIII. <i>(tune)</i></summary>
        public static double RiftbornChance(int tier, int step)
        {
            if (tier < 5) return 0;
            if (tier == 5) return 0.05;
            if (tier == 6) return 0.065;
            return tier > 7 || step >= HighStep ? 0.10 : 0.08;
        }

        /// <summary>The step from which the last tier's fights count as a tier more, as its lowest gear tier does.</summary>
        public const int HighStep = 5;

        /// <summary>No later than this share of the fight, so a win that counts a few kills short still reaches it.</summary>
        public const double LatestShare = 0.9;

        /// <summary>
        /// The piece a hit gives: a new one of <paramref name="rarity"/>, falling where one of <paramref name="plan"/>'s pieces would
        /// have (at the middle of the fight if it has none). Null when nothing can be rolled.
        /// </summary>
        public static RunDrop Roll(IReadOnlyList<RunDrop> plan, ItemRarityTypes rarity, int level, int planned,
            IReadOnlyList<ItemTemplate> templates, Random random, int lowestTier = 1)
        {
            if (random == null || planned <= 0) return null;
            var item = FirstStepsRules.RollPiece(templates, random, level, rarity, lowestTier);
            if (item == null) return null;
            var pieces = plan?.Where(d => d?.Item != null).ToList();
            int kill = pieces != null && pieces.Count > 0 ? pieces[random.Next(pieces.Count)].Kill : planned / 2;
            int latest = Math.Max(1, (int)(planned * LatestShare));
            return new RunDrop { Kill = Math.Max(1, Math.Min(latest, kill)), Item = item, Quantity = 1 };
        }

        /// <summary>
        /// <paramref name="plan"/> with a hit's piece in it, in the place of one of its own (the nearest to it in the fight), or added
        /// when it has none. The plan is left as it was; no hit gives it back unchanged.
        /// </summary>
        public static List<RunDrop> With(IReadOnlyList<RunDrop> plan, RunDrop top)
        {
            var all = plan?.Where(d => d != null).ToList() ?? new List<RunDrop>();
            if (top?.Item == null) return all;
            var replaced = all.Where(d => d.Item != null && d.Empower == 0).OrderBy(d => Math.Abs(d.Kill - top.Kill)).FirstOrDefault();
            if (replaced != null) all.Remove(replaced);
            all.Add(new RunDrop { Kill = top.Kill, Item = top.Item, Quantity = top.Quantity, Empower = top.Empower, Draw = replaced?.Draw ?? top.Draw, InPlaceOf = replaced ?? new RunDrop() });
            return all;
        }

        /// <summary>A plan as it was before <see cref="With"/>: a hit belongs to its place, so a plan carried to another try leaves it there.</summary>
        public static List<RunDrop> Without(IReadOnlyList<RunDrop> plan) =>
            plan.Select(d => d?.InPlaceOf ?? d).Where(d => d != null && (d.Item != null || d.Material != null)).ToList();
    }
}
