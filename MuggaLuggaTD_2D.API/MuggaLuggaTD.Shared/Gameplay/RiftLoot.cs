using System;
using System.Collections.Generic;
using Enums;
using Items.Utilities;
using MuggaLuggaTD.Shared.World;
using StateManagement.Models;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// What a rift fight drops beyond a portal's run (design rift-fights §7, major-items #2, Mike's Q6 (a)). Rolled into the
    /// run's plan when it opens (<see cref="RunDropPlan"/>), so the fight shows it falling and the claim grants it; the
    /// client mints nothing.
    /// <list type="bullet">
    /// <item><b>A rift drop:</b> one piece in every rift run, one rarity above what its level would roll and at least
    /// Magic (<see cref="RiftRarity"/>), at the fight's middle kill.</item>
    /// <item><b>Rift Shards</b> (<see cref="ShardName"/>): every rift run drops <see cref="ShardsForWin"/> (1-3 at the
    /// Breach and a Lesser Rift, 2-4 at the Hollow, 3-5 at the Heart). They are spent at the Forge to rift-touch a piece
    /// (<see cref="ForgeRules.RiftTouch"/>), the only way to its line.</item>
    /// <item><b>The elites:</b> each wave's extra elite (<see cref="RiftRules.ExtraElitesPerWave"/>) is worth a chance at a
    /// shard (<see cref="EliteShardChance"/>) and at another rift drop (<see cref="EliteItemChance"/>). The server can't
    /// see which kill is the elite, so the plan rolls one chance a wave, on a kill in that wave's share of the fight.</item>
    /// <item><b>The Rift Lord</b> (the Heart) adds a chance at one more rift drop (<see cref="LordItemChance"/>).</item>
    /// </list>
    /// Every number is a first pass (tune).
    /// </summary>
    public static class RiftLoot
    {
        /// <summary>The material rifts drop and the Forge spends to rift-touch a piece (MaterialData).</summary>
        public const string ShardName = "Rift Shard";

        /// <summary>A rift drop is never below this.</summary>
        public const ItemRarityTypes LeastRarity = ItemRarityTypes.Magic;

        public const double EliteShardChance = 0.5;
        public const double EliteItemChance = 0.1;
        public const double LordItemChance = 0.5;

        /// <summary>One rarity above <paramref name="rolled"/>, at least <see cref="LeastRarity"/>, at most Legendary (worlds-story §6.1; GodLike in a season from before).</summary>
        public static ItemRarityTypes RiftRarity(ItemRarityTypes rolled, RarityOdds odds = RarityOdds.Worlds)
        {
            var up = ItemRarityRules.Step(rolled, 1, odds == RarityOdds.BeforeWorlds ? ItemRarityTypes.GodLike : ItemRarityRules.BestAtHome, odds);
            return ItemRarityRules.AtLeast(up, LeastRarity) ? up : LeastRarity;
        }

        /// <summary>The fewest and most shards a run at this rift site drops: 1-3, one more at the Hollow, two at the Heart.</summary>
        public static (int Least, int Most) ShardsForWin(RiftKind kind, int index)
        {
            int more = RiftRules.TierStep(kind, index) - 1 + (RiftRules.HasRiftLord(kind, index) ? 1 : 0);
            return (1 + more, 3 + more);
        }

        /// <summary>
        /// The rift's drops for a run of <paramref name="planned"/> kills over <paramref name="waves"/> waves at
        /// <paramref name="level"/>: placed on kills at shares of the fight (never the very last, so a win that counts one
        /// kill short still reaches them). Add them to the run's ordinary plan.
        /// </summary>
        public static List<RunDrop> Roll(RiftKind kind, int index, int level, int planned, int waves,
            IReadOnlyList<ItemTemplate> templates, Random random, int lowestTier = 1, RarityOdds odds = RarityOdds.Worlds)
        {
            var drops = new List<RunDrop>();
            if (random == null || planned <= 0) return drops;

            int At(double share) => Math.Max(1, Math.Min(planned, (int)Math.Round(planned * share)));
            void Item(double share)
            {
                var item = RiftItem(level, templates, random, lowestTier, odds);
                if (item != null) drops.Add(new RunDrop { Kill = At(share), Item = item, Quantity = 1 });
            }
            void Shard(double share) => drops.Add(new RunDrop { Kill = At(share), Material = ShardName, Quantity = 1 });

            Item(0.5);

            var (least, most) = ShardsForWin(kind, index);
            int shards = least + random.Next(most - least + 1);
            for (int i = 0; i < shards; i++) Shard(0.1 + 0.8 * (i + 1) / (shards + 1));

            for (int wave = 1; wave <= Math.Max(1, waves); wave++)
            {
                double share = (double)wave / (Math.Max(1, waves) + 1);
                for (int elite = 0; elite < RiftRules.ExtraElitesPerWave; elite++)
                {
                    if (random.NextDouble() < EliteShardChance) Shard(share);
                    if (random.NextDouble() < EliteItemChance) Item(share);
                }
            }

            if (RiftRules.HasRiftLord(kind, index) && random.NextDouble() < LordItemChance) Item(0.9);
            return drops;
        }

        /// <summary>
        /// What empowering a Great Rift fight adds to its drops, for every level at once: a Rift Shard at every second level,
        /// and one more rift drop that falls from a level rolled 1 to 10, so each level is a tenth of a chance at it. Each
        /// names the level it needs (<see cref="RunDrop.Empower"/>); <see cref="RunDropPlan.AtEmpower"/> keeps a fight's own.
        /// </summary>
        public static List<RunDrop> RollEmpowered(int level, int planned, IReadOnlyList<ItemTemplate> templates, Random random,
            RarityOdds odds = RarityOdds.Worlds)
        {
            var drops = new List<RunDrop>();
            if (random == null || planned <= 0) return drops;
            int At(double share) => Math.Max(1, Math.Min(planned, (int)Math.Round(planned * share)));

            for (int n = RiftEmpowerRules.LevelsPerShard; n <= RiftEmpowerRules.MaxLevel; n += RiftEmpowerRules.LevelsPerShard)
                drops.Add(new RunDrop { Kill = At(0.1 + 0.8 * n / (RiftEmpowerRules.MaxLevel + 1)), Material = ShardName, Quantity = 1, Empower = n });

            var item = RiftItem(level, templates, random, odds: odds);
            if (item != null)
                drops.Add(new RunDrop { Kill = At(0.75), Item = item, Quantity = 1, Empower = 1 + random.Next(RiftEmpowerRules.MaxLevel) });
            return drops;
        }

        /// <summary>One rift drop: a piece rolled at <paramref name="level"/>, one rarity up (<see cref="RiftRarity"/>).</summary>
        public static ItemSaveData RiftItem(int level, IReadOnlyList<ItemTemplate> templates, Random random, int lowestTier = 1,
            RarityOdds odds = RarityOdds.Worlds)
        {
            if (templates == null || templates.Count == 0 || random == null) return null;
            var template = GearClassRules.Pick(templates, random);
            if (template == null) return null;
            var item = new ItemSaveData
            {
                Id = Guid.NewGuid().ToString(),
                ItemName = template.ItemName,
                ItemType = template.ItemType,
                ItemCount = 1
            };
            var rarity = RiftRarity(ItemDropCalculator.CalculateRarity(level, random, odds), odds);
            ItemDropCalculator.ApplyDropProperties(item, level, template.ImplicitPool, template.ExplicitPool, rarity, random, lowestTier);
            return item;
        }
    }
}
