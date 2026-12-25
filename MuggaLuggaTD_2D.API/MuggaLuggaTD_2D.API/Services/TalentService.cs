using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;

namespace MuggaLuggaTD_2D.API.Services;

public enum TalentError
{
    None,
    NoSave,
    NoSuchCharacter,
    Refused,
    NothingToUnlearn,
    InsufficientGold,
}

/// <summary>What a learn or a respec left the character with.</summary>
public record TalentOutcome(
    TalentError Error,
    string? Message = null,
    string CharacterId = "",
    Dictionary<string, int>? Talents = null,
    int Points = 0,
    int Unspent = 0,
    long RespecCost = 0,
    long? GoldBalance = null,
    string? Direction = null,
    bool FreeRespecUsed = false)
{
    public bool Succeeded => Error == TalentError.None;
}

/// <summary>
/// The Trainer (design 6c): learning a talent and unlearning them all for gold.
///
/// <para><b>Talents live on the character in the player's save, but only this writes them.</b> Every
/// save is put back to what was stored before it (<see cref="ReconcileTalents"/>), so a client that
/// writes its own ranks loses them at once. That keeps the ranks where every power calculation
/// already reads the roster from — garrisons, raids, sieges — without a second table to join, and
/// needed no migration. Points come from the stored level, the one the save validator clamps.</para>
/// </summary>
public class TalentService
{
    private readonly ApplicationDbContext _context;
    private readonly GoldService _gold;
    private readonly ISessionLog _sessionLog;
    private readonly IGameContentProvider? _content;
    private readonly LetterService? _letters;

    /// <summary>The letter's dedup key: one letter a realm for the redesign (design 19).</summary>
    public const string ResetLetterKey = "talents:reset:19";

    private readonly FirstStepsService? _firstSteps;

    public TalentService(ApplicationDbContext context, GoldService gold, ISessionLog sessionLog,
        IGameContentProvider? content = null, LetterService? letters = null, FirstStepsService? firstSteps = null)
    {
        _firstSteps = firstSteps;
        _context = context;
        _gold = gold;
        _sessionLog = sessionLog;
        _content = content;
        _letters = letters;
    }

    /// <summary>A saved character's class, from its signature (the save holds no class of its own).</summary>
    public static string? ClassOf(JsonObject character, IEnumerable<SignatureDefinition>? signatures)
        => SignatureRules.Find(signatures, ReadString(character["SignatureId"]))?.Class;

    /// <summary>
    /// Unlearns the talents of every character whose ranks this class's tree could not have given (the old
    /// one-tree ids, after the redesign), so their points are free to spend again. Returns each one reset,
    /// with the points it got back.
    /// </summary>
    public static List<(string Name, int Points)> ResetIllegal(JsonNode? save, IEnumerable<SignatureDefinition>? signatures)
    {
        var reset = new List<(string, int)>();
        if (save is not JsonObject root || root["Characters"] is not JsonArray characters) return reset;
        foreach (var c in characters)
        {
            if (c is not JsonObject character) continue;
            var ranks = ReadTalents(character);
            if (ranks.Count == 0) continue;
            if (TalentRules.IsLegal(ranks, LevelOf(character), ClassOf(character, signatures))) continue;
            int points = ranks.Values.Sum();
            WriteTalents(character, new Dictionary<string, int>());
            reset.Add((ReadString(character["CharacterName"]) ?? "A hero", points));
        }
        return reset;
    }

    /// <summary>The letter that tells a player their heroes' talents were given back (once a realm).</summary>
    public static async Task SendResetLetterAsync(LetterService? letters, Guid gameInstanceId, string userId,
        List<(string Name, int Points)> reset)
    {
        if (letters == null || reset.Count == 0) return;
        await letters.SendAsync(gameInstanceId, userId, LetterKind.TalentsReset, DateTime.UtcNow, ResetLetterKey,
            detail: $"{reset.Count}:{reset.Sum(r => r.Points)}");
    }

