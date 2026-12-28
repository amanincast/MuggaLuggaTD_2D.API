using System.ComponentModel.DataAnnotations;

namespace MuggaLuggaTD_2D.API.DTOs;

/// <summary>
/// Opens a run against a site, as the player enters combat.
///
/// <para><c>SiteId</c> is "&lt;regionId&gt;:&lt;index&gt;". The server does not take the client's
/// word for what that site is: it finds the region, rebuilds the interior from the region's seed,
/// and looks the site up in what it generated.</para>
/// </summary>
public record PveBeginRequest(
    [Required] string SiteId,
    [Required] string SharedContractVersion,
    /// <summary>
    /// The characters going in (1.32.0). The server refuses the run if any is not the player's, or is
    /// garrisoned, held prisoner or marching with a siege army.
    /// </summary>
    List<string>? CharacterIds = null,
    /// <summary>
    /// The company going in (1.33.0). It must be standing at the site - you fight where you stand - and
    /// its members are the fighters; <see cref="CharacterIds"/> is then ignored.
    /// </summary>
    Guid? PartyId = null,
    /// <summary>A Great Rift fight's empower level (2.19.0, <c>RiftEmpowerRules</c>), paid in Dark crystals; 0 for a plain fight.</summary>
    int Empower = 0,
    /// <summary>The client's key for a rift attempt: sent again after a lost answer, it opens nothing new and charges nothing.</summary>
    [MaxLength(64)] string? AttemptKey = null
);

public record PveBeginResponse(Guid RunId, RiftEncounterDto? Rift = null, BountyEncounterDto? Bounty = null,
    CacheEncounterDto? Cache = null, HordeEncounterDto? Horde = null,
    /// <summary>
    /// What the fight drops (1.94.0, ClickUp 32): each on the n-th enemy felled, a piece rolled in full or a material.
    /// The client drops exactly these, and a won claim grants those up to the kills made. Null for a run kind that
    /// still rolls at the claim (rifts, bounties, caches); the client then drops for show, as before.
    /// </summary>
    List<MuggaLuggaTD.Shared.Gameplay.RunDrop>? Drops = null,
    /// <summary>A leg of the Earth Kingdom's delve (earth-kingdom #3): what waits on it.</summary>
    DelveEncounterDto? Delve = null,
    /// <summary>
    /// What a win would pay (testers 2026-12-07): the fight shows it as it goes, scaled by its kills against
    /// <see cref="PvePayDto.PlannedEnemies"/>. Priced as the claim prices it; the claim still decides.
    /// </summary>
    PvePayDto? Pay = null,
    /// <summary>The Warlord of the Marches (long-road §5.2): the fight at his camp.</summary>
    MarchesEncounterDto? Marches = null,
    /// <summary>A hunt's fight (bases B3b): the level it is fought at, not its place's. Null for any other run.</summary>
    int? HuntLevel = null,
    /// <summary>What the player's studies lend this fight (bases B9b), frozen as it began. Null with none, and for a delve leg.</summary>
    MuggaLuggaTD.Shared.Gameplay.RunStudies? Studies = null,
    /// <summary>A gate fight of the Underworld (2.78.0); null for any other run.</summary>
    UnderworldEncounterDto? Underworld = null);

/// <summary>
/// The Warlord of the Marches' fight: the region his camp is in, the level he is fought at, how far he has eased, and the key his
/// kind, name and field are drawn from (<see cref="MuggaLuggaTD.Shared.Gameplay.MarchesRules.Draw"/>).
/// </summary>
public record MarchesEncounterDto(string RegionId, int Level, int Tier, int Eased, string SeedKey);

/// <summary>
/// The Warlord of the Marches has fallen. Chapter V's reward is among the claim's items and materials: which piece it is, and the
/// lure's name. Both null for someone paid before they left this realm and came back.
/// </summary>
public record MarchesWinDto(string RegionId, string? RewardItemId, string? Lure);

/// <summary>
/// A full win's pay, as the claim would price it now: the clear's experience (before each hero's share), its gold, and
/// the enemies the fight plans.
/// </summary>
public record PvePayDto(long Experience, long Gold, int PlannedEnemies);

