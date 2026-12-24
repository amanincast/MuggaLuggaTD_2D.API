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

        /// <summary>
        /// The empower level a Great Rift fight must be at for this to fall (<see cref="RiftEmpowerRules"/>); 0 for every
        /// other drop. The stored plan holds them all, so starting again at another level never re-rolls one.
        /// </summary>
        public int Empower { get; set; }

        /// <summary>
        /// This piece's one draw, from 0 to 1, taken as the plan is first stored: a player's share of a fight together keeps it when the draw
        /// is under the share (<see cref="RunDropPlan.AtShare"/>). Kept with the plan, so going in again with more or fewer players never draws
        /// again. 0 stays whole for everyone. The server's alone: never sent.
        /// </summary>
        public double? Draw { get; set; }

        /// <summary>
        /// The piece this one stands in for (<see cref="TopRarityRules.With"/>): one that belongs to a place of one player's world, and leaves
        /// again when the plan goes on without it (<see cref="TopRarityRules.Without"/>). An empty one: it was added. The server's alone.
        /// </summary>
        public RunDrop InPlaceOf { get; set; }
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
        ///
        /// <para><paramref name="waves"/> sets an open field's wave count where the fight is not the tier's own: a caravan
        /// fight is <see cref="CaravanRules.Waves"/> waves at its tier (phase 2). Placed fights ignore it.</para>
        /// </summary>
        public static List<RunDrop> Roll(
            int locationLevel,
            int locationTier,
            RunTuning tuning,
            IReadOnlyList<ItemTemplate> itemTemplates,
            IReadOnlyList<MaterialTemplate> materials,
            Random random,
            LocationType? site = null,
            int rarityStepsDown = 0,
            int? waves = null,
            Func<Random, int> lowestTier = null,
            RarityOdds odds = RarityOdds.Worlds)
        {
            var drops = new List<RunDrop>();
            if (tuning == null || random == null) return drops;
            bool gear = itemTemplates != null && itemTemplates.Count > 0;
            bool stuff = materials != null && materials.Count > 0;

            bool open = site.HasValue && WavePlan.IsWaveArena(site.Value);
            int waveCount = open ? (waves is int w && w > 0 ? w : WavePlan.Waves(tuning, locationTier))
                                 : WavePlan.PlacedWaves(tuning, locationTier, site);
            double share = open ? WavePlan.PayShare(tuning, locationTier) : 1.0;
            int levelInterval = Math.Max(1, tuning.EnemyLevelIncreaseInterval);
            int baseLevel = Math.Max(1, locationLevel);
            int kill = 0;

            for (int wave = 0; wave < waveCount; wave++)
            {
                int enemyLevel = baseLevel + (wave / levelInterval);
                int perWave = open ? WavePlan.EnemiesInWave(tuning, locationTier, wave + 1) : Math.Max(1, tuning.EnemiesRequiredPerWave);
                for (int i = 0; i < perWave; i++)
                {
                    kill++;
                    // An open-field enemy is one of many: it drops at its share of the usual odds.
                    if (gear && ItemDropCalculator.ShouldDropItem(enemyLevel, random) && (share >= 1.0 || random.NextDouble() < share))
                    {
                        // The lowest gear tier is asked per piece: the delve's climbs between depths by a roll (riftborn-world §8).
                        var item = RunRewardCalculator.RollItem(GearClassRules.Pick(itemTemplates, random), enemyLevel, rarityStepsDown, random,
                            lowestTier?.Invoke(random) ?? 1, odds);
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

        /// <summary>The drops a fight at this empower level has: every one that asks for no more.</summary>
        public static List<RunDrop> AtEmpower(IEnumerable<RunDrop> plan, int empower) =>
            plan?.Where(d => d != null && d.Empower <= empower).ToList();

        /// <summary>The drops one player of a fight together keeps at their share; all of them at 1. A piece never drawn for is kept.</summary>
        public static List<RunDrop> AtShare(IEnumerable<RunDrop> plan, double share) =>
            plan?.Where(d => d != null && (share >= 1.0 || !(d.Draw is double draw) || draw < share)).ToList();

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

        /// <summary>
        /// The enemies of an open field of <paramref name="waves"/> waves at <paramref name="tier"/>: what a caravan fight's
        /// plan numbers, and so what its claim's kills are held to. No boss: neither fight has one.
        /// </summary>
        public static int OpenFieldEnemies(RunTuning tuning, int tier, int waves)
        {
            if (tuning == null) return 0;
            int total = 0;
            for (int wave = 1; wave <= waves; wave++) total += WavePlan.EnemiesInWave(tuning, tier, wave);
            return total;
        }

        /// <summary>
        /// The drops kept at a share (phase 2): each one stays with chance <paramref name="share"/>. A road skirmish pays half
        /// a run (<see cref="AmbushRules.RewardShare"/>); cutting the plan before the fight, rather than the grant after it,
        /// keeps what falls what is kept.
        /// </summary>
        public static List<RunDrop> Kept(IEnumerable<RunDrop> plan, double share, Random random)
        {
            if (plan == null) return new List<RunDrop>();
            if (share >= 1.0 || random == null) return plan.Where(d => d != null).ToList();
            return plan.Where(d => d != null && random.NextDouble() < share).ToList();
        }
    }
}
