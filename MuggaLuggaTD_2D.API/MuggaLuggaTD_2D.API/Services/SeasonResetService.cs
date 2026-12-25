using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The players' half of a full season reset (season-reset.md §3 and §7, Unity repo): the people stay, their power goes.
/// Every hero is back at level 1, and the gear, gold and materials are gone. What each table does is in
/// <see cref="SeasonTables"/>.
///
/// <para>It runs inside the close's transaction and trusts it for that: the realm's row, its companies and its saves are
/// locked, the Bazaar and the rift contracts have paid what they owed, and the new map is not made yet, as the horde on a
/// new seat is sized by the heroes' levels.</para>
/// </summary>
public class SeasonResetService
{
    private readonly ApplicationDbContext _context;
    private readonly IGameContentProvider _content;
    private readonly ItemLedgerService _items;
    private readonly MaterialWalletService _wallet;
    private readonly ISessionLog _sessionLog;
    private readonly ILogger<SeasonResetService> _logger;

    public SeasonResetService(ApplicationDbContext context, IGameContentProvider content, ItemLedgerService items,
        MaterialWalletService wallet, ISessionLog sessionLog, ILogger<SeasonResetService> logger)
    {
        _context = context;
        _content = content;
        _items = items;
        _wallet = wallet;
        _sessionLog = sessionLog;
        _logger = logger;
    }

    /// <summary>How much of a save that cannot be read is logged: all of any real one.</summary>
    private const int LoggedSave = 200_000;

    /// <summary>A player as they enter the new season. <see cref="Save"/> is null for one who has none (or none that can be read).</summary>
    private sealed record Starter(PlayerGameData Row, JsonObject? Save);

    public async Task ResetPlayersAsync(GameInstance instance)
    {
        var realm = instance.Id;
        instance.FullResetSeason = instance.SeasonNumber;
        // Everyone is level 1 again, so the cap is the first one again.
        instance.LevelLifts = 0;
        instance.LevelLift1At = instance.LevelLift2At = instance.LevelLift3At = null;

        await ClearAsync(realm);
        var players = new List<Starter>();
        foreach (var row in await _context.PlayerGameData.Where(p => p.GameInstanceId == realm).OrderBy(p => p.CreatedAt).ToListAsync())
            players.Add(new Starter(row, ResetSave(row)));

        // Written before the kit is given: the wallet and the ledger read the rows again, and would add to what is going.
        await _context.SaveChangesAsync();

        var hired = (await _context.HiredCharacters.AsNoTracking().Where(h => h.GameInstanceId == realm).OrderBy(h => h.HiredAt).ToListAsync())
            .ToLookup(h => h.UserId);
        var companies = (await _context.PlayerParties.Where(p => p.GameInstanceId == realm)
                .OrderBy(p => p.SortOrder).ThenBy(p => p.CreatedAt).ToListAsync())
            .ToLookup(p => p.UserId);
        foreach (var player in players)
            await GiveKitAsync(realm, player, hired[player.Row.UserId].ToList(), companies[player.Row.UserId].FirstOrDefault());
        await _context.SaveChangesAsync();

        _sessionLog.Log("SEASON-RESET", $"instance={realm} season={instance.SeasonNumber} players={players.Count}");
    }

