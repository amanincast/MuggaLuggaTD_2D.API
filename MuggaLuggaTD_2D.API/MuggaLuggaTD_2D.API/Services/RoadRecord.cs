using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// What the long road (<see cref="RoadRules"/>) keeps and reads: <see cref="FirstStepsProgress.Road"/> and
/// <see cref="ApplicationUser.RoadWalked"/>. Static, because what must be kept happens all over the server: land lost, a
/// geode cracked, a company given its orders.
/// </summary>
public static class RoadRecord
{
    /// <summary>
    /// The player's row in this realm, made if they have none. The one place that makes it: the chapters they have finished
    /// before are settled here, once, so finishing one later never changes what they are shown halfway through it.
    /// </summary>
    public static async Task<FirstStepsProgress> RowAsync(ApplicationDbContext context, Guid realm, string userId)
    {
        var row = context.FirstStepsProgress.Local.FirstOrDefault(p => p.GameInstanceId == realm && p.UserId == userId)
                  ?? await context.FirstStepsProgress.FirstOrDefaultAsync(p => p.GameInstanceId == realm && p.UserId == userId);
        if (row != null) return row;
        row = new FirstStepsProgress { GameInstanceId = realm, UserId = userId, ChaptersBefore = await WalkedAsync(context, userId) };
        context.FirstStepsProgress.Add(row);
        return row;
    }

    /// <summary>
    /// Puts <paramref name="keys"/> on the player's road, to be saved with the deed itself, in its transaction. Unlike
    /// <see cref="FirstStepsService.RecordAsync"/> it never lets one go: the realm does not show these steps afterwards. Save
    /// it apart from anything that <see cref="Concurrency.RetryAsync{T}"/> would save again, which reloads the row and loses it.
    /// </summary>
    public static async Task NoteAsync(ApplicationDbContext context, Guid realm, string userId, params string[] keys)
    {
        var row = await RowAsync(context, realm, userId);
        var fresh = keys.Except(row.RoadKeys).ToList();
        if (fresh.Count == 0) return;
        row.Road = string.Join(',', row.RoadKeys.Concat(fresh));
        row.UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// The key that a player has seen a world's crossing (worlds-story §7.1): once a season, on any PC. Kept through leaving the realm
    /// (<see cref="StripAsync"/>); the season's close clears it with the row.
    /// </summary>
    public static string SeenKey(OtherWorld world) => SeenPrefix + OtherWorldRules.Key(world);

    private const string SeenPrefix = "saw:";

    /// <summary>The key that this player has been written to about the Underworld's opening this season (<see cref="UnderworldService.TellOpenAsync"/>). Leaving drops it, as it does their letters.</summary>
    public const string UnderworldToldKey = "told:underworld";

    /// <summary>The worlds whose crossing this row says was seen, by <see cref="OtherWorldRules.Key"/>.</summary>
    public static List<string> SeenIn(FirstStepsProgress? row) =>
        (row?.RoadKeys ?? Array.Empty<string>()).Where(k => k.StartsWith(SeenPrefix, StringComparison.Ordinal)).Select(k => k[SeenPrefix.Length..]).ToList();

    /// <summary>The furthest chapter this account has ever finished, in any realm and season.</summary>
    public static Task<int> WalkedAsync(ApplicationDbContext context, string userId) =>
        context.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.RoadWalked).FirstOrDefaultAsync();

    /// <summary>
    /// Raises <see cref="ApplicationUser.RoadWalked"/> to <paramref name="chapter"/>; never lowers it. By itself and at once,
    /// since a login writes back the whole account as it read it (the column is not written with the entity).
    /// </summary>
    public static async Task RaiseAsync(ApplicationDbContext context, string userId, int chapter)
    {
        if (context.Database.IsRelational())
        {
            await context.Users.Where(u => u.Id == userId && u.RoadWalked < chapter)
                .ExecuteUpdateAsync(set => set.SetProperty(u => u.RoadWalked, chapter));
            return;
        }
        var user = await context.Users.FirstOrDefaultAsync(u => u.Id == userId);
        if (user == null || user.RoadWalked >= chapter) return;
        user.RoadWalked = chapter;
        await context.SaveChangesAsync();
    }

