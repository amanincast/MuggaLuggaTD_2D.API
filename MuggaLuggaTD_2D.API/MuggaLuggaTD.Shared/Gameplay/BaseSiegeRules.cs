using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// A siege between players in a bases realm (bases B10a, docs/design/bases.md §6 and §8, Unity repo): begun from land that touches
    /// theirs, paid for, and fought at once against what stands there, frozen as it began. The Keep falls and it is won; the attackers fall,
    /// leave or run out of time and it is held. The owner is not in the fight. Every other realm keeps <see cref="SiegeRules"/>.
    ///
    /// <para>Pure: every answer that goes by time takes "now". The numbers are first ones, to tune.</para>
    /// </summary>
    public static class BaseSiegeRules
    {
        /// <summary>How long the attackers have, and how long the server waits to hear how it went.</summary>
        public static readonly TimeSpan Fight = TimeSpan.FromMinutes(15), Hold = TimeSpan.FromMinutes(17);

        /// <summary>A begin sent again this soon is the same one, its answer lost. Later it is a second try, and there is none.</summary>
        public static readonly TimeSpan SameBegin = TimeSpan.FromSeconds(60);

        /// <summary>A hero who besieged, won or lost, besieges no more for this long.</summary>
        public static readonly TimeSpan HeroRest = TimeSpan.FromHours(4);

        /// <summary>Land that held is left alone this long; granted once in <see cref="ShieldEvery"/>.</summary>
        public static readonly TimeSpan Shield = TimeSpan.FromHours(4), ShieldEvery = TimeSpan.FromHours(12);

        /// <summary>An owner who is away loses one region to a siege in this long, at most.</summary>
        public static readonly TimeSpan OneRegionIn = TimeSpan.FromHours(8);

        /// <summary>Nothing is believed broken sooner than this.</summary>
        public static readonly TimeSpan NothingBreaksBefore = TimeSpan.FromSeconds(30);

        /// <summary>The gold a siege costs for each tier of the land.</summary>
        public const int GoldPerTier = 250;

        // ------------------------------------------------ may it begin

        /// <summary>
        /// What the land's defence is worth, in party power: its guarding company, what is built there with its soldiers and its holder's
        /// strength study, the land's own, its Keep, supply and steward. What a horde is weighed against too.
        /// </summary>
        /// <param name="guardPower">The guarding company's power, which only the server knows of another player's.</param>
        public static long Strength(WorldRegionData region, IReadOnlyCollection<WorldRegionData> regions, double guardPower, DateTime at) =>
            HordeReturnRules.Hold(region, regions, guardPower, at);

        /// <summary>
        /// Why this player can't besiege this land now, whoever they send, in words for them; null when they can. What only the server's
        /// tables know (a siege there already, the one region in 8 hours) it adds itself.
        /// </summary>
        /// <param name="shieldUntil">When the land's shield ends (<see cref="Shield"/>), or null.</param>
        public static string WhyNotLand(WorldRegionData region, string userId, IReadOnlyCollection<WorldRegionData> regions, DateTime? shieldUntil,
            DateTime now, DateTime seasonEndsAt)
        {
            if (region == null || !WorldRuleSets.IsBases(region)) return "There are no such sieges in this realm.";
            if (!FactionBaseRules.Stands(region) && (region.Ownership != LocationOwnership.Player || string.IsNullOrEmpty(region.OwnerUserId)))
                return HordeRules.IsOverrun(region) ? "The horde holds this land." : "Only land another player or a faction holds can be besieged.";
            if (string.IsNullOrEmpty(userId) || region.IsOwnedByPlayer(userId)) return "This land is yours already.";
            if (region.IsCapital) return "A player's seat cannot be besieged.";
            if (HordeRules.IsOverrun(region)) return "The horde holds this land.";
            // Until it is settled the horde may still be given the land, and the siege would be paid for only to be called off.
            if (UprisingRules.IsHeld(region, now) || UprisingRules.AwaitsWord(region, now) || UprisingRules.WasLeft(region, now))
                return "A horde is at its walls.";
            if (SiegeRules.IsUnderTruce(region, now)) return $"This land has just changed hands. It can be besieged in {InWords(SiegeRules.TruceEndsAt(region).Value - now)}.";
            if (shieldUntil > now) return $"This land has just held against a siege. It can be besieged in {InWords(shieldUntil.Value - now)}.";
            if (SiegeRules.SeasonIsClosing(now, seasonEndsAt)) return "The season is about to end: no more sieges.";
            if (StartsFrom(region, userId, regions).Count == 0) return "A siege starts from your border. Take land that touches this first.";
            return null;
        }

        /// <summary>The attacker's regions a siege of this land can start from: those that touch it, unless the horde has them.</summary>
        public static List<WorldRegionData> StartsFrom(WorldRegionData region, string userId, IEnumerable<WorldRegionData> regions) =>
            (regions ?? Enumerable.Empty<WorldRegionData>())
            .Where(r => r != null && region != null && r.IsOwnedByPlayer(userId) && HexCoord.Distance(r.Hex, region.Hex) == 1 && !HordeRules.IsOverrun(r))
            .ToList();

        /// <summary>Why this power is too little for land of this strength, or null when it is enough.</summary>
        public static string WhyTooWeak(double power, long strength) =>
            RegionHoldCalculator.ClearsGate(power, strength) ? null
                : $"Your company is too weak: {Math.Floor(power):N0} power, and it takes {RegionHoldCalculator.SiegeGate(strength):N0}.";

        /// <summary>The side of the land the attackers come in on, from the region they set out from. They must touch.</summary>
        public static RegionSide SideOf(WorldRegionData land, WorldRegionData from) => RegionRoadNetwork.SideOf(TravelRules.DirectionTo(land, from));

        /// <summary>"3 h 20 min", rounded up, at least a minute.</summary>
        public static string InWords(TimeSpan left)
        {
            int minutes = Math.Max(1, (int)Math.Ceiling(left.TotalMinutes));
            int hours = minutes / 60, rest = minutes % 60;
            return hours == 0 ? $"{rest} min" : rest == 0 ? $"{hours} h" : $"{hours} h {rest} min";
        }

        // ------------------------------------------------ what it costs

        /// <summary>The gold a siege costs.</summary>
        public static int GoldFor(int tier) => GoldPerTier * Math.Max(1, tier);

        /// <summary>
        /// An army's supplies for each tier of the land: timber for engines, ore for arms, stone for shot. A first siege of a simple tier-1
        /// base is to be met around a player's sixth hour, on one free worker of each trade at 12 an hour (Mike, 2026-12-21). No grain: a
        /// guard that has any eats about 13 an hour hunting (live, Detriot Wallabies), so grain never builds up and a siege that wanted it
        /// would stop the hunts. No hides: nothing in a bases realm makes many.
        /// </summary>
        public static readonly IReadOnlyList<(string Good, int PerTier)> Supplies = new[]
        {
            (ResourceNodeRules.Timber, 40),
            (ResourceNodeRules.Ore, 30),
            (ResourceNodeRules.Stone, 20)
        };

        /// <summary>What each level of the land's Keep above I adds to its supplies.</summary>
        public const double SuppliesPerKeepLevel = 0.25;

        /// <summary>
        /// The goods a siege costs: an army's supplies by the land's tier and its Keep (<see cref="Supplies"/>), each rounded up to a ten, and
        /// of each good never less than what its holder is given back for losing it (<see cref="BuildingRules.OwedForLoss"/>): with the gold on
        /// top, two friends who trade a region to and fro lose by it.
        /// </summary>
        public static Dictionary<string, int> GoodsFor(WorldRegionData land, IEnumerable<BuiltPiece> pieces)
        {
            int tier = Math.Max(1, land?.Tier ?? 1);
            double factor = tier * (1 + SuppliesPerKeepLevel * (FactionBaseRules.KeepLevelOf(land) - 1));
            var bill = Supplies.ToDictionary(s => s.Good, s => (int)(Math.Ceiling(s.PerTier * factor / 10.0) * 10));
            foreach (var owed in BuildingRules.OwedForLoss(pieces))
                bill[owed.Key] = Math.Max(bill.TryGetValue(owed.Key, out int had) ? had : 0, owed.Value);
            return bill;
        }

        // ------------------------------------------------ what is believed of it

        /// <summary>
        /// No win is believed sooner than this: 2 minutes, and one more for each 1,000 of strength past the first, 5 at most. A company weaker than the
        /// land takes longer by as much as it is weaker, 10 minutes at most.
        /// </summary>
        public static TimeSpan LeastWin(long strength, double power)
        {
            double minutes = Math.Min(5, 2 + Math.Max(0, (strength - 1000) / 1000.0));
            return TimeSpan.FromMinutes(Math.Min(10, minutes * Math.Max(1, strength / Math.Max(1, power))));
        }

        /// <summary>
        /// Which of the pieces the attackers say they broke are believed, in the order they fell. Only what stood as it began and fights: a
        /// farm or a hall isn't in the fight, so none is ever broken by it. Together at most the share of all that stood that a company of this
        /// power had the time for.
        /// </summary>
        /// <param name="stood">The pieces as they were frozen when it began, at <paramref name="began"/>.</param>
        public static List<int> Believed(IEnumerable<BuiltPiece> stood, IEnumerable<int> claimed, DateTime began, TimeSpan took, double power, long strength)
        {
            var believed = new List<int>();
            if (took < NothingBreaksBefore || power <= 0) return believed;
            var pieces = (stood ?? Enumerable.Empty<BuiltPiece>())
                .Where(p => p != null && !p.IsBroken && BuildingRules.Of(p.Kind)?.Fights == true)
                .GroupBy(p => p.Id).ToDictionary(g => g.Key, g => DefenceRules.PointsOf(g.First(), began));
            double left = pieces.Values.Sum() * Math.Min(1, power / Math.Max(1, strength)) * Math.Min(1, took.TotalSeconds / Fight.TotalSeconds);
            foreach (int id in claimed ?? Enumerable.Empty<int>())
            {
                if (!pieces.TryGetValue(id, out double points)) continue;
                pieces.Remove(id);   // named twice, it fell once
                // One too dear is passed over, not the end of it: the next may be a palisade.
                if (points > left + 0.0001) continue;
                left -= points;
                believed.Add(id);
            }
            return believed;
        }

        // ------------------------------------------------ what it pays, and its report (B10b)

        /// <summary>Taking land scores once in this long for the same two players, whichever of them attacked; so, apart from it, does holding (Mike, 2026-12-19).</summary>
        public static readonly TimeSpan PointsEvery = TimeSpan.FromHours(24);

        /// <summary>The season points a siege pays: its attacker for land taken, its holder for land held, if anything broke.</summary>
        /// <param name="paidLately">These two have been paid for the same thing within <see cref="PointsEvery"/>.</param>
        public static int PointsFor(bool won, int broken, bool paidLately) =>
            paidLately || (!won && broken == 0) ? 0 : (int)SeasonScoreRules.PointsFor(won ? SeasonDeed.SiegeWon : SeasonDeed.SiegeRepelled);

        /// <summary>How many towers and traps a report names, and the most it says one did.</summary>
        public const int BlowsTold = 5;
        private const long MostBlow = 100_000_000;

        public static bool IsTrap(BuildKind kind) => kind == BuildKind.FireTrap || kind == BuildKind.Spikes;
        private static bool Strikes(BuildKind kind) => IsTrap(kind) || kind == BuildKind.ArcherTower || kind == BuildKind.MageTower || kind == BuildKind.Ballista;

        /// <summary>The towers and traps that hurt the attackers most, worst first. It comes from their game, so only what stood counts, and nothing is paid by it.</summary>
        public static List<(int Id, long Damage)> WorstBlows(IEnumerable<BuiltPiece> stood, IEnumerable<(int Id, long Damage)> told)
        {
            var strikers = (stood ?? Enumerable.Empty<BuiltPiece>()).Where(p => p != null && Strikes(p.Kind)).Select(p => p.Id).ToHashSet();
            return (told ?? Enumerable.Empty<(int Id, long Damage)>()).Where(b => b.Damage > 0 && strikers.Contains(b.Id))
                .GroupBy(b => b.Id).Select(g => (Id: g.Key, Damage: Math.Min(MostBlow, g.Max(b => b.Damage))))
                .OrderByDescending(b => b.Damage).ThenBy(b => b.Id).Take(BlowsTold).ToList();
        }

        /// <summary>An attack given up sooner than this with nothing broken was no siege, and earns the land no shield: a friend could hand them out.</summary>
        public static readonly TimeSpan NoSiegeBefore = TimeSpan.FromMinutes(2);

        /// <summary>Whether land that held off a siege this long, losing this many pieces, is shielded for it.</summary>
        public static bool EarnsShield(TimeSpan took, int broken) => broken > 0 || took >= NoSiegeBefore;

        /// <summary>When the shield of land that held at <paramref name="heldAt"/> ends; null when it had one too lately.</summary>
        /// <param name="lastShieldUntil">When its last shield ended or ends, or null.</param>
        public static DateTime? ShieldUntil(DateTime heldAt, DateTime? lastShieldUntil) =>
            lastShieldUntil is DateTime last && last - Shield + ShieldEvery > heldAt ? (DateTime?)null : heldAt + Shield;
    }
}
