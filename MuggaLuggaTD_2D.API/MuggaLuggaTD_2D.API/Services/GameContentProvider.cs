using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Abilities.Models;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using Newtonsoft.Json;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// Serves the game's authoritative content data (character/ability/item/... definitions) to clients.
///
/// The content ships as JSON files under <c>GameContent/</c> and is read once at startup into an
/// immutable snapshot with a version hash. Clients pull the snapshot after authenticating so every
/// player in an instance runs identical data, and so balance changes ship without a client rebuild.
/// </summary>
public interface IGameContentProvider
{
    /// <summary>Stable hash of the current content set. Changes whenever any document changes.</summary>
    string Version { get; }

    /// <summary>All content documents, keyed by document name (e.g. "CharacterData").</summary>
    IReadOnlyDictionary<string, JsonNode> Documents { get; }

    /// <summary>
    /// Ability definitions, parsed once from AbilityData. PvP power resolution needs these to
    /// re-derive each saved ability's damage, and content is immutable for the process lifetime.
    /// </summary>
    IReadOnlyCollection<GameAbility> AbilityTemplates { get; }

    /// <summary>Run length and enemy scaling, from SurvivalData. Drives the PvE reward budget.</summary>
    RunTuning RunTuning { get; }

    /// <summary>Droppable base items, from ItemData. The pool PvE rewards roll from.</summary>
    IReadOnlyList<ItemTemplate> DroppableItems { get; }

    /// <summary>
    /// Materials, from MaterialData. A cleared run pays these into the player's wallet, so the
    /// server has to know which ones exist rather than taking the client's word for it.
    /// </summary>
    IReadOnlyList<MaterialTemplate> Materials { get; }

    /// <summary>
    /// Signature definitions, from SignatureData. A character is a class, a signature and an
    /// affinity; the server needs the same definitions the client builds its kit from.
    /// </summary>
    IReadOnlyList<SignatureDefinition> Signatures { get; }

    /// <summary>
    /// The character sheets the Tavern may put a recruit on, and the roll each ships with for the
    /// starting roster. Read from CharacterData's allies - design doc 05 §6 turns those into sheets
    /// tagged by class rather than finished characters, and this reads them either way.
    /// </summary>
    IReadOnlyList<RecruitSheet> RecruitSheets { get; }

    /// <summary>Each hero template's class, health and growth, by link name: what a hero's health at a level comes from.</summary>
    IReadOnlyDictionary<string, HeroTemplate> HeroTemplates { get; }

    /// <summary>
    /// The NPC factions' temperament, from the <b>server-only</b> <c>GameContent/Server/FactionData.json</c>
    /// (docs/design/npc-factions.md). Not one of <see cref="Documents"/>: the client never decides for a
    /// faction, and a document it does not know would fail its content sync closed.
    /// </summary>
    IReadOnlyList<FactionTemperament> Factions { get; }

    /// <summary>
    /// The peoples each biome's enemies belong to ("Goblin", "Drakan"), from CharacterData's enemies via
    /// <c>Naming.Race</c>. A Slay quest asks only for a people that can spawn in its region (quests.md §4),
    /// and a reported kill tally is held to them.
    /// </summary>
    IReadOnlyDictionary<BiomeType, IReadOnlyList<string>> EnemyPeoples { get; }

    /// <summary>
    /// Everything content can put on the field against the party, by link name: the bosses, and the enemies too, since a
    /// wanted champion whose people have no boss is one of their ordinary folk.
    /// </summary>
    IReadOnlySet<string> FoeKeys { get; }

    /// <summary>
    /// Legal ability upgrades keyed by ability link name, from AbilityUpgradeData. Player saves are
    /// validated against these so an upgrade outside the pool can't be persisted.
    /// </summary>
    IReadOnlyDictionary<string, List<AbilityUpgrade>> AbilityUpgradePools { get; }
}

/// <summary>A hero template as the server needs it. <paramref name="BaseHealth"/> is its health at level 1.</summary>
public sealed record HeroTemplate(string Class, long BaseHealth, float HealthGrowthPerLevel, float? Speed = null)
{
    public long HealthAt(long level) => ClassProgression.ScaledHealth(BaseHealth, level, HealthGrowthPerLevel);
}

