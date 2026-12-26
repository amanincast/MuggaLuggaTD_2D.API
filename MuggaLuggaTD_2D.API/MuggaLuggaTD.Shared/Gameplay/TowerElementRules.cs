using System.Collections.Generic;
using System.Linq;
using Enums;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// The elements a mage tower may be given (bases B13, docs/design/bases.md §5.4, Unity repo). An element says what a hit leaves on
    /// whoever it strikes, never how hard it strikes. It is kept as the piece's <see cref="BuiltPiece.Focus"/>. Water and Earth are left
    /// out: they slow and stop, and a base's defences only hurt.
    /// </summary>
    public static class TowerElementRules
    {
        /// <summary>The elements there are, as the build tray lists them.</summary>
        public static readonly IReadOnlyList<AffinityTypes> Elements = new[]
        {
            AffinityTypes.Fire, AffinityTypes.Air, AffinityTypes.Dark, AffinityTypes.Arcane, AffinityTypes.Light
        };

        /// <summary>
        /// What a tower throws with no element kept (0): Fire, which every mage tower threw before there was a choice. Those still stand,
        /// a faction's are laid without one, and a siege begun before the choice came was frozen without one.
        /// </summary>
        public const AffinityTypes Unchosen = AffinityTypes.Fire;

        public static bool Takes(BuildKind kind) => kind == BuildKind.MageTower;

        /// <summary>Whether an order may name it: an element of <see cref="Elements"/>, or 0 for <see cref="Unchosen"/>.</summary>
        public static bool IsElement(int focus) => focus == 0 || Elements.Any(e => (int)e == focus);

        /// <summary>The element a tower with this focus throws.</summary>
        public static AffinityTypes ElementOf(int focus) => focus != 0 && IsElement(focus) ? (AffinityTypes)focus : Unchosen;

        /// <summary>What its element does, in a line for the player.</summary>
        public static string Describe(AffinityTypes element) => element switch
        {
            AffinityTypes.Fire => "Burns: more damage over 3 seconds.",
            AffinityTypes.Air => "Shocks: the next hit jumps to one more.",
            AffinityTypes.Dark => "Withers: they take more damage and heal less.",
            AffinityTypes.Arcane => "Unravels: strips a ward from whoever it hits.",
            AffinityTypes.Light => "Heals the defenders near it each time it strikes.",
            _ => ""
        };
    }
}
