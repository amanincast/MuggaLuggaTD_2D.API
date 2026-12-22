using System;
using System.Collections.Generic;
using System.Linq;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// The Riftborn's home world (design riftborn-world, Unity repo): how hard each of its tiers is, and the Sovereign
    /// Beyond's clock, its roads (step 3a) and its gate (step 2). Only the gate is played: the rest is Combat Debug's so far.
    ///
    /// <list type="bullet">
    /// <item><b>Four tiers, V to VIII.</b> Level alone can't carry them (past 30 health and damage grow slowly), so each also
    /// stands at an empower level of its own (<see cref="RiftEmpowerRules"/>), given by the land instead of bought.</item>
    /// <item><b>Steps.</b> A freed region refills a step stronger, to <see cref="MaxStep"/>: one more empower level each. They pass
    /// a rift's most (<see cref="RiftEmpowerRules.MaxLevel"/>), so the factors here are this world's own and stop nowhere.</item>
    /// <item><b>The waves</b> are tier IV's: no table of the game's knows a tier above it (<see cref="WaveTier"/>).</item>
    /// </list>
    /// </summary>
    public static class RiftbornWorldRules
    {
        public const int LowestTier = 5, HighestTier = 8;

        /// <summary>The Sovereign's own tier, at the centre.</summary>
        public const int SovereignTier = HighestTier;

        /// <summary>The tier every table that stops at IV is asked for: waves, elites, drops, a boss's patterns.</summary>
        public const int WaveTier = RiftRules.HighestTier;

        /// <summary>How many steps stronger a region can come back. The Sovereign has none: it wakes stronger by a rule of its own.</summary>
        public const int MaxStep = 10;

        /// <summary>How hard one fight is.</summary>
        public readonly struct Strength
        {
            public Strength(int level, int empower, int modifiers, int signatures)
            {
                Level = level;
                Empower = empower;
                Modifiers = modifiers;
                Signatures = signatures;
            }

            /// <summary>The enemies' level.</summary>
            public int Level { get; }

            /// <summary>The empower level they stand at, the step's included.</summary>
            public int Empower { get; }

            /// <summary>How many rift modifiers the fight has.</summary>
            public int Modifiers { get; }

            /// <summary>How many signatures its lord takes turns with.</summary>
            public int Signatures { get; }

            public double HealthFactor => 1 + RiftEmpowerRules.HealthPerLevel * Empower;
            public double DamageFactor => 1 + RiftEmpowerRules.DamagePerLevel * Empower;
        }

        /// <summary>A tier's strength at a step (design §7). A tier outside V to VIII, or a step outside 0 to 10, takes the nearest.</summary>
        public static Strength StrengthOf(int tier, int step = 0)
        {
            int at = tier >= SovereignTier ? 0 : Math.Max(0, Math.Min(MaxStep, step));
            if (tier <= 5) return new Strength(30, 1 + at, 2, 1);
            if (tier == 6) return new Strength(33, 4 + at, 3, 2);
            if (tier == 7) return new Strength(36, 7 + at, 3, 2);
            return new Strength(40, 10, 2, 2);
        }

        /// <summary>The modifiers of one fight: the first of <paramref name="key"/>'s own shuffle, as a rift draws its own.</summary>
        public static List<RiftMutator> Modifiers(string key, int tier)
        {
            var pool = RiftRules.RiftRolledMutators.ToList();
            var random = DeterministicRandom.ForSubject(Naming.Hash((key ?? "").ToLowerInvariant()), Naming.Hash("riftborn-world-modifiers"));
            random.Shuffle(pool);
            return pool.Take(StrengthOf(tier).Modifiers).ToList();
        }

        // -----------------------------------------------------------------
        // The gate and its trial (design §4.2, §4.3). In code it is "the gate": Trial is the weekly one's word.
        // -----------------------------------------------------------------

        /// <summary>The trial's fights, a Great Rift's: the Breach, the Hollow, the Heart.</summary>
        public const int GatePlaces = RiftRules.HeartIndex + 1;

        private const int AllGatePlaces = (1 << GatePlaces) - 1;

        /// <summary>The gate fights' ids, "world:riftborn:1" to "3", in order.</summary>
        public static readonly IReadOnlyList<string> GateSiteIds =
            Enumerable.Range(1, GatePlaces).Select(n => OtherWorldRules.SiteId(OtherWorld.Riftborn, n)).ToArray();

        public static string GateSiteId(int place) => GateSiteIds[place];

        /// <summary>The place (0 to 2) a gate fight's id names. Only the exact form <see cref="GateSiteIds"/> has.</summary>
        public static bool TryParseGateSiteId(string siteId, out int place)
        {
            for (place = 0; place < GatePlaces; place++)
                if (string.Equals(siteId, GateSiteIds[place], StringComparison.Ordinal)) return true;
            place = 0;
            return false;
        }

        public static bool IsGateSite(string siteId) => TryParseGateSiteId(siteId, out _);

        /// <summary>What the trial is drawn from: everyone in a realm meets the same one that season.</summary>
        public static string GateKey(string realmId, int season) => $"riftborn-gate:{(realmId ?? "").ToLowerInvariant()}:{season}";

        /// <summary>The ground the trial is fought on.</summary>
        public static BiomeType GateLand(string key)
        {
            var random = DeterministicRandom.ForSubject(Naming.Hash(key ?? ""), Naming.Hash("riftborn-gate-land"));
            return Grounds[random.Next(Grounds.Length)];
        }

        /// <summary>Whose Riftborn pour through: never the ground's own.</summary>
        public static BiomeType GateDonor(string key) => RiftRules.DonorBiome(key, GateLand(key));

        public static List<RiftMutator> GateMutators(string key, int place) => RiftRules.Mutators(key, RiftKind.Great, place);

        /// <summary>As the weakest Great Rift's: 20, 25 and 25.</summary>
        public static int GateLevel(int place) => RiftRules.SiteLevel(RiftKind.Great, RiftRules.GreatLeastTier, place);

        public static int GateTier(int place) => RiftRules.SiteTier(RiftKind.Great, RiftRules.GreatLeastTier, place);

        /// <summary>Whether a place is won. <paramref name="won"/>: bit n is place n.</summary>
        public static bool GateIsWon(int won, int place) => (won & (1 << place)) != 0;

        /// <summary>Whether the trial is passed: every place won.</summary>
        public static bool GatePassed(int won) => (won & AllGatePlaces) == AllGatePlaces;

        /// <summary>The place to fight next, the first one not won; -1 once the trial is passed.</summary>
        public static int GateNext(int won)
        {
            for (int place = 0; place < GatePlaces; place++)
                if (!GateIsWon(won, place)) return place;
            return -1;
        }

        /// <summary>Why a place can't be fought now, or null. The company is asked about apart (<see cref="OtherWorldRules.WhyNotSend"/>).</summary>
        public static string WhyNotGate(bool realmSealedARift, int won, int place)
        {
            if (!realmSealedARift) return "The gate is shut until someone in the realm seals a Great Rift.";
            if (GateIsWon(won, place)) return "You have won that fight already this season.";
            if (place != GateNext(won)) return "The gate's fights are won in order: the Breach, then the Hollow, then the Heart.";
            return null;
        }

        // -----------------------------------------------------------------
        // The roads (design §5, §6.1)
        // -----------------------------------------------------------------

        /// <summary>Six roads of six regions, from the rim (1) in to the centre.</summary>
        public const int Roads = 6, RegionsPerRoad = 6;

        /// <summary>The lord's seat is a road region's first place; the rest are the Riftborn's held places.</summary>
        public const int SeatIndex = 0, HeldPlaces = 3, Places = HeldPlaces + 1;

        /// <summary>The kinds the held places are drawn from, no two alike in a region: open field, cave, ruin, gauntlet.</summary>
        private static readonly LocationType[] HeldKinds =
            { LocationType.Camp, LocationType.Dungeon, LocationType.Ruin, LocationType.Outpost };

        /// <summary>The ground a road region may have. A list of its own: a biome added to the game must not move these.</summary>
        private static readonly BiomeType[] Grounds =
        {
            BiomeType.Grassland, BiomeType.Forest, BiomeType.Highland, BiomeType.Lakeland, BiomeType.Swamp, BiomeType.Volcanic,
            BiomeType.Desert,
        };

        private static readonly string RegionPrefix = OtherWorldRules.Id(OtherWorld.Riftborn) + ":r";

        /// <summary>"world:riftborn:r2-5": the fifth region of road 2. Its places add ":n", so <see cref="SiteSpec.RegionIdOf"/> finds it.</summary>
        public static string RegionId(int road, int region)
        {
            if (road < 1 || road > Roads) throw new ArgumentOutOfRangeException(nameof(road));
            if (region < 1 || region > RegionsPerRoad) throw new ArgumentOutOfRangeException(nameof(region));
            return $"{RegionPrefix}{road}-{region}";
        }

        /// <summary>The road and region an id names, or false. Only the exact form <see cref="RegionId"/> writes.</summary>
        public static bool TryParseRegion(string regionId, out int road, out int region)
        {
            road = region = 0;
            int at = RegionPrefix.Length;
            if (regionId == null || regionId.Length != at + 3 || regionId[at + 1] != '-'
                || !regionId.StartsWith(RegionPrefix, StringComparison.Ordinal)) return false;
            int r = regionId[at] - '0', n = regionId[at + 2] - '0';
            if (r < 1 || r > Roads || n < 1 || n > RegionsPerRoad) return false;
            (road, region) = (r, n);
            return true;
        }

        public static bool IsRoadRegion(string regionId) => TryParseRegion(regionId, out _, out _);

        /// <summary>Whether a site id is a place in a road region ("world:riftborn:r2-5:0"). The gate's and the Sovereign's are not.</summary>
        public static bool IsRoadPlace(string siteId) => IsRoadRegion(SiteSpec.RegionIdOf(siteId));

        /// <summary>Whether a road region's place is its lord's seat.</summary>
        public static bool IsSeat(string siteId) => IsRoadPlace(siteId) && OtherWorldRules.PlaceOf(siteId) == SeatIndex;

        /// <summary>A road region's tier: V, V, VI, VI, VII, VII from the rim in.</summary>
        public static int TierOf(int region) => LowestTier + (Math.Max(1, Math.Min(RegionsPerRoad, region)) - 1) / 2;

        /// <summary>
        /// A road region as the world's own data, for whatever draws or walks one. Made from the realm, the season and where it
        /// lies, so every player on a road walks the same land. It is nobody's, and never stored or put in a realm's world.
        /// </summary>
        public static WorldRegionData RoadRegion(string realmId, int season, int road, int region)
        {
            string id = RegionId(road, region);
            var random = DeterministicRandom.ForSubject(Naming.Hash((realmId ?? "").ToLowerInvariant()),
                Naming.Hash($"riftborn-road:{season}:{road}:{region}"));
            return new WorldRegionData
            {
                RegionId = id,
                Seed = random.Next(int.MaxValue),
                Biome = Grounds[random.Next(Grounds.Length)],
                Tier = TierOf(region),
            };
        }

        /// <summary>What a road region's people and modifiers are drawn from: its seed, as its id is the same in every realm and season.</summary>
        public static string FightKey(WorldRegionData region) => "riftborn-road:" + region.Seed;

        /// <summary>The kinds of a region's held places, in the order of their indexes (1 to 3).</summary>
        internal static List<LocationType> KindsOf(ref DeterministicRandom random)
        {
            var kinds = HeldKinds.ToList();
            random.Shuffle(kinds);
            return kinds.Take(HeldPlaces).ToList();
        }

        /// <summary>
        /// Whether the Riftborn still hold a place. <paramref name="freed"/> is the region's record: bit n is set once place n
        /// is free.
        /// </summary>
        public static bool IsHeld(int freed, int index) => index >= 0 && index < Places && (freed & (1 << index)) == 0;

        /// <summary>How many of the region's places are free, the seat with them.</summary>
        public static int FreedCount(int freed)
        {
            int free = 0;
            for (int i = 0; i < Places; i++)
                if (!IsHeld(freed, i)) free++;
            return free;
        }

        /// <summary>How many places still stand before the lord's seat.</summary>
        public static int LeftBeforeSeat(int freed) => Places - FreedCount(freed) - (IsHeld(freed, SeatIndex) ? 1 : 0);

        /// <summary>The seat opens once every other place is free.</summary>
        public static bool SeatOpen(int freed) => LeftBeforeSeat(freed) == 0;

        // -----------------------------------------------------------------
        // A player's road (design §5, §6.1, §6.2; next-direction #19)
        // -----------------------------------------------------------------

        /// <summary>
        /// The road a player is given when they first step through: the one fewest players of the realm have this season, the
        /// lowest number on a tie. <paramref name="playersPerRoad"/>: how many have each road, road 1 first (shorter lists count 0).
        /// </summary>
        public static int GiveRoad(IReadOnlyList<int> playersPerRoad)
        {
            int best = 1, fewest = int.MaxValue;
            for (int road = 1; road <= Roads; road++)
            {
                int players = playersPerRoad != null && road - 1 < playersPerRoad.Count ? playersPerRoad[road - 1] : 0;
                if (players < fewest) (best, fewest) = (road, players);
            }
            return best;
        }

        /// <summary>
        /// Whether a region of the player's road is open to them: the first always, each next once the one before it was freed
        /// for the first time. <paramref name="firstFreed"/>: bit n-1 is set once region n's lord first fell.
        /// </summary>
        public static bool IsRegionOpen(int region, int firstFreed) =>
            region >= 1 && region <= RegionsPerRoad && (region == 1 || (firstFreed & (1 << (region - 2))) != 0);

        /// <summary>
        /// The furthest region of a road a player has reached (§5, where their banner stands on the star map): the highest open one.
        /// <paramref name="firstFreed"/> as for <see cref="IsRegionOpen"/>. Region 1 for a road just given.
        /// </summary>
        public static int ReachedRegion(int firstFreed)
        {
            int reached = 1;
            for (int region = 2; region <= RegionsPerRoad; region++)
                if (IsRegionOpen(region, firstFreed)) reached = region;
                else break;
            return reached;
        }

        /// <summary>
        /// Where a region stands on the star map (§5): the centre is (0, 0), road n runs straight out along hex direction n-1,
        /// region 1 at its tip (six hexes out) and region 6 beside the centre. Region 0 is the centre, whatever the road.
        /// </summary>
        public static HexCoord StarHex(int road, int region)
        {
            if (region <= 0) return new HexCoord(0, 0);
            if (road < 1 || road > Roads) throw new ArgumentOutOfRangeException(nameof(road));
            if (region > RegionsPerRoad) throw new ArgumentOutOfRangeException(nameof(region));
            var direction = HexCoord.Direction(road - 1);
            int distance = RegionsPerRoad + 1 - region;
            return new HexCoord(direction.Q * distance, direction.R * distance);
        }

        /// <summary>How many held places a region has in a season this long (§6.1): three, two under 20 days, one under 10.</summary>
        public static int HeldPlacesIn(int seasonLengthDays) => seasonLengthDays < 10 ? 1 : seasonLengthDays < 20 ? 2 : HeldPlaces;

        /// <summary>
        /// What a region is freed of when it is (re)filled: in a short season the last held places stand free from the start, so
        /// the layout keeps its four places and the seat opens sooner.
        /// </summary>
        public static int StartFreed(int seasonLengthDays)
        {
            int freed = 0;
            for (int place = HeldPlacesIn(seasonLengthDays) + 1; place < Places; place++) freed |= 1 << place;
            return freed;
        }

        /// <summary>How long after its lord falls a freed region fills again (§6.2; Mike 2026-12-18: an hour, so players farming it always have something to do).</summary>
        public static readonly TimeSpan RefillAfter = TimeSpan.FromHours(1);

        /// <summary>When a freed region fills again, or null while its lord stands.</summary>
        public static DateTime? RefillsAt(DateTime? lordFellAt) => lordFellAt + RefillAfter;

        /// <summary>Whether a region whose lord fell at <paramref name="lordFellAt"/> has filled again by <paramref name="now"/>.</summary>
        public static bool RefillDue(DateTime? lordFellAt, DateTime now) => lordFellAt.HasValue && now >= lordFellAt.Value + RefillAfter;

        /// <summary>A refill comes back a step stronger, to <see cref="MaxStep"/>.</summary>
        public static int StepAfterRefill(int step) => Math.Min(MaxStep, Math.Max(0, step) + 1);

        /// <summary>A lost fight there drops the region a step, never below 0 (§6.2).</summary>
        public static int StepAfterLoss(int step) => Math.Max(0, Math.Min(MaxStep, step) - 1);

        /// <summary>The bits of one place's count of losses (§6.1): four places of four bits in one number.</summary>
        private const int LossBits = 4, MostLosses = (1 << LossBits) - 1;

        /// <summary>How many times a place was lost, while its region was never freed.</summary>
        public static int LossesAt(int losses, int place) =>
            place < 0 || place >= Places ? 0 : (losses >> (place * LossBits)) & MostLosses;

        /// <summary>One more loss at a place, counted to 15.</summary>
        public static int WithLoss(int losses, int place)
        {
            if (place < 0 || place >= Places) return losses;
            int now = Math.Min(MostLosses, LossesAt(losses, place) + 1);
            return (losses & ~(MostLosses << (place * LossBits))) | (now << (place * LossBits));
        }

        /// <summary>The warlord's rule for a player who is stuck (§6.1): a level lower a loss from the third, three at most.</summary>
        public const int MostEased = 3, EaseFromLoss = 3;

        /// <summary>How many levels lower a place stands after this many losses there. Only until its region is first freed.</summary>
        public static int EasedLevels(int lossesHere) => Math.Max(0, Math.Min(MostEased, lossesHere - (EaseFromLoss - 1)));

        /// <summary>The level a road place is fought at: its tier's at the region's step, eased for a player who is stuck.</summary>
        public static int RoadLevel(int tier, int step, int eased) => Math.Max(1, StrengthOf(tier, step).Level - Math.Max(0, eased));

        /// <summary>What a step and a tier add to a road fight's experience, gold and materials (§8): 10% a tier above IV, 10% a step.</summary>
        public static double PayFactor(int tier, int step) =>
            1 + 0.10 * Math.Max(0, Math.Min(HighestTier, tier) - WaveTier) + 0.10 * Math.Max(0, Math.Min(MaxStep, step));

        public static long Paid(long amount, int tier, int step) => (long)Math.Round(amount * PayFactor(tier, step));

        // -----------------------------------------------------------------
        // What it pays beyond a fight's price (§8, step 4)
        // -----------------------------------------------------------------

        /// <summary>
        /// The lowest gear tier of every piece a road fight drops (§8): the region's tier (V 5, VI 6, VII 7), one higher from step 5
        /// and two from step 10, at most 9. The same difficulty pays the same in the deep delve (<see cref="DelveRules.LowestGearTier"/>).
        /// </summary>
        public static int LowestGearTier(int tier, int step) =>
            Math.Min(9, Math.Max(LowestTier, Math.Min(HighestTier, tier)) + Math.Max(0, Math.Min(MaxStep, step)) / 5);

        /// <summary>Season points for freeing a region for the first time (§8): 20 at V, 40 at VI, 60 at VII; 240 for a whole road.</summary>
        public static double FirstFreedPoints(int tier) => 20 * (Math.Max(LowestTier, Math.Min(HighestTier, tier)) - LowestTier + 1);

        /// <summary>The best piece of the chest a region's first freeing gives: Rare at V and VI, Legendary at VII. <i>(tune)</i></summary>
        public static Enums.ItemRarityTypes ChestRarity(int tier) =>
            tier >= 7 ? Enums.ItemRarityTypes.Legendary : Enums.ItemRarityTypes.Rare;

        /// <summary>The level the road's chests and the lords' pieces roll at: a level 30 fight's, as its pay (§8).</summary>
        public const int PrizeLevel = 30;

        /// <summary>The least rarity of a lord's influenced piece (§8): Magic at V, Rare at VI, Legendary at VII.</summary>
        public static Enums.ItemRarityTypes LordInfluenceRarity(int tier) =>
            tier >= 7 ? Enums.ItemRarityTypes.Legendary : tier == 6 ? Enums.ItemRarityTypes.Rare : Enums.ItemRarityTypes.Magic;

        /// <summary>The chance a lord leaves its influenced piece after the first win over a lord of its tier this season (§8).</summary>
        public const double LordInfluenceChance = 0.25;

        /// <summary>
        /// Whether this lord's fall is the player's first win over a lord of its tier this season, so its piece is certain: the
        /// first freeing of the tier's first region (1, 3 or 5). Regions open in order, a lord's first fall is its region's first
        /// freeing, and a refill only frees it again.
        /// </summary>
        public static bool FirstLordOfTier(int region, bool firstFreed) => firstFreed && region % 2 == 1;

        /// <summary>Whether a lord's fall leaves his piece: always for the first lord of a tier, else when <paramref name="roll"/> (0-1) falls under the chance.</summary>
        public static bool LordLeavesInfluence(int region, bool firstFreed, double roll) =>
            FirstLordOfTier(region, firstFreed) || roll < LordInfluenceChance;

        /// <summary>
        /// The piece a lord of road tier <paramref name="tier"/> leaves at <paramref name="step"/> (§8): his tier's influence, at level 30,
        /// the tier's rarity floor (with the delve's step-up chances) and the region's lowest gear tier. Null when no template fits.
        /// </summary>
        public static StateManagement.Models.ItemSaveData LordPiece(int tier, int step, IList<ItemTemplate> templates, Random random,
            RarityOdds odds = RarityOdds.Worlds) =>
            BossInfluenceRules.MakeWith(BossInfluenceRules.OfRiftbornTier(tier), PrizeLevel, templates,
                BossInfluenceRules.RollFrom(LordInfluenceRarity(tier), random, Enums.ItemRarityTypes.Riftforged, odds), random, LowestGearTier(tier, step));

        /// <summary>
        /// The fewest seconds a won road fight can have taken (§6.4): a level 30 party in Legendary gear took 8 to 9 minutes over
        /// a tier V region in step 1; the floor is half what was first set (Mike 2026-12-18). Faster claims are refused. <i>(tune)</i>
        /// </summary>
        public static double MinimumRoadSeconds(int tier) => tier >= 7 ? 120 : tier == 6 ? 105 : 90;

        /// <summary>Why a place of an open region can't be fought, or null.</summary>
        public static string WhyNotRoadPlace(bool regionOpen, int freed, int place)
        {
            if (!regionOpen) return "That land is not open to you yet: free the region before it on your road.";
            if (place < 0 || place >= Places) return "There is no such place.";
            if (!IsHeld(freed, place)) return "You freed that place already. The Riftborn come back when the region fills again.";
            if (place == SeatIndex && !SeatOpen(freed))
            {
                int left = LeftBeforeSeat(freed);
                return $"The lord's seat opens once the other places are free: {left} more to go.";
            }
            return null;
        }

        /// <summary>The place a road place id names (0 is the seat), with its road and region, or false.</summary>
        public static bool TryParseRoadPlace(string siteId, out int road, out int region, out int place)
        {
            place = -1;
            if (!TryParseRegion(SiteSpec.RegionIdOf(siteId), out road, out region) || !(OtherWorldRules.PlaceOf(siteId) is int n)
                || n < 0 || n >= Places || siteId != PlaceId(road, region, n))
            {
                road = region = 0;
                return false;
            }
            place = n;
            return true;
        }

        /// <summary>"world:riftborn:r2-5:0", the seat of road 2's fifth region.</summary>
        public static string PlaceId(int road, int region, int place) => $"{RegionId(road, region)}:{place}";

        // -----------------------------------------------------------------
        // The Sovereign Beyond (design §9.2)
        // -----------------------------------------------------------------

        /// <summary>What gets through to it of everything that hurts it.</summary>
        public const double SovereignTakes = 0.5;

        /// <summary>
        /// The pulses: from <see cref="PulsesFrom"/> seconds into the fight, every <see cref="PulseEvery"/>, each standing hero
        /// loses this share of their full health, and as much again more every <see cref="PulseGrowsEvery"/>. Nothing avoids
        /// them, so every party falls in the end.
        /// </summary>
        public const double PulsesFrom = 60, PulseEvery = 4, PulseGrowsEvery = 20, PulseShare = 0.04;

        /// <summary>How many pulses have come by <paramref name="seconds"/> into the fight.</summary>
        public static int PulsesBy(double seconds) =>
            seconds < PulsesFrom ? 0 : 1 + (int)Math.Floor((seconds - PulsesFrom) / PulseEvery);

        /// <summary>What pulse number <paramref name="pulse"/> (from 1) takes, as a share of a hero's full health; at most all of it.</summary>
        public static double PulseTakes(int pulse)
        {
            if (pulse < 1) return 0;
            double after = (pulse - 1) * PulseEvery;
            return Math.Min(1, PulseShare * (1 + Math.Floor(after / PulseGrowsEvery)));
        }
    }
}
