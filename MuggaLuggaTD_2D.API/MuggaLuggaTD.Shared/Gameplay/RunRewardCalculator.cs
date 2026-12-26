using System;
using System.Collections.Generic;
using Enums;
using Items.Models;
using Items.Utilities;
using MuggaLuggaTD.Shared.World;
using StateManagement.Models;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>What a completed PvE run pays out.</summary>
    public class RunRewards
    {
        public long Experience { get; set; }

        /// <summary>
        /// What the clear pays in gold. Derived from <see cref="Experience"/> rather than counted
        /// separately, so the two can never disagree about how long or how hard the run was.
        /// </summary>
        public long Gold { get; set; }

        public List<ItemSaveData> Items { get; set; } = new List<ItemSaveData>();
    }

    /// <summary>A base item the drop roll can pick from, taken from the ItemData content.</summary>
    public class ItemTemplate
    {
        public string ItemName { get; set; }
        public ItemTypes ItemType { get; set; }
        public List<ItemImplicitTypes> ImplicitPool { get; set; }
        public List<ItemExplicitTypes> ExplicitPool { get; set; }

        /// <summary>The classes that can wield or wear it (<see cref="GearClassRules"/>); none named is everyone.</summary>
        public List<string> Classes { get; set; }
    }

    /// <summary>
    /// Decides what clearing a PvE location is worth.
    ///
    /// The server pays out from this rather than from a total the client reports, because a
    /// self-reported total is unbounded: fabricated XP and gear inflate a party's power, and PvP
    /// power is computed from that same persisted roster — so trusting it would quietly undo the
    /// server-authoritative PvP work.
    ///
    /// The budget is derived from the location itself: tier decides how many waves must be survived,
    /// each wave a fixed number of enemies, and enemy level climbs on the same interval the combat
    /// scene uses. Rewards therefore reflect the fight the location demands, not the client's account
    /// of it. This intentionally does not try to match a particular playthrough kill-for-kill — the
    /// server defines what the clear is worth.
    /// </summary>
    public static class RunRewardCalculator
    {
        /// <summary>Mirrors the client's GameCharacter.GetExperienceWorth so a kill is valued the same.</summary>
        public static long ExperienceForEnemy(long enemyLevel, long enemyMaxHealth)
            => (enemyLevel * 50) + (enemyMaxHealth / 10);

        /// <summary>
        /// Rolls the rewards for clearing a location. <paramref name="random"/> is injected so the
        /// caller owns the entropy and tests can be deterministic. <paramref name="rarityStepsDown"/> lowers
        /// every item's rarity before its attributes are rolled (an auto-fight's gear, <see cref="AutoFightRules"/>).
        /// <paramref name="site"/> is the kind of place fought: an open-field one is fought and paid by
        /// <see cref="WavePlan"/>. Left out (an ambush), the run is priced as a placed fight.
        /// </summary>
        public static RunRewards Calculate(
            int locationLevel,
            int locationTier,
            RunTuning tuning,
            IReadOnlyList<ItemTemplate> itemTemplates,
            Random random,
            int rarityStepsDown = 0,
            LocationType? site = null,
            bool forceBoss = false,
            int lowestTier = 1,
            RarityOdds odds = RarityOdds.Worlds)
        {
            var rewards = new RunRewards();
            if (tuning == null)
                return rewards;

            bool open = site.HasValue && WavePlan.IsWaveArena(site.Value);
            int waves = open ? WavePlan.Waves(tuning, locationTier) : WavePlan.PlacedWaves(tuning, locationTier, site);
            double share = open ? WavePlan.PayShare(tuning, locationTier) : 1.0;
            double experience = 0;
            int levelInterval = Math.Max(1, tuning.EnemyLevelIncreaseInterval);
            int baseLevel = Math.Max(1, locationLevel);

            for (int wave = 0; wave < waves; wave++)
            {
                // Enemy level climbs on the same cadence the combat scene uses.
                int enemyLevel = baseLevel + (wave / levelInterval);
                long enemyHealth = ScaledEnemyHealth(tuning, enemyLevel);

                // Some of the wave is elite, on the same schedule the combat scene spawns them - an
                // elite is tougher and worth more, and a run priced as if every enemy were a trash
                // mob would pay for an easier fight than the one the location demands.
                int perWave = open ? WavePlan.EnemiesInWave(tuning, locationTier, wave + 1) : Math.Max(1, tuning.EnemiesRequiredPerWave);
                int elites = Math.Min(perWave, Math.Max(0, EliteRules.ElitesInWave(tuning, wave + 1)));

                for (int i = 0; i < perWave; i++)
                {
                    bool isElite = i < elites;

                    long health = isElite ? EliteRules.EliteHealth(enemyHealth) : enemyHealth;
                    long enemyExperience = ExperienceForEnemy(enemyLevel, health);
                    experience += (isElite ? EliteRules.EliteExperience(enemyExperience) : enemyExperience) * share;
                }
            }

            // Gear through the drop plan, enemy by enemy at the same odds. Sites and horde fights roll the plan when the
            // run opens and pass no templates here, so nothing is rolled twice (server-run-drops.md).
            if (itemTemplates != null && itemTemplates.Count > 0)
                rewards.Items = RunDropPlan.Items(RunDropPlan.Roll(locationLevel, locationTier, tuning, itemTemplates, null,
                    random, site, rarityStepsDown, lowestTier: lowestTier <= 1 ? (Func<Random, int>)null : _ => lowestTier, odds: odds));

            rewards.Experience = (long)Math.Round(experience);

            // From tier 3 up the run ends on a boss, and the wave does not end until it is dead. It
            // is most of the last wave's difficulty, so it has to be most of its price too.
            if (BossRules.HasBoss(tuning, locationTier, forceBoss))
            {
                int finalLevel = baseLevel + ((waves - 1) / levelInterval);
                long bossHealth = BossRules.BossHealth(ScaledEnemyHealth(tuning, finalLevel));

                rewards.Experience += BossRules.BossExperience(ExperienceForEnemy(finalLevel, bossHealth));
            }

            // Gold is priced last, off the experience the whole clear came to. It is not a drop and
            // never was one - see GoldRules - so there is nothing to roll here, only to convert.
            rewards.Gold = GoldRules.GoldForClear(rewards.Experience);

            return rewards;
        }

        /// <summary>
        /// How many enemies a run at this tier puts in front of the party: every wave's count, plus the
        /// boss from the tier that has one. It is the plan <see cref="Calculate"/> prices, so a kill tally
        /// a client reports can be held to it (<see cref="QuestRules.ClampKills"/>).
        /// </summary>
        public static int PlannedEnemies(int locationTier, RunTuning tuning, LocationType? site = null, bool forceBoss = false)
        {
            if (tuning == null) return 0;
            bool open = site.HasValue && WavePlan.IsWaveArena(site.Value);
            int waves = open ? WavePlan.Waves(tuning, locationTier) : WavePlan.PlacedWaves(tuning, locationTier, site);
            int total = 0;
            for (int wave = 0; wave < waves; wave++)
                total += open ? WavePlan.EnemiesInWave(tuning, locationTier, wave + 1) : Math.Max(1, tuning.EnemiesRequiredPerWave);
            if (BossRules.HasBoss(tuning, locationTier, forceBoss)) total += 1;
            return total;
        }

        /// <summary>
        /// The enemy the reward is priced from. Via <see cref="EnemyStatScaling"/> so this is the same
        /// health the client gives that enemy - the two used to differ by one level of scaling, and the
        /// payout was 7-15% light as a result.
        /// </summary>
        internal static long ScaledEnemyHealth(RunTuning tuning, int enemyLevel)
        {
            long scaled = EnemyStatScaling.ScaledHealth(
                tuning.BaseEnemyHealth, enemyLevel, tuning.EnemyHealthMultiplierPerLevel);

            return scaled < 1 ? 1 : scaled;
        }

        /// <summary>
        /// Builds a persisted item from a content template, running the same rarity/tier/attribute
        /// rolls the client's drop path uses.
        /// </summary>
        internal static ItemSaveData RollItem(ItemTemplate template, int enemyLevel, int rarityStepsDown, Random random, int lowestTier = 1,
            RarityOdds odds = RarityOdds.Worlds)
        {
            if (template == null)
                return null;

            var item = new ItemSaveData
            {
                Id = Guid.NewGuid().ToString(),
                ItemName = template.ItemName,
                ItemType = template.ItemType,
                ItemCount = 1
            };

            ItemRarityTypes? rarity = null;
            if (rarityStepsDown > 0)
                rarity = ItemRarityRules.Step(ItemDropCalculator.CalculateRarity(enemyLevel, random, odds), -rarityStepsDown, odds: odds);

            ItemDropCalculator.ApplyDropProperties(item, enemyLevel, template.ImplicitPool, template.ExplicitPool, rarity, random, lowestTier, odds);
            return item;
        }
    }
}