public class GameContentProvider : IGameContentProvider
{
    /// <summary>
    /// The documents the client expects. Kept explicit rather than globbing the directory so a
    /// stray file can't silently become game content, and so a missing file fails loudly at startup.
    /// </summary>
    private static readonly string[] DocumentNames =
    {
        "CharacterData",
        "AbilityData",
        "ItemData",
        "AbilityUpgradeData",
        "MaterialData",
        "VisualEffectData",
        "WorldLocationData",
        "DialogueData",
        "SurvivalData",
        "StatusEffectData",
        "SignatureData",
        // Level-up cards: rarity, weights and caps. Client only (run picks never reach the server); served so it
        // can be tuned without a build.
        "RunCardData"
    };

    /// <summary>
    /// The content files are hand-authored and use <c>//</c> comments to park work-in-progress
    /// entries, which Newtonsoft (the Unity client's parser) accepts but System.Text.Json rejects by
    /// default. Parse leniently so designers keep their comments; they're dropped from the payload
    /// the client receives, which is fine — only the data matters there.
    /// </summary>
    private static readonly JsonDocumentOptions ParseOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly string _contentRoot;
    private readonly ILogger<GameContentProvider> _logger;
    private readonly Snapshot _snapshot;

    public GameContentProvider(IWebHostEnvironment environment, ILogger<GameContentProvider> logger)
    {
        _contentRoot = Path.Combine(environment.ContentRootPath, "GameContent");
        _logger = logger;
        _snapshot = Load();
        _factions = LoadFactions();
    }

    private readonly IReadOnlyList<FactionTemperament> _factions;

    public IReadOnlyList<FactionTemperament> Factions => _factions;

    private sealed class FactionDocument
    {
        public List<FactionTemperament> Factions { get; set; } = new();
    }

    private IReadOnlyList<FactionTemperament> LoadFactions()
    {
        var path = Path.Combine(_contentRoot, "Server", "FactionData.json");
        if (!File.Exists(path))
        {
            throw new InvalidOperationException(
                $"Server content 'FactionData.json' not found at '{path}'. Content files must be deployed alongside the API.");
        }

        try
        {
            var document = JsonConvert.DeserializeObject<FactionDocument>(File.ReadAllText(path))
                           ?? throw new InvalidOperationException("FactionData.json is empty.");
            _logger.LogInformation("Loaded {Count} faction temperament(s).", document.Factions.Count);
            return document.Factions;
        }
        catch (Newtonsoft.Json.JsonException ex)
        {
            throw new InvalidOperationException("FactionData.json could not be parsed.", ex);
        }
    }

    public string Version => _snapshot.Version;

    public IReadOnlyDictionary<string, JsonNode> Documents => _snapshot.Documents;

    public IReadOnlyCollection<GameAbility> AbilityTemplates => _snapshot.AbilityTemplates;

    public RunTuning RunTuning => _snapshot.RunTuning;

    public IReadOnlyList<ItemTemplate> DroppableItems => _snapshot.DroppableItems;

    public IReadOnlyList<MaterialTemplate> Materials => _snapshot.Materials;

    public IReadOnlyDictionary<string, List<AbilityUpgrade>> AbilityUpgradePools => _snapshot.AbilityUpgradePools;

    public IReadOnlyList<SignatureDefinition> Signatures => _snapshot.Signatures;

    public IReadOnlyList<RecruitSheet> RecruitSheets => _snapshot.RecruitSheets;

    public IReadOnlyDictionary<string, HeroTemplate> HeroTemplates => _snapshot.HeroTemplates;

    public IReadOnlyDictionary<BiomeType, IReadOnlyList<string>> EnemyPeoples => _snapshot.EnemyPeoples;

    public IReadOnlySet<string> FoeKeys => _snapshot.FoeKeys;

