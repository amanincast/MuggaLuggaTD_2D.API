using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>Which rarities a realm's drops may be this season (worlds-story §6.2, Unity repo): asked wherever a drop is rolled.</summary>
public static class RealmRarities
{
    /// <summary>The realm's odds now. A realm that can't be read has the worlds' odds, the ones that give nothing above Legendary away.</summary>
    public static async Task<RarityOdds> OddsAsync(ApplicationDbContext context, Guid gameInstanceId)
    {
        var realm = await context.GameInstances.AsNoTracking().Where(g => g.Id == gameInstanceId)
            .Select(g => new { g.SeasonNumber, g.WorldRaritiesFromSeason }).FirstOrDefaultAsync();
        return realm == null ? RarityOdds.Worlds : Odds(realm.SeasonNumber, realm.WorldRaritiesFromSeason);
    }

    /// <summary>The worlds' odds from the season the realm changes over in; 0 is a realm whose season was running when they came.</summary>
    public static RarityOdds Odds(int season, int from) =>
        from > 0 && season >= from ? RarityOdds.Worlds : RarityOdds.BeforeWorlds;
}
