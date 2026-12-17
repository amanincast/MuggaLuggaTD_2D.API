using Microsoft.EntityFrameworkCore;

namespace MuggaLuggaTD_2D.API.Data;

/// <summary>
/// A row two requests may write at once: a purse, a material stack, a Bazaar listing (Hardening 4).
/// <see cref="Revision"/> is a concurrency token that <see cref="ApplicationDbContext"/> raises on
/// every update, so the second of two racing writes finds the row changed under it and is refused,
/// rather than quietly overwriting the first. Callers retry with <see cref="Concurrency.RetryAsync{T}"/>.
/// </summary>
public interface IRevisioned
{
    long Revision { get; set; }
}

public static class Concurrency
{
    /// <summary>
    /// Whether a save failed on a unique index (two requests inserting the same row at once). Inside a transaction EF
    /// wraps each save in its own savepoint, so the transaction survives one of these (ConcurrencyTests).
    /// </summary>
    public static bool IsUniqueViolation(DbUpdateException failure) =>
        failure.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation };

    /// <summary>
    /// Whether work that failed may simply be done again from the start: it lost a race for a row, was picked to break a
    /// deadlock, or waited too long for a lock. Only for a caller that undid all of it, a whole transaction.
    /// </summary>
    public static bool IsLostRace(Exception failure)
    {
        for (Exception? at = failure; at != null; at = at.InnerException)
            if (at is DbUpdateConcurrencyException or SeasonTurnedException or Npgsql.PostgresException
                {
                    SqlState: Npgsql.PostgresErrorCodes.DeadlockDetected or Npgsql.PostgresErrorCodes.SerializationFailure
                        or Npgsql.PostgresErrorCodes.LockNotAvailable or Npgsql.PostgresErrorCodes.UniqueViolation
                })
                return true;
        return false;
    }

    /// <summary>
    /// Whether a failure must reach the holder of the realm (<see cref="RealmLock"/>), even from work that otherwise never
    /// throws: it lost a race, so the whole change is undone and run again. Swallowed here, the rest would be committed
    /// without this part. Outside the lock nobody would run it again, and the caller's work goes on without it.
    /// </summary>
    public static bool UndoesTheWhole(ApplicationDbContext context, Exception failure) =>
        context.HeldRealm != null && context.Database.IsRelational() && IsLostRace(failure);

    public const int Tries = 3;

    /// <summary>
    /// Runs <paramref name="attempt"/>, and if its save lost a race, reloads the rows that changed and
    /// runs it again, up to <see cref="Tries"/> times. The attempt must read what it decides on afresh
    /// each time (a tracked row is reloaded in place, so re-reading it through the context is enough).
    /// </summary>
    public static async Task<T> RetryAsync<T>(DbContext context, Func<Task<T>> attempt)
    {
        for (int tries = 1; ; tries++)
        {
            try
            {
                return await attempt();
            }
            catch (DbUpdateConcurrencyException ex) when (tries < Tries)
            {
                foreach (var entry in ex.Entries)
                {
                    if (entry.State == EntityState.Added) continue;
                    await entry.ReloadAsync();
                }
            }
        }
    }

    /// <summary>
    /// Re-reads rows this context already holds unchanged. A query does not refresh a row the context
    /// tracks, so a purse read earlier in the request would be judged on its old balance - and a spend
    /// refused on a stale figure never saves, so no race is ever noticed. Pending edits are kept.
    /// </summary>
    public static async Task RefreshAsync<T>(DbContext context, Func<T, bool> which) where T : class
    {
        var stale = context.ChangeTracker.Entries<T>()
            .Where(e => e.State == EntityState.Unchanged && which(e.Entity))
            .ToList();
        foreach (var entry in stale)
            await entry.ReloadAsync();
    }

    public static async Task RetryAsync(DbContext context, Func<Task> attempt) =>
        await RetryAsync(context, async () => { await attempt(); return true; });

    /// <summary>
    /// Runs a whole transaction again, from a clean context, when it was undone by a lost race, up to <see cref="Tries"/>
    /// times. The caller must hold nothing unsaved, and <paramref name="transaction"/> must read all it needs itself. Within
    /// somebody else's transaction it runs once: that one is what is undone.
    /// </summary>
    public static async Task<T> AgainAsync<T>(DbContext context, Func<Task<T>> transaction)
    {
        bool whole = context.Database.IsRelational() && context.Database.CurrentTransaction == null;
        for (int tries = 1; ; tries++)
        {
            try
            {
                return await transaction();
            }
            catch (Exception lost) when (whole && tries < Tries && lost is not SeasonTurnedException && IsLostRace(lost))
            {
                context.ChangeTracker.Clear();
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> in one database transaction (Hardening 3): a trade that spends
    /// gold, moves goods and updates a listing either happens whole or not at all. Joins a transaction
    /// already open, and is a plain call where the provider has none (the tests' in-memory store).
    /// </summary>
    public static async Task<T> TransactionAsync<T>(DbContext context, Func<Task<T>> work)
    {
        if (!context.Database.IsRelational() || context.Database.CurrentTransaction != null)
            return await work();

        await using var transaction = await context.Database.BeginTransactionAsync();
        var result = await work();
        await transaction.CommitAsync();
        return result;
    }
}