    /// <summary>
    /// What <paramref name="characterId"/> holds now, read only. The Trainer asks after a learn or respec that never
    /// answered (a timeout, a throw), so its tree shows what the server kept and a second press can't double-spend
    /// (ClickUp T1).
    /// </summary>
    public async Task<TalentOutcome> ReadAsync(Guid gameInstanceId, string userId, string characterId)
    {
        var found = await FindAsync(gameInstanceId, userId, characterId);
        if (found.Error != TalentError.None) return new TalentOutcome(found.Error, found.Message);
        return Describe(characterId, found.Character!, ReadTalents(found.Character!), LevelOf(found.Character!), null);
    }

    /// <summary>
    /// Sets the build <paramref name="characterId"/> follows (ClickUp 12), or turns it off with null, and at once spends
    /// every free point its way (<see cref="TalentDirectionRules.NextRanks"/>). Turning it off keeps what was learnt.
    /// </summary>
    public async Task<TalentOutcome> SetDirectionAsync(Guid gameInstanceId, string userId, string characterId, string? directionId)
    {
        var found = await FindAsync(gameInstanceId, userId, characterId);
        if (found.Error != TalentError.None) return new TalentOutcome(found.Error, found.Message);

        var (row, root, character) = (found.Row!, found.Root!, found.Character!);
        long level = LevelOf(character);
        string? className = ClassOf(character, _content?.Signatures);
        if (string.IsNullOrWhiteSpace(directionId)) directionId = null;

        var why = TalentDirectionRules.WhyNotFollow(directionId, className);
        if (why != null)
        {
            _sessionLog.Log("TALENT-DIRECTION-REFUSE", $"user={userId} char={characterId} direction={directionId} why={why}");
            return new TalentOutcome(TalentError.Refused, why);
        }

        await ResetIfIllegalAsync(gameInstanceId, userId, root, character, level, className);
        WriteDirection(character, directionId);
        var learnt = Follow(character, level, className);
        row.GameData = root.ToJsonString();
        row.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        var ranks = ReadTalents(character);
        _sessionLog.Log("TALENT-DIRECTION", $"user={userId} char={characterId} direction={directionId ?? "off"} learnt={string.Join(",", learnt)} spent={TalentRules.Spent(ranks)}/{TalentRules.PointsFor(level)}");
        // A point spent by the direction is the Guided Path's 2.4 as much as one spent by hand.
        if (learnt.Count > 0 && _firstSteps != null) await _firstSteps.RecordAsync(gameInstanceId, userId, GuidedPathRules.Talent);
        return Describe(characterId, character, ranks, level, null);
    }

    /// <summary>
    /// Spends the free points of every character in <paramref name="save"/> that follows a direction (after a save
    /// raised a level, say). Returns each hero that learnt something, with the ranks, in order.
    /// </summary>
    public static List<(string Name, List<string> Learnt)> FollowDirections(JsonNode? save, IEnumerable<SignatureDefinition>? signatures)
    {
        var followed = new List<(string, List<string>)>();
        if (save is not JsonObject root || root["Characters"] is not JsonArray characters) return followed;
        foreach (var c in characters)
        {
            if (c is not JsonObject character || ReadDirection(character) == null) continue;
            var learnt = Follow(character, LevelOf(character), ClassOf(character, signatures));
            if (learnt.Count > 0) followed.Add((ReadString(character["CharacterName"]) ?? "A hero", learnt));
        }
        return followed;
    }

    /// <summary>The ranks the character's direction learns now, written onto it; empty when it follows none.</summary>
    private static List<string> Follow(JsonObject character, long level, string? className)
    {
        var ranks = ReadTalents(character);
        var learnt = TalentDirectionRules.NextRanks(ranks, level, className, ReadDirection(character));
        if (learnt.Count == 0) return learnt;
        foreach (var id in learnt) ranks[id] = TalentRules.RankOf(ranks, id) + 1;
        WriteTalents(character, ranks);
        return learnt;
    }

