using Kintsugi.Application.Autonomy;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.Autonomy;

/// <summary>The Autonomy cards for the Macs and the Linux machines: current, due soon (first 24 hours), behind, and the rest.</summary>
public class SystemUpdateStatusTests
{
    private static Host Device(string name, string os, bool? updateAvailable, double waitingHours = 0, bool online = true, bool restart = false, bool server = false)
    {
        var host = new Host(name, "S-" + name, os, operatingSystemUpdateAvailable: updateAvailable);
        host.RecordHeartbeat(HostStatus.Online);
        typeof(Host).GetProperty(nameof(Host.LastSeenUtc))!.SetValue(host, online ? DateTimeOffset.UtcNow : DateTimeOffset.UtcNow.AddHours(-3));
        if (updateAvailable == true)
        {
            typeof(Host).GetProperty(nameof(Host.OperatingSystemUpdateAvailableSinceUtc))!.SetValue(host, DateTimeOffset.UtcNow.AddHours(-waitingHours));
        }

        if (restart) host.RecordRestartState(true, "an update", DateTimeOffset.UtcNow.AddDays(-2));
        if (server) host.RecordRole(true);
        return host;
    }

    [Fact]
    public void AMacIsCurrentDueSoonOrBehindByHowLongTheUpdateHasWaited_AndLinuxAndWindowsAreLeftOut()
    {
        var hosts = new[]
        {
            Device("current", "macOS 14.5", false),
            Device("due", "macOS 14.5", true, waitingHours: 3),
            Device("behind", "macOS 14.5", true, waitingHours: 30),
            Device("unknown", "macOS 14.5", null),
            Device("away-behind", "macOS 14.5", true, waitingHours: 50, online: false),
            Device("a-server", "macOS 14.5", true, waitingHours: 50, server: true),
            Device("a-linux", "Ubuntu 24.04", true, waitingHours: 50),
            Device("a-pc", "Windows 11 Pro 25H2 (26200)", true, waitingHours: 50),
        };

        var status = SystemUpdateStatusBuilder.Build("macOS", hosts, DateTimeOffset.UtcNow);

        Assert.Equal("macOS", status.System);
        Assert.Equal(4, status.OnlineDevices);
        Assert.Equal(1, status.Current);
        Assert.Equal(1, status.DueSoon);
        Assert.Equal(1, status.Behind);
        Assert.Equal(1, status.CannotTell);
        Assert.Equal(1, status.OfflineBehind);
        Assert.Equal(24, status.GraceHours);
        Assert.Equal(["behind", "due", "unknown", "away-behind"], status.Devices.Select(d => d.Hostname));
        Assert.Equal(1, status.Devices[0].DaysBehind);
        Assert.Null(status.Devices[2].DaysBehind);
    }

    [Fact]
    public void LinuxHasItsOwnCard_AndAWaitingRestartOrAnOpenFailureOutranksAPlainWait()
    {
        var restart = Device("restart", "Ubuntu 24.04", true, waitingHours: 40, restart: true);
        var failed = Device("failed", "Fedora Linux 40", true, waitingHours: 40);
        var plain = Device("plain", "Debian GNU/Linux 12", true, waitingHours: 40);
        var mac = Device("a-mac", "macOS 14.5", true, waitingHours: 40);

        var status = SystemUpdateStatusBuilder.Build(
            "Linux", [restart, failed, plain, mac], DateTimeOffset.UtcNow, failingHosts: new HashSet<Guid> { failed.Id });

        Assert.Equal(3, status.OnlineDevices);
        Assert.Equal(1, status.RestartPending);
        Assert.Equal(1, status.UpdateFailed);
        Assert.Equal(1, status.Behind);
        Assert.Equal(["failed", "plain", "restart"], status.Devices.Select(d => d.Hostname));
        Assert.Contains("Failed Updates", status.Devices[0].NextStep);
    }

    [Fact]
    public void UpdatedInTheLast24HoursCountsOnlyThisSystem()
    {
        var mac = Device("mac", "macOS 14.5", false);
        var linux = Device("linux", "Ubuntu 24.04", false);
        var pc = Device("pc", "Windows 11 Pro 25H2 (26200)", false);

        var status = SystemUpdateStatusBuilder.Build(
            "macOS", [mac, linux, pc], DateTimeOffset.UtcNow, updatedLast24Hours: new HashSet<Guid> { mac.Id, linux.Id, pc.Id });

        Assert.Equal(1, status.UpdatedLast24Hours);
    }

    [Fact]
    public void TheHostStampsWhenTheUpdateFirstAppeared_KeepsItWhileItStays_AndClearsItOnceNothingIsPending()
    {
        var host = new Host("h", "S-h", "macOS 14.5");
        Assert.Null(host.OperatingSystemUpdateAvailableSinceUtc);

        host.Reregister("h", "macOS 14.5", null, operatingSystemUpdateAvailable: true);
        var first = host.OperatingSystemUpdateAvailableSinceUtc;
        Assert.NotNull(first);

        host.Reregister("h", "macOS 14.5", null, operatingSystemUpdateAvailable: true);
        Assert.Equal(first, host.OperatingSystemUpdateAvailableSinceUtc);

        host.Reregister("h", "macOS 14.5", null, operatingSystemUpdateAvailable: null);
        Assert.Equal(first, host.OperatingSystemUpdateAvailableSinceUtc);

        host.Reregister("h", "macOS 14.5", null, operatingSystemUpdateAvailable: false);
        Assert.Null(host.OperatingSystemUpdateAvailableSinceUtc);

        host.Reregister("h", "macOS 14.5", null, operatingSystemUpdateAvailable: true);
        host.RecordOperatingSystemPatched();
        Assert.Null(host.OperatingSystemUpdateAvailableSinceUtc);
    }
}
