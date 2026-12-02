using System;
using System.Collections.Generic;
using System.Linq;
using Items.Utilities;
using MuggaLuggaTD.Shared.World;
using StateManagement.Models;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// One thing a run will drop (docs/design/server-run-drops.md): on the <see cref="Kill"/>-th enemy the party fells,
    /// a piece of gear (<see cref="Item"/>, fully rolled) or one of a material (<see cref="Material"/>).
    /// </summary>
    public class RunDrop
    {
        /// <summary>The n-th enemy felled in the run (from 1) that drops it.</summary>
        public int Kill { get; set; }

        /// <summary>The piece, rolled in full: what falls is what is granted. Null for a material.</summary>
        public ItemSaveData Item { get; set; }

        /// <summary>The material's name (MaterialData), or null for gear.</summary>
        public string Material { get; set; }

        public int Quantity { get; set; }
    }

    /// <summary>
    /// What a run drops, decided by the server before the fight (ClickUp 32; Mike, 2026-12-01: "what falls is what you
    /// keep"). The fight shows exactly these, on the kills they name, and a won run grants exactly those up to the kills
    /// made. Before, the client rolled drops for show and the server rolled the real ones at the claim, so a legendary
    /// that fell never reached the vault.
    ///
    /// <para>The plan walks the same waves, enemy levels and odds the run has always been paid by: gear at
    /// <see cref="ItemDropCalculator.ShouldDropItem"/> (an open field's enemies at their share), materials at
    /// <see cref="MaterialRewardCalculator.DropChanceFor"/>. <see cref="RunRewardCalculator.Calculate"/> and
    /// <see cref="MaterialRewardCalculator.Calculate"/> roll through it too, so the run kinds that still pay at the claim
    /// (phase 2) keep the same odds.</para>
    /// </summary>
    public static class RunDropPlan
    {
        /// <summary>
        /// Rolls a run's drops, enemy by enemy, numbering each enemy in the order the plan meets them. Either list of
        /// templates may be null, and then nothing of that kind drops. The boss, from the tier that has one, drops
        /// nothing of its own, as it never did.
        /// </summary>
        public static List<RunDrop> Roll(
            int locationLevel,
            int locationTier,
            RunTuning tuning,
            IReadOnlyList<ItemTemplate> itemTemplates,
            IReadOnlyList<MaterialTemplate> materials,
            Random random,
            LocationType? site = null,
            int rarityStepsDown = 0)
        {
            var drops = new List<RunDrop>();
            if (tuning == null || random == null) return drops;
            bool gear = itemTemplates != null && itemTemplates.Count > 0;
            bool stuff = materials != null && materials.Count > 0;

            bool open = site.HasValue && WavePlan.IsWaveArena(site.Value);
            int waves = open ? WavePlan.Waves(tuning, locationTier) : WavePlan.PlacedWaves(tuning, locationTier, site);
            double share = open ? WavePlan.PayShare(tuning, locationTier) : 1.0;
            int levelInterval = Math.Max(1, tuning.EnemyLevelIncreaseInterval);
            int baseLevel = Math.Max(1, locationLevel);
            int kill = 0;

            for (int wave = 0; wave < waves; wave++)
            {
                int enemyLevel = baseLevel + (wave / levelInterval);
                int perWave = open ? WavePlan.EnemiesInWave(tuning, locationTier, wave + 1) : Math.Max(1, tuning.EnemiesRequiredPerWave);
                for (int i = 0; i < perWave; i++)
                {
                    kill++;
                    // An open-field enemy is one of many: it drops at its share of the usual odds.
                    if (gear && ItemDropCalculator.ShouldDropItem(enemyLevel, random) && (share >= 1.0 || random.NextDouble() < share))
                    {
                        var item = RunRewardCalculator.RollItem(itemTemplates[random.Next(itemTemplates.Count)], enemyLevel, rarityStepsDown, random);
                        if (item != null) drops.Add(new RunDrop { Kill = kill, Item = item, Quantity = 1 });
                    }
                    if (stuff && random.NextDouble() < MaterialRewardCalculator.DropChanceFor(enemyLevel) * share)
                    {
                        var material = MaterialRewardCalculator.Roll(enemyLevel, materials, random);
                        if (material?.MaterialName != null)
                            drops.Add(new RunDrop { Kill = kill, Material = material.MaterialName, Quantity = 1 });
                    }
                }
            }
            return drops;
        }

        /// <summary>The drops a run reached: every one on a kill up to <paramref name="kills"/>.</summary>
        public static List<RunDrop> Reached(IEnumerable<RunDrop> plan, int kills) =>
            plan?.Where(d => d != null && d.Kill >= 1 && d.Kill <= kills).ToList() ?? new List<RunDrop>();

        /// <summary>The gear among <paramref name="drops"/>.</summary>
        public static List<ItemSaveData> Items(IEnumerable<RunDrop> drops) =>
            drops?.Where(d => d?.Item != null).Select(d => d.Item).ToList() ?? new List<ItemSaveData>();

        /// <summary>The materials among <paramref name="drops"/>, one grant per name, in name order.</summary>
        public static List<MaterialGrant> Materials(IEnumerable<RunDrop> drops) =>
            drops?.Where(d => d != null && d.Item == null && d.Material != null)
                .GroupBy(d => d.Material, StringComparer.Ordinal)
                .Select(g => new MaterialGrant { MaterialName = g.Key, Quantity = g.Sum(d => Math.Max(1, d.Quantity)) })
                .OrderBy(g => g.MaterialName, StringComparer.Ordinal)
                .ToList() ?? new List<MaterialGrant>();

        /// <summary>
        /// The kills a claim is believed for: what the client reports, held to the fight the run plans
        /// (<see cref="RunRewardCalculator.PlannedEnemies"/>), and never below none.
        /// </summary>
        public static int ClampKills(int reported, int planned) => Math.Max(0, Math.Min(reported, Math.Max(0, planned)));
    }
}
