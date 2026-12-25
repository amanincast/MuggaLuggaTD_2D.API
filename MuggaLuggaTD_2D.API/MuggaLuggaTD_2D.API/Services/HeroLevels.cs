using System.Text.Json.Nodes;
using MuggaLuggaTD.Shared.Gameplay;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>A hero that held more than its player was paid, as it was and as it is now.</summary>
public sealed record LoweredHero(string Id, long Level, long Experience, long ToLevel, long ToExperience);

/// <summary>
/// A saved hero's level, and everything in the save that follows from it.
///
/// <para>The client writes levels, so after a full reset a changed game could put last season's back. Permanent experience
/// comes only from what the server pays, which <see cref="GoldService.AddExperienceAsync"/> counts, so
/// <b>no hero may hold more than its player was paid in all</b>. Each is held to the whole sum, not to a share of it, and
/// time plays no part: however fast somebody levels, the server has paid for it (Mike, 2026-12-16).</para>
/// </summary>
public static class HeroLevels
{
    /// <summary>
    /// The heroes in <paramref name="save"/> that hold more than <paramref name="held"/>, the most their player was paid that can
    /// still be held under the realm's <paramref name="cap"/> (<see cref="CharacterProgression.MostHeld"/>); with
    /// <paramref name="enforce"/> each is put down to what that buys, and every hero's health is written as its level's:
    /// the server prices power from the saved health, so the client's word for it would be worth a level.
    /// </summary>
    public static List<LoweredHero> HoldTo(JsonNode? save, long held, long cap, IReadOnlyDictionary<string, HeroTemplate>? templates, bool enforce = true)
    {
        var lowered = new List<LoweredHero>();
        if (save is not JsonObject root || root["Characters"] is not JsonArray characters) return lowered;

        foreach (var node in characters)
        {
            if (node is not JsonObject hero) continue;
            long level = Math.Clamp(Number(hero["Level"]) ?? 1, 1, cap);
            // A debt of experience would pay for levels. At the cap there is none to hold.
            long experience = CharacterProgression.IsAtCap(level, cap) ? 0 : Math.Max(0, Number(hero["CurrentExperience"]) ?? 0);
            if (experience <= held - CharacterProgression.CumulativeExperienceFor(level))
            {
                if (enforce) SetHealth(hero, level, templates);
                continue;
            }

            long to = CharacterProgression.LevelFor(held, cap, out long left);
            lowered.Add(new LoweredHero(Text(hero["Id"]) ?? "", level, experience, to, left));
            if (enforce) SetLevel(hero, to, left, templates);
        }
        return lowered;
    }

    /// <summary>
    /// A hero's level only rises, but for the season's reset and what the server itself puts down (<see cref="HoldTo"/>, the realm's
    /// cap). A save that has one lower than the stored save is put back to it: a level lowered and raised again would unlearn every
    /// talent for nothing. Before those two, which still have the last word. Returns how many were put back.
    /// </summary>
    public static int KeepLevels(JsonNode? save, string? storedJson, IReadOnlyDictionary<string, HeroTemplate>? templates)
    {
        if (save is not JsonObject root || root["Characters"] is not JsonArray characters || string.IsNullOrWhiteSpace(storedJson)) return 0;
        JsonObject? old;
        try { old = JsonNode.Parse(storedJson) as JsonObject; }
        catch (System.Text.Json.JsonException) { return 0; }
        if (old == null) return 0;

        var stored = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var (id, hero) in TalentService.StoredHeroes(old)) stored[id] = hero;
        int put = 0;
        foreach (var hero in characters.OfType<JsonObject>())
        {
            if (Text(hero["Id"]) is not { } id || !stored.TryGetValue(id, out var was)) continue;
            long level = Number(was["Level"]) ?? 1;
            if ((Number(hero["Level"]) ?? 1) >= level) continue;
            SetLevel(hero, level, Math.Max(0, Number(was["CurrentExperience"]) ?? 0), templates);
            put++;
        }
        return put;
    }

    /// <summary>
    /// Puts a saved hero at a level, with the health of it.
    /// </summary>
    public static void SetLevel(JsonObject hero, long level, long experience, IReadOnlyDictionary<string, HeroTemplate>? templates)
    {
        hero["Level"] = level;
        hero["CurrentExperience"] = experience;
        hero["RequiredExperienceToLevel"] = CharacterProgression.RequiredExperienceFor(level);
        hero["DamageTaken"] = 0;
        SetHealth(hero, level, templates);
    }

    /// <summary>
    /// The health the game gives this hero at <paramref name="level"/> (GameCharacter.ApplyClassHealthForLevel). One whose
    /// template content no longer has is given the weakest hero's rather than left with what the save says.
    /// </summary>
    private static void SetHealth(JsonObject hero, long level, IReadOnlyDictionary<string, HeroTemplate>? templates)
    {
        if (templates == null || templates.Count == 0) return;
        long health = Text(hero["LinkName"]) is { } link && templates.TryGetValue(link, out var template)
            ? template.HealthAt(level)
            : templates.Values.Min(t => t.HealthAt(level));
        hero["MaxHealth"] = new JsonObject { ["BaseValue"] = health, ["AdjustedBaseValue"] = health };
    }

    /// <summary>
    /// Unlearns the talents of lowered heroes that their level no longer pays for or opens: at 39 the points of a level 40 hero's
    /// fourth tier may still be earned, but the tier is shut. After the stored talents are put back
    /// and before <see cref="TalentService.ResetIllegal"/>, whose letter says the trees were redesigned.
    /// </summary>
    public static void DropUnpaidTalents(JsonNode? save, IReadOnlyCollection<LoweredHero> lowered, IEnumerable<SignatureDefinition>? signatures)
    {
        if (lowered.Count == 0 || save is not JsonObject root || root["Characters"] is not JsonArray characters) return;
        var ids = lowered.GroupBy(h => h.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Min(h => h.ToLevel), StringComparer.Ordinal);
        foreach (var node in characters)
            if (node is JsonObject hero && Text(hero["Id"]) is { } id && ids.TryGetValue(id, out long level)
                && !TalentRules.IsLegal(TalentService.ReadTalents(hero), level, TalentService.ClassOf(hero, signatures) ?? ""))
                hero["Talents"] = new JsonObject();
    }

    /// <summary>A whole number, also when it was written as 25.0 or "25".</summary>
    internal static long? Number(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<string>(out var text))
            return double.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var read) ? Whole(read) : null;
        if (value.TryGetValue<long>(out var whole)) return whole;
        if (value.TryGetValue<int>(out var small)) return small;   // a node made in code, not read from text
        return value.TryGetValue<double>(out var real) ? Whole(real) : null;
    }

    private static long? Whole(double real) =>
        double.IsNaN(real) ? null : real >= long.MaxValue ? long.MaxValue : real <= long.MinValue ? long.MinValue : (long)real;

    internal static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
