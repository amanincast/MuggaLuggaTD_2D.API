using System;
using System.Collections.Generic;
using System.Linq;
using Enums;
using Items.Models;

namespace Items.Utilities
{
    /// <summary>
    /// Generates attributes for items based on tier, rarity, and influence.
    /// Handles rolling of implicit attributes, explicit attributes, and influence bonuses.
    /// </summary>
    public static class ItemAttributeRoller
    {
        // Per thread, like the drop rolls (ItemDropCalculator.Shared): the server rolls claims at once.
        private static Random _random => ItemDropCalculator.Shared;

        #region Attribute Count Calculations

        /// <summary>
        /// Calculates the number of explicit attributes from tier contribution.
        /// Tier 1-2: +1, Tier 3-4: +2, Tier 5-6: +3, etc.
        /// </summary>
        public static int GetTierAttributeCount(ItemPowerTier tier)
        {
            int tierValue = (int)tier;
            return 1 + ((tierValue - 1) / 2);
        }

        /// <summary>
        /// Calculates the number of explicit attributes from rarity contribution.
        /// Common/Uncommon +1, Magic/Rare +2, Legendary to Celestial +3, Infernal +4, GodLike +5
        /// </summary>
        public static int GetRarityAttributeCount(ItemRarityTypes rarity)
        {
            return MuggaLuggaTD.Shared.Gameplay.ItemRarityRules.Lines(rarity);
        }

        /// <summary>
        /// Gets the total number of explicit attributes (not including influence bonuses).
        /// </summary>
        public static int GetTotalExplicitCount(ItemPowerTier tier, ItemRarityTypes rarity)
        {
            return GetTierAttributeCount(tier) + GetRarityAttributeCount(rarity);
        }

        /// <summary>
        /// Gets the total number of influence bonus attributes.
        /// Each influence star adds one affinity-specific bonus attribute.
        /// </summary>
        public static int GetInfluenceAttributeCount(List<ItemInfluence> influences)
        {
            if (influences == null || influences.Count == 0)
                return 0;
            return influences.Sum(i => i.Stars);
        }

        #endregion

        #region Implicit Attribute Rolling

        /// <summary>
        /// Rolls an implicit attribute for an item.
        /// </summary>
        /// <param name="tier">The item's power tier.</param>
        /// <param name="implicitPool">Optional pool of allowed implicit types. If empty, all types are available.</param>
        /// <returns>A rolled implicit attribute.</returns>
        public static ItemImplicitAttribute RollImplicitAttribute(ItemPowerTier tier, List<ItemImplicitTypes> implicitPool = null)
        {
            // Select type from pool or all types
            ItemImplicitTypes[] availableTypes = implicitPool != null && implicitPool.Count > 0
                ? implicitPool.ToArray()
                : (ItemImplicitTypes[])Enum.GetValues(typeof(ItemImplicitTypes));

            var selectedType = availableTypes[_random.Next(availableTypes.Length)];
            float value = CalculateImplicitValue(selectedType, tier);

            return new ItemImplicitAttribute
            {
                Type = selectedType,
                Value = value
            };
        }

        /// <summary>
        /// Calculates the value for an implicit attribute based on type and tier.
        /// </summary>
        private static float CalculateImplicitValue(ItemImplicitTypes type, ItemPowerTier tier)
        {
            int tierValue = (int)tier;

            switch (type)
            {
                case ItemImplicitTypes.CooldownReduction:
                case ItemImplicitTypes.MovementSpeed:
                case ItemImplicitTypes.IncreasedRange:
                    // Percentage types: 1% at Tier 1, 10% at Tier 10
                    return 1f + (tierValue - 1) * (9f / 9f);

                case ItemImplicitTypes.ProjectilePierceCount:
                case ItemImplicitTypes.ProjectileCount:
                case ItemImplicitTypes.ChainingCount:
                    // Count types: 1 at Tier 1-5, 2 at Tier 6+
                    return tierValue >= 6 ? 2f : 1f;

                default:
                    return 1f;
            }
        }

        #endregion

        #region Explicit Attribute Rolling

