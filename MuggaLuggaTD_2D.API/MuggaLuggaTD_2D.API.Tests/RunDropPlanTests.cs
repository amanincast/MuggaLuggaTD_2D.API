using Enums;
using Items.Utilities;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// The run's drop plan (ClickUp 32, server-run-drops.md): rolled when a run opens, at the odds runs have always paid.
/// </summary>
public class RunDropPlanTests
{
    private static readonly ItemTemplate[] Gear = { new() { ItemName = "Cinder Blade", ItemType = ItemTypes.Weapon } };
    private static readonly MaterialTemplate[] Stuff =
    {
        new() { MaterialName = "Lesser Essence", Category = MaterialCategory.Essence, Tier = MaterialTier.Tier1 },
        new() { MaterialName = "Ember Crystal", Category = MaterialCategory.AffinityCrystal, Tier = MaterialTier.Tier1 },
        new() { MaterialName = "Rare Shard", Category = MaterialCategory.RarityShard, Tier = MaterialTier.Tier1 },
    };
    private static RunTuning Tuning => new() { EnemiesRequiredPerWave = 10, EnemyLevelIncreaseInterval = 2 };

    /// <summary>The odds the run has always paid at: each enemy's gear and material chance, summed over the fight.</summary>
    private static (double Gear, double Stuff) Expected(int level, int tier, RunTuning tuning, LocationType site)
    {
        bool open = WavePlan.IsWaveArena(site);
        int waves = open ? WavePlan.Waves(tuning, tier) : WavePlan.PlacedWaves(tuning, tier, site);
        double share = open ? WavePlan.PayShare(tuning, tier) : 1.0;
        double gear = 0, stuff = 0;
        for (int wave = 0; wave < waves; wave++)
        {
            int enemyLevel = level + wave / Math.Max(1, tuning.EnemyLevelIncreaseInterval);
            int count = open ? WavePlan.EnemiesInWave(tuning, tier, wave + 1) : Math.Max(1, tuning.EnemiesRequiredPerWave);
            gear += count * ItemDropCalculator.CalculateDropChance(enemyLevel) * Math.Min(1.0, share);
            stuff += count * MaterialRewardCalculator.DropChanceFor(enemyLevel) * share;
        }
        return (gear, stuff);
    }

    [Theory]
    [InlineData(LocationType.Dungeon, 3, 1)]
    [InlineData(LocationType.Dungeon, 12, 3)]
    [InlineData(LocationType.Camp, 6, 2)]
    public void ThePlan_DropsAtTheOddsRunsHaveAlwaysPaid(LocationType site, int level, int tier)
    {
        const int runs = 3000;
        var random = new Random(7);
        double gear = 0, stuff = 0;
        for (int i = 0; i < runs; i++)
        {
            var plan = RunDropPlan.Roll(level, tier, Tuning, Gear, Stuff, random, site);
            gear += plan.Count(d => d.Item != null);
            stuff += plan.Count(d => d.Material != null);
        }
        var (wantGear, wantStuff) = Expected(level, tier, Tuning, site);
        Assert.InRange(gear / runs, wantGear * 0.9, wantGear * 1.1 + 0.05);
        Assert.InRange(stuff / runs, wantStuff * 0.9, wantStuff * 1.1 + 0.05);
    }

    [Fact]
    public void EveryDrop_IsOnAKillTheFightHas_AndTheBossDropsNothingOfItsOwn()
    {
        var tuning = Tuning;
        int planned = RunRewardCalculator.PlannedEnemies(4, tuning, LocationType.Dungeon);
        var random = new Random(3);
        for (int i = 0; i < 500; i++)
            foreach (var drop in RunDropPlan.Roll(20, 4, tuning, Gear, Stuff, random, LocationType.Dungeon))
            {
                Assert.InRange(drop.Kill, 1, planned);
                Assert.True((drop.Item == null) != (drop.Material == null), "a drop is gear or a material, never both");
                if (BossRules.HasBoss(tuning, 4)) Assert.NotEqual(planned, drop.Kill);
            }
    }

    [Fact]
    public void GearIsRolledInFull_SoWhatFallsIsWhatIsGranted()
    {
        var random = new Random(11);
        var pieces = Enumerable.Range(0, 200).SelectMany(_ => RunDropPlan.Roll(15, 3, Tuning, Gear, null, random, LocationType.Dungeon))
            .Select(d => d.Item).ToList();
        Assert.NotEmpty(pieces);
        Assert.All(pieces, p => Assert.False(string.IsNullOrEmpty(p.Id)));
        Assert.Equal(pieces.Count, pieces.Select(p => p.Id).Distinct().Count());
    }

    [Fact]
    public void Reached_KeepsTheDropsOnTheKillsMade_AndMaterialsAddUp()
    {
        var plan = new List<RunDrop>
        {
            new() { Kill = 1, Material = "Lesser Essence", Quantity = 1 },
            new() { Kill = 2, Item = new StateManagement.Models.ItemSaveData { Id = "a" } },
            new() { Kill = 2, Material = "Lesser Essence", Quantity = 1 },
            new() { Kill = 5, Material = "Rare Shard", Quantity = 1 },
        };
        var reached = RunDropPlan.Reached(plan, 2);
        Assert.Equal(new[] { "a" }, RunDropPlan.Items(reached).Select(i => i.Id));
        var essence = Assert.Single(RunDropPlan.Materials(reached));
        Assert.Equal(2, essence.Quantity);
        Assert.Empty(RunDropPlan.Reached(plan, 0));
        Assert.Equal(0, RunDropPlan.ClampKills(-3, 10));
        Assert.Equal(10, RunDropPlan.ClampKills(99, 10));
        Assert.Equal(4, RunDropPlan.ClampKills(4, 10));
    }

    [Fact]
    public void NoTemplates_NoDrops()
    {
        Assert.Empty(RunDropPlan.Roll(10, 2, Tuning, null, null, new Random(1), LocationType.Dungeon));
        Assert.Empty(RunDropPlan.Roll(10, 2, null, Gear, Stuff, new Random(1), LocationType.Dungeon));
    }

    // ---- phase 2 (1.98.0) ----

    [Fact]
    public void AnOpenFieldOfSetWaves_NumbersOnlyThoseWavesKills()
    {
        var tuning = Tuning;
        int fiveWaves = RunDropPlan.OpenFieldEnemies(tuning, 2, 5);
        Assert.Equal(Enumerable.Range(1, 5).Sum(w => WavePlan.EnemiesInWave(tuning, 2, w)), fiveWaves);
        Assert.True(WavePlan.Waves(tuning, 2) > 5, "the tier's own field is longer, or this proves nothing");

        int highest = 0;
        for (int seed = 0; seed < 300; seed++)
        {
            var plan = RunDropPlan.Roll(20, 2, tuning, Gear, Stuff, new Random(seed), LocationType.Portal, waves: 5);
            if (plan.Count > 0) highest = Math.Max(highest, plan.Max(d => d.Kill));
        }
        Assert.InRange(highest, 1, fiveWaves);
    }

    [Fact]
    public void Kept_KeepsAShareOfThePlan()
    {
        var plan = Enumerable.Range(1, 2000).Select(k => new RunDrop { Kill = k, Material = "x", Quantity = 1 }).ToList();
        Assert.Empty(RunDropPlan.Kept(plan, 0.0, new Random(1)));
        Assert.Equal(plan.Count, RunDropPlan.Kept(plan, 1.0, new Random(1)).Count);
        int half = RunDropPlan.Kept(plan, 0.5, new Random(1)).Count;
        Assert.InRange(half, 900, 1100);
    }

}
