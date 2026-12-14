using System;
using System.Collections.Generic;
using System.Linq;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// Two players on one leg of the delve (design co-op, Mike 2026-12-14). Each brings two heroes of their own and is paid
    /// for their own run; what makes it a pair is here, so the client's screens and the server's refusals agree.
    /// </summary>
    public static class CoopRules
    {
        /// <summary>The fight's own language between the two PCs. Raised when a message changes: both must speak the same.</summary>
        public const int Protocol = 1;

        /// <summary>Heroes each player brings.</summary>
        public const int HeroesEach = 2;

        /// <summary>Heroes in the fight.</summary>
        public const int HeroesInFight = HeroesEach * 2;

        /// <summary>The deepest leg two can take, until the later bosses have been drawn for two.</summary>
        public const int MaxDepth = 10;

        /// <summary>How long a READY stands.</summary>
        public const int ReadySeconds = 60;

        /// <summary>How long an invite waits for an answer.</summary>
        public const int InviteSeconds = 120;

        /// <summary>
        /// Each player's share of a leg's experience. It is split between the heroes who went in, so two heroes sharing the
        /// half of it level at the pace of a company of four (Mike: not a way to level faster). Gold and loot are whole.
        /// </summary>
        public static long ExperienceFor(long experience) => Math.Max(0, experience) * HeroesEach / HeroesInFight;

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

        /// <summary>Why a pair cannot take this leg at all, or null. Each player is asked the delve's own question too.</summary>
        public static string WhyNotDepth(int depth)
        {
            if (depth < 1) return "There is no such leg.";
            return depth > MaxDepth ? $"Two can go down to depth {MaxDepth} for now." : null;
        }
    }
}
