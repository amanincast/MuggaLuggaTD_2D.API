using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using MuggaLuggaTD_2D.API.Services.Coop;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// Where the players of a party stand on THE ROAD (design party §7, Unity repo): what a win would do for each (<see cref="PartyDeeds"/>), and the
/// fight that counts for the most of them. It only reads: a step is written down as its own player's path is read.
/// </summary>
public static class PartyRoad
{
    /// <summary>Where one player stands. <c>Step</c>: what their bar names, of the opening chapters or the road; null at the road's end. <c>Current</c>: the road's own, null while the opening is not done.</summary>
    internal sealed record Stand(string UserId, string? Step, string? Current, HashSet<string> Done, bool EarthOpen, int Deepest);

    internal static async Task<Stand> StandAsync(ApplicationDbContext context, Guid realm, int season, string userId, IReadOnlyList<WorldRegionData> regions, bool underworldOpen)
    {
        var row = await context.FirstStepsProgress.AsNoTracking().FirstOrDefaultAsync(p => p.GameInstanceId == realm && p.UserId == userId);
        IReadOnlyCollection<string> recorded = row?.RoadKeys.ToList() ?? new List<string>();
        var done = RoadRules.Done(recorded, await RoadRecord.FactsAsync(context, realm, userId, season, recorded, regions, underworldOpen));
        // The opening by its record, which every read of a player's own path brings up to date.
        string? opening = row == null ? GuidedPathRules.Steps[0].Key : GuidedPathRules.Current(RoadRecord.PathOf(row));
        string? current = opening != null ? null : RoadRules.Current(done, WorldRuleSets.IsBases(regions.FirstOrDefault()), underworldOpen);
        return new Stand(userId, opening ?? current, current, done,
            await DelveService.IsUnlockedAsync(context, realm, userId), await DelveService.DeepestOfAsync(context, realm, userId));
    }

    /// <summary>What a win at these terms does for a player's road, for their seat in the lobby; null when there is nothing to say (the leader's own land).</summary>
    internal static async Task<CoopWorthDto?> WorthAsync(ApplicationDbContext context, Guid realm, CoopTerms terms, CoopDeed? deed, string userId, bool leads, Func<Task<bool>> underworldOpen)
    {
        if (!leads && deed is not { Shared: true }) return new CoopWorthDto(PartyDeeds.Pay, Chest: await ChestLeftAsync(context, terms, userId));
        if (deed == null) return null;
        // The leader's own, which nobody could begin who has it done: a place of their road, the Marches, the Sovereign, a gate of the Underworld.
        if (!deed.Shared) return new CoopWorthDto(PartyDeeds.Counts, deed.Step);
        var stand = await StandAsync(context, realm, await RiftbornWorldService.SeasonAsync(context, realm), userId, await RiftService.RegionsAsync(context, realm), await underworldOpen());
        var worth = WorthOf(stand, terms.Depth, deed);
        return worth.Worth == PartyDeeds.Pay ? worth with { Chest = await ChestLeftAsync(context, terms, userId) } : worth;
    }

    /// <summary>Whether a win at these terms gives this player a Great Rift's chest: at its Heart, once a rift, however many Hearts they have won.</summary>
    private static async Task<bool> ChestLeftAsync(ApplicationDbContext context, CoopTerms terms, string userId) =>
        RiftRules.TryParseSiteId(terms.Target, out var id, out int place) && place == RiftRules.HeartIndex && Guid.TryParse(id, out var rift)
        && await context.Rifts.AsNoTracking().AnyAsync(r => r.Id == rift && r.Kind == RiftKind.Great)
        && !await context.RiftContributions.AsNoTracking().AnyAsync(c => c.RiftId == rift && c.UserId == userId && c.ChestRarity != null);

    private static CoopWorthDto WorthOf(Stand stand, int depth, CoopDeed deed) =>
        deed.Step == null
            ? new CoopWorthDto(depth > stand.Deepest ? PartyDeeds.Counts : PartyDeeds.Pay)   // a leg between the road's checkpoints
            : new CoopWorthDto(PartyDeeds.Worth(deed.Step, stand.Done, stand.Current), deed.Step, stand.Step);

    /// <summary>Each member's next step and best company, in the party's order, and the party's next fight.</summary>
    /// <param name="blocked">Who has a block between them and whoever asks, for the moment before it takes them out of the party: nothing is told of them.</param>
    internal static async Task<SocialRoadDto> OfAsync(ApplicationDbContext context, ILogger logger, SocialParty party, string leader, ICollection<string> blocked,
        UnderworldSettings underworld)
    {
        var realm = party.GameInstanceId;
        int season = await RiftbornWorldService.SeasonAsync(context, realm);
        var regions = await RiftService.RegionsAsync(context, realm);
        bool open = await UnderworldService.IsOpenAsync(context, underworld, realm);
        var stands = new List<Stand>();
        var members = new List<SocialRoadMemberDto>();
        foreach (var id in party.Members.Where(m => !blocked.Contains(m.UserId)).OrderBy(m => m.JoinedAt).ThenBy(m => m.UserId, StringComparer.Ordinal).Select(m => m.UserId))
        {
            var stand = await StandAsync(context, realm, season, id, regions, open);
            stands.Add(stand);
            members.Add(new SocialRoadMemberDto(id, stand.Step, await BestCompanyLevelAsync(context, logger, realm, id)));
        }
        return new SocialRoadDto(members, blocked.Contains(leader) ? null : await NextFightAsync(context, realm, season, stands, leader, regions));
    }

