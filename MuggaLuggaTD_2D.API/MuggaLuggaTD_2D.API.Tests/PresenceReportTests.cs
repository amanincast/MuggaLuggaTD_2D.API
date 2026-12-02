using MuggaLuggaTD_2D.API.Services;
using Xunit;

namespace MuggaLuggaTD_2D.API.Tests;

/// <summary>Who's online (Mike 2026-11-29): the live server's presence file and the <c>online</c> report.</summary>
public class PresenceReportTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"presence-test-{Guid.NewGuid():N}.json");
    private readonly Guid _realm = Guid.NewGuid();
    private DateTime _now = new(2026, 11, 29, 12, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }

    private RealmPresence Presence() => new(_path) { Clock = () => _now };

    [Fact]
    public void AJoin_IsWrittenToTheFile_WithItsNames()
    {
        var presence = Presence();
        presence.Joined("c1", _realm, "u1", "Sir Wheelie", "Cloverdale");

        var snapshot = RealmPresence.Read(_path)!;
        var who = Assert.Single(snapshot.Connected);
        Assert.Equal("Sir Wheelie", who.Name);
        Assert.Equal("Cloverdale", who.RealmName);
        Assert.Equal(_now, who.Since);
    }

    [Fact]
    public void ALeave_MovesThePlayerToRecentlyLeft()
    {
        var presence = Presence();
        presence.Joined("c1", _realm, "u1", "Sir Wheelie", "Cloverdale");
        _now = _now.AddMinutes(25);
        var left = presence.Left("c1");

        Assert.Equal("Sir Wheelie", left!.Name);
        var report = PresenceReport.Format(RealmPresence.Read(_path)!, 30, _now);
        Assert.Contains("Online now: 0", report);
        Assert.Contains("left    Sir Wheelie", report);
        Assert.Null(presence.Left("c1"));
    }

    [Fact]
    public void TwoWindows_CountOnce_AndClosingOneKeepsThemOnline()
    {
        var presence = Presence();
        presence.Joined("c1", _realm, "u1", "Sir Wheelie", "Cloverdale");
        presence.Joined("c2", _realm, "u1", "Sir Wheelie", "Cloverdale");
        Assert.Equal(2, presence.ConnectionsOf(_realm, "u1"));
        presence.Left("c1");

        var report = PresenceReport.Format(RealmPresence.Read(_path)!, 30, _now);
        Assert.Contains("Online now: 1", report);
        Assert.Contains("ONLINE  Sir Wheelie", report);
        Assert.DoesNotContain("left    Sir Wheelie", report);
    }

    [Fact]
    public void AFreshServer_BlanksTheLastProcessesList_ButOnlyWhenItStarts()
    {
        Presence().Joined("c1", _realm, "u1", "Sir Wheelie", "Cloverdale");

        var restarted = Presence();
        Assert.Single(RealmPresence.Read(_path)!.Connected);   // building one (a command in the container) writes nothing
        restarted.ServerStarted();
        Assert.Empty(RealmPresence.Read(_path)!.Connected);
    }

    [Fact]
    public void NobodyAround_SaysSo()
    {
        Presence().ServerStarted();
        Assert.Contains("Nobody online", PresenceReport.Format(RealmPresence.Read(_path)!, 30, _now));
    }

    [Fact]
    public void WithoutAPath_NothingIsWritten_AndRiftsStillSeePresence()
    {
        var presence = new RealmPresence { Clock = () => _now };
        presence.Joined("c1", _realm, "u1");
        Assert.Contains("u1", presence.SeenSince(_realm, _now.AddMinutes(-30)));
        Assert.False(File.Exists(_path));
    }
}
