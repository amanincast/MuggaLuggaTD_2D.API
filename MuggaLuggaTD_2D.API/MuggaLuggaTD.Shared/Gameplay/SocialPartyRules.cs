using System;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// A party of friends (design party, Unity repo; Mike, 2026-12-23): up to four players in one realm, with a leader, who stay
    /// together between fights and sessions. "Social", because a <c>PlayerParty</c> is a company of heroes.
    /// </summary>
    public static class SocialPartyRules
    {
        /// <summary>Players in a party.</summary>
        public const int MostMembers = 4;

        /// <summary>Heroes in a fight together, however many players bring them.</summary>
        public const int HeroesInFight = CoopRules.HeroesInFight;

        /// <summary>How long an invite waits for an answer.</summary>
        public static readonly TimeSpan InviteLasts = TimeSpan.FromMinutes(10);

        /// <summary>Letters in a friend code, and the shortest name that can be searched for.</summary>
        public const int CodeLength = 8, ShortestName = 2;

        /// <summary>Invites one player may have waiting at once in a realm.</summary>
        public const int MostInvites = 10;

        /// <summary>
        /// Heroes the player in <paramref name="seat"/> brings (0 is the leader) when <paramref name="players"/> fight: 4; 2 and 2;
        /// 2, 1 and 1; or 1 each. The leader takes what does not divide. 0 for a seat nobody sits in.
        /// </summary>
        public static int HeroesFor(int players, int seat)
        {
            if (players < 1 || players > MostMembers || seat < 0 || seat >= players) return 0;
            int each = HeroesInFight / players;
            return seat == 0 ? HeroesInFight - each * (players - 1) : each;
        }
    }

    /// <summary>The kind of screen a player is on, told to their friends and party. Never which region.</summary>
    public static class PlayerPlaces
    {
        public const string Map = "map", Region = "region", Hall = "hall", Walk = "walk", Fight = "fight";

        public static bool IsKnown(string place) => place == Map || place == Region || place == Hall || place == Walk || place == Fight;
    }
}
