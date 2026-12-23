using System;
using System.Collections.Generic;
using System.Linq;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// Two players in one fight (design co-op, Mike 2026-12-14; beyond the delve, design coop-fights, 2026-12-21). Each brings two
    /// heroes of their own and is paid from their own run; what makes it a pair is here, so the client's screens and the server's
    /// refusals agree.
    /// </summary>
    public static class CoopRules
    {
        /// <summary>The fight's own language between the two PCs. Raised when a message changes: both must speak the same. 2: an enemy swing's wedge. 3: each hero's cooldowns, told to the guest. 4: the guest's fight report, told at the end. 5: any kind of fight (coop-fights), the host's arena and objective told to the guest. 6: the lobby (design party §5): a room of seats and calls, begun by its leader.</summary>
        public const int Protocol = 6;

        /// <summary>Players in one fight.</summary>
        public const int MostPlayers = 2;

        /// <summary>Heroes each player brings.</summary>
        public const int HeroesEach = 2;

        /// <summary>Heroes in the fight.</summary>
        public const int HeroesInFight = HeroesEach * 2;

        /// <summary>
        /// The count shown on a call to a fight. At its end nothing happens by itself: the leader calls again or starts without whoever has
        /// not answered (Mike, 2026-12-23).
        /// </summary>
        public const int CallSeconds = 60;

        /// <summary>
        /// Each player's share of what one run pays: two players together earn what one would (Mike, 2026-12-21: split, not
        /// doubled). Experience, gold, materials and loot alike.
        /// </summary>
        public const double Share = (double)HeroesEach / HeroesInFight;

        /// <summary>
        /// Each player's share of a fight's experience. It is split between the heroes who went in, so two heroes sharing the
        /// half of it level at the pace of a company of four (Mike: not a way to level faster).
        /// </summary>
        public static long ExperienceFor(long experience) => Math.Max(0, experience) * HeroesEach / HeroesInFight;

        /// <summary>Each player's share of a fight's gold: half, and at least 1 of a fight that pays any.</summary>
        public static long GoldFor(long gold) => gold <= 0 ? 0 : Math.Max(1, gold * HeroesEach / HeroesInFight);

        /// <summary>
        /// The kinds of fight two can share (design coop-fights §2). A room is for one kind and one target (a site id), and each kind
        /// keeps its own rules for who may go and what each is paid. Not road warbands, the Sovereign's Echo or sieges (Mike, 2026-12-21);
        /// the Sovereign itself may be fought with a friend (worlds-story §4.4, 2026-12-22).
        /// </summary>
        public static class Kinds
        {
            public const string Delve = "delve", Site = "site", Cache = "cache", Rift = "rift", Horde = "horde", Marches = "marches",
                Bounty = "bounty", Gate = "gate", Road = "road", Sovereign = "sovereign";

            public static readonly IReadOnlyList<string> All = new[] { Delve, Site, Cache, Rift, Horde, Marches, Bounty, Gate, Road, Sovereign };

            public static bool IsKnown(string kind) => kind != null && All.Contains(kind);
        }

        /// <summary>Why these are not two heroes to bring, or null.</summary>
        public static string WhyNotHeroes(IReadOnlyCollection<string> heroIds, IReadOnlyCollection<string> companyIds)
        {
            var heroes = (heroIds ?? Array.Empty<string>()).Where(id => !string.IsNullOrEmpty(id)).ToList();
            if (heroes.Count != HeroesEach || heroes.Distinct(StringComparer.Ordinal).Count() != HeroesEach)
                return $"Each player brings {HeroesEach} heroes.";
            if (companyIds == null || heroes.Any(id => !companyIds.Contains(id)))
                return "Both heroes must be in the company you send.";
            return null;
        }

        /// <summary>Why a pair cannot take this leg at all, or null. Each player is asked the delve's own question too, which holds them
        /// to the leg after their own deepest; co-op has no floor of its own.</summary>
        public static string WhyNotDepth(int depth) => depth < 1 ? "There is no such leg." : null;
    }
}