    /// <summary>
    /// What the realm shows of the road, asked only for the steps <paramref name="recorded"/> lacks: the path is read on
    /// every screen, and a step once written down is never asked about again.
    /// </summary>
    /// <param name="underworldOpen">Whether the Underworld is open in the realm (<see cref="UnderworldService.IsOpenAsync(Guid)"/>): nothing is asked of it while it is shut.</param>
    public static async Task<RoadRules.Facts> FactsAsync(ApplicationDbContext context, Guid realm, string userId, int season,
        IReadOnlyCollection<string> recorded, IReadOnlyList<WorldRegionData> regions, bool underworldOpen)
    {
        var facts = new RoadRules.Facts();
        bool Missing(params string[] steps) => steps.Any(s => !recorded.Contains(s));

        if (Missing(RoadRules.Land)) facts.Land = Land(userId, recorded, regions);
        bool bases = WorldRuleSets.IsBases(regions.FirstOrDefault());
        if (bases)
        {
            facts.Founded = RoadRules.HasFounded(userId, regions);
            if (Missing(RoadRules.Walls)) facts.Walled = await TowerStandsAsync(context, realm, userId, regions);
        }
        else if (Missing(RoadRules.Fortify))
            facts.Fortified = await context.RegionFortifications.AnyAsync(f => f.GameInstanceId == realm && f.UserId == userId);
        if (Missing(RoadRules.Patrol))
            facts.Patrolled = await context.PlayerParties.AnyAsync(p =>
                p.GameInstanceId == realm && p.UserId == userId && p.AutoMode && (p.AutoOrder == AutoOrder.Patrol || p.AutoOrder == AutoOrder.Guard));

        string earth = OtherWorldRules.Key(OtherWorld.Earth);
        if (Missing(RoadRules.Envoy))
            facts.EarthOpen = await context.PlayerOtherWorlds.AnyAsync(w => w.GameInstanceId == realm && w.UserId == userId && w.World == earth);
        if (Missing(RoadRules.Through))
            facts.CompanyInEarth = await context.PlayerParties.AnyAsync(p => p.GameInstanceId == realm && p.UserId == userId && p.WorldId == earth);
        if (Missing(RoadRules.Through, RoadRules.DepthFive, RoadRules.Foreman, RoadRules.Matriarch, RoadRules.Champion))
            facts.Deepest = await context.PlayerDelves.Where(d => d.GameInstanceId == realm && d.UserId == userId)
                .Select(d => d.Deepest).FirstOrDefaultAsync();

        if (Missing(RoadRules.Breach, RoadRules.Hollow, RoadRules.Heart))
        {
            // A fight won at the Riftborn's gate is the same fight, so it counts here too.
            int won = await RiftbornWorldService.WonAsync(context, realm, season, userId, regions);
            facts.GreatWins = Enumerable.Range(0, RiftbornWorldRules.GatePlaces).Where(place => (won & (1 << place)) != 0).ToHashSet();
        }
        // The ledger's own words, not read as items: a piece that cannot be read must not stop a season from closing. With a
        // space too: that is how Postgres writes a piece a migration has changed.
        // Read whole, so only once the Matriarch has fallen, which comes before it on the road.
        if (Missing(RoadRules.Gem) && (recorded.Contains(RoadRules.Matriarch) || facts.Deepest >= RoadRules.MatriarchAt))
            facts.GemSet = await context.ItemGrants.AnyAsync(g => g.GameInstanceId == realm && g.UserId == userId && 
                (g.ItemJson.Contains("\"Gem\":\"") || g.ItemJson.Contains("\"Gem\": \"")));
        // Chapter IX's turn comes after the Rift Lord's, and X's after IX's first step: before then nobody is asked about, as the path is read on every screen.
        if (recorded.Contains(RoadRules.Heart) || facts.GreatWins.Contains(RiftRules.HeartIndex))
            await AddBeyondAsync(context, facts, recorded, realm, userId, season);
        // Chapter XI's deeds count from the day the Underworld opens, whatever chapter the player is in.
        if (underworldOpen) await AddBelowAsync(context, facts, recorded, realm, userId, season);
        return facts;
    }

