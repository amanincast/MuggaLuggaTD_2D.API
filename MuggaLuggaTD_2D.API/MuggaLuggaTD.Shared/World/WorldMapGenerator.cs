using System;
using System.Collections.Generic;
using System.Linq;

namespace MuggaLuggaTD.Shared.World
{
    /// <summary>
    /// Lays out a world of regions (design 7d): a hexagon of 127 hexes (radius 6), each with a biome, a tier
    /// and a seed, with the players spaced apart and the NPC factions holding ground between them.
    ///
    /// <para>Deterministic from the world seed, so the same world can be rebuilt rather than stored,
    /// and so the server can reconstruct what the client is looking at.</para>
    /// </summary>
    public static class WorldMapGenerator
    {
        /// <summary>
        /// A whole hexagon of radius 6 (Reclaiming 2b, row P2-11: "about 120", up from 78). A full ring keeps the map
        /// round; 78 was radius 4 plus part of ring 5, which left one side of the world shallower than the other.
        /// Stored worlds keep the size they were made with, so this reaches new worlds and new seasons only.
        /// </summary>
        public const int DefaultRegionCount = 127;

        /// <summary>
        /// Capitals are seated in this band of rings (3 to 5 of 6), leaving the centre neutral heartland and the
        /// wild land between seats wide enough to be worth cleansing (row P2-11: seat players further apart).
        /// </summary>
        public const int SettlementBandInner = 3;
        public const int SettlementBandOuter = 5;

        /// <summary>Whether a hex is in the band capitals are seated in, at generation or for a late joiner.</summary>
        public static bool InSettlementBand(HexCoord hex)
        {
            int distance = HexCoord.Distance(new HexCoord(0, 0), hex);
            return distance >= SettlementBandInner && distance <= SettlementBandOuter;
        }

        /// <summary>
        /// Builds a world. <paramref name="players"/> maps user id to display name; each gets a
        /// capital region, placed as far from the others as the map allows. <paramref name="ruleSet"/> is stamped on every
        /// region before anyone is seated, since a bases world's map is laid out differently (bases §3); the random stream
        /// is the same for both, so biomes, seeds and seats never depend on it.
        /// </summary>
        public static List<WorldRegionData> Generate(int worldSeed, IReadOnlyList<PlayerSeat> players, int regionCount = DefaultRegionCount,
            int ruleSet = WorldRuleSets.Today)
        {
            ruleSet = WorldRuleSets.Read(ruleSet);
            if (regionCount < 1) regionCount = 1;

            var hexes = HexCoord.Spiral(regionCount);
            var random = DeterministicRandom.ForSubject((ulong)(uint)worldSeed, 0x0DD1E5);

            var regions = new List<WorldRegionData>(hexes.Count);
            for (int i = 0; i < hexes.Count; i++)
            {
                var hex = hexes[i];
                int distance = HexCoord.Distance(new HexCoord(0, 0), hex);

                regions.Add(new WorldRegionData
                {
                    RegionId = "r" + i,
                    Hex = hex,
                    // Each region's seed is derived from the world's and its own position, so one
                    // region's interior never shifts because another was added or removed.
                    Seed = (int)(uint)DeterministicRandom.ForSubject((ulong)(uint)worldSeed, HexKey(hex)).NextUInt64(),
                    Biome = BiomeFor(hex, distance, ref random),
                    Tier = ruleSet == WorldRuleSets.Bases ? BasesTierFor(distance) : TierFor(distance),
                    RuleSet = ruleSet,
                    Ownership = LocationOwnership.Neutral,
                    Faction = FactionId.None,
                    Entrenchment = 0,
                    Resolve = 100
                });
            }

            SeatPlayers(regions, players, ref random);
            SoftenAroundCapitals(regions);
            SeatFactions(regions, ref random, CastFor(worldSeed, regions), worldSeed);

            return regions;
        }

