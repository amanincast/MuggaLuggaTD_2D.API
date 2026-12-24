using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.DTOs;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// What winning a run would pay, sent when it opens so the fight can show it as it goes (testers, Mike 2026-12-06/07:
/// "see the XP and Gold going up as they fight"). The client's own tally of its kills ran ~60% over the grant, because
/// an open-field fight pays a share of each kill (<see cref="WavePlan.PayShare"/>) and every kind of run has a
/// multiplier of its own. So each kind is priced here by the same rules its claim uses; a test holds the two together.
/// A preview only: the claim prices again, from the live world, and grants what it finds.
/// </summary>
public partial class WorldPveService
{
    /// <summary>
    /// The full win of the run just opened at <paramref name="siteId"/>: its experience (before the share per hero), gold,
    /// and the enemies it plans, for the client to scale by kills made. Null when it cannot be priced.
    /// </summary>
    public async Task<PvePayDto?> PayOfAsync(Guid gameInstanceId, string siteId, RiftEncounterDto? rift,
        BountyEncounterDto? bounty, CacheEncounterDto? cache, HordeEncounterDto? horde, DelveEncounterDto? delve,
        MarchesEncounterDto? marches = null, string? userId = null, int? siteLevel = null,
        UnderworldEncounterDto? underworld = null)
    {
        var tuning = _content.RunTuning;
        if (tuning == null) return null;

        if (underworld != null) return UnderworldPayOf(underworld);
        // A road place of the Riftborn's world: as its claim pays (WorldPveService.Road), never as an empowered rift.
        if (rift?.SiteId != null && RiftbornWorldRules.IsRoadPlace(rift.SiteId))
            return RoadPayOf(rift, await RoadTypeOfAsync(gameInstanceId, rift.SiteId));
        if (SovereignRules.IsFirstSite(siteId)) return SovereignFirstPay();
        // An attempt at the Sovereign's Echo pays shards by what it did, which nothing here can say.
        if (rift?.Sovereign != null) return null;
        if (rift != null)
        {
            var r = Price(rift.Level, rift.Tier, RiftRules.SiteType);
            return new PvePayDto(RiftEmpowerRules.Paid(r.Experience, rift.Empower), RiftEmpowerRules.Paid(r.Gold, rift.Empower),
                RunRewardCalculator.PlannedEnemies(rift.Tier, tuning, RiftRules.SiteType));
        }
        if (bounty != null)
        {
            // The bounty itself is the gold, for whoever brings the champion down first; the fight pays its experience.
            var r = Price(bounty.Level, bounty.Tier, BountyRules.SiteType);
            return new PvePayDto(r.Experience, bounty.Gold, RunRewardCalculator.PlannedEnemies(bounty.Tier, tuning, BountyRules.SiteType));
        }
        if (cache != null)
        {
            var r = Price(cache.Level, cache.Tier, TreasureMapRules.SiteType);
            return new PvePayDto(r.Experience, TreasureMapRules.CacheGold(r.Gold),
                RunRewardCalculator.PlannedEnemies(cache.Tier, tuning, TreasureMapRules.SiteType));
        }
        if (horde != null)
        {
            var r = Price(horde.Level, horde.Tier, HordeRules.SiteType);
            if (horde.PackId == null)
                return new PvePayDto(r.Experience, r.Gold, RunRewardCalculator.PlannedEnemies(horde.Tier, tuning, HordeRules.SiteType));
            // A warband: a camp's pay scaled by its size (ClaimPackAsync), its enemies the pack.
            long xp = PackExperience(r.Experience, horde.Size);
            return new PvePayDto(xp, GoldRules.GoldForClear(xp), Math.Max(1, horde.Size));
        }
        if (delve != null)
        {
            var r = Price(delve.Level, delve.Tier, DelveRules.SiteType);
            long xp = DelveRules.PaidExperience(r.Experience, delve.Depth);
            return new PvePayDto(xp, GoldRules.GoldForClear(xp), RunRewardCalculator.PlannedEnemies(delve.Tier, tuning, DelveRules.SiteType));
        }
        if (marches != null)
        {
            var r = Price(marches.Level, marches.Tier, MarchesRules.SiteType);
            return new PvePayDto(r.Experience, r.Gold, RunRewardCalculator.PlannedEnemies(marches.Tier, tuning, MarchesRules.SiteType));
        }

        if (TroubleRoad.IsSiteId(siteId)) return await RoadPayPreviewAsync(gameInstanceId, siteId);
        if (UprisingRules.IsSiteId(siteId)) return await UprisingPayPreviewAsync(gameInstanceId, siteId);
        if (FactionSiegeRules.IsSiteId(siteId)) return await FactionSiegePayPreviewAsync(gameInstanceId, siteId);

        // A site of the world: as ClaimAsync prices it, from the world as it stands now.
        var worldRow = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        if (worldRow == null) return null;
        var world = JsonNode.Parse(worldRow.GameData);
        var resolved = world == null ? null : WorldRegionBlob.ResolveSite(world, siteId);
        if (resolved == null) return null;

        bool boss = SiteClaimEndsOnBoss(resolved);
        // A hunt is fought at its own level (bases B3b).
        // A fight together is priced at the host's level (siteLevel), for both.
        int level = siteLevel ?? (userId == null ? FightLevel(resolved) : await FightLevelForAsync(gameInstanceId, userId, resolved));
        var site = Price(level, resolved.Site.Tier, resolved.Site.Type, boss);
        double rats = RegionConditionRules.ClearPayFactor(RegionConditionRules.At(gameInstanceId.ToString(),
            resolved.Region.RegionId, DateTime.UtcNow, WorldRegionBlob.ReadAllRegions(world!)), resolved.Site.Type);
        bool realmBoon = await RealmGoalService.BoonOnAsync(_context, gameInstanceId, DateTime.UtcNow);
        ApplySiteFactors(site, rats, realmBoon);
        return new PvePayDto(site.Experience, site.Gold,
            RunRewardCalculator.PlannedEnemies(resolved.Site.Tier, tuning, resolved.Site.Type, boss));
    }

    /// <summary>A clear's experience and gold, no gear: the pricing every claim starts from.</summary>
    private RunRewards Price(int level, int tier, LocationType site, bool forceBoss = false) =>
        RunRewardCalculator.Calculate(level, tier, _content.RunTuning, null, Random.Shared, site: site, forceBoss: forceBoss);

    /// <summary>A wild keep's claim ends on a boss whatever the tier (ClickUp 18), and is priced as one.</summary>
    internal static bool SiteClaimEndsOnBoss(SiteResolution resolved) =>
        resolved.Site.Type == LocationType.Castle && StewardRules.ClaimEndsOnBoss(resolved.Region);

    /// <summary>A warband's experience: a camp's at its level, scaled by its size against a camp's planned fight.</summary>
    internal static long PackExperience(long campExperience, int packSize) =>
        Math.Max(1, (long)Math.Round(campExperience * HordeRules.PackShareOfACamp(packSize)));

    /// <summary>
    /// What the land adds to a site's clear: a Plague of Rats (a cave or ruin pays more, Active Content C) and the realm's
    /// boon (a tenth more gold, Active Content B). Gold follows the experience, then the boon.
    /// </summary>
    internal static void ApplySiteFactors(RunRewards rewards, double rats, bool realmBoon)
    {
        if (rats != 1.0)
        {
            rewards.Experience = (long)Math.Round(rewards.Experience * rats);
            rewards.Gold = GoldRules.GoldForClear(rewards.Experience);
        }
        if (realmBoon) rewards.Gold = RealmGoalRules.WithBoon(rewards.Gold);
    }
}