/// <summary>
/// A leg of the delve (design earth-kingdom §5, <see cref="MuggaLuggaTD.Shared.Gameplay.DelveRules"/>): the checkpoint it
/// ends at, the enemies' level and wave tier, whether a boss waits in the chamber, how many elites guard it, its stratum
/// and modifiers. All from the rules, so the client could work them out; sent so the fight and the pay agree.
/// </summary>
public record DelveEncounterDto(int Depth, int Level, int Tier, bool Boss, int Elites, int Stratum,
    List<MuggaLuggaTD.Shared.Gameplay.RiftMutator> Mutators);

/// <summary>A won leg: the checkpoint reached, the deepest now, and whether that is new.</summary>
/// <summary>
/// A won leg: the depth, the deepest now, whether it is new; the id of the piece carrying a boss's influence, if one
/// dropped (it is also in the claim's items); and the season points a stratum boss's first defeat paid (earth-kingdom #13).
/// </summary>
public record DelveWinDto(int Depth, int Deepest, bool NewDeepest, string? InfluenceItemId = null, double FirstDefeatPoints = 0);

/// <summary>
/// A fight to free a site from the horde (Reclaiming), sent with the run: the site, its land, the horde's level there,
/// and whether it is the lair, whose fight ends with the warlord.
/// </summary>
public record HordeEncounterDto(
    string SiteId,
    string RegionId,
    MuggaLuggaTD.Shared.World.LocationType SiteType,
    MuggaLuggaTD.Shared.World.BiomeType Biome,
    int Level,
    int Tier,
    bool IsLair,
    /// <summary>A pack on the roads (phase 1b): its id and how many; null and 0 for a site.</summary>
    string? PackId = null,
    int Size = 0);

/// <summary>
/// A site freed from the horde: how far the reclaiming has come, whether the lair is now open, and, for the lair, the
/// reclaim reward (a chest and gold, on top of the fight's own pay).
/// </summary>
public record HordeWinDto(
    string SiteId,
    string RegionId,
    bool Reclaimed,
    int Freed,
    int Total,
    bool LairOpen,
    Enums.ItemRarityTypes? ChestRarity,
    List<StateManagement.Models.ItemSaveData> Chest,
    long ReclaimGold,
    string? WorkerName = null,
    string? WorkerTrade = null,
    string? WorkerSiteId = null,
    /// <summary>A wild region cleansed (phase 2): its sites open for everyone; nobody's land.</summary>
    bool Cleansed = false,
    /// <summary>Whether the winner shared in the cleansing (2+ warbands broken there) and so got its chest.</summary>
    bool Shared = false,
    /// <summary>A warband of a horde gathering on held land (Reclaiming 3b): Freed/Total count its warbands.</summary>
    bool Gathering = false,
    /// <summary>That was its last warband: the horde scattered.</summary>
    bool Scattered = false)
{
    /// <summary>Everyone who shares in a cleansing, for the server to pay their points and letters. Never sent.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> Sharers { get; init; } = new();
}

/// <summary>
/// A treasure map's cache (Active Content D), sent with the run: where it lies, the site it waits by, and the guardians'
/// level and tier. The fight is a ruin's rooms in the region's own land.
/// </summary>
public record CacheEncounterDto(
    Guid MapId,
    string RegionId,
    string LandmarkSiteId,
    MuggaLuggaTD.Shared.World.BiomeType Biome,
    int Level,
    int Tier);

/// <summary>What an opened cache paid: its gold, the chest, and, now and then, the next map.</summary>
public record CacheWinDto(
    Guid MapId,
    string RegionId,
    long Gold,
    Enums.ItemRarityTypes ChestRarity,
    List<StateManagement.Models.ItemSaveData> Chest,
    MuggaLuggaTD_2D.API.Services.TreasureMapView? NextMap);

