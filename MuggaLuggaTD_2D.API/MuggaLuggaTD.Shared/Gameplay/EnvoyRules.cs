using System;
using System.Collections.Generic;
using System.Linq;
using Enums;
using Items.Models;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// The Deep Envoy (design earth-kingdom §4, queue earth-kingdom #2): the quest that opens the Earth Kingdom. Once the
    /// Guided Path is done and a hero has reached <see cref="HeroLevel"/> (Mike, 2026-12-06), a letter from "a stone-folk
    /// envoy, come up from below" puts a <see cref="QuestKind.Seek"/> quest in the log: reach her in a region at least
    /// <see cref="MinHexes"/> hexes from the capital, and talk to her with a company at rest there. The hand-in writes the
    /// unlock. Nothing here is stored: the region is picked from the realm's world each time, so a new season's map picks
    /// again (the quest is wiped with the season; the unlock is kept).
    /// </summary>
    public static class EnvoyRules
    {
        /// <summary>The calling the Envoy stands under: not one of <see cref="QuestRules.Callings"/>, so never rolled on a board.</summary>
        public const string Calling = "Envoy";

        /// <summary>A hero must reach this level before she writes (Mike, 2026-12-06, Q3). <i>(tune)</i></summary>
        public const int HeroLevel = 10;

        /// <summary>How far from the capital she waits, at least (a 127-region map is about 6 rings across). <i>(tune)</i></summary>
        public const int MinHexes = 5;

        /// <summary>The chest her hand-in pays, beside the unlock. <i>(tune)</i></summary>
        public const ItemRarityTypes ChestTier = ItemRarityTypes.Magic;

        /// <summary>Whether she writes now: the Path done and a hero at <see cref="HeroLevel"/>.</summary>
        public static bool Due(bool pathDone, int topHeroLevel) => pathDone && topHeroLevel >= HeroLevel;

        /// <summary>Her giver id in a region: "r40:npc-envoy". A wandering giver's (<see cref="QuestRules.IsNpcGiver"/>), so she stands where they stand.</summary>
        public static string GiverId(string regionId) => $"{regionId}:npc-envoy";

        /// <summary>Whether a giver id is the Envoy's.</summary>
        public static bool IsEnvoy(string giverId) => giverId != null && giverId.EndsWith(":npc-envoy", StringComparison.Ordinal);

        /// <summary>The Seek quest's id for a world: one per player and world, so a second letter never adds a second quest.</summary>
        public static string QuestId(OtherWorld world) => $"envoy.{OtherWorldRules.Key(world)}";

        /// <summary>
        /// Where she waits: a region that is not a capital, on the nearest ring at least <see cref="MinHexes"/> from the
        /// player's capital (farther only when that ring has none), picked from the realm, the player and the world seed.
        /// Null when there is no capital or no such region.
        /// </summary>
        public static WorldRegionData PickRegion(IReadOnlyList<WorldRegionData> regions, string userId, string realmId, int worldSeed)
        {
            if (regions == null || regions.Count == 0 || string.IsNullOrEmpty(userId)) return null;
            var capital = regions.FirstOrDefault(r => r.IsCapital && r.IsOwnedByPlayer(userId));
            if (capital == null) return null;

            var far = regions.Where(r => !r.IsCapital)
                .Select(r => (Region: r, Hexes: HexCoord.Distance(r.Hex, capital.Hex)))
                .Where(p => p.Hexes >= MinHexes)
                .ToList();
            if (far.Count == 0) return null;
            int ring = far.Min(p => p.Hexes);
            var choices = far.Where(p => p.Hexes == ring).Select(p => p.Region).OrderBy(r => r.RegionId, StringComparer.Ordinal).ToList();
            var random = DeterministicRandom.ForSubject(Naming.Hash($"{realmId}|{userId}"), (ulong)(uint)worldSeed ^ 0x656e766f79UL);
            return choices[random.Next(choices.Count)];
        }

        /// <summary>The quest she gives, frozen when the letter comes: reach her in <paramref name="regionId"/>.</summary>
        public static QuestOffer Offer(OtherWorld world, string regionId, int level, long gold) => new QuestOffer
        {
            Id = QuestId(world),
            GiverId = GiverId(regionId),
            Calling = Calling,
            RegionId = regionId,
            Kind = QuestKind.Seek,
            Target = OtherWorldRules.Key(world),
            Count = 1,
            Level = Math.Max(1, level),
            ChestTier = ChestTier,
            Gold = Math.Max(0, gold),
        };

        /// <summary>
        /// Why the quest cannot be handed in now, or null: a company of the player's must be at rest in her region (on
        /// its board, not abroad, not on the road).
        /// </summary>
        public static string WhyNotHandIn(string regionName, bool companyAtRestThere) =>
            companyAtRestThere ? null : $"She waits in {regionName ?? "her region"}: bring a company there and let it rest, then talk to her.";
    }
}
