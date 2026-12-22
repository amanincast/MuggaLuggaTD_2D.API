using System.ComponentModel.DataAnnotations;
using MuggaLuggaTD.Shared.Gameplay;

namespace MuggaLuggaTD_2D.API.DTOs;

/// <summary>One company as the Guild Hall shows it.</summary>
public record PartyDto(
    Guid Id,
    string Name,
    string Banner,
    List<string> CharacterIds,
    int SortOrder,
    CompanyState State,
    string? RegionId,
    /// <summary>The site it stands at; null while on the road.</summary>
    string? SiteId,
    /// <summary>Its journey while travelling, returning or ambushed, else null.</summary>
    JourneyDto? Journey = null,
    /// <summary>What has it halted, while ambushed.</summary>
    AmbushDto? Ambush = null,
    /// <summary>Its auto mode, while it is in it (auto-fight.md).</summary>
    AutoStateDto? Auto = null,
    /// <summary>The caravan it is taking, while it escorts one (Active Content F).</summary>
    CaravanDto? Caravan = null,
    /// <summary>The other world it is in ("earth"), or null at home (design earth-kingdom §2). Region and site are then null.</summary>
    string? WorldId = null,
    /// <summary>The fight it was sent for (a site's id, or a rift's, champion's or cache's own), or null.</summary>
    string? PurposeSiteId = null,
    /// <summary>When it was sent for it, so each order's arrival is told once.</summary>
    DateTime? PurposeAt = null,
    /// <summary>Heroes waiting at the Hall to join it when it next rests in the capital region (<c>PartyService.Pledges</c>).</summary>
    List<string>? PledgedIds = null
);

/// <summary>A caravan in a company's care: the Escort quest it serves and how many of its wagons still stand.</summary>
public record CaravanDto(Guid QuestId, int Wagons);

/// <summary>
/// A company on the road: where from and to, when it left and arrives, and the route the server timed -
/// its region cells as [x, y] pairs and the seconds after departure at which each is reached. The
/// client walks the company along it by the clock (<see cref="TravelRules.Progress"/>).
/// </summary>
public record JourneyDto(
    /// <summary>Where it set out from; null on another player's company when that site is out of sight.</summary>
    string? FromSiteId,
    /// <summary>Where it is bound; null on another player's company when that site is out of sight.</summary>
    string? ToSiteId,
    DateTime DepartedAt,
    DateTime ArrivesAt,
    /// <summary>Its road, region by region: each leg's cells and the seconds after departure at which each is reached.</summary>
    List<RouteLeg> Legs,
    /// <summary>When an ambush stopped it on this road, else null. It stands where it was at that moment.</summary>
    DateTime? HaltedAt = null
);

/// <summary>
/// The warband that has a company halted, and the fight it offers: a tier-1 clearing's waves at the
/// level of the land (<see cref="AmbushRules"/>). Sent when the company is ambushed, so the prompt can
/// say what it faces before the player chooses.
/// </summary>
public record AmbushDto(
    string SiteId,
    int Level,
    int Tier,
    int Waves,
    /// <summary>Struck in an invaded region (Invasions R4): the warband is Riftborn. Null otherwise.</summary>
    RiftbornDto? Riftborn = null,
    /// <summary>
    /// The company escorts a caravan (Active Content F): the fight is the caravan fight, "Circle the wagons", with this
    /// many wagons. Null for an ordinary ambush.
    /// </summary>
    int? CaravanWagons = null
);

/// <summary>A Riftborn warband: the rift it poured from, whose roster it is, and the mutator it brings.</summary>
public record RiftbornDto(
    Guid RiftId,
    MuggaLuggaTD.Shared.World.BiomeType DonorBiome,
    List<MuggaLuggaTD.Shared.Gameplay.RiftMutator> Mutators
);

