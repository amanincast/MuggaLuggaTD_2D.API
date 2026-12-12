using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.DTOs;
using MuggaLuggaTD_2D.API.Models;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// JOIN WHICH COMPANY? (company command, part C): a hero at the Hall joins a company at rest in the capital region at
/// once. Any other company is called home for them, and they are <b>pledged</b> to it: they wait at the Hall, free for
/// anything else, and join when it next rests in the capital region.
///
/// <para>A pledge is settled from how things stand at a read, not from having seen the company land, so it holds through
/// an ambush, a HALT or another march. It is dropped when the hero is put to another company or a garrison, when their place in
/// the company is given away, and when it is disbanded or goes beyond the map; one marched on a raid or siege as it comes
/// home is left behind too.</para>
/// </summary>
public partial class PartyService
{
    public Task<(PartyOutcome Outcome, PartiesResponse? Response)> JoinAsync(
        Guid gameInstanceId, string userId, Guid partyId, PartyJoinRequest request) =>
        OneMusterAtATimeAsync(_context, gameInstanceId, userId, () => JoinCoreAsync(gameInstanceId, userId, partyId, request));

    private async Task<(PartyOutcome Outcome, PartiesResponse? Response)> JoinCoreAsync(
        Guid gameInstanceId, string userId, Guid partyId, PartyJoinRequest request)
    {
        if (request.SharedContractVersion != SharedContract.Version) return (Mismatch, null);

        var world = await LoadWorldAsync(gameInstanceId);
        if (world == null) return (new PartyOutcome(PartyError.WorldNotFound, "This realm has no world yet."), null);

        var parties = await EnsureFirstAsync(gameInstanceId, userId, world);
        var party = parties.FirstOrDefault(p => p.Id == partyId);
        if (party == null) return (new PartyOutcome(PartyError.PartyNotFound, "No such company."), null);

        string hero = request.CharacterId;
        var members = MarchingArmy.ReadIds(party.CharacterIdsJson);
        // Asked twice (a second press, a lost answer): it is done already.
        if (members.Contains(hero)) return (new PartyOutcome(PartyError.None), await ResponseAsync(gameInstanceId, userId, world));

        var names = await HeroNamesAsync(gameInstanceId, userId);
        if (!names.TryGetValue(hero, out var name))
            return (new PartyOutcome(PartyError.NotYourCharacter, $"{hero} is not one of your characters."), null);
        var commitments = await CommitmentsAsync(_context, world, gameInstanceId, userId);
        if (commitments.TryGetValue(hero, out var why))
            return (new PartyOutcome(PartyError.CharacterCommitted, $"{name} is {Describe(why)}."), null);
        var theirs = parties.FirstOrDefault(p => MarchingArmy.ReadIds(p.CharacterIdsJson).Contains(hero));
        if (theirs != null)
            return (new PartyOutcome(PartyError.InAnotherCompany, $"{name} already marches with {theirs.Name}."), null);

        if (party.AutoMode)
            return (new PartyOutcome(PartyError.Busy, $"{party.Name} is on its own. STOP it first."), null);
        if (party.WorldId != null)
            return (new PartyOutcome(PartyError.Busy, $"{party.Name} is in another world. RECALL it first."), null);
        if (party.CaravanQuestId != null)
            return (new PartyOutcome(PartyError.Busy, $"{party.Name} has a caravan in its care. See it through first."), null);
        if (party.State == CompanyState.Ambushed)
            return (new PartyOutcome(PartyError.Busy, $"{party.Name} is halted by an ambush: fight or flee first."), null);
        int waiting = MarchingArmy.ReadIds(party.PledgedIdsJson).Count(id => id != hero);
        if (members.Count + waiting >= CompanyRules.MaxSize)
            return (new PartyOutcome(PartyError.TooManyMembers,
                $"{party.Name} is full{(waiting > 0 ? ", with those waiting to join it" : "")}."), null);

        var seat = CapitalOf(world, userId);
        if (seat == null) return (new PartyOutcome(PartyError.NoRoute, "You have no capital to gather at."), null);
        string capital = seat.RegionId;
        if (party.State == CompanyState.Idle && party.RegionId == capital)
        {
            members.Add(hero);
            party.CharacterIdsJson = MarchingArmy.WriteIds(members);
            ForgetPledges(parties, new[] { hero });
            await _context.SaveChangesAsync();
            _sessionLog.Log("PARTY-JOIN", $"user={userId} party={party.Id} hero={hero} members={party.CharacterIdsJson}");
            return (new PartyOutcome(PartyError.None), await ResponseAsync(gameInstanceId, userId, world));
        }

        if (party.State == CompanyState.Idle)
        {
            if (members.Count == 0)
                return (new PartyOutcome(PartyError.Empty, $"{party.Name} has nobody in it to lead it home."), null);
            // An ordinary march, with a march's own refusals and its ambush rolled. Refused, nobody is pledged.
            var (outcome, _) = await TravelAsync(gameInstanceId, userId, partyId, new PartyTravelRequest(KeepOf(seat) ?? "", request.SharedContractVersion));
            if (!outcome.Succeeded) return (outcome, null);
        }
        else if (party.State is not (CompanyState.Travelling or CompanyState.Returning) || SiteSpec.RegionIdOf(party.ToSiteId ?? "") != capital)
            return (new PartyOutcome(PartyError.Busy, $"{party.Name} is on the road. HALT it first, then call it home."), null);

        ForgetPledges(parties, new[] { hero });   // one company at a time: the last one asked
        var pledged = MarchingArmy.ReadIds(party.PledgedIdsJson);
        pledged.Add(hero);
        party.PledgedIdsJson = MarchingArmy.WriteIds(pledged);
        await _context.SaveChangesAsync();
        _sessionLog.Log("PARTY-PLEDGE", $"user={userId} party={party.Id} hero={hero} pledged={party.PledgedIdsJson}");
        return (new PartyOutcome(PartyError.None), await ResponseAsync(gameInstanceId, userId, world));
    }

