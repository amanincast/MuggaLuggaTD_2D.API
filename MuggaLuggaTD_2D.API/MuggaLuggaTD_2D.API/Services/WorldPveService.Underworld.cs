using System.Text.Json;
using Enums;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using StateManagement.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// The gate fights of the Underworld (design underworld §6, §7, Unity repo). Begun by a company abroad there, at the region's own strength
/// and the player's step, priced at the level it is fought at. The client says a fight was won and how many fell; what broke in it decides
/// nothing, and a won claim pays the whole plan kept at its begin.
///
/// <para>A fight begun and never won is a loss, as on the Riftborn's road (<c>WorldPveService.Road.cs</c>). Everything here is in the realm's
/// turn, in the season.</para>
/// </summary>
public partial class WorldPveService
{
    /// <summary>What a gate fight was begun at, kept on the run (<see cref="PveRun.UnderworldJson"/>).</summary>
    public sealed record UnderworldRunData(int V, int Season, int Region, int Place, int Refill, int Step, int Eased)
    {
        public const int Version = 1;

        /// <summary>The run's data, or null when it has none or it is not of the place the run names.</summary>
        public static UnderworldRunData? Read(PveRun run)
        {
            if (string.IsNullOrEmpty(run.UnderworldJson)) return null;
            try
            {
                var data = JsonSerializer.Deserialize<UnderworldRunData>(run.UnderworldJson, DropJson);
                return data != null && data.V == Version && UnderworldRules.TryParsePlace(run.LocationId, out int region, out int place)
                       && data.Region == region && data.Place == place ? data : null;
            }
            catch (JsonException) { return null; }
        }

        public string Write() => JsonSerializer.Serialize(this, DropJson);
    }

    /// <summary>What waits at a place: the same land, people and rules for everyone in the realm that season.</summary>
    public static UnderworldEncounterDto UnderworldEncounter(Guid gameInstanceId, int season, int region, int place, int step, int eased)
    {
        string realm = gameInstanceId.ToString();
        var rules = UnderworldRules.RulesOf(realm, season, region, place);
        return new UnderworldEncounterDto(UnderworldRules.PlaceId(region, place), UnderworldRules.RegionId(region), season, region, place,
            UnderworldRules.FightLevel(region, place, eased), UnderworldRules.WaveTier, UnderworldRules.StrengthOf(region, step).Empower, step, eased,
            UnderworldRules.GatesIn(region, place, rules), rules.ToList(), UnderworldRules.FightKey(UnderworldRules.Land(realm, season, region), place));
    }

    private static UnderworldEncounterDto EncounterOf(Guid gameInstanceId, UnderworldRunData data) =>
        UnderworldEncounter(gameInstanceId, data.Season, data.Region, data.Place, data.Step, data.Eased);

