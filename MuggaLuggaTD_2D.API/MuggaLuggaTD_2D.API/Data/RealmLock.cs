using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace MuggaLuggaTD_2D.API.Data;

/// <summary>
/// One change to a realm's map at a time (docs/design/bases.md §8, Unity repo). The map is one document, read, changed
/// and written back whole, so two changes that overlapped each lost something of the other's: a capture, a freed site.
/// Whatever changes the map, or must agree with it, runs inside <see cref="RunAsync{T}"/>: one transaction, holding the
/// realm's row, which a season's close holds too.
///
/// <para><b>Read inside.</b> Nothing read before the lock may be used after it: the context is cleared as it is taken, and
/// again if the work lost a race and is run from the start. So the work must stand on its own.</para>
///
/// <para><b>The order of waiting,</b> outermost first: the season check (<c>EnsureSeasonCurrentAsync</c>), a trade's turn,
/// this lock, a player's advisory locks (muster, begin), rows. Never wait for a gate of this process (a trade's turn, a
/// co-op room's) while holding it: the database can't see that knot and nothing would undo it.</para>
/// </summary>
public sealed class RealmLock
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Gates = new();

    private readonly List<Func<Task>> _after = new();

    private RealmLock(ApplicationDbContext context, Guid realm, bool mayChangeTheMap)
    {
        MayChangeTheMap = mayChangeTheMap;
        Context = context;
        Realm = realm;
    }

    public ApplicationDbContext Context { get; }
    public Guid Realm { get; }

    /// <summary>False for what only waits its turn (<see cref="QueueAsync{T}"/>): the map it read may be older than the lock.</summary>
    internal bool MayChangeTheMap { get; }

    /// <summary>What the holder keeps for as long as it holds the lock: the one parsed map (<c>RealmMap</c>).</summary>
    internal object? Kept { get; set; }

    /// <summary>
    /// Holds <paramref name="tell"/> back until the change is committed: a push to the game, which must not show what may
    /// still be undone. Nothing that has to happen belongs here, since a server that stops in between never does it.
    /// </summary>
    public void After(Func<Task> tell) => _after.Add(tell);

    /// <summary>Runs <paramref name="work"/> holding the realm. Called by what already holds it, the work simply joins in.</summary>
    /// <exception cref="SeasonTurnedException">The season ended while this waited: what was asked was about the old map.</exception>
    public static async Task<T> RunAsync<T>(ApplicationDbContext context, Guid realm, Func<RealmLock, Task<T>> work)
    {
        if (context.HeldRealm is { MayChangeTheMap: true } held)
        {
            if (held.Realm != realm) throw new InvalidOperationException($"Realm {held.Realm} is held; {realm} can't be taken as well.");
            return await work(held);
        }

        bool relational = context.Database.IsRelational();
        if (relational && context.Database.CurrentTransaction != null)
            throw new InvalidOperationException("The realm's lock comes before a transaction, never inside one.");
        if (context.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Save or drop what was changed before taking the realm's lock: it starts from a clean context.");

        int? season = await AskedInAsync(context, realm);

        // The queue in this process comes first, so that those waiting hold no database connection (as a trade's turn).
        var gate = Gates.GetOrAdd(realm, _ => new SemaphoreSlim(1, 1));
        RealmLock mine;
        T result;
        await gate.WaitAsync();
        try
        {
            (mine, result) = await HoldAsync(context, realm, season, relational, work);
        }
        finally
        {
            gate.Release();
        }

        await mine.TellAsync();
        return result;
    }

    private async Task TellAsync()
    {
        foreach (var tell in _after)
        {
            // It is committed: nothing here can undo it, so nothing here fails the request.
            try { await tell(); }
            catch (Exception ex)
            {
                Context.GetService<ILoggerFactory>().CreateLogger<RealmLock>()
                    .LogWarning(ex, "Realm {Realm} was changed, but not everyone could be told.", Realm);
            }
        }
    }

    public static Task RunAsync(ApplicationDbContext context, Guid realm, Func<RealmLock, Task> work) =>
        RunAsync(context, realm, async held => { await work(held); return true; });

    /// <summary>
    /// For work that reads the map and writes what follows from it (everyone's points and gold, a hand-in that may pay the
    /// realm), but not the map: it waits its turn among the changes, and keeps the rows the context already has. It is one
    /// transaction, or part of the one that is open. Its own transaction is run again if it loses a race, and
    /// what it tells and logs waits for the commit. The caller's rows are read again for that, but not the lists they hold:
    /// don't keep a row with its children loaded across this.
    /// </summary>
    /// <param name="ofThisSeason">It is a player's claim on this season: refused if the season ended while it waited.</param>
    /// <exception cref="SeasonTurnedException">Only when <paramref name="ofThisSeason"/>.</exception>
    public static async Task<T> QueueAsync<T>(ApplicationDbContext context, Guid realm, Func<Task<T>> work, bool ofThisSeason = false)
    {
        if (context.HeldRealm != null || !context.Database.IsRelational()) return await work();
        if (context.Database.CurrentTransaction != null)
        {
            await HoldRowAsync(context, realm);
            return await work();
        }

        int? season = ofThisSeason ? await AskedInAsync(context, realm) : null;
        // Run again only over what is saved: a change the caller had not saved yet could not be told from this one's.
        bool repeatable = !context.ChangeTracker.HasChanges();
        var had = context.ChangeTracker.Entries().Select(e => e.Entity).ToHashSet(ReferenceEqualityComparer.Instance);

        var gate = Gates.GetOrAdd(realm, _ => new SemaphoreSlim(1, 1));
        RealmLock mine;
        T result;
        await gate.WaitAsync();
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                mine = new RealmLock(context, realm, mayChangeTheMap: false);
                var lines = HeldLines.Begin();
                context.HeldRealm = mine;
                try
                {
                    result = await Concurrency.TransactionAsync(context, async () =>
                    {
                        await HoldRowPatientlyAsync(context, realm);
                        if (ofThisSeason && await SeasonAsync(context, realm) != season) throw new SeasonTurnedException(realm);
                        return await work();
                    });
                    lines.Write();
                    break;
                }
                catch (Exception lost) when (repeatable && attempt < Concurrency.Tries && lost is not SeasonTurnedException && Concurrency.IsLostRace(lost))
                {
                    await ForgetAsync(context, had);
                }
                catch when (repeatable)
                {
                    // Nothing of it may be written by whatever the request does next.
                    try { await ForgetAsync(context, had); }
                    catch { context.ChangeTracker.Clear(); }
                    throw;
                }
                finally
                {
                    context.HeldRealm = null;
                    lines.End();
                }
            }
        }
        finally
        {
            gate.Release();
        }

        await mine.TellAsync();
        return result;
    }

    /// <summary>After an undone try: the caller's rows are read again, and what the try added is let go.</summary>
    private static async Task ForgetAsync(ApplicationDbContext context, HashSet<object> had)
    {
        foreach (var entry in context.ChangeTracker.Entries().ToList())
            if (had.Contains(entry.Entity)) await entry.ReloadAsync();
            else entry.State = EntityState.Detached;
    }

    /// <summary>
    /// Holds the realm's row until the open transaction ends. A wait of ten seconds, here or on any row after it, is a knot
    /// the database cannot see: it gives up, lets go and starts again. The season's close takes the realm with this too.
    /// </summary>
    internal static async Task HoldRowPatientlyAsync(ApplicationDbContext context, Guid realm)
    {
        await context.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '10s'");
        await HoldRowAsync(context, realm);
    }

    // NO KEY, so that rows which only point at the realm (a letter, a run) can still be written meanwhile.
    private static Task HoldRowAsync(ApplicationDbContext context, Guid realm) =>
        context.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM \"GameInstances\" WHERE \"Id\" = {realm} FOR NO KEY UPDATE");

    private static async Task<(RealmLock, T)> HoldAsync<T>(ApplicationDbContext context, Guid realm, int? season, bool relational,
        Func<RealmLock, Task<T>> work)
    {
        for (int attempt = 1; ; attempt++)
        {
            context.ChangeTracker.Clear();
            var mine = new RealmLock(context, realm, mayChangeTheMap: true);
            var lines = HeldLines.Begin();
            context.HeldRealm = mine;
            try
            {
                var result = await Concurrency.TransactionAsync(context, async () =>
                {
                    if (relational) await HoldRowPatientlyAsync(context, realm);
                    if (await SeasonAsync(context, realm) != season) throw new SeasonTurnedException(realm);
                    var done = await work(mine);
                    // Whatever the work left to its caller to save belongs to this change, or it would be lost with the context.
                    if (context.ChangeTracker.HasChanges()) await context.SaveChangesAsync();
                    return done;
                });
                lines.Write();
                return (mine, result);
            }
            catch (Exception lost) when (relational && attempt < Concurrency.Tries && lost is not SeasonTurnedException && Concurrency.IsLostRace(lost))
            {
                // Rolled back whole: run it again from the start.
            }
            catch
            {
                // Nothing of a change that failed may be written by whatever the request does next.
                context.ChangeTracker.Clear();
                throw;
            }
            finally
            {
                context.HeldRealm = null;
                lines.End();
            }
        }
    }

    /// <summary>The season the work was asked for in: the request's, if it came in through the bell, or else the one now running.</summary>
    private static async Task<int?> AskedInAsync(ApplicationDbContext context, Guid realm) =>
        context.AskedIn is { } asked && asked.Realm == realm ? asked.Season : await SeasonAsync(context, realm);

    private static Task<int?> SeasonAsync(ApplicationDbContext context, Guid realm) =>
        context.GameInstances.AsNoTracking().Where(g => g.Id == realm).Select(g => (int?)g.SeasonNumber).FirstOrDefaultAsync();
}

/// <summary>
/// Session log lines written while a realm is held, kept until it is committed: a change that is undone and run again
/// would otherwise log its gold twice, and one that failed would log gold nobody got. A refusal or an error is written
/// at once: it happened, whatever became of the change.
/// </summary>
internal sealed class HeldLines
{
    private static readonly AsyncLocal<HeldLines?> Now = new();
    private readonly List<Action> _lines = new();

    public static HeldLines Begin() => Now.Value = new HeldLines();

    /// <summary>Keeps the line if a realm is held. False: write it now.</summary>
    public static bool Keep(Action write)
    {
        if (Now.Value is not { } held) return false;
        lock (held._lines) held._lines.Add(write);
        return true;
    }

    public void Write()
    {
        Now.Value = null;
        foreach (var line in _lines) line();
    }

    public void End() => Now.Value = null;
}
