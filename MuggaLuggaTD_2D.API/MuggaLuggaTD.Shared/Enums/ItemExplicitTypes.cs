namespace Enums
{
    /// <summary>
    /// Types of explicit attributes that can appear on items.
    /// Items can have multiple explicit attributes based on tier and rarity.
    /// Affinity-based attributes (10+) require an AffinityType to be specified.
    /// </summary>
    public enum ItemExplicitTypes : short
    {
        // Non-affinity attributes
        Health = 0,
        IncreasedDefensePercent = 1,
        EvasionFlat = 2,
        EvasionPercent = 3,

        // Only a gem gives these (GemRules): never in a drop's pool
        /// <summary>Damage % of every affinity (Topaz).</summary>
        DamagePercent = 4,
        /// <summary>Cooldown reduction % of every ability (Jade).</summary>
        CooldownPercent = 5,

        // Only cloth armour rolls this (its ExplicitPool), never a piece with no pool
        /// <summary>A shield that takes damage before health and refills by itself (the mage's cloth, 2.22.0).</summary>
        AuraShield = 6,

        // Affinity-based attributes (require AffinityType)
        AffinityDamageFlat = 10,
        AffinityDefenseFlat = 11,
        AffinityDamagePercent = 12,
        AffinityDefensePercent = 13
    }
}
