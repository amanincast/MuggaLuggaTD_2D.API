using System;
using System.Collections.Generic;
using System.Linq;
using Enums;
using Items.Models;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// Overtemper (docs/design/furnace.md §7.1): Embers temper a tier 10 piece past the top, a step at a time and with no
    /// fixed end. A step gives <see cref="PerStep"/> more on every rolled line, the implicit and the piece's own base.
    ///
    /// <para><b>The steps are a number on the piece (<see cref="IItemData.FireTemper"/>), applied when it is read.</b> The
    /// saved lines stay a plain tier 10 piece's, so losing a step is exact and every other Forge action works on the plain
    /// piece. So: whatever shows or uses a line's value asks <see cref="LinesOf"/> and <see cref="ImplicitOf"/>; whatever
    /// changes a line, or judges how well it rolled, reads the piece's own lists.</para>
    /// </summary>
    public static class FireTemperRules
    {
        /// <summary>What one step adds, as a share of the plain value (tune). Steps add up: +3 is 18% more.</summary>
        public const float PerStep = 0.06f;

        /// <summary>The tier a piece must have: the very top (D14). From a lower cap, Embers would be a way round levels.</summary>
        public const int Tier = 10;

        /// <summary>Gold a try costs for each step it aims at, before the worth the step adds (tune).</summary>
        public const long GoldPerStep = 900;

        public const string LivingEmber = "Living Ember";
        public const string BrightEmber = "Bright Ember";
        public const string WhiteEmber = "White Ember";
        public const string PhoenixAsh = "Phoenix Ash";
        public const string Cinder = "Cinder";

        // -----------------------------------------------------------------
        // Reading a piece
        // -----------------------------------------------------------------

        /// <summary>The steps on a piece; never below 0.</summary>
        public static int StepsOf(IItemData item) => Math.Max(0, item?.FireTemper ?? 0);

        /// <summary>What a piece's values are multiplied by at this many steps.</summary>
        public static float Factor(int steps) => 1f + PerStep * Math.Max(0, steps);

        /// <summary>
        /// A line's value with its steps in. Rounded, because the stat code cuts a value to a whole number: 100 at +3 is 118, and
        /// a float's 117.99999 would give 117 beside a card that says 118.
        /// </summary>
        private static float Raise(float value, int steps) => (float)Math.Round(value * (double)Factor(steps), 3);

        /// <summary>
        /// The piece's explicit lines as they count: the plain ones raised by its steps, a gem's left as it is. Never null.
        /// Copies on a fire-tempered piece, so never change a piece through them.
        /// </summary>
        public static IReadOnlyList<ItemExplicitAttribute> LinesOf(IItemData item)
        {
            if (item?.ExplicitAttributes == null) return Array.Empty<ItemExplicitAttribute>();
            if (StepsOf(item) == 0) return item.ExplicitAttributes;
            return item.ExplicitAttributes.Select(line => LineOf(item, line)).ToList();
        }

        /// <summary>One plain line of the piece as it counts (<see cref="LinesOf"/>), for a screen that also shows how well it rolled.</summary>
        public static ItemExplicitAttribute LineOf(IItemData item, ItemExplicitAttribute plain)
        {
            int steps = StepsOf(item);
            if (steps == 0 || plain == null || plain.Gem != null) return plain;
            var raised = plain.Clone();
            raised.Value = Raise(raised.Value, steps);
            return raised;
        }

        /// <summary>The piece's implicit as it counts, or null: raised by its steps, unless it counts whole things (a projectile more).</summary>
        public static ItemImplicitAttribute ImplicitOf(IItemData item)
        {
            var plain = item?.ImplicitAttribute;
            int steps = StepsOf(item);
            if (plain == null || steps == 0 || CountsWhole(plain.Type)) return plain;
            return new ItemImplicitAttribute { Type = plain.Type, Value = Raise(plain.Value, steps) };
        }

        /// <summary>The implicits that count whole things, which no step changes.</summary>
        public static bool CountsWhole(ItemImplicitTypes type) =>
            type == ItemImplicitTypes.ProjectileCount || type == ItemImplicitTypes.ProjectilePierceCount || type == ItemImplicitTypes.ChainingCount;

        // -----------------------------------------------------------------
        // The steps
        // -----------------------------------------------------------------

        /// <summary>What a step takes: which Ember, the fewest and the most, the chance at each, and how far apart the choices sit.</summary>
        public readonly struct Step
        {
            public readonly string Ember;
            public readonly int Least, Most, Stride;
            public readonly double LeastChance, MostChance;

            public Step(string ember, int least, double leastChance, int most, double mostChance, int stride)
            {
                Ember = ember;
                Least = least;
                LeastChance = leastChance;
                Most = most;
                MostChance = mostChance;
                Stride = stride;
            }

            /// <summary>The chance this many Embers give: an even climb from the least to the most, and no higher.</summary>
            public double ChanceOf(int embers) => Most <= Least ? MostChance
                : LeastChance + (MostChance - LeastChance) * (Math.Max(Least, Math.Min(Most, embers)) - Least) / (Most - Least);

            /// <summary>The counts the Forge offers, fewest first. The server takes any count between the two ends.</summary>
            public List<int> Choices()
            {
                var choices = new List<int>();
                for (int n = Least; n < Most; n += Stride) choices.Add(n);
                choices.Add(Most);
                return choices;
            }
        }

        /// <summary>Doubling stops here, far past what anyone can pay, so that the count stays a whole number.</summary>
        private const int LastDoubling = 20;

        /// <summary>What step <paramref name="step"/> (1 for the first) takes. Every number is a first pass (tune).</summary>
        public static Step StepTo(int step)
        {
            if (step <= 1) return new Step(LivingEmber, 10, 0.50, 30, 1.00, 5);
            if (step == 2) return new Step(BrightEmber, 20, 0.50, 45, 0.85, 5);
            if (step == 3) return new Step(WhiteEmber, 40, 0.50, 70, 0.70, 10);
            int least = 40 << Math.Min(LastDoubling, step - 3);
            return new Step(WhiteEmber, least, 0.40, least * 2, 0.60, least / 4);
        }

        /// <summary>The steps a piece has left after failing the one above <paramref name="steps"/>: one fewer, never below none.</summary>
        public static int AfterFailing(int steps) => Math.Max(0, steps - 1);

        /// <summary>Why a piece can't be overtempered, or null if it can.</summary>
        public static string CantOvertemper(IItemData item)
        {
            if (!ForgeRules.IsForgeable(item)) return "Only gear can be forged.";
            return (int)item.PowerTier < Tier ? $"Only a tier {Tier} piece can take the fire." : null;
        }

        /// <summary>
        /// Why this request is refused, or null. It names the step it wants, so a second press can't roll the next and riskier
        /// one, nor the lower one a failure left the piece at.
        /// </summary>
        public static string CantOvertemper(IItemData item, int step, int embers)
        {
            if (CantOvertemper(item) is string why) return why;
            int next = StepsOf(item) + 1;
            if (step != next) return $"The piece is at +{next - 1} now, so its next step is +{next}.";
            var takes = StepTo(step);
            return embers < takes.Least || embers > takes.Most
                ? $"Step +{step} takes {takes.Least} to {takes.Most} {takes.Ember}s." : null;
        }

        /// <summary>What a try costs, whether it works or not: the Embers, the gold, and the Bazaar worth the step adds.</summary>
        public static ForgeCost OvertemperCost(IItemData item, int embers)
        {
            int step = StepsOf(item) + 1;
            var cost = ForgeRules.Cost(StepTo(step).Ember, embers, GoldPerStep * step);
            cost.Gold += Math.Max(0, BazaarAssay.PriceOf(PreviewOvertemper(item)) - BazaarAssay.PriceOf(item));
            return cost;
        }

        /// <summary>The piece one step higher, the piece itself left alone.</summary>
        public static StateManagement.Models.ItemSaveData PreviewOvertemper(IItemData item)
        {
            var copy = ForgeRules.Copy(item);
            copy.FireTemper = StepsOf(item) + 1;
            return copy;
        }

        /// <summary>Rolls the next step. True when it took; when it failed the piece has <see cref="AfterFailing"/> left.</summary>
        public static bool Overtemper(IItemData item, int embers, Random random)
        {
            int steps = StepsOf(item);
            bool took = random.NextDouble() < StepTo(steps + 1).ChanceOf(embers);
            item.FireTemper = took ? steps + 1 : AfterFailing(steps);
            return took;
        }

        // -----------------------------------------------------------------
        // Rekindle (§7.2)
        // -----------------------------------------------------------------

        /// <summary>Why a piece can't be rekindled, or null if it can: its ordinary reforges must be used up, and it takes one in its life.</summary>
        public static string CantRekindle(IItemData item)
        {
            if (!ForgeRules.IsForgeable(item)) return "Only gear can be forged.";
            if (ForgeRules.IsRekindled(item)) return "It has been rekindled once, for good.";
            if (ForgeRules.ReforgesLeft(item) > 0) return "It still has a reforge left. Use that first.";
            return ForgeRules.HasRolledLines(item) ? null : "It has no attributes to re-roll.";
        }

        /// <summary>What rekindling costs: the usual reforge, and one Phoenix Ash.</summary>
        public static ForgeCost RekindleCost(IItemData item)
        {
            var cost = ForgeRules.ReforgeCost(item);
            cost.Materials.Insert(0, new MaterialGrant { MaterialName = PhoenixAsh, Quantity = 1 });
            return cost;
        }
    }
}
