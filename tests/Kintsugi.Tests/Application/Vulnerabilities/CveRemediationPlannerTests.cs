using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.Vulnerabilities;

public class CveRemediationPlannerTests
{
    private const string Cve = "CVE-2026-0001";
    private readonly Mock<IVulnerabilityRepository> _vulnerabilities = new();
    private readonly Mock<IUpgradePathRepository> _paths = new();
    private readonly Mock<IManagedApplicationRepository> _managed = new();
    private readonly Mock<IPatchFailureRepository> _failures = new();
    private readonly Mock<IHostRepository> _hosts = new();
    private readonly Mock<IForcedPatchRunRepository> _runs = new();
    private readonly Mock<IInstalledPackageRepository> _packages = new();
    private readonly Mock<IKevExposureRepository> _exposures = new();
    private readonly Mock<IAutomaticPatchGuard> _guard = new();

    private readonly Host _pc = new("pc", "SERIAL-PC", "Windows 11");
    private readonly List<InstallationPatchStatus> _statuses = [];
    private readonly List<UpgradePathStatusRow> _pathStatuses = [];
    private readonly List<ManagedApplication> _managedRows = [];
    private readonly List<PatchFailure> _outstanding = [];
    private readonly List<ForcedPatchRun> _unexpired = [];
    private readonly List<Host> _allHosts;
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    public CveRemediationPlannerTests()
    {
        _pc.RecordHeartbeat(HostStatus.Online);
        _allHosts = [_pc];
        _vulnerabilities.Setup(v => v.GetApplicationCveMatchesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ApplicationCveMatch("7-zip", "23.01", Cve)]);
        _vulnerabilities.Setup(v => v.GetOperatingSystemCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _vulnerabilities.Setup(v => v.GetPackageCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _hosts.Setup(h => h.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _allHosts);
        _paths.Setup(p => p.GetInstallationPatchStatusesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _statuses);
        _paths.Setup(p => p.GetPathStatusesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _pathStatuses);
        _managed.Setup(m => m.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _managedRows);
        _failures.Setup(f => f.GetAllOutstandingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _outstanding);
        _runs.Setup(r => r.GetUnexpiredAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _unexpired);
        _packages.Setup(p => p.GetHostCountsByTripleAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<PackageTriple, int>());
    }

    private CveRemediationPlanner Planner() =>
        new(_vulnerabilities.Object, _paths.Object, _managed.Object, _failures.Object, _hosts.Object, _runs.Object, _packages.Object,
            _exposures.Object, _guard.Object, TimeProvider.System);

    private async Task<CvePlan> Plan() => (await Planner().PlanAsync([Vulnerability.Create(Cve)], _now, CancellationToken.None))[Cve];

    private void Installed(string? platform = "pm:winget", bool? update = true, bool signed = true, bool perUser = false, Host? host = null) =>
        _statuses.Add(new InstallationPatchStatus((host ?? _pc).Id, "7-Zip", "23.01", update, platform, signed, perUser));

    private static RemediationStatus Only(CvePlan plan)
    {
        var count = Assert.Single(Assert.Single(plan.Subjects).Statuses);
        return count.Status;
    }

    [Fact]
    public async Task ASignedUpdateWaiting_OnAHostSeenToday_IsPatchingOnSchedule_AndATargetForPatchNow()
    {
        Installed();

        var plan = await Plan();

        Assert.Equal(RemediationStatus.PatchingOnSchedule, Only(plan));
        var target = Assert.Single(plan.Targets);
        Assert.Equal((_pc.Id, "7-Zip", "pm:winget"), (target.HostId, target.Name, target.Platform));
        Assert.False(plan.NeedsContainment);
    }

    [Fact]
    public async Task EachStatusCount_NamesExactlyTheHostsCounted_ByHostname_WithLastUserAndLastSeen()
    {
        var bag = new Host("a-bag", "SERIAL-BAG", "Windows 11");
        var held = new Host("B-held", "SERIAL-HELD", "Windows 11");
        held.RecordHeartbeat(HostStatus.Online);
        held.StartMaintenance(_now, null, null);
        _pc.RecordLoggedInUser("test.user");
        _pc.SetProfile(assignedName: "Alex Example");
        _allHosts.AddRange([bag, held]);
        Installed();
        Installed(host: bag);
        Installed(host: held);

        var counts = Assert.Single((await Plan()).Subjects).Statuses;

        Assert.All(counts, c => Assert.Equal(c.HostCount, c.Hosts!.Count));
        var offline = Assert.Single(counts, c => c.Status == RemediationStatus.Offline);
        Assert.Equal("a-bag", Assert.Single(offline.Hosts!).Hostname);
        var onSchedule = Assert.Single(counts, c => c.Status == RemediationStatus.PatchingOnSchedule).Hosts!.Single();
        Assert.Equal(("pc", "test.user", "Alex E."), (onSchedule.Hostname, onSchedule.LastLoggedInUser, onSchedule.AssignedShortName));
        Assert.Equal(_pc.LastSeenUtc, onSchedule.LastSeenUtc);
        Assert.Null(onSchedule.AssetStatus);
        Assert.Equal("B-held", Assert.Single(counts, c => c.Status == RemediationStatus.InMaintenance).Hosts!.Single().Hostname);
    }

    [Fact]
    public async Task HostsWithinOneStatus_AreSortedByHostname_AndNotRepeated()
    {
        var zed = new Host("zed", "SERIAL-ZED", "Windows 11");
        var abe = new Host("Abe", "SERIAL-ABE", "Windows 11");
        _allHosts.AddRange([zed, abe]);
        foreach (var h in new[] { zed, abe, _pc }) Installed(platform: null, host: h);
        // A second copy of the same application on one host must not list the host twice.
        _statuses.Add(new InstallationPatchStatus(abe.Id, "7-Zip", "23.01", true, null, true, false));

        var count = Assert.Single(Assert.Single((await Plan()).Subjects).Statuses);

        Assert.Equal(["Abe", "pc", "zed"], count.Hosts!.Select(h => h.Hostname));
        Assert.Equal(3, count.HostCount);
    }

    [Fact]
    public async Task AStatusThatNamesItsHosts_CountsDistinctHosts_SoTheCountEqualsTheRowsListed()
    {
        var abe = new Host("Abe", "SERIAL-ABE", "Windows 11");
        _allHosts.Add(abe);
        Installed(platform: null, host: abe);
        Installed(platform: null);
        // The same match twice (two sources naming one application and version) reaches every host twice; Add() used to
        // count each arrival, so the line read "4 hosts" above 2 rows.
        _vulnerabilities.Setup(v => v.GetApplicationCveMatchesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ApplicationCveMatch("7-zip", "23.01", Cve), new ApplicationCveMatch("7-zip", "23.01", Cve)]);

        var count = Assert.Single(Assert.Single((await Plan()).Subjects).Statuses);

        Assert.Equal(2, count.Hosts!.Count);
        Assert.Equal(count.Hosts.Count, count.HostCount);
    }