/// <summary>An ambush run opened: the id its claim names, and the fight to load.</summary>
public record AmbushFightResponse(
    Guid RunId,
    AmbushDto Ambush,
    PartiesResponse Parties,
    // What the fight drops (1.98.0, ClickUp 32 phase 2): on the n-th enemy felled, already cut to the skirmish's share.
    List<RunDrop>? Drops = null,
    // What the player's studies lend the fight (bases B9b), frozen as it began. Null with none.
    RunStudies? Studies = null
);

public record AmbushClaimRequest(
    [Required] Guid RunId,
    bool Won,
    [Required] string SharedContractVersion,
    // Enemies slain by people, for Slay quests (QuestRules.ClampKills).
    Dictionary<string, int>? Kills = null,
    // A caravan fight: the wagons still standing at its end (a report, held to what it started with), and whether
    // the defence was perfect (CaravanRules.IsPerfect). Ignored for an ordinary ambush.
    int? WagonsStanding = null,
    bool? Perfect = null,
    // Enemies felled (1.98.0): the claim grants the run's plan up to this, held to the fight it planned.
    int? KillCount = null
);

/// <summary>What fighting an ambush came to. A loss pays nothing and turns the company back.</summary>
public record AmbushClaimResponse(
    bool Won,
    long Experience,
    List<StateManagement.Models.ItemSaveData> Items,
    List<MaterialGrant> Materials,
    long Gold,
    long GoldBalance,
    PartiesResponse Parties,
    /// <summary>The realm's level cap, for the experience above.</summary>
    long LevelCap
);

public record AmbushOrderRequest(
    [Required] string SharedContractVersion
);

/// <summary>Sets a company out from a village with an Escort quest's caravan (Active Content F).</summary>
public record PartyEscortRequest(
    [Required] Guid QuestId,
    [Required] string SharedContractVersion
);

/// <summary>Sends a company through the portal into an other world ("earth"): from the capital region, at once.</summary>
public record PartyPortalRequest(
    [Required] string World,
    [Required] string SharedContractVersion
);

/// <summary>Brings a company home from an other world to its capital.</summary>
public record PartyRecallRequest(
    [Required] string SharedContractVersion
);

/// <summary>A hero at the Hall joins a company, which is called home for them if it is away (<c>PartyService.Pledges</c>).</summary>
public record PartyJoinRequest(
    [Required, MaxLength(128)] string CharacterId,
    [Required] string SharedContractVersion
);

/// <summary>Sends a company to a site.</summary>
public record PartyTravelRequest(
    [Required] string SiteId,
    [Required] string SharedContractVersion,
    /// <summary>The fight the march is for (<c>PartyService.Purposes</c>), or null. Read by a march only.</summary>
    [MaxLength(MuggaLuggaTD_2D.API.Services.PartyService.MaxPurposeLength)] string? Purpose = null
);

/// <summary>
/// Why a character cannot join a company or fight: "garrisoned", "held" or "siege", and where. A
/// character in another of the player's companies is not listed here - the companies themselves say so.
/// </summary>
public record CharacterCommitmentDto(string CharacterId, string Reason, string? SiteId);

/// <summary>
/// Another player's company, as a rival sees it (phase 5): who leads it, how it looks and where it is -
/// and of its road only the stretches in regions the viewer can see. Never why it stopped: an ambush
/// is the owner's business.
/// </summary>
public record RivalCompanyDto(
    Guid Id,
    string Name,
    string Banner,
    CompanyState State,
    string? RegionId,
    string? SiteId,
    JourneyDto? Journey,
    string OwnerUserId,
    string OwnerName,
    /// <summary>Each member's character sheet (sprite library), leader first.</summary>
    List<string> Sheets,
    /// <summary>
    /// Its power rounded to the nearest 100 (the world roster's rough strength band, Mike 2026-12-05): company power
    /// is public on the leaderboards already, and the rounding keeps a rival's gear changes from showing to the point.
    /// </summary>
    int ApproxPower = 0
);

/// <summary>The other players' companies the viewer can see now.</summary>
public record RivalCompaniesResponse(
    List<RivalCompanyDto> Companies,
    DateTime ServerNow
);

