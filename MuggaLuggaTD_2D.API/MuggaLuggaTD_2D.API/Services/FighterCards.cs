using MuggaLuggaTD_2D.API.DTOs;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// One player's heroes as another player's game is sent them, for a fight (co-op, a siege): what the fight needs of them from their save, and
/// nothing else that player has.
/// </summary>
public static class FighterCards
{
    private const int MostName = 60, MostHeroText = 300_000;

    public static List<CoopFighterDto> Of(UserSaveData? save, IEnumerable<string> heroIds, ICollection<string> bloodied)
    {
        var list = new List<CoopFighterDto>();
        foreach (var id in heroIds)
        {
            var hero = save?.Characters?.FirstOrDefault(c => c?.Id == id);
            if (hero == null) continue;
            // The other PC loads art by these names, and a client wrote them: only a plain asset path goes on.
            hero.CharacterName = Short(hero.CharacterName);
            hero.PrefabAssetLocation = PlainPath(hero.PrefabAssetLocation);
            hero.SpriteLibraryAssetLocation = PlainPath(hero.SpriteLibraryAssetLocation);
            var worn = hero.Equipment?.WornItemIds() ?? new List<string>();
            var items = (save!.InventoryItems ?? new()).Where(i => i?.Id != null && worn.Contains(i.Id)).ToList();
            foreach (var item in items) item.IconAssetPath = PlainPath(item.IconAssetPath);
            var fighter = new CoopFighterDto(hero, items, bloodied.Contains(id));
            // A real hero is some 20 KB. One swollen by hand is not passed on for another PC to choke on.
            if (Newtonsoft.Json.JsonConvert.SerializeObject(fighter).Length <= MostHeroText) list.Add(fighter);
        }
        return list;
    }

    public static string PlainPath(string? path) =>
        path is { Length: > 0 and <= 200 } && !path.Contains("..")
        && path.All(c => char.IsAsciiLetterOrDigit(c) || "/_- .'()&,+".Contains(c)) ? path : "";

    /// <summary>Names a client wrote, cut to a length nobody's screen minds.</summary>
    public static string Short(string? name) => name == null ? "" : name.Length <= MostName ? name : name[..MostName];
}