        /// <summary>
        /// What a piece with no pool of its own (rings, bracelets, amulets, capes) rolls from: a list, so a new line never joins
        /// the drops by itself. They rolled from every value of the enum, so the gems' lines, added in 2.8.0, came on
        /// drops at up to 300% damage and 150% cooldown (tester, 2026-12-12).
        /// <para>Never evasion (2.94.0, Mike 2026-12-28): everyone wears these, and they took a Warrior in plate to the dodge cap.
        /// The resistances stand twice, in evasion's two places, so that health, Defense and damage come up as often as they did.</para>
        /// </summary>
        public static readonly ItemExplicitTypes[] RolledTypes =
        {
            ItemExplicitTypes.Health, ItemExplicitTypes.IncreasedDefensePercent,
            ItemExplicitTypes.AffinityDamageFlat, ItemExplicitTypes.AffinityDefenseFlat,
            ItemExplicitTypes.AffinityDamagePercent, ItemExplicitTypes.AffinityDefensePercent,
            ItemExplicitTypes.AffinityDefenseFlat, ItemExplicitTypes.AffinityDefensePercent,
        };

        /// <summary>What a half line rolls, as a share of a full one.</summary>
        public const float HalfLine = 0.5f;

        /// <summary>The lines that keep blows off the body whatever their element: Defense and evasion.</summary>
        private static bool IsBodyDefense(ItemExplicitTypes type) =>
            type == ItemExplicitTypes.IncreasedDefensePercent || type == ItemExplicitTypes.EvasionFlat || type == ItemExplicitTypes.EvasionPercent;

        /// <summary>
        /// Whether a piece's own pool gives both Defense and evasion: mail, the only armour that does, so it rolls each at half
        /// (Mike, 2026-12-12: plate has Defense, leather evasion, cloth an aura shield). A piece with no pool (a ring, a cape)
        /// is not mixed: ask with its own pool, never with <see cref="RolledTypes"/>.
        /// </summary>
        public static bool IsMixedPool(List<ItemExplicitTypes> explicitPool) =>
            explicitPool != null && explicitPool.Contains(ItemExplicitTypes.IncreasedDefensePercent) &&
            (explicitPool.Contains(ItemExplicitTypes.EvasionFlat) || explicitPool.Contains(ItemExplicitTypes.EvasionPercent));

