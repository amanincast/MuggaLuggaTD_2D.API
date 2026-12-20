using System.Text.Json;
using System.Text.Json.Nodes;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD.Shared.Gameplay;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// Reads and edits the region-shaped world blob (format 2).
///
/// <para>The blob stores regions, not their contents. A region carries a seed, and
/// <see cref="RegionGenerator"/> rebuilds its sites from that seed whenever they are needed — here
/// on the server to judge a claim, and on the client to draw the place. Only what has diverged from
/// the generated region is written back, as overrides keyed by site id.</para>
///
/// <para>Edits are JsonNode surgery rather than deserialise-mutate-reserialise, and deliberately so:
/// the client writes fields the server has no model for, and a round trip through a server-side type
/// would quietly drop them. Only the fields the server is authoritative for are touched.</para>
/// </summary>
public static class WorldRegionBlob
{
    /// <summary>Blobs written before the region map. They are regenerated rather than migrated.</summary>
    public const int LegacyFormatVersion = 1;

    /// <summary>
    /// Version 3 reshaped the terrain; version 4 reshaped the region itself, to 32x18.
    ///
    /// <para>Bumping this regenerates rather than migrates, which is the point. A region's sites are
    /// rebuilt from its seed, so changing <see cref="RegionGenerator"/> re-rolls where they stand —
    /// and an older blob's overrides are keyed by site id, so keeping them would attach "this
    /// dungeon is cleared" to whatever site now happens to hold that index. Regenerating loses the
    /// world's progress; carrying it forward would silently corrupt it.</para>
    ///
    /// <para>A generator change that moves no site (every site keeps its id and cell) does not bump this; it bumps
    /// SharedContract.Version alone. Bumping would regenerate every live realm and reset its builds for nothing. Such a
    /// change must still check what else is numbered from the ground: horde pack ids follow the roads (2.58.0, passes).</para>
    /// </summary>
    public const int CurrentFormatVersion = 4;

    /// <summary>
    /// A world played by <see cref="WorldRuleSets.Bases"/>. A number of its own so a client from before bases refuses the
    /// world instead of drawing the wrong sites. <see cref="CurrentFormatVersion"/> stays the oldest one accepted, so no live
    /// realm is ever remade for it.
    /// </summary>
    public const int BasesFormatVersion = 5;

    public static int GetFormatVersion(JsonNode? world)
    {
        var version = world?["FormatVersion"];
        return version == null ? LegacyFormatVersion : version.GetValue<int>();
    }

    public static bool IsRegionWorld(JsonNode? world) => GetFormatVersion(world) >= CurrentFormatVersion;

    public static JsonArray? GetRegions(JsonNode? world) => world?["Regions"] as JsonArray;

    /// <summary>
    /// The world's faction cast (Factions 2): the optional "Factions" array of faction ids, or the old pair for a world
    /// that recorded none (<see cref="FactionCatalog.CastOrDefault"/>).
    /// </summary>
    public static IReadOnlyList<FactionId> ReadCast(JsonNode? world)
    {
        var ids = new List<FactionId>();
        if (world?["Factions"] is JsonArray array)
            foreach (var node in array)
                if (node is JsonValue value && value.TryGetValue<int>(out int id)) ids.Add((FactionId)id);
        return FactionCatalog.CastOrDefault(ids);
    }

    public static JsonNode? FindRegion(JsonNode? world, string? regionId)
    {
        if (string.IsNullOrEmpty(regionId)) return null;

        var regions = GetRegions(world);
        if (regions == null) return null;

        foreach (var region in regions)
        {
            if (region?["RegionId"]?.GetValue<string>() == regionId)
                return region;
        }

        return null;
    }

    /// <summary>
    /// Reads a region node into the shared model, which is what the generator needs to rebuild the
    /// interior. Only the fields that drive generation and ownership are read.
    /// </summary>
    public static WorldRegionData ReadRegion(JsonNode region)
    {
        return new WorldRegionData
        {
            RegionId = region["RegionId"]?.GetValue<string>() ?? string.Empty,
            Seed = region["Seed"]?.GetValue<int>() ?? 0,
            Biome = (BiomeType)(region["Biome"]?.GetValue<int>() ?? 0),
            Tier = region["Tier"]?.GetValue<int>() ?? 1,
            RuleSet = WorldRuleSets.Read(region["RuleSet"]?.GetValue<int>() ?? WorldRuleSets.Today),
            Hex = new HexCoord(
                region["Hex"]?["Q"]?.GetValue<int>() ?? 0,
                region["Hex"]?["R"]?.GetValue<int>() ?? 0),
            Ownership = (LocationOwnership)(region["Ownership"]?.GetValue<int>() ?? 0),
            OwnerUserId = region["OwnerUserId"]?.GetValue<string>(),
            OwnerDisplayName = region["OwnerDisplayName"]?.GetValue<string>(),
            Faction = (FactionId)(region["Faction"]?.GetValue<int>() ?? 0),
            IsCapital = region["IsCapital"]?.GetValue<bool>() ?? false,
            Entrenchment = region["Entrenchment"]?.GetValue<int>() ?? 0,
            Built = region["Built"]?.GetValue<int>() ?? 0,
            Toughened = region["Toughened"]?.GetValue<int>() ?? 0,
            Works = ReadWorks(region["Works"]),
            Halls = ReadHalls(region["Halls"]),
            Troubles = ReadTroubles(region["Troubles"]),
            Unrest = ReadUnrest(region["Unrest"]),
            FortifyingTo = region["FortifyingTo"]?.GetValue<int>() ?? 0,
            FortifyEndsAtUtcTicks = region["FortifyEndsAtUtcTicks"]?.GetValue<long>() ?? 0,
            Resolve = region["Resolve"]?.GetValue<int>() ?? 100,
            ClaimedAtUtcTicks = region["ClaimedAtUtcTicks"]?.GetValue<long>() ?? 0,
            SiteOverrides = ReadOverrides(region),
            Horde = ReadHorde(region["Horde"]),
            StewardNeeded = region["StewardNeeded"]?.GetValue<bool>() ?? false,
            GuardId = region["GuardId"]?.GetValue<string>(),
            StewardId = region["StewardId"]?.GetValue<string>(),
            StewardClass = region["StewardClass"]?.GetValue<string>(),
            StewardLevel = region["StewardLevel"]?.GetValue<int>() ?? 0,
            UnrulySinceUtcTicks = region["UnrulySinceUtcTicks"]?.GetValue<long>() ?? 0,
            Gathering = ReadGathering(region["Gathering"]),
            HordeSafeUntilUtcTicks = region["HordeSafeUntilUtcTicks"]?.GetValue<long>() ?? 0
        };
    }