    [Fact]
    public async Task APackageTripleCount_HasNoHostRows()
    {
        _vulnerabilities.Setup(v => v.GetApplicationCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _vulnerabilities.Setup(v => v.GetPackageCveMatchesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PackageCveMatch("Ubuntu:22.04", "openssl", "3.0.2", Cve)]);
        _packages.Setup(p => p.GetHostCountsByTripleAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<PackageTriple, int> { [new PackageTriple("Ubuntu:22.04", "openssl", "3.0.2")] = 4 });

        var count = Assert.Single(Assert.Single((await Plan()).Subjects).Statuses);

        Assert.Equal((RemediationStatus.DistributionUpdates, 4), (count.Status, count.HostCount));
        Assert.True(count.Hosts is null or { Count: 0 });
    }

    [Fact]
    public async Task AnUpdateWaiting_OnAHostNotSeenForADay_IsOffline_AndNotATarget()
    {
        var bag = new Host("bag", "SERIAL-BAG", "Windows 11");
        _allHosts.Add(bag);
        Installed(host: bag);

        var plan = await Plan();

        Assert.Equal(RemediationStatus.Offline, Only(plan));
        Assert.Empty(plan.Targets);
    }

    [Fact]
    public async Task ManagedElsewhere_BeatsEverything_AndCarriesTheOwner()
    {
        _managedRows.Add(ManagedApplication.Create("7-Zip", "Desktop team"));
        _pc.StartMaintenance(_now, null, null);
        Installed();

        var count = Assert.Single(Assert.Single((await Plan()).Subjects).Statuses);

        Assert.Equal((RemediationStatus.ManagedElsewhere, "Desktop team"), (count.Status, count.Owner));
    }

    [Fact]
    public async Task Maintenance_BeatsARaisedRun()
    {
        _pc.StartMaintenance(_now, null, null);
        _unexpired.Add(ForcedPatchRun.Request(_pc.Id, "7-zip", "pm:winget", _now, ForcedPatchRun.DefaultLifetime));
        Installed();

        Assert.Equal(RemediationStatus.InMaintenance, Only(await Plan()));
    }

