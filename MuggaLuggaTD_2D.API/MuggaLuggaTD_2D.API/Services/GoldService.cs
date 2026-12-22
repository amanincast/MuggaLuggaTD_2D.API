using Microsoft.EntityFrameworkCore;
using MuggaLuggaTD.Shared.Gameplay;
using MuggaLuggaTD.Shared.World;
using MuggaLuggaTD_2D.API.Data;
using MuggaLuggaTD_2D.API.Models;
using System.Text.Json.Nodes;

namespace MuggaLuggaTD_2D.API.Services;

public enum GoldError
{
    None,
    NothingToSpend,
    InsufficientGold
}

public record GoldOutcome(GoldError Error, string? Message = null, long Balance = 0)
{
    public bool Succeeded => Error == GoldError.None;
}

/// <summary>
/// The player's purse: paid by claimed runs and by ground held, spent through endpoints, never
/// written by the client.
///
/// <para><b>The accrual is the whole design.</b> Gold from land is stored as settled + rate + when,
/// so holding a region for a week and holding it for a second cost the server exactly the same
/// arithmetic and no background work. <see cref="SettleAllAsync"/> is called from inside
/// <c>SeasonScoreService.SettleAllAsync</c> rather than from each place a holding can change —
/// there are five such places, they already settle scores, and a sixth that forgot to settle gold
/// would be an accrual bug nobody would notice for a season.</para>
///
/// <para>Spending is permissive about <i>why</i>, like the material wallet: nothing is minted by
/// spending, so the worst a forged call can do is burn the caller's own gold. Granting is the
/// guarded side, and only server-resolved actions reach it.</para>
/// </summary>
public class GoldService
{
    private readonly ApplicationDbContext _context;
    private readonly ISessionLog _sessionLog;
    private readonly ILogger<GoldService> _logger;

    public GoldService(ApplicationDbContext context, ISessionLog sessionLog, ILogger<GoldService> logger)
    {
        _context = context;
        _sessionLog = sessionLog;
        _logger = logger;
    }

    /// <summary>
    /// What the player has right now, projected forward from their settled purse without writing
    /// anything. Reading a balance must never be what makes it correct.
    /// </summary>
    public async Task<long> BalanceAsync(Guid gameInstanceId, string userId, DateTime? at = null)
    {
        var row = await _context.PlayerGold
            .FirstOrDefaultAsync(g => g.GameInstanceId == gameInstanceId && g.UserId == userId);

        return row == null ? 0 : ProjectedBalance(row, at ?? DateTime.UtcNow);
    }

    /// <summary>The purse rows for a realm, for callers that already hold the world.</summary>
    public async Task<PlayerGold?> ReadAsync(Guid gameInstanceId, string userId)
        => await _context.PlayerGold
            .FirstOrDefaultAsync(g => g.GameInstanceId == gameInstanceId && g.UserId == userId);

    /// <summary>
    /// Brings every player in the realm up to date and re-rates them against the world as it stands.
    ///
    /// <para>Takes the world and the instant from the caller so that gold and season points settle
    /// against <i>the same</i> world at <i>the same</i> moment. Re-reading either here would let the
    /// two disagree about exactly when a region changed hands.</para>
    /// </summary>
    public async Task SettleAllAsync(
        Guid gameInstanceId, IReadOnlyList<WorldRegionData> regions, IEnumerable<string> userIds, DateTime until)
    {
        var members = userIds?.Where(u => !string.IsNullOrEmpty(u)).Distinct().ToList();
        if (members == null || members.Count == 0) return;

        await Concurrency.RetryAsync(_context, async () =>
        {
            var rows = await _context.PlayerGold
                .Where(g => g.GameInstanceId == gameInstanceId && members.Contains(g.UserId))
                .ToListAsync();

            long? counted = members.Count > rows.Count ? await CountFromAsync(gameInstanceId) : null;
            foreach (var userId in members)
            {
                var row = rows.FirstOrDefault(g => g.UserId == userId);
                if (row == null)
                {
                    row = new PlayerGold
                    {
                        GameInstanceId = gameInstanceId,
                        UserId = userId,
                        LastSettledAt = until,
                        ExperienceEarned = counted
                    };
                    _context.PlayerGold.Add(row);
                    rows.Add(row);
                }

                Settle(row, until);
                row.GoldPerHour = GoldRules.RateForHoldings(userId, regions);
                row.UpdatedAt = DateTime.UtcNow;
            }

            await _context.SaveChangesAsync();
        });
    }

