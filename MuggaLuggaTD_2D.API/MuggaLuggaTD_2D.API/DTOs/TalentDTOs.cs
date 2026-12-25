using System.ComponentModel.DataAnnotations;

namespace MuggaLuggaTD_2D.API.DTOs;

/// <summary>Learn one rank of a Trainer talent.</summary>
public record LearnTalentRequest(
    [Required] string CharacterId,
    [Required] string NodeId,
    [Required] string SharedContractVersion);

/// <summary>A planned run of ranks (Trainer 2): one node id per rank, in the order planned. Learnt all or none.</summary>
public record LearnManyTalentsRequest(
    [Required] string CharacterId,
    [Required] List<string> NodeIds,
    [Required] string SharedContractVersion);

/// <summary>Follow a build direction (TalentDirectionRules id), or none with null: ClickUp 12.</summary>
public record SetTalentDirectionRequest(
    [Required] string CharacterId,
    string? Direction,
    [Required] string SharedContractVersion);

/// <summary>Unlearn every talent a character holds, for gold.</summary>
public record RespecTalentsRequest(
    [Required] string CharacterId,
    [Required] string SharedContractVersion);

/// <summary>A character's talents after a learn or a respec.</summary>
public record TalentsResponse(
    string CharacterId,
    Dictionary<string, int> Talents,
    int Points,
    int Unspent,
    long RespecCost,
    /// <summary>The purse after a respec paid for itself; null after a learn, which costs no gold.</summary>
    long? GoldBalance,
    /// <summary>The build direction the character follows, or null (ClickUp 12).</summary>
    string? Direction = null,
    /// <summary>The character took this season's free respec (from level 40), so the next costs gold.</summary>
    bool FreeRespecUsed = false);
