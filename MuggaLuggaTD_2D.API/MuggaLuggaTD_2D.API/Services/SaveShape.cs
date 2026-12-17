using System.Collections;
using System.Text.Json.Nodes;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// Makes a save mean one thing to everyone who reads it.
///
/// <para>It is checked as JSON by exact names (<see cref="PlayerSaveValidator"/>, <see cref="HeroLevels"/>, the ledger, the season's
/// reset) and read for power through Newtonsoft, which takes a name in any case, a number written as text, and
/// <c>$values</c> and <c>$ref</c>. A save with "level" beside "Level", or a second roster called "characters", would pass every
/// check as one thing and fight as another. The game writes none of these.</para>
/// </summary>
public static class SaveShape
{
    /// <summary>
    /// Takes out every second spelling of a name the save's types have, and writes each hero's level and experience as whole
    /// numbers. Names the types do not have are other systems' (the Field Guide) and stay. Throws when the save cannot be
    /// what it says it is: see <see cref="IsUnreadable"/>.
    /// </summary>
    public static void Tidy(JsonNode? save)
    {
        Tidy(save, typeof(UserSaveData));
        if ((save as JsonObject)?["Characters"] is not JsonArray heroes) return;
        foreach (var hero in heroes.OfType<JsonObject>())
            foreach (var number in new[] { "Level", "CurrentExperience" })
                if (hero[number] is { } written) hero[number] = HeroLevels.Number(written) ?? 0;
    }

    /// <summary>Whether reading a save failed for what is in it (a name given twice, a list that is none) rather than for a fault of ours.</summary>
    public static bool IsUnreadable(Exception ex) =>
        ex is System.Text.Json.JsonException or FormatException or ArgumentException or InvalidOperationException;

    private static void Tidy(JsonNode? node, Type type)
    {
        if (node == null || type == typeof(string) || type.IsValueType) return;

        if (typeof(IDictionary).IsAssignableFrom(type))
        {
            if (node is not JsonObject entries) throw new FormatException("A table in the save is none.");
            foreach (var key in entries.Select(e => e.Key).Where(k => k.StartsWith('$')).ToList()) entries.Remove(key);
            return;
        }
        if (typeof(IEnumerable).IsAssignableFrom(type))
        {
            if (node is not JsonArray list) throw new FormatException("A list in the save is none.");
            var of = type.GetGenericArguments()[0];
            foreach (var entry in list) Tidy(entry, of);
            return;
        }
        if (node is not JsonObject named) throw new FormatException($"A {type.Name} in the save is none.");
        var known = type.GetProperties().ToDictionary(p => p.Name, p => p.PropertyType, StringComparer.Ordinal);
        foreach (var key in named.Select(p => p.Key).ToList())
        {
            if (known.TryGetValue(key, out var its)) Tidy(named[key], its);
            else if (key.StartsWith('$') || known.Keys.Contains(key, StringComparer.OrdinalIgnoreCase)) named.Remove(key);
        }
    }
}