    /// <summary>
    /// Pays a player a lump — a claimed clear today. Settles first so the lump lands on top of an
    /// up-to-date purse rather than being swept into the next settlement at the wrong rate.
    /// </summary>
    public async Task<long> GrantAsync(Guid gameInstanceId, string userId, long gold, string reason)
    {
        if (gold <= 0 || string.IsNullOrEmpty(userId)) return 0;

        long balance = await Concurrency.RetryAsync(_context, async () =>
        {
            await Concurrency.RefreshAsync<PlayerGold>(_context, g => g.GameInstanceId == gameInstanceId && g.UserId == userId);
            var row = await FindOrCreateAsync(gameInstanceId, userId);
            Settle(row, DateTime.UtcNow);

            row.SettledGold += gold;
            row.LifetimeFromClears += gold;
            row.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();
            return (long)Math.Floor(row.SettledGold);
        });

        _sessionLog.Log("GOLD-GRANT",
            $"user={userId} instance={gameInstanceId} reason={reason} gold={gold} balance={balance}");

        return balance;
    }

    /// <summary>
    /// Counts hero experience the server has just paid, towards what this player's heroes may hold. Call it wherever
    /// experience is paid, with all of it, before the answer goes out: what is left out here is taken off the heroes at
    /// their next save. Apart from <see cref="GrantAsync"/>, which does nothing for a fight too small to pay gold.
    /// </summary>
    /// <param name="foughtBefore">How much of it was won before a moment, for fights paid later than they were fought: what
    /// was won before the level cap was last lifted buys no level past the old one.</param>
    public async Task AddExperienceAsync(Guid gameInstanceId, string userId, long experience, Func<DateTime, long>? foughtBefore = null)
    {
        if (experience <= 0 || string.IsNullOrEmpty(userId)) return;

        await Concurrency.RetryAsync(_context, async () =>
        {
            await Concurrency.RefreshAsync<PlayerGold>(_context, g => g.GameInstanceId == gameInstanceId && g.UserId == userId);
            var row = await FindOrCreateAsync(gameInstanceId, userId);
            if (row.ExperienceEarned is { } earned)
            {
                row.ExperienceEarned = earned + experience;
                // Read each try: a lift that came between raced for this same purse.
                if (foughtBefore != null)
                {
                    var realm = await RealmLevels.LiftsAsync(_context, gameInstanceId);
                    var notes = row.EarnedAtLifts(realm.Lifts);
                    int step = 0;
                    foreach (var lifted in realm.Times)
                    {
                        row.NoteLift(step + 1, notes[step] + (lifted is { } at ? foughtBefore(at) : 0));
                        step++;
                    }
                }
            }
            else if (_context.Entry(row).State == EntityState.Unchanged) return;   // nothing is counted in this realm

            row.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
        });
    }

    /// <summary>What a purse made now starts counting experience from: 0 in a realm that counts it (<see cref="RealmLevels.CountsAsync"/>), else null.</summary>
    private async Task<long?> CountFromAsync(Guid gameInstanceId) =>
        await RealmLevels.CountsAsync(_context, gameInstanceId) ? 0 : null;

