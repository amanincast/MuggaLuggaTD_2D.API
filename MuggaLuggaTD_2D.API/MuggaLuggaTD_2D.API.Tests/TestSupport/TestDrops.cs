using Enums;
using Items.Models;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Tests.TestSupport;

/// <summary>Run drops in tests (ClickUp 32): templates to drop, and a known plan put on a run so a claim can be checked.</summary>
public static class TestDrops
{
    public const string Essence = "Lesser Essence";

    /// <summary>Gives the content something to drop, so a rolled plan is not empty.</summary>
    public static void Droppable(FakeGameContent content)
    {
        content.DroppableItems = new[] { new ItemTemplate { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon } };
        content.Materials = new[] { new MaterialTemplate { MaterialName = Essence, Category = MaterialCategory.Essence, Tier = MaterialTier.Tier1 } };
    }

    /// <summary>Replaces a run's plan with <paramref name="drops"/>.</summary>
    public static async Task PlanAsync(ApplicationDbContext db, Guid runId, params RunDrop[] drops)
    {
        var run = await db.PveRuns.SingleAsync(r => r.Id == runId);
        WorldPveService.StoreDrops(run, drops.ToList());
        await db.SaveChangesAsync();
    }

    /// <summary>The plan stored on a run, or null.</summary>
    public static async Task<List<RunDrop>?> StoredAsync(ApplicationDbContext db, Guid runId) =>
        WorldPveService.DropsOf(await db.PveRuns.AsNoTracking().SingleAsync(r => r.Id == runId));

    public static RunDrop Gear(int kill, string id) => new()
    {
        Kill = kill, Quantity = 1,
        Item = new StateManagement.Models.ItemSaveData { Id = id, ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon, ItemCount = 1, Rarity = ItemRarityTypes.Legendary }
    };

    public static RunDrop Stuff(int kill) => new() { Kill = kill, Material = Essence, Quantity = 1 };
}