    [Fact]
    public async Task AnUnexpiredRun_IsPatchNowRaised_AndNotATargetAgain()
    {
        _unexpired.Add(ForcedPatchRun.Request(_pc.Id, "7-ZIP", "pm:winget", _now, ForcedPatchRun.DefaultLifetime));
        Installed();

        var plan = await Plan();

        Assert.Equal(RemediationStatus.PatchNowRaised, Only(plan));
        Assert.Empty(plan.Targets);
    }

    [Fact]
    public async Task PerUser_ComesBeforeThePathCheck()
    {
        Installed(platform: null, perUser: true);

        Assert.Equal(RemediationStatus.PerUserInstall, Only(await Plan()));
    }

    [Theory]
    [InlineData(UpgradePathStatus.NotFound, RemediationStatus.NoUpgradePath)]
    [InlineData(UpgradePathStatus.Failed, RemediationStatus.NoUpgradePath)]
    public async Task NoPath_WithResearchThatFoundNothing_IsNoUpgradePath(UpgradePathStatus research, RemediationStatus expected)
    {
        _pathStatuses.Add(new UpgradePathStatusRow("7-Zip", "Windows", research));
        Installed(platform: null);

        Assert.Equal(expected, Only(await Plan()));
    }

    [Fact]
    public async Task NoPath_AndNoResearch_IsNotResearched()
    {
        Installed(platform: null);

        Assert.Equal(RemediationStatus.NotResearched, Only(await Plan()));
    }

    [Fact]
    public async Task AnUnsignedScript_IsWaitingForSignature()
    {
        Installed(signed: false);

        Assert.Equal(RemediationStatus.WaitingForSignature, Only(await Plan()));
    }

    [Fact]
    public async Task AScriptFault_IsScriptFailing_ButAPassingCauseIsNot()
    {
        Installed(platform: PlatformBucket.Windows);
        var failure = PatchFailure.Open(_pc.Id, "7-Zip", PlatformBucket.Windows, "23.01", "24.09", "boom", _now);
        failure.SetCategory(Kintsugi.Application.PatchFailures.FailureClassifier.ScriptError);
        _outstanding.Add(failure);

        Assert.Equal(RemediationStatus.ScriptFailing, Only(await Plan()));

        failure.SetCategory(Kintsugi.Application.PatchFailures.FailureClassifier.FileInUse);
        Assert.Equal(RemediationStatus.PatchingOnSchedule, Only(await Plan()));
    }

    [Fact]
    public async Task NoUpdateWaiting_IsNoFixYet()
    {
        Installed(update: false);

        Assert.Equal(RemediationStatus.NoFixYet, Only(await Plan()));
    }

    [Fact]
    public async Task StatusesAreOrdered_PatchableFirst_ThenByHostCountDescending()
    {
        var a = new Host("a", "SERIAL-A", "Windows 11");
        var b = new Host("b", "SERIAL-B", "Windows 11");
        var c = new Host("c", "SERIAL-C", "Windows 11");
        foreach (var h in new[] { a, b, c }) { h.RecordHeartbeat(HostStatus.Online); _allHosts.Add(h); }
        Installed(host: a, signed: false);
        Installed(host: b, signed: false);
        Installed(host: c); // patchable, but only one host

        var statuses = Assert.Single((await Plan()).Subjects).Statuses;

        Assert.Equal([RemediationStatus.PatchingOnSchedule, RemediationStatus.WaitingForSignature], statuses.Select(s => s.Status));
        Assert.Equal([1, 2], statuses.Select(s => s.HostCount));
    }

    [Fact]
    public async Task AMatchWithNothingInstalledAtThatVersion_HasNoSubject()
    {
        Assert.Empty((await Plan()).Subjects);
    }

    // ---- operating systems ----

    private Host OsHost(string os, string? versionId, bool? update = true, string serial = "SERIAL-OS")
    {
        var host = new Host("os", serial, os, operatingSystemUpdateAvailable: update, operatingSystemVersionId: versionId);
        host.RecordHeartbeat(HostStatus.Online);
        _allHosts.Clear();
        _allHosts.Add(host);
        var subject = OperatingSystemSubject.Derive(host)!;
        _vulnerabilities.Setup(v => v.GetApplicationCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _vulnerabilities.Setup(v => v.GetOperatingSystemCveMatchesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new OperatingSystemCveMatch(subject.SubjectKey, subject.Version!, Cve)]);
        return host;
    }

    private const string Win11 = "Windows 11 Pro 23H2 (22631)";

