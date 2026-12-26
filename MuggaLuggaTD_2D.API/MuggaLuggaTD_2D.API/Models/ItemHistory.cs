using System.ComponentModel.DataAnnotations;

namespace MuggaLuggaTD_2D.API.Models;

/// <summary>
/// One thing that happened to one piece of gear: it dropped, was given, bought or sold, or the Forge worked it.
/// The item card's ITS STORY (design 18a) reads them in order.
///
/// <para><b>Why a table.</b> The ledger (<see cref="ItemGrant"/>) holds only the item as it is now and one
/// <see cref="ItemGrant.Source"/>, which the Forge and the Bazaar overwrite: a tempered sword forgot where it dropped.
/// Rows are written from 2026-11-29 on; an older piece's story falls back to its ledger row (see
/// <c>ItemLedgerService.StoryAsync</c>).</para>
/// </summary>
public class ItemHistory
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    public Guid GameInstanceId { get; set; }

    /// <summary>The item's own id, as the ledger and the save know it.</summary>
    [Required]
    [MaxLength(64)]
    public string ItemId { get; set; } = string.Empty;

    /// <summary>Who held it when this happened (the buyer, on a sale).</summary>
    [Required]
    [MaxLength(450)]
    public string UserId { get; set; } = string.Empty;

    public DateTime At { get; set; } = DateTime.UtcNow;

    /// <summary>One of <see cref="ItemHistoryKinds"/>.</summary>
    [Required]
    [MaxLength(24)]
    public string Kind { get; set; } = ItemHistoryKinds.Granted;

    /// <summary>The site it dropped at (e.g. "r53:4"), when it dropped in a fight at one.</summary>
    [MaxLength(64)]
    public string? SiteId { get; set; }

    /// <summary>The company that fought for it, by its name at the time.</summary>
    [MaxLength(64)]
    public string? Company { get; set; }

    /// <summary>The detail in the server's own words: the grant's source, or the Forge's change ("forge temper IV->V").</summary>
    [MaxLength(200)]
    public string Detail { get; set; } = string.Empty;
}

/// <summary>What an <see cref="ItemHistory"/> row records.</summary>
public static class ItemHistoryKinds
{
    public const string Dropped = "dropped";     // won in a fight (a site, a pack, an ambush, auto-fighting)
    public const string Reward = "reward";       // a quest, a chest, a season, the Trial, a realm goal, a rift
    public const string Starter = "starter";     // a recruit's starting gear
    public const string Bought = "bought";       // from the Bazaar
    public const string Sold = "sold";           // to the Bazaar (the seller's last line)
    public const string Tempered = "tempered";
    public const string Ascended = "ascended";
    public const string Imbued = "imbued";
    public const string Reforged = "reforged";
    public const string Overtempered = "overtempered";   // tried, whether it took or not: the detail has the steps before and after
    public const string Rekindled = "rekindled";
    public const string Held = "held";           // only known to be held since (adopted, or older than the history)
    public const string Granted = "granted";     // anything else (debug stock)
}