        /// <summary>
        /// The world's cast of three (Factions 2 §3.1), drawn from its seed and its hard country. The same for the regions
        /// <see cref="Generate"/> returns as for the ones it seated, since seating changes no biome or tier; the server
        /// records it in the world (<c>"Factions"</c>).
        /// </summary>
        public static IReadOnlyList<FactionId> CastFor(int worldSeed, IReadOnlyList<WorldRegionData> regions)
            => FactionCatalog.DrawCast(worldSeed, regions);

        /// <summary>Every faction of the cast holds at least this much land when the world begins (spec §3.2).</summary>
        public const int MinimumFactionRegions = 3;

        /// <summary>
        /// And at most this much (the realm at 127, spec §8, row S-1). Half the hard country of a 127-region map is 30-45
        /// regions, two and a half times what the cast held on the 78-region map, and a faction's strength grows with
        /// its land while a player's hold does not. A banner rolled past the cap stays wild, for players to cleanse.
        /// </summary>
        public const int MaximumFactionRegions = 6;

        /// <summary>A player to seat in the world.</summary>
        public class PlayerSeat
        {
            public string UserId;
            public string DisplayName;

            public PlayerSeat() { }

            public PlayerSeat(string userId, string displayName)
            {
                UserId = userId;
                DisplayName = displayName;
            }
        }

        private static ulong HexKey(HexCoord hex)
        {
            // Two signed ints folded into one key, offset so negatives stay distinct.
            unchecked
            {
                ulong q = (ulong)(uint)(hex.Q + 1000);
                ulong r = (ulong)(uint)(hex.R + 1000);
                return (q << 32) | r;
            }
        }

        /// <summary>
        /// The map gets harder outward from the centre, so a player always has somewhere gentler
        /// behind them and somewhere worth taking ahead. Over radius 6: the heart (7 regions) is tier 1, rings 2-3
        /// (30) tier 2, rings 4-5 (54) tier 3, and the rim (36) tier 4.
        /// </summary>
        private static int TierFor(int distanceFromCentre)
        {
            if (distanceFromCentre <= 1) return 1;
            if (distanceFromCentre <= 3) return 2;
            if (distanceFromCentre <= 5) return 3;
            return 4;
        }

        /// <summary>
        /// A bases world turns the map inside out (bases §3): the hard land is the uninhabitable middle, tier 4 at its heart and
        /// 3 round it; the seats' band is gentle, 1 in its own middle ring and 2 at its edges; the rim, the factions' land, is 3.
        /// </summary>
        private static int BasesTierFor(int distanceFromCentre)
        {
            if (distanceFromCentre <= 1) return 4;
            if (distanceFromCentre <= WorldRuleSets.UninhabitableRing) return 3;
            if (distanceFromCentre == SettlementBandInner || distanceFromCentre == SettlementBandOuter) return 2;
            if (distanceFromCentre < SettlementBandOuter) return 1;
            return 3;
        }

        private static BiomeType BiomeFor(HexCoord hex, int distance, ref DeterministicRandom random)
        {
            // The heart of the map is gentle grassland; the rim is volcanic, highland and desert. In
            // between, weight the roll by distance so biomes form bands rather than confetti.
            // Indexed by BiomeType's value, so a new biome is appended here in its enum order.
            if (distance == 0) return BiomeType.Grassland;

            int[] weights =
            {
                Math.Max(0, 60 - (distance * 12)), // Grassland
                30,                                // Forest
                10 + (distance * 4),               // Lakeland
                Math.Max(0, (distance - 1) * 10),  // Highland
                Math.Max(0, (distance - 2) * 12),  // Volcanic
                10 + (distance * 3),               // Swamp
                Math.Max(0, (distance - 1) * 8)    // Desert — away from the start
            };

            return (BiomeType)random.NextWeighted(weights);
        }