    /// <summary>
    /// Chapters IX and X, from the player's road, their own win over the Sovereign and their attempts at its Echo this season. All of it stays until the season closes or
    /// they leave. Attempts, not shares: a share outlives leaving, and whoever joins again walks the road anew.
    /// </summary>
    private static async Task AddBeyondAsync(ApplicationDbContext context, RoadRules.Facts facts, IReadOnlyCollection<string> recorded, Guid realm,
        string userId, int season)
    {
        bool Missing(params string[] steps) => steps.Any(s => !recorded.Contains(s));
        if (Missing(RoadRules.Beyond, RoadRules.TierFive, RoadRules.TierSix, RoadRules.TierSeven))
        {
            // Before the traveller's row is asked for: a company can be through before the road is first read, which makes it.
            string riftborn = OtherWorldRules.Key(OtherWorld.Riftborn);
            facts.WentBeyond = Missing(RoadRules.Beyond)
                && await context.PlayerParties.AnyAsync(p => p.GameInstanceId == realm && p.UserId == userId && p.WorldId == riftborn);
            var traveller = await context.RiftbornTravellers.AsNoTracking()
                .Where(t => t.GameInstanceId == realm && t.SeasonNumber == season && t.UserId == userId).Select(t => (Guid?)t.Id).FirstOrDefaultAsync();
            if (traveller is { } id)
            {
                var regions = await RiftbornWorldService.RegionsOfAsync(context, id, tracked: false);
                facts.RoadFreed = RiftbornWorldService.FirstFreedMask(regions.Values);
                facts.WentBeyond |= regions.Count > 0;
            }
        }
        if (Missing(RoadRules.Beyond) && !facts.WentBeyond || !Missing(RoadRules.Fall, RoadRules.Echo)) return;
        facts.FelledSovereign = Missing(RoadRules.Fall) && await SovereignService.FelledAtAsync(context, realm, season, userId) != null;
        facts.StoodAgainstEcho = Missing(RoadRules.Echo) && await context.RiftbornAttempts.AnyAsync(a =>
            a.GameInstanceId == realm && a.UserId == userId && a.Waking.SeasonNumber == season);
    }

    /// <summary>Chapter XI, from the player's way down and their own win over the Lord of Death this season.</summary>
    private static async Task AddBelowAsync(ApplicationDbContext context, RoadRules.Facts facts, IReadOnlyCollection<string> recorded, Guid realm,
        string userId, int season)
    {
        bool Missing(params string[] steps) => steps.Any(s => !recorded.Contains(s));
        if (Missing(RoadRules.Gates, RoadRules.Threshold, RoadRules.River, RoadRules.Mourning))
        {
            var rows = await UnderworldService.RegionsOfAsync(context, realm, season, userId, tracked: false);
            facts.UnderworldFreed = UnderworldService.FirstFreedMask(rows.Values);
            if (Missing(RoadRules.Gates) && rows.Count > 0)
            {
                int days = await context.GameInstances.Where(g => g.Id == realm).Select(g => g.SeasonLengthDays).FirstAsync();
                facts.WentBelow = rows.Values.Any(r => UnderworldService.HasGone(r, days));
            }
        }
        string underworld = OtherWorldRules.Key(OtherWorld.Underworld);
        if (Missing(RoadRules.Gates) && !facts.WentBelow)
            facts.WentBelow = await context.PlayerParties.AnyAsync(p => p.GameInstanceId == realm && p.UserId == userId && p.WorldId == underworld);
        if (Missing(RoadRules.Lord))
            facts.FelledLord = await UnderworldService.FelledAsync(context, realm, season, userId);
    }

    /// <summary>
    /// Whether a tower stands on land the player holds (<see cref="RoadRules.Facts.Walled"/>): walls and towers are on no map, so from the
    /// rows of what is built. Asked only while <see cref="RoadRules.Walls"/> is not recorded.
    /// </summary>
    public static async Task<bool> TowerStandsAsync(ApplicationDbContext context, Guid realm, string userId, IReadOnlyList<WorldRegionData> regions)
    {
        var held = regions.Where(r => r.IsOwnedByPlayer(userId)).ToDictionary(r => r.RegionId, StringComparer.Ordinal);
        if (held.Count == 0) return false;
        var ids = held.Keys.ToList();
        var rows = await context.RegionBuilds.AsNoTracking()
            .Where(b => b.GameInstanceId == realm && b.OwnerUserId == userId && ids.Contains(b.RegionId)).ToListAsync();
        return rows.Any(row => RegionBuildService.PiecesOn(held[row.RegionId], row).Pieces.Any(p => RoadRules.IsTower(p.Kind)));
    }

    /// <summary>
    /// What BUILD allows the player now (<see cref="RoadRules.BuildLock"/>), or null when nothing is locked. From the record and the map
    /// in hand, with nothing written: it is asked inside a build order or a Keep raise, under the realm's lock. A path step the realm shows
    /// but the record lacks reads as the path unfinished, so the lock stays off: any doubt leaves BUILD open.
    /// </summary>
    public static async Task<RoadRules.BuildLock?> BuildLockAsync(ApplicationDbContext context, Guid realm, string userId,
        FirstStepsProgress? row, IReadOnlyList<WorldRegionData> regions)
    {
        if (row == null || !WorldRuleSets.IsBases(regions.FirstOrDefault())) return null;
        if (GuidedPathRules.Current(PathOf(row)) != null) return null;
        var facts = new RoadRules.Facts
        {
            Land = Land(userId, row.RoadKeys, regions),
            Founded = RoadRules.HasFounded(userId, regions),
        };
        var current = RoadRules.Current(RoadRules.Done(row.RoadKeys, facts), bases: true, underworldOpen: false);   // chapter V is never passed over
        if (current == RoadRules.Walls && await TowerStandsAsync(context, realm, userId, regions)) return null;
        return RoadRules.BuildLock.For(current, RoadRules.MissingWorks(userId, regions));
    }

