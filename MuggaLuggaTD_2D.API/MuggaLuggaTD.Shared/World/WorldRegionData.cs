using System;
using System.Collections.Generic;

namespace MuggaLuggaTD.Shared.World
{
    /// <summary>
    /// A region of the world map: the thing a player owns and contests (design 7d).
    ///
    /// <para>The split that matters: <b>regions are owned; sites are cleared, claimed, garrisoned or
    /// repaired</b>. A siege takes a region. Running a dungeon or claiming a node changes a site
    /// inside one.</para>
    ///
    /// <para>What a region does <i>not</i> hold is its own contents. Sites come from
    /// <see cref="RegionGenerator"/> applied to <see cref="Seed"/>, so the world blob stores around
    /// eighty small rows instead of six hundred locations in a document that every garrison change
    /// rewrites. Only what diverges from the seed is stored, as overrides keyed by site id.</para>
    /// </summary>
    [Serializable]
    public class WorldRegionData
    {
        /// <summary>Stable identity, also the prefix of every site id inside it ("r12:3").</summary>
        public string RegionId;

        public HexCoord Hex;

        /// <summary>Drives the interior. Fixed at world generation and never changed afterwards.</summary>
        public int Seed;

        public BiomeType Biome;

        /// <summary>Tier drives how rich and how dangerous the interior is.</summary>
        public int Tier = 1;

        /// <summary>
        /// Which rules it is played by (<see cref="WorldRuleSets"/>); what is inside it depends on it. Set when the world is
        /// made and never changed in it; a new season's world takes the server's setting. Ask <see cref="WorldRuleSets.IsBases"/>.
        /// </summary>
        public int RuleSet = WorldRuleSets.Today;

        public LocationOwnership Ownership = LocationOwnership.Neutral;

        /// <summary>The API user id of the owning player. Empty for NPC factions and unclaimed land.</summary>
        public string OwnerUserId;

        /// <summary>Cached for labels, so the map can name a rival without fetching their profile.</summary>
        public string OwnerDisplayName;

        /// <summary>Which power holds it. <see cref="FactionId.Player"/> when a player does.</summary>
        public FactionId Faction = FactionId.None;

        /// <summary>True for the owner's seat of power — the region their supply lines run back to.</summary>
        public bool IsCapital;

        /// <summary>
        /// Fortification level, 0 to 5, shown as "ENTRENCH IV". Raised by fortifying with goods
        /// (<see cref="Gameplay.FortifyRules"/>). Multiplies hold — see <see cref="RegionHoldCalculator"/>.
        /// </summary>
        public int Entrenchment;

        /// <summary>
        /// What the holder's walls, towers, traps and soldiers add to its defence (<see cref="Gameplay.DefenceRules.Built"/>), written by the
        /// server from the region's buildings. 0 with none, and always under <see cref="WorldRuleSets.Today"/>. Without the holder's
        /// strength study: <see cref="Gameplay.DefenceRules.BuiltAt"/> is what defends the region.
        /// </summary>
        public int Built;

        /// <summary>The part of <see cref="Built"/> a strength study lifts, its towers and walls (bases B9c, <see cref="Gameplay.DefenceRules.Toughened"/>).</summary>
        public int Toughened;

        /// <summary>
        /// The works its holder founded (bases B6, <see cref="Gameplay.WorksRules"/>), written by the server from the region's
        /// buildings; null with none, and always under <see cref="WorldRuleSets.Today"/>. They are sites of their own
        /// (<see cref="RegionLayout.Works"/>), never among the land's.
        /// </summary>
        public System.Collections.Generic.List<Gameplay.FoundedWork> Works;

        /// <summary>
        /// Its halls (bases B9a, <see cref="Gameplay.HallRules"/>): barracks, storehouse, study, written by the server from the
        /// region's buildings beside <see cref="Works"/>; null with none. The kingdom-wide rules read them here, never the build rows.
        /// </summary>
        public System.Collections.Generic.List<Gameplay.HallStamp> Halls;

