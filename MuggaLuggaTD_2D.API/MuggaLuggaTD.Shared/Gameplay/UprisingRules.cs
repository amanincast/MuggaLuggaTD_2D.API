using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// Uprisings (bases B8b, docs/design/bases.md §4.4, Unity repo). In a bases realm unrest gathers the horde in place of a missing steward;
    /// the gathering itself is <see cref="HordeReturnRules"/>, as everywhere. Here is what only a bases realm has: the holder may fight it
    /// at their own walls, once, and a horde that wins breaks what stands.
    /// </summary>
    public static class UprisingRules
    {
        /// <summary>Below this much unrest a gathering horde scatters.</summary>
        public const double ScattersBelow = TroubleRules.Full / 2;

        /// <summary>The site id the holder's own fight is begun at: "uprising:{region}".</summary>
        public const string Prefix = "uprising:";

        /// <summary>How long a begun fight holds the horde, once.</summary>
        public static readonly TimeSpan Hold = GuardRules.PlayerHolds;

        /// <summary>A begin sent again this soon is the same one (its answer was lost, the fight failed to load). Later it would be a second try.</summary>
        public static readonly TimeSpan SameBegin = TimeSpan.FromSeconds(60);

        /// <summary>The share of what stands that a horde which wins breaks, rounded up *(tune)*.</summary>
        public const double SackShare = 0.5;

        /// <summary>A warband comes to the walls this many times as many as it walks the roads *(tune)*, and never more than <see cref="MostEnemies"/> in all.</summary>
        public const int BandsPerWarband = 2, MostEnemies = 60;

        public static string SiteIdOf(string regionId) => Prefix + regionId;
        public static bool IsSiteId(string siteId) => RegionIdOf(siteId) != null;

        /// <summary>The region an uprising's site id names, or null when it is not one.</summary>
        public static string RegionIdOf(string siteId) =>
            siteId != null && siteId.Length > Prefix.Length && siteId.StartsWith(Prefix, StringComparison.Ordinal) ? siteId.Substring(Prefix.Length) : null;

        /// <summary>Whether the holder is fighting the horde at their walls then.</summary>
        public static bool IsHeld(WorldRegionData region, DateTime at) => region?.Gathering != null && at.Ticks < region.Gathering.MetUntilUtcTicks;

        /// <summary>How long after the hold the game still has to say that the fight was fought to its end.</summary>
        public static readonly TimeSpan WordWithin = TimeSpan.FromMinutes(3);

        /// <summary>The hold is over and nobody has said yet how the fight ended: nothing is settled there until <see cref="WordWithin"/> is up.</summary>
        public static bool AwaitsWord(WorldRegionData region, DateTime at) => Unsaid(region, at) && at.Ticks < region.Gathering.MetUntilUtcTicks + WordWithin.Ticks;

        /// <summary>Its holder left the fight without a word (Mike, 2026-12-19: that is a loss): the horde has won.</summary>
        public static bool WasLeft(WorldRegionData region, DateTime at) => Unsaid(region, at) && at.Ticks >= region.Gathering.MetUntilUtcTicks + WordWithin.Ticks;

        /// <summary>
        /// Whether its holder's game may be believed that the fight was neither won nor lost: near the end of the hold, or after it, its time was
        /// up; just after the begin it never loaded. In between it was left, whatever is said.
        /// </summary>
        public static bool CanHaveRunOut(WorldRegionData region, DateTime at)
        {
            long met = region?.Gathering?.MetUntilUtcTicks ?? 0;
            if (met == 0 || region.Gathering.FoughtOut || at.Ticks >= met + WordWithin.Ticks) return false;
            return at.Ticks >= met - LastMoments.Ticks || at.Ticks < met - Hold.Ticks + SameBegin.Ticks;
        }

        /// <summary>The game ends a fight a little before the server's hold does, so that a win still gets there; more for a slow begin or a clock that is off.</summary>
        public static readonly TimeSpan LastMoments = TimeSpan.FromMinutes(3);

        private static bool Unsaid(WorldRegionData region, DateTime at) =>
            region?.Gathering != null && region.Gathering.MetUntilUtcTicks > 0 && !region.Gathering.FoughtOut && !IsHeld(region, at);

        /// <summary>
        /// Why this player can't go to fight the horde now, in words for them, or null. The server also asks for a company of theirs at rest
        /// in the region.
        /// </summary>
        public static string WhyNot(WorldRegionData region, string userId, DateTime now, bool besieged = false)
        {
            if (region == null || !WorldRuleSets.IsBases(region) || string.IsNullOrEmpty(userId) || !region.IsOwnedByPlayer(userId))
                return "Only its holder can fight for a land.";
            var gathering = region.Gathering;
            if (gathering == null || HordeRules.IsOverrun(region)) return "No horde gathers here.";
            if (besieged) return "An army is at your walls already.";
            if (gathering.MetUntilUtcTicks > 0)
                return IsHeld(region, now) && now.Ticks < gathering.MetUntilUtcTicks - Hold.Ticks + SameBegin.Ticks ? null : "You have fought this horde once already.";
            // Due: the server is about to settle it, and a begin now would put it off.
            if (gathering.StrikesAtUtcTicks <= now.Ticks) return "It is at the walls already.";
            return null;
        }

        /// <summary>The holder goes to fight it: it is held from now. One held already keeps the hold it has.</summary>
        public static void Meet(HordeGathering gathering, DateTime now)
        {
            if (gathering.MetUntilUtcTicks == 0) gathering.MetUntilUtcTicks = (now + Hold).Ticks;
        }

        /// <summary>The share of the horde still standing, its broken warbands gone: what it strikes with, and what beating it pays.</summary>
        public static double ShareStanding(WorldRegionData region) =>
            region?.Gathering == null ? 0 : HordeReturnRules.StrengthOf(region) / HordeReturnRules.Strength(region.Tier);

        /// <summary>One band of the horde as it comes to the walls.</summary>
        public sealed class Band
        {
            public int Size, Level;
            /// <summary>The chieftain's: an elite leads it.</summary>
            public bool Chieftain;
        }

        /// <summary>The horde as it comes to the walls: a band for each warband still standing, the chieftain's last.</summary>
        public static List<Band> Bands(WorldRegionData region)
        {
            var packs = HordeReturnRules.StandingGatheringPacks(region)
                .OrderBy(p => HordeReturnRules.IsChieftain(p.Id)).ThenBy(p => p.Level).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();
            double fit = Math.Min(1, MostEnemies / (double)Math.Max(1, packs.Sum(p => p.Size * BandsPerWarband)));
            return packs.Select(p => new Band
            {
                Size = Math.Max(1, (int)(p.Size * BandsPerWarband * fit)), Level = p.Level, Chieftain = HordeReturnRules.IsChieftain(p.Id)
            }).ToList();
        }

        /// <summary>The level of the horde's fight: its chieftain's, for the pay and the drops.</summary>
        public static int LevelOf(WorldRegionData region) => HordeRules.WildBaseLevel(region?.Tier ?? 1) + HordeRules.GuardLevelsAbove;

        /// <summary>
        /// The horde has won: <see cref="SackShare"/> of everything whole, whatever it is, is broken on the pieces given at <paramref name="at"/>. Seeded by the
        /// realm, the land and the gathering, so it is the same however often it is worked out. Returns what broke.
        /// </summary>
        public static List<BuiltPiece> Sack(string realmId, WorldRegionData region, IEnumerable<BuiltPiece> pieces, DateTime at)
        {
            var whole = (pieces ?? Enumerable.Empty<BuiltPiece>()).Where(p => !p.IsBroken).OrderBy(p => p.Id).ToList();
            var dice = DeterministicRandom.ForSubject(Naming.Hash("uprising-sack:" + realmId),
                Naming.Hash(region.RegionId + ":" + region.Seed + ":" + (region.Gathering?.StartedAtUtcTicks ?? 0)));
            var broken = new List<BuiltPiece>();
            for (int left = (int)Math.Ceiling(whole.Count * SackShare); left > 0; left--)
            {
                int pick = dice.Next(whole.Count);
                whole[pick].BrokenAtUtcTicks = at.Ticks;
                broken.Add(whole[pick]);
                whole.RemoveAt(pick);
            }
            return broken;
        }

        /// <summary>"{heroes home}:{pieces broken}", a fallen land's letter. Older ones have the first number alone.</summary>
        public static string WriteFell(int home, int broken) => $"{home}:{broken}";

        public static (int Home, int Broken) ReadFell(string detail)
        {
            var parts = (detail ?? "").Split(':');
            int.TryParse(parts[0], out int home);
            int broken = 0;
            if (parts.Length > 1) int.TryParse(parts[1], out broken);
            return (home, broken);
        }
    }
}