    /// <summary>Everything that is only cleared. On tracked rows, not in bulk: the close has some of them in hand already.</summary>
    private async Task ClearAsync(Guid realm)
    {
        _context.ItemGrants.RemoveRange(await _context.ItemGrants.Where(r => r.GameInstanceId == realm).ToListAsync());
        _context.ItemHistories.RemoveRange(await _context.ItemHistories.Where(r => r.GameInstanceId == realm).ToListAsync());
        _context.PlayerMaterials.RemoveRange(await _context.PlayerMaterials.Where(r => r.GameInstanceId == realm).ToListAsync());
        _context.PlayerOtherWorlds.RemoveRange(await _context.PlayerOtherWorlds.Where(r => r.GameInstanceId == realm).ToListAsync());
        // Last season's experience: collected now, it would lift a level 1 hero.
        _context.AutoFightReports.RemoveRange(await _context.AutoFightReports.Where(r => r.GameInstanceId == realm).ToListAsync());
        // A new board, and no lures: those were bought with last season's crystals.
        _context.TavernRecruits.RemoveRange(await _context.TavernRecruits.Where(r => r.GameInstanceId == realm).ToListAsync());
        _context.TavernLures.RemoveRange(await _context.TavernLures.Where(r => r.GameInstanceId == realm).ToListAsync());
        var goals = await _context.RealmGoals.Where(r => r.GameInstanceId == realm).ToListAsync();
        var goalIds = goals.Select(g => g.Id).ToList();
        _context.RealmGoalShares.RemoveRange(await _context.RealmGoalShares.Where(s => goalIds.Contains(s.GoalId)).ToListAsync());
        _context.RealmGoals.RemoveRange(goals);

        // Roster slots bought with gold stay (D9).
        foreach (var tavern in await _context.TavernStates.Where(r => r.GameInstanceId == realm).ToListAsync())
            tavern.RefreshesSinceClear = 0;
        // The words stay; the pieces they name are gone.
        foreach (var letter in await _context.Letters.Where(r => r.GameInstanceId == realm && r.ItemIds != null).ToListAsync())
            letter.ItemIds = null;

        var now = DateTime.UtcNow;
        foreach (var purse in await _context.PlayerGold.Where(r => r.GameInstanceId == realm).ToListAsync())
        {
            purse.SettledGold = 0;
            // With its rate and its clock: the settle after the new map pays from here, and the first request may come
            // days after the bell. The old land would pay for all of them.
            purse.GoldPerHour = 0;
            purse.LastSettledAt = now;
            purse.ExperienceEarned = 0;
            purse.EarnedAtLift1 = purse.EarnedAtLift2 = purse.EarnedAtLift3 = null;
            purse.UpdatedAt = now;
        }

        // Whoever the ledger never met is met now, holding nothing, or it would take in whatever their first save held.
        var met = await _context.ItemLedgerStates.Where(s => s.GameInstanceId == realm).Select(s => s.UserId).ToListAsync();
        var members = await _context.PlayerGameData.Where(p => p.GameInstanceId == realm).Select(p => p.UserId).ToListAsync();
        foreach (var user in members.Except(met))
            _context.ItemLedgerStates.Add(new ItemLedgerState { GameInstanceId = realm, UserId = user, AdoptedAt = now });
    }