    /// <summary>The level of a player's strongest company, wherever it stands; 0 for none.</summary>
    private static async Task<int> BestCompanyLevelAsync(ApplicationDbContext context, ILogger logger, Guid realm, string userId)
    {
        var companies = await context.PlayerParties.AsNoTracking().Where(p => p.GameInstanceId == realm && p.UserId == userId)
            .Select(p => p.CharacterIdsJson).ToListAsync();
        if (companies.Count == 0) return 0;
        var save = await MarchingArmy.LoadPlayerSaveAsync(context, logger, realm, userId);
        return companies.Select(MarchingArmy.ReadIds).Where(ids => ids.Count > 0)
            .Select(ids => AutoFightRules.CompanyLevel(AutoFightService.LevelsOf(save, ids))).DefaultIfEmpty(0).Max();
    }

    /// <summary>
    /// Of the fights the leader could take the party to now, the one that counts for the most of it, at once or later; null when none does for two.
    /// A tie goes to the leader's own step, then to what does not wait (a rift closes, the gate does not), then to the road's order.
    /// </summary>
    private static async Task<SocialNextFightDto?> NextFightAsync(ApplicationDbContext context, Guid realm, int season, List<Stand> stands, string leaderId,
        IReadOnlyList<WorldRegionData> regions)
    {
        var leader = stands.First(s => s.UserId == leaderId);
        var found = new List<SocialNextFightDto>();
        void Add(string kind, string target, string step, int level, Func<Stand, bool> comes, string? regionId = null, DateTime? closesAt = null)
        {
            var worth = stands.Where(comes).Select(s => (s.UserId, Worth: PartyDeeds.Worth(step, s.Done, s.Current))).ToList();
            found.Add(new SocialNextFightDto(kind, target, step, level, regionId, closesAt,
                worth.Where(w => w.Worth == PartyDeeds.Counts).Select(w => w.UserId).ToList(), worth.Where(w => w.Worth == PartyDeeds.Kept).Select(w => w.UserId).ToList()));
        }

        var now = DateTime.UtcNow;
        var rifts = await context.Rifts.AsNoTracking().Where(r => r.GameInstanceId == realm && r.SeasonNumber == season && r.Kind == RiftKind.Great && r.ClosesAt > now).ToListAsync();
        foreach (var rift in rifts.Where(r => RiftRules.CanFight(r.Stage)))
        {
            if (regions.FirstOrDefault(r => r.RegionId == rift.RegionId) is not { } land || !RiftService.IsRoadLand(land)) continue;
            var won = await RiftService.GreatPlacesWonAsync(context, realm, season, leaderId, regions, rift.Id);
            for (int place = 0; place <= RiftRules.HeartIndex; place++)
                if (RiftRules.MayEnter(RiftKind.Great, place, won))
                    Add(CoopRules.Kinds.Rift, RiftRules.SiteId(rift.Id.ToString(), place), PartyDeeds.StepOfPlace(place)!,
                        RiftRules.SiteLevel(RiftKind.Great, land.Tier, place), _ => true, rift.RegionId, DateTime.SpecifyKind(rift.ClosesAt, DateTimeKind.Utc));
        }

        if (await RiftbornWorldService.OpenedByAsync(context, realm, season) != null)
        {
            int won = await RiftbornWorldService.WonAsync(context, realm, season, leaderId, regions);
            for (int place = 0; place < RiftbornWorldRules.GatePlaces; place++)
                if (RiftbornWorldRules.WhyNotGate(true, won, place) == null)
                    Add(CoopRules.Kinds.Gate, RiftbornWorldRules.GateSiteId(place), PartyDeeds.StepOfPlace(place)!, RiftbornWorldRules.GateLevel(place), _ => true);
        }

        foreach (var (depth, step) in PartyDeeds.Depths)
        {
            bool Comes(Stand s) => s.EarthOpen && s.Deepest >= depth - 1;
            if (Comes(leader)) Add(CoopRules.Kinds.Delve, DelveRules.SiteId(depth), step, DelveRules.Level(depth), Comes);
        }

        return found.Where(f => f.Now.Count + f.Later.Count > 1)
            .OrderByDescending(f => f.Now.Count + f.Later.Count).ThenByDescending(f => f.Step == leader.Current)
            .ThenByDescending(f => f.Now.Count).ThenByDescending(f => f.ClosesAt != null)
            .FirstOrDefault();   // in the order they were found, which is the road's
    }
}
