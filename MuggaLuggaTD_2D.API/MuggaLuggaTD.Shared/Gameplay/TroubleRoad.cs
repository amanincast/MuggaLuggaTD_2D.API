using System;
using System.Globalization;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// Meeting trouble on the road (bases B8a, docs/design/bases.md §4.1, Unity repo): the land's owner fights it themselves before it gets to
    /// what they built, beside their towers and the company that guards the land. Beginning the fight holds it, once, for
    /// <see cref="Hold"/>; a fight lost, given up or never finished ends the hold, and it goes on as if nobody came.
    /// </summary>
    public static class TroubleRoad
    {
        /// <summary>The site id a road fight is begun at: "trouble:{region}:t{id}".</summary>
        public const string Prefix = "trouble:";

        /// <summary>How long a fight holds it.</summary>
        public static readonly TimeSpan Hold = GuardRules.PlayerHolds;

        /// <summary>No road fight is over sooner than this, as no run is: a strong party beats a weak trouble in under twenty.</summary>
        public static readonly TimeSpan LeastFight = TimeSpan.FromSeconds(10);

        /// <summary>A win on the road pays the clear of its place times this.</summary>
        public const double Pay = 1.15;

        /// <summary>What is killed by the walls pays this share of a clear's gold and goods, as auto mode does, and no experience or gear.</summary>
        public const double WallShare = AutoFightRules.RewardShare;

        public static string SiteIdOf(string regionId, int troubleId) =>
            Prefix + regionId + ":t" + troubleId.ToString(CultureInfo.InvariantCulture);

        public static bool IsSiteId(string siteId) => !string.IsNullOrEmpty(siteId) && siteId.StartsWith(Prefix, StringComparison.Ordinal);

        /// <summary>The region and trouble a road fight's site id names; false when it is not one, or not as <see cref="SiteIdOf"/> writes it
        /// ("t03"): runs and their drops are matched by the id, so a trouble may have only one.</summary>
        public static bool TryRead(string siteId, out string regionId, out int troubleId)
        {
            regionId = null;
            troubleId = 0;
            if (!IsSiteId(siteId)) return false;
            int cut = siteId.LastIndexOf(":t", StringComparison.Ordinal);
            if (cut <= Prefix.Length - 1) return false;
            if (!int.TryParse(siteId.Substring(cut + 2), NumberStyles.None, CultureInfo.InvariantCulture, out troubleId)) return false;
            regionId = siteId.Substring(Prefix.Length, cut - Prefix.Length);
            return regionId.Length > 0 && SiteIdOf(regionId, troubleId) == siteId;
        }

        public static TroubleStanding Find(WorldRegionData region, int troubleId) => region?.Troubles?.FirstOrDefault(t => t.Id == troubleId);

        /// <summary>
        /// Why this player can't go out to meet a trouble now, in words for them, or null. A fight they have begun already may be begun again
        /// while it holds. The server also asks for a company of theirs at rest in the region.
        /// </summary>
        public static string WhyNot(WorldRegionData region, TroubleStanding trouble, string userId, DateTime now)
        {
            if (region == null || !WorldRuleSets.IsBases(region) || string.IsNullOrEmpty(userId) || !region.IsOwnedByPlayer(userId))
                return "Only its holder can fight trouble in a land.";
            if (trouble == null) return "It is gone.";
            if (trouble.Judged || trouble.HasSettled(now)) return "It has got through. Fight it where it settled.";
            if (region.Troubles?.Any(t => t.Id != trouble.Id && t.IsHeldByPlayer(now)) == true) return "You are fighting others in this land already.";
            if (trouble.IsHeldByPlayer(now)) return null;
            if (trouble.MetUntilUtcTicks > 0) return "You have met it once already.";
            if (trouble.GuardUntilUtcTicks > now.Ticks) return "The company that guards this land is fighting it.";
            return null;
        }

        /// <summary>Its owner goes out to it: it is held from <paramref name="now"/>. One held by them already keeps the hold it has.</summary>
        public static void Meet(TroubleStanding trouble, DateTime now)
        {
            if (trouble.MetUntilUtcTicks == 0) trouble.MetUntilUtcTicks = (now + Hold).Ticks;
        }

        /// <summary>The fight is lost or given up: the hold ends at that moment, never earlier, so nothing already worked out changes. They can't meet it again.</summary>
        public static void LetGo(TroubleStanding trouble, DateTime now)
        {
            if (trouble.MetUntilUtcTicks > now.Ticks) trouble.MetUntilUtcTicks = now.Ticks;
        }
    }
}