    /// <summary>
    /// Reads AbilityUpgradeData into the per-ability legal upgrade pools used to validate saves.
    /// </summary>
    private IReadOnlyDictionary<string, List<AbilityUpgrade>> ParseUpgradePools(string rawUpgradeData)
    {
        try
        {
            var document = JsonConvert.DeserializeObject<UpgradeContentDocument>(rawUpgradeData);
            var pools = new Dictionary<string, List<AbilityUpgrade>>(StringComparer.Ordinal);

            foreach (var entry in document?.AbilityUpgrades ?? new List<UpgradesByAbilityEntry>())
            {
                if (entry?.AbilityLinkName == null) continue;

                // Accumulate rather than assign: the content can list the same ability more than once
                // (e.g. a second, empty Bow_Attack_1 entry), and a plain assignment let an empty
                // duplicate clobber the real pool — every legitimate upgrade for that ability was then
                // rejected on save. The client dodged this because it reads the first match only.
                if (!pools.TryGetValue(entry.AbilityLinkName, out var list))
                    pools[entry.AbilityLinkName] = list = new List<AbilityUpgrade>();

                if (entry.Upgrades != null)
                    list.AddRange(entry.Upgrades);
            }

            _logger.LogInformation("Parsed upgrade pools for {Count} abilities.", pools.Count);
            return pools;
        }
        catch (Newtonsoft.Json.JsonException ex)
        {
            throw new InvalidOperationException("AbilityUpgradeData.json could not be parsed into upgrade pools.", ex);
        }
    }

    /// <summary>Mirrors the client's AbilityUpgradeDefaultData layout.</summary>
    private sealed class UpgradeContentDocument
    {
        public List<UpgradesByAbilityEntry> AbilityUpgrades { get; set; } = new();
    }

    private sealed class UpgradesByAbilityEntry
    {
        public string AbilityLinkName { get; set; } = string.Empty;
        public List<AbilityUpgrade> Upgrades { get; set; } = new();
    }

    /// <summary>
    /// Reads the run tuning that both the combat scene's pacing and the reward budget come from.
    /// Missing or unreadable content is fatal rather than defaulted: silently paying out against
    /// different numbers than the fight used is worse than refusing to start.
    /// </summary>
    private RunTuning ParseRunTuning(string rawSurvivalData)
    {
        try
        {
            return JsonConvert.DeserializeObject<RunTuning>(rawSurvivalData)
                   ?? throw new InvalidOperationException("SurvivalData.json produced no tuning.");
        }
        catch (Newtonsoft.Json.JsonException ex)
        {
            throw new InvalidOperationException("SurvivalData.json could not be parsed into run tuning.", ex);
        }
    }

    /// <summary>
    /// Flattens the item content into the droppable pool PvE rewards roll from. Mirrors the client's
    /// ItemDefaultData categories; anything not marked droppable is excluded.
    /// </summary>
    private IReadOnlyList<ItemTemplate> ParseDroppableItems(string rawItemData)
    {
        try
        {
            var document = JsonConvert.DeserializeObject<ItemContentDocument>(rawItemData);
            if (document == null) return Array.Empty<ItemTemplate>();

            var templates = document.AllCategories()
                .Where(i => i != null && i.IsDroppable && !string.IsNullOrEmpty(i.ItemName))
                .Select(i => new ItemTemplate
                {
                    ItemName = i.ItemName,
                    ItemType = i.ItemType,
                    ImplicitPool = i.ImplicitPool,
                    ExplicitPool = i.ExplicitPool,
                    Classes = i.Classes
                })
                .ToList();

            _logger.LogInformation("Parsed {Count} droppable item templates for PvE rewards.", templates.Count);
            return templates;
        }
        catch (Newtonsoft.Json.JsonException ex)
        {
            throw new InvalidOperationException("ItemData.json could not be parsed into item templates.", ex);
        }
    }

    /// <summary>
    /// Reads the materials a run can pay out. Only droppable ones: a material that exists solely as
    /// a shop or quest reward should not fall out of a dungeon.
    /// </summary>
    private IReadOnlyList<MaterialTemplate> ParseMaterials(string rawMaterialData)
    {
        try
        {
            var document = JsonConvert.DeserializeObject<MaterialContentDocument>(rawMaterialData);
            if (document?.Materials == null) return Array.Empty<MaterialTemplate>();

            var templates = document.Materials
                .Where(m => m != null && m.IsDroppable && !string.IsNullOrEmpty(m.ItemName))
                .Select(m => new MaterialTemplate
                {
                    MaterialName = m.ItemName,
                    Category = m.Category,
                    Tier = m.Tier,
                    AffinityType = m.AffinityType
                })
                .ToList();

            _logger.LogInformation("Parsed {Count} droppable materials for PvE rewards.", templates.Count);
            return templates;
        }
        catch (Newtonsoft.Json.JsonException ex)
        {
            throw new InvalidOperationException("MaterialData.json could not be parsed into materials.", ex);
        }
    }