    [Fact]
    public async Task AWindowsPcWithAnUpdateWaiting_IsPatchingOnSchedule_WithTheOsRunName()
    {
        OsHost(Win11, "22631.4317");

        var plan = await Plan();

        Assert.Equal(RemediationStatus.PatchingOnSchedule, Only(plan));
        Assert.Equal(("Windows", "Windows"), (plan.Targets.Single().Name, plan.Targets.Single().Platform));
    }

    [Fact]
    public async Task OsMaintenance_BeatsARaisedOsRun_AndARaisedOsRunBeatsTheRest()
    {
        var host = OsHost(Win11, "22631.4317");
        _unexpired.Add(ForcedPatchRun.Request(host.Id, "Windows", "Windows", _now, ForcedPatchRun.DefaultLifetime));
        Assert.Equal(RemediationStatus.PatchNowRaised, Only(await Plan()));

        host.StartMaintenance(_now, null, null);
        Assert.Equal(RemediationStatus.InMaintenance, Only(await Plan()));
    }

    private void OsHostWithId(string os, string id, string versionId)
    {
        var host = new Host("lin", "SERIAL-LIN", os, operatingSystemUpdateAvailable: true, operatingSystemId: id, operatingSystemVersionId: versionId);
        host.RecordHeartbeat(HostStatus.Online);
        _allHosts.Clear();
        _allHosts.Add(host);
        var subject = OperatingSystemSubject.Derive(host)!;
        _vulnerabilities.Setup(v => v.GetApplicationCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _vulnerabilities.Setup(v => v.GetOperatingSystemCveMatchesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new OperatingSystemCveMatch(subject.SubjectKey, subject.Version!, Cve)]);
    }

    [Fact]
    public async Task LinuxOs_IsDistributionUpdates()
    {
        OsHostWithId("Ubuntu 24.04 LTS", "ubuntu", "24.04");

        Assert.Equal(RemediationStatus.DistributionUpdates, Only(await Plan()));
    }

    [Fact]
    public async Task AnOsThatIsNotWindowsMacOrLinux_IsNoUpgradePath()
    {
        OsHostWithId("FreeBSD 14.1", "freebsd", "14.1");

        Assert.Equal(RemediationStatus.NoUpgradePath, Only(await Plan()));
    }

    [Fact]
    public async Task WindowsServer_IsServerWindow()
    {
        OsHost("Windows Server 2022 Standard (20348)", "20348.2700");

        Assert.Equal(RemediationStatus.ServerWindow, Only(await Plan()));
    }

    [Fact]
    public async Task AnOsUpdateStuckOnAFullDisk_IsDiskFull()
    {
        var host = OsHost(Win11, "22631.4317");
        _outstanding.Add(PatchFailure.Open(host.Id, "Windows", null, null, null, "Installation failed: 0x80070070", _now));

        Assert.Equal(RemediationStatus.DiskFull, Only(await Plan()));
    }

    [Fact]
    public async Task AnOsWithNoUpdateWaiting_IsNoFixYet()
    {
        OsHost(Win11, "22631.4317", update: false);

        Assert.Equal(RemediationStatus.NoFixYet, Only(await Plan()));
    }

    // ---- packages ----

    [Fact]
    public async Task APackageMatch_IsOneDistributionUpdatesLine_WithItsHostCount()
    {
        _vulnerabilities.Setup(v => v.GetApplicationCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _vulnerabilities.Setup(v => v.GetPackageCveMatchesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new PackageCveMatch("Ubuntu:24.04", "openssl", "3.0.1", Cve)]);
        _packages.Setup(p => p.GetHostCountsByTripleAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<PackageTriple, int> { [new PackageTriple("Ubuntu:24.04", "openssl", "3.0.1")] = 7 });

        var subject = Assert.Single((await Plan()).Subjects);
        var count = Assert.Single(subject.Statuses);

        Assert.Equal(VulnerabilitySubjectKind.OperatingSystemPackage, subject.SubjectKind);
        Assert.Equal((RemediationStatus.DistributionUpdates, 7), (count.Status, count.HostCount));
    }

    [Fact]
    public void Patchable_IsExactlyTheFourThatHaveAFixOnItsWay()
    {
        var patchable = Enum.GetValues<RemediationStatus>().Where(CveRemediationPlanner.IsPatchable).ToHashSet();

        Assert.Equal(
            [RemediationStatus.PatchNowRaised, RemediationStatus.PatchingOnSchedule, RemediationStatus.DistributionUpdates, RemediationStatus.Offline],
            patchable.OrderBy(s => s));
    }
}