    /// <summary>
    /// Pays gold that changed hands rather than gold the game made: a Bazaar sale collected, or a
    /// refund. Unlike <see cref="GrantAsync"/> it is not counted as earned from clears.
    /// </summary>
    public async Task<long> CreditAsync(Guid gameInstanceId, string userId, long gold, string reason)
    {
        if (gold <= 0 || string.IsNullOrEmpty(userId)) return 0;

        long balance = await Concurrency.RetryAsync(_context, async () =>
        {
            await Concurrency.RefreshAsync<PlayerGold>(_context, g => g.GameInstanceId == gameInstanceId && g.UserId == userId);
            var row = await FindOrCreateAsync(gameInstanceId, userId);
            Settle(row, DateTime.UtcNow);

            row.SettledGold += gold;
            row.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();
            return (long)Math.Floor(row.SettledGold);
        });

        _sessionLog.Log("GOLD-CREDIT",
            $"user={userId} instance={gameInstanceId} reason={reason} gold={gold} balance={balance}");

        return balance;
    }

    /// <summary>
    /// Deducts gold, all of it or none. Returns what went wrong rather than throwing, so a caller
    /// can answer "you cannot afford that" without a stack trace.
    /// </summary>
    public async Task<GoldOutcome> SpendAsync(Guid gameInstanceId, string userId, long cost, string reason)
    {
        if (cost <= 0)
            return new GoldOutcome(GoldError.NothingToSpend, "No gold was named.");

        // Retried as a whole if another write lands first, so the check is made against the purse
        // as it really is, and two spends can never both pass against one balance (Hardening 4).
        return await Concurrency.RetryAsync(_context, async () =>
        {
            await Concurrency.RefreshAsync<PlayerGold>(_context, g => g.GameInstanceId == gameInstanceId && g.UserId == userId);
            var row = await FindOrCreateAsync(gameInstanceId, userId);
            Settle(row, DateTime.UtcNow);

            long balance = (long)Math.Floor(row.SettledGold);
            if (balance < cost)
            {
                _sessionLog.Log("GOLD-REFUSE",
                    $"user={userId} instance={gameInstanceId} reason={reason} wanted={cost} held={balance}");

                return new GoldOutcome(GoldError.InsufficientGold,
                    $"Not enough gold: {cost} needed, {balance} held.", balance);
            }

            row.SettledGold -= cost;
            row.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            long remaining = (long)Math.Floor(row.SettledGold);

            _sessionLog.Log("GOLD-SPEND",
                $"user={userId} instance={gameInstanceId} reason={reason} gold={cost} balance={remaining}");

            return new GoldOutcome(GoldError.None, null, remaining);
        });
    }

    // -----------------------------------------------------------------

    /// <summary>
    /// Banks whatever the holdings have paid since the last settlement and moves the marker. Called
    /// before every read that matters and before every write, so the stored figure is always the
    /// truth as of its own timestamp.
    /// </summary>
    private static void Settle(PlayerGold row, DateTime until)
    {
        double earned = GoldRules.Accrued(row.GoldPerHour, row.LastSettledAt, until);

        if (earned > 0)
        {
            row.SettledGold += earned;
            row.LifetimeFromHoldings += earned;
        }

        if (until > row.LastSettledAt)
            row.LastSettledAt = until;
    }

    private static long ProjectedBalance(PlayerGold row, DateTime at)
        => (long)Math.Floor(row.SettledGold + GoldRules.Accrued(row.GoldPerHour, row.LastSettledAt, at));

    private async Task<PlayerGold> FindOrCreateAsync(Guid gameInstanceId, string userId)
    {
        // A purse added by a try that lost its race is still pending: it is this purse.
        var row = _context.PlayerGold.Local.FirstOrDefault(g => g.GameInstanceId == gameInstanceId && g.UserId == userId)
            ?? await _context.PlayerGold
                .FirstOrDefaultAsync(g => g.GameInstanceId == gameInstanceId && g.UserId == userId);

        if (row != null) return row;

        row = new PlayerGold
        {
            GameInstanceId = gameInstanceId,
            UserId = userId,
            LastSettledAt = DateTime.UtcNow,
            ExperienceEarned = await CountFromAsync(gameInstanceId)
        };

        _context.PlayerGold.Add(row);
        return row;
    }
}
