using Enums;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// A weapon's own damage (its content <c>AffinityStats[].BaseDamage</c>, 4-18), which adds to every damaging ability
    /// of the hero who wields it, whatever the element (Mike, 2026-12-04). It grows with the piece's power tier, as its
    /// attributes do (+15% a tier); rarity adds attributes, not weapon damage.
    ///
    /// <para>Read from the content template by item name, not from the item: granted items never carried their
    /// template's base stats, so every weapon already held gets its damage without a migration.</para>
    /// </summary>
    public static class WeaponRules
    {
        public const float DamagePerTier = 0.15f;

        public static long Damage(int baseDamage, ItemPowerTier tier)
        {
            if (baseDamage <= 0) return 0;
            int t = (int)tier < 1 ? 1 : (int)tier;
            return (long)System.Math.Round(baseDamage * (1f + DamagePerTier * (t - 1)));
        }
    }
}
