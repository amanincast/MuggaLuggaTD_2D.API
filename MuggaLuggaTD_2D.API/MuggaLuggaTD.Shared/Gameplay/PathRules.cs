using System;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// What any path of regions in a core world shares (design riftborn-world §6, underworld §6, Unity repo): the Riftborn's roads and the
    /// Underworld's descent. A region has a seat and three held places; the seat opens last, and its fall opens the next region. A
    /// region fills again an hour later, a step stronger, and a player who is stuck is eased until they first free it.
    /// </summary>
    public static class PathRules
    {
        /// <summary>The seat is a region's first place; the rest are its held places.</summary>
        public const int SeatIndex = 0, HeldPlaces = 3, Places = HeldPlaces + 1;

        /// <summary>How many steps stronger a region can come back.</summary>
        public const int MaxStep = 10;

        /// <summary>A step within what there is.</summary>
        public static int Step(int step) => Math.Max(0, Math.Min(MaxStep, step));

        // -----------------------------------------------------------------
        // What is free, and what is open
        // -----------------------------------------------------------------

        /// <summary>Whether a place is still held. <paramref name="freed"/> is the region's record: bit n is set once place n is free.</summary>
        public static bool IsHeld(int freed, int index) => index >= 0 && index < Places && (freed & (1 << index)) == 0;

        /// <summary>How many of the region's places are free, the seat with them.</summary>
        public static int FreedCount(int freed)
        {
            int free = 0;
            for (int i = 0; i < Places; i++)
                if (!IsHeld(freed, i)) free++;
            return free;
        }

        /// <summary>How many places still stand before the seat.</summary>
        public static int LeftBeforeSeat(int freed) => Places - FreedCount(freed) - (IsHeld(freed, SeatIndex) ? 1 : 0);

        /// <summary>
        /// Whether a region is open: the first always, each next once the one before it was freed for the first time.
        /// <paramref name="firstFreed"/>: bit n-1 is set once region n's seat first fell.
        /// </summary>
        public static bool IsRegionOpen(int region, int firstFreed, int regions) =>
            region >= 1 && region <= regions && (region == 1 || (firstFreed & (1 << (region - 2))) != 0);

        /// <summary>The furthest region a player has reached: the highest open one, 1 for a path just begun.</summary>
        public static int ReachedRegion(int firstFreed, int regions)
        {
            int reached = 1;
            while (reached < regions && IsRegionOpen(reached + 1, firstFreed, regions)) reached++;
            return reached;
        }

        /// <summary>How many held places a region has in a season this long: three, two under 20 days, one under 10.</summary>
        public static int HeldPlacesIn(int seasonLengthDays) => seasonLengthDays < 10 ? 1 : seasonLengthDays < 20 ? 2 : HeldPlaces;

        /// <summary>
        /// What a region is freed of when it is (re)filled: in a short season the last held places stand free from the start, so
        /// the layout keeps its four places and the seat opens sooner.
        /// </summary>
        public static int StartFreed(int seasonLengthDays)
        {
            int freed = 0;
            for (int place = HeldPlacesIn(seasonLengthDays) + 1; place < Places; place++) freed |= 1 << place;
            return freed;
        }

        // -----------------------------------------------------------------
        // Refills and steps
        // -----------------------------------------------------------------

        /// <summary>How long after its seat falls a region fills again (Mike 2026-12-18: an hour, so players farming it always have something to do).</summary>
        public static readonly TimeSpan RefillAfter = TimeSpan.FromHours(1);

        /// <summary>When a freed region fills again, or null while its seat stands.</summary>
        public static DateTime? RefillsAt(DateTime? seatFellAt) => seatFellAt + RefillAfter;

        public static bool RefillDue(DateTime? seatFellAt, DateTime now) => seatFellAt.HasValue && now >= seatFellAt.Value + RefillAfter;

        /// <summary>A refill comes back a step stronger, to <see cref="MaxStep"/>.</summary>
        public static int StepAfterRefill(int step) => Math.Min(MaxStep, Math.Max(0, step) + 1);

        /// <summary>A lost fight there drops the region a step, never below 0.</summary>
        public static int StepAfterLoss(int step) => Math.Max(0, Math.Min(MaxStep, step) - 1);

        /// <summary>What a step adds to a fight's experience, gold and materials: 10% each.</summary>
        public static double StepPay(int step) => 0.10 * Step(step);

        /// <summary>
        /// The lowest gear tier of every piece dropped in land whose own is <paramref name="tier"/>: one higher from step 5 and two from
        /// step 10, at most 9.
        /// </summary>
        public static int LowestGearTier(int tier, int step) => Math.Min(9, tier + Step(step) / 5);

        // -----------------------------------------------------------------
        // Losses, and the ease for a player who is stuck
        // -----------------------------------------------------------------

        /// <summary>The bits of one place's count of losses: four places of four bits in one number.</summary>
        private const int LossBits = 4, MostLosses = (1 << LossBits) - 1;

        /// <summary>How many times a place was lost, while its region was never freed.</summary>
        public static int LossesAt(int losses, int place) =>
            place < 0 || place >= Places ? 0 : (losses >> (place * LossBits)) & MostLosses;

        /// <summary>One more loss at a place, counted to 15.</summary>
        public static int WithLoss(int losses, int place)
        {
            if (place < 0 || place >= Places) return losses;
            int now = Math.Min(MostLosses, LossesAt(losses, place) + 1);
            return (losses & ~(MostLosses << (place * LossBits))) | (now << (place * LossBits));
        }

        /// <summary>The rule for a player who is stuck: a level lower a loss from the third, three at most.</summary>
        public const int MostEased = 3, EaseFromLoss = 3;

        /// <summary>How many levels lower a place stands after this many losses there. Only until its region is first freed.</summary>
        public static int EasedLevels(int lossesHere) => Math.Max(0, Math.Min(MostEased, lossesHere - (EaseFromLoss - 1)));
    }
}
