using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.DTOs;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// One player's heroes as another player's game is sent them, for a fight (co-op, a siege): what the fight needs of them from their save, and
/// nothing else that player has. A save is its player's to write, so what is not theirs to choose, how fast and how tough a hero is, comes from
/// the content.
/// </summary>
public static class FighterCards
{
    private const int MostName = 60, MostHeroText = 300_000;

    public static List<CoopFighterDto> Of(UserSaveData? save, IEnumerable<string> heroIds, ICollection<string> bloodied,
        IReadOnlyDictionary<string, HeroTemplate> templates)
    {
        var list = new List<CoopFighterDto>();
        foreach (var id in heroIds)
        {
            var hero = save?.Characters?.FirstOrDefault(c => c?.Id == id);
            if (hero == null) continue;
            // The other PC loads art by these names, and a client wrote them: only a plain asset path goes on.
            hero.CharacterName = Short(hero.CharacterName);
            hero.TypeName = Short(hero.TypeName);
            AsContentHasIt(hero, templates);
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

    private static void AsContentHasIt(CharacterSaveData hero, IReadOnlyDictionary<string, HeroTemplate> templates)
    {
        // Every picked upgrade ends with its run, and a kit is built from the roll: what a save still says of either is old, or made up.
        foreach (var ability in hero.Abilities ?? new()) ability?.AppliedUpgrades?.Clear();
        hero.LevelScaling = null;
        hero.DamageTaken = 0;
        hero.TalentDirection = null;

        var template = hero.LinkName == null ? null : templates.GetValueOrDefault(hero.LinkName);
        // One the content no longer has keeps its own, up to the best there is.
        float? speed = template?.Speed ?? Least(hero.MovementSpeed?.BaseValue, templates.Values.Max(t => t.Speed));
        long? health = template?.BaseHealth ?? Least(hero.MaxHealth?.BaseValue, templates.Values.Select(t => (long?)t.HealthAt(Math.Max(1, hero.Level))).Max());
        hero.MovementSpeed = speed == null ? null : new ModifiablePropertySaveData<float?> { BaseValue = speed, AdjustedBaseValue = speed };
        if (template != null) health = template.HealthAt(Math.Max(1, hero.Level));
        hero.MaxHealth = health == null ? null : new ModifiablePropertySaveData<long?> { BaseValue = health, AdjustedBaseValue = health };
    }

    private static T? Least<T>(T? a, T? b) where T : struct, IComparable<T> => a == null || b == null ? a ?? b : a.Value.CompareTo(b.Value) < 0 ? a : b;

    public static string PlainPath(string? path) =>
        path is { Length: > 0 and <= 200 } && !path.Contains("..")
        && path.All(c => char.IsAsciiLetterOrDigit(c) || "/_- .'()&,+".Contains(c)) ? path : "";

    /// <summary>Names a client wrote, cut to a length nobody's screen minds.</summary>
    public static string Short(string? name) => name == null ? "" : name.Length <= MostName ? name : name[..MostName];
}
