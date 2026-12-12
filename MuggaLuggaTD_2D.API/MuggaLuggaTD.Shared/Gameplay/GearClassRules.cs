using System;
using System.Collections.Generic;
using System.Linq;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// Whose gear is whose (Mike, 2026-12-12: testers joked about a Mage casting with a sword in plate). A weapon or piece of
    /// armour names its classes in content (<c>ItemData.json</c>'s <c>Classes</c>) and nobody else can put it on; jewellery,
    /// capes and offhands name none and are everyone's.
    /// </summary>
    public static class GearClassRules
    {
        /// <summary>
        /// Whether a hero of <paramref name="heroClass"/> can put on a piece for <paramref name="classes"/>. A hero whose
        /// class is unknown (content without their template) is never locked out.
        /// </summary>
        public static bool CanWear(IReadOnlyCollection<string> classes, string heroClass) =>
            classes == null || classes.Count == 0 || string.IsNullOrEmpty(heroClass)
            || classes.Any(c => string.Equals(c, heroClass, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// The piece a drop or chest gives. The slot comes up as often as it always did (a template, evenly); a piece with
        /// classes is then picked again within its slot, its class first and evenly, because 13 of 18 weapons are a
        /// Warrior's and 3 a Mage's. Null with no templates.
        /// </summary>
        public static ItemTemplate Pick(IReadOnlyList<ItemTemplate> templates, Random random)
        {
            if (templates == null || templates.Count == 0 || random == null) return null;
            var first = templates[random.Next(templates.Count)];
            if (first?.Classes == null || first.Classes.Count == 0) return first;

            var slot = templates.Where(t => t?.Classes != null && t.Classes.Count > 0 && t.ItemType == first.ItemType).ToList();
            var classes = slot.SelectMany(t => t.Classes).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            string heroClass = classes[random.Next(classes.Count)];
            var fitting = slot.Where(t => CanWear(t.Classes, heroClass)).ToList();
            return fitting[random.Next(fitting.Count)];
        }
    }
}
