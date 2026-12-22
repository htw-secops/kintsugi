using Kintsugi.Application.Autonomy;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.Autonomy;

/// <summary>IP-1333: the Autonomy page names each hold on a Windows update (battery, disk, behind and switched off, a Patch now
/// nobody picked up) instead of leaving the PC in no list.</summary>
public class WhyBehindCauseTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    private static Host Pc(string name, bool online = true, string os = "Windows 11 Pro", string? build = null, bool? update = null)
    {
        var host = new Host(name, "S-" + name, os, operatingSystemUpdateAvailable: update, operatingSystemVersionId: build);
        host.RecordHeartbeat(HostStatus.Online);
        typeof(Host).GetProperty(nameof(Host.LastSeenUtc))!.SetValue(host, online ? Now.AddMinutes(-5) : Now.AddDays(-5));
        return host;
    }

    private static HostUpdateDownload Blocked(Host h, string reason, double hoursAgo = 30) =>
        HostUpdateDownload.Create(h.Id, Guid.NewGuid().ToString(), "Cumulative update", UpdateDownloadState.Blocked, reason, Now.AddHours(-hoursAgo));

    private static ForcedPatchRun Run(Host h, double requestedHoursAgo, bool collected = false)
    {
        var run = ForcedPatchRun.Request(h.Id, "Windows", "Windows", Now.AddHours(-requestedHoursAgo), ForcedPatchRun.DefaultLifetime);
        if (collected)
        {
            run.MarkCollected(Now.AddHours(-requestedHoursAgo + 0.1));
        }

        return run;
    }

    private static IReadOnlyList<CauseEntry> Analyze(IReadOnlyList<Host> hosts, AutonomyHolds holds, IReadOnlyDictionary<Guid, int>? apps = null) =>
        AutonomyCauseAnalyzer.Analyze(hosts, [], apps ?? new Dictionary<Guid, int>(), Now, holds);

    private static CauseEntry? Cause(IReadOnlyList<CauseEntry> causes, string key) => causes.FirstOrDefault(c => c.Key == key);

    [Fact]
    public void HeldBattery_ListsAPcWithABatteryBlockedDownload_AndNoOneElse()
    {
        var onBattery = Pc("on-battery");
        var onMains = Pc("on-mains");
        var diskOnly = Pc("disk-only");

        var causes = Analyze([onBattery, onMains, diskOnly],
            new AutonomyHolds([Blocked(onBattery, "low_battery"), Blocked(onBattery, "low_battery", 5), Blocked(diskOnly, "low_disk")], new Dictionary<Guid, string>(), []));

        var cause = Cause(causes, AutonomyCauseAnalyzer.HeldBattery)!;
        var device = Assert.Single(cause.Devices);
        Assert.Equal("on-battery", device.Hostname);
        Assert.Equal("on battery · 2 updates waiting since 1 day ago", device.Detail);
        Assert.False(device.PatchNowEligible);
        Assert.Equal(CauseCategory.Failure, cause.Category);
        Assert.Equal("Waiting for mains power", cause.Title);
    }

    [Fact]
    public void HeldBattery_ListsAPcWhoseFeatureUpgradeSaysItIsOnBattery()
    {
        var upgrade = Pc("upgrade");
        upgrade.RecordWindowsUpdateState("""{"pendingFeatureUpgrade":{"target":"26H2","title":"Windows 11, version 26H2","waiting":"this PC is on battery"}}""");
        var other = Pc("other");
        other.RecordWindowsUpdateState("""{"pendingFeatureUpgrade":{"target":"26H2","title":"Windows 11, version 26H2","waiting":"a restart is pending"}}""");

        var causes = Analyze([upgrade, other], AutonomyHolds.None);

        Assert.Equal(["upgrade"], Cause(causes, AutonomyCauseAnalyzer.HeldBattery)!.Devices.Select(d => d.Hostname));
    }

    [Fact]
    public void HeldBatteryAndHeldDisk_AreNotListedWhileNoPcIsInThem()
    {
        var causes = Analyze([Pc("a"), Pc("b")], AutonomyHolds.None);

        Assert.Null(Cause(causes, AutonomyCauseAnalyzer.HeldBattery));
        Assert.Null(Cause(causes, AutonomyCauseAnalyzer.HeldDisk));
        Assert.Null(Cause(causes, AutonomyCauseAnalyzer.PatchNowUnclaimed));
    }

    [Fact]
    public void HeldBattery_IgnoresAMacWithAStrayRow()
    {
        var mac = Pc("mac", os: "macOS 15");

        var causes = Analyze([mac], new AutonomyHolds([Blocked(mac, "low_battery")], new Dictionary<Guid, string>(), []));

        Assert.Null(Cause(causes, AutonomyCauseAnalyzer.HeldBattery));
    }

    [Fact]
    public void HeldDisk_ListsOnlyPcsWithALowDiskRow_AndNeverOffersPatchNow()
    {
        var full = Pc("full");
        var battery = Pc("battery");

        var causes = Analyze([full, battery],
            new AutonomyHolds([Blocked(full, "low_disk", 49), Blocked(battery, "low_battery")], new Dictionary<Guid, string>(), []));

        var device = Assert.Single(Cause(causes, AutonomyCauseAnalyzer.HeldDisk)!.Devices);
        Assert.Equal("full", device.Hostname);
        Assert.False(device.PatchNowEligible);
        Assert.Equal("low on disk space · 1 update waiting since 2 days ago", device.Detail);
    }

    [Fact]
    public void Disconnected_NowIncludesAnOfflinePcBelowItsBaselineThatReportedNothingWaiting()
    {
        var behind = Pc("behind-off", online: false, build: "26200.9457");
        var current = Pc("current-off", online: false, build: "26200.9974");
        var oldCase = Pc("waiting-off", online: false, update: true);
        var onlineBehind = Pc("behind-on", build: "26200.9457");
        var holds = new AutonomyHolds([], new Dictionary<Guid, string> { [behind.Id] = "Windows 26200.9457 is behind 26200.9974", [onlineBehind.Id] = "Windows 26200.9457 is behind 26200.9974" }, []);

        var cause = Cause(Analyze([behind, current, oldCase, onlineBehind], holds), AutonomyCauseAnalyzer.Disconnected)!;

        Assert.Equal(["behind-off", "waiting-off"], cause.Devices.Select(d => d.Hostname).Order());
        var added = cause.Devices.Single(d => d.Hostname == "behind-off");
        Assert.Equal("offline 5 days · Windows 26200.9457 is behind 26200.9974", added.Detail);
        Assert.True(added.PatchNowEligible);
        Assert.Contains("1 update waiting", cause.Devices.Single(d => d.Hostname == "waiting-off").Detail);
    }

    [Fact]
    public void Disconnected_StillIncludesAnOfflinePcWithAnApplicationUpdateWaiting()
    {
        var off = Pc("off", online: false);

        var cause = Cause(Analyze([off], AutonomyHolds.None, new Dictionary<Guid, int> { [off.Id] = 2 }), AutonomyCauseAnalyzer.Disconnected)!;

        Assert.Equal("offline 5 days · 2 updates waiting", Assert.Single(cause.Devices).Detail);
    }

    [Fact]
    public void PatchNowUnclaimed_ListsAPcThatCheckedInLongAfterARequestItNeverCollected()
    {
        var stuck = Pc("stuck");
        var collected = Pc("collected");
        var fresh = Pc("fresh");
        var offline = Pc("offline", online: false);
        var wasOffline = Pc("was-offline");
        typeof(Host).GetProperty(nameof(Host.LastSeenUtc))!.SetValue(wasOffline, Now.AddHours(-4.5));

        var causes = Analyze([stuck, collected, fresh, offline, wasOffline],
            new AutonomyHolds([], new Dictionary<Guid, string>(),
                [Run(stuck, 6), Run(collected, 6, collected: true), Run(fresh, 1.5), Run(offline, 6), Run(wasOffline, 6)]));

        var cause = Cause(causes, AutonomyCauseAnalyzer.PatchNowUnclaimed)!;
        // "offline" last checked in five days before the request, "was-offline" less than two hours after it.
        var device = Assert.Single(cause.Devices);
        Assert.Equal("stuck", device.Hostname);
        Assert.Equal("Patch now for Windows requested 6 hours ago; last check-in 5 minutes ago", device.Detail);
        Assert.False(device.PatchNowEligible);
        Assert.True(device.Connected);
    }

    [Fact]
    public void PatchNowUnclaimed_LeavesOutAHostInMaintenance_AndAnAutomaticRun()
    {
        var maintenance = Pc("maintenance");
        maintenance.StartMaintenance(Now.AddDays(-1), until: null, "replacing the disk");
        var automatic = Pc("automatic");
        var automaticRun = Run(automatic, 6);
        automaticRun.RequireVerification("CVE-2026-0001", "Kintsugi (automatic)");
        var stuck = Pc("stuck");

        var causes = Analyze([maintenance, automatic, stuck],
            new AutonomyHolds([], new Dictionary<Guid, string>(), [Run(maintenance, 6), automaticRun, Run(stuck, 6)]));

        Assert.Equal(["stuck"], Cause(causes, AutonomyCauseAnalyzer.PatchNowUnclaimed)!.Devices.Select(d => d.Hostname));
    }

    [Fact]
    public void PatchNowUnclaimed_ReadsTheOldestUncollectedRunOfAPc()
    {
        var stuck = Pc("stuck");

        var causes = Analyze([stuck], new AutonomyHolds([], new Dictionary<Guid, string>(), [Run(stuck, 3), Run(stuck, 9)]));

        var device = Assert.Single(Cause(causes, AutonomyCauseAnalyzer.PatchNowUnclaimed)!.Devices);
        Assert.Contains("requested 9 hours ago", device.Detail);
    }

    [Fact]
    public void TheRestartCause_SaysKintsugiRestartsItOnThePolicysSchedule()
    {
        var cause = Cause(Analyze([Pc("a")], AutonomyHolds.None), AutonomyCauseAnalyzer.Restart)!;

        Assert.Contains("Kintsugi restarts it by itself on the Restart Policy's schedule, after its notice and warnings", cause.SuggestedFix);
        Assert.DoesNotContain("Ask the person", cause.SuggestedFix);
    }

    [Fact]
    public void Behind_NamesAPcBelowItsBaselineEvenWhenItHasBeenOffForWeeks_AndNoOneElse()
    {
        var baselines = new[] { WindowsPatchBaseline.Create("26200", 9974, Now.AddDays(-60)) };

        Assert.Equal("Windows 26200.9457 is behind 26200.9974", WindowsPatchCompliance.Behind("Windows 11 Pro", "26200.9457", baselines));
        Assert.True(WindowsPatchCompliance.IsBelowBaseline("Windows 11 Pro", "10.0.26200.9457", baselines));
        Assert.False(WindowsPatchCompliance.IsBelowBaseline("Windows 11 Pro", "26200.9974", baselines));
        Assert.False(WindowsPatchCompliance.IsBelowBaseline("Windows 11 Pro", "26100.1", baselines));
        Assert.False(WindowsPatchCompliance.IsBelowBaseline("Windows 11 Pro", null, baselines));
        Assert.False(WindowsPatchCompliance.IsBelowBaseline("macOS 15", "26200.9457", baselines));
    }
}
