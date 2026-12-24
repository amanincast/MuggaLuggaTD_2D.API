using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;
using StateManagement.Models;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MuggaLuggaTD_2D.API.Services;

public partial class WorldPveService
{
    // -----------------------------------------------------------------
    // A rift's fight, split so a fight together opens it the solo way (coop-fights #4)
    // -----------------------------------------------------------------

    /// <summary>A rift fight a player may begin: everything checked, nothing written. <c>SiteId</c> is the site's one true id.</summary>
    internal sealed record RiftGo(Rift Rift, int Index, string SiteId, RiftEncounterDto Encounter, PlayerParty? Company, List<string> Fighters);

    /// <summary>
    /// Whether the player may fight this rift site with this company, or with <paramref name="heroes"/> of it (co-op: only the two
    /// named go in): the rift open, the empower level one it takes, past their own lockout, a Great Rift's places in order, a Lesser
    /// Rift theirs to close, the company at rest in its region and able to fight. Reads only; the crystals are not looked at.
    /// </summary>
    internal async Task<(PveOutcome Outcome, RiftGo? Go)> CheckRiftAsync(Guid gameInstanceId, string userId, Rift rift, int index,
        int empower, Guid? partyId, IReadOnlyCollection<string>? heroes = null)
    {
        string siteId = RiftRules.SiteId(rift.Id.ToString(), index);
        // A Great Rift's end is the clock's, not the sweep's that marks it a little later: a fight begun in time earns its chest.
        var now = DateTime.UtcNow;
        if (!RiftRules.CanFight(rift.Stage) || (rift.Kind == RiftKind.Great && now >= rift.ClosesAt))
            return (new PveOutcome(PveError.NotPveTarget, rift.Stage == RiftStage.Omen
                ? "The rift has not opened yet."
                : "That rift is closed."), null);

        if (!RiftEmpowerRules.IsValid(rift.Kind, empower))
            return (new PveOutcome(PveError.NotPveTarget, rift.Kind == RiftKind.Great
                ? $"A Great Rift's fight can be empowered up to {RiftEmpowerRules.MaxLevel}."
                : "Only a Great Rift's fight can be empowered."), null);

        if (await WhyRiftLockedAsync(gameInstanceId, userId, siteId, now) is { } locked) return (locked, null);

        var worldRow = await _context.WorldViewGameData.AsNoTracking()
            .FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        if (worldRow == null)
            return (new PveOutcome(PveError.WorldNotFound, "World view data not found."), null);
        var world = JsonNode.Parse(worldRow.GameData);
        var regionNode = WorldRegionBlob.FindRegion(world, rift.RegionId);
        if (regionNode == null)
            return (new PveOutcome(PveError.LocationNotFound, "The rift's region is gone."), null);
        var region = WorldRegionBlob.ReadRegion(regionNode);

        // A Great Rift's places are won in order, over as many rifts as it takes (long-road §4.4).
        if (rift.Kind == RiftKind.Great && index > 0)
        {
            var won = await RiftService.GreatPlacesWonAsync(_context, gameInstanceId, rift.SeasonNumber, userId,
                WorldRegionBlob.ReadAllRegions(world), rift.Id);
            if (!RiftRules.MayEnter(rift.Kind, index, won))
                return (new PveOutcome(PveError.NotPveTarget,
                    "A Great Rift's places are won in order: the Breach, then the Hollow, then the Heart."), null);
        }

        // A Lesser Rift is its land's lord's to close (R4), and goes with the land: whoever holds the region now.
        // Land no player holds leaves it with its last lord. While someone holds its contract, it is theirs (R7).
        if (rift.Kind == RiftKind.Lesser)
        {
            string? lord = region.Ownership == LocationOwnership.Player && !string.IsNullOrEmpty(region.OwnerUserId)
                ? region.OwnerUserId : rift.TargetUserId;
            var contract = await RiftService.LiveContractAsync(_context, rift.Id);
            string? holder = contract?.Status == RiftContractStatus.Taken ? contract.HolderUserId : null;
            if (!RiftRules.MayCloseLesser(userId, lord, holder, contract?.HeldUntil, now))
            {
                bool heldByOther = holder != null && RiftRules.IsHeld(contract!.Status, contract.HeldUntil, now);
                return (new PveOutcome(PveError.NotPveTarget, heldByOther
                    ? "Someone holds this rift's contract: it is theirs to close until their hold runs out."
                    : "Only the lord of this land, or whoever holds its contract, can close this rift."), null);
            }
        }

        if (partyId == null)
            return (new PveOutcome(PveError.NoCompanyThere, "Send a company into the region first."), null);
        var company = await PartyService.CompanyInRegionAsync(_context, gameInstanceId, userId, partyId.Value, rift.RegionId);
        if (company == null)
            return (new PveOutcome(PveError.NoCompanyThere,
                "That company is not at rest in the rift's region. Send it there, and fight when it arrives."), null);

        var fighters = MarchingArmy.ReadIds(company.CharacterIdsJson)
            .Where(id => !string.IsNullOrEmpty(id)).Distinct(StringComparer.Ordinal).ToList();
        if (heroes != null)
        {
            var notThese = CoopRules.WhyNotHeroes(heroes, fighters);
            if (notThese != null) return (new PveOutcome(PveError.FightersUnavailable, notThese), null);
            fighters = heroes.ToList();
        }
        var why = await PartyService.WhyCannotFightAsync(_context, _logger, world, gameInstanceId, userId, fighters);
        if (why != null)
            return (new PveOutcome(PveError.FightersUnavailable, why), null);

        var encounter = EncounterOf(rift, index, region) with { Empower = empower };
        return (new PveOutcome(PveError.None), new RiftGo(rift, index, siteId, encounter, company, fighters));
    }