        /// <summary>
        /// Gives each player a capital, choosing the seat furthest from every seat already taken.
        /// Greedy rather than optimal, which is enough to keep neighbours from starting on top of
        /// one another and is stable for a given world seed.
        ///
        /// <para>Seats are drawn from a band partway out from the centre rather than from the whole
        /// map, so every player begins in comparable country. Seating the first player at the centre
        /// would hand them a uniquely sheltered position no later player could be given, and the
        /// centre is better left as neutral heartland everyone borders.</para>
        /// </summary>
        private static void SeatPlayers(List<WorldRegionData> regions, IReadOnlyList<PlayerSeat> players, ref DeterministicRandom random)
        {
            if (players == null || players.Count == 0) return;

            var band = new List<WorldRegionData>();
            foreach (var region in regions)
                if (InSettlementBand(region.Hex))
                    band.Add(region);

            // Nothing in the band (a tiny world) — fall back to the whole map rather than seating
            // nobody.
            if (band.Count == 0) band.AddRange(regions);

            var taken = new List<HexCoord>();

            for (int i = 0; i < players.Count; i++)
            {
                var player = players[i];
                if (player == null || string.IsNullOrEmpty(player.UserId)) continue;

                WorldRegionData best = null;
                int bestScore = -1;

                if (taken.Count == 0)
                {
                    // The first seat has nothing to be far from, so it is drawn from the band.
                    best = band[random.Next(band.Count)];
                }
                else
                {
                    foreach (var region in band)
                    {
                        if (region.Ownership != LocationOwnership.Neutral) continue;

                        int score = NearestDistance(region.Hex, taken);
                        if (score <= bestScore) continue;

                        bestScore = score;
                        best = region;
                    }
                }

                if (best == null || best.Ownership != LocationOwnership.Neutral)
                    return; // Band is full: more players than the world can seat apart.

                best.Ownership = LocationOwnership.Player;
                best.OwnerUserId = player.UserId;
                best.OwnerDisplayName = player.DisplayName;
                best.Faction = FactionId.Player;
                best.IsCapital = true;
                // A seat starts fortified enough to survive the first days of a world.
                best.Entrenchment = 2;
                best.Tier = 1;
                best.Biome = BiomeType.Grassland;

                taken.Add(best.Hex);
            }
        }

        /// <summary>The hardest tier a region touching a capital may be.</summary>
        public const int CapitalNeighbourMaxTier = 2;

        /// <summary>
        /// A capital's neighbours are at most tier 2 (Mike's first solo playthrough, 2026-10-05: a
        /// seat on the outer edge of the band bordered tier-3 country and warband banners, so a
        /// level-1 company had one gentle region and then a cliff). Factions are kept off them too
        /// (<see cref="SeatFactions"/>).
        /// </summary>
        private static void SoftenAroundCapitals(List<WorldRegionData> regions)
        {
            foreach (var region in regions)
                // The middle stays as hard as it is: nobody lives there, so it is no seat's first step (bases §3).
                if (!region.IsCapital && region.Tier > CapitalNeighbourMaxTier && WorldRuleSets.IsInhabitable(region) &&
                    BordersCapital(region, regions))
                    region.Tier = CapitalNeighbourMaxTier;
        }

        private static bool BordersCapital(WorldRegionData region, List<WorldRegionData> regions)
        {
            foreach (var other in regions)
                if (other.IsCapital && HexCoord.Distance(other.Hex, region.Hex) == 1)
                    return true;
            return false;
        }

        private static int NearestDistance(HexCoord hex, List<HexCoord> others)
        {
            int nearest = int.MaxValue;
            for (int i = 0; i < others.Count; i++)
            {
                int d = HexCoord.Distance(hex, others[i]);
                if (d < nearest) nearest = d;
            }

            return nearest;
        }

