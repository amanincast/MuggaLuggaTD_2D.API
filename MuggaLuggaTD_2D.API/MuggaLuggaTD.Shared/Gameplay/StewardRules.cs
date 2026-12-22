using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// Claiming wild land (Reclaiming phase 2a-ii, Mike 2026-11-12). Cleansing opens a region to everyone; claiming its
    /// keep is a second step, and it is braked two ways:
    /// <list type="bullet">
    /// <item><b>The border</b> (row P2-9): a cleansed region can be claimed only if it touches land you hold.</item>
    /// <item><b>A steward</b> (row P2-10): wild land claimed beyond your seat's ring needs a hero strong enough to
    /// oversee it, stationed at its keep. Without one it is <b>unruly</b>: it earns no gold or points, and you can't
    /// claim more wild land until every region you hold has its steward. The regions touching your seat need none
    /// (Mike: "a 1-hex aura of overseeing"). Heroes only.</item>
    /// <item>In a <b>bases</b> realm unruly land doesn't block a claim (testers, Mike 2026-12-21): the company sent to claim is
    /// often the one that stopped guarding, so the block left a player with one spare company unable to expand. Unruly land
    /// there still earns nothing, and its unrest rises toward an uprising.</item>
    /// </list>
    /// </summary>
    public static class StewardRules
    {
        /// <summary>The seat oversees the regions this many hexes from it: they need no steward.</summary>
        public const int SeatAura = 1;

        /// <summary>A steward stands this many levels under the region's warlord at most.</summary>
        public const int LevelsUnderWarlord = 2;

        /// <summary>The level a steward needs for land of this tier: 4, 9, 14 or 19.</summary>
        public static int LevelFor(int tier) => HordeRules.WildBaseLevel(tier) + HordeRules.LairLevelsAbove - LevelsUnderWarlord;

        /// <summary>The player's seat, or null.</summary>
        public static WorldRegionData SeatOf(string userId, IEnumerable<WorldRegionData> regions) =>
            string.IsNullOrEmpty(userId) || regions == null ? null
                : regions.FirstOrDefault(r => r != null && r.IsCapital && r.IsOwnedByPlayer(userId));

        /// <summary>Whether land claimed by <paramref name="userId"/> here would need a steward: beyond the seat's ring.</summary>
        public static bool WouldNeedSteward(WorldRegionData region, string userId, IEnumerable<WorldRegionData> regions)
        {
            if (region == null || region.IsCapital) return false;
            var seat = SeatOf(userId, regions);
            return seat == null || HexCoord.Distance(seat.Hex, region.Hex) > SeatAura;
        }

        /// <summary>
        /// A steward stands there: the hero appointed is still in a garrison of the region (a garrison stands only at a
        /// keep or an outpost, and the appointment is made at the keep). In a bases realm: a hero of the company that guards the
        /// region (<see cref="GuardRules"/>), as the server stamped it.
        /// </summary>
        public static bool HasSteward(WorldRegionData region) =>
            WorldRuleSets.IsBases(region) ? GuardRules.IsGuarded(region) && !string.IsNullOrEmpty(region.StewardId) :
            region != null && !string.IsNullOrEmpty(region.StewardId) && region.SiteOverrides != null &&
            region.SiteOverrides.Values.Any(o => o?.GarrisonCharacterIds != null && o.GarrisonCharacterIds.Contains(region.StewardId));

        /// <summary>
        /// Held, in need of a steward, and without one. Land a horde took back (Reclaiming phase 3) is overrun rather than
        /// unruly: there is nowhere to station a steward until it is reclaimed.
        /// </summary>
        public static bool IsUnruly(WorldRegionData region) =>
            region != null && region.StewardNeeded && region.Ownership == LocationOwnership.Player && !HasSteward(region)
            && !HordeRules.IsOverrun(region);

        /// <summary>The first of this player's regions that is unruly, or null.</summary>
        public static WorldRegionData FirstUnruly(string userId, IEnumerable<WorldRegionData> regions) =>
            regions?.FirstOrDefault(r => r != null && r.IsOwnedByPlayer(userId) && IsUnruly(r));

        /// <summary>Whether the region touches land this player holds.</summary>
        public static bool Borders(WorldRegionData region, string userId, IEnumerable<WorldRegionData> regions) =>
            region != null && regions != null &&
            regions.Any(r => r != null && r.IsOwnedByPlayer(userId) && HexCoord.Distance(r.Hex, region.Hex) == 1);

        /// <summary>Whether claiming this region's keep is a wild claim, braked by these rules: cleansed land, nobody's.</summary>
        public static bool IsWildClaim(WorldRegionData region) =>
            HordeRules.IsCleansed(region) && region.Ownership == LocationOwnership.Neutral && string.IsNullOrEmpty(region.OwnerUserId);

        public const string NotBordering = "Wild land is claimed from your border. Take land that touches your own first.";

        /// <summary>
        /// How long the warlord's killer has the keep to themselves (ClickUp 18, Mike 2026-12-01: "the cleanser claims
        /// first"; 6 hours, Mike 2026-12-02). After it, the keep goes to whoever wins its fight first, until the land regrows
        /// a day after its cleansing (HordeReturnRules.RegrowsAfter).
        /// </summary>
        public const int FirstClaimHours = 6;

        /// <summary>A wild claim's keep fight ends on a boss, whatever the tier (ClickUp 18, Mike 2026-12-01).</summary>
        public static bool ClaimEndsOnBoss(WorldRegionData region) => IsWildClaim(region);

        /// <summary>Who may claim this cleansed keep before anyone else, at <paramref name="nowUtc"/>; null when anyone may.</summary>
        public static string FirstClaimer(WorldRegionData region, DateTime nowUtc)
        {
            var horde = region?.Horde;
            if (!IsWildClaim(region) || string.IsNullOrEmpty(horde.CleansedBy) || horde.ReclaimedAtUtcTicks <= 0) return null;
            return nowUtc < FirstClaimEnds(region) ? horde.CleansedBy : null;
        }

        /// <summary>When the cleanser's first claim lapses.</summary>
        public static DateTime FirstClaimEnds(WorldRegionData region) =>
            new DateTime(region?.Horde?.ReclaimedAtUtcTicks ?? 0, DateTimeKind.Utc).AddHours(FirstClaimHours);

        /// <summary>The refusal for anyone but the cleanser while it is theirs: "... 5 hours left."</summary>
        public static string FirstClaimTaken(WorldRegionData region, DateTime nowUtc)
        {
            double hours = Math.Max(1, Math.Ceiling((FirstClaimEnds(region) - nowUtc).TotalHours));
            return $"Whoever cleansed this land may claim its keep first: {hours:0} hour{(hours == 1 ? "" : "s")} left.";
        }

        /// <summary>
        /// Why this player can't claim the region now, or null when they can (or it is not a wild claim).
        /// <paramref name="bestFreeHeroLevel"/> is the highest level among their heroes not stationed, held or in a siege (in a
        /// bases realm: among the heroes of their companies that guard nothing); null skips the check (a reader who doesn't know the roster).
        /// </summary>
        public static string WhyNotClaim(WorldRegionData region, string userId, IReadOnlyCollection<WorldRegionData> regions,
            int? bestFreeHeroLevel = null, DateTime? nowUtc = null)
        {
            if (!IsWildClaim(region)) return null;
            // The cleanser's first claim (ClickUp 18) comes before the other brakes: it is nobody else's to try for yet.
            if (nowUtc.HasValue && FirstClaimer(region, nowUtc.Value) is { } first && first != userId)
                return FirstClaimTaken(region, nowUtc.Value);
            if (!Borders(region, userId, regions)) return NotBordering;
            bool bases = WorldRuleSets.IsBases(region);
            // A bases realm doesn't brake on land left unguarded (Mike, 2026-12-21): see the class summary.
            var unruly = bases ? null : FirstUnruly(userId, regions);
            if (unruly != null)
                return $"{Name(unruly)} has no steward. Station a hero of level {LevelFor(unruly.Tier)} at its keep before you claim more wild land.";
            if (bestFreeHeroLevel.HasValue && WouldNeedSteward(region, userId, regions) && bestFreeHeroLevel.Value < LevelFor(region.Tier))
                return bases
                    ? $"This land needs a steward: a company that guards nothing, with a hero of level {LevelFor(region.Tier)}. You have none."
                    : $"This land needs a steward: a hero of level {LevelFor(region.Tier)}, free to stand at its keep. You have none.";
            return null;
        }

        /// <summary>
        /// The steward a garrison gives the region: its highest hero at <see cref="LevelFor"/> or above, or null.
        /// <paramref name="levelOf"/> reads a hero's level.
        /// </summary>
        public static string ChooseSteward(WorldRegionData region, IEnumerable<string> garrison, Func<string, int> levelOf)
        {
            if (region == null || garrison == null || levelOf == null) return null;
            int needed = LevelFor(region.Tier);
            return garrison.Where(id => !string.IsNullOrEmpty(id))
                .Select(id => (Id: id, Level: levelOf(id)))
                .Where(h => h.Level >= needed)
                .OrderByDescending(h => h.Level).ThenBy(h => h.Id, StringComparer.Ordinal)
                .Select(h => h.Id)
                .FirstOrDefault();
        }

        private static string Name(WorldRegionData region)
        {
            string name = region == null ? null : Naming.RegionName(region);
            return string.IsNullOrEmpty(name) ? "One of your regions" : name;
        }
    }
}
