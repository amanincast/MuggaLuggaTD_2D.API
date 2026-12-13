using System.Text.Json.Nodes;
using Enums;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// Takes off worn gear its hero's class can't use (Mike, 2026-12-12). Class gear (2.20.0) first let a piece already worn stay
/// until swapped; this ends that for everyone at once. The pieces go back to the stash, nothing is lost, and each player gets
/// one letter a realm (<see cref="LetterKind.GearTakenOff"/>).
///
/// <para>Run once, at a release, with the API stopped and the minimum client version raised, so a game still open can't write
/// its old save back:</para>
/// <code>
/// take-off-wrong-gear --dry-run    what would come off, changing nothing
/// take-off-wrong-gear              take it off and write the letters
/// </code>
/// <para>Safe to run again: a second run finds nothing to take off.</para>
/// </summary>
public static class WrongClassGear
{
    public const string Command = "take-off-wrong-gear";

    /// <summary>One letter a player a realm.</summary>
    public const string LetterKey = "gear:wrong-class";

    /// <summary>A piece that came off: whose it was and what.</summary>
    public record TakenOff(string HeroId, string HeroName, string Slot, string ItemId, string ItemName);

    /// <summary>
    /// Empties every slot holding a piece the hero's class can't use, in place. A piece or a class the content does not know
    /// stays on, as <see cref="GearClassRules.CanWear"/> never locks out the unknown.
    /// </summary>
    /// <param name="unknown">Gathers the worn pieces the content does not name, so a run can say what it could not judge.</param>
    public static List<TakenOff> TakeOff(JsonNode? save, IGameContentProvider content, ICollection<string>? unknown = null)
    {
        var off = new List<TakenOff>();
        if (save is not JsonObject root || root["Characters"] is not JsonArray heroes || root["InventoryItems"] is not JsonArray inventory)
            return off;

        var items = new Dictionary<string, JsonObject>();
        foreach (var item in inventory.OfType<JsonObject>())
            if (Text(item["Id"]) is { Length: > 0 } id) items.TryAdd(id, item);

        foreach (var hero in heroes.OfType<JsonObject>())
        {
            if (hero["Equipment"] is not JsonObject slots) continue;
            string? heroClass = StewardBonusRules.ClassOf(
                new CharacterSaveData { SignatureId = Text(hero["SignatureId"]), LinkName = Text(hero["LinkName"]) },
                content.Signatures, content.RecruitSheets);

            foreach (string slot in slots.Select(s => s.Key).ToList())
            {
                if (Text(slots[slot]) is not { Length: > 0 } itemId || !items.TryGetValue(itemId, out var item)) continue;
                string? name = Text(item["ItemName"]);
                var template = content.DroppableItems.FirstOrDefault(t => t.ItemName == name && t.ItemType == TypeOf(item["ItemType"]));
                if (template == null) unknown?.Add(name ?? itemId);
                if (GearClassRules.CanWear(template?.Classes, heroClass)) continue;

                slots[slot] = null;
                item["EquippedByCharacterId"] = null;
                off.Add(new TakenOff(Text(hero["Id"]) ?? "", Text(hero["CharacterName"]) ?? "A hero", slot, itemId, name ?? ""));
            }
        }
        return off;
    }

    /// <summary>
    /// Every stored save in every realm, and a letter to each player who lost a piece, all in one write. Returns what came
    /// off, by player; <paramref name="dryRun"/> changes nothing.
    /// </summary>
    public static async Task<List<(PlayerGameData Save, List<TakenOff> Off)>> RunAsync(
        ApplicationDbContext db, IGameContentProvider content, DateTime now, bool dryRun, ICollection<string>? unknown = null)
    {
        var done = new List<(PlayerGameData, List<TakenOff>)>();
        foreach (var row in await db.PlayerGameData.ToListAsync())
        {
            var save = JsonNode.Parse(row.GameData);
            var off = TakeOff(save, content, unknown);
            if (off.Count == 0) continue;
            done.Add((row, off));
            if (dryRun) continue;

            row.GameData = save!.ToJsonString();
            var letter = await db.Letters.FirstOrDefaultAsync(l =>
                l.UserId == row.UserId && l.GameInstanceId == row.GameInstanceId && l.DedupKey == LetterKey);
            if (letter == null)
            {
                letter = new Letter { GameInstanceId = row.GameInstanceId, UserId = row.UserId, DedupKey = LetterKey };
                db.Letters.Add(letter);
            }
            letter.Kind = nameof(LetterKind.GearTakenOff);
            letter.OccurredAt = now;
            letter.ReadAt = null;
            letter.Detail = $"{off.Count}:{off.Select(o => o.HeroId).Distinct().Count()}";
        }
        if (!dryRun) await db.SaveChangesAsync();
        return done;
    }

    public static async Task<int> RunFromCommandLineAsync(IServiceProvider services, string[] args)
    {
        bool dryRun = args.Contains("--dry-run");
        using var scope = services.CreateScope();
        var unknown = new List<string>();
        var done = await RunAsync(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>(),
            scope.ServiceProvider.GetRequiredService<IGameContentProvider>(), DateTime.UtcNow, dryRun, unknown);

        foreach (var (save, off) in done)
            Console.WriteLine($"  realm {save.GameInstanceId}  player {save.UserId}  {off.Count} piece(s) off {off.Select(o => o.HeroId).Distinct().Count()} hero(es)");
        Console.WriteLine($"{(dryRun ? "Would take off" : "Took off")} {done.Sum(d => d.Off.Count)} piece(s) in {done.Count} save(s).");
        if (unknown.Count > 0) Console.WriteLine($"Left on, unknown to the content: {string.Join(", ", unknown.Distinct())}.");
        return 0;
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static ItemTypes? TypeOf(JsonNode? node) =>
        node is not JsonValue value ? null
        : value.TryGetValue(out int number) ? (ItemTypes)number
        : value.TryGetValue(out string? name) && Enum.TryParse<ItemTypes>(name, out var type) ? type : null;
}
