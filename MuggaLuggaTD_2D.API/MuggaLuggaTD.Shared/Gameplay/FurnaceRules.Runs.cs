using System;
using System.Collections.Generic;
using Enums;
using Items.Models;
using StateManagement.Models;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>What one stretch of waves pays (docs/design/furnace.md §6, Unity repo). No gold, and nothing else drops.</summary>
    public sealed class FurnacePay
    {
        public long Experience;
        public List<MaterialGrant> Materials = new List<MaterialGrant>();
    }

    /// <summary>
    /// A run of the Furnace as the server keeps it: its checkpoints, how much of what it reports is believed, what its waves pay, and the
    /// Workshop's ranks. The server doesn't see the fight: it holds a report to the least time the waves could take and to the foes they hold.
    /// </summary>
    public static partial class FurnaceRules
    {
        /// <summary>The delve's checkpoint that brings the herald's letter: the second stratum's boss, the Crystal Matriarch (§8).</summary>
        public const int OpensAtDepth = 2 * DelveRules.LegsPerStratum;

        /// <summary>The herald whose letter opens it.</summary>
        public const string Herald = "Cael of the Last Ward";

        // Checkpoints ----------------------------------------------------

        /// <summary>The next checkpoint after <paramref name="held"/> waves: the end of the stretch a run is paid by.</summary>
        public static int NextCheckpoint(int held) => ((Math.Max(0, held) / BossEvery) + 1) * BossEvery;

        public static bool IsCheckpoint(int wave) => wave > 0 && wave % BossEvery == 0;

        /// <summary>The last checkpoint among <paramref name="held"/> waves; 0 for none.</summary>
        public static int CheckpointIn(int held) => Math.Max(0, held) / BossEvery * BossEvery;

        /// <summary>Held this season, it changes the Furnace's look on the player's map (D16).</summary>
        public const int SecondLookWave = 50;

        /// <summary>How many runs of a UTC day are paid. Later ones still count for the best and the checkpoints.</summary>
        public const int PaidRunsADay = 3;

        /// <summary>
        /// The deepest wave that pays, and the deepest that counts at all. The server doesn't see the fight, so without an end one paid run
        /// could report waves for hours; no company gets near the second (its husks are thousands of times as strong as wave 45's).
        /// </summary>
        public const int PaidTo = 100, DeepestCounted = 200;

        /// <summary>A run without a word for this long is over, and keeps what it was paid.</summary>
        public static readonly TimeSpan OpenFor = TimeSpan.FromMinutes(90);

        // What is believed -----------------------------------------------

        /// <summary>The way in and the last blow of a wave, on top of the time its longest lane takes to send it.</summary>
        public const double LeastWaveSeconds = 2;

        /// <summary>Slack on a stretch's clock: the post, and waves that overlapped the checkpoint before it.</summary>
        public const double ClockSlackSeconds = 15;

        /// <summary>The least time wave <paramref name="number"/> can take on the field of <paramref name="seed"/>.</summary>
        public static double LeastSecondsOf(int seed, int number)
        {
            int longest = 0;
            foreach (var lane in Wave(seed, number).Lanes) longest = Math.Max(longest, lane.All);
            return LeastWaveSeconds + (longest * LaneSendsEvery);
        }

        /// <summary>
        /// The last wave the server takes of a run that says it held <paramref name="held"/>: never past the next checkpoint, no faster than
        /// the waves could have come since the last pay, and no further than its kills reach.
        /// </summary>
        /// <param name="start">The checkpoint the run began at.</param>
        /// <param name="paid">The last wave taken so far (the start, before the first).</param>
        /// <param name="kills">Everything slain in the run so far.</param>
        /// <param name="seconds">Since the last wave was taken, or since the run began: idle time is not saved up.</param>
        /// <param name="wait">How many more seconds the next wave refused for its time needs; 0 when time refused none.</param>
        public static int Believed(int seed, int start, int paid, int held, int kills, double seconds, out double wait)
        {
            wait = 0;
            double left = seconds + ClockSlackSeconds;
            long foes = 0;
            for (int wave = start + 1; wave <= paid; wave++) foes += FoesIn(wave);

            int last = Math.Min(DeepestCounted, Math.Min(held, NextCheckpoint(paid))), taken = paid;
            for (int wave = paid + 1; wave <= last; wave++)
            {
                foes += FoesIn(wave);
                if (kills < foes) return taken;
                left -= LeastSecondsOf(seed, wave);
                if (left < 0)
                {
                    wait = -left;
                    for (int rest = wave + 1; rest <= last; rest++) wait += LeastSecondsOf(seed, rest);
                    return taken;
                }
                taken = wave;
            }
            return taken;
        }

        // What it pays ---------------------------------------------------

        public const int CindersPerWave = 10;
        public const int LivingEmberFrom = 20, BrightEmberFrom = 40, WhiteEmberFrom = 60, WavesPerEmber = 5;
        public const int PhoenixAshFrom = 30, PhoenixAshOneIn = 6;

        /// <summary>A husk's experience against the same foe's in a tier IV open field.</summary>
        public const double ExperienceShare = 1.0 / 3;

        /// <summary>A Furnace unique (§7.3): on boss waves from here, one in this many; the season's first is certain. <i>(tune)</i></summary>
        public const int UniqueFrom = 40, UniqueOneIn = 4;

        /// <summary>From this wave the least a unique may be is Legendary; before it, Rare.</summary>
        public const int LegendaryUniqueFrom = 60;

        public static ItemRarityTypes LeastUniqueRarity(int wave) => wave >= LegendaryUniqueFrom ? ItemRarityTypes.Legendary : ItemRarityTypes.Rare;

        /// <summary>The lowest gear tier of a unique, so a deep one is worth wearing. <i>(tune)</i></summary>
        public static int LowestUniqueTier(int wave) => wave >= LegendaryUniqueFrom ? 8 : 6;

        /// <summary>
        /// The uniques waves <paramref name="first"/> to <paramref name="last"/> leave: any of the three, never above what is found at home
        /// (no world's own rarity). <paramref name="hadOne"/>: this season has given one, so the next is by the dice. The caller owns those.
        /// </summary>
        public static List<ItemSaveData> UniquesFor(int first, int last, bool hadOne, IList<ItemTemplate> templates, Random dice,
            RarityOdds odds = RarityOdds.Worlds)
        {
            var left = new List<ItemSaveData>();
            for (int wave = Math.Max(UniqueFrom, first); wave <= Math.Min(last, PaidTo); wave++)
            {
                if (!IsBossWave(wave) || (hadOne && dice.Next(UniqueOneIn) != 0)) continue;
                var piece = MakeUnique(wave, templates, dice, odds);
                if (piece == null) continue;
                left.Add(piece);
                hadOne = true;
            }
            return left;
        }

        /// <summary>The piece itself, with no chance roll; null when no template fits its slot. <paramref name="id"/>: this one, or any.</summary>
        public static ItemSaveData MakeUnique(int wave, IList<ItemTemplate> templates, Random dice, RarityOdds odds = RarityOdds.Worlds, string id = null)
        {
            var any = BossInfluenceRules.Of(OtherWorld.Furnace);
            return BossInfluenceRules.MakeWith(BossInfluenceRules.Find(id) ?? any[dice.Next(any.Count)], LevelOf(wave), templates,
                BossInfluenceRules.RollFrom(LeastUniqueRarity(wave), dice, ItemRarityRules.BestAtHome, odds), dice, LowestUniqueTier(wave));
        }

        public static int CindersOf(int wave) => CindersPerWave + wave;

        /// <summary>The Embers wave <paramref name="wave"/> pays: which, and how many (0 for most waves).</summary>
        public static (string Ember, int Count) EmbersOf(int wave)
        {
            if (wave < LivingEmberFrom || wave % WavesPerEmber != 0) return (null, 0);
            string ember = wave >= WhiteEmberFrom ? FireTemperRules.WhiteEmber : wave >= BrightEmberFrom ? FireTemperRules.BrightEmber : FireTemperRules.LivingEmber;
            return (ember, IsBossWave(wave) ? 2 : 1);
        }

        public static long ExperienceOf(RunTuning tuning, int wave)
        {
            if (tuning == null) return 0;
            int level = LevelOf(wave);
            long health = RunRewardCalculator.ScaledEnemyHealth(tuning, level);
            int elites = ElitesIn(wave);
            double one = RunRewardCalculator.ExperienceForEnemy(level, health);
            double elite = EliteRules.EliteExperience(RunRewardCalculator.ExperienceForEnemy(level, EliteRules.EliteHealth(health)));
            double all = ((HusksIn(wave) - elites) * one + elites * elite) * WavePlan.PayShare(tuning, RiftRules.HighestTier);
            if (IsBossWave(wave)) all += BossRules.BossExperience(RunRewardCalculator.ExperienceForEnemy(level, BossRules.BossHealth(health)));
            return (long)Math.Round(all * ExperienceShare);
        }

        /// <summary>What waves <paramref name="first"/> to <paramref name="last"/> pay, none past <see cref="PaidTo"/>. The caller owns the dice.</summary>
        public static FurnacePay PayFor(RunTuning tuning, int first, int last, Random dice)
        {
            var pay = new FurnacePay();
            var goods = new SortedDictionary<string, int>(StringComparer.Ordinal);
            void Add(string name, int count) { if (count > 0) goods[name] = (goods.TryGetValue(name, out int had) ? had : 0) + count; }

            for (int wave = Math.Max(1, first); wave <= Math.Min(last, PaidTo); wave++)
            {
                pay.Experience += ExperienceOf(tuning, wave);
                Add(FireTemperRules.Cinder, CindersOf(wave));
                var (ember, count) = EmbersOf(wave);
                Add(ember, count);
                if (wave >= PhoenixAshFrom && IsBossWave(wave) && dice.Next(PhoenixAshOneIn) == 0) Add(FireTemperRules.PhoenixAsh, 1);
            }
            foreach (var good in goods) pay.Materials.Add(new MaterialGrant { MaterialName = good.Key, Quantity = good.Value });
            return pay;
        }

        // The Workshop ---------------------------------------------------

        public const int HighestRank = 10;
        public const double PerRank = 0.1;

        /// <summary>What a rank costs in Cinders, times the rank. A ward's costs half as much again.</summary>
        public const int CindersPerRank = 300;

        /// <summary>What the Workshop raises, in its book's order.</summary>
        public static readonly FurnacePiece[] Workshop =
        {
            FurnacePiece.GreatWard, FurnacePiece.WardStone, FurnacePiece.Archer, FurnacePiece.Mage, FurnacePiece.Ballista, FurnacePiece.Frost,
            FurnacePiece.Wall, FurnacePiece.Spikes,
        };

        public static double RankFactor(int rank) => 1 + (PerRank * Math.Max(0, Math.Min(HighestRank, rank)));

        /// <summary>The Cinders that raise <paramref name="piece"/> to <paramref name="rank"/> from the one below.</summary>
        public static int RankCost(FurnacePiece piece, int rank) =>
            CindersPerRank * rank * (piece == FurnacePiece.WardStone || piece == FurnacePiece.GreatWard ? 3 : 2) / 2;

        /// <summary>
        /// Why <paramref name="piece"/> can't be raised to <paramref name="rank"/> now, or null. The rank is named by who asks, so a button
        /// pressed twice buys one.
        /// </summary>
        public static string WhyNotRaise(FurnacePiece piece, int has, int rank)
        {
            if (Array.IndexOf(Workshop, piece) < 0) return "The Workshop does not raise that.";
            if (has >= HighestRank) return "It is as high as the Workshop goes.";
            return rank == has + 1 ? null : $"It is at rank {has}.";
        }
    }
}