        /// <summary>
        /// Trouble in the region, on its way or settled (bases B3c, <see cref="Gameplay.TroubleRules"/>): in the world everyone sees.
        /// The server writes it when one comes or is beaten; null when none stands.
        /// </summary>
        public System.Collections.Generic.List<Gameplay.TroubleStanding> Troubles;

        /// <summary>The region's unrest at one moment (bases B3c); <see cref="Gameplay.TroubleRules.UnrestAt(WorldRegionData, System.DateTime)"/> works it out from there. Null: none.</summary>
        public Gameplay.UnrestAnchor Unrest;

        /// <summary>
        /// The level works under way will raise it to, or 0 when there are none. Written by the server
        /// when the works start and cleared when they finish or the region changes hands, so every
        /// player sees the scaffolding.
        /// </summary>
        public int FortifyingTo;

        /// <summary>When the works under way finish, as UTC ticks. Meaningless while <see cref="FortifyingTo"/> is 0.</summary>
        public long FortifyEndsAtUtcTicks;

        /// <summary>
        /// Morale, 0 to 100. Worn down by raids, restored by clearing the region's own dungeons.
        /// Scales hold directly.
        /// </summary>
        public int Resolve = 100;

        /// <summary>
        /// When the region last changed hands, as UTC ticks. Zero when it never has. Drives the truce
        /// that stops a region ping-ponging between players - ask <see cref="Gameplay.SiegeRules.IsUnderTruce"/>
        /// rather than reading this directly.
        /// </summary>
        public long ClaimedAtUtcTicks;

        /// <summary>
        /// Land claimed from the wild beyond its holder's seat (Reclaiming row P2-10): it needs a steward, a hero of
        /// <see cref="Gameplay.StewardRules.LevelFor"/> stationed at its keep, or it is unruly. Set when the claim is
        /// won; cleared when the region changes hands any other way. Ask <see cref="Gameplay.StewardRules"/>.
        /// </summary>
        public bool StewardNeeded;

        /// <summary>
        /// The company that guards the region (bases B3d, <see cref="Gameplay.GuardRules"/>), written by the server once it has arrived; null
        /// with none, and always under <see cref="WorldRuleSets.Today"/>. In a bases realm the steward below is a hero of it.
        /// </summary>
        public string GuardId;

        /// <summary>The hero appointed steward when the keep was last garrisoned; it counts while it stands there. In a bases realm, one of the guarding company.</summary>
        public string StewardId;

        /// <summary>
        /// The steward's class when it was appointed ("Warrior", "Archer", "Mage", "Cleric"): its bonus to the region
        /// (Reclaiming phase 4, <see cref="Gameplay.StewardBonusRules"/>). Null with no steward.
        /// </summary>
        public string StewardClass;

        /// <summary>The steward's level when it was appointed: its bonus grows with it (<see cref="Gameplay.StewardBonusRules"/>).</summary>
        public int StewardLevel;

        /// <summary>
        /// Ids of the sites in this region whose state has diverged from what the seed generates —
        /// a dungeon cleared, a node claimed, a keep garrisoned. Sites absent from this map are
        /// exactly as generated.
        /// </summary>
        public Dictionary<string, SiteOverride> SiteOverrides = new Dictionary<string, SiteOverride>();

        /// <summary>
        /// The horde that holds this region, or null when none ever has (Reclaiming, Mike 2026-11-10). A new seat starts
        /// with one: the land is overrun until its holder frees every site and kills the warlord in the lair. Ask
        /// <see cref="Gameplay.HordeRules"/> rather than reading it directly. Written only by the server.
        /// </summary>
        public HordeState Horde;

        /// <summary>
        /// When this region was first seen unruly (Reclaiming phase 3, row P3-1), as UTC ticks; 0 while it is not. Stamped
        /// and cleared by the server's sweep. Ask <see cref="Gameplay.HordeReturnRules"/>.
        /// </summary>
        public long UnrulySinceUtcTicks;