/// <summary>
/// The fight with a wanted champion (Active Content A), sent with the run so the client builds what the
/// server will pay for: the champion, its people's roster for an escort, its level and tier, and its affixes.
/// </summary>
public record BountyEncounterDto(
    long Slot,
    string Name,
    string Title,
    string People,
    MuggaLuggaTD.Shared.World.BiomeType Biome,
    string RegionId,
    int Level,
    int Tier,
    List<MuggaLuggaTD.Shared.Gameplay.RiftMutator> Mutators,
    long Gold);

/// <summary>
/// What a win over a champion paid: the bounty (or, for a winner who went in before it was claimed, the
/// consolation) and, for the first, the chest.
/// </summary>
public record BountyWinDto(
    long Slot,
    string Name,
    string Title,
    bool First,
    long Gold,
    Enums.ItemRarityTypes? ChestRarity,
    List<StateManagement.Models.ItemSaveData> Chest,
    string? ClaimedByName,
    string RegionId);

/// <summary>
/// The fight at a rift site (Invasions spec §5.3), sent with the run so the client builds what the
/// server will pay for: its level and tier, whose roster pours through, and the mutators.
/// </summary>
public record RiftEncounterDto(
    Guid RiftId,
    MuggaLuggaTD.Shared.Gameplay.RiftKind Kind,
    int SiteIndex,
    string RegionId,
    int Level,
    int Tier,
    MuggaLuggaTD.Shared.World.BiomeType DonorBiome,
    List<MuggaLuggaTD.Shared.Gameplay.RiftMutator> Mutators,
    /// <summary>The level it was empowered to (2.19.0), which the client's enemies fight at; 0 for a plain fight.</summary>
    int Empower = 0,
    /// <summary>
    /// For a rift fight that is at no rift (2.34.0, the Riftborn's gate): its site, what its people and Lord are drawn from in
    /// place of <see cref="RiftId"/>, and the ground it is fought on, as no region gives it one. Null at a rift.
    /// </summary>
    string? SiteId = null,
    string? Key = null,
    MuggaLuggaTD.Shared.World.BiomeType? Land = null,
    /// <summary>A road place of the Riftborn's world (2.35.0): the steps its region stands at, for its strength (<c>RiftbornWorldRules.StrengthOf</c>).</summary>
    int Step = 0,
    /// <summary>An attempt at the Sovereign's Echo (2.43.0): the waking, whose number is its strength, and the realm's pool as it began.</summary>
    SovereignEncounterDto? Sovereign = null);

/// <summary>The Echo as an attempt began (riftborn-world §9.2): which waking, its pool, and what was left of it.</summary>
public record SovereignEncounterDto(int Number, long Pool, long Left);

/// <summary>
/// A road place of the Riftborn's world won (2.35.0): which, what is free in its region now (bits), whether that was its lord,
/// whether his fall opened the next region, and when the region fills again. Since 2.40.0 (§8), what else the win brought: the
/// lord's influenced piece and the first freeing's chest (ids of pieces in the claim's Items) and season points.
/// </summary>
public record RiftbornRoadWinDto(int Region, int Place, int Freed, bool LordFell, bool NextOpened, DateTime? RefillsAt,
    string? InfluenceItemId = null, List<string>? ChestItemIds = null, double FirstFreedPoints = 0);

/// <summary>
/// The Sovereign Beyond felled (2.75.0): whether it was the realm's first this season, which of the claim's items are its chest's, and
/// when its Echo first wakes (null: not this season).
/// </summary>
public record SovereignWinDto(bool First, List<string> ChestItemIds, DateTime? EchoAt);

/// <summary>A fight of the Riftborn's trial won (2.34.0): which, every place this player has won by now (bits), and whether that is all of them.</summary>
public record RiftbornGateWinDto(int Place, int Won, bool Passed);

/// <summary>What a win at a rift site did (2.25.0): whether it sealed the rift, the chest it gave or raised, and whether the rift had closed before it.</summary>
public record RiftWinDto(
    Guid RiftId,
    MuggaLuggaTD.Shared.Gameplay.RiftKind Kind,
    int SiteIndex,
    MuggaLuggaTD.Shared.Gameplay.RiftStage Stage,
    bool SealedByMe,
    Enums.ItemRarityTypes? Chest = null,
    bool Late = false,
    int Empower = 0);

