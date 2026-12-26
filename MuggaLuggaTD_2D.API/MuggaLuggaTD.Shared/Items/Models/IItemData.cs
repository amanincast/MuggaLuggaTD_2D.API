using System.Collections.Generic;
using Enums;

namespace Items.Models
{
    public interface IItemData
    {
        string Id { get; set; }
        string ItemName { get; set; }
        int ItemCount { get; set; }
        ItemTypes ItemType { get; set; }
        string EquippedByCharacterId { get; set; }
        List<ItemAffinityStat> AffinityStats { get; set; }
        ItemRarityTypes Rarity { get; set; }
        ItemPowerTier PowerTier { get; set; }
        List<ItemInfluence> Influences { get; set; }
        ItemImplicitAttribute ImplicitAttribute { get; set; }
        List<ItemExplicitAttribute> ExplicitAttributes { get; set; }

        /// <summary>
        /// A stratum boss's influence on the piece (queue earth-kingdom #13, <see cref="MuggaLuggaTD.Shared.Gameplay.BossInfluenceRules"/>),
        /// by id; null on every other piece. Not an affinity influence (<see cref="Influences"/>): no Forge action touches it.
        /// </summary>
        string BossInfluence { get; set; }

        /// <summary>
        /// How many times the Forge has re-rolled this piece: reforges <b>used</b>, for the piece's whole life
        /// (<see cref="MuggaLuggaTD.Shared.Gameplay.ForgeRules.MostReforges"/>). Nothing sets it back, a sale included.
        /// </summary>
        int Reforges { get; set; }

        /// <summary>
        /// Overtemper steps on the piece, 0 for nearly every one. They are not in the lines above: read those through
        /// <see cref="MuggaLuggaTD.Shared.Gameplay.FireTemperRules.LinesOf"/> to get what the piece really gives.
        /// </summary>
        int FireTemper { get; set; }
    }
}
