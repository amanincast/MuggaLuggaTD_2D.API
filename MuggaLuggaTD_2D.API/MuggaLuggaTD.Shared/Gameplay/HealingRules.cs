using System;
using Abilities.Models;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// How a hero's healing grows (design cleric-healing, Mike 2026-12-12): with level, and with the % damage its gear gives
    /// the healing ability. It was 6, 15 and 8 at every level and no gear touched it.
    /// </summary>
    public static class HealingRules
    {
        /// <summary>
        /// Extra healing a level, as a share of the base; additive, like health. It is the rate enemy damage grows at
        /// (<see cref="EnemyStatScaling.DamagePerLevel"/>), so a heal undoes the same share of a hit at every level.
        /// </summary>
        public const float GrowthPerLevel = 0.06f;

        /// <summary>What share of gear's % damage on an ability also goes to that ability's heal. No cap (Mike). Half until 2026-12-28: a geared Cleric healed far more than any fight took.</summary>
        public const float GearShare = 0.25f;

        /// <summary>A heal of <paramref name="baseHealing"/> at <paramref name="level"/>, before awakening, talents and gear.</summary>
        public static long BaseAt(long baseHealing, long level) =>
            baseHealing <= 0 ? 0 : (long)Math.Round(baseHealing * (1.0 + GrowthPerLevel * (Math.Max(1, level) - 1)));

        /// <summary>
        /// Grows a fresh clone's healing to <paramref name="level"/>. Called before awakening, talents and picks, which are
        /// shares of this base. Only ever on a clone: the base it reads must be the content's, or it compounds.
        /// </summary>
        public static void Grow(GameAbility clone, long level)
        {
            if (!(clone?.Healing?.BaseValue is long content) || content <= 0) return;
            clone.Healing.BaseValue = BaseAt(content, level);
            // The clone copied the content's number into the adjusted values too, and with no awakening or talent on the
            // ability nothing else would replace them.
            clone.Healing.Reset();
        }

        /// <summary>What gear adds to a heal whose base is <paramref name="grownBase"/>, when it adds <paramref name="damagePercent"/>% to the ability's damage.</summary>
        public static long FromGear(long grownBase, double damagePercent) =>
            grownBase <= 0 || damagePercent <= 0 ? 0 : (long)Math.Round(grownBase * GearShare * damagePercent / 100.0);
    }
}