    private sealed class MaterialContentDocument
    {
        public List<MaterialEntry> Materials { get; set; } = new();
    }

    private sealed class MaterialEntry
    {
        public string ItemName { get; set; } = string.Empty;
        public bool IsDroppable { get; set; }
        public Enums.MaterialCategory Category { get; set; }
        public Enums.MaterialTier Tier { get; set; }
        public Enums.AffinityTypes? AffinityType { get; set; }
    }

    /// <summary>Mirrors the client's GameApplication.Models.ItemDefaultData category layout.</summary>
    private sealed class ItemContentDocument
    {
        public List<ItemEntry> General { get; set; } = new();
        public List<ItemEntry> Helmets { get; set; } = new();
        public List<ItemEntry> BodyArmor { get; set; } = new();
        public List<ItemEntry> LegArmor { get; set; } = new();
        public List<ItemEntry> Boots { get; set; } = new();
        public List<ItemEntry> Gloves { get; set; } = new();
        public List<ItemEntry> Rings { get; set; } = new();
        public List<ItemEntry> Amulets { get; set; } = new();
        public List<ItemEntry> Bracelets { get; set; } = new();
        public List<ItemEntry> Capes { get; set; } = new();
        public List<ItemEntry> Weapons { get; set; } = new();
        public List<ItemEntry> Offhand { get; set; } = new();

        public IEnumerable<ItemEntry> AllCategories() =>
            General.Concat(Helmets).Concat(BodyArmor).Concat(LegArmor).Concat(Boots)
                   .Concat(Gloves).Concat(Rings).Concat(Amulets).Concat(Bracelets)
                   .Concat(Capes).Concat(Weapons).Concat(Offhand);
    }

    private sealed class ItemEntry
    {
        public string ItemName { get; set; } = string.Empty;
        public bool IsDroppable { get; set; }
        public Enums.ItemTypes ItemType { get; set; }
        public List<Enums.ItemImplicitTypes> ImplicitPool { get; set; } = new();
        public List<Enums.ItemExplicitTypes> ExplicitPool { get; set; } = new();
        public List<string> Classes { get; set; } = new();
    }

    /// <summary>
    /// Parses AbilityData into typed templates with Newtonsoft — the same parser the Unity client
    /// uses to read these files. System.Text.Json rejects values the content legitimately contains
    /// (a `50.0` literal for a long damage field), which silently zeroed ability damage in PvP power.
    /// </summary>
    private IReadOnlyCollection<GameAbility> ParseAbilityTemplates(string rawAbilityData)
    {
        try
        {
            var document = JsonConvert.DeserializeObject<AbilityContentDocument>(rawAbilityData);
            var abilities = document?.Abilities ?? new List<GameAbility>();
            _logger.LogInformation("Parsed {Count} ability templates for PvP power resolution.", abilities.Count);
            return abilities;
        }
        catch (Newtonsoft.Json.JsonException ex)
        {
            // Fail loudly: without templates every party's ability damage silently drops to zero.
            throw new InvalidOperationException("AbilityData.json could not be parsed into ability templates.", ex);
        }
    }

    /// <summary>
    /// Reads the signature definitions. Fatal if unreadable: a character without its signature has
    /// no kit, so booting with none would price every party at its class basic alone.
    /// </summary>
    private IReadOnlyList<SignatureDefinition> ParseSignatures(string rawSignatureData)
    {
        try
        {
            var document = JsonConvert.DeserializeObject<SignatureContentDocument>(rawSignatureData);
            var signatures = document?.Signatures ?? new List<SignatureDefinition>();
            _logger.LogInformation("Parsed {Count} signature definitions.", signatures.Count);
            return signatures;
        }
        catch (Newtonsoft.Json.JsonException ex)
        {
            throw new InvalidOperationException("SignatureData.json could not be parsed into signatures.", ex);
        }
    }

