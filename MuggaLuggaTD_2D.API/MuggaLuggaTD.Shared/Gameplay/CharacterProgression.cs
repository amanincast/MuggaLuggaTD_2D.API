using System;
using System.Collections.Generic;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// What a character's level costs.
    ///
    /// <para>The old curve charged <c>100 × 1.5^(L−1)</c> while a run pays out roughly 1.2× more per
    /// level, so the two grew apart in both directions: the first dozen levels went by in a handful of
    /// runs, and then it walled — level 20 wanted 441k cumulative while a matched tier-4 run paid about
    /// 63k, and level 25 wanted 3.4M. Matching the curve's growth to the reward's makes
    /// runs-per-level roughly flat, and leaves the <i>base</i> as the single dial for pacing.</para>
    ///
    /// <para>Shared because the server grants the experience and the client spends it on levels; a
    /// character's level feeds PvP power, so both sides must agree what a level costs. Design doc 03.</para>
    /// </summary>
    public static class CharacterProgression
    {
        /// <summary>Experience for the first level. The dial that sets the pace.</summary>
        public const long BaseExperienceToLevel = 4000;

        /// <summary>Growth per level, matched to how run rewards grow.</summary>
        public const float ExperienceGrowthPerLevel = 1.2f;

        /// <summary>
        /// The highest level there will ever be: for the curve and the talents. What a hero may reach <i>now</i> is the realm's
        /// (<see cref="CapFor"/>): ask that wherever a level is granted, held or shown.
        /// </summary>
        public const long MaxLevel = 45;

        /// <summary>Every season's cap until a core world's last lord falls, and what each fall adds (worlds-story §5.1, Unity repo).</summary>
        public const long FirstCap = 30, LevelsPerLift = 5;

        /// <summary>How many times a cap can be lifted: the Sovereign, the Lord of Death, the Judging Light's lord.</summary>
        public const int MostLifts = 3;

        /// <summary>The level cap of a realm whose cap was lifted this many times.</summary>
        public static long CapFor(int lifts) => FirstCap + LevelsPerLift * Math.Max(0, Math.Min(MostLifts, lifts));

        /// <summary>
        /// A level past 30 is priced in wins at that level, not by the 1.2 of the levels before: this many for the first, and half
        /// a win more for each after (§5.2) <i>(tune)</i>. No fewer than 29 to 30 takes: the climb never gets quicker (Mike, 2026-12-23).
        /// </summary>
        public const double WinsPastFirstCap = 10, MoreWinsPerLevel = 0.5;

        /// <summary>
        /// What a win pays each of four heroes, in ordinary enemies of its level: the mean of a road region's kinds of place
        /// (camp, cave, ruin, outpost) at the strongest tier. A test holds it to the content's own pay.
        /// </summary>
        private const long EnemiesPerWin = 42, EnemyHealth = 75;

        /// <summary>How many wins at its own level the step from <paramref name="level"/> takes, past the first cap.</summary>
        public static double WinsFor(long level) => WinsPastFirstCap + MoreWinsPerLevel * (level - FirstCap);

        private static long WinPay(long level) =>
            EnemiesPerWin * RunRewardCalculator.ExperienceForEnemy(level, EnemyStatScaling.ScaledHealth(EnemyHealth, level));

        /// <summary>
        /// Experience needed to go from <paramref name="level"/> to the next one. Zero at the highest level there is. A realm's
        /// cap is not asked here: a hero standing at it still has a price for the next level.
        /// </summary>
        public static long RequiredExperienceFor(long level)
        {
            if (level < 1) level = 1;
            if (level >= MaxLevel) return 0;
            if (level >= FirstCap) return (long)Math.Round(WinsFor(level) * WinPay(level));

            return (long)Math.Round(BaseExperienceToLevel * Math.Pow(ExperienceGrowthPerLevel, level - 1));
        }

        /// <summary>Total experience to take a fresh character to <paramref name="level"/>.</summary>
        public static long CumulativeExperienceFor(long level)
        {
            long total = 0;
            for (long step = 1; step < level && step < MaxLevel; step++)
                total += RequiredExperienceFor(step);

            return total;
        }

        /// <summary>
        /// The level a fresh hero reaches with <paramref name="total"/> experience under <paramref name="cap"/>, and what is left
        /// towards the next.
        ///
        /// <para>The server holds heroes to what it has paid since a full season reset. Raising the curve above would put
        /// them down by it: change it only together with a reset, or with the check off (Season:CheckLevels).</para>
        /// </summary>
        public static long LevelFor(long total, long cap, out long left)
        {
            long level = 1;
            left = Math.Max(0, total);
            while (!IsAtCap(level, cap) && left >= RequiredExperienceFor(level))
            {
                left -= RequiredExperienceFor(level);
                level++;
            }
            if (IsAtCap(level, cap)) left = 0;
            return level;
        }

        public static bool IsAtCap(long level, long cap) => level >= Math.Min(cap, MaxLevel);

        /// <summary>
        /// The most experience a hero can hold, when its player was paid <paramref name="earned"/> in all and
        /// <paramref name="earnedAtLifts"/> had been paid as each lift of the cap came, oldest first.
        ///
        /// <para>Experience won at a cap is not saved up (§5.1): under each cap a hero fills up to what that cap costs and no
        /// further, so a level past the old cap is bought only with what was paid after the lift.</para>
        /// </summary>
        public static long MostHeld(long earned, IReadOnlyList<long> earnedAtLifts)
        {
            long held = 0, counted = 0;
            int lifts = Math.Min(MostLifts, earnedAtLifts?.Count ?? 0);
            for (int step = 0; step <= lifts; step++)
            {
                // A note above the next one, or above the whole, can only be a mistake: never count a step below nothing.
                long upTo = Math.Max(counted, step < lifts ? Math.Min(earned, earnedAtLifts[step]) : earned);
                held = Math.Min(CumulativeExperienceFor(CapFor(step)), held + (upTo - counted));
                counted = upTo;
            }
            return held;
        }
    }
}