        /// <summary>
        /// Rolls explicit attributes for an item.
        /// </summary>
        /// <param name="tier">The item's power tier.</param>
        /// <param name="rarity">The item's rarity.</param>
        /// <param name="influences">Optional influences for bonus attributes.</param>
        /// <param name="explicitPool">Optional pool of allowed explicit types.</param>
        /// <returns>List of rolled explicit attributes.</returns>
        public static List<ItemExplicitAttribute> RollExplicitAttributes(
            ItemPowerTier tier,
            ItemRarityTypes rarity,
            List<ItemInfluence> influences = null,
            List<ItemExplicitTypes> explicitPool = null)
        {
            var result = new List<ItemExplicitAttribute>();

            // Get available types
            ItemExplicitTypes[] availableTypes = explicitPool != null && explicitPool.Count > 0
                ? explicitPool.ToArray()
                : RolledTypes;

            // Roll main explicit attributes
            int mainAttributeCount = GetTotalExplicitCount(tier, rarity);
            bool mixed = IsMixedPool(explicitPool);
            var usedTypes = new HashSet<ItemExplicitTypes>();

            for (int i = 0; i < mainAttributeCount; i++)
            {
                var attribute = RollSingleExplicitAttribute(tier, rarity, availableTypes, usedTypes, null, false, mixed);
                if (attribute != null)
                {
                    result.Add(attribute);
                    usedTypes.Add(attribute.Type);
                }
            }

            // Roll influence bonus attributes
            if (influences != null)
            {
                foreach (var influence in influences)
                {
                    for (int star = 0; star < influence.Stars; star++)
                    {
                        var attribute = RollInfluenceBonusAttribute(tier, rarity, influence.AffinityType, explicitPool);
                        if (attribute != null)
                        {
                            result.Add(attribute);
                        }
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// Rolls a single explicit attribute.
        /// </summary>
        private static ItemExplicitAttribute RollSingleExplicitAttribute(
            ItemPowerTier tier,
            ItemRarityTypes rarity,
            ItemExplicitTypes[] availableTypes,
            HashSet<ItemExplicitTypes> usedTypes,
            AffinityTypes? forcedAffinity,
            bool isInfluenceBonus,
            bool mixedPool)
        {
            // Filter out already used non-affinity types (affinity types can repeat with different affinities)
            var unusedTypes = availableTypes.Where(t => !usedTypes.Contains(t) || IsAffinityBased(t)).ToArray();
            if (unusedTypes.Length == 0)
                return null;

            var selectedType = unusedTypes[_random.Next(unusedTypes.Length)];

            // Determine affinity if needed
            AffinityTypes? affinity = null;
            if (IsAffinityBased(selectedType))
            {
                affinity = forcedAffinity ?? GetRandomAffinity();
            }

            bool half = mixedPool && IsBodyDefense(selectedType);
            float value = CalculateExplicitValue(selectedType, tier, rarity) * (half ? HalfLine : 1f);

            return new ItemExplicitAttribute
            {
                Type = selectedType,
                AffinityType = affinity,
                Value = value,
                IsInfluenceBonus = isInfluenceBonus,
                IsHalf = half
            };
        }

        /// <summary>
        /// Rolls an influence bonus attribute (always affinity-based).
        /// </summary>
        private static ItemExplicitAttribute RollInfluenceBonusAttribute(
            ItemPowerTier tier,
            ItemRarityTypes rarity,
            AffinityTypes affinityType,
            List<ItemExplicitTypes> explicitPool = null)
        {
            // Influence bonuses are always affinity-based damage or defense, and keep to the piece's kind: a weapon's
            // pool has no defense and armour's no damage (a stat pool per category, Mike 2026-12-02).
            var affinityTypes = InfluenceTypesFor(explicitPool);
            var selectedType = affinityTypes[_random.Next(affinityTypes.Length)];

            float baseValue = CalculateExplicitValue(selectedType, tier, rarity);
            float tierMultiplier = 1.0f + ((int)tier - 1) * 0.15f;

            // Influence bonus scaling: 10% of base value per star (handled by caller looping per star)
            float influenceValue = baseValue * 0.1f * tierMultiplier;

            return new ItemExplicitAttribute
            {
                Type = selectedType,
                AffinityType = affinityType,
                Value = influenceValue,
                IsInfluenceBonus = true
            };
        }

        /// <summary>
        /// The most an explicit attribute of this type can roll at this tier and rarity: a value is rolled
        /// between half of this and all of it. An influence bonus is a tenth of an ordinary one, scaled by the
        /// tier once more. The Forge raises a value by its share of this (ForgeRules).
        /// </summary>
        public static float MaxExplicitValue(ItemExplicitTypes type, ItemPowerTier tier, ItemRarityTypes rarity, bool influenceBonus)
        {
            float tierMultiplier = 1.0f + ((int)tier - 1) * 0.15f;
            float max = GetRarityScaledMax(type, rarity) * tierMultiplier;
            return influenceBonus ? max * 0.1f * tierMultiplier : max;
        }

        /// <summary>
        /// One more ordinary explicit attribute for an item that already has <paramref name="usedTypes"/>, as a
        /// drop would roll it (null if the pool has nothing left). The Forge uses it for the slot an upgrade opens.
        /// </summary>
        public static ItemExplicitAttribute RollAdditionalExplicit(
            ItemPowerTier tier, ItemRarityTypes rarity, IEnumerable<ItemExplicitTypes> usedTypes, List<ItemExplicitTypes> explicitPool = null)
        {
            ItemExplicitTypes[] availableTypes = explicitPool != null && explicitPool.Count > 0
                ? explicitPool.ToArray()
                : RolledTypes;
            return RollSingleExplicitAttribute(tier, rarity, availableTypes, new HashSet<ItemExplicitTypes>(usedTypes), null, false, IsMixedPool(explicitPool));
        }

        /// <summary>One influence bonus attribute of <paramref name="affinity"/>, as a drop rolls one per star. The
        /// Forge's Imbue rolls one for the star it adds.</summary>
        public static ItemExplicitAttribute RollInfluenceBonus(ItemPowerTier tier, ItemRarityTypes rarity, AffinityTypes affinity,
            List<ItemExplicitTypes> explicitPool = null) =>
            RollInfluenceBonusAttribute(tier, rarity, affinity, explicitPool);

        /// <summary>
        /// The kinds an influence star may add to a piece with this pool: flat damage if the pool has damage, flat
        /// defense if it has defense, both if it has either or neither (no pool: a relic or cape rolls anything).
        /// </summary>
        public static ItemExplicitTypes[] InfluenceTypesFor(List<ItemExplicitTypes> explicitPool)
        {
            var both = new[] { ItemExplicitTypes.AffinityDamageFlat, ItemExplicitTypes.AffinityDefenseFlat };
            if (explicitPool == null || explicitPool.Count == 0) return both;
            bool damage = explicitPool.Contains(ItemExplicitTypes.AffinityDamageFlat) || explicitPool.Contains(ItemExplicitTypes.AffinityDamagePercent);
            bool defense = explicitPool.Contains(ItemExplicitTypes.AffinityDefenseFlat) || explicitPool.Contains(ItemExplicitTypes.AffinityDefensePercent);
            if (damage == defense) return both;
            return damage ? new[] { ItemExplicitTypes.AffinityDamageFlat } : new[] { ItemExplicitTypes.AffinityDefenseFlat };
        }

        /// <summary>An implicit attribute's value at a tier (it has no roll: the tier decides it).</summary>
        public static float ImplicitValue(ItemImplicitTypes type, ItemPowerTier tier) => CalculateImplicitValue(type, tier);

        /// <summary>
        /// Calculates the value for an explicit attribute based on type, tier, and rarity.
        /// </summary>
        private static float CalculateExplicitValue(ItemExplicitTypes type, ItemPowerTier tier, ItemRarityTypes rarity)
        {
            float tierMultiplier = 1.0f + ((int)tier - 1) * 0.15f;
            float rarityMax = GetRarityScaledMax(type, rarity);

            // Roll between 50% and 100% of the rarity-scaled max
            float minRoll = rarityMax * 0.5f;
            float maxRoll = rarityMax;
            float value = minRoll + (float)_random.NextDouble() * (maxRoll - minRoll);

            return value * tierMultiplier;
        }

        /// <summary>
        /// Gets the base maximum value for an explicit attribute type at Common rarity.
        /// </summary>
        /// <summary>
        /// The most a Common flat damage attribute rolls at tier 1 (doubled per rarity, +15% per tier). Was 5: a purple
        /// one then added ~+48 to every hit of its element, more than the attack itself, so a damage set one-shot
        /// everything (Mike, 2026-12-04). Items rolled before keep their place in the range: <see cref="FlatDamageRescale"/>.
        /// </summary>
        public const float FlatDamageBaseMax = 1.5f;

        /// <summary>What a flat damage value rolled at the old base (5) is multiplied by to sit at the same place now.</summary>
        public const float FlatDamageRescale = FlatDamageBaseMax / 5f;

        /// <summary>
        /// The most a Common health attribute rolls at tier 1. Was 40: a full Rare set took level-30 heroes from 216-581 health
        /// to 1,380-3,581, so nobody needed a healer (Mike, 2026-12-12). The API's HalveGearHealth migration halved the
        /// lines rolled before. A gem's health is its own number (<c>GemRules</c>).
        /// </summary>
        public const float HealthBaseMax = 20f;

        /// <summary>
        /// The most a Common flat evasion attribute rolls at tier 1. Was 20: one Legendary line gave over 450, so everyone stood
        /// at the dodge cap (Mike, 2026-12-12). The API's ArmourIdentity migration halved the lines rolled before.
        /// </summary>
        public const float EvasionFlatBaseMax = 10f;

        /// <summary>
        /// The most a Common aura shield attribute rolls at tier 1 (cloth only): a usual cloth set shields a mage for about a
        /// third of their health.
        /// </summary>
        public const float AuraShieldBaseMax = 15f;

        private static float GetBaseMaxValue(ItemExplicitTypes type)
        {
            switch (type)
            {
                case ItemExplicitTypes.Health:
                    return HealthBaseMax;
                case ItemExplicitTypes.IncreasedDefensePercent:
                    return 5f;
                case ItemExplicitTypes.EvasionFlat:
                    return EvasionFlatBaseMax;
                case ItemExplicitTypes.AuraShield:
                    return AuraShieldBaseMax;
                case ItemExplicitTypes.EvasionPercent:
                    return 3f;
                case ItemExplicitTypes.AffinityDamageFlat:
                    return FlatDamageBaseMax;
                case ItemExplicitTypes.AffinityDefenseFlat:
                    return 10f;
                case ItemExplicitTypes.AffinityDamagePercent:
                    return 3f;
                case ItemExplicitTypes.AffinityDefensePercent:
                    return 5f;
                default:
                    return 10f;
            }
        }

        /// <summary>
        /// The base max value scaled by rarity (ItemRarityRules.RollScale; health has its own, HealthRollScale).
        /// </summary>
        private static float GetRarityScaledMax(ItemExplicitTypes type, ItemRarityTypes rarity)
        {
            return GetBaseMaxValue(type) * (type == ItemExplicitTypes.Health
                ? MuggaLuggaTD.Shared.Gameplay.ItemRarityRules.HealthRollScale(rarity)
                : MuggaLuggaTD.Shared.Gameplay.ItemRarityRules.RollScale(rarity));
        }

        /// <summary>
        /// Checks if an explicit attribute type requires an affinity.
        /// </summary>
        private static bool IsAffinityBased(ItemExplicitTypes type)
        {
            return (int)type >= 10;
        }

        /// <summary>
        /// Gets a random affinity type.
        /// </summary>
        private static AffinityTypes GetRandomAffinity()
        {
            var affinities = (AffinityTypes[])Enum.GetValues(typeof(AffinityTypes));
            return affinities[_random.Next(affinities.Length)];
        }

        #endregion

        #region Influence Rolling

        /// <summary>
        /// Rolls influences for an item based on influence chance.
        /// </summary>
        /// <param name="influenceChance">Probability of having an influence (0-1).</param>
        /// <param name="maxTotalStars">Maximum total stars across all influences.</param>
        /// <returns>List of influences, or empty list if no influence.</returns>
        public static List<ItemInfluence> RollInfluences(float influenceChance, int maxTotalStars = 5)
        {
            var influences = new List<ItemInfluence>();

            if (_random.NextDouble() >= influenceChance)
                return influences;

            // Roll total stars (weighted towards lower values)
            int totalStars = RollWeightedStars(maxTotalStars);
            var usedAffinities = new HashSet<AffinityTypes>();

            int remainingStars = totalStars;
            while (remainingStars > 0)
            {
                // Get available affinities
                var availableAffinities = ((AffinityTypes[])Enum.GetValues(typeof(AffinityTypes)))
                    .Where(a => !usedAffinities.Contains(a))
                    .ToArray();

                if (availableAffinities.Length == 0)
                    break;

                var selectedAffinity = availableAffinities[_random.Next(availableAffinities.Length)];
                int stars = Math.Min(remainingStars, RollWeightedStars(Math.Min(5, remainingStars)));

                influences.Add(new ItemInfluence
                {
                    AffinityType = selectedAffinity,
                    Stars = stars
                });

                usedAffinities.Add(selectedAffinity);
                remainingStars -= stars;
            }

            return influences;
        }

        /// <summary>
        /// Rolls a weighted star count favoring lower values.
        /// </summary>
        private static int RollWeightedStars(int maxStars)
        {
            // Weights: 1 star = 50%, 2 stars = 25%, 3 stars = 15%, 4 stars = 7%, 5 stars = 3%
            float roll = (float)_random.NextDouble();

            if (roll < 0.50f && maxStars >= 1) return 1;
            if (roll < 0.75f && maxStars >= 2) return 2;
            if (roll < 0.90f && maxStars >= 3) return 3;
            if (roll < 0.97f && maxStars >= 4) return 4;
            if (maxStars >= 5) return 5;

            return Math.Max(1, maxStars);
        }

        #endregion

        #region Full Item Generation

        /// <summary>
        /// Generates all attributes for an item.
        /// </summary>
        /// <param name="item">The item to generate attributes for.</param>
        /// <param name="influenceChance">Probability of having an influence.</param>
        /// <param name="implicitPool">Optional pool of allowed implicit types.</param>
        /// <param name="explicitPool">Optional pool of allowed explicit types.</param>
        public static void GenerateAttributes(
            IItemData item,
            float influenceChance = 0.1f,
            List<ItemImplicitTypes> implicitPool = null,
            List<ItemExplicitTypes> explicitPool = null)
        {
            // Roll influences first (affects explicit attribute count)
            item.Influences = RollInfluences(influenceChance);

            // Roll implicit attribute
            item.ImplicitAttribute = RollImplicitAttribute(item.PowerTier, implicitPool);

            // Roll explicit attributes
            item.ExplicitAttributes = RollExplicitAttributes(
                item.PowerTier,
                item.Rarity,
                item.Influences,
                explicitPool);
        }

        #endregion
    }
}