    /// <summary>One rank of <paramref name="nodeId"/> for <paramref name="characterId"/>.</summary>
    public async Task<TalentOutcome> LearnAsync(Guid gameInstanceId, string userId, string characterId, string nodeId)
    {
        var found = await FindAsync(gameInstanceId, userId, characterId);
        if (found.Error != TalentError.None) return new TalentOutcome(found.Error, found.Message);

        var (row, root, character) = (found.Row!, found.Root!, found.Character!);
        long level = LevelOf(character);
        string? className = ClassOf(character, _content?.Signatures);
        var ranks = await ResetIfIllegalAsync(gameInstanceId, userId, root, character, level, className);

        var why = TalentRules.WhyNot(ranks, level, nodeId, className);
        if (why != null)
        {
            _sessionLog.Log("TALENT-REFUSE", $"user={userId} char={characterId} node={nodeId} level={level} why={why}");
            return new TalentOutcome(TalentError.Refused, why);
        }

        ranks[nodeId] = TalentRules.RankOf(ranks, nodeId) + 1;
        WriteTalents(character, ranks);
        row.GameData = root.ToJsonString();
        row.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        _sessionLog.Log("TALENT-LEARN", $"user={userId} char={characterId} node={nodeId} rank={ranks[nodeId]} spent={TalentRules.Spent(ranks)}/{TalentRules.PointsFor(level)}");
        // The Guided Path's 2.4: a respec later does not undo it.
        if (_firstSteps != null) await _firstSteps.RecordAsync(gameInstanceId, userId, GuidedPathRules.Talent);
        return Describe(characterId, character, ranks, level, null);
    }

    /// <summary>
    /// A planned run of ranks for <paramref name="characterId"/> (Trainer 2: plan, then confirm), one entry per rank,
    /// in the order they were planned. Each is checked with <see cref="TalentRules.WhyNot"/> against the ranks before it,
    /// as if learnt one at a time, and the save is written once: <b>all or none</b>, so a plan is never half confirmed.
    /// </summary>
    public async Task<TalentOutcome> LearnManyAsync(Guid gameInstanceId, string userId, string characterId, IReadOnlyList<string>? nodeIds)
    {
        if (nodeIds == null || nodeIds.Count == 0)
            return new TalentOutcome(TalentError.Refused, "Nothing is planned.");
        if (nodeIds.Count > MaxPlanRanks)
            return new TalentOutcome(TalentError.Refused, "That is more ranks than any hero has points for.");

        var found = await FindAsync(gameInstanceId, userId, characterId);
        if (found.Error != TalentError.None) return new TalentOutcome(found.Error, found.Message);

        var (row, root, character) = (found.Row!, found.Root!, found.Character!);
        long level = LevelOf(character);
        string? className = ClassOf(character, _content?.Signatures);
        var ranks = await ResetIfIllegalAsync(gameInstanceId, userId, root, character, level, className);

        // On a copy: a refusal part way leaves the stored talents exactly as they were.
        var planned = new Dictionary<string, int>(ranks);
        foreach (var nodeId in nodeIds)
        {
            var why = TalentRules.WhyNot(planned, level, nodeId, className);
            if (why != null)
            {
                _sessionLog.Log("TALENT-REFUSE", $"user={userId} char={characterId} plan={string.Join(",", nodeIds)} at={nodeId} level={level} why={why}");
                return new TalentOutcome(TalentError.Refused, why);
            }
            planned[nodeId] = TalentRules.RankOf(planned, nodeId) + 1;
        }

        WriteTalents(character, planned);
        row.GameData = root.ToJsonString();
        row.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        _sessionLog.Log("TALENT-LEARN", $"user={userId} char={characterId} plan={string.Join(",", nodeIds)} spent={TalentRules.Spent(planned)}/{TalentRules.PointsFor(level)}");
        // The Guided Path's 2.4, as a single learn records it.
        if (_firstSteps != null) await _firstSteps.RecordAsync(gameInstanceId, userId, GuidedPathRules.Talent);
        return Describe(characterId, character, planned, level, null);
    }