    /// <summary>
    /// The save edited in place: what this does not name stays, the Field Guide and LastSaveTime (without which the game
    /// takes its player for new) among it. Null when there is nobody in it; one that cannot be read must not keep the
    /// realm's season from closing, so it becomes a player with no save, whose heroes come from their hire records.
    /// </summary>
    private JsonObject? ResetSave(PlayerGameData row)
    {
        if (row.GameData == RealmMembershipService.NoSaveYet) return null;
        try
        {
            if (JsonNode.Parse(row.GameData) is not JsonObject save) throw new JsonException("not an object");
            // A second roster under another spelling would come through with its levels.
            SaveShape.Tidy(save);
            foreach (var hero in (save["Characters"] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
                ResetHero(hero, _content.HeroTemplates);
            save.Remove(TalentService.Kept);
            foreach (var gone in new[] { "InventoryItems", "CapturedCharacters", "DiscoveredLocationIds" })
                if (save.ContainsKey(gone)) save[gone] = new JsonArray();
            if (save["ItemInventory"] is JsonObject old && old.ContainsKey("Items")) old["Items"] = new JsonArray();

            row.GameData = save.ToJsonString();
            row.UpdatedAt = DateTime.UtcNow;
            return save["Characters"] is JsonArray { Count: > 0 } ? save : null;
        }
        catch (Exception ex)   // whatever it is: nothing here touches the database, and one player's save must not hold up a realm
        {
            _logger.LogError(ex, "The save of {User} in {Realm} could not be read at the reset; they begin from their hire records. It was {Length} characters: {Save}",
                row.UserId, row.GameInstanceId, row.GameData.Length, row.GameData.Length > LoggedSave ? row.GameData[..LoggedSave] : row.GameData);
            row.GameData = RealmMembershipService.NoSaveYet;
            row.UpdatedAt = DateTime.UtcNow;
            return null;
        }
    }

    /// <summary>Level 1, nothing learnt, nothing worn. Name, look, class, signature, rarity and the build they follow stay.</summary>
    public static void ResetHero(JsonObject hero, IReadOnlyDictionary<string, HeroTemplate>? templates)
    {
        HeroLevels.SetLevel(hero, 1, 0, templates);
        hero["Talents"] = new JsonObject();
        TalentService.WriteFreeRespecUsed(hero, false);
        hero["Equipment"] = new JsonObject();
        if (hero["Abilities"] is not JsonArray abilities) return;
        foreach (var ability in abilities.OfType<JsonObject>())
        {
            ability["Level"] = 1;
            ability["AppliedUpgrades"] = new JsonArray();
        }
    }

    /// <summary>
    /// A Common weapon each for the first company's heroes, worn, and the price of one Common hire (D11). Whoever never
    /// played gets a newcomer's start when they arrive, so nothing here.
    /// </summary>
    private async Task GiveKitAsync(Guid realm, Starter player, List<HiredCharacter> hired, PlayerParty? first)
    {
        string user = player.Row.UserId;
        var templates = _content.DroppableItems;
        if (player.Save == null)
        {
            if (hired.Count == 0) return;
            // Their heroes are handed over again when they come (ClaimStartersAsync), with the piece granted as the starter's.
            if (SeasonResetRules.RollWeapon(templates, Random.Shared, hired[0].CharacterClass) is { } piece)
                await _items.GrantAsync(realm, user, new[] { piece }, TavernService.StarterGearSource);
        }
        else
        {
            var weapons = new List<ItemSaveData>();
            var classes = hired.GroupBy(h => h.CharacterId).ToDictionary(g => g.Key, g => g.First().CharacterClass, StringComparer.Ordinal);
            foreach (var hero in KitHeroes(player.Save, MarchingArmy.ReadIds(first?.CharacterIdsJson)))
            {
                string id = HeroLevels.Text(hero["Id"])!;
                string? heroClass = classes.GetValueOrDefault(id)
                    ?? (HeroLevels.Text(hero["LinkName"]) is { } link ? _content.HeroTemplates.GetValueOrDefault(link)?.Class : null);
                if (SeasonResetRules.RollWeapon(templates, Random.Shared, heroClass ?? "") is not { } weapon) continue;
                weapon.EquippedByCharacterId = id;
                hero["Equipment"] = new JsonObject { [nameof(EquipmentSaveData.WeaponSlotItemId)] = weapon.Id };
                weapons.Add(weapon);
            }
            player.Save["InventoryItems"] = JsonSerializer.SerializeToNode(weapons);
            player.Row.GameData = player.Save.ToJsonString();
            await _items.GrantAsync(realm, user, weapons, "season kit");
        }
        await _wallet.GrantAsync(realm, user, TavernService.StarterPurse, "season kit");
    }

    /// <summary>
    /// The first company's heroes, then the party last led, then the rest of the roster, up to four. Not the party alone:
    /// nearly every fight makes it whichever company was being steered.
    /// </summary>
    private static IEnumerable<JsonObject> KitHeroes(JsonObject save, IReadOnlyList<string> company)
    {
        var roster = ((JsonArray)save["Characters"]!).OfType<JsonObject>().Where(h => !string.IsNullOrEmpty(HeroLevels.Text(h["Id"])))
            .GroupBy(h => HeroLevels.Text(h["Id"])!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var led = (save["ActiveCharacterIds"] as JsonArray)?.Select(HeroLevels.Text).OfType<string>() ?? Enumerable.Empty<string>();
        return company.Concat(led).Concat(roster.Keys).Distinct(StringComparer.Ordinal)
            .Where(roster.ContainsKey).Take(SeasonResetRules.KitHeroes).Select(id => roster[id]).ToList();
    }
}
