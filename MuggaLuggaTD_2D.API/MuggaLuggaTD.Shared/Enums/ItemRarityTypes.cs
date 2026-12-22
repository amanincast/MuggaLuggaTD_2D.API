namespace Enums
{
    /// <summary>
    /// Represents the rarity level of an item.
    /// Higher rarity items have more explicit attributes and better stat rolls.
    /// <para>The numbers are saved with every piece, so they never change, and from GodLike on they are NOT the order: use
    /// <c>ItemRarityRules</c> to compare, sort or step.</para>
    /// </summary>
    public enum ItemRarityTypes : short
    {
        Common = 0,      // White
        Uncommon = 1,    // Green
        Magic = 2,       // Blue
        Rare = 3,        // Purple
        Legendary = 4,   // Gold
        Riftforged = 5,  // The Riftborn's world. Called Celestial before 2.73.0: every such piece became this by name alone
        GodLike = 6,     // Above them all; drops nowhere until the world after the Infernal
        Deathless = 7,   // The Underworld
        Celestial = 8,   // The Judging Light
        Infernal = 9     // The Infernal
    }
}