    /// <summary>The regions that count for <see cref="RoadRules.Land"/>: held now, shared in cleansing, or kept from when they were.</summary>
    private static HashSet<string> Land(string userId, IEnumerable<string> recorded, IReadOnlyList<WorldRegionData> regions)
    {
        var land = RoadRules.LandIn(recorded).ToHashSet(StringComparer.Ordinal);
        foreach (var region in regions)
            if (region.IsOwnedByPlayer(userId) || (HordeRules.IsCleansed(region) && HordeRules.Stakeholders(region).Contains(userId)))
                land.Add(region.RegionId);
        return land;
    }

    /// <summary>
    /// The furthest chapter each player of the realm has finished this season, and the furthest learned (<see cref="RoadRules.Learned"/>),
    /// for its close. From the record, and from what the realm still shows of the road: the last deeds may not have been read yet. Nobody is paid here.
    /// </summary>
    public static async Task<Dictionary<string, (int Finished, int Learned)>> FinishedAsync(ApplicationDbContext context, Guid realm, int season,
        IReadOnlyList<WorldRegionData> regions, bool underworldOpen)
    {
        var finished = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        bool bases = WorldRuleSets.IsBases(regions.FirstOrDefault());
        foreach (var row in await context.FirstStepsProgress.AsNoTracking().Where(p => p.GameInstanceId == realm).ToListAsync())
        {
            var path = PathOf(row);
            var facts = GuidedPathRules.Current(path) != null || RoadRules.Current(row.RoadKeys.ToList(), bases, underworldOpen) == null ? null
                : await FactsAsync(context, realm, row.UserId, season, row.RoadKeys, regions, underworldOpen);
            var road = RoadRules.Done(row.RoadKeys, facts);
            finished[row.UserId] = (RoadRules.Finished(path, road), RoadRules.Learned(path, road));
        }
        return finished;
    }

    /// <summary>The path's steps done by a row's own record, with the chapters learned before counted.</summary>
    internal static HashSet<string> PathOf(FirstStepsProgress row) =>
        GuidedPathRules.Done(row.DoneSteps,
            new GuidedPathRules.Facts { UserId = row.UserId, ChestOpened = row.ChestOpenedAt != null, ChaptersBefore = row.ChaptersBefore });

    /// <summary>
    /// The chapter each player of the realm has finished this season by the record alone, for the standings: no read of the
    /// realm per player, so it may lag the last deed until the player's own path is read (the bar does, on every screen).
    /// </summary>
    public static async Task<Dictionary<string, int>> RecordedAsync(ApplicationDbContext context, Guid realm, IReadOnlyCollection<string> members)
    {
        var finished = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in await context.FirstStepsProgress.AsNoTracking()
                     .Where(p => p.GameInstanceId == realm && members.Contains(p.UserId)).ToListAsync())
            finished[row.UserId] = RoadRules.Finished(PathOf(row), RoadRules.Done(row.RoadKeys, null));
        return finished;
    }

    /// <summary>
    /// Leaving the realm: the row stays until the season ends, stripped to what has been paid and seen, so that joining again walks the
    /// road anew and is not paid twice. After the map is saved, which notes the land being left.
    /// </summary>
    public static async Task StripAsync(ApplicationDbContext context, Guid realm, string userId)
    {
        var row = await context.FirstStepsProgress.FirstOrDefaultAsync(p => p.GameInstanceId == realm && p.UserId == userId);
        if (row == null) return;
        var paid = GuidedPathRules.RewardedChapters.Select(GuidedPathRules.RewardKey).Append(GuidedPathRules.GiftKey).ToHashSet();
        row.Done = string.Join(',', row.DoneSteps.Where(paid.Contains));
        row.Road = string.Join(',', row.RoadKeys.Where(k => RoadRules.IsRewardKey(k) || k.StartsWith(SeenPrefix, StringComparison.Ordinal)));
        row.TargetRegionId = null;
        row.MarchesRegionId = null;
        row.MarchesTries = 0;
        row.UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>Joining a realm left earlier this season: they start again, with what the account has learned since.</summary>
    public static async Task StartAgainAsync(ApplicationDbContext context, Guid realm, string userId)
    {
        var row = await context.FirstStepsProgress.FirstOrDefaultAsync(p => p.GameInstanceId == realm && p.UserId == userId);
        if (row == null) return;
        row.ChaptersBefore = await WalkedAsync(context, userId);
        row.KeepsAll = false;
    }
}
