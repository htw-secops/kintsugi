using Kintsugi.Application.Autonomy;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.Autonomy;

/// <summary>The Autonomy card that says how many Windows PCs have the newest monthly update, and which do not.</summary>
public class WindowsUpdateStatusTests
{
    private const string Win11 = "Windows 11 Pro 25H2 (26200)";

    // The update came out 20 days ago, so a PC below it is past its 14 grace days.
    private static readonly WindowsPatchBaseline[] Baselines = [WindowsPatchBaseline.Create("26200", 9000, DateTimeOffset.UtcNow.AddDays(-20).AddMinutes(-1))];

    private static Host Pc(string name, string version, string os = Win11, bool online = true, bool restart = false, bool server = false)
    {
        var host = new Host(name, "S-" + name, os, operatingSystemVersionId: version);
        host.RecordHeartbeat(HostStatus.Online);
        typeof(Host).GetProperty(nameof(Host.LastSeenUtc))!.SetValue(host, online ? DateTimeOffset.UtcNow : DateTimeOffset.UtcNow.AddHours(-3));
        if (restart) host.RecordRestartState(true, "an update", DateTimeOffset.UtcNow.AddDays(-2));
        if (server) host.RecordRole(true);
        return host;
    }

    [Fact]
    public void OnlinePcsAreSortedByState_AndOfflineOnesAreOnlyCountedWhenBehind()
    {
        var hosts = new[]
        {
            Pc("current", "26200.9100"),
            Pc("behind", "26200.8000"),
            Pc("waiting-restart", "26200.8000", restart: true),
            Pc("old-build", "19045.6000", "Windows 10 Pro 22H2 (19045)"),
            Pc("away-behind", "26200.8000", online: false),
            Pc("away-current", "26200.9100", online: false),
            Pc("a-server", "26200.8000", server: true),
            Pc("a-mac", "14.5", "macOS 14.5"),
        };

        var status = WindowsUpdateStatusBuilder.Build(hosts, Baselines, DateTimeOffset.UtcNow);

        Assert.Equal(4, status.OnlinePcs);
        Assert.Equal(1, status.Current);
        Assert.Equal(1, status.Behind);
        Assert.Equal(1, status.RestartPending);
        Assert.Equal(1, status.OldBuild);
        Assert.Equal(1, status.OfflineBehind);
        Assert.Equal(20, status.DaysSinceRelease);
        // Not current: behind, restart pending, old build, away-behind. The current PCs, the server and the Mac are not listed.
        Assert.Equal(["behind", "waiting-restart", "old-build", "away-behind"], status.Devices.Select(d => d.Hostname));
        Assert.Equal(4, status.DevicesTotal);
        Assert.Equal(20, status.Devices[0].DaysBehind);
        Assert.Null(status.Devices[2].DaysBehind);
    }

    [Fact]
    public void WithNoBaselineAtAll_NobodyIsCurrentAndNothingIsInvented()
    {
        var status = WindowsUpdateStatusBuilder.Build([Pc("a", "26200.9100")], [], DateTimeOffset.UtcNow);

        Assert.Null(status.LatestReleaseUtc);
        Assert.Equal(0, status.Current);
        Assert.Equal(1, status.OldBuild + status.CannotTell);
    }

    [Fact]
    public void ABehindPcWithAnOpenFailureIsUpdateFailed_AndEveryRowSaysWhatToDo()
    {
        var failed = Pc("failed", "26200.8000");
        var plain = Pc("plain", "26200.8000");
        var away = Pc("away", "26200.8000", online: false);
        var updated = Pc("updated", "26200.9100");
        var mac = Pc("a-mac", "14.5", "macOS 14.5");
        var server = Pc("a-server", "26200.9100", server: true);

        // The Mac and the server also installed an update, but the card is about Windows PCs.
        var status = WindowsUpdateStatusBuilder.Build(
            [failed, plain, away, updated, mac, server], Baselines, DateTimeOffset.UtcNow,
            failingHosts: new HashSet<Guid> { failed.Id }, updatedLast24Hours: new HashSet<Guid> { updated.Id, plain.Id, mac.Id, server.Id });

        Assert.Equal(1, status.UpdateFailed);
        Assert.Equal(1, status.Behind);
        Assert.Equal(2, status.UpdatedLast24Hours);
        Assert.Equal(["failed", "plain", "away"], status.Devices.Select(d => d.Hostname));
        Assert.Contains("Failed Updates", status.Devices[0].NextStep);
        Assert.Contains("Patch now", status.Devices[1].NextStep);
        Assert.StartsWith("Offline", status.Devices[2].NextStep);
    }
}