    /// <summary>
    /// Reads the ally templates into recruit sheets. An ally with no class cannot be rolled onto -
    /// there would be nothing to pick its signature from - so it is left out rather than guessed at.
    /// </summary>
    private IReadOnlyList<RecruitSheet> ParseRecruitSheets(string rawCharacterData)
    {
        try
        {
            var document = JsonConvert.DeserializeObject<CharacterContentDocument>(rawCharacterData);
            var sheets = (document?.Allies ?? new List<AllyEntry>())
                .Where(a => a != null && !string.IsNullOrEmpty(a.LinkName) && !string.IsNullOrEmpty(a.Class))
                .Select(a => new RecruitSheet
                {
                    Sheet = a.LinkName,
                    Class = a.Class,
                    SignatureId = a.SignatureId,
                    SignatureAffinity = a.SignatureAffinity
                })
                .ToList();

            _logger.LogInformation("Parsed {Count} recruit sheets.", sheets.Count);
            return sheets;
        }
        catch (Newtonsoft.Json.JsonException ex)
        {
            throw new InvalidOperationException("CharacterData.json could not be parsed into recruit sheets.", ex);
        }
    }

    /// <summary>The same numbers the client works a hero's health out from (GameCharacter.ApplyClassHealthForLevel).</summary>
    private static IReadOnlyDictionary<string, HeroTemplate> ParseHeroTemplates(JsonNode characterData)
    {
        var growth = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in characterData["Classes"] as JsonArray ?? new JsonArray())
            if ((string?)c?["ClassName"] is { } name && (float?)c["HealthGrowthPerLevel"] is { } rate) growth[name] = rate;

