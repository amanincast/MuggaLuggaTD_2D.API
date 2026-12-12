using System;
using System.Collections.Generic;
using System.Linq;
using Abilities.Models;
using Enums;
using Items.Models;
using StateManagement.Models;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// Computes the power rating of characters and parties.
    ///
    /// This is the single implementation, shared by the Unity client and the API. The server recomputes
    /// PvP power from the player's persisted roster rather than trusting a number sent by the client;
    /// because both sides run this exact code there is no second copy to drift out of sync.
    ///
    /// Everything here is a pure function of save data plus the ability templates from game content —
    /// no Unity types, no scene access.
    /// </summary>
    public static class PartyPowerCalculator
    {
        // Power contribution weights
        public const float POWER_PER_LEVEL = 100f;
        public const float POWER_PER_HP = 0.5f;
        public const float POWER_PER_DAMAGE = 2f;

        // Shapes (Warrior spec §5). A strike that picks its own targets is priced for the crowd it
        // expects to catch; a Point strike (a bolt, a placed blast) is still priced as one hit.
        /// <summary>Enemies an arc sweep is expected to catch.</summary>
        public const float EXPECTED_ARC_TARGETS = 3f;

        /// <summary>Enemies each cut of an aura is expected to catch.</summary>
        public const float EXPECTED_AURA_TARGETS = 3f;

        /// <summary>Bulwark (the Warrior's guard) as a flat survivability price: this share of the
        /// health term again.</summary>
        public const float BULWARK_HEALTH_SHARE = 0.15f;

        // Equipment power weights
        public const float POWER_PER_ITEM_TIER = 25f;
        public const float POWER_PER_EXPLICIT_ATTRIBUTE = 15f;
        public const float POWER_PER_IMPLICIT_ATTRIBUTE = 10f;
        public const float POWER_PER_INFLUENCE = 20f;
        public const float POWER_PER_RARITY_POINT = 50f;

        /// <summary>
        /// Sums the power of the characters whose ids are in <paramref name="characterIds"/>, resolved
        /// against <paramref name="save"/>. Ids with no matching character are ignored — a party that
        /// references a character the player no longer owns simply contributes nothing for it.
        /// <paramref name="onAGarrison"/> prices them standing on walls, where Hold the Line counts.
        /// </summary>
        public static float CalculatePartyPower(
            UserSaveData save,
            IEnumerable<string> characterIds,
            IReadOnlyCollection<GameAbility> abilityTemplates,
            IReadOnlyCollection<SignatureDefinition> signatures = null,
            bool onAGarrison = false)
        {
            if (save?.Characters == null || characterIds == null)
                return 0f;

            var ids = new HashSet<string>(characterIds.Where(id => !string.IsNullOrEmpty(id)));
            if (ids.Count == 0)
                return 0f;

            return save.Characters
                .Where(c => c != null && ids.Contains(c.Id))
                .Sum(c => CalculateCharacterPower(c, save.InventoryItems, abilityTemplates, signatures)
                          * (onAGarrison ? TalentRules.GarrisonPowerFactor(c.Talents) : 1f));
        }

        /// <summary>
        /// Power of a single saved character: level, health, resolved ability damage, and equipped gear.
        /// </summary>
        public static float CalculateCharacterPower(
            CharacterSaveData character,
            IReadOnlyCollection<ItemSaveData> inventory,
            IReadOnlyCollection<GameAbility> abilityTemplates,
            IReadOnlyCollection<SignatureDefinition> signatures = null)
        {
            if (character == null)
                return 0f;

            float power = character.Level * POWER_PER_LEVEL;

            // Health: the saved AdjustedBaseValue is the level-scaled value; fall back to the base.
            var health = character.MaxHealth?.AdjustedBaseValue ?? character.MaxHealth?.BaseValue ?? 0L;
            power += health * POWER_PER_HP;

            // A Warrior's Bulwark (ward and retaliate on a cycle) is priced as more health. The class
            // is read from the signature: the save does not carry it, and every recruit has one.
            if (IsWarrior(character, signatures))
                power += health * POWER_PER_HP * BULWARK_HEALTH_SHARE;

            power += CalculateAbilityPower(character, abilityTemplates, signatures);
            power += CalculateEquipmentPower(character, inventory);

            // The Trainer's talents: the design's flat 25 a point, whatever the point bought.
            power += TalentRules.PowerFor(character.Talents);

            return power;
        }

        /// <summary>
        /// Rebuilds each saved ability from its content template, replays the saved upgrades through
        /// the same modifier pipeline the client uses, and sums the resulting affinity damage. Saved
        /// abilities store only their link name and upgrades, so the damage has to be re-derived —
        /// which is exactly why this pipeline is shared rather than reimplemented server-side.
        ///
        /// <para><b>Awakening has to be re-derived here too.</b> It raises a signature's damage and is
        /// never stored, so a caller that does not pass <paramref name="signatures"/> prices a
        /// level-30 Legendary as though it were level 1 — its garrison, its raid and its siege would
        /// all be understated. Retuning was safe to omit before this because
        /// <see cref="SignatureRules.Retune"/> preserves total damage; awakening is not.</para>
        /// </summary>
        private static float CalculateAbilityPower(
            CharacterSaveData character,
            IReadOnlyCollection<GameAbility> abilityTemplates,
            IReadOnlyCollection<SignatureDefinition> signatures)
        {
            if (character.Abilities == null || abilityTemplates == null)
                return 0f;

            float power = 0f;

            // The character's roll, which decides both what its signature is made of and how far that
            // signature has woken up. Null for anything with no signature - an old save, an ally from
            // before the Tavern - and then nothing below changes.
            var awakening = AwakeningContext.For(
                signatures, character.SignatureId, character.SignatureAffinity,
                character.Rarity, character.Level);

            foreach (var savedAbility in character.Abilities)
            {
                if (savedAbility == null) continue;

                // Only the signature ability is retuned and awakened; the class basics are not the
                // roll and do not grow with it.
                bool isSignature = awakening != null && SignatureRules.IsSignatureAbility(
                    awakening.Signature, awakening.Affinity, savedAbility.AbilityLinkName);

                var resolved = isSignature
                    ? AbilityResolver.Resolve(savedAbility, abilityTemplates, character.Level, awakening.Affinity, awakening)
                    : AbilityResolver.Resolve(savedAbility, abilityTemplates, character.Level);

                if (resolved == null) continue;

                if (resolved.AffinityStats != null)
                {
                    float shape = ShapeFactor(resolved);
                    foreach (var stat in resolved.AffinityStats)
                    {
                        var damage = stat?.Damage?.GetCurrentValue();
                        if (damage.HasValue)
                            power += damage.Value * POWER_PER_DAMAGE * shape;
                    }
                }

                power += HealingPower(resolved);
            }

            return power;
        }

        /// <summary>
        /// What an ability's heal is worth. A heal is negative damage, so it is priced on the same scale (Mike, 2026-09-24): a
        /// Cleric whose signature splits its weight between hurting and mending is worth what a Mage is whose signature only
        /// hurts. Priced per cast, like damage: an area blast is not multiplied by how many it might catch, so neither is a
        /// heal by how many it mends. The client's readout asks this too. What gear adds to a heal is not in it: gear has
        /// its own power.
        /// </summary>
        public static float HealingPower(GameAbility ability)
        {
            if (ability == null || ability.HealTargets == AbilitySupportTargeting.None) return 0f;
            return Math.Max(0, ability.Healing?.GetCurrentValue() ?? 0) * POWER_PER_DAMAGE;
        }

        /// <summary>
        /// How many hits one cast of <paramref name="ability"/> is priced as: an arc's expected crowd,
        /// an aura's cuts times its expected crowd, otherwise one.
        /// </summary>
        public static float ShapeFactor(GameAbility ability)
        {
            switch (ability?.Shape ?? AbilityShapes.Point)
            {
                case AbilityShapes.Arc:
                    return EXPECTED_ARC_TARGETS;
                case AbilityShapes.Aura:
                    long ticks = ability.AuraTicks?.GetCurrentValue() ?? 0;
                    return System.Math.Max(1L, ticks) * EXPECTED_AURA_TARGETS;
                default:
                    return 1f;
            }
        }

        /// <summary>Whether the character's signature belongs to the Warrior class (and so carries Bulwark).</summary>
        public static bool IsWarrior(CharacterSaveData character, IReadOnlyCollection<SignatureDefinition> signatures)
        {
            if (character?.SignatureId == null || signatures == null) return false;
            var signature = signatures.FirstOrDefault(s => s != null && s.SignatureId == character.SignatureId);
            return signature != null && string.Equals(signature.Class, "Warrior", System.StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Equipment power, resolved by matching the character's equipped item ids against the saved
        /// inventory. Slots referencing an item that is no longer in the inventory contribute nothing.
        /// </summary>
        private static float CalculateEquipmentPower(
            CharacterSaveData character,
            IReadOnlyCollection<ItemSaveData> inventory)
        {
            if (character.Equipment == null || inventory == null || inventory.Count == 0)
                return 0f;

            var equippedIds = new[]
            {
                character.Equipment.HeadSlotItemId,
                character.Equipment.ChestSlotItemId,
                character.Equipment.LegsSlotItemId,
                character.Equipment.FeetSlotItemId,
                character.Equipment.HandsSlotItemId,
                character.Equipment.NeckSlotItemId,
                character.Equipment.Ring1SlotItemId,
                character.Equipment.Ring2SlotItemId,
                character.Equipment.WeaponSlotItemId,
                character.Equipment.OffHandSlotItemId,
                character.Equipment.Wrist1SlotItemId,
                character.Equipment.Wrist2SlotItemId,
                character.Equipment.CapeSlotItemId
            }.Where(id => !string.IsNullOrEmpty(id)).ToList();

            if (equippedIds.Count == 0)
                return 0f;

            var byId = new Dictionary<string, ItemSaveData>();
            foreach (var item in inventory)
                if (item?.Id != null) byId[item.Id] = item;

            float power = 0f;
            foreach (var id in equippedIds)
                if (byId.TryGetValue(id, out var item))
                    power += CalculateItemPower(item);

            return power;
        }

        /// <summary>
        /// Power of a single item. Takes <see cref="IItemData"/> so it serves both the runtime Item
        /// (which carries a Unity sprite and therefore stays client-side) and the saved item data.
        /// </summary>
        public static float CalculateItemPower(IItemData item)
        {
            if (item == null) return 0f;

            float power = (int)item.PowerTier * POWER_PER_ITEM_TIER;
            power += GetRarityMultiplier(item.Rarity) * POWER_PER_RARITY_POINT;

            if (item.ExplicitAttributes != null)
                foreach (var attribute in item.ExplicitAttributes)
                    power += attribute?.Gem != null ? GemRules.PowerOf(attribute.Gem) : POWER_PER_EXPLICIT_ATTRIBUTE;

            if (item.ImplicitAttribute != null)
                power += POWER_PER_IMPLICIT_ATTRIBUTE;

            if (item.Influences != null)
                power += item.Influences.Count * POWER_PER_INFLUENCE;

            if (BossInfluenceRules.Find(item.BossInfluence) != null)
                power += BossInfluenceRules.Power;

            return power;
        }

        public static float GetRarityMultiplier(ItemRarityTypes rarity)
        {
            switch (rarity)
            {
                case ItemRarityTypes.Common: return 1f;
                case ItemRarityTypes.Uncommon: return 1.5f;
                case ItemRarityTypes.Magic: return 2.5f;
                case ItemRarityTypes.Rare: return 4f;
                case ItemRarityTypes.Legendary: return 6f;
                case ItemRarityTypes.Celestial: return 9f;
                case ItemRarityTypes.GodLike: return 13f;
                default: return 1f;
            }
        }
    }
}