    /// <summary>Why this player's own lockout on a rift site still holds (<see cref="RiftRules.SiteLockout"/>), or null.</summary>
    internal async Task<PveOutcome?> WhyRiftLockedAsync(Guid gameInstanceId, string userId, string siteId, DateTime now)
    {
        var until = RiftRules.LockedUntil((await ClearOfAsync(gameInstanceId, userId, siteId))?.LastClearedAt);
        if (now >= until) return null;
        var minutes = Math.Max(1, (int)Math.Ceiling((until - now).TotalMinutes));
        return new PveOutcome(PveError.SiteLocked,
            $"You fought here moments ago. Try another of the rift's sites; this one is open to you again in {minutes} min.");
    }

    /// <summary>The rift fight a site id names, as the world stands now, for a helper who brings nothing of their own; null when gone.</summary>
    internal async Task<RiftEncounterDto?> RiftEncounterAsync(Guid gameInstanceId, Rift rift, int index, int empower)
    {
        var worldRow = await _context.WorldViewGameData.AsNoTracking().FirstOrDefaultAsync(w => w.GameInstanceId == gameInstanceId);
        var regionNode = worldRow == null ? null : WorldRegionBlob.FindRegion(JsonNode.Parse(worldRow.GameData), rift.RegionId);
        return regionNode == null ? null : EncounterOf(rift, index, WorldRegionBlob.ReadRegion(regionNode)) with { Empower = empower };
    }

