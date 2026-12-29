using System;
using System.Collections.Generic;
using Enums;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>Which rarities a realm's drops may be (worlds-story §6.2). It changes when a realm's season closes, never during one.</summary>
    public enum RarityOdds
    {
        /// <summary>One top rarity a core world: ordinary drops stop at Legendary, and what is above falls only in its own world.</summary>
        Worlds = 0,

        /// <summary>As before 2.73.0, for a season that was already running: Riftforged from level 18, GodLike from 26, anywhere.</summary>
        BeforeWorlds = 1,
    }

    /// <summary>
    /// The order and the strength of item rarities (docs/design/worlds-story.md §6.3, Unity repo). Gear is saved by its rarity's
    /// number, and the numbers are no longer in order: Deathless, Celestial and Infernal came after GodLike. So nothing may compare,
    /// count or step by the number: ask here. Up to Legendary the number and the rank are the same.
    /// </summary>
    public static class ItemRarityRules
    {
        /// <summary>Every rarity, lowest first.</summary>
        public static readonly IReadOnlyList<ItemRarityTypes> InOrder = new[]
        {
            ItemRarityTypes.Common, ItemRarityTypes.Uncommon, ItemRarityTypes.Magic, ItemRarityTypes.Rare, ItemRarityTypes.Legendary,
            ItemRarityTypes.Riftforged, ItemRarityTypes.Deathless, ItemRarityTypes.Celestial, ItemRarityTypes.Infernal, ItemRarityTypes.GodLike,
        };

        private static readonly ItemRarityTypes[] BeforeWorlds =
        {
            ItemRarityTypes.Common, ItemRarityTypes.Uncommon, ItemRarityTypes.Magic, ItemRarityTypes.Rare, ItemRarityTypes.Legendary,
            ItemRarityTypes.Riftforged, ItemRarityTypes.GodLike,
        };

        /// <summary>The best rarity ordinary drops, rifts, the delve and the Forge reach at home.</summary>
        public const ItemRarityTypes BestAtHome = ItemRarityTypes.Legendary;

        /// <summary>The top of a climb that stops at <paramref name="best"/>; a season from before the worlds climbs to GodLike, as it did.</summary>
        public static ItemRarityTypes Best(RarityOdds odds, ItemRarityTypes best = BestAtHome) =>
            odds == RarityOdds.BeforeWorlds ? ItemRarityTypes.GodLike : best;

        /// <summary>Where a rarity stands, 0 the lowest. A number this build doesn't know stands lowest.</summary>
        public static int Rank(ItemRarityTypes rarity)
        {
            for (int i = 0; i < InOrder.Count; i++) if (InOrder[i] == rarity) return i;
            return 0;
        }

        public static bool AtLeast(ItemRarityTypes rarity, ItemRarityTypes least) => Rank(rarity) >= Rank(least);

        /// <summary>
        /// <paramref name="steps"/> rarities up (or down, when negative), held between Common and <paramref name="best"/>. A season
        /// from before the worlds steps over the rarities it doesn't have.
        /// </summary>
        public static ItemRarityTypes Step(ItemRarityTypes from, int steps, ItemRarityTypes best = ItemRarityTypes.GodLike,
            RarityOdds odds = RarityOdds.Worlds)
        {
            IReadOnlyList<ItemRarityTypes> ladder = odds == RarityOdds.BeforeWorlds ? BeforeWorlds : InOrder;
            int at = 0, top = 0;
            for (int i = 0; i < ladder.Count; i++)
            {
                if (Rank(ladder[i]) <= Rank(from)) at = i;
                if (Rank(ladder[i]) <= Rank(best)) top = i;
            }
            return ladder[Math.Max(0, Math.Min(top, at + steps))];
        }

        /// <summary>
        /// How far a stat line may roll, against a Common's. It doubles up to Riftforged, which is exactly what was called Celestial
        /// before 2.73.0; each world after adds about a fifth, and GodLike keeps its 64. <i>(tune)</i>
        /// </summary>
        public static float RollScale(ItemRarityTypes rarity)
        {
            switch (rarity)
            {
                case ItemRarityTypes.Uncommon: return 2f;
                case ItemRarityTypes.Magic: return 4f;
                case ItemRarityTypes.Rare: return 8f;
                case ItemRarityTypes.Legendary: return 16f;
                case ItemRarityTypes.Riftforged: return 32f;
                case ItemRarityTypes.Deathless: return 38.4f;
                case ItemRarityTypes.Celestial: return 44.8f;
                case ItemRarityTypes.Infernal: return 54.4f;
                case ItemRarityTypes.GodLike: return 64f;
                default: return 1f;
            }
        }

        /// <summary>
        /// How far a health line may roll, against a Common's: as any line's up to Rare, then a quarter further for Legendary and again for
        /// Riftforged, and the worlds above in step with their other lines (Mike, 2026-12-28). It doubled, and a level-24 party in Legendary
        /// had up to three times the health its foes are tuned for. <i>(tune)</i>
        /// </summary>
        public static float HealthRollScale(ItemRarityTypes rarity)
        {
            if (!AtLeast(rarity, ItemRarityTypes.Legendary)) return RollScale(rarity);
            return rarity == ItemRarityTypes.Legendary ? 10f : RollScale(rarity) * (12.5f / 32f);
        }

        /// <summary>What a weapon's own damage is multiplied by (<see cref="WeaponRules"/>). <i>(tune)</i></summary>
        public static float WeaponFactor(ItemRarityTypes rarity)
        {
            switch (rarity)
            {
                case ItemRarityTypes.Common: return 0.25f;
                case ItemRarityTypes.Uncommon: return 0.5f;
                case ItemRarityTypes.Magic: return 0.75f;
                case ItemRarityTypes.Rare: return 1f;
                case ItemRarityTypes.Legendary: return 1.3f;
                case ItemRarityTypes.Riftforged: return 1.6f;
                case ItemRarityTypes.Deathless: return 1.7f;
                case ItemRarityTypes.Celestial: return 1.8f;
                case ItemRarityTypes.Infernal: return 1.9f;
                case ItemRarityTypes.GodLike: return 2f;
                default: return 1f;
            }
        }

        /// <summary>The stat lines a rarity gives, besides its tier's.</summary>
        public static int Lines(ItemRarityTypes rarity)
        {
            switch (rarity)
            {
                case ItemRarityTypes.Magic:
                case ItemRarityTypes.Rare: return 2;
                case ItemRarityTypes.Legendary:
                case ItemRarityTypes.Riftforged:
                case ItemRarityTypes.Deathless:
                case ItemRarityTypes.Celestial: return 3;
                case ItemRarityTypes.Infernal: return 4;
                case ItemRarityTypes.GodLike: return 5;
                default: return 1;
            }
        }

        /// <summary>What a piece's power is multiplied by (<see cref="PartyPowerCalculator"/>).</summary>
        public static float Power(ItemRarityTypes rarity)
        {
            switch (rarity)
            {
                case ItemRarityTypes.Uncommon: return 1.5f;
                case ItemRarityTypes.Magic: return 2.5f;
                case ItemRarityTypes.Rare: return 4f;
                case ItemRarityTypes.Legendary: return 6f;
                case ItemRarityTypes.Riftforged: return 9f;
                case ItemRarityTypes.Deathless: return 10f;
                case ItemRarityTypes.Celestial: return 11f;
                case ItemRarityTypes.Infernal: return 12f;
                case ItemRarityTypes.GodLike: return 13f;
                default: return 1f;
            }
        }
    }
}