    /// <summary>The gate fight a run was begun at, for the client to build; null for any other run.</summary>
    public async Task<UnderworldEncounterDto?> UnderworldEncounterOfAsync(Guid runId)
    {
        var run = await _context.PveRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId);
        return run != null && UnderworldRunData.Read(run) is { } data ? EncounterOf(run.GameInstanceId, data) : null;
    }

    /// <summary>What a gate fight pays, before the share per hero: an open field's of the level it is fought at, as its rules raise it.</summary>
    private PvePayDto UnderworldPayOf(UnderworldEncounterDto encounter)
    {
        var r = Price(encounter.Level, encounter.Tier, UnderworldRules.TypeOf(encounter.Place));
        return new PvePayDto(UnderworldRules.Paid(r.Experience, encounter.Step), UnderworldRules.Paid(r.Gold, encounter.Step),
            UnderworldRules.MostKills(_content.RunTuning, encounter.Place));
    }

    /// <summary>Opens a fight at a place of the Underworld with the company the request names.</summary>
    public async Task<(PveOutcome Outcome, Guid RunId)> BeginUnderworldAsync(Guid gameInstanceId, string userId, PveBeginRequest request)
    {
        static (PveOutcome, Guid) No(PveError error, string why) => (new PveOutcome(error, why), Guid.Empty);

        if (!ContractMatches(request.SharedContractVersion, out var mismatch)) return (mismatch, Guid.Empty);
        if (!UnderworldRules.TryParsePlace(request.SiteId, out int region, out int place))
            return No(PveError.LocationNotFound, "There is no such place.");
        if (request.Empower != 0)
            return No(PveError.NotPveTarget, "The land of the dead can't be empowered: it is as strong as it is.");

        // Sent again because its answer was lost: the same fight, and no loss.
        if (await SameAttemptAsync(gameInstanceId, userId, request) is { } resent && UnderworldRunData.Read(resent) != null)
            return (new PveOutcome(PveError.None), resent.Id);

        var (company, fighters, unready) = await UnderworldCompanyAsync(gameInstanceId, userId, request.PartyId);
        if (company == null) return (unready!, Guid.Empty);

        var now = DateTime.UtcNow;
        var (season, days, rows) = await SettledUnderworldAsync(gameInstanceId, userId, now, tracked: true);

        // One fight open here at a time: any left open was lost.
        var open = await _context.PveRuns.Where(r => r.GameInstanceId == gameInstanceId && r.UserId == userId && r.ClaimedAt == null
                                                     && r.CoopFightId == null && r.LocationId.StartsWith(UnderworldRules.PlacePrefix)).ToListAsync();
        foreach (var lost in open)
        {
            CountUnderworldLoss(lost, rows, season, days, now);
            _context.PveRuns.Remove(lost);
        }

        rows.TryGetValue(region, out var held);
        if (UnderworldRules.WhyNotPlace(region, place, held?.Freed ?? PathRules.StartFreed(days), UnderworldService.FirstFreedMask(rows.Values)) is { } why)
        {
            await _context.SaveChangesAsync();   // the losses found stand, whatever is refused now
            return No(PveError.NotPveTarget, why);
        }

        var here = UnderworldService.RowOf(_context, rows, gameInstanceId, season, userId, region, days);
        var data = new UnderworldRunData(UnderworldRunData.Version, season, region, place, here.Refill, here.Step, UnderworldService.EasedAt(here, region, place));
        var encounter = EncounterOf(gameInstanceId, data);
        PartyService.ClearPurpose(company);
        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LocationId = request.SiteId,
            LocationType = (int)UnderworldRules.TypeOf(place),
            FighterIdsJson = MarchingArmy.WriteIds(fighters),
            StartedAt = now,
            AttemptKey = request.AttemptKey,
            FightLevel = encounter.Level,
            UnderworldJson = data.Write(),
        };

        await PlanUnderworldAsync(run, here, encounter);
        _context.PveRuns.Add(run);
        await _context.SaveChangesAsync();

        _logger.LogInformation("Gate fight at {Site} opened by {User} with {Company} (run {RunId}, level {Level}, empower {Empower}, step {Step}, eased {Eased}, {Gates} gate(s), refill {Refill}).",
            request.SiteId, userId, company.Name, run.Id, encounter.Level, encounter.Empower, here.Step, data.Eased, encounter.Gates, here.Refill);
        return (new PveOutcome(PveError.None), run.Id);
    }

    /// <summary>The player's company beyond the grave gates and who of it fights, or why it can't: the realm has opened them, and its heroes are of the land's level.</summary>
    private async Task<(PlayerParty? Company, List<string> Fighters, PveOutcome? Refusal)> UnderworldCompanyAsync(Guid gameInstanceId, string userId,
        Guid? partyId, IReadOnlyCollection<string>? heroes = null)
    {
        if (_underworld == null || !await _underworld.IsOpenAsync(gameInstanceId))
            return (null, new List<string>(), new PveOutcome(PveError.NotPveTarget, "The grave gates are shut. They open to a realm that has felled the Sovereign Beyond."));
        return await AbroadCompanyAsync(gameInstanceId, userId, partyId, OtherWorld.Underworld, "the grave gates", heroes);
    }

    /// <summary>
    /// What a fight at a place of the player's own drops, onto its run: settled at the place's first begin in this refill and kept until it is won
    /// or lost, with its draws, so more or fewer friends never draw again. Unsaved.
    /// </summary>
    private async Task PlanUnderworldAsync(PveRun run, UnderworldRegion here, UnderworldEncounterDto encounter)
    {
        var plans = PlansOf(here.DropsJson);
        bool settled = plans.TryGetValue(encounter.Place, out var plan) && plan != null;
        if (!settled) plan = await RollUnderworldPlanAsync(run, encounter);
        if (!settled || Undrawn(plan!)) here.DropsJson = Keep(plans, encounter.Place, plan!);
        StoreDrops(run, WithTop(plan!, await UnderworldTopAsync(here, run.GameInstanceId, encounter, plan!)));
    }

    private Task<List<RunDrop>> RollUnderworldPlanAsync(PveRun run, UnderworldEncounterDto encounter)
    {
        int lowest = UnderworldRules.LowestGearTier(encounter.Region, encounter.Step);
        return PlanDropsAsync(run, encounter.Level, encounter.Tier, UnderworldRules.TypeOf(encounter.Place), lowestTier: _ => lowest);
    }

    /// <summary>
    /// The piece above Legendary this fight holds, or null: one roll a fight, made at the first begin here in this refill and written on the
    /// region, so a loss or a new start never rolls it again. The caller saves. None in a season from before the worlds' rarities.
    /// <para>Helping a friend (<paramref name="helpingAt"/>, the step of their fight), the same roll is read at that step: a harder fight's chance
    /// and gear tier, or an easier one's (Mike, 2026-12-25). It is one number, answered for every step at once, so going from fight to fight
    /// finds nothing the hardest of them didn't hold, and a hard fight lost leaves nothing better for an easy one.</para>
    /// </summary>
    private async Task<RunDrop?> UnderworldTopAsync(UnderworldRegion here, Guid gameInstanceId, UnderworldEncounterDto encounter, List<RunDrop> plan, int? helpingAt = null)
    {
        if (await RealmRarities.OddsAsync(_context, gameInstanceId) != RarityOdds.Worlds) return null;
        var rolled = TopRollsOf(here.TopDropsJson);
        string key = TopKey(here.Refill, encounter.Place);
        if (!rolled.ContainsKey(key))
        {
            var readings = TopReadings(encounter, plan, UnderworldRules.MostKills(_content.RunTuning, encounter.Place), _content.DroppableItems,
                Random.Shared.NextDouble(), Random.Shared.Next());
            foreach (var (from, reading) in readings) rolled[TopKeyAt(key, from)] = reading;
            rolled[key] = rolled[TopKeyAt(key, encounter.Step)];
            here.TopDropsJson = JsonSerializer.Serialize(rolled, DropJson);
        }
        return helpingAt is int step && rolled.TryGetValue(TopKeyAt(key, step), out var theirs) ? theirs : rolled[key];
    }

    /// <summary>What one roll gives at each of <see cref="TopSteps"/>, null for a miss. One <paramref name="seed"/>, so it is the same kind of piece at each.</summary>
    public static Dictionary<int, RunDrop?> TopReadings(UnderworldEncounterDto encounter, List<RunDrop> plan, int kills, IReadOnlyList<ItemTemplate> templates, double roll, int seed) =>
        TopSteps.ToDictionary(from => from, from => UnderworldRules.TopRarity(encounter.Region, from, roll) is { } rarity
            ? TopRarityRules.Roll(plan, rarity, encounter.Level, kills, templates, new Random(seed), UnderworldRules.LowestGearTier(encounter.Region, from))
            : null);

    /// <summary>The steps from which a fight's one roll gives something else: its chance, or its piece's lowest gear tier.</summary>
    public static readonly int[] TopSteps = { 0, TopRarityRules.HighStep, PathRules.MaxStep };

    /// <summary>Where a place's roll is kept as a fight at <paramref name="step"/> reads it, beside the player's own (<see cref="TopKey"/>).</summary>
    private static string TopKeyAt(string key, int step) => $"{key}:s{TopSteps.Last(from => from <= PathRules.Step(step))}";

    /// <summary>A gate fight lost: its region a step weaker, and its place a loss nearer easing while the region was never freed. Unsaved.</summary>
    private static void CountUnderworldLoss(PveRun run, Dictionary<int, UnderworldRegion> rows, int season, int days, DateTime endedAt)
    {
        if (run.CoopGuest == true) return;   // the host's fight, never this player's land
        // Given up before it was fought is no loss, and a fight of another season or an earlier refill says nothing about this one.
        if ((endedAt - run.StartedAt).TotalSeconds < LeastLossSeconds) return;
        if (UnderworldRunData.Read(run) is not { } lost || lost.Season != season) return;
        if (!rows.TryGetValue(lost.Region, out var row) || row.Refill != lost.Refill) return;

        int before = row.Step;
        row.Step = PathRules.StepAfterLoss(row.Step);
        if (row.FirstFreedAt == null) row.Losses = PathRules.WithLoss(row.Losses, lost.Place);
        // Every loss rolls this place's drops anew: what was shown is gone (Mike, 2026-12-23). A step down does it for the whole region, as
        // plans of a stronger step are not kept for a weaker fight. The one roll above Legendary stays (TopDropsJson).
        if (row.Step != before)
        {
            row.DropsJson = null;
            return;
        }
        var plans = PlansOf(row.DropsJson);
        if (plans.Remove(lost.Place)) row.DropsJson = plans.Count == 0 ? null : JsonSerializer.Serialize(plans, DropJson);
    }

    /// <summary>The player gave up or fell at the gates. The run is closed and the loss counted; nobody is taken.</summary>
    public async Task<(PveOutcome Outcome, PveAbandonResponse? Response)> LoseUnderworldAsync(Guid gameInstanceId, string userId, Guid runId)
    {
        var run = await _context.PveRuns.FirstOrDefaultAsync(r => r.Id == runId && r.GameInstanceId == gameInstanceId && r.UserId == userId);
        if (run == null) return (new PveOutcome(PveError.RunNotFound, "No such run for this player."), null);
        if (run.ClaimedAt != null) return (new PveOutcome(PveError.RunAlreadyClaimed, "That run has already been settled."), null);
        // A fight together ends with its other players (CoopService), which counts the host's loss.
        if (run.CoopFightId != null) return (new PveOutcome(PveError.CoopFight, "That fight has other players: leave it instead."), null);

        var now = DateTime.UtcNow;
        run.ClaimedAt = now;
        var (season, days, rows) = await SettledUnderworldAsync(gameInstanceId, userId, now, tracked: true);
        CountUnderworldLoss(run, rows, season, days, now);
        await _context.SaveChangesAsync();
        _logger.LogInformation("Gate fight at {Site} lost by {User} (run {RunId}).", run.LocationId, userId, run.Id);
        return (new PveOutcome(PveError.None), new PveAbandonResponse(new List<BloodiedDto>()));
    }

    /// <summary>
    /// Whether a win that counts is still quick enough to log: under a quarter more than the least. The fastest wins on the bench took
    /// 29 seconds a gate or more, where the least is 20. <i>(tune)</i>
    /// </summary>
    public static bool IsQuickWin(double fought, double least) => fought < least * 1.25;

    /// <summary>Pays a won gate fight, if its place is still held in the refill it was begun in, and frees the place.</summary>
    private async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimUnderworldAsync(Guid gameInstanceId, string userId, PveRun run, PveClaimRequest request)
    {
        static (PveOutcome, PveClaimResponse?) No(PveError error, string why) => (new PveOutcome(error, why), null);

        if (_underworld == null) return No(PveError.LocationNotFound, "There is no such place.");
        if (UnderworldRunData.Read(run) is not { } data) return No(PveError.RunNotFound, "That fight can't be read, so it can't be counted.");
        var encounter = EncounterOf(gameInstanceId, data);
        bool lord = UnderworldRules.IsLord(data.Region, data.Place);
        var now = DateTime.UtcNow;
        if (WhyTooFast(run, userId, UnderworldRules.LeastSeconds(data.Region, data.Place, encounter.Gates), now, $"fight of {encounter.Gates} gate(s)",
                "The gates stand as they did", "That fight was over sooner than its gates can be broken") is { } tooFast)
            return (tooFast, null);

        var instance = await _context.GameInstances.AsNoTracking().FirstAsync(g => g.Id == gameInstanceId);
        int season = instance.SeasonNumber, days = instance.SeasonLengthDays;
        // His fall lifts the realm's cap, which must never come after the season it belongs to.
        if (data.Season != season || (lord && instance.SeasonHasExpired(now)))
            return No(PveError.NotPveTarget, "That fight was in a season that is over.");

        // Shutting the switch stops what is under way too: a win there can lift the realm's cap.
        if (!await _underworld.IsOpenAsync(gameInstanceId)) return No(PveError.NotPveTarget, "The way to the Underworld is shut.");

        await TakeRunAsync(run, now);
        double fought = ((run.CoopEndedAt ?? now) - run.StartedAt).TotalSeconds, leastSeconds = UnderworldRules.LeastSeconds(data.Region, data.Place, encounter.Gates);
        bool quick = IsQuickWin(fought, leastSeconds);
        var rows = await UnderworldService.RegionsOfAsync(_context, gameInstanceId, season, userId, tracked: true);
        foreach (var r in rows.Values) UnderworldService.Settle(r, days, now);
        // Asked again of the world as it is: held in the same refill, and what must be broken before it still broken.
        string? why = rows.TryGetValue(data.Region, out var row) && row.Refill == data.Refill
            ? UnderworldRules.WhyNotPlace(data.Region, data.Place, row.Freed, UnderworldService.FirstFreedMask(rows.Values))
            : "Those graves have opened again since.";
        if (row == null || why != null)
        {
            await _context.SaveChangesAsync();
            return No(PveError.RunAlreadyClaimed, $"{why} This win pays nothing.");
        }

        SpendTop(run, data, row, season);
        row.Freed |= 1 << data.Place;
        var plans = PlansOf(row.DropsJson);
        plans.Remove(data.Place);
        row.DropsJson = plans.Count == 0 ? null : JsonSerializer.Serialize(plans, DropJson);
        bool gateBroke = data.Place == UnderworldRules.GreatGate, firstFreed = gateBroke && row.FirstFreedAt == null;
        if (gateBroke)
        {
            row.GateBrokeAt = now;
            row.FirstFreedAt ??= now;
        }
        await _context.SaveChangesAsync();

        // Before the pay: what is won after the cap is lifted counts past the old one.
        bool? lordFirst = lord ? await _underworld.FellAsync(gameInstanceId, userId) : null;
        if (firstFreed && !lord) await _underworld.GateBrokenAsync(gameInstanceId, season, userId, data.Region);

        var (rewards, materials, goldBalance) = await PayUnderworldWinAsync(gameInstanceId, userId, run, request, encounter);
        var prizes = gateBroke
            ? UnderworldPrizes(data.Region, data.Step, firstFreed, await RealmRarities.OddsAsync(_context, gameInstanceId))
            : new RoadPrize(new List<ItemSaveData>(), null, null, 0);
        if (prizes.Items.Count > 0)
        {
            // In the claim's items, so the client adds them with the rest; the DTO only says which they are.
            rewards.Items.AddRange(prizes.Items);
            await _items.GrantAsync(gameInstanceId, userId, prizes.Items, $"underworld prize run={run.Id}");
        }

        // For us to look at, never a refusal (Mike, 2026-12-23): the server can't see a fight, only how long it took.
        if (quick)
            _logger.LogWarning("Quick win at {Site} by {User} (run {RunId}): {Fought:F0}s for {Gates} gate(s) at level {Level}, empower {Empower}; the least is {Least:F0}s.",
                run.LocationId, userId, run.Id, fought, encounter.Gates, encounter.Level, encounter.Empower, leastSeconds);
        _logger.LogInformation("Gate fight at {Site} won by {User} (run {RunId}): {Xp} XP, {Items} item(s), freed {Freed}, great gate {Gate}, first {First}.",
            run.LocationId, userId, run.Id, rewards.Experience, rewards.Items.Count, row.Freed, gateBroke, firstFreed);
        return (new PveOutcome(PveError.None), new PveClaimResponse(
            run.LocationId, nameof(ConquestOutcome.RemoveLocation), rewards.Experience, rewards.Items, 0, materials,
            rewards.Gold, goldBalance, WorldRewards: true, LockedUntil: null, WorldRewardsBackAt: null,
            Underworld: new UnderworldWinDto(data.Region, data.Place, row.Freed, gateBroke, firstFreed && data.Region < UnderworldRules.Regions,
                UnderworldService.Utc(PathRules.RefillsAt(row.GateBrokeAt)),
                prizes.InfluenceItemId, prizes.ChestItemIds, prizes.Points, lordFirst)));
    }

    /// <summary>
    /// What a broken Great Gate brings beyond its fight (§7): the first time, a chest and the season points the controller awards; and its
    /// keeper's influenced piece, certain once a season for the Wardens and once for the Lord of Death, else a quarter of the time.
    /// </summary>
    internal RoadPrize UnderworldPrizes(int region, int step, bool firstFreed, RarityOdds odds = RarityOdds.Worlds)
    {
        var templates = _content.DroppableItems.ToList();
        var items = new List<ItemSaveData>();
        List<string>? chest = null;
        if (firstFreed)
        {
            // A season from before the worlds' rarities has none of theirs, in the chest as in the fights.
            var best = odds == RarityOdds.Worlds ? UnderworldRules.ChestRarity(region) : ItemRarityTypes.Legendary;
            items.AddRange(QuestRules.RollChest(templates, Random.Shared, UnderworldRules.StrengthOf(region).Level, best,
                UnderworldRules.LowestGearTier(region, step)));
            chest = items.Select(p => p.Id).ToList();
        }

        var piece = UnderworldRules.LeavesInfluence(region, firstFreed, Random.Shared.NextDouble())
            ? UnderworldRules.KeeperPiece(region, step, templates, Random.Shared, odds) : null;
        if (piece != null) items.Add(piece);
        return new RoadPrize(items, piece?.Id, chest, firstFreed ? UnderworldRules.FirstFreedPoints(region) : 0);
    }

    /// <summary>What a won gate fight pays, all granted here: its price, and the whole of its plan, whatever the client says fell.</summary>
    private async Task<(RunRewards Rewards, List<MaterialGrant> Materials, long GoldBalance)> PayUnderworldWinAsync(Guid gameInstanceId,
        string userId, PveRun run, PveClaimRequest request, UnderworldEncounterDto encounter)
    {
        var type = UnderworldRules.TypeOf(encounter.Place);
        var pay = UnderworldPayOf(encounter);
        var (dropped, materials) = DropsForClaim(run, pay.PlannedEnemies, pay.PlannedEnemies, encounter.Level, encounter.Tier, type,
            lowestTier: UnderworldRules.LowestGearTier(encounter.Region, encounter.Step));
        foreach (var grant in materials) grant.Quantity = UnderworldRules.PaidMaterials(grant.Quantity, encounter.Step);
        var rewards = new RunRewards { Experience = pay.Experience, Gold = pay.Gold, Items = dropped };
        SplitPay(run, rewards);

        string source = $"underworld run={run.Id}";
        await _wallet.GrantAsync(gameInstanceId, userId, materials, source);
        await _items.GrantAsync(gameInstanceId, userId, rewards.Items, source);
        long goldBalance = await _gold.GrantAsync(gameInstanceId, userId, rewards.Gold, source);

        // The dead have no number of their own, so their count for quests and boards is held to an open field's.
        if (_quests != null)
            await _quests.RecordAsync(gameInstanceId, userId, new QuestDeed
            {
                RegionId = null,
                Kills = new Dictionary<string, int>(QuestRules.ClampKills(request.Kills ?? new Dictionary<string, int>(), UnderworldRules.Peoples, pay.PlannedEnemies)),
            }, guest: run.CoopGuest == true);
        return (rewards, materials, goldBalance);
    }
}