    // -----------------------------------------------------------------
    // Stewards (Reclaiming phase 2a-ii)
    // -----------------------------------------------------------------

    /// <summary>Wild land claimed beyond the seat's ring needs a steward from now on (row P2-10).</summary>
    public static void NeedSteward(JsonNode regionNode, bool needed)
    {
        if (needed) regionNode["StewardNeeded"] = true;
        else (regionNode as JsonObject)?.Remove("StewardNeeded");
        SetSteward(regionNode, null);
    }

    /// <summary>
    /// Appoints the region's steward (null: nobody), when its keep is garrisoned, with its class and level for its
    /// bonus (Reclaiming phase 4, <see cref="StewardBonusRules"/>).
    /// </summary>
    public static void SetSteward(JsonNode regionNode, string? characterId, string? className = null, int level = 0)
    {
        var obj = regionNode as JsonObject;
        if (string.IsNullOrEmpty(characterId))
        {
            obj?.Remove("StewardId");
            obj?.Remove("StewardClass");
            obj?.Remove("StewardLevel");
            // No steward without a guard, and every ending of a steward ends the guard (SetGuard puts it back).
            obj?.Remove("GuardId");
            return;
        }
        regionNode["StewardId"] = characterId;
        if (string.IsNullOrEmpty(className)) obj?.Remove("StewardClass");
        else regionNode["StewardClass"] = className;
        if (level > 0) regionNode["StewardLevel"] = level;
        else obj?.Remove("StewardLevel");
    }

    /// <summary>
    /// Stamps the company that guards the region and its steward (bases B3d, <see cref="GuardRules"/>); null: nobody guards it, and it has
    /// no steward. Returns whether the map changed.
    /// </summary>
    public static bool SetGuard(JsonNode regionNode, string? companyId, string? stewardId = null, string? stewardClass = null, int stewardLevel = 0)
    {
        string Stamp() => string.Join("|", new[] { "GuardId", "StewardId", "StewardClass", "StewardLevel" }.Select(k => regionNode[k]?.ToString()));
        string before = Stamp();
        SetSteward(regionNode, string.IsNullOrEmpty(companyId) ? null : stewardId, stewardClass, stewardLevel);
        if (!string.IsNullOrEmpty(companyId)) regionNode["GuardId"] = companyId;
        return Stamp() != before;
    }

    // -----------------------------------------------------------------
    // The horde (Reclaiming)
    // -----------------------------------------------------------------

    private static HordeState? ReadHorde(JsonNode? node)
    {
        if (node is not JsonObject horde) return null;
        return new HordeState
        {
            BaseLevel = horde["BaseLevel"]?.GetValue<int>() ?? 1,
            Freed = ReadStrings(horde["Freed"]),
            Broken = ReadStrings(horde["Broken"]),
            LairTries = horde["LairTries"]?.GetValue<int>() ?? 0,
            ReclaimedAtUtcTicks = horde["ReclaimedAtUtcTicks"]?.GetValue<long>() ?? 0,
            Wild = horde["Wild"]?.GetValue<bool>() ?? false,
            Stakes = ReadStakes(horde["Stakes"]),
            Returned = horde["Returned"]?.GetValue<bool>() ?? false,
            FellAtUtcTicks = horde["FellAtUtcTicks"]?.GetValue<long>() ?? 0,
            CleansedBy = horde["CleansedBy"]?.GetValue<string>()
        };
    }

    private static List<HordeStake> ReadStakes(JsonNode? node)
    {
        var stakes = new List<HordeStake>();
        if (node is not JsonArray array) return stakes;
        foreach (var item in array)
        {
            string? userId = item?["UserId"]?.GetValue<string>();
            if (string.IsNullOrEmpty(userId)) continue;
            stakes.Add(new HordeStake
            {
                UserId = userId,
                Broken = item!["Broken"]?.GetValue<int>() ?? 0,
                LairTries = item["LairTries"]?.GetValue<int>() ?? 0
            });
        }
        return stakes;
    }

    /// <summary>This player's stake in a wild horde, made when they first take part.</summary>
    private static HordeStake StakeFor(HordeState horde, string userId)
    {
        var stake = horde.Stakes.FirstOrDefault(s => s.UserId == userId);
        if (stake == null) horde.Stakes.Add(stake = new HordeStake { UserId = userId });
        return stake;
    }

    private static JsonObject WriteHorde(HordeState horde)
    {
        var freed = new JsonArray();
        foreach (var id in horde.Freed) freed.Add(id);
        var broken = new JsonArray();
        foreach (var id in horde.Broken) broken.Add(id);
        var written = new JsonObject
        {
            ["BaseLevel"] = horde.BaseLevel,
            ["Freed"] = freed,
            ["Broken"] = broken,
            ["LairTries"] = horde.LairTries,
            ["ReclaimedAtUtcTicks"] = horde.ReclaimedAtUtcTicks
        };
        // A seat's horde is written as it always was; a wild one carries its flag and its stakes (phase 2).
        if (horde.Wild)
        {
            var stakes = new JsonArray();
            foreach (var stake in horde.Stakes)
                stakes.Add(new JsonObject { ["UserId"] = stake.UserId, ["Broken"] = stake.Broken, ["LairTries"] = stake.LairTries });
            written["Wild"] = true;
            written["Stakes"] = stakes;
            if (!string.IsNullOrEmpty(horde.CleansedBy)) written["CleansedBy"] = horde.CleansedBy;
        }
        // A horde that came back (phase 3) carries its flag and when it took the land.
        if (horde.Returned)
        {
            written["Returned"] = true;
            written["FellAtUtcTicks"] = horde.FellAtUtcTicks;
        }
        return written;
    }

    /// <summary>Overruns a region: a horde holds every site but the keep until it is reclaimed.</summary>
    public static void SetHorde(JsonNode regionNode, HordeState horde) => regionNode["Horde"] = WriteHorde(horde);

    /// <summary>Marks a held site freed. False when the region has no horde, or the site was already free.</summary>
    public static bool FreeHordeSite(JsonNode regionNode, string siteId)
    {
        var horde = ReadHorde(regionNode["Horde"]);
        if (horde == null || horde.Freed.Contains(siteId)) return false;
        horde.Freed.Add(siteId);
        SetHorde(regionNode, horde);
        return true;
    }

