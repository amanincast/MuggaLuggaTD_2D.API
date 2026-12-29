using System;
using System.Collections.Generic;
using System.Linq;
using Enums;
using MuggaLuggaTD.Shared.World;
using StateManagement.Models;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>What a region of the Underworld adds to the gates. Each is taught in its own region; the last draws from them all.</summary>
    public enum GateRule
    {
        /// <summary>The fallen rise again, once, while a gate stands within sight of them.</summary>
        RiseAgain = 0,

        /// <summary>A black river cuts the field, crossed only at its fords.</summary>
        River = 1,

        /// <summary>Darkness: healing is halved away from the light of the braziers.</summary>
        Darkness = 2,

        /// <summary>Gates in pairs: one broken opens again unless its twin has fallen too.</summary>
        Mourning = 3,
    }

    /// <summary>
    /// The Underworld (design underworld §4, §6, §7, Unity repo): one road down through six regions of the dead, the same for everyone in
    /// a realm, each player's progress their own. A region has three places and a Great Gate, all fought at grave gates in the open. What
    /// it shares with any such road (what is free, refills, steps, the ease) is <see cref="PathRules"/>.
    /// </summary>
    public static class UnderworldRules
    {
        public const int Regions = 6;

        /// <summary>The Great Gate is a region's seat; the last region's is the Lord of Death's.</summary>
        public const int GreatGate = PathRules.SeatIndex, Places = PathRules.Places;

        /// <summary>The level every hero needs, to be sent and to fight.</summary>
        public const int LeastLevel = 25;

        /// <summary>The tier every table that stops at IV is asked for: waves, elites, drops, a boss's patterns.</summary>
        public const int WaveTier = RiftRules.HighestTier;

        /// <summary>One region's own numbers. <i>(tune)</i></summary>
        private readonly struct Region
        {
            public Region(string name, int level, int empower, double deathless, int gearTier, double points, BiomeType ground, params GateRule[] rules)
            {
                Name = name; Level = level; Empower = empower; Deathless = deathless; GearTier = gearTier; Points = points; Ground = ground; Rules = rules;
            }

            public readonly string Name;
            public readonly int Level, Empower, GearTier;
            public readonly double Deathless, Points;
            public readonly BiomeType Ground;
            public readonly GateRule[] Rules;
        }

        private static readonly Region[] All =
        {
            new Region("The Threshold Between Life and Death", 25, 0, 0.06, 5, 20, BiomeType.Grassland),
            new Region("The Valley of the Dead", 28, 4, 0.07, 5, 30, BiomeType.Highland, GateRule.RiseAgain),
            new Region("The River of the Forgotten", 31, 5, 0.08, 6, 40, BiomeType.Lakeland, GateRule.River),
            new Region("The Fields of Lost Hope", 34, 8, 0.09, 7, 50, BiomeType.Grassland, GateRule.Darkness),
            new Region("The Gates of Mourning", 38, 11, 0.10, 8, 60, BiomeType.Swamp, GateRule.Mourning),
            new Region("Death's Sanctuary", 42, 14, 0.11, 9, 100, BiomeType.Volcanic),
        };

        private static Region Of(int region) => All[Math.Max(1, Math.Min(Regions, region)) - 1];

        public static string NameOf(int region) => Of(region).Name;

        /// <summary>A region's strength at a step: its own, and an empower level a step.</summary>
        public static FightStrength StrengthOf(int region, int step = 0) => new FightStrength(Of(region).Level, Of(region).Empower + PathRules.Step(step), 0, 1);

        // -----------------------------------------------------------------
        // Ids
        // -----------------------------------------------------------------

        private static readonly string RegionPrefix = OtherWorldRules.Id(OtherWorld.Underworld) + ":r";

        /// <summary>What every place's id begins with, to find a player's runs here.</summary>
        public static string PlacePrefix => RegionPrefix;

        /// <summary>"world:underworld:r3". Its places add ":n", so <see cref="SiteSpec.RegionIdOf"/> finds it.</summary>
        public static string RegionId(int region)
        {
            if (region < 1 || region > Regions) throw new ArgumentOutOfRangeException(nameof(region));
            return RegionPrefix + region;
        }

        /// <summary>"world:underworld:r3:0", the third region's Great Gate.</summary>
        public static string PlaceId(int region, int place)
        {
            if (place < 0 || place >= Places) throw new ArgumentOutOfRangeException(nameof(place));
            return $"{RegionId(region)}:{place}";
        }

        /// <summary>The region an id names, or false. Only the exact form <see cref="RegionId"/> writes.</summary>
        public static bool TryParseRegion(string regionId, out int region)
        {
            for (region = 1; region <= Regions; region++)
                if (string.Equals(regionId, RegionId(region), StringComparison.Ordinal)) return true;
            region = 0;
            return false;
        }

        /// <summary>The place a site id names (0 is the Great Gate) and its region, or false. Only the exact form <see cref="PlaceId"/> writes.</summary>
        public static bool TryParsePlace(string siteId, out int region, out int place)
        {
            place = -1;
            if (!TryParseRegion(SiteSpec.RegionIdOf(siteId), out region)) return false;
            for (place = 0; place < Places; place++)
                if (string.Equals(siteId, PlaceId(region, place), StringComparison.Ordinal)) return true;
            region = 0;
            place = -1;
            return false;
        }

        public static bool IsPlace(string siteId) => TryParsePlace(siteId, out _, out _);

        /// <summary>Whether this is the Lord of Death's own place, behind the last Great Gate.</summary>
        public static bool IsLord(int region, int place) => region == Regions && place == GreatGate;

        // -----------------------------------------------------------------
        // The land and its fights
        // -----------------------------------------------------------------

        /// <summary>
        /// A region as the world's own data, for whatever draws or walks one. Made from the realm, the season and the region, so everyone
        /// in the realm walks the same land and next season's is new. It is nobody's, and never stored or put in a realm's world.
        /// </summary>
        public static WorldRegionData Land(string realmId, int season, int region)
        {
            string id = RegionId(region);
            var random = Drawn(realmId, $"underworld:{season}:{region}");
            return new WorldRegionData { RegionId = id, Seed = random.Next(int.MaxValue), Biome = Of(region).Ground, Tier = WaveTier };
        }

        private static DeterministicRandom Drawn(string realmId, string what) =>
            DeterministicRandom.ForSubject(Naming.Hash((realmId ?? "").ToLowerInvariant()), Naming.Hash(what));

        /// <summary>What a place's fight is drawn from: the land's seed and the place.</summary>
        public static string FightKey(WorldRegionData land, int place) => $"underworld:{land.Seed}:{place}";

        /// <summary>
        /// The rules a place's gates follow. Death's Sanctuary has two of the four in each place, drawn for the season, no two places alike.
        /// </summary>
        public static IReadOnlyList<GateRule> RulesOf(string realmId, int season, int region, int place)
        {
            if (region != Regions) return Of(region).Rules;
            var pairs = new List<GateRule[]>();
            for (var a = GateRule.RiseAgain; a <= GateRule.Mourning; a++)
                for (var b = a + 1; b <= GateRule.Mourning; b++) pairs.Add(new[] { a, b });
            var random = Drawn(realmId, $"underworld-sanctuary:{season}");
            random.Shuffle(pairs);
            return pairs[Math.Max(0, Math.Min(Places - 1, place))];
        }

        /// <summary>The most gates a field has room for.</summary>
        public const int MostGates = 4;

        /// <summary>
        /// The gates that stand in a place when its fight begins (§4.0): one and then two in the Threshold, three elsewhere, and four where
        /// they mourn each other, as those come in pairs. A Great Gate has two smaller ones before it; the Lord of Death sits behind four.
        /// </summary>
        public static int GatesIn(int region, int place, IReadOnlyList<GateRule> rules)
        {
            if (IsLord(region, place)) return MostGates;
            if (place == GreatGate) return 3;
            if (region <= 1) return place == 1 ? 1 : 2;
            return rules != null && rules.Contains(GateRule.Mourning) ? 4 : 3;
        }

        /// <summary>The kind of fight a place is: an open field, always. The Great Gate's ends on its Warden, as a portal's does on its boss.</summary>
        public static LocationType TypeOf(int place) => place == GreatGate ? LocationType.Portal : LocationType.Camp;

        /// <summary>The kinds of a region's held places, for the land's generator: nothing to draw.</summary>
        internal static List<LocationType> KindsOf(ref DeterministicRandom random) => Enumerable.Range(1, PathRules.HeldPlaces).Select(TypeOf).ToList();

        /// <summary>
        /// The fewest seconds a gate can take to break, and the Lord of Death's whole fight. Wins claimed sooner are refused: both stand well under the
        /// bench's fastest wins (29 s a gate; 227 s for him). <i>(tune)</i>
        /// </summary>
        public const double LeastGateSeconds = 20, LeastLordSeconds = 150;

        public static double LeastSeconds(int region, int place, int gates) =>
            IsLord(region, place) ? LeastLordSeconds : LeastGateSeconds * Math.Max(1, gates);

        /// <summary>The level a place is fought at, eased for a player who is stuck. Never the Lord of Death, whose fall counts for the realm.</summary>
        public static int FightLevel(int region, int place, int eased) =>
            Math.Max(1, StrengthOf(region).Level - (IsLord(region, place) ? 0 : Math.Max(0, eased)));

        /// <summary>The peoples the dead count as, for quests and boards.</summary>
        public static readonly IReadOnlyList<string> Peoples = new[] { "Zombie", "Skeleton" };

        /// <summary>
        /// The kills a gate fight may count for quests and boards. The dead have no number of their own, so it is held to an open field's
        /// of its tier: standing to farm them earns nothing.
        /// </summary>
        public static int MostKills(RunTuning tuning, int place) => RunRewardCalculator.PlannedEnemies(WaveTier, tuning, TypeOf(place));

        // -----------------------------------------------------------------
        // The way down
        // -----------------------------------------------------------------

        /// <summary>Bit n-1 for each region above the Lord of Death's.</summary>
        private const int AllAbove = (1 << (Regions - 1)) - 1;

        public static bool IsRegionOpen(int region, int firstFreed) => PathRules.IsRegionOpen(region, firstFreed, Regions);

        /// <summary>Why a place can't be fought, or null. <paramref name="firstFreed"/>: bit n-1 is set once region n was freed for the first time.</summary>
        public static string WhyNotPlace(int region, int place, int freed, int firstFreed)
        {
            if (place < 0 || place >= Places) return "There is no such place.";
            if (!IsRegionOpen(region, firstFreed)) return "That land is not open to you yet: break the Great Gate above it first.";
            if (IsLord(region, place) && (firstFreed & AllAbove) != AllAbove)
                return "The Lord of Death stands behind five Great Gates. Break them all first.";
            if (!PathRules.IsHeld(freed, place)) return "You shut those gates already. The dead come back when the graves open again.";
            if (place == GreatGate && PathRules.LeftBeforeSeat(freed) is int left && left > 0)
                return $"The Great Gate can be reached once the other places are shut: {left} more to go.";
            return null;
        }

        // -----------------------------------------------------------------
        // What it pays (§7)
        // -----------------------------------------------------------------

        /// <summary>
        /// What a gate fight pays in experience and gold over an ordinary open field of its level. An open field pays less than the mean of
        /// a road's kinds of place, and every fight here is one: this brings it to that mean, so a level takes the wins
        /// <see cref="CharacterProgression.WinsFor"/> says. More than that is Mike's to choose (underworld §3.3). <i>(tune)</i>
        /// </summary>
        public const double GatePay = 1.45;

        /// <summary>Experience or gold of an open field, as a gate fight at this step pays it.</summary>
        public static long Paid(long amount, int step) => (long)Math.Round(amount * GatePay * (1 + PathRules.StepPay(step)));

        /// <summary>Materials follow the step alone: how many fall is the plan's.</summary>
        public static int PaidMaterials(int amount, int step) => (int)Math.Round(amount * (1 + PathRules.StepPay(step)));

        /// <summary>The step from which a region's own rarity falls a little more often, and never more often than <see cref="MostDeathless"/>.</summary>
        public const int HighStep = TopRarityRules.HighStep;
        public const double MostDeathless = 0.11, HighStepAdds = 0.01;

        /// <summary>The chance of a Deathless piece a fight.</summary>
        public static double DeathlessChance(int region, int step) =>
            Math.Min(MostDeathless, Of(region).Deathless + (step >= HighStep ? HighStepAdds : 0));

        /// <summary>
        /// The one roll a fight has for a rarity above Legendary (0 to 1), or null for none: Deathless at its chance, Riftforged at twice it.
        /// </summary>
        public static ItemRarityTypes? TopRarity(int region, int step, double roll)
        {
            double deathless = DeathlessChance(region, step);
            return roll < deathless ? ItemRarityTypes.Deathless : roll < deathless * 3 ? ItemRarityTypes.Riftforged : (ItemRarityTypes?)null;
        }

        /// <summary>The lowest gear tier of every piece dropped here: 5, 5, 6, 7, 8 and 9, raised by a step as on the Riftborn's road.</summary>
        public static int LowestGearTier(int region, int step) => PathRules.LowestGearTier(Of(region).GearTier, step);

        /// <summary>Season points for a region's first freeing: 300 for all six.</summary>
        public static double FirstFreedPoints(int region) => Of(region).Points;

        /// <summary>The best piece of a first freeing's chest. The Lord of Death's is his own chest, once a season: a Deathless piece, for certain.</summary>
        public static ItemRarityTypes ChestRarity(int region) =>
            region >= Regions ? ItemRarityTypes.Deathless : region == Regions - 1 ? ItemRarityTypes.Riftforged : ItemRarityTypes.Legendary;

        /// <summary>The chance a Warden or the Lord of Death leaves its influenced piece after the first of its kind this season.</summary>
        public const double InfluenceChance = 0.25;

        /// <summary>
        /// Whether a Great Gate's keeper leaves its piece. Certain once a season for the Wardens, at the first of them to fall, and once for
        /// the Lord of Death. Regions open in order, so the first Warden is always the first region's.
        /// </summary>
        public static bool LeavesInfluence(int region, bool firstFreed, double roll) =>
            (firstFreed && (region == 1 || region == Regions)) || roll < InfluenceChance;

        /// <summary>The influence of a region's keeper: the Wardens share one, and the Lord of Death has his own.</summary>
        public static BossInfluence InfluenceOf(int region) =>
            BossInfluenceRules.Find(region == Regions ? BossInfluenceRules.SoulRing : BossInfluenceRules.RisenServant);

        /// <summary>
        /// The least rarity of a keeper's piece <i>(tune)</i>. It may climb from there, a Warden's to Riftforged and the Lord of Death's to Deathless.
        /// </summary>
        public static ItemRarityTypes InfluenceRarity(int region) => region <= 2 ? ItemRarityTypes.Rare : ItemRarityTypes.Legendary;

        /// <summary>The piece a region's keeper leaves, at its land's level and lowest gear tier. Null when no template fits.</summary>
        public static ItemSaveData KeeperPiece(int region, int step, IList<ItemTemplate> templates, Random random, RarityOdds odds = RarityOdds.Worlds) =>
            BossInfluenceRules.MakeWith(InfluenceOf(region), Of(region).Level, templates,
                BossInfluenceRules.RollFrom(InfluenceRarity(region), random,
                    region == Regions ? ItemRarityTypes.Deathless : ItemRarityTypes.Riftforged, odds),
                random, LowestGearTier(region, step));

        // -----------------------------------------------------------------
        // Which gate a drop falls from (§3.3)
        // -----------------------------------------------------------------

        /// <summary>
        /// The gate (from 0) a drop falls from. The plan is numbered by kills, as every fight's; here an even share of it falls as each gate
        /// breaks, the last of it from the last gate. It is only for show: a won fight pays the whole plan, whatever broke.
        /// </summary>
        public static int GateOf(int kill, int planned, int gates) =>
            gates <= 1 || planned <= 0 ? 0 : (int)((long)(Math.Max(1, Math.Min(planned, kill)) - 1) * gates / planned);

        /// <summary>A plan's drops by the gate they fall from, first gate first. A piece above Legendary always falls from the last (§3.3).</summary>
        public static List<List<RunDrop>> ByGate(IEnumerable<RunDrop> plan, int planned, int gates)
        {
            var shares = Enumerable.Range(0, Math.Max(1, gates)).Select(_ => new List<RunDrop>()).ToList();
            foreach (var drop in plan ?? Enumerable.Empty<RunDrop>())
                if (drop != null) shares[drop.Item?.Rarity >= ItemRarityTypes.Riftforged ? shares.Count - 1 : GateOf(drop.Kill, planned, gates)].Add(drop);
            return shares;
        }
    }
}