    /// <summary>A guard on the plan's length: more ranks than any level gives points for is never a real plan.</summary>
    public const int MaxPlanRanks = 200;

    /// <summary>
    /// Unlearns every talent, for <see cref="TalentRules.RespecCost(long, bool)"/> gold. All or nothing. The one free respec a season
    /// from level 40 is marked on the hero instead of paid for.
    /// </summary>
    public async Task<TalentOutcome> RespecAsync(Guid gameInstanceId, string userId, string characterId)
    {
        var found = await FindAsync(gameInstanceId, userId, characterId);
        if (found.Error != TalentError.None) return new TalentOutcome(found.Error, found.Message);

        var (row, root, character) = (found.Row!, found.Root!, found.Character!);
        long level = LevelOf(character);
        string? className = ClassOf(character, _content?.Signatures);
        var ranks = await ResetIfIllegalAsync(gameInstanceId, userId, root, character, level, className);
        if (TalentRules.Spent(ranks) == 0)
            return new TalentOutcome(TalentError.NothingToUnlearn, "There is nothing to unlearn.");

        // The save is changed first and the gold spent second: the spend is what saves both, in one
        // write, and a refused spend returns before anything is saved.
        WriteTalents(character, new Dictionary<string, int>());
        // A hero following a direction spends again at once, its way: a change of direction and a respec rebuild it.
        var relearnt = Follow(character, level, className);
        long cost = TalentRules.RespecCost(level, ReadFreeRespecUsed(character));
        if (cost == 0) WriteFreeRespecUsed(character, true);
        row.GameData = root.ToJsonString();
        row.UpdatedAt = DateTime.UtcNow;

        if (cost == 0)
        {
            // The purse refuses a spend of nothing, and it is the spend that saves the hero below: this one saves itself.
            await _context.SaveChangesAsync();
            LogRespec(userId, characterId, character, ranks, cost, relearnt);
            return Describe(characterId, character, ReadTalents(character), level, null);
        }

        var spent = await _gold.SpendAsync(gameInstanceId, userId, cost, $"respec:{characterId}");
        if (!spent.Succeeded)
            return new TalentOutcome(TalentError.InsufficientGold, spent.Message);

        LogRespec(userId, characterId, character, ranks, cost, relearnt);
        return Describe(characterId, character, ReadTalents(character), level, spent.Balance);
    }

    private void LogRespec(string userId, string characterId, JsonObject character, Dictionary<string, int> refunded, long cost, List<string> relearnt)
        => _sessionLog.Log("TALENT-RESPEC", $"user={userId} char={characterId} refunded={TalentRules.Spent(refunded)} gold={cost}" +
            (relearnt.Count > 0 ? $" direction={ReadDirection(character)} relearnt={string.Join(",", relearnt)}" : ""));

