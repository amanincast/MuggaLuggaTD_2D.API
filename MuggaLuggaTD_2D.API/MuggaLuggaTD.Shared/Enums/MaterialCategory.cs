namespace Enums
{
    /// <summary>
    /// Represents the category of a material, determining what aspect of an item it can upgrade.
    /// </summary>
    public enum MaterialCategory : short
    {
        /// <summary>
        /// Essence materials upgrade the PowerTier of equipment (1-10).
        /// </summary>
        Essence = 0,

        /// <summary>
        /// Affinity crystals add or upgrade affinity influences on equipment.
        /// </summary>
        AffinityCrystal = 1,

        /// <summary>
        /// Rarity shards upgrade the rarity level of equipment (Common through GodLike).
        /// </summary>
        RarityShard = 2,

        /// <summary>
        /// Goods gathered by hired workers at resource sites (ore, timber, grain, stone, hides). Spent
        /// on fortifying regions and supplying sieges, never on gear, and never dropped by a fight.
        /// </summary>
        Goods = 3,

        /// <summary>
        /// Rift Shards (design rift-fights §7): dropped only by rift fights, spent at the Forge to rift-touch a piece.
        /// Never rolled by an ordinary fight's material odds.
        /// </summary>
        RiftShard = 4,

        /// <summary>
        /// Fuel (design earth-kingdom §6): Glimmer, burned by each leg of the delve. Mined by diggers and found in caves
        /// (<see cref="Gameplay.GlimmerRules"/>); never rolled by an ordinary fight's material odds.
        /// </summary>
        Fuel = 5,
        /// <summary>
        /// Geodes (design earth-kingdom §7): dropped in the delve's chambers, cracked at the Forge (<see cref="Gameplay.GemRules"/>).
        /// </summary>
        Geode = 6,
        /// <summary>Gems: set into a piece's one socket at the Forge (<see cref="Gameplay.GemRules"/>).</summary>
        Gem = 7,

        // The Furnace's (docs/design/furnace.md §5, §7): only its waves give them, never an ordinary fight's material odds.
        /// <summary>Cinders: raise towers in the Furnace's Workshop, and buy nothing else.</summary>
        Cinder = 8,
        /// <summary>Embers (Living, Bright, White by tier): overtemper a tier 10 piece (<see cref="Gameplay.FireTemperRules"/>).</summary>
        Ember = 9,
        /// <summary>Phoenix Ash: rekindles a piece that has used its reforges.</summary>
        Ash = 10
    }
}
