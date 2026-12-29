using Enums;
using Items.Utilities;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD_2D.API.Migrations;
using MuggaLuggaTD_2D.API.Models;
using Newtonsoft.Json.Linq;
using static Enums.ItemExplicitTypes;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>Evasion is leather's, mail's and the Archer's weapons' (shared 2.94.0, Mike 2026-12-28): a Warrior in plate stood at the dodge cap.</summary>
public class EvasionByClassTests
{
    private const string Player = "player-1";

    private static JObject Content()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "MuggaLuggaTD_2D.API", "GameContent", "ItemData.json")))
            dir = dir.Parent;
        return JObject.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "MuggaLuggaTD_2D.API", "GameContent", "ItemData.json")),
            new JsonLoadSettings { CommentHandling = CommentHandling.Ignore });
    }

    private static List<ItemExplicitTypes> Pool(JToken item) =>
        item["ExplicitPool"]!.Select(p => Enum.Parse<ItemExplicitTypes>((string)p!)).ToList();

    [Fact]
    public void OfWeaponsAndOffhands_OnlyTheArchersRollEvasion_AndShieldsRollDefense()
    {
        var pieces = Content()["Weapons"]!.Concat(Content()["Offhand"]!).ToList();
        Assert.Equal(24, pieces.Count);
        foreach (var piece in pieces)
        {
            var name = (string)piece["ItemName"]!;
            var expected = new List<ItemExplicitTypes> { AffinityDamageFlat, AffinityDamagePercent };
            if (EvasionByClass.Keeps.Contains(name)) expected.AddRange(new[] { EvasionFlat, EvasionPercent });
            if (EvasionByClass.Shields.Contains(name)) expected.Add(IncreasedDefensePercent);
            Assert.Equal(expected, Pool(piece));
        }
        Assert.All(EvasionByClass.Keeps.Concat(EvasionByClass.Shields), n => Assert.Contains(pieces, p => (string)p["ItemName"]! == n));
        Assert.All(pieces.Where(p => EvasionByClass.Keeps.Contains((string)p["ItemName"]!)), p => Assert.Equal("Archer", (string)p["Classes"]!.Single()!));
    }

    [Fact]
    public void JewelleryAndCapes_NeverRollEvasion()
    {
        for (int i = 0; i < 2000; i++)
        {
            var lines = ItemAttributeRoller.RollExplicitAttributes(ItemPowerTier.Tier6, ItemRarityTypes.Legendary);
            lines.Add(ItemAttributeRoller.RollAdditionalExplicit(ItemPowerTier.Tier6, ItemRarityTypes.Legendary, Array.Empty<ItemExplicitTypes>()));
            Assert.DoesNotContain(lines, l => l.Type is EvasionFlat or EvasionPercent);
        }
    }

    [Fact]
    public void AJewelsHealthLine_ComesUpAsOftenAsBefore_EvasionsPlaceIsTheResistances()
    {
        const int pieces = 20000;
        int first = 0, resist = 0;
        for (int i = 0; i < pieces; i++)
        {
            var line = ItemAttributeRoller.RollAdditionalExplicit(ItemPowerTier.Tier6, ItemRarityTypes.Legendary, Array.Empty<ItemExplicitTypes>());
            if (line.Type == Health) first++;
            if (line.Type is AffinityDefenseFlat or AffinityDefensePercent) resist++;
        }
        Assert.InRange(first / (double)pieces, 0.11, 0.14);    // 1 in 8
        Assert.InRange(resist / (double)pieces, 0.48, 0.52);   // 4 in 8
    }

    private static string Piece(int slot, string name, string lines) =>
        $$"""{"Id":"a-1","ItemName":"{{name}}","ItemType":{{slot}},"PowerTier":6,"Rarity":4,"ExplicitAttributes":[{{lines}}]}""";

    private static string Line(ItemExplicitTypes type, double value) =>
        FormattableString.Invariant($$"""{"Gem":null,"Type":{{(int)type}},"Value":{{value}},"IsHalf":false,"AffinityType":null}""");

    [PostgresTheory]
    [InlineData(11, "Scimitar", new[] { AffinityDamageFlat, AffinityDamagePercent })]
    [InlineData(11, "Dagger", new[] { AffinityDamageFlat, AffinityDamagePercent })]
    [InlineData(12, "Spellbook", new[] { AffinityDamageFlat, AffinityDamagePercent })]
    [InlineData(12, "Kite Shield", new[] { IncreasedDefensePercent, AffinityDamagePercent })]
    [InlineData(6, "Signet Ring", new[] { AffinityDefenseFlat, AffinityDefensePercent })]
    [InlineData(7, "Orb Pendant", new[] { AffinityDefenseFlat, AffinityDefensePercent })]
    [InlineData(8, "Wing Bracelet", new[] { AffinityDefenseFlat, AffinityDefensePercent })]
    [InlineData(13, "Battle Cape", new[] { AffinityDefenseFlat, AffinityDefensePercent })]
    [InlineData(11, "Bow", new[] { EvasionFlat, EvasionPercent })]
    [InlineData(12, "Hunter's Quiver", new[] { EvasionFlat, EvasionPercent })]
    [InlineData(2, "Hauberk", new[] { EvasionFlat, EvasionPercent })]
    [InlineData(1, "SkullCap", new[] { EvasionFlat, EvasionPercent })]
    public async Task AnOwnedPiecesEvasion_BecomesALineItMayRoll_AtTheSamePlaceInItsRange(int slot, string name, ItemExplicitTypes[] expected)
    {
        await using var server = await ScratchPostgres.CreateAsync();
        await using var db = server.Context();
        await db.Database.ExecuteSqlRawAsync(EvasionByClass.Functions.Replace("{", "{{").Replace("}", "}}"));

        float MaxOf(ItemExplicitTypes t) => ItemAttributeRoller.MaxExplicitValue(t, ItemPowerTier.Tier6, ItemRarityTypes.Legendary, false);
        string piece = Piece(slot, name, string.Join(",", Line(Health, 300), Line(EvasionFlat, 0.8 * MaxOf(EvasionFlat)), Line(EvasionPercent, 0.6 * MaxOf(EvasionPercent))));
        var once = await Convert(db, piece);
        var lines = (JArray)once["ExplicitAttributes"]!;
        Assert.Equal(3, lines.Count);
        Assert.Equal(300, (double)lines[0]["Value"]!);
        Assert.Equal(expected, lines.Skip(1).Select(l => (ItemExplicitTypes)(int)l["Type"]!));
        Assert.Equal(0.8, (double)lines[1]["Value"]! / MaxOf(expected[0]), 3);
        Assert.Equal(0.6, (double)lines[2]["Value"]! / MaxOf(expected[1]), 3);
        foreach (var line in lines.Skip(1))
            if ((int)line["Type"]! >= 10) Assert.InRange((int)line["AffinityType"]!, 0, 7);
            else Assert.Equal(JTokenType.Null, line["AffinityType"]!.Type);

        Assert.True(JToken.DeepEquals(once, await Convert(db, once.ToString())), "a second run changed it");
    }

    [PostgresFact]
    public async Task DropsKeptByPlace_AreConvertedWithinTheirPlan_AndTheRestIsLeftAlone()
    {
        await using var server = await ScratchPostgres.CreateAsync();
        await using var db = server.Context();
        await db.Database.ExecuteSqlRawAsync(EvasionByClass.Functions.Replace("{", "{{").Replace("}", "}}"));

        const string item = """{"id":"b","itemName":"Signet Ring","itemType":"Ring","explicitAttributes":[{"type":"EvasionFlat","value":100,"affinityType":null}]}""";
        var plans = await Convert(db, $$"""{"3":[{"kill":1,"item":{{item}}},{"kill":2,"item":null,"material":"Ash"}],"4":[],"2:1":null,"none":{} }""");
        Assert.Equal((int)AffinityDefenseFlat, (int)plans["3"]![0]!["item"]!["explicitAttributes"]![0]!["type"]!);
        Assert.Equal(100, (double)plans["3"]![0]!["item"]!["explicitAttributes"]![0]!["value"]!);
        Assert.Equal("Ash", (string)plans["3"]![1]!["material"]!);
        Assert.Empty((JArray)plans["4"]!);
        Assert.Equal(JTokenType.Null, plans["2:1"]!.Type);
        Assert.Empty((JObject)plans["none"]!);
    }

    [PostgresFact]
    public async Task AnOnyxInAShield_IsNotItsDefenseLine()
    {
        await using var server = await ScratchPostgres.CreateAsync();
        await using var db = server.Context();
        await db.Database.ExecuteSqlRawAsync(EvasionByClass.Functions.Replace("{", "{{").Replace("}", "}}"));
        const string onyx = """{"Gem":"Onyx","Type":1,"Value":10,"AffinityType":null}""";
        var lines = (JArray)(await Convert(db, Piece(12, "Buckler", onyx + "," + Line(EvasionFlat, 100))))["ExplicitAttributes"]!;
        Assert.Equal(10, (double)lines[0]["Value"]!);
        Assert.Equal((int)IncreasedDefensePercent, (int)lines[1]["Type"]!);

        // One of its own is: a piece rolls each kind once.
        lines = (JArray)(await Convert(db, Piece(12, "Buckler", Line(IncreasedDefensePercent, 40) + "," + Line(EvasionFlat, 100))))["ExplicitAttributes"]!;
        Assert.Equal((int)AffinityDamagePercent, (int)lines[1]["Type"]!);
    }

    private static async Task<JObject> Convert(Data.ApplicationDbContext db, string json) =>
        JObject.Parse(await db.Database.SqlQuery<string>($"SELECT ml_evasion_within({json}::jsonb)::text AS \"Value\"").SingleAsync());

    [PostgresFact]
    public async Task TheWholeMigration_ConvertsEveryStoredCopy_ClosedRunsToo_AndLeavesTheRest()
    {
        await using var server = await ScratchPostgres.CreateAsync();
        await using var db = server.Context();
        string ring = Piece(6, "Signet Ring", Line(EvasionFlat, 100)), bow = Piece(11, "Bow", Line(EvasionFlat, 100));
        string plan = $$"""[{"kill":1,"item":{{ring}}}]""";
        var realm = Guid.NewGuid();
        db.Users.Add(new ApplicationUser { Id = Player, UserName = Player });
        db.GameInstances.Add(new GameInstance { Id = realm, Name = "Realm", OwnerId = Player });
        db.ItemGrants.Add(new ItemGrant { GameInstanceId = realm, UserId = Player, ItemId = "ring", ItemJson = ring, Source = "test" });
        db.ItemGrants.Add(new ItemGrant { GameInstanceId = realm, UserId = Player, ItemId = "bow", ItemJson = bow, Source = "test" });
        db.PveRuns.Add(new PveRun { GameInstanceId = realm, UserId = Player, LocationId = "open", DropsJson = plan });
        db.PveRuns.Add(new PveRun { GameInstanceId = realm, UserId = Player, LocationId = "given-up", DropsJson = plan, ClaimedAt = DateTime.UtcNow, GivenUpAt = DateTime.UtcNow });
        db.PveRuns.Add(new PveRun { GameInstanceId = realm, UserId = Player, LocationId = "none" });
        db.MarketplaceListings.Add(new MarketplaceListing { GameInstanceId = realm, SellerId = Player, GoodsKey = "k", GoodsName = "Signet Ring", ItemData = ring });
        var road = new RiftbornTraveller { GameInstanceId = realm, UserId = Player };
        db.RiftbornTravellers.Add(road);
        db.RiftbornRegions.Add(new RiftbornRegion { TravellerId = road.Id, Region = 1, TopDropsJson = $$"""{"0:1":{{ring}},"0:2":null}""" });
        db.BaseSieges.Add(new BaseSiege { GameInstanceId = realm, RegionId = "r1", AttackerUserId = Player, DefenderUserId = Player, Frozen = $$"""{"Guards":[{"Items":[{{ring}}]}],"Gate":7}""" });
        await db.SaveChangesAsync();
        string save = $$"""{"SaveVersion":1,"InventoryItems":[{{ring}},{{bow}}],"ItemInventory":{"Items":[{{ring}}]} }""";
        await db.Database.ExecuteSqlAsync($"""INSERT INTO "PlayerGameData" ("Id","GameInstanceId","UserId","GameData","CreatedAt","UpdatedAt","Season") VALUES ({Guid.NewGuid()},{realm},{Player},{save}::jsonb,now(),now(),0)""");

        async Task Up()
        {
            foreach (var sql in new EvasionByClass().UpOperations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>())
                await db.Database.ExecuteSqlRawAsync(sql.Sql.Replace("{", "{{").Replace("}", "}}"));
        }
        async Task<string> Stored() => await db.Database.SqlQuery<string>($"""
            SELECT (SELECT string_agg("ItemJson", '|' ORDER BY "ItemId") FROM "ItemGrants") || '#' || (SELECT string_agg(COALESCE("DropsJson", 'NULL'), '|' ORDER BY "LocationId") FROM "PveRuns")
                || '#' || (SELECT "GameData"::text FROM "PlayerGameData")
                || '#' || (SELECT "ItemData"::text FROM "MarketplaceListings") || '#' || (SELECT "TopDropsJson" FROM "RiftbornRegions") || '#' || (SELECT "Frozen"::text FROM "BaseSieges") AS "Value"
            """).SingleAsync();

        await Up();
        string once = await Stored();
        var parts = once.Split('#');
        string EvasionLine(string json) => string.Join(",", JToken.Parse(json).SelectTokens("$..ExplicitAttributes[*].Type").Select(t => (int)t));
        var grants = parts[0].Split('|');
        Assert.Equal("2", EvasionLine(grants[0]));    // the bow
        Assert.Equal("11", EvasionLine(grants[1]));
        var runs = parts[1].Split('|');
        Assert.Equal("11", EvasionLine(runs[0]));     // given up: its plan may be carried to the next try
        Assert.Equal("NULL", runs[1]);
        Assert.Equal("11", EvasionLine(runs[2]));
        var saved = JObject.Parse(parts[2]);
        Assert.Equal(1, (int)saved["SaveVersion"]!);
        Assert.Equal("11,2", EvasionLine(saved["InventoryItems"]!.ToString()));
        Assert.Equal("11", EvasionLine(saved["ItemInventory"]!.ToString()));
        Assert.True(JToken.DeepEquals(JToken.Parse(grants[1]), saved["InventoryItems"]![0]), "a save's copy differs from the ledger's");

        Assert.Equal("11", EvasionLine("[" + parts[3] + "]"));
        Assert.Equal("11", EvasionLine(parts[4]));
        Assert.Equal(JTokenType.Null, JObject.Parse(parts[4])["0:2"]!.Type);
        Assert.Equal("11", EvasionLine(parts[5]));
        Assert.Equal(7, (int)JObject.Parse(parts[5])["Gate"]!);

        await Up();
        Assert.Equal(once, await Stored());
        Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_proc WHERE proname LIKE 'ml_evasion%'").SingleAsync());
    }
}
