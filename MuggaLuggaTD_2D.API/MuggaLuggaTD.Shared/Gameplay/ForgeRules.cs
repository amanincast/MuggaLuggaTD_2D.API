using System;
using System.Collections.Generic;
using System.Linq;
using Enums;
using Items.Models;
using Items.Utilities;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>What a Forge action costs: materials by name, and gold.</summary>
    public class ForgeCost
    {
        public List<MaterialGrant> Materials { get; set; } = new List<MaterialGrant>();
        public long Gold { get; set; }
    }

    /// <summary>
    /// The Forge (Forge spec, Mike 2026-10-10): improving a piece of gear on the server. Phase 1 is Temper (power
    /// tier +1), Ascend (rarity +1, eating a second piece of the same slot) and Salvage (break a piece into
    /// materials); phase 2 adds Imbue (an affinity star, from a crystal) and Reforge (re-roll the explicit
    /// attributes, the deliberate gamble). Every number here is a first pass (tune).
    ///
    /// <para><b>An upgrade keeps a piece's rolls, nearly.</b> Each explicit value is raised to the new tier and
    /// rarity at its roll quality (its share of the most it could roll), and that quality drifts by up to
    /// <see cref="Drift"/> either way, so a perfect roll can't be locked in (Mike: "avoid the perfect craft").
    /// A slot the upgrade opens is rolled fresh, as a drop would.</para>
    /// </summary>
    public static class ForgeRules
    {
        /// <summary>How far a value's roll quality may drift on an upgrade, as a share of its range's top (±5%).</summary>
        public const double Drift = 0.05;

        /// <summary>The lowest and highest roll quality: a value rolls between half its maximum and all of it.</summary>
        public const double LeastQuality = 0.5;
        public const double MostQuality = 1.0;

        /// <summary>Ascend goes no higher; the worlds' rarities above it are only found.</summary>
        public const ItemRarityTypes AscendCap = ItemRarityTypes.Legendary;

        public const string LesserEssence = "Lesser Essence";
        public const string GreaterEssence = "Greater Essence";
        public const string SupremeEssence = "Supreme Essence";
        public const string CommonShard = "Common Shard";
        public const string RareShard = "Rare Shard";
        public const string LegendaryShard = "Legendary Shard";

        /// <summary>
        /// An ordinary explicit line: one of the piece's main count, not an influence star's bonus nor a rift-touch. A
        /// reforge re-rolls these, and tempering or ascending opens slots for more of them.
        /// </summary>
        public static bool IsOrdinary(ItemExplicitAttribute attribute) =>
            attribute != null && !attribute.IsInfluenceBonus && !attribute.IsRiftTouched && attribute.Gem == null;

        /// <summary>The most a line of this kind can roll at a tier and rarity: an ordinary line's, a star bonus's, or a rift-touch's.</summary>
        public static float MaxValueOf(ItemExplicitAttribute attribute, ItemPowerTier tier, ItemRarityTypes rarity) =>
            attribute.IsRiftTouched
                ? RiftTouchMax(attribute.Type, tier, rarity)
                : ItemAttributeRoller.MaxExplicitValue(attribute.Type, tier, rarity, attribute.IsInfluenceBonus)
                  * (attribute.IsHalf ? ItemAttributeRoller.HalfLine : 1f);

        /// <summary>Equipment the Forge works on: anything worn, not a material, potion or scroll.</summary>
        public static bool IsForgeable(IItemData item) =>
            item != null && item.ItemType != ItemTypes.Material && item.ItemType != ItemTypes.Potion &&
            item.ItemType != ItemTypes.Scroll && item.ItemType != ItemTypes.General;

        // -----------------------------------------------------------------
        // Temper
        // -----------------------------------------------------------------

        /// <summary>The highest tier a piece can be tempered to: what a drop could reach at the best hero's level.</summary>
        public static int TemperCap(int highestHeroLevel) => Math.Min(10, 1 + Math.Max(1, highestHeroLevel) / 3);

        /// <summary>The hero level that opens tempering to <paramref name="tier"/>.</summary>
        public static int LevelForTier(int tier) => Math.Max(1, (tier - 1) * 3);

        /// <summary>
        /// What tempering <paramref name="item"/> one tier costs: the table (spec §3.2), plus the Bazaar worth the
        /// step adds to the piece. A piece's price grows with the square of its power, so a flat table would let a
        /// player temper to sell; with the added worth on top, forging to sell never pays.
        /// </summary>
        public static ForgeCost TemperCost(IItemData item)
        {
            int to = Math.Min(10, (int)item.PowerTier + 1);
            var cost = TemperTable(to);
            cost.Gold += WorthAdded(item, (ItemPowerTier)to, item.Rarity);
            return cost;
        }

        /// <summary>The table part of tempering to <paramref name="toTier"/> (spec §3.2).</summary>
        public static ForgeCost TemperTable(int toTier)
        {
            int step = toTier <= 4 ? toTier : toTier <= 7 ? toTier - 3 : toTier - 6;
            string essence = toTier <= 4 ? LesserEssence : toTier <= 7 ? GreaterEssence : SupremeEssence;
            long[] gold = { 0, 0, 100, 150, 200, 300, 400, 500, 750, 1000, 1500 };
            return new ForgeCost
            {
                Materials = new List<MaterialGrant> { new MaterialGrant { MaterialName = essence, Quantity = step } },
                Gold = gold[Math.Max(0, Math.Min(10, toTier))],
            };
        }

        /// <summary>Why a piece can't be tempered, or null if it can.</summary>
        public static string CantTemper(IItemData item, int highestHeroLevel)
        {
            if (!IsForgeable(item)) return "Only gear can be forged.";
            int tier = (int)item.PowerTier;
            if (tier >= 10) return "It is already at the highest tier.";
            if (tier >= TemperCap(highestHeroLevel))
                return $"Your heroes can't use tier {tier + 1} yet: reach level {LevelForTier(tier + 1)}.";
            return null;
        }

        /// <summary>Raises the piece one tier.</summary>
        public static void Temper(IItemData item, Random random, List<ItemExplicitTypes> explicitPool = null) =>
            Raise(item, (ItemPowerTier)Math.Min(10, (int)item.PowerTier + 1), item.Rarity, random, explicitPool);

        // -----------------------------------------------------------------
        // Ascend
        // -----------------------------------------------------------------

        /// <summary>What ascending <paramref name="item"/> one rarity costs: the table, plus the Bazaar worth it adds.</summary>
        public static ForgeCost AscendCost(IItemData item)
        {
            var to = ItemRarityRules.Step(item.Rarity, 1, AscendCap);
            var cost = AscendTable(to);
            cost.Gold += WorthAdded(item, item.PowerTier, to);
            return cost;
        }

        /// <summary>The table part of ascending to <paramref name="to"/>, besides the second piece (spec §3.2).</summary>
        public static ForgeCost AscendTable(ItemRarityTypes to)
        {
            switch (to)
            {
                case ItemRarityTypes.Uncommon: return Cost(CommonShard, 1, 100);
                case ItemRarityTypes.Magic: return Cost(CommonShard, 2, 250);
                case ItemRarityTypes.Rare: return Cost(RareShard, 1, 500);
                default: return Cost(LegendaryShard, 1, 1000);
            }
        }

        /// <summary>
        /// The least a piece fed to <paramref name="item"/>'s ascent may be: its own rarity, and one tier below its own
        /// (Mike 2026-12-12; one rarity below and any tier before, so a junk Magic made a Rare a Legendary).
        /// </summary>
        public static (ItemRarityTypes Rarity, int Tier) FeedFloor(IItemData item) =>
            (item.Rarity, Math.Max(1, (int)item.PowerTier - 1));

        /// <summary>Why a piece can't be ascended, or null if it can. <paramref name="second"/> is the piece it eats (null to ask of the piece alone).</summary>
        public static string CantAscend(IItemData item, IItemData second)
        {
            if (!IsForgeable(item)) return "Only gear can be forged.";
            if (ItemRarityRules.AtLeast(item.Rarity, AscendCap)) return item.Rarity == AscendCap
                ? "Legendary is as far as the Forge goes; what is above it is found, not made."
                : "It is already beyond what the Forge can make.";
            if (second == null) return null;
            if (second.Id == item.Id) return "Choose a second piece.";
            if (second.ItemType != item.ItemType) return $"The second piece must also be {SlotName(item.ItemType)}.";
            var floor = FeedFloor(item);
            if (!ItemRarityRules.AtLeast(second.Rarity, floor.Rarity)) return $"The second piece must be at least {floor.Rarity}.";
            if ((int)second.PowerTier < floor.Tier) return $"The second piece must be at least tier {floor.Tier}.";
            return null;
        }

        /// <summary>Whether <paramref name="second"/> could be eaten to ascend <paramref name="item"/>.</summary>
        public static bool CanFeed(IItemData item, IItemData second) =>
            item != null && second != null && CantAscend(item, second) == null;

        /// <summary>Raises the piece one rarity.</summary>
        public static void Ascend(IItemData item, Random random, List<ItemExplicitTypes> explicitPool = null) =>
            Raise(item, item.PowerTier, ItemRarityRules.Step(item.Rarity, 1, AscendCap), random, explicitPool);

        // -----------------------------------------------------------------
        // Imbue (phase 2)
        // -----------------------------------------------------------------

        /// <summary>The most stars a piece carries in all, as drops have.</summary>
        public const int MostStars = 5;

        /// <summary>Stars on the piece, every affinity together.</summary>
        public static int StarsOn(IItemData item) => item?.Influences?.Sum(i => Math.Max(0, i.Stars)) ?? 0;

        /// <summary>Stars of one affinity on the piece.</summary>
        public static int StarsOf(IItemData item, AffinityTypes affinity) =>
            item?.Influences?.Where(i => i.AffinityType == affinity).Sum(i => Math.Max(0, i.Stars)) ?? 0;

        /// <summary>
        /// The crystal grades that can give an affinity its star number <paramref name="newStars"/>, lowest first:
        /// a Minor crystal (Tier1) up to 2 stars, a Major (Tier2) up to 4, a Perfect (Tier3) up to 5 (spec row 6).
        /// The server spends the lowest one the player holds.
        /// </summary>
        public static List<MaterialTier> ImbueGrades(int newStars)
        {
            var grades = new List<MaterialTier>();
            if (newStars <= 2) grades.Add(MaterialTier.Tier1);
            if (newStars <= 4) grades.Add(MaterialTier.Tier2);
            if (newStars <= MostStars) grades.Add(MaterialTier.Tier3);
            return grades;
        }

        /// <summary>"Minor", "Major", "Perfect": a crystal grade in words.</summary>
        public static string GradeName(MaterialTier tier) =>
            tier == MaterialTier.Tier1 ? "Minor" : tier == MaterialTier.Tier2 ? "Major" : "Perfect";

        /// <summary>Why a piece can't take another star, or null if it can.</summary>
        public static string CantImbue(IItemData item)
        {
            if (!IsForgeable(item)) return "Only gear can be forged.";
            if (StarsOn(item) >= MostStars) return "It already carries five stars, as many as gear can hold.";
            return null;
        }

        /// <summary>
        /// What imbuing <paramref name="item"/> with <paramref name="affinity"/> costs, spending
        /// <paramref name="crystal"/>: the crystal, 100 gold for each star the affinity will have, and the Bazaar
        /// worth the star adds (so imbuing to sell never pays).
        /// </summary>
        public static ForgeCost ImbueCost(IItemData item, AffinityTypes affinity, string crystal)
        {
            int stars = StarsOf(item, affinity) + 1;
            var cost = Cost(crystal, 1, 100L * stars);
            cost.Gold += Math.Max(0, BazaarAssay.PriceOf(PreviewImbue(item, affinity)) - BazaarAssay.PriceOf(item));
            return cost;
        }

        /// <summary>Adds a star of <paramref name="affinity"/> (a new influence at one star if it had none) and the
        /// influence bonus attribute that star brings, rolled fresh.</summary>
        public static void Imbue(IItemData item, AffinityTypes affinity, List<ItemExplicitTypes> explicitPool = null)
        {
            AddStar(item, affinity);
            if (item.ExplicitAttributes == null) item.ExplicitAttributes = new List<ItemExplicitAttribute>();
            var bonus = ItemAttributeRoller.RollInfluenceBonus(item.PowerTier, item.Rarity, affinity, explicitPool);
            if (bonus != null) item.ExplicitAttributes.Add(bonus);
        }

        /// <summary>The piece after a star of <paramref name="affinity"/>, its new bonus shown as an empty placeholder.</summary>
        public static StateManagement.Models.ItemSaveData PreviewImbue(IItemData item, AffinityTypes affinity)
        {
            var copy = Preview(item, item.PowerTier, item.Rarity);
            AddStar(copy, affinity);
            copy.ExplicitAttributes.Add(new ItemExplicitAttribute { AffinityType = affinity, Value = 0, IsInfluenceBonus = true });
            return copy;
        }

        private static void AddStar(IItemData item, AffinityTypes affinity)
        {
            if (item.Influences == null) item.Influences = new List<ItemInfluence>();
            var influence = item.Influences.FirstOrDefault(i => i.AffinityType == affinity);
            if (influence != null) influence.Stars++;
            else item.Influences.Add(new ItemInfluence { AffinityType = affinity, Stars = 1 });
        }

        // -----------------------------------------------------------------
        // Reforge (phase 2)
        // -----------------------------------------------------------------

        /// <summary>The essence of a piece's tier band: Lesser for 1–4, Greater for 5–7, Supreme for 8–10.</summary>
        public static string EssenceFor(ItemPowerTier tier)
        {
            int t = Math.Max(1, (int)tier);
            return t <= 4 ? LesserEssence : t <= 7 ? GreaterEssence : SupremeEssence;
        }

        /// <summary>What reforging costs: one essence of the piece's band and 100 gold a tier.</summary>
        public static ForgeCost ReforgeCost(IItemData item) =>
            Cost(EssenceFor(item.PowerTier), 1, 100L * Math.Max(1, (int)item.PowerTier));

        /// <summary>
        /// The times one piece may be reforged in its life (Mike 2026-12-21; tune). Testers re-rolled a Legendary drop until
        /// it was perfect, when the only limit was the price. No other Forge action and no sale gives any back.
        /// </summary>
        public const int MostReforges = 2;

        /// <summary>Whether a Phoenix Ash has given the piece its one reforge past <see cref="MostReforges"/> (<see cref="FireTemperRules.CantRekindle"/>).</summary>
        public static bool IsRekindled(IItemData item) => (item?.Reforges ?? 0) > MostReforges;

        /// <summary>The reforges this piece's life holds: <see cref="MostReforges"/>, and one more once it is rekindled ("3 of 3").</summary>
        public static int ReforgesInLife(IItemData item) => IsRekindled(item) ? MostReforges + 1 : MostReforges;

        /// <summary>Whether the piece has an ordinary line for a reforge to re-roll.</summary>
        public static bool HasRolledLines(IItemData item) => item?.ExplicitAttributes?.Any(IsOrdinary) == true;

        /// <summary>How many reforges the piece has left; never below 0, should <see cref="MostReforges"/> be lowered.</summary>
        public static int ReforgesLeft(IItemData item) => Math.Max(0, MostReforges - (item?.Reforges ?? 0));

        /// <summary>Why a piece can't be reforged, or null if it can.</summary>
        public static string CantReforge(IItemData item)
        {
            if (!IsForgeable(item)) return "Only gear can be forged.";
            if (ReforgesLeft(item) == 0) return $"No reforges left: a piece takes {ReforgesInLife(item)} in its life.";
            if (!HasRolledLines(item)) return "It has no attributes to re-roll.";
            return null;
        }

        /// <summary>
        /// Re-rolls every ordinary explicit attribute, as a drop of this tier and rarity would roll them: the same
        /// number of them, fresh types and values. The implicit, the influences and their bonuses, and a rift-touch are
        /// kept. It can come out worse; that is the gamble the player asked for. Uses up one of the piece's
        /// <see cref="MostReforges"/>.
        /// </summary>
        public static void Reforge(IItemData item, List<ItemExplicitTypes> explicitPool = null)
        {
            var kept = item.ExplicitAttributes?.Where(a => !IsOrdinary(a)).ToList() ?? new List<ItemExplicitAttribute>();
            int count = item.ExplicitAttributes?.Count(IsOrdinary) ?? 0;
            var fresh = new List<ItemExplicitAttribute>();
            for (int i = 0; i < count; i++)
            {
                var attribute = ItemAttributeRoller.RollAdditionalExplicit(item.PowerTier, item.Rarity, fresh.Select(a => a.Type), explicitPool);
                if (attribute == null) break;
                fresh.Add(attribute);
            }
            item.ExplicitAttributes = fresh.Concat(kept).ToList();
            item.Reforges++;
        }

        // -----------------------------------------------------------------
        // Rift-touch (design rift-fights §7, Mike's Q6 (a))
        // -----------------------------------------------------------------

        /// <summary>The affinities a rift-touch may give: the rift's own.</summary>
        public static readonly AffinityTypes[] RiftTouchAffinities = { AffinityTypes.Dark, AffinityTypes.Arcane };

        /// <summary>Rift Shards a rift-touch costs (tune: about two or three rift wins).</summary>
        public const int RiftTouchShards = 10;

        /// <summary>Gold a rift-touch costs a power tier, before the worth it adds.</summary>
        public const long RiftTouchGoldPerTier = 150;

        /// <summary>A rift-touch's line is this many times the most an ordinary line of its kind rolls.</summary>
        public const float RiftTouchFactor = 1.5f;

        /// <summary>The shards breaking down a rift-touched piece gives back.</summary>
        public const int RiftTouchSalvage = 3;

        /// <summary>Whether the piece carries a rift-touch (one at most).</summary>
        public static bool IsRiftTouched(IItemData item) => item?.ExplicitAttributes?.Any(a => a != null && a.IsRiftTouched) == true;

        /// <summary>
        /// The kind of line a rift-touch adds to a piece of this pool: damage % on a piece whose pool rolls damage (a weapon,
        /// a ring), defense % on one that rolls only defense (armour).
        /// </summary>
        public static ItemExplicitTypes RiftTouchType(List<ItemExplicitTypes> explicitPool)
        {
            var kinds = ItemAttributeRoller.InfluenceTypesFor(explicitPool);
            return kinds.Length == 1 && kinds[0] == ItemExplicitTypes.AffinityDefenseFlat
                ? ItemExplicitTypes.AffinityDefensePercent
                : ItemExplicitTypes.AffinityDamagePercent;
        }

        /// <summary>The most a rift-touch's line rolls at a tier and rarity: <see cref="RiftTouchFactor"/> × an ordinary line's.</summary>
        public static float RiftTouchMax(ItemExplicitTypes type, ItemPowerTier tier, ItemRarityTypes rarity) =>
            ItemAttributeRoller.MaxExplicitValue(type, tier, rarity, false) * RiftTouchFactor;

        /// <summary>Why a piece can't be rift-touched with <paramref name="affinity"/>, or null if it can.</summary>
        public static string CantRiftTouch(IItemData item, AffinityTypes? affinity = null)
        {
            if (!IsForgeable(item)) return "Only gear can be forged.";
            if (IsRiftTouched(item)) return "It is already rift-touched: a piece takes one.";
            if (affinity.HasValue && Array.IndexOf(RiftTouchAffinities, affinity.Value) < 0)
                return "A rift-touch is Dark or Arcane.";
            return null;
        }

        /// <summary>What rift-touching a piece costs: the shards, gold by tier, and the Bazaar worth the line adds.</summary>
        public static ForgeCost RiftTouchCost(IItemData item, AffinityTypes affinity, List<ItemExplicitTypes> explicitPool = null)
        {
            var cost = Cost(RiftLoot.ShardName, RiftTouchShards, RiftTouchGoldPerTier * Math.Max(1, (int)item.PowerTier));
            cost.Gold += Math.Max(0, BazaarAssay.PriceOf(PreviewRiftTouch(item, affinity, explicitPool)) - BazaarAssay.PriceOf(item));
            return cost;
        }

        /// <summary>
        /// Adds the rift-touch: a line of <see cref="RiftTouchType"/> and <paramref name="affinity"/>, rolled between half
        /// and all of <see cref="RiftTouchMax"/> as any line is.
        /// </summary>
        public static void RiftTouch(IItemData item, AffinityTypes affinity, Random random, List<ItemExplicitTypes> explicitPool = null)
        {
            if (item.ExplicitAttributes == null) item.ExplicitAttributes = new List<ItemExplicitAttribute>();
            var type = RiftTouchType(explicitPool);
            double quality = LeastQuality + (random?.NextDouble() ?? 1.0) * (MostQuality - LeastQuality);
            item.ExplicitAttributes.Add(new ItemExplicitAttribute
            {
                Type = type,
                AffinityType = affinity,
                Value = (float)(quality * RiftTouchMax(type, item.PowerTier, item.Rarity)),
                IsRiftTouched = true,
            });
        }

        /// <summary>The piece after a rift-touch, its line at the middle of its range (the preview and the worth added).</summary>
        public static StateManagement.Models.ItemSaveData PreviewRiftTouch(IItemData item, AffinityTypes affinity,
            List<ItemExplicitTypes> explicitPool = null)
        {
            var copy = Preview(item, item.PowerTier, item.Rarity);
            var type = RiftTouchType(explicitPool);
            copy.ExplicitAttributes.Add(new ItemExplicitAttribute
            {
                Type = type, AffinityType = affinity, IsRiftTouched = true,
                Value = (float)((LeastQuality + MostQuality) / 2 * RiftTouchMax(type, item.PowerTier, item.Rarity)),
            });
            return copy;
        }

        // -----------------------------------------------------------------
        // What a material is for (the Vault's Forge row)
        // -----------------------------------------------------------------

        /// <summary>A material's job at the Forge, in a line, or null if the Forge doesn't use it.</summary>
        public static string ForgeUse(MaterialCategory category, MaterialTier tier, AffinityTypes? affinity)
        {
            switch (category)
            {
                case MaterialCategory.Essence:
                    return tier == MaterialTier.Tier1 ? "Tempers gear to tiers 2–4; reforges tiers 1–4"
                        : tier == MaterialTier.Tier2 ? "Tempers gear to tiers 5–7; reforges tiers 5–7"
                        : "Tempers gear to tiers 8–10; reforges tiers 8–10";
                case MaterialCategory.RarityShard:
                    return tier == MaterialTier.Tier1 ? "Ascends gear to Uncommon or Magic"
                        : tier == MaterialTier.Tier2 ? "Ascends gear to Rare"
                        : "Ascends gear to Legendary";
                case MaterialCategory.AffinityCrystal:
                    int most = tier == MaterialTier.Tier1 ? 2 : tier == MaterialTier.Tier2 ? 4 : MostStars;
                    return $"Imbues gear with {(affinity.HasValue ? affinity.Value.ToString() : "its affinity")}, up to ★{most}";
                case MaterialCategory.RiftShard:
                    return $"Rift-touches gear: a Dark or Arcane line only rifts give ({RiftTouchShards} a piece)";
                case MaterialCategory.Geode:
                    return "Cracked for crystals (mostly Earth), shards and a chance at a gem";
                case MaterialCategory.Gem:
                    return "Set into a piece's socket: one gem a piece";
                case MaterialCategory.Ember:
                    return $"Overtempers a tier {FireTemperRules.Tier} piece: step " +
                           (tier == MaterialTier.Tier1 ? "+1" : tier == MaterialTier.Tier2 ? "+2" : "+3 and on");
                case MaterialCategory.Ash:
                    return "Rekindles a piece out of reforges: one more, once";
                default:
                    return null;
            }
        }

        // -----------------------------------------------------------------
        // Salvage (spec §3.4)
        // -----------------------------------------------------------------

        /// <summary>One line of what a salvage gives: a material, how many, and the chance (1 = always).</summary>
        public class SalvageLine
        {
            public string MaterialName { get; set; }
            public int Quantity { get; set; }
            public double Chance { get; set; } = 1.0;
        }

        /// <summary>
        /// What breaking a piece down can give: essence by its tier, a shard by its rarity, and a Minor crystal
        /// for each of its influences. <paramref name="crystalName"/> names the Minor crystal of an affinity
        /// (from content); an influence it can't name gives nothing.
        /// </summary>
        public static List<SalvageLine> SalvageTable(IItemData item, Func<AffinityTypes, string> crystalName)
        {
            var lines = new List<SalvageLine>();
            if (!IsForgeable(item)) return lines;

            int tier = Math.Max(1, (int)item.PowerTier);
            string essence = tier <= 4 ? LesserEssence : tier <= 7 ? GreaterEssence : SupremeEssence;
            lines.Add(new SalvageLine { MaterialName = essence, Quantity = 1 + (tier - 1) / 3 });

            switch (item.Rarity)
            {
                case ItemRarityTypes.Common: break;
                case ItemRarityTypes.Uncommon: lines.Add(new SalvageLine { MaterialName = CommonShard, Quantity = 1, Chance = 0.25 }); break;
                case ItemRarityTypes.Magic: lines.Add(new SalvageLine { MaterialName = CommonShard, Quantity = 1 }); break;
                case ItemRarityTypes.Rare:
                    lines.Add(new SalvageLine { MaterialName = CommonShard, Quantity = 1 });
                    lines.Add(new SalvageLine { MaterialName = RareShard, Quantity = 1, Chance = 0.25 });
                    break;
                case ItemRarityTypes.Legendary: lines.Add(new SalvageLine { MaterialName = RareShard, Quantity = 1 }); break;
                default: lines.Add(new SalvageLine { MaterialName = LegendaryShard, Quantity = 1 }); break;
            }

            if (IsRiftTouched(item))
                lines.Add(new SalvageLine { MaterialName = RiftLoot.ShardName, Quantity = RiftTouchSalvage });

            // A set gem comes back whole.
            if (GemRules.GemOf(item) is string gem) lines.Add(new SalvageLine { MaterialName = gem, Quantity = 1 });

            if (item.Influences != null && crystalName != null)
                foreach (var influence in item.Influences)
                {
                    string name = crystalName(influence.AffinityType);
                    if (!string.IsNullOrEmpty(name)) lines.Add(new SalvageLine { MaterialName = name, Quantity = 1 });
                }
            return lines;
        }

        /// <summary>Rolls a salvage table: the sure lines, and each chance line on its chance.</summary>
        public static List<MaterialGrant> RollSalvage(IEnumerable<SalvageLine> table, Random random)
        {
            var got = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var line in table)
            {
                if (line.Chance < 1.0 && random.NextDouble() >= line.Chance) continue;
                got.TryGetValue(line.MaterialName, out int n);
                got[line.MaterialName] = n + line.Quantity;
            }
            return got.Select(p => new MaterialGrant { MaterialName = p.Key, Quantity = p.Value }).ToList();
        }

        // -----------------------------------------------------------------
        // Raising a piece
        // -----------------------------------------------------------------

        /// <summary>
        /// Moves a piece to a new tier and rarity: every explicit value keeps its roll quality (± the drift),
        /// a slot the new tier or rarity opens is rolled fresh, and the implicit is set for the new tier.
        /// <paramref name="random"/> null means no drift (a preview).
        /// </summary>
        public static void Raise(IItemData item, ItemPowerTier tier, ItemRarityTypes rarity, Random random,
            List<ItemExplicitTypes> explicitPool = null)
        {
            var oldTier = item.PowerTier;
            var oldRarity = item.Rarity;

            foreach (var attribute in item.ExplicitAttributes ?? new List<ItemExplicitAttribute>())
            {
                if (attribute.Gem != null) continue;   // a gem gives what it gives, at any tier
                float oldMax = MaxValueOf(attribute, oldTier, oldRarity);
                double quality = oldMax > 0 ? attribute.Value / oldMax : LeastQuality;
                attribute.Value = (float)(Drifted(quality, random) * MaxValueOf(attribute, tier, rarity));
            }

            item.PowerTier = tier;
            item.Rarity = rarity;
            if (item.ExplicitAttributes == null) item.ExplicitAttributes = new List<ItemExplicitAttribute>();

            int wanted = ItemAttributeRoller.GetTotalExplicitCount(tier, rarity);
            int have = item.ExplicitAttributes.Count(IsOrdinary);
            for (int i = have; i < wanted && random != null; i++)
            {
                var used = item.ExplicitAttributes.Where(IsOrdinary).Select(a => a.Type);
                var fresh = ItemAttributeRoller.RollAdditionalExplicit(tier, rarity, used, explicitPool);
                if (fresh == null) break;
                item.ExplicitAttributes.Add(fresh);
            }

            if (item.ImplicitAttribute != null)
                item.ImplicitAttribute.Value = ItemAttributeRoller.ImplicitValue(item.ImplicitAttribute.Type, tier);
        }

        /// <summary>A roll quality after an upgrade's drift, kept within a roll's range.</summary>
        public static double Drifted(double quality, Random random)
        {
            double shifted = random == null ? quality : quality + (random.NextDouble() * 2 - 1) * Drift;
            return Math.Max(LeastQuality, Math.Min(MostQuality, shifted));
        }

        /// <summary>
        /// How much a piece's Bazaar price rises if it moves to this tier and rarity: worked out on a copy at
        /// the same roll qualities, with the slots the step opens counted.
        /// </summary>
        public static long WorthAdded(IItemData item, ItemPowerTier tier, ItemRarityTypes rarity)
        {
            var after = Preview(item, tier, rarity);
            return Math.Max(0, BazaarAssay.PriceOf(after) - BazaarAssay.PriceOf(item));
        }

        /// <summary>
        /// The piece as it would be after a step, with no drift. A slot the step opens is shown as an empty
        /// placeholder (its roll isn't known yet), so the power it adds is still counted.
        /// </summary>
        public static StateManagement.Models.ItemSaveData Preview(IItemData item, ItemPowerTier tier, ItemRarityTypes rarity)
        {
            var copy = Copy(item);
            int opened = SlotsOpened(copy, tier, rarity);
            Raise(copy, tier, rarity, null);
            for (int i = 0; i < opened; i++) copy.ExplicitAttributes.Add(new ItemExplicitAttribute { Value = 0 });
            return copy;
        }

        /// <summary>A copy of the piece to preview a change on, the piece left alone.</summary>
        public static StateManagement.Models.ItemSaveData Copy(IItemData item)
        {
            return new StateManagement.Models.ItemSaveData
            {
                Id = item.Id, ItemName = item.ItemName, ItemType = item.ItemType, ItemCount = item.ItemCount,
                Rarity = item.Rarity, PowerTier = item.PowerTier,
                Influences = item.Influences?.Select(i => new ItemInfluence { AffinityType = i.AffinityType, Stars = i.Stars }).ToList()
                             ?? new List<ItemInfluence>(),
                ImplicitAttribute = item.ImplicitAttribute == null ? null
                    : new ItemImplicitAttribute { Type = item.ImplicitAttribute.Type, Value = item.ImplicitAttribute.Value },
                ExplicitAttributes = item.ExplicitAttributes?.Select(a => a?.Clone()).ToList()
                    ?? new List<ItemExplicitAttribute>(),
                BossInfluence = item.BossInfluence,
                Reforges = item.Reforges,
                FireTemper = item.FireTemper,
            };
        }

        /// <summary>How many explicit slots tempering or ascending would open.</summary>
        public static int SlotsOpened(IItemData item, ItemPowerTier tier, ItemRarityTypes rarity) =>
            Math.Max(0, ItemAttributeRoller.GetTotalExplicitCount(tier, rarity) -
                        (item.ExplicitAttributes?.Count(IsOrdinary) ?? 0));

        // -----------------------------------------------------------------

        internal static ForgeCost Cost(string material, int quantity, long gold) => new ForgeCost
        {
            Materials = new List<MaterialGrant> { new MaterialGrant { MaterialName = material, Quantity = quantity } },
            Gold = gold,
        };

        /// <summary>"Gloves", "a Weapon": a slot's name in a sentence.</summary>
        public static string SlotName(ItemTypes type)
        {
            switch (type)
            {
                case ItemTypes.BodyArmor: return "body armour";
                case ItemTypes.LegArmor: return "leg armour";
                case ItemTypes.Gloves: return "gloves";
                case ItemTypes.Boots: return "boots";
                default: return "a " + type.ToString().ToLowerInvariant();
            }
        }
    }
}
