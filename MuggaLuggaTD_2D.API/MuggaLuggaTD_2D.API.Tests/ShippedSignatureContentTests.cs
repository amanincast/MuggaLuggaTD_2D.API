using Enums;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD_2D.API.Services;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>
/// The shipped signatures name real abilities: every signature's ability, at every element it may roll,
/// exists in AbilityData and has an in-run upgrade pool. A per-element spell (Blast's Inferno Blast,
/// Bolt's Fire Bolt) missing from either would hand a hero an empty slot, or a run with nothing to pick.
/// </summary>
public class ShippedSignatureContentTests
{
    private sealed class ContentRoot : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "MuggaLuggaTD_2D.API";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = string.Empty;
        public string EnvironmentName { get; set; } = "Development";
    }

    private static string ApiProject()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "MuggaLuggaTD_2D.API", "GameContent")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "MuggaLuggaTD_2D.API");
    }

    private static GameContentProvider Content() =>
        new(new ContentRoot { ContentRootPath = ApiProject() }, NullLogger<GameContentProvider>.Instance);

    [Fact]
    public void EverySignatureAbility_AtEveryElement_ExistsAndHasUpgrades()
    {
        var content = Content();
        Assert.NotEmpty(content.Signatures);

        foreach (var signature in content.Signatures)
        foreach (var element in SignatureRules.AffinitiesFor(signature))
        {
            var link = SignatureRules.AbilityLinkFor(signature, element);
            Assert.True(content.AbilityTemplates.Any(a => a.AbilityLinkName == link),
                $"{signature.SignatureId} at {element}: {link} is not in AbilityData");
            Assert.True(content.AbilityUpgradePools.TryGetValue(link, out var pool) && pool.Count > 0,
                $"{signature.SignatureId} at {element}: {link} has no upgrade pool");
        }
    }

    [Fact]
    public void Bolt_IsItsOwnSpellPerElement_AndEachDealsItsElement()
    {
        var content = Content();
        var bolt = content.Signatures.Single(s => s.SignatureId == "mage_bolt");

        var expected = new Dictionary<AffinityTypes, string>
        {
            { AffinityTypes.Fire, "Fire Bolt" },
            { AffinityTypes.Water, "Ice Lance" },
            { AffinityTypes.Earth, "Stone Spike" },
            { AffinityTypes.Air, "Lightning Strike" },
            { AffinityTypes.Light, "Sunbeam" },
            { AffinityTypes.Dark, "Shadow Bolt" },
            { AffinityTypes.Arcane, "Arcane Lance" },
        };

        foreach (var (element, name) in expected)
        {
            var link = SignatureRules.AbilityLinkFor(bolt, element);
            var ability = content.AbilityTemplates.Single(a => a.AbilityLinkName == link);
            Assert.Equal(name, ability.AbilityName);
            Assert.Equal(element, Assert.Single(ability.AffinityStats).AffinityType);
        }
    }
}