        /// <summary>
        /// Hands the outer ring's harder regions to the world's cast (Factions 2 §3.2). Roughly half the eligible ground
        /// (neutral, tier 3 and up, not on a seat's doorstep) gets a banner, rolled from the world's stream exactly as
        /// before the cast existed, so the same regions are bannered with the same entrenchment. Who holds each:
        /// <list type="number">
        /// <item>a cast faction whose home the biome is (nearest to its own land when several);</item>
        /// <item>otherwise the cast faction whose land is nearest, so blocs form;</item>
        /// <item>then every faction is brought up to <see cref="MinimumFactionRegions"/> from the nearest unbannered
        /// eligible land (its home biomes first), rolled from the cast's own stream so nothing else moves.</item>
        /// </list>
        /// </summary>
        private static void SeatFactions(List<WorldRegionData> regions, ref DeterministicRandom random,
            IReadOnlyList<FactionId> cast, int worldSeed)
        {
            cast = FactionCatalog.CastOrDefault(cast);
            var eligible = new List<WorldRegionData>();
            var bannered = new List<WorldRegionData>();
            foreach (var region in regions)
            {
                if (region.Ownership != LocationOwnership.Neutral) continue;
                if (region.Tier < 3) continue;
                if (!WorldRuleSets.IsInhabitable(region)) continue; // the middle is nobody's, a faction's neither (bases §3)
                if (BordersCapital(region, regions)) continue; // no banner on a seat's doorstep
                eligible.Add(region);

                // Roughly half the dangerous ground has a banner over it; the rest is wild.
                if (!random.Chance(5000)) continue;
                region.Entrenchment = random.Next(1, 4);
                bannered.Add(region);
            }

            var held = cast.ToDictionary(f => f, _ => new List<HexCoord>());
            int Nearest(FactionId f, HexCoord hex) => held[f].Count == 0 ? int.MaxValue : NearestDistance(hex, held[f]);
            FactionId Pick(IEnumerable<FactionId> candidates, HexCoord hex) =>
                candidates.OrderBy(f => Nearest(f, hex)).ThenBy(f => IndexIn(cast, f)).First();

            // Home biomes first, in spiral order, so each faction's first land is in its own country. A faction at
            // MaximumFactionRegions takes no more; a banner nobody under the cap can take is struck (the land stays wild).
            bool Room(FactionId f) => held[f].Count < MaximumFactionRegions;
            foreach (var region in bannered)
            {
                var homes = cast.Where(f => FactionCatalog.Of(f)?.HomeBiomes.Contains(region.Biome) == true && Room(f)).ToList();
                if (homes.Count == 0) continue;
                Seat(region, Pick(homes, region.Hex), held);
            }
            foreach (var region in bannered.Where(r => r.Faction == FactionId.None))
            {
                var anyone = cast.Where(f => held[f].Count > 0 && Room(f)).ToList();
                if (anyone.Count == 0 && cast.Any(f => held[f].Count == 0)) anyone = cast.Where(f => held[f].Count == 0).Take(1).ToList();
                if (anyone.Count == 0) { region.Entrenchment = 0; continue; }
                Seat(region, Pick(anyone, region.Hex), held);
            }

            // Every faction of the cast holds some land from the start.
            var extra = DeterministicRandom.ForSubject((ulong)(uint)worldSeed, Naming.Hash("faction-seats"));
            foreach (var faction in cast)
            {
                var info = FactionCatalog.Of(faction);
                while (held[faction].Count < MinimumFactionRegions)
                {
                    var next = eligible
                        .Where(r => r.Faction == FactionId.None)
                        .OrderBy(r => held[faction].Count == 0 ? (info?.HomeBiomes.Contains(r.Biome) == true ? 0 : 1) : 0)
                        .ThenBy(r => Nearest(faction, r.Hex))
                        .ThenBy(r => r.RegionId, StringComparer.Ordinal)
                        .FirstOrDefault();
                    if (next == null) break;
                    next.Entrenchment = extra.Next(1, 4);
                    Seat(next, faction, held);
                }
            }
        }

        private static void Seat(WorldRegionData region, FactionId faction, Dictionary<FactionId, List<HexCoord>> held)
        {
            region.Ownership = LocationOwnership.Enemy;
            region.Faction = faction;
            region.OwnerDisplayName = FactionCatalog.TitleOf(faction);
            region.Resolve = 100;
            held[faction].Add(region.Hex);
        }

        private static int IndexIn(IReadOnlyList<FactionId> cast, FactionId faction)
        {
            for (int i = 0; i < cast.Count; i++) if (cast[i] == faction) return i;
            return int.MaxValue;
        }
    }
}