        var templates = new Dictionary<string, HeroTemplate>(StringComparer.Ordinal);
        foreach (var ally in characterData["Allies"] as JsonArray ?? new JsonArray())
        {
            if ((string?)ally?["LinkName"] is not { } link || (long?)ally["MaxHealth"]?["BaseValue"] is not { } health) continue;
            string className = (string?)ally["Class"] ?? "";
            templates.TryAdd(link, new HeroTemplate(className, health, growth.GetValueOrDefault(className, ClassProgression.DefaultHealthGrowthPerLevel),
                (float?)ally["MovementSpeed"]?["BaseValue"]));
        }
        return templates;
    }

    /// <summary>The peoples of each biome's enemies, in the order they first appear in CharacterData.</summary>
    private IReadOnlyDictionary<BiomeType, IReadOnlyList<string>> ParseEnemyPeoples(string rawCharacterData)
    {
        try
        {
            var document = JsonConvert.DeserializeObject<CharacterContentDocument>(rawCharacterData);
            var peoples = new Dictionary<BiomeType, IReadOnlyList<string>>();
            foreach (var group in (document?.Enemies ?? new List<EnemyEntry>())
                         .Where(e => e != null && !string.IsNullOrEmpty(e.LinkName))
                         .GroupBy(e => e.Biome ?? BiomeType.Grassland))
            {
                var names = group.Select(e => Naming.Race(e.LinkName))
                    .Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.Ordinal).ToList();
                if (names.Count > 0) peoples[group.Key] = names;
            }

            _logger.LogInformation("Parsed enemy peoples for {Count} biome(s).", peoples.Count);
            return peoples;
        }
        catch (Newtonsoft.Json.JsonException ex)
        {
            throw new InvalidOperationException("CharacterData.json could not be parsed into enemy peoples.", ex);
        }
    }

    private static IReadOnlySet<string> ParseFoeKeys(string rawCharacterData)
    {
        var document = JsonConvert.DeserializeObject<CharacterContentDocument>(rawCharacterData);
        return (document?.Bosses ?? new List<EnemyEntry>()).Concat(document?.Enemies ?? new List<EnemyEntry>())
            .Where(e => !string.IsNullOrEmpty(e?.LinkName))
            .Select(e => e.LinkName)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Only the slice of CharacterData the server needs. The client owns the rest.</summary>
    private sealed class CharacterContentDocument
    {
        public List<AllyEntry> Allies { get; set; } = new();
        public List<EnemyEntry> Enemies { get; set; } = new();
        public List<EnemyEntry> Bosses { get; set; } = new();
    }

    private sealed class EnemyEntry
    {
        public string LinkName { get; set; } = string.Empty;
        public BiomeType? Biome { get; set; }
    }

    private sealed class AllyEntry
    {
        public string LinkName { get; set; } = string.Empty;
        public string Class { get; set; } = string.Empty;
        public string? SignatureId { get; set; }
        public Enums.AffinityTypes? SignatureAffinity { get; set; }
    }

    private Snapshot Load()
    {
        var documents = new Dictionary<string, JsonNode>(DocumentNames.Length, StringComparer.OrdinalIgnoreCase);
        string rawAbilityData = null!;
        string rawSurvivalData = null!;
        string rawItemData = null!;
        string rawUpgradeData = null!;
        string rawMaterialData = null!;
        string rawSignatureData = null!;
        string rawCharacterData = null!;

        // Hash the raw file bytes rather than the re-serialized nodes: the version must change when
        // a file changes, and must not change just because System.Text.Json reformats it.
        using var hash = SHA256.Create();

        foreach (var name in DocumentNames)
        {
            var path = Path.Combine(_contentRoot, $"{name}.json");
            if (!File.Exists(path))
            {
                throw new InvalidOperationException(
                    $"Game content document '{name}.json' not found at '{path}'. " +
                    "Content files must be deployed alongside the API.");
            }

            var raw = File.ReadAllText(path);

            JsonNode node;
            try
            {
                node = JsonNode.Parse(raw, nodeOptions: null, ParseOptions)
                       ?? throw new InvalidOperationException($"Game content document '{name}.json' is empty.");
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw new InvalidOperationException($"Game content document '{name}.json' is not valid JSON.", ex);
            }

            documents[name] = node;
            if (name == "AbilityData") rawAbilityData = raw;
            if (name == "SurvivalData") rawSurvivalData = raw;
            if (name == "ItemData") rawItemData = raw;
            if (name == "AbilityUpgradeData") rawUpgradeData = raw;
            if (name == "MaterialData") rawMaterialData = raw;
            if (name == "SignatureData") rawSignatureData = raw;
            if (name == "CharacterData") rawCharacterData = raw;

            var segment = Encoding.UTF8.GetBytes($"{name}:{raw}\n");
            hash.TransformBlock(segment, 0, segment.Length, null, 0);
        }

        hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        var version = Convert.ToHexString(hash.Hash!).ToLowerInvariant()[..16];

        _logger.LogInformation("Loaded {Count} game content documents (version {Version}).", documents.Count, version);
        return new Snapshot(version, documents, ParseAbilityTemplates(rawAbilityData),
            ParseRunTuning(rawSurvivalData), ParseDroppableItems(rawItemData),
            ParseUpgradePools(rawUpgradeData), ParseMaterials(rawMaterialData),
            ParseSignatures(rawSignatureData), ParseRecruitSheets(rawCharacterData), ParseEnemyPeoples(rawCharacterData), ParseFoeKeys(rawCharacterData),
            ParseHeroTemplates(documents["CharacterData"]));
    }

    private sealed record Snapshot(
        string Version,
        IReadOnlyDictionary<string, JsonNode> Documents,
        IReadOnlyCollection<GameAbility> AbilityTemplates,
        RunTuning RunTuning,
        IReadOnlyList<ItemTemplate> DroppableItems,
        IReadOnlyDictionary<string, List<AbilityUpgrade>> AbilityUpgradePools,
        IReadOnlyList<MaterialTemplate> Materials,
        IReadOnlyList<SignatureDefinition> Signatures,
        IReadOnlyList<RecruitSheet> RecruitSheets,
        IReadOnlyDictionary<BiomeType, IReadOnlyList<string>> EnemyPeoples,
        IReadOnlySet<string> FoeKeys,
        IReadOnlyDictionary<string, HeroTemplate> HeroTemplates);
}