/// <summary>
/// Claims the conquest for a completed run. Carries no outcome — the server derives that from the
/// site's type, and refuses the claim entirely if the run does not check out.
/// </summary>
public record PveClaimRequest(
    [Required] Guid RunId,
    [Required] string SharedContractVersion,
    // Enemies slain by people ("Goblin": 9), for Slay quests. Clamped by the server (QuestRules.ClampKills).
    Dictionary<string, int>? Kills = null,
    // How many enemies the party felled (1.94.0): the run's planned drops up to this many are granted. Held to the
    // planned fight (RunDropPlan.ClampKills).
    int? KillCount = null
);

/// <summary>
/// The player gave up a run (BloodiedRules): the server closes it and Bloodies everyone who went in.
/// A lost run that was not given up is never reported; its cost is the capture roll.
/// </summary>
/// <param name="RanOut">A horde or an army at the walls: its time was up, or the fight never loaded. Believed only when it can be so (<see cref="WallsFight.CanHaveRunOut"/>).</param>
public record PveAbandonRequest(
    [Required] Guid RunId,
    [Required] string SharedContractVersion,
    bool RanOut = false
);

/// <summary>Who came out Bloodied, and until when.</summary>
public record PveAbandonResponse(List<BloodiedDto> Bloodied);

/// <summary>
/// How a boss fight ended (<see cref="Models.BossFightRecord"/>), sent once as it ends: for our tuning only, it grants
/// nothing. What the server knows itself (the kind of fight, its empower level, the season) is not asked.
/// </summary>
public record BossFightReportRequest(
    [Required] Guid RunId,
    [Required, MaxLength(64)] string BossKey,
    /// <summary>"won", "lost" or "gaveup".</summary>
    [Required, MaxLength(16)] string Outcome,
    int Tier,
    int Level,
    double Seconds,
    int PhaseReached,
    int HeroesDowned,
    List<int>? PartyLevels = null,
    /// <summary>Which kind of that boss, once bosses have kinds.</summary>
    string? BossKind = null,
    int SignaturesMet = 0,
    int SignaturesMissed = 0,
    int FormatVersion = 1
);

/// <summary>
/// How a whole fight went (<see cref="Models.FightRecord"/>), sent once as it ends: for our tuning only, it grants nothing.
/// The heroes are the sender's own; in a fight together each player sends theirs.
/// </summary>
public record FightReportRequest(
    [Required] Guid RunId,
    /// <summary>"won", "lost" or "gaveup".</summary>
    [Required, MaxLength(16)] string Outcome,
    int Tier,
    int Level,
    double Seconds,
    int WavesCleared,
    int WavesNeeded,
    [Required] List<FightHeroLine> Heroes,
    int FormatVersion = 1
);

/// <summary>One hero's fight. Also the shape kept in <see cref="Models.FightRecord.HeroesJson"/>.</summary>
public record FightHeroLine(
    string? Class, string? Signature, int Level, long MaxHealth,
    long Dealt, long Taken, long Healed, long Overheal, long Mitigated, long Absorbed, long Biggest,
    int Downs, int Dodges, int Kills, double AliveSeconds,
    /// <summary>What hurt it most, largest first.</summary>
    List<FightDamageSource>? TakenFrom = null,
    /// <summary>What its healing came from, largest first; empty or absent before FormatVersion 2.</summary>
    List<FightDamageSource>? HealedBy = null
);

public record FightDamageSource(string? What, long Amount);

