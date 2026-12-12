using System;
using System.Collections.Generic;
using System.Linq;
using Enums;
using Items.Models;
using StateManagement.Models;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// The delve's rewards (design earth-kingdom §7, queue #5; Cowork 23g-23g3): <b>Geodes</b> and <b>gems</b>.
    /// <list type="bullet">
    /// <item><b>Geodes</b> drop in the delve's chambers: every leg gives a <see cref="Geode"/>, a boss leg a
    /// <see cref="DeepGeode"/> instead, and a stratum boss both (<see cref="ForLeg"/>). They are materials in the wallet.</item>
    /// <item><b>Cracking</b> one at the Forge (<see cref="Crack"/>, <see cref="CrackGold"/>) gives crystals weighted to
    /// Earth, a rarity shard or two, and a chance at a gem. A Deep Geode gives more, better crystals and shards, a better
    /// chance at a gem, and the only chance at a <b>Flawless</b> one: the deeper the geode, the stronger the gem.</item>
    /// <item><b>Gems</b> (also wallet materials) are <b>set</b> into a piece (<see cref="Set"/>): one socket a piece, a small
    /// fixed stat by gem (<see cref="StatOf"/>): Garnet health, Topaz damage %, Jade cooldown %, Onyx defense %. A
    /// Flawless gem gives twice that. The gem is carried as one more explicit line flagged <see cref="ItemExplicitAttribute.Gem"/>,
    /// so it reaches every stat the piece gives exactly as a rolled line does, and lasts beyond the season (items are kept).</item>
    /// <item>The socket is never lost: setting a gem in a taken socket returns the old one to the wallet, and so does
    /// breaking the piece down (<see cref="ForgeRules.SalvageTable"/>). Tempering, ascending and reforging keep it as it is.</item>
    /// </list>
    /// Mike, 2026-12-06: every number in 23g is a placeholder for Claude Code to set; these are a first pass (tune).
    /// </summary>
    public static class GemRules
    {
        /// <summary>The geodes (MaterialData, <see cref="MaterialCategory.Geode"/>).</summary>
        public const string Geode = "Geode";
        public const string DeepGeode = "Deep Geode";

        /// <summary>The four gems, in the order they are shown.</summary>
        public static readonly string[] Gems = { "Garnet", "Topaz", "Jade", "Onyx" };

        /// <summary>A Flawless gem's name is this before the gem's.</summary>
        public const string FlawlessPrefix = "Flawless ";

        /// <summary>Every gem material: the four, then the four Flawless.</summary>
        public static IEnumerable<string> AllGems => Gems.Concat(Gems.Select(g => FlawlessPrefix + g));

        public static bool IsGeode(string name) => name == Geode || name == DeepGeode;

        public static bool IsGem(string name) => name != null && Array.IndexOf(Gems, BaseOf(name)) >= 0;

        public static bool IsFlawless(string name) => name != null && name.StartsWith(FlawlessPrefix, StringComparison.Ordinal);

        /// <summary>The gem without its grade: "Flawless Topaz" is a Topaz.</summary>
        public static string BaseOf(string name) => IsFlawless(name) ? name.Substring(FlawlessPrefix.Length) : name;

        // -----------------------------------------------------------------
        // What a gem gives
        // -----------------------------------------------------------------

        /// <summary>
        /// The line a gem adds: Garnet +40 health (twice a Common tier-1 health line's top), Topaz +6% damage of every affinity,
        /// Jade -5% cooldown, Onyx +8% defense. A Flawless gem twice that. Null for a name that is not a gem.
        /// </summary>
        public static (ItemExplicitTypes Type, float Value)? StatOf(string gem)
        {
            float grade = IsFlawless(gem) ? 2f : 1f;
            switch (BaseOf(gem))
            {
                case "Garnet": return (ItemExplicitTypes.Health, 40f * grade);
                case "Topaz": return (ItemExplicitTypes.DamagePercent, 6f * grade);
                case "Jade": return (ItemExplicitTypes.CooldownPercent, 5f * grade);
                case "Onyx": return (ItemExplicitTypes.IncreasedDefensePercent, 8f * grade);
                default: return null;
            }
        }

        /// <summary>What a set gem adds to the piece's power, in place of an ordinary line's: 25, a Flawless one 40.</summary>
        public static float PowerOf(string gem) => IsFlawless(gem) ? 40f : 25f;

        /// <summary>The line a gem sets in a piece.</summary>
        public static ItemExplicitAttribute LineOf(string gem)
        {
            var stat = StatOf(gem);
            return stat == null ? null : new ItemExplicitAttribute { Type = stat.Value.Type, Value = stat.Value.Value, Gem = gem };
        }

        /// <summary>The gem set in a piece, or null for an empty socket.</summary>
        public static string GemOf(IItemData item) => item?.ExplicitAttributes?.FirstOrDefault(a => a?.Gem != null)?.Gem;

        public static bool IsGemLine(ItemExplicitAttribute attribute) => attribute?.Gem != null;

        // -----------------------------------------------------------------
        // Setting a gem
        // -----------------------------------------------------------------

        /// <summary>Setting a gem: 100 gold and 20 a tier (a tier-5 piece 200). Swapping costs the same.</summary>
        public const long SetGoldBase = 100;
        public const long SetGoldPerTier = 20;

        public static long SetGold(IItemData item) => SetGoldBase + SetGoldPerTier * Math.Max(1, (int)(item?.PowerTier ?? 0));

        /// <summary>The gem itself and the gold.</summary>
        public static ForgeCost SetCost(IItemData item, string gem) => ForgeRules.Cost(gem, 1, SetGold(item));

        /// <summary>Why <paramref name="gem"/> can't be set in <paramref name="item"/>, or null.</summary>
        public static string CantSet(IItemData item, string gem)
        {
            if (!ForgeRules.IsForgeable(item)) return "Only gear takes a gem.";
            if (string.IsNullOrEmpty(gem)) return "Choose a gem.";
            if (!IsGem(gem)) return $"{gem} is not a gem.";
            if (GemOf(item) == gem) return $"It already holds a {gem}.";
            return null;
        }

        /// <summary>Sets <paramref name="gem"/> in the piece's one socket; returns the gem it held before (back to the wallet), or null.</summary>
        public static string Set(IItemData item, string gem)
        {
            if (item.ExplicitAttributes == null) item.ExplicitAttributes = new List<ItemExplicitAttribute>();
            string was = GemOf(item);
            item.ExplicitAttributes.RemoveAll(IsGemLine);
            item.ExplicitAttributes.Add(LineOf(gem));
            return was;
        }

        /// <summary>The piece with <paramref name="gem"/> set, for the card's arrows; the piece itself is left alone.</summary>
        public static ItemSaveData PreviewSet(IItemData item, string gem)
        {
            var copy = ForgeRules.Copy(item);
            Set(copy, gem);
            return copy;
        }

        // -----------------------------------------------------------------
        // Cracking a geode
        // -----------------------------------------------------------------

        /// <summary>Cracking costs the geode and 50 gold, a Deep Geode 100.</summary>
        public static long CrackGold(string geode) => geode == DeepGeode ? 100 : 50;

        public static ForgeCost CrackCost(string geode) => ForgeRules.Cost(geode, 1, CrackGold(geode));

        /// <summary>The chance at a gem: a Geode 25%, a Deep Geode 60% (a third of those Flawless).</summary>
        public static double GemChance(string geode) => geode == DeepGeode ? 0.6 : 0.25;
        public const double FlawlessShare = 1.0 / 3;

        /// <summary>The share of a geode's crystals that are Earth; the rest are any affinity.</summary>
        public const double EarthShare = 0.6;

        /// <summary>A Deep Geode's crystals are Major this often (a Geode's always Minor).</summary>
        public const double DeepMajorChance = 0.3;

        /// <summary>The fewest and most crystals: a Geode 2-4, a Deep Geode 3-5.</summary>
        public static (int Least, int Most) CrystalRange(string geode) => geode == DeepGeode ? (3, 5) : (2, 4);

        /// <summary>
        /// What cracking <paramref name="geode"/> gives, rolled. <paramref name="crystalName"/> names an affinity's crystal of a
        /// grade (from content); <paramref name="affinities"/> are those a crystal may be of. Crystals, then shards, then the
        /// gem, if one came.
        /// </summary>
        public static List<MaterialGrant> Crack(string geode, Random random, Func<AffinityTypes, MaterialTier, string> crystalName,
            IReadOnlyList<AffinityTypes> affinities)
        {
            var got = new List<MaterialGrant>();
            if (!IsGeode(geode) || random == null) return got;
            bool deep = geode == DeepGeode;

            void Add(string name)
            {
                if (string.IsNullOrEmpty(name)) return;
                var line = got.FirstOrDefault(g => g.MaterialName == name);
                if (line != null) line.Quantity++;
                else got.Add(new MaterialGrant { MaterialName = name, Quantity = 1 });
            }

            var (least, most) = CrystalRange(geode);
            int crystals = least + random.Next(most - least + 1);
            for (int i = 0; i < crystals; i++)
            {
                var affinity = random.NextDouble() < EarthShare || affinities == null || affinities.Count == 0
                    ? AffinityTypes.Earth
                    : affinities[random.Next(affinities.Count)];
                var grade = deep && random.NextDouble() < DeepMajorChance ? MaterialTier.Tier2 : MaterialTier.Tier1;
                Add(crystalName?.Invoke(affinity, grade));
            }

            // Shards: a Geode one (Common, a Rare one time in five); a Deep Geode two (Rare, a Legendary one time in ten).
            if (deep)
                for (int i = 0; i < 2; i++) Add(random.NextDouble() < 0.1 ? ForgeRules.LegendaryShard : ForgeRules.RareShard);
            else Add(random.NextDouble() < 0.2 ? ForgeRules.RareShard : ForgeRules.CommonShard);

            if (random.NextDouble() < GemChance(geode))
            {
                string gem = Gems[random.Next(Gems.Length)];
                Add(deep && random.NextDouble() < FlawlessShare ? FlawlessPrefix + gem : gem);
            }
            return got;
        }

        // -----------------------------------------------------------------
        // Where geodes drop
        // -----------------------------------------------------------------

        /// <summary>The geodes leg <paramref name="depth"/>'s chamber gives: a Geode; a boss's a Deep Geode; a stratum boss's both.</summary>
        public static List<string> ForLeg(int depth)
        {
            if (DelveRules.IsStratumBoss(depth)) return new List<string> { DeepGeode, Geode };
            if (DelveRules.IsBoss(depth)) return new List<string> { DeepGeode };
            return new List<string> { Geode };
        }

        /// <summary>
        /// Leg <paramref name="depth"/>'s geodes as drops for a fight of <paramref name="planned"/> kills, at about half way
        /// (a claim pays only the kills made, and a leg ends at its chamber), so any real clear reaches them.
        /// </summary>
        public static List<RunDrop> Drops(int depth, int planned)
        {
            var drops = new List<RunDrop>();
            if (planned <= 0) return drops;
            var geodes = ForLeg(depth);
            for (int i = 0; i < geodes.Count; i++)
            {
                int kill = Math.Max(1, Math.Min(Math.Max(1, planned - 1), (int)Math.Round(planned * (0.45 + 0.1 * i))));
                drops.Add(new RunDrop { Kill = kill, Material = geodes[i], Quantity = 1 });
            }
            return drops;
        }
    }
}
