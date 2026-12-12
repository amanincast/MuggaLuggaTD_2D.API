using System.Text.Json.Nodes;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>A save is held to the ledger by what a grant says, not by how its JSON was written.</summary>
public class ItemReconcileTests
{
    private static JsonNode Save(string item) => JsonNode.Parse("{\"ItemInventory\":{\"Items\":[" + item + "]}}")!;

    [Fact]
    public void AGrantAMigrationRewrote_CountsAsKept()
    {
        // Postgres writes jsonb spaced and with its keys in its own order.
        var grant = new ItemGrant { ItemId = "a", ItemJson = "{\"Id\": \"a\", \"ExplicitAttributes\": [{\"Type\": 0, \"Value\": 5}], \"ItemName\": \"Ring\"}" };

        var result = ItemLedgerService.Reconcile(Save("{\"ItemName\":\"Ring\",\"Id\":\"a\",\"ExplicitAttributes\":[{\"Value\":5.0,\"Type\":0}]}"), new[] { grant });

        Assert.Equal((1, 0, 0), (result.Kept, result.Corrected, result.Dropped));
    }

    [Fact]
    public void AnItemThatSaysOtherwise_IsStillCorrected()
    {
        var grant = new ItemGrant { ItemId = "a", ItemJson = "{\"Id\": \"a\", \"ExplicitAttributes\": [{\"Type\": 0, \"Value\": 5}]}" };
        var save = Save("{\"Id\":\"a\",\"ExplicitAttributes\":[{\"Value\":500,\"Type\":0}]}");

        var result = ItemLedgerService.Reconcile(save, new[] { grant });

        Assert.Equal(1, result.Corrected);
        Assert.DoesNotContain("500", save.ToJsonString());
    }
}