public record PveClaimResponse(
    string SiteId,
    /// <summary>"CaptureForPlayer" or "RemoveLocation", as decided by the server.</summary>
    string ConquestOutcome,
    /// <summary>
    /// Experience earned for the clear, rolled by the server from the site's wave budget.
    /// The client persists this rather than a total of its own.
    /// </summary>
    long Experience,
    /// <summary>Items earned for the clear, rolled by the server. Already fully specified.</summary>
    List<StateManagement.Models.ItemSaveData> Items,
    /// <summary>
    /// Resolve the region regained, when the cleared site was a hostile one inside a region the
    /// player holds. Zero otherwise — clearing unclaimed land steadies nothing you own.
    /// </summary>
    int ResolveRestored = 0,
    /// <summary>
    /// Materials paid into the player's wallet for the clear, rolled by the server. The client shows
    /// these and re-reads its balances; it does not add them itself.
    /// </summary>
    List<MuggaLuggaTD.Shared.Gameplay.MaterialGrant>? Materials = null,
    /// <summary>
    /// Gold paid for the clear. Derived from <see cref="Experience"/> by the server, never picked up
    /// in the scene — there is no coin to collect, so there is nothing for a client to over-report.
    /// </summary>
    long Gold = 0,
    /// <summary>
    /// The purse after the clear, including whatever the players land accrued while they were
    /// fighting. Sent back so the completion screen can show a real balance rather than adding the
    /// grant to a figure it read before the run.
    /// </summary>
    long GoldBalance = 0,
    /// <summary>
    /// Whether this clear shaped the realm (resolve, a recruit, refresh resets, season points). A
    /// player's clears of one site do that once every eight hours (<c>SiteRotationRules</c>).
    /// </summary>
    bool WorldRewards = true,
    /// <summary>When this player may fight the site again (the ten-minute lockout); null for a capture.</summary>
    DateTime? LockedUntil = null,
    /// <summary>When a clear here will shape the realm again for this player; null for a capture.</summary>
    DateTime? WorldRewardsBackAt = null,
    /// <summary>A rift site's win (Invasions spec, phase 3); null for any other run.</summary>
    RiftWinDto? Rift = null,
    /// <summary>A fight at the Riftborn's gate (2.34.0); null for any other run.</summary>
    RiftbornGateWinDto? Gate = null,
    /// <summary>A place on a road of the Riftborn's world (2.35.0); null for any other run.</summary>
    RiftbornRoadWinDto? Road = null,
    /// <summary>A wanted champion's win (Active Content A); null for any other run.</summary>
    BountyWinDto? Bounty = null,
    /// <summary>Whether the realm's boon raised this clear's gold (today's goal was reached; Active Content B).</summary>
    bool RealmBoon = false,
    /// <summary>A treasure map's cache opened (Active Content D); null for any other run.</summary>
    CacheWinDto? Cache = null,
    /// <summary>A treasure map this clear found (Active Content D); null most of the time.</summary>
    MuggaLuggaTD_2D.API.Services.TreasureMapView? FoundMap = null,
    /// <summary>A site freed from the horde (Reclaiming); null for any other run.</summary>
    HordeWinDto? Horde = null,
    DelveWinDto? Delve = null,
    /// <summary>The Warlord of the Marches' fall (long-road §5.2); null for any other run.</summary>
    MarchesWinDto? Marches = null,
    /// <summary>The Sovereign Beyond felled (worlds-story §4.4); null for any other run.</summary>
    SovereignWinDto? Sovereign = null,
    /// <summary>A friend's share of a fight of two they helped in (coop-fights): pay only, none of the host's world.</summary>
    bool CoopHelper = false,
    /// <summary>The realm's level cap, for the experience above. Set on the way out (WorldPveService.ClaimAsync).</summary>
    long LevelCap = MuggaLuggaTD.Shared.Gameplay.CharacterProgression.FirstCap,
    /// <summary>A place of the Underworld won (2.78.0); null for any other run.</summary>
    UnderworldWinDto? Underworld = null
);

/// <summary>
/// One site this player has cleared (<c>SiteRotationRules</c>): when they may fight it again, and
/// when clearing it will shape the realm again. The region view greys a locked site and the panel
/// says when its realm rewards return.
/// </summary>
public record SiteClearDto(string SiteId, DateTime LockedUntil, DateTime WorldRewardsBackAt);

public record SiteClearsResponse(List<SiteClearDto> Clears, DateTime ServerNow);