    /// <summary>Marks a pack broken. False when the region has no horde, or the pack was already broken.</summary>
    public static bool BreakHordePack(JsonNode regionNode, string packId, string? userId = null)
    {
        var horde = ReadHorde(regionNode["Horde"]);
        if (horde == null || horde.Broken.Contains(packId)) return false;
        horde.Broken.Add(packId);
        // A wild horde counts who broke it: the stake that shares in the cleansing (row P2-4).
        if (horde.Wild && !string.IsNullOrEmpty(userId)) StakeFor(horde, userId).Broken++;
        SetHorde(regionNode, horde);
        return true;
    }

    /// <summary>
    /// The lair's fight was begun once more (the warlord eases after losses, HordeRules.LairEase). A wild lair counts
    /// each player's tries apart, as its warlord eases for each separately (row P2-5).
    /// </summary>
    public static void TryLair(JsonNode regionNode, string? userId = null)
    {
        var horde = ReadHorde(regionNode["Horde"]);
        if (horde == null) return;
        if (horde.Wild && !string.IsNullOrEmpty(userId)) StakeFor(horde, userId).LairTries++;
        else horde.LairTries++;
        SetHorde(regionNode, horde);
    }

    // -----------------------------------------------------------------
    // The horde returns (Reclaiming phase 3)
    // -----------------------------------------------------------------

    private static HordeGathering? ReadGathering(JsonNode? node)
    {
        if (node is not JsonObject gathering) return null;
        return new HordeGathering
        {
            StartedAtUtcTicks = gathering["StartedAtUtcTicks"]?.GetValue<long>() ?? 0,
            StrikesAtUtcTicks = gathering["StrikesAtUtcTicks"]?.GetValue<long>() ?? 0,
            UserId = gathering["UserId"]?.GetValue<string>(),
            Cause = (HordeCause)(gathering["Cause"]?.GetValue<int>() ?? 0),
            Broken = ReadStrings(gathering["Broken"]),
            MetUntilUtcTicks = gathering["MetUntilUtcTicks"]?.GetValue<long>() ?? 0,
            FoughtOut = gathering["FoughtOut"]?.GetValue<bool>() ?? false
        };
    }

    /// <summary>Stamps when the region became unruly (0 clears it).</summary>
    public static void SetUnrulySince(JsonNode regionNode, long ticks)
    {
        if (ticks > 0) regionNode["UnrulySinceUtcTicks"] = ticks;
        else (regionNode as JsonObject)?.Remove("UnrulySinceUtcTicks");
    }

    /// <summary>A horde begins to gather on the region (row P3-3).</summary>
    public static void StartGathering(JsonNode regionNode, HordeGathering gathering)
    {
        var broken = new JsonArray();
        foreach (var id in gathering.Broken) broken.Add(id);
        regionNode["Gathering"] = new JsonObject
        {
            ["StartedAtUtcTicks"] = gathering.StartedAtUtcTicks,
            ["StrikesAtUtcTicks"] = gathering.StrikesAtUtcTicks,
            ["UserId"] = gathering.UserId,
            ["Cause"] = (int)gathering.Cause,
            ["Broken"] = broken
        };
        if (gathering.MetUntilUtcTicks > 0) regionNode["Gathering"]!["MetUntilUtcTicks"] = gathering.MetUntilUtcTicks;
        if (gathering.FoughtOut) regionNode["Gathering"]!["FoughtOut"] = true;
    }

    /// <summary>A gathering's warband broken on foot (phase 3b). False when nothing gathers, or it was already broken.</summary>
    public static bool BreakGatheringPack(JsonNode regionNode, string packId)
    {
        var gathering = ReadGathering(regionNode["Gathering"]);
        if (gathering == null || gathering.Broken.Contains(packId)) return false;
        gathering.Broken.Add(packId);
        StartGathering(regionNode, gathering);
        return true;
    }

    /// <summary>The gathering is over. Turned away, the region is safe until <paramref name="safeUntil"/> (row P3-9).</summary>
    public static void EndGathering(JsonNode regionNode, DateTime? safeUntil = null)
    {
        (regionNode as JsonObject)?.Remove("Gathering");
        if (safeUntil.HasValue) regionNode["HordeSafeUntilUtcTicks"] = safeUntil.Value.Ticks;
    }

    /// <summary>
    /// The garrison failed (row P3-6): the land stays its holder's but a horde of its tier holds it. Its garrison and
    /// steward come home unhurt, and the horde takes no captives. Returns how many came home.
    /// </summary>
    public static int Fall(JsonNode regionNode, int tier, DateTime at)
    {
        int home = 0;
        if (regionNode["SiteOverrides"] is JsonObject overrides)
        {
            foreach (var (_, node) in overrides)
            {
                if (node is not JsonObject entry) continue;
                if (entry["GarrisonCharacterIds"] is JsonArray ids) home += ids.Count;
                entry["GarrisonCharacterIds"] = new JsonArray();
                entry["GarrisonPower"] = 0f;
            }
        }
        SetSteward(regionNode, null);
        EndGathering(regionNode);
        SetUnrulySince(regionNode, 0);
        ClearFortifying(regionNode);
        SetHorde(regionNode, HordeRules.NewReturnedHorde(tier, at));
        return home;
    }

    /// <summary>Fallen land nobody reclaimed in three days goes back to the wild (row P3-6): neutral, with a fresh wild horde.</summary>
    public static void Lapse(JsonNode regionNode, int tier)
    {
        regionNode["Ownership"] = (int)LocationOwnership.Neutral;
        regionNode["OwnerUserId"] = string.Empty;
        regionNode["OwnerDisplayName"] = string.Empty;
        regionNode["Faction"] = (int)FactionId.None;
        regionNode["IsCapital"] = false;
        NeedSteward(regionNode, false);
        SetUnrulySince(regionNode, 0);
        EndGathering(regionNode);
        (regionNode as JsonObject)?.Remove("HordeSafeUntilUtcTicks");
        if (IsBases(regionNode)) SetEntrenchment(regionNode, 0);
        SetHorde(regionNode, HordeRules.NewWildHorde(tier));
    }

