using System;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// How an enemy's health and damage grow with its level.
    ///
    /// <para><b>Why this is shared.</b> The client fights the enemy and the server prices the reward
    /// for beating it, and they used to disagree: the client scaled health by <c>1 + 0.15·L</c> and the
    /// server's pricing by <c>1 + 0.15·(L−1)</c>, so every clear was paid 7–15% below the fight it
    /// actually demanded. One formula, in one place, is the fix.</para>
    ///
    /// <para><b>Why damage is no longer compounding.</b> Abilities are shared between players and
    /// enemies: an enemy's Magic Burst hit for exactly the 50 a player's does, against a player with
    /// 40 health. Worse, it compounded at 10% a level, so a level-20 enemy hit about six times harder
    /// than a level-1 one while player health did not move at all. Every enemy hit killed a mage at
    /// every level. Lowering the ability's damage would have nerfed the player casting it too, so the
    /// lever is an <b>enemy-side factor</b>: enemies deal a fraction of what the ability says, and it
    /// grows linearly. See design doc 03.</para>
    /// </summary>
    public static class EnemyStatScaling
    {
        /// <summary>
        /// Extra health per level, as a share of the base. Additive, not compounding. Was 0.15: early heroes one-shot
        /// most enemies, so gear, picks and awakening never felt needed (Mike, 2026-12-04). With content base health
        /// x1.5 it makes an enemy x1.5 at level 1, ~x1.8 at the top of tier 1 and ~x2.2 at level 20.
        /// Must match <c>SurvivalData.EnemyHealthMultiplierPerLevel</c>, which prices the reward.
        /// </summary>
        public const float HealthPerLevel = 0.25f;

        /// <summary>
        /// What a fight's enemies have on top of that, against heroes in gear (Mike, 2026-12-12): nothing to level 5, then a
        /// tenth of their health more each level to 20 (x2.5), then a fortieth to 30 (x2.75), where it stops (the Shaft goes past
        /// 100). It was a tenth all the way (x3.5): no level-30 party short of full Celestial (now Riftforged) got past a Heart's waves. A
        /// geared level-20 party killed 96% of a Great Rift Heart's enemies before they landed a blow. The reward is not
        /// priced from this (<see cref="ScaledHealth"/> is), so tougher enemies pay the same.
        /// </summary>
        public const int ToughnessFrom = 5, ToughnessEases = 20, ToughnessTo = 30;
        public const float ToughnessPerLevel = 0.1f, ToughnessPerLateLevel = 0.025f;

        /// <summary>How many times its <see cref="ScaledHealth"/> an enemy of <paramref name="level"/> fights with.</summary>
        public static float Toughness(long level) =>
            1f + ToughnessPerLevel * Math.Max(0, Math.Min(level, ToughnessEases) - ToughnessFrom)
               + ToughnessPerLateLevel * Math.Max(0, Math.Min(level, ToughnessTo) - ToughnessEases);

        /// <summary>The health an enemy of <paramref name="level"/> fights with.</summary>
        public static long FightHealth(long baseHealth, long level, float healthPerLevel = HealthPerLevel) =>
            (long)Math.Round(ScaledHealth(baseHealth, level, healthPerLevel) * (double)Toughness(level));

        /// <summary>
        /// What share of an ability's listed damage an enemy actually deals. The ability's own number
        /// is what a <i>player</i> hits for; an enemy swinging the same weapon hits for less, because
        /// the player faces a wave of them at once.
        /// </summary>
        public const float EnemyDamageFactor = 0.4f;

        /// <summary>Extra enemy damage per level, as a share of the base. Additive, not compounding.</summary>
        public const float DamagePerLevel = 0.06f;

        /// <summary>
        /// An enemy's health at <paramref name="level"/>. Level 1 is the base value, so a "50 health"
        /// enemy in content has 50 health in the first fight the player meets it.
        /// </summary>
        public static long ScaledHealth(long baseHealth, long level, float healthPerLevel = HealthPerLevel)
        {
            if (level < 1) level = 1;
            return (long)Math.Round(baseHealth * (1f + healthPerLevel * (level - 1)));
        }

        /// <summary>
        /// What an enemy of <paramref name="level"/> hits for with an ability whose listed damage is
        /// <paramref name="abilityDamage"/>.
        /// </summary>
        public static long EnemyAbilityDamage(long abilityDamage, long level)
        {
            if (level < 1) level = 1;
            double scaled = abilityDamage * EnemyDamageFactor * (1f + DamagePerLevel * (level - 1));

            // A hit that rounds to nothing is a hit that never lands; keep the floor at 1.
            long rounded = (long)Math.Round(scaled);
            return rounded < 1 ? 1 : rounded;
        }
    }
}
