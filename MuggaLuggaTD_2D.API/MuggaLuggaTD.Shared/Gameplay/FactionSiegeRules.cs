using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>How a faction's siege ended at muster close.</summary>
    public struct FactionSiegeResult
    {
        /// <summary>True when the region fell to the faction.</summary>
        public bool Fell;

        /// <summary>True when the defender had raised the hold past the faction's gate: no roll was made.</summary>
        public bool BelowGate;

        public int D20Roll;
        public int Total;
    }

    /// <summary>
    /// A faction's siege (<c>docs/design/npc-factions.md</c> §5, phase 3; Mike, 2026-10-06).
    ///
    /// <para>It mirrors a player's siege: only on land whose resolve is worn to
    /// <see cref="SiegeRules.DeclareResolveThreshold"/> or below, only with a march (<see
    /// cref="FactionStrengthRules.SiegeShare"/> of its strength) that clears the gate, and with an
    /// <see cref="MusterHours"/> muster the defender sees coming. Nobody fights the assault,
    /// so the server <b>settles it at muster close</b>: the frozen march against the frozen hold.
    /// A hold the defender has raised past the gate turns it away outright; otherwise it goes to
    /// <see cref="PassivePvPResolver"/>, the dice every passive contest uses.</para>
    ///
    /// <para><b>Break the siege</b> is the defender's active answer: once during the muster they may
    /// sally out and fight the besieging army, sized from its march (<see cref="SortieEncounter"/>).
    /// Win and the siege is broken; lose and it goes ahead.</para>
    /// </summary>
    public static class FactionSiegeRules
    {
        /// <summary>
        /// A faction's (and the Riftborn's) muster. Longer than a player's (<see cref="SiegeRules.MusterHours"/>):
        /// a player's siege is fought by two people who are both playing, a faction's falls on a player who may be
        /// asleep, and the muster is their whole chance to break it (Mike, 2026-10-15, kept as before).
        /// </summary>
        public const int MusterHours = 8;

        /// <summary>How long a faction waits before besieging a region that turned it away.</summary>
        public const int RedeclareCooldownHours = 24;

        /// <summary>A faction declares no siege this close to the season's end: more than its muster.</summary>
        public const int SeasonCutoffHours = 24;

        public static TimeSpan Muster => TimeSpan.FromHours(MusterHours);
        public static TimeSpan RedeclareCooldown => TimeSpan.FromHours(RedeclareCooldownHours);

        /// <summary>Whether too little of the season remains for a faction's siege to muster and settle.</summary>
        public static bool SeasonIsClosing(DateTime utcNow, DateTime seasonEndsAt) =>
            seasonEndsAt - utcNow < TimeSpan.FromHours(SeasonCutoffHours);

        // --- Against a player's base (bases B11b): no resolve wears the land down there, so what holds a faction back is how often it may come. ---

        /// <summary>A player is besieged by factions once in this long at most, whichever faction it is (Mike, 2026-12-19: fine for starters) *(tune)*.</summary>
        public static readonly TimeSpan OncePerPlayerIn = TimeSpan.FromHours(24);

        /// <summary>The site id the holder's own fight is begun at: "faction-siege:{region}".</summary>
        public const string Prefix = "faction-siege:";

        public static string SiteIdOf(string regionId) => Prefix + regionId;
        public static bool IsSiteId(string siteId) => RegionIdOf(siteId) != null;

        /// <summary>The region such a site id names, or null when it is not one.</summary>
        public static string RegionIdOf(string siteId) =>
            siteId != null && siteId.Length > Prefix.Length && siteId.StartsWith(Prefix, StringComparison.Ordinal) ? siteId.Substring(Prefix.Length) : null;

        /// <summary>
        /// Why this player can't go to fight the army at their walls now, in words for them, or null. The server also asks for a company of theirs at
        /// rest in the region.
        /// </summary>
        /// <param name="musterEndsAt">When the siege there is judged, or null when there is none.</param>
        /// <param name="heldUntil">When the hold of the fight they began ends or ended, or null.</param>
        public static string WhyNotAtTheWalls(WorldRegionData region, string userId, DateTime? musterEndsAt, DateTime? heldUntil, DateTime now)
        {
            if (region == null || !WorldRuleSets.IsBases(region) || string.IsNullOrEmpty(userId) || !region.IsOwnedByPlayer(userId))
                return "Only its holder can fight for a land.";
            if (musterEndsAt == null) return "No army stands at these walls.";
            if (heldUntil is DateTime held) return new WallsFight(held.Ticks, false).JustBegun(now) ? null : "You have fought this army once already.";
            // Due: the server is about to settle it, and a begin now would put it off.
            return musterEndsAt <= now ? "It is at the walls already." : null;
        }

        /// <summary>A band of an army at the walls *(tune)*: this many, and this many bands besides one for each captain.</summary>
        public const int BandSize = 8, BandsBesideCaptains = 3;

        /// <summary>The army as it comes to the walls: its captains lead the last bands. At the level a horde's chieftain would have there.</summary>
        public static List<UprisingRules.Band> Bands(WorldRegionData region, double march)
        {
            int captains = CaptainsOf(march), level = UprisingRules.LevelOf(region);
            return Enumerable.Range(0, BandsBesideCaptains + captains).Select(i => new UprisingRules.Band
            {
                Size = BandSize, Level = i < BandsBesideCaptains ? Math.Max(1, level - 1) : level, Chieftain = i >= BandsBesideCaptains
            }).ToList();
        }

        /// <summary>A siege that takes the region brings most of its march home.</summary>
        public const double WonSiegeLoss = 0.10;

        /// <summary>A siege that fails, at the walls or to a sortie, loses its whole march.</summary>
        public const double LostSiegeLoss = 1.0;

        /// <summary>The warband's captains, who fight a sortie as elites: one per this much march.</summary>
        public const double MarchPerCaptain = 2000;

        public const int MinimumCaptains = 1;
        public const int MaximumCaptains = 4;

        /// <summary>What a siege marches with: a share of the faction's strength.</summary>
        public static double SiegeMarch(double strength) => Math.Max(0, strength) * FactionStrengthRules.SiegeShare;

        /// <summary>The strength a siege costs: a tenth of the march if the region falls, all of it if not.</summary>
        public static double SiegeCost(double march, bool fell) => Math.Max(0, march) * (fell ? WonSiegeLoss : LostSiegeLoss);

        /// <summary>
        /// Whether a faction may besiege this bordering region: a player's land that is not their seat,
        /// or another faction's (phase 4), not under truce, and worn to the resolve gate. In a bases realm nothing wears it: land a horde holds or
        /// gathers against is left alone instead.
        /// </summary>
        public static bool IsBesiegeable(FactionId faction, WorldRegionData region, DateTime utcNow)
        {
            if (region == null || FactionStrengthRules.Holds(faction, region)) return false;
            bool player = region.Ownership == LocationOwnership.Player && !string.IsNullOrEmpty(region.OwnerUserId);
            bool rival = FactionStrengthRules.IsFaction(region.Faction) && string.IsNullOrEmpty(region.OwnerUserId);
            if (!player && !rival) return false;
            if (region.IsCapital) return false;
            if (SiegeRules.IsUnderTruce(region, utcNow)) return false;
            if (WorldRuleSets.IsBases(region)) return !HordeRules.IsOverrun(region) && region.Gathering == null;
            return region.Resolve <= SiegeRules.DeclareResolveThreshold;
        }

        /// <summary>
        /// Picks among targets whose gate the march clears, weighted toward the easiest, from a roll
        /// in [0, 1). Null when it clears none. <see cref="FactionRaidTarget.March"/> is the siege march.
        /// </summary>
        public static FactionRaidTarget? PickSiegeTarget(IReadOnlyList<FactionRaidTarget> candidates, double roll)
        {
            if (candidates == null) return null;
            double total = 0;
            var clear = new List<FactionRaidTarget>();
            foreach (var c in candidates)
            {
                if (!RegionHoldCalculator.ClearsGate(c.March, c.Hold)) continue;
                clear.Add(c);
                total += Math.Min(10, c.Ease);
            }
            if (clear.Count == 0) return null;

            double at = Math.Max(0, Math.Min(0.999999, roll)) * total;
            foreach (var c in clear)
            {
                double w = Math.Min(10, c.Ease);
                if (at < w) return c;
                at -= w;
            }
            return clear[clear.Count - 1];
        }

        /// <summary>
        /// The siege's assault at muster close, with the server's d20. A hold raised past the gate
        /// turns the army away without a roll: that is what mustering is for.
        /// </summary>
        public static FactionSiegeResult Settle(double march, long frozenHold, int d20Roll)
        {
            if (!RegionHoldCalculator.ClearsGate(march, frozenHold))
                return new FactionSiegeResult { Fell = false, BelowGate = true };

            var fight = PassivePvPResolver.Resolve((float)march, frozenHold, d20Roll);
            return new FactionSiegeResult { Fell = fight.AttackerWins, D20Roll = fight.D20Roll, Total = fight.Total };
        }

        /// <summary>The warband's captains in a sortie, by its march.</summary>
        public static int CaptainsOf(double march)
        {
            int captains = (int)Math.Round(Math.Max(0, march) / MarchPerCaptain, MidpointRounding.AwayFromZero);
            return Math.Max(MinimumCaptains, Math.Min(MaximumCaptains, captains));
        }

        /// <summary>
        /// The sortie: the defender's party marching out against the besiegers. It is a siege assault
        /// turned round (<see cref="SiegeAssaultRules.EncounterFor"/>): the faction's march stands
        /// where a hold would, so a party that is small beside the warband faces the full eight waves
        /// at its own level, and one that outclasses it walks over it.
        /// </summary>
        public static SiegeEncounter SortieEncounter(double sortiePower, double march, int armySize)
        {
            long asHold = (long)Math.Round(Math.Max(1, march), MidpointRounding.AwayFromZero);
            return SiegeAssaultRules.EncounterFor(sortiePower, asHold, armySize, CaptainsOf(march));
        }
    }
}
