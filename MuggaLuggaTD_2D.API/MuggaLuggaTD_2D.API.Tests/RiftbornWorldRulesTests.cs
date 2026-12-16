using MuggaLuggaTD.Shared.Gameplay;
using Xunit;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>The Riftborn's home world (design riftborn-world §7, §9.2): its tiers, its steps and the Sovereign's pulses.</summary>
public class RiftbornWorldRulesTests
{
    private static double Health(int level, double factor) =>
        EnemyStatScaling.FightHealth(100_000, level) * factor;

    private static double Damage(int level, double factor) =>
        EnemyStatScaling.EnemyAbilityDamage(100_000, level) * factor;

    /// <summary>The spec's table, against a plain level 25 Heart.</summary>
    [Theory]
    [InlineData(5, 0, 1.5, 1.3)]
    [InlineData(6, 0, 2.4, 1.8)]
    [InlineData(7, 0, 3.5, 2.3)]
    [InlineData(8, 0, 4.8, 3.0)]
    [InlineData(7, 10, 6.4, 3.9)]
    public void EachTier_IsAsHardAsTheSpecSays(int tier, int step, double health, double damage)
    {
        var s = RiftbornWorldRules.StrengthOf(tier, step);
        Assert.Equal(health, Health(s.Level, s.HealthFactor) / Health(25, 1), 1);
        Assert.Equal(damage, Damage(s.Level, s.DamageFactor) / Damage(25, 1), 1);
    }

    [Fact]
    public void EveryTierAndEveryStep_IsHarderThanTheLast()
    {
        for (int tier = 5; tier <= 7; tier++)
        {
            for (int step = 1; step <= RiftbornWorldRules.MaxStep; step++)
            {
                var was = RiftbornWorldRules.StrengthOf(tier, step - 1);
                var now = RiftbornWorldRules.StrengthOf(tier, step);
                Assert.True(now.HealthFactor > was.HealthFactor && now.DamageFactor > was.DamageFactor, $"tier {tier} step {step}");
            }
            var here = RiftbornWorldRules.StrengthOf(tier);
            var next = RiftbornWorldRules.StrengthOf(tier + 1);
            Assert.True(next.Level > here.Level && next.Empower > here.Empower);
        }
    }

    /// <summary>A rift's own dial stops at 10; a step past it must still count.</summary>
    [Fact]
    public void AStep_PassesARiftsMostEmpowering()
    {
        var last = RiftbornWorldRules.StrengthOf(7, RiftbornWorldRules.MaxStep);
        Assert.Equal(17, last.Empower);
        Assert.Equal(4.4, last.HealthFactor, 6);
        Assert.True(last.HealthFactor > RiftEmpowerRules.HealthFactor(last.Empower));
    }

    [Fact]
    public void TheSovereign_HasNoSteps_AndOddTiersAndStepsTakeTheNearest()
    {
        Assert.Equal(RiftbornWorldRules.StrengthOf(8).Empower, RiftbornWorldRules.StrengthOf(8, 5).Empower);
        Assert.Equal(RiftbornWorldRules.StrengthOf(5).Level, RiftbornWorldRules.StrengthOf(1).Level);
        Assert.Equal(RiftbornWorldRules.StrengthOf(6, 10).Empower, RiftbornWorldRules.StrengthOf(6, 99).Empower);
        Assert.Equal(RiftbornWorldRules.StrengthOf(6, 0).Empower, RiftbornWorldRules.StrengthOf(6, -3).Empower);
    }

    [Fact]
    public void Modifiers_AreTheSameForAKey_AsManyAsTheTierHas_AndNeverStarless()
    {
        for (int tier = 5; tier <= 8; tier++)
            for (int i = 0; i < 40; i++)
            {
                var drawn = RiftbornWorldRules.Modifiers($"k{i}", tier);
                Assert.Equal(RiftbornWorldRules.StrengthOf(tier).Modifiers, drawn.Distinct().Count());
                Assert.Equal(drawn, RiftbornWorldRules.Modifiers($"K{i}", tier));
                Assert.DoesNotContain(RiftMutator.Starless, drawn);
            }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(59.9, 0)]
    [InlineData(60, 1)]
    [InlineData(63.9, 1)]
    [InlineData(64, 2)]
    [InlineData(80, 6)]
    public void Pulses_BeginAtAMinute_AndComeEveryFourSeconds(double seconds, int pulses) =>
        Assert.Equal(pulses, RiftbornWorldRules.PulsesBy(seconds));

    [Fact]
    public void Pulses_GrowEveryTwentySeconds()
    {
        Assert.Equal(0, RiftbornWorldRules.PulseTakes(0));
        Assert.Equal(0.04, RiftbornWorldRules.PulseTakes(1), 6);
        Assert.Equal(0.04, RiftbornWorldRules.PulseTakes(5), 6);    // 1:16
        Assert.Equal(0.08, RiftbornWorldRules.PulseTakes(6), 6);    // 1:20
        Assert.Equal(0.12, RiftbornWorldRules.PulseTakes(11), 6);   // 1:40
        Assert.Equal(1, RiftbornWorldRules.PulseTakes(1000), 6);
    }

    /// <summary>The spec's table: when the pulses alone fell a hero, by how much of their health is healed each second.</summary>
    [Theory]
    [InlineData(0, 112)]
    [InlineData(0.01, 128)]
    [InlineData(0.02, 148)]
    [InlineData(0.04, 184)]
    public void ThePulsesAlone_FellEveryParty(double healedASecond, double at)
    {
        double health = 1, time = 0;
        for (int pulse = 1; health > 1e-9; pulse++)
        {
            time = RiftbornWorldRules.PulsesFrom + (pulse - 1) * RiftbornWorldRules.PulseEvery;
            if (pulse > 1) health = System.Math.Min(1, health + healedASecond * RiftbornWorldRules.PulseEvery);
            health -= RiftbornWorldRules.PulseTakes(pulse);
        }
        Assert.Equal(at, time);
    }
}
