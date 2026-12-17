using System;
using System.Collections.Generic;
using System.Linq;
using Enums;
using StateManagement.Models;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// What a full season reset leaves everyone with (docs/design/season-reset.md, Mike 2026-12-16): the same heroes at
    /// level 1, and the means to begin.
    /// </summary>
    public static class SeasonResetRules
    {
        /// <summary>How long before a season's end everyone is told that they start again (D15).</summary>
        public static readonly TimeSpan Notice = TimeSpan.FromDays(3);

        /// <summary>How many heroes are given a weapon: a full company's worth (D11).</summary>
        public const int KitHeroes = 4;

        /// <summary>The level the kit's weapons are rolled at: tier 1.</summary>
        public const int KitLevel = 1;

        /// <summary>The level a season's chest is rolled at in a realm that has been fully reset: its rarity, at tier 1 (D10).</summary>
        public const int ChestLevel = 1;

        /// <summary>The level the two veteran workers come back at (D8).</summary>
        public const int VeteranLevel = 1;

        /// <summary>A Common weapon a hero of <paramref name="heroClass"/> can hold, or null when content has none.</summary>
        public static ItemSaveData RollWeapon(IReadOnlyList<ItemTemplate> templates, Random random, string heroClass)
        {
            var fitting = templates?.Where(t => t != null && t.ItemType == ItemTypes.Weapon && GearClassRules.CanWear(t.Classes, heroClass)).ToList();
            return fitting == null || fitting.Count == 0 ? null : FirstStepsRules.RollPiece(fitting, random, KitLevel, ItemRarityTypes.Common);
        }
    }
}
