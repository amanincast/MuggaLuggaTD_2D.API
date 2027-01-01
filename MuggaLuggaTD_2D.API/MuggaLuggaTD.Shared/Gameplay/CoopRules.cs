using System;
using System.Collections.Generic;
using System.Linq;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// Two to four players in one fight (design co-op, Mike 2026-12-14; coop-fights, 2026-12-21; party, 2026-12-23). Four heroes go in
    /// whoever brings them (<see cref="SocialPartyRules.HeroesFor"/>), and each player is paid from their own run; what makes them a party
    /// is here, so the client's screens and the server's refusals agree.
    /// </summary>
    public static class CoopRules
    {
        /// <summary>The fight's own language between the two PCs. Raised when a message changes: both must speak the same. 2: an enemy swing's wedge. 3: each hero's cooldowns, told to the guest. 4: the guest's fight report, told at the end. 5: any kind of fight (coop-fights), the host's arena and objective told to the guest. 6: the lobby (design party §5): a room of seats and calls, begun by its leader. 7: three and four players (design party §6): every message names a seat in its second byte. 8: reactions, and the heroes' timed shields. 9: 7 and 8 together. 10: the fourth oaths: their art, counts and who was called back. 11: the grave gates of the Underworld, and what a body is and how it went. 12: 10 and 11 together. 13: a hero's burning ground. 14: a boss's field mechanics, and called enemies.</summary>
        public const int Protocol = 14;

        /// <summary>Players in one fight.</summary>
        public const int MostPlayers = SocialPartyRules.MostMembers;

        /// <summary>Heroes in the fight, however many players bring them.</summary>
        public const int HeroesInFight = 4;

        /// <summary>
        /// The count shown on a call to a fight. At its end nothing happens by itself: the leader calls again or starts without whoever has
        /// not answered (Mike, 2026-12-23).
        /// </summary>
        public const int CallSeconds = 60;

        /// <summary>
        /// Each player's share of what one run pays: together they earn what one would (Mike, 2026-12-21 and 12-23: split, not doubled).
        /// Gold, materials and loot alike; experience goes by heroes (<see cref="ExperienceFor"/>).
        /// </summary>
        public static double Share(int players) => 1.0 / Math.Max(1, players);

        /// <summary>
        /// A player's part of a fight's experience: it is split between the heroes who went in, whoever brought them, so a hero levels at the
        /// pace of a company of four (Mike, 2026-12-23: the same pace as alone).
        /// </summary>
        public static long ExperienceFor(long experience, int heroes, int heroesInFight) =>
            Math.Max(0, experience) * Math.Max(0, Math.Min(heroes, heroesInFight)) / Math.Max(1, heroesInFight);

        /// <summary>Each player's share of a fight's gold, and at least 1 of a fight that pays any.</summary>
        public static long GoldFor(long gold, int players) => gold <= 0 ? 0 : Math.Max(1, gold / Math.Max(1, players));

        /// <summary>
        /// The kinds of fight a party can share (design coop-fights §2). A room is for one kind and one target (a site id), and each kind
        /// keeps its own rules for who may go and what each is paid. Not road warbands, the Sovereign's Echo or sieges (Mike, 2026-12-21);
        /// the Sovereign itself may be fought with a party (worlds-story §4.4, 2026-12-22).
        /// </summary>
        public static class Kinds
        {
            public const string Delve = "delve", Site = "site", Cache = "cache", Rift = "rift", Horde = "horde", Marches = "marches",
                Bounty = "bounty", Gate = "gate", Road = "road", Sovereign = "sovereign", Underworld = "underworld";

            public static readonly IReadOnlyList<string> All = new[] { Delve, Site, Cache, Rift, Horde, Marches, Bounty, Gate, Road, Sovereign, Underworld };

            public static bool IsKnown(string kind) => kind != null && All.Contains(kind);
        }

        /// <summary>
        /// Players a lobby is shared out for: everyone seated, and whoever may still answer, from two up. A guest may bring
        /// <c>HeroesFor(Expected, 1)</c> heroes, and the pay is told for as many.
        /// </summary>
        public static int Expected(int seated, int asked) => Math.Max(2, Math.Min(MostPlayers, seated + asked));

        /// <summary>Heroes the leader brings beside the guests': every place they leave, and at least one ("3 + 1").</summary>
        public static int LeaderBrings(int guestHeroes) => Math.Max(1, HeroesInFight - guestHeroes);

        /// <summary>Why these are not heroes to bring out of this company, or null.</summary>
        public static string WhyNotHeroes(IReadOnlyCollection<string> heroIds, IReadOnlyCollection<string> companyIds)
        {
            var heroes = (heroIds ?? Array.Empty<string>()).Where(id => !string.IsNullOrEmpty(id)).ToList();
            if (heroes.Count == 0) return "Pick a hero to bring.";
            if (heroes.Distinct(StringComparer.Ordinal).Count() != heroes.Count) return "Each hero goes in once.";
            if (heroes.Count > HeroesInFight) return $"You bring at most {HeroesInFight} heroes to this fight.";
            if (companyIds == null || heroes.Any(id => !companyIds.Contains(id)))
                return "Your heroes must all be in the company you send.";
            return null;
        }

        /// <summary>Why a party cannot take this leg at all, or null. Each player is asked the delve's own question too, which holds them
        /// to the leg after their own deepest; co-op has no floor of its own.</summary>
        public static string WhyNotDepth(int depth) => depth < 1 ? "There is no such leg." : null;
    }
}
