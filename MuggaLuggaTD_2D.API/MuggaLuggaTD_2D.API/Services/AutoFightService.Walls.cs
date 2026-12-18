using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// What trouble killed by the walls pays (bases B8a, docs/design/bases.md §4.1, Unity repo): a third of the gold and goods of clearing its
/// place, as a guard's win does, but nobody learns from it and it drops no gear.
/// </summary>
public partial class AutoFightService
{
    public sealed record WallPay(long Gold, List<MaterialGrant> Goods);

    public WallPay RollWallPay(TendedRegion land, TroubleStanding trouble)
    {
        var type = land.Layout.FindSite(trouble.SiteId)?.Type ?? default;
        var full = RunRewardCalculator.Calculate(trouble.Level, trouble.Tier, _content.RunTuning, _content.DroppableItems, Dice, site: type);
        var goods = MaterialRewardCalculator.Calculate(trouble.Level, trouble.Tier, _content.RunTuning, _content.Materials, Dice, site: type)
            .Select(m => new MaterialGrant { MaterialName = m.MaterialName, Quantity = (int)AutoFightRules.Share(m.Quantity, Dice) })
            .Where(m => m.Quantity > 0).ToList();
        return new WallPay(GoldRules.GoldForClear(AutoFightRules.Share(full.Experience, Dice)), goods);
    }

    /// <summary>Grants them as one sum each. The caller has saved what they are paid for.</summary>
    public async Task PayWallsAsync(Guid realm, string userId, IReadOnlyCollection<WallPay> pays)
    {
        string source = $"walls user={userId} killed={pays.Count}";
        var goods = pays.SelectMany(p => p.Goods).GroupBy(g => g.MaterialName)
            .Select(g => new MaterialGrant { MaterialName = g.Key, Quantity = g.Sum(x => x.Quantity) }).ToList();
        if (goods.Count > 0) await _wallet.GrantAsync(realm, userId, goods, source);
        long gold = pays.Sum(p => p.Gold);
        if (gold > 0) await _gold.GrantAsync(realm, userId, gold, source);
    }
}