    /// <summary>
    /// Its holder left the realm (ClickUp 33): the land goes back to the wild as lapsed land does, with no seat, no
    /// steward and no walls. Its garrisons go with their owner, and anyone it held prisoner is freed.
    /// </summary>
    public static void Abandon(JsonNode regionNode, int tier)
    {
        if (regionNode["SiteOverrides"] is JsonObject overrides)
        {
            foreach (var (_, node) in overrides)
            {
                if (node is not JsonObject entry) continue;
                entry["GarrisonCharacterIds"] = new JsonArray();
                entry["GarrisonPower"] = 0f;
                entry["CapturedCharacterIds"] = new JsonArray();
                entry["CapturedAtUtcTicks"] = 0L;
            }
        }
        ClearFortifying(regionNode);
        regionNode["Entrenchment"] = 0;
        regionNode["Resolve"] = 100;
        (regionNode as JsonObject)?.Remove("ClaimedAtUtcTicks");
        Lapse(regionNode, tier);
    }

    /// <summary>Takes a departed player's stake out of a wild horde (ClickUp 33). False: they had none there.</summary>
    public static bool DropStake(JsonNode regionNode, string userId)
    {
        var horde = ReadHorde(regionNode["Horde"]);
        if (horde == null || horde.Stakes.RemoveAll(s => s.UserId == userId) == 0) return false;
        SetHorde(regionNode, horde);
        return true;
    }

    /// <summary>
    /// The warlord fell: the region is reclaimed. On wild land <paramref name="by"/> is its killer, who may claim the
    /// keep first (ClickUp 18, <see cref="StewardRules.FirstClaimer"/>).
    /// </summary>
    public static void Reclaim(JsonNode regionNode, DateTime at, string? by = null)
    {
        var horde = ReadHorde(regionNode["Horde"]);
        if (horde == null) return;
        horde.ReclaimedAtUtcTicks = at.Ticks;
        if (horde.Wild) horde.CleansedBy = by;
        SetHorde(regionNode, horde);
    }

    /// <summary>
    /// The region's site overrides, as the shared model.
    ///
    /// <para>Read because a region's defence is the sum of what stands at its sites, and the server
    /// has to compute that itself to judge a raid — <see cref="RegionHoldCalculator.GarrisonPowerOf"/>
    /// reads it straight off the model. Only the fields the server acts on are parsed; the blob
    /// itself stays the source of truth and is edited in place, so anything not read here is still
    /// preserved on write.</para>
    /// </summary>
    private static Dictionary<string, SiteOverride> ReadOverrides(JsonNode region)
    {
        var result = new Dictionary<string, SiteOverride>(StringComparer.Ordinal);
        if (region["SiteOverrides"] is not JsonObject overrides) return result;

        foreach (var (siteId, node) in overrides)
        {
            if (node is not JsonObject entry) continue;

            result[siteId] = new SiteOverride
            {
                Cleared = entry["Cleared"]?.GetValue<bool>() ?? false,
                ClearedAtUtcTicks = entry["ClearedAtUtcTicks"]?.GetValue<long>() ?? 0,
                Repaired = entry["Repaired"]?.GetValue<bool>() ?? false,
                GarrisonPower = entry["GarrisonPower"]?.GetValue<float>() ?? 0f,
                GarrisonCharacterIds = ReadStrings(entry["GarrisonCharacterIds"]),
                CapturedCharacterIds = ReadStrings(entry["CapturedCharacterIds"]),
                CapturedAtUtcTicks = entry["CapturedAtUtcTicks"]?.GetValue<long>() ?? 0
            };
        }

        return result;
    }

