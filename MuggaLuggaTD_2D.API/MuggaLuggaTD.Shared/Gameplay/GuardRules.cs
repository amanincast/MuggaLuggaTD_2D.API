using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// GUARD: one company keeps a region for its player (bases B3d, docs/design/bases.md §4.3; D20, D23, D25, D26). In a bases realm it
    /// replaces ROAM, PATROL and garrisons. The company goes to meet trouble it can handle, clears hunts of its own between, and walks
    /// the roads when there is neither. One company guards a region, the first to arrive; one of its heroes may be the land's steward.
    ///
    /// <para>The server stamps who guards and who is steward on the region (<see cref="WorldRegionData.GuardId"/>), so both sides ask the
    /// land, not the companies.</para>
    /// </summary>
    public static class GuardRules
    {
        /// <summary>How long it walks the roads before it looks again for a hunt. Trouble it can take ends the walk at once.</summary>
        public static readonly TimeSpan Stint = TimeSpan.FromMinutes(20);

        /// <summary>
        /// Its player unseen for this long, it goes on guarding but hunts no more and is paid for nothing: the longest stretch auto mode has
        /// ever paid for (<see cref="AutoFightRules.MaximumReplay"/>).
        /// </summary>
        public static readonly TimeSpan PaidWhileAway = AutoFightRules.MaximumReplay;

        /// <summary>A fight the player has begun holds its trouble this long (§8): the guard leaves it to them.</summary>
        public static readonly TimeSpan PlayerHolds = TimeSpan.FromMinutes(17);

        /// <summary>Whether a company guards this region now: it has arrived, and its order stands.</summary>
        public static bool IsGuarded(WorldRegionData region) =>
            WorldRuleSets.IsBases(region) && !string.IsNullOrEmpty(region.GuardId);

        /// <summary>Whether this company is the region's guard.</summary>
        public static bool IsGuardedBy(WorldRegionData region, string companyId) =>
            IsGuarded(region) && string.Equals(region.GuardId, companyId, StringComparison.OrdinalIgnoreCase);

        /// <summary>Why this player can't set a company to guard here, or null.</summary>
        public static string WhyNotGuard(WorldRegionData region, string userId)
        {
            if (region == null || !WorldRuleSets.IsBases(region)) return "In this realm companies ROAM or PATROL.";
            if (string.IsNullOrEmpty(userId) || !region.IsOwnedByPlayer(userId)) return "A company guards land you hold.";
            if (HordeRules.IsOverrun(region)) return "The horde holds this land. Take it back first, then set a company to guard it.";
            return null;
        }

        /// <summary>Why ROAM and PATROL are refused in a bases realm.</summary>
        public const string OneOrder = "Here a company on its own has one order: GUARD.";

        /// <summary>Why garrisons and ransoms are refused in a bases realm.</summary>
        public const string NoGarrisons = "Nobody is stationed in a keep here: the company that guards the land holds it.";

        // -----------------------------------------------------------------
        // What it fights
        // -----------------------------------------------------------------

        /// <summary>Whether a company of this level goes out to this trouble; above it, it is left to the player.</summary>
        public static bool CanTake(int companyLevel, TroubleStanding trouble) =>
            trouble != null && AutoFightRules.CanFight(companyLevel, trouble.Level);

        /// <summary>
        /// The trouble it goes to, or null: of those it can take, first one it reaches before it settles (the soonest to settle, met on
        /// the road), else the nearest that has settled. <paramref name="road"/> says how long the walk to a place takes, or null for no way there.
        /// </summary>
        public static TroubleStanding NextTrouble(IEnumerable<TroubleStanding> standing, int companyLevel, DateTime now, Func<string, TimeSpan?> road)
        {
            var can = (standing ?? Enumerable.Empty<TroubleStanding>())
                .Where(t => CanTake(companyLevel, t) && t.CameAt <= now)
                .Select(t => (Trouble: t, Road: road(t.SiteId)))
                .Where(t => t.Road != null).ToList();
            return can.OrderBy(t => now + t.Road.Value < t.Trouble.CameAt + TroubleRules.MarchTime ? 0 : 1)
                .ThenBy(t => now + t.Road.Value < t.Trouble.CameAt + TroubleRules.MarchTime ? t.Trouble.ArrivesAtUtcTicks : t.Road.Value.Ticks)
                .ThenBy(t => t.Trouble.Id)
                .Select(t => t.Trouble).FirstOrDefault();
        }

        /// <summary>
        /// The level it hunts a place at: the place's own, or an easy hunt's (<see cref="HuntRules.EasyLevelsBelow"/>) when that is above
        /// the company. Null when even that is.
        /// </summary>
        public static int? HuntLevel(int companyLevel, int placeLevel)
        {
            if (AutoFightRules.CanFight(companyLevel, placeLevel)) return placeLevel;
            int easy = HuntRules.LevelOf(placeLevel, HuntDifficulty.Easy);
            return AutoFightRules.CanFight(companyLevel, easy) ? easy : (int?)null;
        }

        // -----------------------------------------------------------------
        // The steward
        // -----------------------------------------------------------------

        /// <summary>Whether a hero of this level may be steward of the region.</summary>
        public static bool CanSteward(WorldRegionData region, int heroLevel) =>
            region != null && heroLevel >= StewardRules.LevelFor(region.Tier);

        /// <summary>
        /// The guarding company's steward: the hero its player chose while they are in it and high enough, else its strongest who is, else
        /// null. Resting, Bloodied or hungry changes nothing.
        /// </summary>
        public static string StewardOf(WorldRegionData region, IEnumerable<string> members, string chosen, Func<string, int> levelOf)
        {
            var heroes = (members ?? Enumerable.Empty<string>()).Where(id => !string.IsNullOrEmpty(id)).ToList();
            if (region == null || levelOf == null) return null;
            if (!string.IsNullOrEmpty(chosen) && heroes.Contains(chosen) && CanSteward(region, levelOf(chosen))) return chosen;
            return StewardRules.ChooseSteward(region, heroes, levelOf);
        }
    }
}