    /// <summary>Takes back a pledge: the hero stays at the Hall. The company marches on.</summary>
    public Task<(PartyOutcome Outcome, PartiesResponse? Response)> UnpledgeAsync(
        Guid gameInstanceId, string userId, Guid partyId, string characterId) =>
        OneMusterAtATimeAsync(_context, gameInstanceId, userId, async () =>
        {
            var world = await LoadWorldAsync(gameInstanceId);
            if (world == null) return (new PartyOutcome(PartyError.WorldNotFound, "This realm has no world yet."), null);
            // Read before anything is settled: taken back as the company lands, they stay at the Hall.
            var party = (await ReadPartiesAsync(gameInstanceId, userId)).FirstOrDefault(p => p.Id == partyId);
            if (party == null) return (new PartyOutcome(PartyError.PartyNotFound, "No such company."), (PartiesResponse?)null);

            if (ForgetPledges(new[] { party }, new[] { characterId }))
            {
                await _context.SaveChangesAsync();
                _sessionLog.Log("PARTY-UNPLEDGE", $"user={userId} party={party.Id} hero={characterId}");
            }
            await EnsureFirstAsync(gameInstanceId, userId, world);
            return (new PartyOutcome(PartyError.None), await ResponseAsync(gameInstanceId, userId, world));
        });

    /// <summary>
    /// Heroes pledged to a company now at rest in the capital region join it. One who has since been put to anything else,
    /// or finds it full, stays where they are. <see cref="PlayerParty.UpdatedAt"/> is left alone: it is the walk clock,
    /// and nobody moved.
    /// </summary>
    private async Task<List<PlayerParty>> SettlePledgesAsync(Guid gameInstanceId, string userId, JsonNode world, List<PlayerParty> parties)
    {
        if (!parties.Any(HasPledges)) return parties;
        string? capital = CapitalOf(world, userId)?.RegionId;
        bool Home(PlayerParty p) => HasPledges(p) && p.State == CompanyState.Idle && !p.AutoMode && p.WorldId == null
                                    && p.CaravanQuestId == null && capital != null && p.RegionId == capital;
        if (!parties.Any(Home)) return parties;

        return await OneMusterAtATimeAsync(_context, gameInstanceId, userId, async () =>
        {
            // Another request may have settled them, or changed who marches with whom, while this one waited.
            await Concurrency.RefreshAsync<PlayerParty>(_context, p => p.GameInstanceId == gameInstanceId && p.UserId == userId);
            parties = await ReadPartiesAsync(gameInstanceId, userId);
            var home = parties.Where(Home).ToList();
            if (home.Count == 0) return parties;

            var names = await HeroNamesAsync(gameInstanceId, userId);
            var commitments = await CommitmentsAsync(_context, world, gameInstanceId, userId);
            var placed = parties.SelectMany(p => MarchingArmy.ReadIds(p.CharacterIdsJson)).ToHashSet(StringComparer.Ordinal);
            foreach (var party in home)
            {
                var members = MarchingArmy.ReadIds(party.CharacterIdsJson);
                var pledged = MarchingArmy.ReadIds(party.PledgedIdsJson);
                foreach (var hero in pledged)
                    if (members.Count < CompanyRules.MaxSize && names.ContainsKey(hero) && !commitments.ContainsKey(hero) && placed.Add(hero))
                        members.Add(hero);
                party.CharacterIdsJson = MarchingArmy.WriteIds(members);
                party.PledgedIdsJson = NoPledges;
                _sessionLog.Log("PARTY-JOIN", $"user={userId} party={party.Id} pledged={string.Join(",", pledged)} members={party.CharacterIdsJson}");
            }
            await _context.SaveChangesAsync();
            return parties;
        });
    }

