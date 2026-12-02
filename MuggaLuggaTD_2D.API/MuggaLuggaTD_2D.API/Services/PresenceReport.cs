using System.Text;

namespace MuggaLuggaTD_2D.API.Services;

/// <summary>
/// <c>online [--minutes N]</c>: who is connected to each realm right now, and who left in the last N minutes (30 by
/// default), read from the snapshot the running server writes (<see cref="RealmPresence"/>). Run it inside the live
/// container, so it reads that server's file:
/// <c>docker compose exec api dotnet MuggaLuggaTD_2D.API.dll online</c>. Each join and leave is also logged as a
/// <c>PRESENCE</c> line, for when people played (<c>docker compose logs api | grep PRESENCE</c>).
/// </summary>
public static class PresenceReport
{
    public const string Command = "online";

    public static Task<int> RunFromCommandLineAsync(string[] args, string? path = null)
    {
        int minutes = 30;
        int at = Array.IndexOf(args, "--minutes");
        if (at >= 0 && at + 1 < args.Length && int.TryParse(args[at + 1], out var m)) minutes = m;

        var snapshot = RealmPresence.Read(path ?? RealmPresence.DefaultSnapshotPath);
        if (snapshot == null)
        {
            Console.WriteLine("No presence file: run this inside the live API container (docker compose exec api ...).");
            return Task.FromResult(1);
        }
        Console.Write(Format(snapshot, minutes));
        return Task.FromResult(0);
    }

    /// <summary>
    /// The report, one realm at a time. <paramref name="asOf"/> is the moment "the last N minutes" counts back from: the
    /// real clock unless given. A test passes its own clock, or its report would age with the calendar.
    /// </summary>
    public static string Format(RealmPresence.Snapshot snapshot, int minutes, DateTime? asOf = null)
    {
        var clock = asOf ?? DateTime.UtcNow;
        var now = snapshot.WrittenAt > clock ? snapshot.WrittenAt : clock;
        var since = now.AddMinutes(-minutes);
        var sb = new StringBuilder();

        // Each player once per realm, however many windows they have open.
        var online = snapshot.Connected
            .GroupBy(c => (c.Realm, c.UserId))
            .Select(g => g.OrderBy(c => c.Since).First())
            .ToList();
        var onlineKeys = online.Select(c => (c.Realm, c.UserId)).ToHashSet();
        var recent = snapshot.LastSeen
            .Where(s => s.At >= since && !onlineKeys.Contains((s.Realm, s.UserId)))
            .ToList();

        sb.AppendLine($"Online now: {online.Select(c => c.UserId).Distinct().Count()} player(s)  (UTC {now:yyyy-MM-dd HH:mm})");
        var realms = online.Select(c => (c.Realm, c.RealmName)).Concat(recent.Select(s => (s.Realm, s.RealmName)))
            .GroupBy(r => r.Realm).Select(g => (Id: g.Key, Name: g.Select(r => r.RealmName).FirstOrDefault(n => n != null)));
        foreach (var realm in realms)
        {
            sb.AppendLine();
            sb.AppendLine($"{realm.Name ?? "(unnamed realm)"}  [{realm.Id}]");
            foreach (var c in online.Where(c => c.Realm == realm.Id).OrderBy(c => c.Since))
                sb.AppendLine($"  ONLINE  {c.Name ?? c.UserId}  since {c.Since:HH:mm} ({Ago(now - c.Since)})");
            foreach (var s in recent.Where(s => s.Realm == realm.Id).OrderByDescending(s => s.At))
                sb.AppendLine($"  left    {s.Name ?? s.UserId}  at {s.At:HH:mm} ({Ago(now - s.At)} ago)");
        }
        if (online.Count == 0 && recent.Count == 0)
            sb.AppendLine($"Nobody online, and nobody left in the last {minutes} minutes.");
        return sb.ToString();
    }

    private static string Ago(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{(int)span.TotalHours}h {span.Minutes}m" : $"{Math.Max(0, (int)span.TotalMinutes)}m";
}
