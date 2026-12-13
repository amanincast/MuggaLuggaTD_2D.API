using Enums;

namespace Items.Models
{
    /// <summary>
    /// Represents an explicit attribute on an item.
    /// Items can have multiple explicit attributes based on tier and rarity.
    /// </summary>
    public class ItemExplicitAttribute
    {
        /// <summary>
        /// The type of explicit attribute.
        /// </summary>
        public ItemExplicitTypes Type { get; set; }

        /// <summary>
        /// The affinity type for affinity-based attributes (AffinityDamageFlat, etc.).
        /// Null for non-affinity attributes (Health, EvasionFlat, etc.).
        /// </summary>
        public AffinityTypes? AffinityType { get; set; }

        /// <summary>
        /// The value of the attribute.
        /// Scaled based on rarity and tier.
        /// </summary>
        public float Value { get; set; }

        /// <summary>
        /// True if this attribute was added as an influence bonus.
        /// Influence bonuses are separate from the main explicit attribute count.
        /// </summary>
        public bool IsInfluenceBonus { get; set; }

        /// <summary>
        /// True for the line a rift-touch adds at the Forge (design rift-fights §7): a Dark or Arcane line larger than an
        /// ordinary one, one per piece, that only Rift Shards buy. Like an influence bonus it sits outside the main count,
        /// and a reforge keeps it.
        /// </summary>
        public bool IsRiftTouched { get; set; }

        /// <summary>
        /// True for a line that rolled at half size: Defense or evasion on mail, which gives both (armour identity, shared
        /// 2.22.0, <see cref="Items.Utilities.ItemAttributeRoller.IsMixedPool"/>). Kept on the line so the Forge scales it by its own range.
        /// </summary>
        public bool IsHalf { get; set; }

        /// <summary>
        /// The gem set in the piece's socket (design earth-kingdom §7, <see cref="MuggaLuggaTD.Shared.Gameplay.GemRules"/>), on the
        /// one line it gives; null on every other line. Outside the main count like a rift-touch; a reforge keeps it, and
        /// tempering or ascending leaves its value alone.
        /// </summary>
        public string Gem { get; set; }

        /// <summary>
        /// A copy of the line, every field included (so a field added here is never lost by a copy written out by hand).
        /// </summary>
        public ItemExplicitAttribute Clone() => (ItemExplicitAttribute)MemberwiseClone();
    }
}