    private const string NoPledges = "[]";

    private static bool HasPledges(PlayerParty party) => !string.IsNullOrEmpty(party.PledgedIdsJson) && party.PledgedIdsJson != NoPledges;

    /// <summary>Takes these heroes' pledges back, in any of these companies. The caller saves.</summary>
    private static bool ForgetPledges(IEnumerable<PlayerParty> parties, IReadOnlyCollection<string> heroes)
    {
        bool changed = false;
        foreach (var party in parties.Where(HasPledges))
        {
            var left = MarchingArmy.ReadIds(party.PledgedIdsJson);
            if (left.RemoveAll(heroes.Contains) == 0) continue;
            party.PledgedIdsJson = MarchingArmy.WriteIds(left);
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// Runs one change to who is in this player's companies at a time. Each is read, judged and written whole, so two at
    /// once (a hero joining as a company lands, and MEMBERS saved from another window) could each undo the other, or put
    /// one hero in two. The lock that counts is an advisory one, held by the transaction until it commits, as
    /// <c>WorldPveService.OneBeginAtATimeAsync</c>.
    ///
    /// <para>A gate in this process comes first, so a player's requests queue before they open a transaction: waiting
    /// inside one, a burst of them held the database's connections from everybody else. A change made inside another
    /// (settling, as a hero joins) is already through it; so is one inside a caller's own transaction, which holds its
    /// connection whatever it waits for.</para>
    /// </summary>
    private static async Task<T> OneMusterAtATimeAsync<T>(ApplicationDbContext context, Guid gameInstanceId, string userId, Func<Task<T>> change)
    {
        string player = $"party-muster:{gameInstanceId}:{userId}";
        var gate = Mustering.Value == player || context.Database.CurrentTransaction != null ? null
            : MusterGates.GetOrAdd(player, _ => new SemaphoreSlim(1, 1));
        if (gate != null) await gate.WaitAsync();
        try
        {
            Mustering.Value = player;   // seen by what this calls, and gone again once it returns
            return await Concurrency.TransactionAsync(context, async () =>
            {
                if (context.Database.IsRelational())
                {
                    long key = unchecked((long)Naming.Hash(player));
                    await context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})");
                }
                return await change();
            });
        }
        finally
        {
            gate?.Release();
        }
    }

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> MusterGates = new();
    private static readonly AsyncLocal<string?> Mustering = new();

    /// <summary>
    /// This player's heroes and what each is called: the save's, and those hired since it was last written, who are theirs
    /// from the hire on.
    /// </summary>
    private async Task<Dictionary<string, string>> HeroNamesAsync(Guid gameInstanceId, string userId)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var hired in await _tavern.ReadHiredAsync(gameInstanceId, userId))
            if (!string.IsNullOrEmpty(hired.CharacterId)) names[hired.CharacterId] = hired.Name;
        var save = await MarchingArmy.LoadPlayerSaveAsync(_context, _logger, gameInstanceId, userId);
        foreach (var character in save?.Characters ?? new())
            if (!string.IsNullOrEmpty(character?.Id)) names[character.Id] = NameOf(save, character.Id);
        return names;
    }

    private static WorldRegionData? CapitalOf(JsonNode world, string userId) =>
        WorldRegionBlob.ReadAllRegions(world).FirstOrDefault(r => r.IsCapital && r.IsOwnedByPlayer(userId));

    /// <summary>A capital's keep, where its player's companies rest at home.</summary>
    private static string? KeepOf(WorldRegionData capital) =>
        RegionGenerator.Generate(capital).Sites.FirstOrDefault(s => s.Type == LocationType.Castle)?.SiteId;
}