    /// <summary>
    /// Puts every character's talents in <paramref name="save"/> back to what <paramref name="storedJson"/>
    /// (the save before this one) held. A character the stored save does not have learns nothing. One this save leaves out is
    /// remembered (<see cref="Kept"/>), so leaving a hero out and bringing them back is no free respec.
    /// Returns how many characters' talents had to be corrected.
    /// </summary>
    public static int ReconcileTalents(JsonNode? save, string? storedJson)
    {
        if (save is not JsonObject root) return 0;
        var characters = root["Characters"] as JsonArray ?? new JsonArray();   // a save with no roster leaves everyone out

        var stored = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        var directions = new Dictionary<string, string?>(StringComparer.Ordinal);
        var freeUsed = new HashSet<string>(StringComparer.Ordinal);
        var levels = new Dictionary<string, long>(StringComparer.Ordinal);
        try
        {
            if (!string.IsNullOrWhiteSpace(storedJson)
                && JsonNode.Parse(storedJson) is JsonObject old)
            {
                foreach (var (id, o) in StoredHeroes(old))
                    {
                        stored[id] = ReadTalents(o);
                        directions[id] = ReadDirection(o);
                        if (ReadFreeRespecUsed(o)) freeUsed.Add(id); else freeUsed.Remove(id);
                        levels[id] = HeroLevels.Number(o["Level"]) ?? 1;
                    }
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // An unreadable stored save holds no talents to keep.
        }

        int corrected = 0;
        foreach (var c in characters)
        {
            if (c is not JsonObject character) continue;
            var id = ReadString(character["Id"]) ?? string.Empty;
            var keep = stored.TryGetValue(id, out var ranks) ? ranks : new Dictionary<string, int>();
            var direction = directions.TryGetValue(id, out var d) ? d : null;
            if (!SameRanks(ReadTalents(character), keep) || ReadDirection(character) != direction
                || ReadFreeRespecUsed(character) != freeUsed.Contains(id)) corrected++;
            WriteTalents(character, keep);
            // The direction too: it spends points, so only POST talents/direction sets it.
            WriteDirection(character, direction);
            // And the free respec's mark: a save that dropped it would be given another.
            WriteFreeRespecUsed(character, freeUsed.Contains(id));
        }

        var here = characters.OfType<JsonObject>().Select(c => ReadString(c["Id"])).ToHashSet(StringComparer.Ordinal);
        var kept = new JsonObject();
        foreach (var (id, ranks) in stored)
        {
            if (here.Contains(id) || (ranks.Count == 0 && !freeUsed.Contains(id))) continue;
            var one = new JsonObject { ["Level"] = levels[id] };
            WriteTalents(one, ranks);
            WriteDirection(one, directions[id]);
            WriteFreeRespecUsed(one, freeUsed.Contains(id));
            kept[id] = one;
        }
        if (kept.Count > 0) root[Kept] = kept; else root.Remove(Kept);
        return corrected;
    }

    /// <summary>
    /// In the save, by hero: the level, talents, direction and free respec's mark of heroes a save left out. Written only from the
    /// stored save (<see cref="ReconcileTalents"/>), and forgotten at the season's reset.
    /// </summary>
    public const string Kept = "TalentsKept";

    /// <summary>Every hero a stored save knows: those left out of it first, so one who is in it counts as they are there.</summary>
    internal static IEnumerable<(string Id, JsonObject Hero)> StoredHeroes(JsonObject save)
    {
        if (save[Kept] is JsonObject kept)
            foreach (var (id, node) in kept)
                if (node is JsonObject one) yield return (id, one);
        if (save["Characters"] is JsonArray characters)
            foreach (var hero in characters.OfType<JsonObject>())
                if (ReadString(hero["Id"]) is string id) yield return (id, hero);
    }

    // -----------------------------------------------------------------

    /// <summary>
    /// The character's ranks, after unlearning the whole roster's old-tree talents if they hold any (and
    /// saving that, and sending the letter). A respec of old ranks would otherwise charge for a reset the
    /// redesign owes them.
    /// </summary>
    private async Task<Dictionary<string, int>> ResetIfIllegalAsync(Guid gameInstanceId, string userId, JsonObject root,
        JsonObject character, long level, string? className)
    {
        var ranks = ReadTalents(character);
        if (TalentRules.IsLegal(ranks, level, className)) return ranks;

        var reset = ResetIllegal(root, _content?.Signatures);
        if (reset.Count > 0)
        {
            var row = await _context.PlayerGameData
                .FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
            if (row != null)
            {
                row.GameData = root.ToJsonString();
                row.UpdatedAt = DateTime.UtcNow;
                await _context.SaveChangesAsync();
            }
            _sessionLog.Log("TALENT-RESET", $"user={userId} heroes={reset.Count} points={reset.Sum(r => r.Points)}");
            await SendResetLetterAsync(_letters, gameInstanceId, userId, reset);
        }
        return ReadTalents(character);
    }

    private record Found(TalentError Error, string? Message,
        Models.PlayerGameData? Row = null, JsonObject? Root = null, JsonObject? Character = null);

    private async Task<Found> FindAsync(Guid gameInstanceId, string userId, string characterId)
    {
        var row = await _context.PlayerGameData
            .FirstOrDefaultAsync(p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
        if (row == null) return new Found(TalentError.NoSave, "No saved roster in this realm yet.");

        JsonObject? root;
        try { root = JsonNode.Parse(row.GameData) as JsonObject; }
        catch (System.Text.Json.JsonException) { root = null; }

        if (root?["Characters"] is not JsonArray characters)
            return new Found(TalentError.NoSave, "No saved roster in this realm yet.");

        var character = characters.OfType<JsonObject>()
            .FirstOrDefault(c => string.Equals(ReadString(c["Id"]), characterId, StringComparison.Ordinal));
        if (character == null)
            return new Found(TalentError.NoSuchCharacter, "That character is not in your roster.");

        return new Found(TalentError.None, null, row, root, character);
    }

    private TalentOutcome Describe(string characterId, JsonObject character, Dictionary<string, int> ranks, long level, long? gold)
        => new TalentOutcome(TalentError.None, null, characterId, ranks,
            TalentRules.PointsFor(level), TalentRules.Spendable(ranks, level, ClassOf(character, _content?.Signatures) ?? ""), TalentRules.RespecCost(level, ReadFreeRespecUsed(character)), gold,
            ReadDirection(character), ReadFreeRespecUsed(character));

    /// <summary>The direction the character follows (ClickUp 12), or null.</summary>
    public static string? ReadDirection(JsonObject character)
    {
        var id = ReadString(character["TalentDirection"]);
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }

    private static void WriteDirection(JsonObject character, string? directionId)
    {
        if (directionId == null) character.Remove("TalentDirection");
        else character["TalentDirection"] = directionId;
    }

    /// <summary>Whether the character took this season's free respec (level-40-talents, D6).</summary>
    public static bool ReadFreeRespecUsed(JsonObject character)
        => character["FreeRespecUsed"] is JsonValue value && value.TryGetValue<bool>(out var used) && used;

    internal static void WriteFreeRespecUsed(JsonObject character, bool used)
    {
        if (used) character["FreeRespecUsed"] = true;
        else character.Remove("FreeRespecUsed");
    }

    public static Dictionary<string, int> ReadTalents(JsonObject character)
    {
        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        if (character["Talents"] is not JsonObject talents) return ranks;
        foreach (var entry in talents)
        {
            if (entry.Value is JsonValue v && v.TryGetValue<int>(out var rank) && rank > 0)
                ranks[entry.Key] = rank;
            else if (entry.Value is JsonValue d && d.TryGetValue<double>(out var real) && real >= 1)
                ranks[entry.Key] = (int)real;
        }
        return ranks;
    }

    private static void WriteTalents(JsonObject character, Dictionary<string, int> ranks)
    {
        var node = new JsonObject();
        foreach (var entry in ranks.Where(e => e.Value > 0).OrderBy(e => e.Key, StringComparer.Ordinal))
            node[entry.Key] = entry.Value;
        character["Talents"] = node;
    }

    private static bool SameRanks(Dictionary<string, int> a, Dictionary<string, int> b)
        => a.Count == b.Count && a.All(e => b.TryGetValue(e.Key, out var r) && r == e.Value);

    private static long LevelOf(JsonObject character)
    {
        if (character["Level"] is JsonValue v)
        {
            if (v.TryGetValue<long>(out var level)) return Math.Clamp(level, 1, CharacterProgression.MaxLevel);
            if (v.TryGetValue<double>(out var real)) return Math.Clamp((long)real, 1, CharacterProgression.MaxLevel);
        }
        return 1;
    }

    private static string? ReadString(JsonNode? node)
        => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