    private static List<string> ReadStrings(JsonNode? node)
    {
        var result = new List<string>();
        if (node is not JsonArray array) return result;

        foreach (var item in array)
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var text))
                result.Add(text);
        }

        return result;
    }

    /// <summary>Every region in the blob, as the shared model. Used for supply and for the map view.</summary>
    public static List<WorldRegionData> ReadAllRegions(JsonNode? world)
    {
        var result = new List<WorldRegionData>();
        var regions = GetRegions(world);
        if (regions == null) return result;

        foreach (var region in regions)
        {
            if (region != null)
                result.Add(ReadRegion(region));
        }

        return result;
    }

    // -----------------------------------------------------------------
    // Sites
    // -----------------------------------------------------------------

    /// <summary>
    /// Resolves a site id against the live world: finds its region, rebuilds the interior from the
    /// seed and returns the site, along with whatever has since happened to it.
    ///
    /// <para>This is the heart of validating a PvE claim. The client names a site; the server does
    /// not take its word for what that site is, it regenerates the region and looks.</para>
    /// </summary>
    public static SiteResolution? ResolveSite(JsonNode? world, string? siteId)
    {
        var regionId = SiteSpec.RegionIdOf(siteId);
        if (regionId == null) return null;

        var regionNode = FindRegion(world, regionId);
        if (regionNode == null) return null;

        var region = ReadRegion(regionNode);
        var layout = RegionGenerator.Generate(region);
        var site = layout.FindSite(siteId!);
        if (site == null) return null;

        return new SiteResolution(regionNode, region, site, GetOverride(regionNode, siteId!));
    }

    public static JsonNode? GetOverride(JsonNode regionNode, string siteId)
    {
        return regionNode["SiteOverrides"]?[siteId];
    }

    /// <summary>Returns the override for a site, creating it if this is the first change to it.</summary>
    public static JsonObject EnsureOverride(JsonNode regionNode, string siteId)
    {
        if (regionNode["SiteOverrides"] is not JsonObject overrides)
        {
            overrides = new JsonObject();
            regionNode["SiteOverrides"] = overrides;
        }

        if (overrides[siteId] is not JsonObject entry)
        {
            entry = new JsonObject();
            overrides[siteId] = entry;
        }

        return entry;
    }

    // -----------------------------------------------------------------
    // Regions
    // -----------------------------------------------------------------

    /// <summary>
    /// Sets a region's resolve, keeping it inside its bounds.
    ///
    /// <para>Resolve is the region's morale and multiplies the whole of its hold. Raiding wears it
    /// down; clearing the region's own fightable sites builds it back. It is the only part of a
    /// region a rival can move without taking it.</para>
    /// </summary>
    /// <summary>
    /// Sets a site's garrison to exactly <paramref name="characterIds"/>, with the power the server
    /// priced them at.
    ///
    /// <para><b>The power is the server's, not the client's.</b> It used to be computed in the Unity
    /// client and written straight into this blob, which meant a player could set their own region's
    /// defensive strength to any number they liked - and hold, the raid bar and the siege encounter are
    /// all derived from it.</para>
    /// </summary>
    public static void SetGarrison(JsonNode regionNode, string siteId, IReadOnlyList<string> characterIds, double power)
    {
        var entry = EnsureOverride(regionNode, siteId);

        entry["GarrisonCharacterIds"] = new JsonArray((characterIds ?? Array.Empty<string>())
            .Where(id => !string.IsNullOrEmpty(id))
            .Select(id => (JsonNode)id!)
            .ToArray());

        entry["GarrisonPower"] = (float)power;
    }

    /// <summary>
    /// Frees prisoners from a site - by ransom, by rescue, or because their time ran out. Returns how
    /// many ids were actually removed.
    ///
    /// <para>Clearing the stamp when the last one leaves matters: an empty list with a live stamp would
    /// read as "holding nobody until 8pm", which is harmless but is also a lie the dossier would
    /// print.</para>
    /// </summary>
    public static int ReleasePrisoners(JsonNode regionNode, string siteId, IEnumerable<string>? ids)
    {
        if (GetOverride(regionNode, siteId) is not JsonObject entry) return 0;

        var prisoners = ReadStrings(entry["CapturedCharacterIds"]);
        if (prisoners.Count == 0) return 0;

        var freeing = new HashSet<string>(ids ?? Array.Empty<string>(), StringComparer.Ordinal);
        int removed = prisoners.RemoveAll(id => freeing.Contains(id));
        if (removed == 0) return 0;

        entry["CapturedCharacterIds"] = new JsonArray(prisoners.Select(id => (JsonNode)id!).ToArray());
        if (prisoners.Count == 0) entry["CapturedAtUtcTicks"] = 0L;

        return removed;
    }

    /// <summary>Everyone still held at a site, with the instant they were taken.</summary>
    public static (List<string> Ids, long CapturedAtUtcTicks) PrisonersAt(JsonNode regionNode, string siteId)
    {
        if (GetOverride(regionNode, siteId) is not JsonObject entry)
            return (new List<string>(), 0);

        return (ReadStrings(entry["CapturedCharacterIds"]), entry["CapturedAtUtcTicks"]?.GetValue<long>() ?? 0);
    }

    public static int SetResolve(JsonNode regionNode, int resolve)
    {
        int clamped = RegionResolveRules.Clamp(resolve);
        regionNode["Resolve"] = clamped;
        return clamped;
    }

    /// <summary>
    /// Ids the given user cannot march with: stationed at one of their own regions, or held prisoner
    /// anywhere in the world.
    ///
    /// <para>Read from the world blob rather than taken from the request, so a client cannot field a
    /// champion it has already committed elsewhere. The region equivalent of what the flat world did
    /// per location — garrisons now live in each site's override.</para>
    /// </summary>
    public static HashSet<string> CollectCommittedCharacterIds(JsonNode? world, string userId)
        => new HashSet<string>(CollectCommitments(world, userId).Keys, StringComparer.Ordinal);

    /// <summary>What ties a character up in the world: stationed in a garrison, or held prisoner.</summary>
    public enum Commitment { Garrisoned, Held }

    /// <summary>
    /// The same ids as <see cref="CollectCommittedCharacterIds"/>, each with what ties it up and the
    /// site it is at - what a player needs to be told when a character they asked for is refused.
    /// </summary>
    public static Dictionary<string, (Commitment Why, string SiteId)> CollectCommitments(JsonNode? world, string userId)
    {
        var committed = new Dictionary<string, (Commitment, string)>(StringComparer.Ordinal);
        // A bases realm has neither garrisons nor prisoners (bases B3d).
        if (world != null && IsBasesWorld(world)) return committed;

        foreach (var region in ReadAllRegions(world))
        {
            bool mine = region.IsOwnedByPlayer(userId);

            foreach (var pair in region.SiteOverrides)
            {
                var over = pair.Value;
                if (over == null) continue;

                // Only your own garrisons tie your champions up; another player's garrison is made
                // of their characters, not yours.
                if (mine && over.GarrisonCharacterIds != null)
                {
                    foreach (var id in over.GarrisonCharacterIds) committed[id] = (Commitment.Garrisoned, pair.Key);
                }

                // Prisoners are held wherever they were taken, whoever owns it now - but only while
                // they are actually still held. They walk home after CaptivityRules.PrisonerReturnHours
                // and the ids linger in the blob after that, so asking the rule rather than the list is
                // what stops a freed character being locked out of their own party for good.
                if (CaptivityRules.IsHolding(over, DateTime.UtcNow))
                {
                    foreach (var id in over.CapturedCharacterIds) committed[id] = (Commitment.Held, pair.Key);
                }
            }
        }

        return committed;
    }

    /// <summary>
    /// Hands a region to a player. Taking the keep takes the region, which is the split the design
    /// rests on: regions are owned, sites are cleared or claimed.
    /// </summary>
    public static void CaptureRegion(JsonNode regionNode, string userId, string? displayName, DateTime? claimedAt = null)
    {
        MarkRisen(regionNode, claimedAt ?? DateTime.UtcNow);
        regionNode["Ownership"] = (int)LocationOwnership.Player;
        regionNode["OwnerUserId"] = userId;
        regionNode["OwnerDisplayName"] = displayName ?? string.Empty;
        regionNode["Faction"] = (int)FactionId.Player;

        // A region taken by force does not come with its previous owner's morale.
        regionNode["Resolve"] = 100;

        // Stamped so the region is under truce for a while: nobody may raid or besiege land that
        // has only just changed hands (siege.md §7a). This is what stops the same region
        // ping-ponging between two players.
        regionNode["ClaimedAtUtcTicks"] = (claimedAt ?? DateTime.UtcNow).Ticks;

        // In a bases realm claimed land starts with the least of Keeps, whatever stood there (docs/design/bases.md §8).
        if (IsBases(regionNode)) SetEntrenchment(regionNode, 1);

        // Works the previous holder paid for stop where they stand; the goods are not returned.
        ClearFortifying(regionNode);

        // A new holder brings no steward, and owes one only if they claimed it from the wild (the caller says so).
        NeedSteward(regionNode, false);

        // Nor the old holder's troubles: an unruly stamp or a horde gathering against them (Reclaiming phase 3).
        SetUnrulySince(regionNode, 0);
        EndGathering(regionNode);
        (regionNode as JsonObject)?.Remove("HordeSafeUntilUtcTicks");
    }

    /// <summary>Marks works under way, so every player sees the region being raised.</summary>
    public static void SetFortifying(JsonNode regionNode, int toLevel, DateTime endsAt)
    {
        regionNode["FortifyingTo"] = toLevel;
        regionNode["FortifyEndsAtUtcTicks"] = endsAt.Ticks;
    }

    public static void ClearFortifying(JsonNode regionNode)
    {
        regionNode["FortifyingTo"] = 0;
        regionNode["FortifyEndsAtUtcTicks"] = 0L;
    }

    /// <summary>
    /// Hands a region to the player who took it by siege, wrecked (siege.md §6).
    ///
    /// <para>Its garrison is <b>captured, not destroyed</b>: every champion stationed there becomes
    /// a prisoner held at the site they defended, and comes home if their owner retakes it. Its
    /// fortifications are gone and its morale is low, so the new owner inherits something that
    /// needs tending - and, once the truce lifts, something the old owner can win back without a
    /// week of raiding. Returns how many champions were taken.</para>
    /// </summary>
    public static int CaptureWrecked(JsonNode regionNode, string userId, string? displayName, DateTime claimedAt)
    {
        int captured = TakePrisoners(regionNode, claimedAt);

        CaptureRegion(regionNode, userId, displayName, claimedAt);
        if (!IsBases(regionNode)) regionNode["Entrenchment"] = 0;
        regionNode["Resolve"] = SiegeAssaultRules.WreckedResolve;

        return captured;
    }

    /// <summary>
    /// Hands a region to an NPC faction whose siege took it (npc-factions.md phase 3), wrecked and with
    /// its garrison captured, exactly as a player's siege would. It is under truce for the same day,
    /// so its old owner cannot take it straight back, and any ransom for the prisoners is banked as
    /// the faction's strength (<see cref="FactionService.BankRansomAsync"/>).
    /// </summary>
    public static int CaptureWreckedForFaction(JsonNode regionNode, FactionId faction, string displayName, DateTime claimedAt)
    {
        MarkRisen(regionNode, claimedAt);
        bool bases = IsBases(regionNode);
        int captured = bases ? 0 : TakePrisoners(regionNode, claimedAt);

        regionNode["Ownership"] = (int)LocationOwnership.Enemy;
        regionNode["OwnerUserId"] = string.Empty;
        regionNode["OwnerDisplayName"] = displayName;
        regionNode["Faction"] = (int)faction;
        regionNode["IsCapital"] = false;
        regionNode["ClaimedAtUtcTicks"] = claimedAt.Ticks;
        ClearFortifying(regionNode);
        NeedSteward(regionNode, false);
        // In a bases realm its base starts with the least of Keeps, as a player's would, and no raid is there to win the land back by.
        regionNode["Entrenchment"] = bases ? 1 : 0;
        regionNode["Resolve"] = bases ? 100 : SiegeAssaultRules.WreckedResolve;
        if (bases) SetUnrulySince(regionNode, 0);

        return captured;
    }

    /// <summary>
    /// Hands wild land to the faction that expanded into it (npc-factions.md phase 4). Nobody held it,
    /// so there is no truce, no wreck and nobody to capture: it simply flies the faction's banner now.
    /// </summary>
    public static void ClaimForFaction(JsonNode regionNode, FactionId faction, string displayName, DateTime? at = null)
    {
        MarkRisen(regionNode, at ?? DateTime.UtcNow);
        regionNode["Ownership"] = (int)LocationOwnership.Enemy;
        regionNode["OwnerUserId"] = string.Empty;
        regionNode["OwnerDisplayName"] = displayName;
        regionNode["Faction"] = (int)faction;
    }

    /// <summary>
    /// Called before a region changes hands: if its holder leaves dead behind (the Bone Synod's
    /// <see cref="FactionSignature.TheDeadRise"/>), stamps when it was lost, so they rise against the new holder on the
    /// faction's next turn. Every way land changes hands passes through here, so no path forgets it.
    /// </summary>
    private static void MarkRisen(JsonNode regionNode, DateTime lostAt)
    {
        var holder = (FactionId)(regionNode["Faction"]?.GetValue<int>() ?? 0);
        if (FactionSignatureRules.RisesOnLoss(holder)) regionNode["RisenAtUtcTicks"] = lostAt.Ticks;
        // In a bases realm the dead wait out the truce, and go for whoever took the land from them, not for who took it after.
        else if (IsBases(regionNode)) ClearRisen(regionNode);
    }

    /// <summary>Regions whose lost dead wait to rise (<see cref="MarkRisen"/>): id, node and when they were lost.</summary>
    public static List<(string RegionId, JsonNode Node, DateTime LostAt)> Risen(JsonNode? world)
    {
        var found = new List<(string, JsonNode, DateTime)>();
        if (world?["Regions"] is not JsonArray regions) return found;
        foreach (var node in regions)
        {
            long ticks = node?["RisenAtUtcTicks"]?.GetValue<long>() ?? 0;
            if (node == null || ticks <= 0) continue;
            found.Add((node["RegionId"]?.GetValue<string>() ?? string.Empty, node, new DateTime(ticks, DateTimeKind.Utc)));
        }
        return found;
    }

    /// <summary>The dead have risen, or will not: the mark goes.</summary>
    public static void ClearRisen(JsonNode regionNode) => (regionNode as JsonObject)?.Remove("RisenAtUtcTicks");

    /// <summary>Raises a region's walls to <paramref name="entrenchment"/> at once (a faction's fortify).</summary>
    public static void SetEntrenchment(JsonNode regionNode, int entrenchment) =>
        regionNode["Entrenchment"] = Math.Clamp(entrenchment, 0, FortifyRules.MaxLevel);

    /// <summary>Whether a map is a bases realm's: all its regions are on one rule set.</summary>
    public static bool IsBasesWorld(JsonNode world) => GetRegions(world)?.FirstOrDefault() is { } first && IsBases(first);

    /// <summary>The same, asked of the map's text, for what must know before it is worth reading. The database writes it with spaces.</summary>
    public static bool IsBasesText(string map) => BasesMark.IsMatch(map);

    private static readonly System.Text.RegularExpressions.Regex BasesMark = new(
        "\"RuleSet\"\\s*:\\s*" + WorldRuleSets.Bases + "\\b", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static bool IsBases(JsonNode regionNode) => WorldRuleSets.Read(regionNode["RuleSet"]?.GetValue<int>() ?? 0) == WorldRuleSets.Bases;

    /// <summary>The works founded there (bases B6), or null with none.</summary>
    private static List<FoundedWork>? ReadWorks(JsonNode? works)
    {
        if (works is not JsonArray list || list.Count == 0) return null;
        return list.OfType<JsonObject>().Select(w => new FoundedWork
        {
            Id = w["Id"]?.GetValue<string>() ?? string.Empty,
            Kind = (BuildKind)(w["Kind"]?.GetValue<int>() ?? 0),
            X = w["X"]?.GetValue<int>() ?? 0,
            Y = w["Y"]?.GetValue<int>() ?? 0,
            Level = w["Level"]?.GetValue<int>() ?? 1,
            LevelFromUtcTicks = w["LevelFromUtcTicks"]?.GetValue<long>() ?? 0,
            BrokenAtUtcTicks = w["BrokenAtUtcTicks"]?.GetValue<long>() ?? 0
        }).Where(w => w.Id.Length > 0).ToList();
    }

    /// <summary>The halls standing there (bases B9a), or null with none.</summary>
    private static List<HallStamp>? ReadHalls(JsonNode? halls)
    {
        if (halls is not JsonArray list || list.Count == 0) return null;
        return list.OfType<JsonObject>().Select(h => new HallStamp
        {
            Kind = (BuildKind)(h["Kind"]?.GetValue<int>() ?? 0),
            Subject = (StudySubject)(h["Subject"]?.GetValue<int>() ?? 0),
            Focus = h["Focus"]?.GetValue<int>() ?? 0,
            Level = h["Level"]?.GetValue<int>() ?? 1,
            LevelFromUtcTicks = h["LevelFromUtcTicks"]?.GetValue<long>() ?? 0,
            BrokenAtUtcTicks = h["BrokenAtUtcTicks"]?.GetValue<long>() ?? 0
        }).Where(h => h.Kind != BuildKind.None).ToList();
    }

    /// <summary>Writes the halls standing there (<see cref="RegionBuildService"/>); none is not written, as in every other realm.</summary>
    public static void SetHalls(JsonNode regionNode, IReadOnlyList<HallStamp>? halls)
    {
        if (halls == null || halls.Count == 0)
        {
            (regionNode as JsonObject)?.Remove("Halls");
            return;
        }
        regionNode["Halls"] = new JsonArray(halls.Select(h => (JsonNode)new JsonObject
        {
            ["Kind"] = (int)h.Kind, ["Subject"] = (int)h.Subject, ["Focus"] = h.Focus, ["Level"] = h.Level,
            ["LevelFromUtcTicks"] = h.LevelFromUtcTicks, ["BrokenAtUtcTicks"] = h.BrokenAtUtcTicks
        }).ToArray());
    }

    private static List<TroubleStanding>? ReadTroubles(JsonNode? troubles)
    {
        if (troubles is not JsonArray list || list.Count == 0) return null;
        return list.OfType<JsonObject>().Select(t => new TroubleStanding
        {
            Id = t["Id"]?.GetValue<int>() ?? 0,
            Kind = (TroubleKind)(t["Kind"]?.GetValue<int>() ?? 0),
            Level = t["Level"]?.GetValue<int>() ?? 1,
            Tier = t["Tier"]?.GetValue<int>() ?? 1,
            SiteId = t["SiteId"]?.GetValue<string>() ?? string.Empty,
            ArrivesAtUtcTicks = t["ArrivesAtUtcTicks"]?.GetValue<long>() ?? 0,
            Target = (TroubleTarget)(t["Target"]?.GetValue<int>() ?? 0),
            TargetId = t["TargetId"]?.GetValue<int>() ?? 0,
            TargetKind = (BuildKind)(t["TargetKind"]?.GetValue<int>() ?? 0),
            TargetX = t["TargetX"]?.GetValue<int>() ?? 0,
            TargetY = t["TargetY"]?.GetValue<int>() ?? 0,
            MetUntilUtcTicks = t["MetUntilUtcTicks"]?.GetValue<long>() ?? 0,
            GuardUntilUtcTicks = t["GuardUntilUtcTicks"]?.GetValue<long>() ?? 0,
            Judged = t["Judged"]?.GetValue<bool>() ?? false,
            Faction = (FactionId)(t["Faction"]?.GetValue<int>() ?? 0),
            From = t["From"]?.GetValue<int>() ?? -1,
            Share = t["Share"]?.GetValue<double>() ?? 1,
            RodeOn = t["RodeOn"]?.GetValue<bool>() ?? false
        }).Where(t => t.SiteId.Length > 0).ToList();
    }

    private static UnrestAnchor? ReadUnrest(JsonNode? unrest) => unrest is not JsonObject o ? null : new UnrestAnchor
    {
        Value = o["Value"]?.GetValue<double>() ?? 0,
        AtUtcTicks = o["AtUtcTicks"]?.GetValue<long>() ?? 0
    };

    /// <summary>
    /// Writes a region's trouble and unrest (<see cref="RegionTendingService"/>), for everyone to see. None standing and no unrest left
    /// is not written, as in every other realm.
    /// </summary>
    public static void SetTending(JsonNode regionNode, IReadOnlyList<TroubleStanding>? troubles, UnrestAnchor? unrest)
    {
        var o = regionNode as JsonObject;
        if (troubles == null || troubles.Count == 0) o?.Remove("Troubles");
        else regionNode["Troubles"] = new JsonArray(troubles.Select(t =>
        {
            // Everyone reads the map, and where a hall stands is hidden by the fog: its holder looks it up among their own pieces.
            bool hidden = BuildingRules.Of(t.TargetKind)?.IsHall == true;
            var written = new JsonObject
            {
                ["Id"] = t.Id, ["Kind"] = (int)t.Kind, ["Level"] = t.Level, ["Tier"] = t.Tier, ["SiteId"] = t.SiteId, ["ArrivesAtUtcTicks"] = t.ArrivesAtUtcTicks,
                ["Target"] = (int)t.Target, ["TargetId"] = t.TargetId, ["TargetKind"] = (int)t.TargetKind,
                ["TargetX"] = hidden ? 0 : t.TargetX, ["TargetY"] = hidden ? 0 : t.TargetY,
                ["MetUntilUtcTicks"] = t.MetUntilUtcTicks, ["GuardUntilUtcTicks"] = t.GuardUntilUtcTicks, ["Judged"] = t.Judged
            };
            // Its march stays the server's: it would tell everyone how strong the faction is.
            if (t.Faction != FactionId.None)
                (written["Faction"], written["From"], written["Share"], written["RodeOn"]) = ((int)t.Faction, t.From, t.Share, t.RodeOn);
            return (JsonNode)written;
        }).ToArray());
        if (unrest == null || (unrest.Value <= 0 && (troubles == null || troubles.Count == 0))) o?.Remove("Unrest");
        else regionNode["Unrest"] = new JsonObject { ["Value"] = unrest.Value, ["AtUtcTicks"] = unrest.AtUtcTicks };
    }

    /// <summary>Writes the works founded there (<see cref="RegionBuildService"/>); none is not written, as in every other realm.</summary>
    public static void SetWorks(JsonNode regionNode, IReadOnlyList<FoundedWork>? works)
    {
        if (works == null || works.Count == 0)
        {
            (regionNode as JsonObject)?.Remove("Works");
            return;
        }
        regionNode["Works"] = new JsonArray(works.Select(w => (JsonNode)new JsonObject
        {
            ["Id"] = w.Id, ["Kind"] = (int)w.Kind, ["X"] = w.X, ["Y"] = w.Y, ["Level"] = w.Level, ["LevelFromUtcTicks"] = w.LevelFromUtcTicks,
            ["BrokenAtUtcTicks"] = w.BrokenAtUtcTicks
        }).ToArray());
    }

    /// <summary>What is built there adds this to its defence (<see cref="RegionBuildService"/>). None is not written, as in every other realm.</summary>
    /// <param name="toughened">The part of it a strength study lifts (<see cref="DefenceRules.Toughened"/>).</param>
    public static void SetBuilt(JsonNode regionNode, int built, int toughened)
    {
        if (built > 0) regionNode["Built"] = built;
        else (regionNode as JsonObject)?.Remove("Built");
        if (toughened > 0) regionNode["Toughened"] = toughened;
        else (regionNode as JsonObject)?.Remove("Toughened");
    }

    /// <summary>Every champion stationed in the region becomes a prisoner where they stood. Returns how many.</summary>
    private static int TakePrisoners(JsonNode regionNode, DateTime claimedAt)
    {
        int captured = 0;

        if (regionNode["SiteOverrides"] is JsonObject overrides)
        {
            foreach (var (_, node) in overrides)
            {
                if (node is not JsonObject entry) continue;

                var garrison = ReadStrings(entry["GarrisonCharacterIds"]);
                if (garrison.Count > 0)
                {
                    // Replaces rather than merges, which also clears out anyone whose captivity has
                    // already lapsed. Two captures at one site cannot happen without the region
                    // changing hands twice in between - you must hold a site to garrison it - so by
                    // this point the previous company is long since home, and re-stamping their ids
                    // would imprison them a second time for a battle they were not in.
                    entry["CapturedCharacterIds"] = new JsonArray(garrison.Select(id => (JsonNode)id!).ToArray());
                    entry["CapturedAtUtcTicks"] = claimedAt.Ticks;
                    captured += garrison.Count;
                }

                entry["GarrisonCharacterIds"] = new JsonArray();
                entry["GarrisonPower"] = 0f;
            }
        }

        return captured;
    }

    // -----------------------------------------------------------------
    // Writing a new world
    // -----------------------------------------------------------------

    /// <summary>Serialises a freshly generated world into the blob shape the client reads.</summary>
    public static JsonObject BuildWorld(int worldSeed, IReadOnlyList<WorldRegionData> regions)
        => BuildWorld(worldSeed, regions, null);

    /// <summary>
    /// As above, recording the world's faction cast (Factions 2 §4) in the optional "Factions" array. Null records
    /// none, which reads as the old pair (<see cref="ReadCast"/>).
    /// </summary>
    public static JsonObject BuildWorld(int worldSeed, IReadOnlyList<WorldRegionData> regions, IReadOnlyList<FactionId>? cast)
    {
        var array = new JsonArray();
        foreach (var region in regions)
            array.Add(WriteRegion(region));

        var world = new JsonObject
        {
            ["FormatVersion"] = regions.Any(WorldRuleSets.IsBases) ? BasesFormatVersion : CurrentFormatVersion,
            ["WorldSeed"] = worldSeed,
            ["Regions"] = array
        };
        if (cast != null && cast.Count > 0)
        {
            var factions = new JsonArray();
            foreach (var faction in cast) factions.Add((int)faction);
            world["Factions"] = factions;
        }
        return world;
    }

    private static JsonObject WriteRegion(WorldRegionData region)
    {
        var node = new JsonObject
        {
            ["RegionId"] = region.RegionId,
            ["Hex"] = new JsonObject { ["Q"] = region.Hex.Q, ["R"] = region.Hex.R },
            ["Seed"] = region.Seed,
            ["Biome"] = (int)region.Biome,
            ["Tier"] = region.Tier,
            ["Ownership"] = (int)region.Ownership,
            ["OwnerUserId"] = region.OwnerUserId ?? string.Empty,
            ["OwnerDisplayName"] = region.OwnerDisplayName ?? string.Empty,
            ["Faction"] = (int)region.Faction,
            ["IsCapital"] = region.IsCapital,
            ["Entrenchment"] = region.Entrenchment,
            ["Resolve"] = region.Resolve,
            ["ClaimedAtUtcTicks"] = region.ClaimedAtUtcTicks,
            ["SiteOverrides"] = new JsonObject()
        };
        if (WorldRuleSets.IsBases(region)) node["RuleSet"] = region.RuleSet;
        SetBuilt(node, region.Built, region.Toughened);
        if (region.Horde != null) node["Horde"] = WriteHorde(region.Horde);
        if (region.StewardNeeded) node["StewardNeeded"] = true;
        if (!string.IsNullOrEmpty(region.StewardId)) SetSteward(node, region.StewardId, region.StewardClass, region.StewardLevel);
        if (!string.IsNullOrEmpty(region.GuardId)) node["GuardId"] = region.GuardId;
        if (region.UnrulySinceUtcTicks > 0) SetUnrulySince(node, region.UnrulySinceUtcTicks);
        if (region.Gathering != null) StartGathering(node, region.Gathering);
        if (region.HordeSafeUntilUtcTicks > 0) node["HordeSafeUntilUtcTicks"] = region.HordeSafeUntilUtcTicks;
        return node;
    }
}

/// <summary>A site found in the live world, with its region and whatever has happened to it.</summary>
public record SiteResolution(JsonNode RegionNode, WorldRegionData Region, SiteSpec Site, JsonNode? Override);
