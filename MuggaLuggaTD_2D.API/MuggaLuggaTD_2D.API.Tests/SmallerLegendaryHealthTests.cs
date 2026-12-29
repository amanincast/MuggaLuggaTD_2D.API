using Enums;
using Items.Utilities;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Migrations;
using MuggaLuggaTD_2D.API.Models;
using Newtonsoft.Json.Linq;
using static Enums.ItemExplicitTypes;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>Health on gear stops doubling above Rare (shared 2.95.0, Mike 2026-12-28).</summary>
public class SmallerLegendaryHealthTests
{
    private const string Player = "player-1";

    [Fact]
    public void HealthRisesAQuarterARarity_AboveRare_AndNothingElseChanges()
    {
        float Max(ItemExplicitTypes type, ItemRarityTypes rarity) => ItemAttributeRoller.MaxExplicitValue(type, ItemPowerTier.Tier1, rarity, false);
        Assert.Equal(new[] { 20f, 40f, 80f, 160f, 200f, 250f },
            new[] { ItemRarityTypes.Common, ItemRarityTypes.Uncommon, ItemRarityTypes.Magic, ItemRarityTypes.Rare, ItemRarityTypes.Legendary, ItemRarityTypes.Riftforged }
                .Select(r => Max(Health, r)));
        Assert.Equal(2f, Max(AffinityDefenseFlat, ItemRarityTypes.Legendary) / Max(AffinityDefenseFlat, ItemRarityTypes.Rare), 3);
    }

    [Fact]
    public void ADrop_RollsWithinIt()
    {
        var pool = new List<ItemExplicitTypes> { Health };
        for (int i = 0; i < 500; i++)
            Assert.InRange(ItemAttributeRoller.RollAdditionalExplicit(ItemPowerTier.Tier1, ItemRarityTypes.Legendary, Array.Empty<ItemExplicitTypes>(), pool).Value, 100f, 200f);
    }

    private static string Piece(int rarity, double health) => FormattableString.Invariant(
        $$"""{"Id":"a","ItemName":"Signet Ring","ItemType":6,"PowerTier":6,"Rarity":{{rarity}},"ExplicitAttributes":[{"Gem":null,"Type":0,"Value":{{health}}},{"Gem":"Garnet","Type":0,"Value":40},{"Gem":null,"Type":11,"Value":90,"AffinityType":2}]}""");

    [PostgresFact]
    public async Task AnOwnedLine_KeepsItsPlaceInItsRange_AtEveryRarity()
    {
        await using var server = await ScratchPostgres.CreateAsync();
        await using var db = server.Context();
        await db.Database.ExecuteSqlRawAsync(SmallerLegendaryHealth.Functions.Replace("{", "{{").Replace("}", "}}"));
        foreach (var rarity in Enum.GetValues<ItemRarityTypes>())
        {
            double before = 0.8 * 20 * ItemRarityRules.RollScale(rarity) * 1.75;
            var lines = (JArray)(await Convert(db, Piece((int)rarity, before)))["ExplicitAttributes"]!;
            Assert.Equal(0.8, (double)lines[0]["Value"]! / ItemAttributeRoller.MaxExplicitValue(Health, ItemPowerTier.Tier6, rarity, false), 3);
            Assert.Equal(40, (double)lines[1]["Value"]!);   // the gem's
            Assert.Equal(90, (double)lines[2]["Value"]!);

            // A planned drop names its rarity and its lines.
            var drop = await Convert(db, FormattableString.Invariant($$"""{"item":{"rarity":"{{rarity}}","explicitAttributes":[{"type":"Health","value":{{before}}}]},"none":{"rarity":"{{rarity}}","explicitAttributes":[]} }"""));
            Assert.Equal((double)lines[0]["Value"]!, (double)drop["item"]!["explicitAttributes"]![0]!["value"]!);
            Assert.Empty((JArray)drop["none"]!["explicitAttributes"]!);
        }
    }

    private static async Task<JObject> Convert(Data.ApplicationDbContext db, string json) =>
        JObject.Parse(await db.Database.SqlQuery<string>($"SELECT ml_health_within({json}::jsonb)::text AS \"Value\"").SingleAsync());

    [PostgresFact]
    public async Task TheMigration_ReachesTheLedgerAndTheSaveAlike()
    {
        await using var server = await ScratchPostgres.CreateAsync();
        await using var db = server.Context();
        var realm = Guid.NewGuid();
        string gold = Piece(4, 320), purple = Piece(3, 160);
        db.Users.Add(new ApplicationUser { Id = Player, UserName = Player });
        db.GameInstances.Add(new GameInstance { Id = realm, Name = "Realm", OwnerId = Player });
        db.ItemGrants.Add(new ItemGrant { GameInstanceId = realm, UserId = Player, ItemId = "a", ItemJson = gold, Source = "test" });
        db.PveRuns.Add(new PveRun { GameInstanceId = realm, UserId = Player, LocationId = "open", DropsJson = $$"""[{"kill":1,"item":{{gold}}}]""" });
        var traveller = new RiftbornTraveller { GameInstanceId = realm, UserId = Player, GateDropsJson = $$"""[{"item":{{gold}}}]""" };
        db.RiftbornTravellers.Add(traveller);
        db.RiftbornRegions.Add(new RiftbornRegion { TravellerId = traveller.Id, Region = 1, DropsJson = $$"""{"0":[{"item":{{gold}}}]}""", TopDropsJson = $$"""{"0:1":{{gold}}}""" });
        await db.SaveChangesAsync();
        string save = $$"""{"InventoryItems":[{{gold}},{{purple}}]}""";
        await db.Database.ExecuteSqlAsync($"""INSERT INTO "PlayerGameData" ("Id","GameInstanceId","UserId","GameData","CreatedAt","UpdatedAt","Season") VALUES ({Guid.NewGuid()},{realm},{Player},{save}::jsonb,now(),now(),0)""");

        foreach (var sql in new SmallerLegendaryHealth().UpOperations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.SqlOperation>())
            await db.Database.ExecuteSqlRawAsync(sql.Sql.Replace("{", "{{").Replace("}", "}}"));

        var granted = JObject.Parse(await db.Database.SqlQuery<string>($"""SELECT "ItemJson" AS "Value" FROM "ItemGrants" """).SingleAsync());
        var saved = JObject.Parse(await db.Database.SqlQuery<string>($"""SELECT "GameData"::text AS "Value" FROM "PlayerGameData" """).SingleAsync());
        var run = JArray.Parse(await db.Database.SqlQuery<string>($"""SELECT "DropsJson" AS "Value" FROM "PveRuns" """).SingleAsync());
        Assert.Equal(200, (double)granted["ExplicitAttributes"]![0]!["Value"]!);
        Assert.True(JToken.DeepEquals(granted, saved["InventoryItems"]![0]), "a save's copy differs from the ledger's");
        Assert.True(JToken.DeepEquals(granted, run[0]!["item"]));
        var road = await db.Database.SqlQuery<string>($"""SELECT "DropsJson" || '#' || "TopDropsJson" || '#' || (SELECT "GateDropsJson" FROM "RiftbornTravellers") AS "Value" FROM "RiftbornRegions" """).SingleAsync();
        Assert.All(road.Split('#'), plan => Assert.Equal(200, (double)JToken.Parse(plan).SelectToken("$..ExplicitAttributes[0].Value")!));
        Assert.Equal(160, (double)saved["InventoryItems"]![1]!["ExplicitAttributes"]![0]!["Value"]!);
        Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_proc WHERE proname LIKE 'ml\\_%'").SingleAsync());
    }
}