/// <summary>
/// Broadcast when a player's companies change (an order given, a company formed, re-manned or
/// disbanded). It says only <i>who</i>: each client asks again, and the server decides what that
/// client may see. The fog is never trusted to a broadcast.
/// </summary>
public record PartyMovedNotification(Guid GameInstanceId, string UserId);

/// <summary>A player's companies in a realm, and what bounds them.</summary>
public record PartiesResponse(
    List<PartyDto> Parties,
    /// <summary>How many companies the player may hold now: roster cap / 4 (<see cref="CompanyRules.MaxCompanies"/>).</summary>
    int MaxParties,
    int MaxSize,
    int RosterCap,
    List<CharacterCommitmentDto> Commitments,
    /// <summary>The server's clock when this was written, so a client can walk journeys by server time.</summary>
    DateTime ServerNow = default,
    /// <summary>Characters barred from fights until they recover (BloodiedRules).</summary>
    List<BloodiedDto>? Bloodied = null
);

/// <summary>
/// Forms a company. The name and banner are optional; a new company is named and coloured by its place
/// in the list until its player chooses.
/// </summary>
public record PartyCreateRequest(
    string? Name,
    string? Banner,
    List<string>? CharacterIds,
    [Required] string SharedContractVersion
);

/// <summary>Renames, re-colours or re-members a company. A null field is left as it is.</summary>
public record PartyUpdateRequest(
    string? Name,
    string? Banner,
    List<string>? CharacterIds,
    [Required] string SharedContractVersion
);

// ---- Auto mode (docs/design/auto-fight.md, phase 2) ----

/// <summary>Puts a company into auto mode, or takes it out.</summary>
public record AutoModeRequest(
    bool On,
    [Required] string SharedContractVersion
);

/// <summary>Tells a company in auto mode what to do: roam or patrol a region its player holds.</summary>
public record AutoOrderRequest(
    AutoOrder Order,
    [Required] string RegionId,
    [Required] string SharedContractVersion,
    /// <summary>GUARD: the hero of it to be the land's steward; null for its strongest who is high enough.</summary>
    string? StewardId = null
);

/// <summary>A company in auto mode, as its card shows it.</summary>
public record AutoStateDto(
    AutoOrder Order,
    string? RegionId,
    AutoStatus Status,
    string? TargetSiteId,
    DateTime? StepEndsAt,
    string? StewardId = null,
    /// <summary>GUARD: it has reached its land and keeps it.</summary>
    bool OnGuard = false,
    /// <summary>GUARD: the trouble it is bound for or fighting.</summary>
    int? TroubleId = null
);

/// <summary>A character barred from fights until they recover (BloodiedRules).</summary>
public record BloodiedDto(string CharacterId, DateTime RecoversAt);

/// <summary>
/// One auto-fight or patrol skirmish. Gold and materials are already paid; the client adds the
/// experience (to the fighters) and the items to its save, saves, then collects the report.
/// </summary>
public record AutoReportDto(
    Guid Id,
    Guid PartyId,
    string PartyName,
    string SiteId,
    bool Skirmish,
    int Level,
    DateTime At,
    bool Won,
    List<string> FighterIds,
    long Experience,
    long Gold,
    List<StateManagement.Models.ItemSaveData> Items,
    List<MaterialGrant> Materials,
    List<MaterialGrant> Provisions,
    bool Ambush = false,
    /// <summary>The trouble a guard fought; null for any other fight.</summary>
    MuggaLuggaTD.Shared.Gameplay.TroubleKind? Trouble = null,
    /// <summary>The realm's level cap when it was fought: its experience lifts nobody past that one.</summary>
    long LevelCap = MuggaLuggaTD.Shared.Gameplay.CharacterProgression.FirstCap
);

public record AutoReportsResponse(List<AutoReportDto> Reports, DateTime ServerNow,
    /// <summary>The realm's level cap now.</summary>
    long LevelCap);

public record AutoCollectRequest(List<Guid> ReportIds);