        /// <summary>
        /// A horde gathering to take this region back (Reclaiming phase 3, row P3-3), or null. It strikes at its time
        /// unless its cause is fixed first. Written only by the server.
        /// </summary>
        public HordeGathering Gathering;

        /// <summary>A region that turned a horde away is safe from another until then, as UTC ticks (row P3-9).</summary>
        public long HordeSafeUntilUtcTicks;

        public bool IsOwnedByPlayer(string userId)
        {
            return Ownership == LocationOwnership.Player
                   && !string.IsNullOrEmpty(userId)
                   && string.Equals(OwnerUserId, userId, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A horde's hold on a region (Reclaiming). Which sites it holds, where its lair is and how strong it is all come
    /// from <see cref="Gameplay.HordeRules"/> over the region's seed; only what has been taken back is stored.
    /// </summary>
    [Serializable]
    public class HordeState
    {
        /// <summary>The level the horde's ramp starts from: 1, or a returning player's roster level when higher.</summary>
        public int BaseLevel = 1;

        /// <summary>The ids of the sites freed from it, the lair last.</summary>
        public List<string> Freed = new List<string>();

        /// <summary>The ids of the packs broken on foot (phase 1b).</summary>
        public List<string> Broken = new List<string>();

        /// <summary>
        /// How many times the lair's fight was begun (phase 1 wrap-up). Every one before the win was lost or given up,
        /// and from the third loss the warlord eases (<see cref="Gameplay.HordeRules.LairEase"/>).
        /// </summary>
        public int LairTries;

        /// <summary>When the warlord fell and the region was reclaimed, as UTC ticks; 0 while it is overrun.</summary>
        public long ReclaimedAtUtcTicks;

        /// <summary>
        /// Who killed a wild warlord (ClickUp 18): they may claim the cleansed keep first, for
        /// <see cref="Gameplay.StewardRules.FirstClaimHours"/>. Null for a seat's horde, and in worlds cleansed before 1.95.0.
        /// </summary>
        public string CleansedBy;

        /// <summary>
        /// A wild horde (Reclaiming phase 2): it holds neutral land nobody owns. Anyone may break its warbands and
        /// kill its warlord, which <b>cleanses</b> the region for everyone (<see cref="Gameplay.HordeRules.IsWild"/>).
        /// False for a seat's horde, which only its holder takes back.
        /// </summary>
        public bool Wild;

        /// <summary>A wild horde's stakes: who broke how many of its warbands, and their own tries at its lair.</summary>
        public List<HordeStake> Stakes = new List<HordeStake>();

        /// <summary>
        /// A horde that came back and took held land (Reclaiming phase 3, row P3-6). Shaped like a wild horde (warbands
        /// by tier, a warlord whose fall opens the sites) but only the land's holder may take it back.
        /// </summary>
        public bool Returned;

        /// <summary>When a returned horde took the land, as UTC ticks: it lapses to the wild after three days (row P3-6).</summary>
        public long FellAtUtcTicks;
    }

    /// <summary>Why a horde came back to held land (Reclaiming row P3-1). Appended only: the integers are stored.</summary>
    public enum HordeCause
    {
        None = 0,

        /// <summary>Land claimed from the wild that has stood without a steward.</summary>
        Unruly = 1,

        /// <summary>Land a Lesser rift invaded and nobody sealed.</summary>
        Invaded = 2,

        /// <summary>Land in a bases realm whose unrest is full (bases B8b).</summary>
        Uprising = 3,
    }

    /// <summary>A horde gathering on held land (Reclaiming phase 3, row P3-3): it strikes when its time is up.</summary>
    [Serializable]
    public class HordeGathering
    {
        /// <summary>When it began to gather, as UTC ticks.</summary>
        public long StartedAtUtcTicks;

        /// <summary>When it strikes, as UTC ticks.</summary>
        public long StrikesAtUtcTicks;

        /// <summary>The holder it gathers against; if the land changes hands, it is called off.</summary>
        public string UserId;

        public HordeCause Cause;

        /// <summary>Its warbands broken on foot (phase 3b), each one weakening it.</summary>
        public List<string> Broken = new List<string>();

        /// <summary>
        /// Its holder went to fight it at their walls and holds it until then (bases B8b, <see cref="UprisingRules"/>); 0 when they never did.
        /// Never cleared: they may once.
        /// </summary>
        public long MetUntilUtcTicks;

        /// <summary>That fight was fought until its time was up: neither won nor lost. Without it, a hold that ends with no word was a fight its holder left.</summary>
        public bool FoughtOut;
    }

    /// <summary>One player's part in cleansing a wild region (Reclaiming phase 2, rows P2-4 and P2-5).</summary>
    [Serializable]
    public class HordeStake
    {
        public string UserId;

        /// <summary>How many of the region's warbands this player broke.</summary>
        public int Broken;

        /// <summary>How many times this player began the lair's fight (the warlord eases for each player separately).</summary>
        public int LairTries;
    }

    /// <summary>
    /// What has happened to one site since the world was generated. Only the fields that changed
    /// are meaningful; the rest of the site still comes from the seed.
    /// </summary>
    [Serializable]
    public class SiteOverride
    {
        /// <summary>
        /// Legacy: a dungeon or portal cleared before 1.39.0, when a clear was written into the shared
        /// world. Nothing writes or reads it now: clears are per player (<see cref="Gameplay.SiteRotationRules"/>).
        /// Kept so older worlds still read.
        /// </summary>
        public bool Cleared;

        /// <summary>
        /// Legacy, with <see cref="Cleared"/>: when it was cleared, as UTC ticks. The combat arena's
        /// seed still folds it in, so an old world's cleared sites keep the arena they had.
        /// </summary>
        public long ClearedAtUtcTicks;

        /// <summary>A ruin that has been rebuilt, and is now contributing its entrenchment.</summary>
        public bool Repaired;

        /// <summary>Characters stationed here to defend the region.</summary>
        public List<string> GarrisonCharacterIds = new List<string>();

        /// <summary>Power snapshot of that garrison, so an attacker need not load the defender's roster.</summary>
        public float GarrisonPower;

        /// <summary>Characters imprisoned here after their owner lost the region.</summary>
        public List<string> CapturedCharacterIds = new List<string>();

        /// <summary>
        /// When they were taken, as UTC ticks. Zero when unknown.
        ///
        /// <para>Prisoners come home — see <see cref="Gameplay.CaptivityRules"/>. One stamp covers the
        /// whole list because a siege takes a region's defenders in a single instant, and a second
        /// capture at one site cannot happen without the region changing hands twice in between (you
        /// must hold a site to garrison it), by which point the first company is already free.</para>
        ///
        /// <para><b>Zero reads as returned</b>, not as captured long ago, so anyone imprisoned before
        /// this rule existed is already home.</para>
        /// </summary>
        public long CapturedAtUtcTicks;

        /// <summary>Resources accrued and not yet collected. Empty until the economy lands.</summary>
        public int StoredYield;

        /// <summary>When the stored yield was last collected, as UTC ticks. Zero when never.</summary>
        public long LastCollectedUtcTicks;

        /// <summary>True when nothing here diverges from the generated site any more.</summary>
        public bool IsEmpty()
        {
            return !Cleared
                   && ClearedAtUtcTicks == 0
                   && !Repaired
                   && GarrisonPower == 0f
                   && CapturedAtUtcTicks == 0
                   && StoredYield == 0
                   && LastCollectedUtcTicks == 0
                   && (GarrisonCharacterIds == null || GarrisonCharacterIds.Count == 0)
                   && (CapturedCharacterIds == null || CapturedCharacterIds.Count == 0);
        }
    }
}