    /// <summary>
    /// Opens a run at a rift site, its crystals already paid (<paramref name="paid"/>, the host's alone). In a fight together
    /// (<paramref name="coopFight"/>) each player's own: priced at the host's empower level, paid its share; the helper
    /// (<paramref name="guest"/>) brings no company and never carries a record of crystals paid, so no refund can hand them any.
    /// </summary>
    internal async Task<PveRun> OpenRiftAsync(Guid gameInstanceId, string userId, RiftGo go, List<MaterialGrant>? paid,
        CoopFightOf? coopFight = null, bool guest = false, string? attemptKey = null)
    {
        var now = DateTime.UtcNow;
        // Starting again keeps the open attempt's drops, its boosted piece with them. A try together carries only from tries together.
        var (carried, _) = await ReplaceOpenRunsCarryingAsync(gameInstanceId, userId, go.SiteId, now, coop: coopFight != null);

        // It has gone in: what it was sent for is done.
        if (go.Company != null) PartyService.ClearPurpose(go.Company);

        int empower = go.Encounter.Empower;
        var run = new PveRun
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LocationId = go.SiteId,
            LocationType = (int)RiftRules.SiteType,
            FighterIdsJson = MarchingArmy.WriteIds(go.Fighters),
            StartedAt = now,
            AttemptKey = attemptKey,
            RiftEmpower = empower > 0 ? empower : null,
            RiftEmpowerPaidJson = paid == null || guest ? null : JsonSerializer.Serialize(paid, DropJson),
            CoopFightId = coopFight?.Id,
            CoopPlayers = coopFight?.Players,
            CoopHeroes = coopFight?.Heroes,
            CoopGuest = coopFight == null ? null : guest,
        };
        var plan = carried;
        if (plan == null)
            plan = await PlanRiftDropsAsync(run, go.Rift.Kind, go.Index, go.Encounter);
        // What every empower level would add, each marked with the level it needs: stored whole, so the same drops wait whatever
        // level the next try is at. A plan carried from before 2.19.0 has none yet.
        if (go.Rift.Kind == RiftKind.Great && plan.All(d => d.Empower == 0))
        {
            var empowered = RiftLoot.RollEmpowered(go.Encounter.Level,
                RunRewardCalculator.PlannedEnemies(go.Encounter.Tier, _content.RunTuning, RiftRules.SiteType),
                _content.DroppableItems, Random.Shared, await RealmRarities.OddsAsync(_context, gameInstanceId));
            plan.AddRange(empowered);
        }
        StoreDrops(run, plan);
        _context.PveRuns.Add(run);
        await _context.SaveChangesAsync();
        return run;
    }

    /// <summary>A rift site won by this player at <paramref name="at"/>, alone or in a fight together: their lockout, and a Great Rift's place won. Never moved back.</summary>
    internal async Task MarkRiftFoughtAsync(Guid gameInstanceId, string userId, string siteId, DateTime at)
    {
        var clear = await ClearOfAsync(gameInstanceId, userId, siteId);
        if (clear == null)
        {
            clear = new PlayerSiteClear { GameInstanceId = gameInstanceId, UserId = userId, SiteId = siteId };
            _context.PlayerSiteClears.Add(clear);
        }
        if (clear.LastClearedAt < at) clear.LastClearedAt = at;
        await _context.SaveChangesAsync();
    }

    /// <summary>Why the host can't pay for this empower level from what they hold, or null (<see cref="RiftEmpowerRules.WhyShort"/>).</summary>
    internal async Task<string?> WhyShortOfCrystalsAsync(Guid gameInstanceId, string userId, int empower)
    {
        var (minor, major, perfect) = await CrystalsHeldAsync(gameInstanceId, userId);
        return RiftEmpowerRules.WhyShort(empower, minor, major, perfect);
    }

    /// <summary>The Dark crystals a player holds, by strength.</summary>
    private async Task<(long Minor, long Major, long Perfect)> CrystalsHeldAsync(Guid gameInstanceId, string userId)
    {
        var held = await _wallet.ReadAsync(gameInstanceId, userId);
        long Of(string crystal) => held.FirstOrDefault(m => m.MaterialName == crystal)?.Quantity ?? 0;
        return (Of(RiftEmpowerRules.MinorCrystal), Of(RiftEmpowerRules.MajorCrystal), Of(RiftEmpowerRules.PerfectCrystal));
    }

    /// <summary>Hands back the host's crystals for a fight together that never ran (<see cref="ReturnEmpowerAsync"/>), once.</summary>
    internal async Task ReturnRiftCrystalsAsync(PveRun run)
    {
        if (string.IsNullOrEmpty(run.RiftEmpowerPaidJson)) return;
        await ReturnEmpowerAsync(run.GameInstanceId, run.UserId, run);
        run.RiftEmpowerPaidJson = null;   // once: a second settle finds nothing to return
        await _context.SaveChangesAsync();
    }

    /// <summary>
    /// The helper's won rift fight: their own run's pay at its share, priced from the host's empower level, and of a Great Rift what it would
    /// have given them alone but for sealing it: their part in it, their chest if they had none from it, and that win's season points (Mike,
    /// 2026-12-23). The place and the lockout were theirs as the win was stored. The run is already taken (<see cref="Coop.ICoopKind.ClaimGuestAsync"/>).
    /// </summary>
    internal async Task<(PveOutcome Outcome, PveClaimResponse? Response)> ClaimRiftGuestAsync(Guid gameInstanceId, string userId,
        PveRun run, PveClaimRequest request)
    {
        var (rift, index, refusal) = await RiftSiteAsync(gameInstanceId, run.LocationId);
        int empower = run.RiftEmpower ?? 0;
        var encounter = rift == null ? null : await RiftEncounterAsync(gameInstanceId, rift, index, empower);
        if (rift == null || encounter == null) return (refusal ?? new PveOutcome(PveError.LocationNotFound, "That rift is gone."), null);

        var now = DateTime.UtcNow;
        // Theirs since the win was stored; written again for one stored by a server that gave guests none. It never moves back.
        await MarkRiftFoughtAsync(gameInstanceId, userId, run.LocationId, run.CoopEndedAt ?? now);
        // The chest before the pay, as the host's claim.
        var did = rift.Kind == RiftKind.Great && _rifts != null
            ? await _rifts.RecordWinAsync(rift.Id, userId, index, empower, seals: false) : new RiftWinResult();

        var (rewards, materials, goldBalance) = await PayRiftWinAsync(gameInstanceId, userId, run, request, encounter, empower,
            rift.RegionId, "coop-helper-claim");
        _logger.LogInformation("Co-op helper {User} paid at rift {Site} (run {RunId}): {Xp} XP, {Gold} gold, {Items} item(s), empower {Empower}.",
            userId, run.LocationId, run.Id, rewards.Experience, rewards.Gold, rewards.Items.Count, empower);
        return (new PveOutcome(PveError.None), new PveClaimResponse(run.LocationId, nameof(ConquestOutcome.None), rewards.Experience,
            rewards.Items, 0, materials, rewards.Gold, goldBalance, WorldRewards: false,
            LockedUntil: RiftRules.LockedUntil(run.CoopEndedAt ?? now), WorldRewardsBackAt: null,
            Rift: rift.Kind != RiftKind.Great ? null
                : new RiftWinDto(rift.Id, rift.Kind, index, rift.Stage, SealedByMe: false, did.Chest, !RiftRules.CanFight(rift.Stage) || now >= rift.ClosesAt, empower)));
    }
}
