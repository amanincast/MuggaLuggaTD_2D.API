using Enums;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// A weapon's own damage (its content <c>AffinityStats[].BaseDamage</c>, 7-18), which adds to every damaging ability
    /// of the hero who wields it, whatever the element (Mike, 2026-12-04). It grows with the piece's power tier (+15% a
    /// tier) and with its rarity (<see cref="RarityFactor"/>).
    ///
    /// <para>Rarity counts because the weapon was ~85% of a green set's damage, the same as a legendary's, so greens fought
    /// like gear two or three rarities higher (Mike, 2026-12-05, from the balance bench): greens should still be a
    /// struggle, legendary and up should kill quickly.</para>
    ///
    /// <para>Read from the content template by item name, not from the item: granted items never carried their
    /// template's base stats, so every weapon already held gets its damage without a migration.</para>
    /// </summary>
    public static class WeaponRules
    {
        public const float DamagePerTier = 0.15f;

        /// <summary>Common 0.25, green 0.5, blue 0.75, purple 1, legendary 1.3, riftforged 1.6, godlike 2 (<see cref="ItemRarityRules.WeaponFactor"/>).</summary>
        public static float RarityFactor(ItemRarityTypes rarity) => ItemRarityRules.WeaponFactor(rarity);

        /// <summary>The base grown by tier and rarity, and by the piece's Overtemper steps (<see cref="FireTemperRules"/>).</summary>
        public static long Damage(int baseDamage, ItemPowerTier tier, ItemRarityTypes rarity, int fireTemper = 0)
        {
            if (baseDamage <= 0) return 0;
            int t = (int)tier < 1 ? 1 : (int)tier;
            return (long)System.Math.Round(baseDamage * (1f + DamagePerTier * (t - 1)) * RarityFactor(rarity) * FireTemperRules.Factor(fireTemper));
        }
    }
}
