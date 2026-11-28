using System.Collections.Concurrent;
using System.Text.Json;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// Who is in a realm right now, or was lately: a player counts from joining the realm's hub group until
/// they leave it or their connection drops, and is "seen" at the moment they left. A Lesser Rift only
/// opens for a player seen in the last 30 minutes (Invasions Q2), so it is a call to action and not a
/// penalty for sleeping.
///
/// <para>Held in memory, not in the database: it is what is live on this server, and a restart that
/// forgets it is right (everyone's client reconnects and joins again within moments).</para>
///
/// <para>Who's online (Mike 2026-11-29): with a <see cref="SnapshotPath"/> the server writes what it holds to a file
/// on every join and leave, and <see cref="PresenceReport"/> (<c>online</c>) reads it from inside the same container.
/// A file, not an endpoint: the API trusts every forwarded header, so a "localhost only" route could be spoofed.</para>
/// </summary>
public class RealmPresence
{
    /// <summary>One connection in a realm: who, under what name, and since when.</summary>
    public record Connection(Guid Realm, string? RealmName, string UserId, string? Name, DateTime Since);

    /// <summary>What the snapshot file holds.</summary>
    public record Snapshot(DateTime WrittenAt, List<Connection> Connected, List<Seen> LastSeen);

    /// <summary>A player who has left a realm, and when.</summary>
    public record Seen(Guid Realm, string? RealmName, string UserId, string? Name, DateTime At);

    private readonly ConcurrentDictionary<string, Connection> _connections = new();
    private readonly ConcurrentDictionary<(Guid Realm, string UserId), Seen> _lastSeen = new();
    private readonly object _writeLock = new();

    public Func<DateTime> Clock { get; set; } = () => DateTime.UtcNow;

    /// <summary>Where the snapshot is written, or null to write none (tests).</summary>
    public string? SnapshotPath { get; }

    public RealmPresence(string? snapshotPath = null)
    {
        SnapshotPath = snapshotPath;
    }

    /// <summary>
    /// Called once the server is up: a fresh server holds nobody, so the last process's list must not stand as if it
    /// were live. Not in the constructor, so a command run in the same container can never blank the live file.
    /// </summary>
    public void ServerStarted() => Write();

    /// <summary>The default snapshot file: the container's temp folder, which the server and the command share.</summary>
    public static string DefaultSnapshotPath => Path.Combine(Path.GetTempPath(), "muggalugga-presence.json");

    public void Joined(string connectionId, Guid realm, string userId, string? name = null, string? realmName = null)
    {
        var now = Clock();
        _connections[connectionId] = new Connection(realm, realmName, userId, name, now);
        _lastSeen[(realm, userId)] = new Seen(realm, realmName, userId, name, now);
        Write();
    }

    /// <summary>The connection gone, or null when it had joined no realm.</summary>
    public Connection? Left(string connectionId)
    {
        if (!_connections.TryRemove(connectionId, out var who)) return null;
        _lastSeen[(who.Realm, who.UserId)] = new Seen(who.Realm, who.RealmName, who.UserId, who.Name, Clock());
        Write();
        return who;
    }

    /// <summary>How many of this player's connections are still in the realm (a second window, a reconnect).</summary>
    public int ConnectionsOf(Guid realm, string userId) =>
        _connections.Values.Count(c => c.Realm == realm && c.UserId == userId);

    /// <summary>The players connected to <paramref name="realm"/> now, or seen there since <paramref name="since"/>.</summary>
    public HashSet<string> SeenSince(Guid realm, DateTime since)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var who in _connections.Values)
            if (who.Realm == realm) seen.Add(who.UserId);
        foreach (var (key, at) in _lastSeen)
            if (key.Realm == realm && at.At >= since) seen.Add(key.UserId);
        return seen;
    }

    /// <summary>What this server holds now.</summary>
    public Snapshot Current() => new(Clock(), _connections.Values.ToList(), _lastSeen.Values.ToList());

    private void Write()
    {
        if (SnapshotPath == null) return;
        try
        {
            lock (_writeLock)
            {
                var temp = SnapshotPath + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(Current()));
                File.Move(temp, SnapshotPath, overwrite: true);
            }
        }
        catch (Exception)
        {
            // Only a report: never let it fail a join.
        }
    }

    /// <summary>Reads a snapshot the server wrote, or null.</summary>
    public static Snapshot? Read(string path)
    {
        if (!File.Exists(path)) return null;
        return JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(path));
    }
}
