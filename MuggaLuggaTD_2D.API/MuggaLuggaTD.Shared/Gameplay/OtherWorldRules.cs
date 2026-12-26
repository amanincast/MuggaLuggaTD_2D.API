using System;
using System.Collections.Generic;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD.Shared.Gameplay
{
    /// <summary>
    /// A land beyond the realm's map, opened per player (design earth-kingdom §2, Unity repo). Numbered for storage;
    /// append, never renumber. Earth is the first; Fire, Water, Air... may follow, each a game style of its own.
    /// </summary>
    public enum OtherWorld
    {
        Earth = 0,

        /// <summary>The Riftborn's home (design riftborn-world, Unity repo), behind a gate the whole realm opens.</summary>
        Riftborn = 1,

        /// <summary>The land of the dead (design underworld, Unity repo), behind the grave gates that open once the Sovereign has fallen.</summary>
        Underworld = 2,

        /// <summary>One field in a sea of ash, held against waves without end (design furnace, Unity repo). Shut until the server's Furnace:Open is on.</summary>
        Furnace = 3,
    }

    /// <summary>What a player does in an other world. Each world has one.</summary>
    public enum OtherWorldStyle
    {
        /// <summary>An endless descent, leg by leg, checkpoint to checkpoint (the Earth Kingdom's mine, §5).</summary>
        Delve = 0,

        /// <summary>Roads of regions walked in from the rim, each player's own progress (<see cref="RiftbornWorldRules"/>).</summary>
        Road = 1,

        /// <summary>One way down, the same for everyone in the realm, each player's own progress on it (<see cref="UnderworldRules"/>).</summary>
        Descent = 2,

        /// <summary>One ward to hold for as long as you can, with what you build round it (<see cref="FurnaceRules"/>).</summary>
        Defense = 3,
    }

    /// <summary>One other world as both sides describe it.</summary>
    public sealed class OtherWorldInfo
    {
        public OtherWorld World { get; }

        /// <summary>Its key in storage and on the wire: "earth". A company abroad carries it (<c>PlayerParty.WorldId</c>).</summary>
        public string Key { get; }

        /// <summary>"The Earth Kingdom".</summary>
        public string Name { get; }

        /// <summary>The element it belongs to.</summary>
        public Enums.AffinityTypes Affinity { get; }

        public OtherWorldStyle Style { get; }

        /// <summary>
        /// The ground its fights stand on until it has a look of its own: the arena builder and the page turn read a
        /// region's biome, and a fight in another world has no region.
        /// </summary>
        public BiomeType Biome { get; }

        /// <summary>A line on what it is, for the dossier: "An endless delve toward the core of the world."</summary>
        public string Line { get; }

        /// <summary>
        /// Whether a player's way in is a record of its own that the server keeps (the Earth Kingdom's, from the Envoy). Not the
        /// Riftborn's: theirs is worked out from the season's rifts and the player's trial, and is never written down.
        /// </summary>
        public bool KeepsUnlock { get; }

        /// <summary>The level every hero needs to be sent there or to fight there; 0 for a land that asks none.</summary>
        public int LeastLevel { get; }

        /// <summary>Who turns the ones below it away, for the refusal: "THE DEAD".</summary>
        public string Keepers { get; }

        public OtherWorldInfo(OtherWorld world, string key, string name, Enums.AffinityTypes affinity, OtherWorldStyle style,
            BiomeType biome, string line, bool keepsUnlock = true, int leastLevel = 0, string keepers = null)
        {
            LeastLevel = leastLevel;
            Keepers = keepers;
            KeepsUnlock = keepsUnlock;
            World = world;
            Key = key;
            Name = name;
            Affinity = affinity;
            Style = style;
            Biome = biome;
            Line = line;
        }
    }

    /// <summary>
    /// Other Worlds: the frame every land beyond the map reuses (design earth-kingdom §2-§3, Unity repo). It knows
    /// nothing about mines.
    ///
    /// <para><b>An other world has its own identity, never a pretend region.</b> Its id is <c>world:earth</c>, and a place
    /// inside it is <c>world:earth:{n}</c>, so <see cref="SiteSpec.RegionIdOf"/> of a place is the world's id. Every caller
    /// that turns a site into a region asks <see cref="TryParse"/> first.</para>
    ///
    /// <para><b>Getting there</b> (Mike, 2026-12-06): a company at rest in its player's capital region steps through a
    /// portal, at once; RECALL brings it back to the capital, at once. A company abroad stands on no hex: it cannot be
    /// ambushed, raided, garrisoned or marched, and its heroes fight nowhere at home.</para>
    ///
    /// <para><b>Who may go</b> differs by world (<see cref="OtherWorldInfo.KeepsUnlock"/>). On the server one function answers
    /// for all of them, <c>OtherWorldService.IsOpenAsync</c>.</para>
    /// </summary>
    public static class OtherWorldRules
    {
        /// <summary>The prefix of a world id and of every place inside one.</summary>
        public const string Prefix = "world:";

        private static readonly OtherWorldInfo[] Worlds =
        {
            new OtherWorldInfo(OtherWorld.Earth, "earth", "The Earth Kingdom", Enums.AffinityTypes.Earth, OtherWorldStyle.Delve,
                BiomeType.Highland, "An endless delve toward the heart of the world."),
            // Its name is a working one.
            new OtherWorldInfo(OtherWorld.Riftborn, "riftborn", "The Riftborn's World", Enums.AffinityTypes.Dark, OtherWorldStyle.Road,
                BiomeType.Volcanic, "Six roads to one centre, and everything on them hostile.", keepsUnlock: false),
            new OtherWorldInfo(OtherWorld.Underworld, "underworld", "The Underworld", Enums.AffinityTypes.Dark, OtherWorldStyle.Descent,
                BiomeType.Swamp, "One road down through six lands of the dead, to the throne at the end of it.", keepsUnlock: false,
                leastLevel: UnderworldRules.LeastLevel, keepers: "THE DEAD"),
            new OtherWorldInfo(OtherWorld.Furnace, "furnace", "The Furnace", Enums.AffinityTypes.Fire, OtherWorldStyle.Defense,
                BiomeType.Volcanic, "One ward in a sea of ash. Hold the line for as long as you can."),
        };

        /// <summary>Every other world a player can be shown or sent to, in order.</summary>
        public static IReadOnlyList<OtherWorldInfo> All => Worlds;

        public static OtherWorldInfo Info(OtherWorld world)
        {
            foreach (var info in Worlds)
                if (info.World == world) return info;
            throw new ArgumentOutOfRangeException(nameof(world), world, "No such other world.");
        }

        /// <summary>The world's storage key: "earth".</summary>
        public static string Key(OtherWorld world) => Info(world).Key;

        /// <summary>The world's id: "world:earth".</summary>
        public static string Id(OtherWorld world) => Prefix + Key(world);

        /// <summary>A place inside the world: "world:earth:3". Its region id (<see cref="SiteSpec.RegionIdOf"/>) is the world's id.</summary>
        public static string SiteId(OtherWorld world, int place) => Id(world) + ":" + place;

        /// <summary>Whether <paramref name="id"/> is a world id or a place inside one (known or not).</summary>
        public static bool IsOtherWorld(string id) =>
            !string.IsNullOrEmpty(id) && id.StartsWith(Prefix, StringComparison.Ordinal);

        /// <summary>The world a world id ("world:earth") or a place in it ("world:earth:3") belongs to.</summary>
        public static bool TryParse(string id, out OtherWorld world)
        {
            world = default;
            if (!IsOtherWorld(id)) return false;
            string rest = id.Substring(Prefix.Length);
            int colon = rest.IndexOf(':');
            return TryParseKey(colon < 0 ? rest : rest.Substring(0, colon), out world);
        }

        /// <summary>The world a key ("earth") names.</summary>
        public static bool TryParseKey(string key, out OtherWorld world)
        {
            world = default;
            if (string.IsNullOrEmpty(key)) return false;
            foreach (var info in Worlds)
            {
                if (!string.Equals(info.Key, key, StringComparison.Ordinal)) continue;
                world = info.World;
                return true;
            }
            return false;
        }

        /// <summary>The place number in "world:earth:3" (3), or null for the world itself or another id.</summary>
        public static int? PlaceOf(string siteId)
        {
            if (!TryParse(siteId, out _)) return null;
            int colon = siteId.LastIndexOf(':');
            if (colon < Prefix.Length) return null;
            return int.TryParse(siteId.Substring(colon + 1), out int place) ? place : (int?)null;
        }

        /// <summary>
        /// Why a company may not step through the portal now, or null if it may. The server refuses with these words and
        /// the dossier greys the company with them, so both sides say the same thing.
        /// </summary>
        /// <param name="unlocked">Whether this player has opened the world.</param>
        /// <param name="inCapitalRegion">Whether the company stands in its player's capital region.</param>
        /// <param name="tooLow">Why its heroes are too low for the world (<see cref="WhyTooLow"/>), or null.</param>
        public static string WhyNotSend(string companyName, bool unlocked, CompanyState state, bool autoMode, bool hasCaravan,
            int members, bool inCapitalRegion, string worldName, string tooLow = null)
        {
            if (!unlocked) return $"The way into {worldName} is sealed.";
            if (state == CompanyState.Abroad) return $"{companyName} is already beyond the map.";
            if (autoMode) return $"{companyName} is in auto mode. Take it out of auto mode first.";
            if (state != CompanyState.Idle) return $"{companyName} is away. Bring it to rest first.";
            if (hasCaravan) return $"{companyName} has a caravan in its care.";
            if (members == 0) return $"{companyName} has nobody in it to send.";
            if (!inCapitalRegion) return $"The portal opens in your capital. Bring {companyName} home first.";
            return tooLow;
        }

        /// <summary>
        /// Why one of these heroes is too low for the world, or null: "MARA IS LEVEL 23 · THE DEAD TAKE NO ONE UNDER 25". Asked at the
        /// send, at every fight's begin and of a friend who helps, so nobody is carried in below it.
        /// </summary>
        public static string WhyTooLow(OtherWorldInfo world, IEnumerable<(string Name, long Level)> heroes)
        {
            if (world == null || world.LeastLevel <= 0 || heroes == null) return null;
            foreach (var (name, level) in heroes)
                if (level < world.LeastLevel)
                    return $"{(name ?? "").ToUpperInvariant()} IS LEVEL {level} · {world.Keepers} TAKE NO ONE UNDER {world.LeastLevel}";
            return null;
        }
    }
}
