using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.DeviceHealth;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.Hosts.Queries.GetHosts;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Tests.Application.Hosts;

public class WindowsPatchComplianceTests
{
    // November 2026's cumulative update: revision 9974 on each build, released on the 10th.
    private static readonly DateTimeOffset Released = new(2026, 11, 10, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 0, 0, 0, TimeSpan.Zero);   // 17 days on: grace (14) is over

    private static readonly IReadOnlyList<WindowsPatchBaseline> Baselines =
    [
        WindowsPatchBaseline.Create("26100", 9974, Released),
        WindowsPatchBaseline.Create("26200", 9974, Released),
        WindowsPatchBaseline.Create("26300", 9974, Released),
    ];

    private static PatchVerdict? Of(string? os, string? versionId, DateTimeOffset? lastSeen, DateTimeOffset? now = null, bool restartRequired = false, int? updatesFound = null, DateTimeOffset? scanAt = null) =>
        // A scan result without a time is a scan from an hour ago, unless the test says otherwise.
        WindowsPatchCompliance.Of(os, versionId, lastSeen, Baselines, now ?? Now, restartRequired, updatesFound, scanAt ?? (now ?? Now).AddHours(-1));

    [Fact]
    public void ABuildBelowTheMinimumAfterTheGraceIsNonCompliant()
    {
        var result = Of("Windows 11 Pro 25H2 (26200)", "26200.9457", Now.AddHours(-2));

        Assert.Equal(WindowsPatchCompliance.NonCompliant, result!.Value.State);
        Assert.Equal("Windows 26200.9457 is behind 26200.9974", result.Value.Reason);
    }

    [Fact]
    public void BelowTheMinimumWithAScanThatFoundNothingIsADetectionMismatch()
    {
        var result = Of("Windows 11 Pro 25H2 (26200)", "26200.9457", Now.AddHours(-2), updatesFound: 0);

        Assert.Equal(WindowsPatchCompliance.DetectionMismatch, result!.Value.State);
        Assert.True(result.Value.CountsAgainstHealth);   // grace is over, as it was for NON_COMPLIANT
        Assert.Contains("found 0 updates", result.Value.Reason);
    }

    [Fact]
    public void AScanFromBeforeTheBaselineWasReleasedOrFromWeeksAgoIsNotAMismatch()
    {
        // 0 updates found the day before the 10 November release: nothing was due then, so it says nothing about now.
        var beforeRelease = Of("Windows 11 Pro (26200)", "26200.9457", Now.AddHours(-2), updatesFound: 0, scanAt: Released.AddDays(-1));
        Assert.Equal(WindowsPatchCompliance.NonCompliant, beforeRelease!.Value.State);

        // After the release but more than StaleDays old.
        var old = Of("Windows 11 Pro (26200)", "26200.9457", Now.AddHours(-2), updatesFound: 0, scanAt: Now.AddDays(-WindowsPatchCompliance.StaleDays - 1));
        Assert.Equal(WindowsPatchCompliance.NonCompliant, old!.Value.State);

        var future = Of("Windows 11 Pro (26200)", "26200.9457", Now.AddHours(-2), updatesFound: 0, scanAt: Now.AddSeconds(1));
        Assert.Equal(WindowsPatchCompliance.NonCompliant, future!.Value.State);

        // At the release itself, and recent: counts.
        var recent = Of("Windows 11 Pro (26200)", "26200.9457", Now.AddHours(-2), updatesFound: 0, scanAt: Now.AddDays(-1));
        Assert.Equal(WindowsPatchCompliance.DetectionMismatch, recent!.Value.State);
    }

    [Fact]
    public void AZeroWithNoScanTimeIsNotAMismatch() =>
        Assert.Equal(WindowsPatchCompliance.NonCompliant,
            WindowsPatchCompliance.Of("Windows 11 Pro (26200)", "26200.9457", Now.AddHours(-2), Baselines, Now, false, 0, null)!.Value.State);

    [Fact]
    public void ADetectionMismatchInsideTheGraceDoesNotCountAgainstHealth()
    {
        var inGrace = Released.AddDays(5);

        var result = Of("Windows 11 Pro (26200)", "26200.9457", inGrace.AddHours(-1), inGrace, updatesFound: 0);

        Assert.Equal(WindowsPatchCompliance.DetectionMismatch, result!.Value.State);
        Assert.False(result.Value.CountsAgainstHealth);
    }

    [Theory]
    [InlineData(null)]   // an agent that does not report a scan
    [InlineData(2)]      // it found updates: the build is behind for the ordinary reason
    public void BelowTheMinimumWithAScanThatFoundSomethingOrNothingReportedIsNotAMismatch(int? found) =>
        Assert.Equal(WindowsPatchCompliance.NonCompliant, Of("Windows 11 Pro (26200)", "26200.9457", Now.AddHours(-2), updatesFound: found)!.Value.State);

    [Fact]
    public void AScanThatFoundNothingOnAHostWaitingForARestartIsStillRebootRequired() =>
        Assert.Equal(WindowsPatchCompliance.RebootRequired, Of("Windows 11 Pro (26200)", "26200.9457", Now.AddHours(-2), restartRequired: true, updatesFound: 0)!.Value.State);

    [Fact]
    public void AScanThatFoundNothingOnAHostAtTheMinimumIsStillCompliant() =>
        Assert.Equal(WindowsPatchCompliance.Compliant, Of("Windows 11 Pro (26200)", "26200.9974", Now.AddHours(-2), updatesFound: 0)!.Value.State);

    [Fact]
    public void ABuildAtTheMinimumIsCompliant()
    {
        Assert.Equal(WindowsPatchCompliance.Compliant, Of("Windows 11 Pro 26H1 (26300)", "26300.9974", Now.AddHours(-2))!.Value.State);
        Assert.Equal(WindowsPatchCompliance.Compliant, Of("Windows 11 Pro 26H1 (26300)", "26300.10200", Now.AddHours(-2))!.Value.State);
    }

    [Fact]
    public void BelowTheMinimumInsideTheGraceIsOnlyDue()
    {
        var inGrace = Released.AddDays(13);

        Assert.Equal(WindowsPatchCompliance.Due, Of("Windows 11 Pro (26200)", "26200.9457", inGrace.AddHours(-1), inGrace)!.Value.State);
        Assert.Equal(WindowsPatchCompliance.NonCompliant, Of("Windows 11 Pro (26200)", "26200.9457", Released.AddDays(14), Released.AddDays(14))!.Value.State);
    }

    [Fact]
    public void AHostNotSeenForSevenDaysIsStaleWhateverItLastReported()
    {
        Assert.Equal(WindowsPatchCompliance.Stale, Of("Windows 11 Pro (26200)", "26200.9974", Now.AddDays(-30))!.Value.State);
        Assert.Equal(WindowsPatchCompliance.Stale, Of("Windows 11 Pro (26200)", "26200.9457", null)!.Value.State);
        Assert.Equal(WindowsPatchCompliance.NonCompliant, Of("Windows 11 Pro (26200)", "26200.9457", Now.AddDays(-6))!.Value.State);
    }

    [Theory]
    [InlineData("macOS 15.1", "26200.9457")]          // not Windows
    [InlineData(null, "26200.9457")]                  // nothing reported
    public void AHostThatIsNotWindowsHasNoVerdict(string? os, string? versionId)
    {
        Assert.Null(Of(os, versionId, Now.AddHours(-1)));
    }

    /// <summary>A Windows host that cannot be judged says so, with the reason: never "compliant", never silence, and never a crash.</summary>
    [Theory]
    [InlineData("Windows 11 Pro (26200)", null)]      // an agent that sends no revision
    [InlineData("Windows 11 Pro (26200)", "")]
    [InlineData("Windows 11 Pro (26200)", "26200")]   // no revision in it
    [InlineData("Windows 11 Pro (26200)", "26200.x")] // unreadable
    [InlineData("Windows 11 Pro (26200)", "not a version")]
    [InlineData("Windows 11 Pro (26200)", "26200.-5")]
    [InlineData("Windows 11 Pro (26200)", "1.2.3.4.5")]
    [InlineData("Windows 11 Pro (26400)", "26400.100")] // a build newer than every baseline, with no row
    [InlineData("Windows Server 2022 Datacenter", "20348.2527")] // an older build, but a server: still serviced
    public void AWindowsHostThatCannotBeJudgedIsUnknown_NotCompliant(string os, string? versionId)
    {
        var result = Of(os, versionId, Now.AddHours(-1));

        Assert.Equal(WindowsPatchCompliance.Unknown, result!.Value.State);
        Assert.False(string.IsNullOrWhiteSpace(result.Value.Reason));
        Assert.False(result.Value.CountsAgainstHealth);
    }

    [Fact]
    public void AnAgentThatSendsNoRevisionIsUnknown_EvenWhenItHasNotBeenSeenForDays()
    {
        Assert.Equal(WindowsPatchCompliance.Unknown, Of("Windows 11 Pro (26200)", null, Now.AddDays(-30))!.Value.State);
        Assert.Equal(WindowsPatchCompliance.Unknown, Of("Windows 11 Pro (26200)", "26200", null)!.Value.State);
    }

    /// <summary>Only the running build counts: an update installed and waiting for a restart leaves the host behind.</summary>
    [Fact]
    public void AnInstalledUpdateWaitingForARestartWithTheBuildStillOld_IsRebootRequired()
    {
        var result = Of("Windows 11 Pro 25H2 (26200)", "26200.9457", Now.AddHours(-2), restartRequired: true);

        Assert.Equal(WindowsPatchCompliance.RebootRequired, result!.Value.State);
        Assert.Equal("Windows 26200.9457 is behind 26200.9974, and a restart is pending", result.Value.Reason);
    }

    [Fact]
    public void ARestartPendingOnABuildAlreadyAtTheMinimumChangesNothing_AndOnlyTheRunningBuildCounts()
    {
        Assert.Equal(WindowsPatchCompliance.Compliant, Of("Windows 11 Pro 26H1 (26300)", "26300.9974", Now.AddHours(-2), restartRequired: true)!.Value.State);
        Assert.Equal(WindowsPatchCompliance.NonCompliant, Of("Windows 11 Pro 25H2 (26200)", "26200.9457", Now.AddHours(-2), restartRequired: false)!.Value.State);
    }

    [Fact]
    public void AStaleHostIsStaleEvenWithARestartPending()
    {
        Assert.Equal(WindowsPatchCompliance.Stale, Of("Windows 11 Pro (26200)", "26200.9457", Now.AddDays(-30), restartRequired: true)!.Value.State);
    }

    /// <summary>26200.9711 is behind the new baseline (9974) but inside its 14 days: due, not yet out of compliance.</summary>
    [Fact]
    public void ABuildBehindANewBaselineInsideItsGraceIsDue()
    {
        var inGrace = Released.AddDays(5);

        var result = Of("Windows 11 Pro 25H2 (26200)", "26200.9711", inGrace.AddHours(-1), inGrace);

        Assert.Equal(WindowsPatchCompliance.Due, result!.Value.State);
        Assert.False(result.Value.CountsAgainstHealth);
        Assert.Equal(WindowsPatchCompliance.RebootRequired, Of("Windows 11 Pro 25H2 (26200)", "26200.9711", inGrace.AddHours(-1), inGrace, restartRequired: true)!.Value.State);
    }

    [Theory]
    [InlineData("Windows 11 Pro 24H2 (26100)")]
    [InlineData("Windows 11 Home 24H2 (26100)")]
    [InlineData("Windows 11 Pro for Workstations 24H2 (26100)")]
    public void Windows11_24H2HomeAndProAreUnsupportedOnceTheirServicingEnds(string os)
    {
        var result = Of(os, "26100.9974", Now.AddHours(-1));

        Assert.Equal(WindowsPatchCompliance.UnsupportedOs, result!.Value.State);
        Assert.True(result.Value.CountsAgainstHealth);   // as it was before the rule: a 26100 host past its grace was amber
        // A 26100 host below the minimum was NON_COMPLIANT and amber before the rule existed; it must not turn green.
        Assert.True(Of(os, "26100.9457", Now.AddHours(-1))!.Value.CountsAgainstHealth);
        // Before the end date the same host is judged like any other build.
        var before = WindowsPatchCompliance.Windows11_24H2HomeProEndUtc.AddDays(-1);
        Assert.Equal(WindowsPatchCompliance.Compliant, Of(os, "26100.9974", before.AddHours(-1), before)!.Value.State);
    }

    [Fact]
    public void Windows11_24H2EnterpriseAndEducationAreStillServiced()
    {
        Assert.Equal(WindowsPatchCompliance.Compliant, Of("Windows 11 Enterprise 24H2 (26100)", "26100.9974", Now.AddHours(-1))!.Value.State);
        Assert.Equal(WindowsPatchCompliance.Compliant, Of("Windows 11 Education 24H2 (26100)", "26100.9974", Now.AddHours(-1))!.Value.State);
        Assert.Equal(WindowsPatchCompliance.NonCompliant, Of("Windows 11 Enterprise 24H2 (26100)", "26100.9457", Now.AddHours(-1))!.Value.State);
    }

    [Theory]
    [InlineData("Windows 10 Pro (19045)", "19045.5000")]
    [InlineData("Windows 11 Pro 23H2 (22631)", "22631.4317")]
    public void ABuildOlderThanEveryBaselineIsNoLongerServiced_NotGreen(string os, string versionId)
    {
        var result = Of(os, versionId, Now.AddHours(-2));

        Assert.Equal(WindowsPatchCompliance.UnsupportedOs, result!.Value.State);
        Assert.Contains("no longer serviced", result.Value.Reason);
        Assert.True(result.Value.CountsAgainstHealth, "these were Pending before and still are");
    }

    [Fact]
    public void AStaleBaselineNeverVouchesForAHost_ButStillCondemnsOneBelowIt()
    {
        var late = Released.AddDays(WindowsPatchCompliance.BaselineCurrentDays);   // December's update is out and not in the table

        Assert.Equal(WindowsPatchCompliance.Compliant, Of("Windows 11 Pro (26200)", "26200.9974", late.AddHours(-1), late.AddMinutes(-1))!.Value.State);
        Assert.Equal(WindowsPatchCompliance.Unknown, Of("Windows 11 Pro (26200)", "26200.9974", late.AddHours(-1), late)!.Value.State);
        Assert.Equal(WindowsPatchCompliance.Unknown, Of("Windows 11 Pro (26200)", "26200.10500", late.AddHours(-1), late)!.Value.State);
        Assert.Equal(WindowsPatchCompliance.NonCompliant, Of("Windows 11 Pro (26200)", "26200.9457", late.AddHours(-1), late)!.Value.State);
    }

    [Fact]
    public void AHostFetchedByIdHasNoComplianceVerdict_BecauseItLoadsNoBaselines()
    {
        var host = new Host("pc", "S1", "Windows 11 Pro (26200)", operatingSystemVersionId: "26200.9457");
        host.RecordHeartbeat(HostStatus.Online);

        var dto = HostDto.FromEntity(host);

        Assert.Null(dto.PatchCompliance);
        Assert.Null(dto.PatchComplianceReason);
    }

    [Fact]
    public void TheLongFormOfTheVersionIsReadToo()
    {
        Assert.Equal(WindowsPatchCompliance.NonCompliant, Of("Windows 11 Pro (26200)", "10.0.26200.9457", Now.AddHours(-1))!.Value.State);
    }

    [Fact]
    public void ABaselineMustBeAWellFormedBuildAndGrace()
    {
        Assert.Throws<DomainException>(() => WindowsPatchBaseline.Create("abc", 1, Released));
        Assert.Throws<DomainException>(() => WindowsPatchBaseline.Create("26200", -1, Released));
        Assert.Throws<DomainException>(() => WindowsPatchBaseline.Create("26200", 1, Released, graceDays: -1));
    }

    [Fact]
    public void OutOfComplianceIsPendingOnTheHealthColour_ButDueAndCompliantAreNot()
    {
        var late = new PatchVerdict(WindowsPatchCompliance.NonCompliant, "Windows 26200.9457 is behind 26200.9974", CountsAgainstHealth: true);
        var due = new PatchVerdict(WindowsPatchCompliance.Due, "x");

        var (state, reason) = HostStanding.Of(0, AgentUpdateState.Current, Now.AddHours(-1), Now, late);

        Assert.Equal(HostStanding.Pending, state);
        Assert.Equal("Windows 26200.9457 is behind 26200.9974", reason);
        Assert.Equal(HostStanding.Healthy, HostStanding.Of(0, AgentUpdateState.Current, Now.AddHours(-1), Now, due).State);
        Assert.Equal(HostStanding.Healthy, HostStanding.Of(0, AgentUpdateState.Current, Now.AddHours(-1), Now, null).State);
        // A failed patch is still the worse colour.
        Assert.Equal(HostStanding.Problem, HostStanding.Of(1, AgentUpdateState.Current, Now.AddHours(-1), Now, late).State);
    }

    /// <summary>The health colour is as it was: the states that were Pending still are, and nothing turns a host that was amber green.</summary>
    [Fact]
    public void TheHealthColourIsUnchanged_ARestartWaitCountsOnlyOncePastGrace_AndUnknownNeverDoes()
    {
        string Colour(PatchVerdict? verdict) => HostStanding.Of(0, AgentUpdateState.Current, Now.AddHours(-1), Now, verdict).State;

        Assert.Equal(HostStanding.Healthy, Colour(Of("Windows 11 Pro (26200)", "26200.9711", Released.AddDays(5), Released.AddDays(5), restartRequired: true)));
        Assert.Equal(HostStanding.Pending, Colour(Of("Windows 11 Pro (26200)", "26200.9457", Now.AddHours(-1), restartRequired: true)));
        Assert.Equal(HostStanding.Pending, Colour(Of("Windows 10 Pro (19045)", "19045.5000", Now.AddHours(-1))));
        Assert.Equal(HostStanding.Healthy, Colour(Of("Windows 11 Pro (26200)", null, Now.AddHours(-1))));
        // A 26100 Home/Pro host that is no longer serviced counts against health, as it did when it was just NON_COMPLIANT
        // below the minimum: it must not turn green because a date passed.
        Assert.Equal(HostStanding.Pending, Colour(Of("Windows 11 Pro 24H2 (26100)", "26100.9974", Now.AddHours(-1))));
        Assert.Equal(HostStanding.Pending, Colour(Of("Windows 11 Pro 24H2 (26100)", "26100.9457", Now.AddHours(-1))));
    }

    [Fact]
    public void TheHostsListPassesARestartPendingHostThrough_SoItReadsRebootRequired()
    {
        var host = new Host("pc", "S1", "Windows 11 Pro 25H2 (26200)", operatingSystemVersionId: "26200.9457");
        host.RecordHeartbeat(HostStatus.Online);
        host.RecordRestartState(true, "Windows Update is waiting for a restart", DateTimeOffset.UtcNow);
        var baselines = new[] { WindowsPatchBaseline.Create("26200", 9974, DateTimeOffset.UtcNow.AddDays(-20)) };

        var dto = HostDto.FromEntity(host, windowsBaselines: baselines);

        Assert.Equal(WindowsPatchCompliance.RebootRequired, dto.PatchCompliance);
        Assert.Contains("restart is pending", dto.PatchComplianceReason!);
    }

    [Fact]
    public async Task TheHostsListShowsAnUnpatchedWindowsHostAsPendingWithItsCompliance()
    {
        var behind = new Host("CBR-SP7-4114653", "S1", "Windows 11 Pro 25H2 (26200)", operatingSystemVersionId: "26200.9457");
        var current = new Host("current", "S2", "Windows 11 Pro 26H1 (26300)", operatingSystemVersionId: "26300.9974");
        var mac = new Host("mac", "S3", "macOS 15.1");
        foreach (var host in new[] { behind, current, mac })
        {
            host.RecordHeartbeat(HostStatus.Online);
        }

        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { behind, current, mac });
        var upgradePaths = new Mock<IUpgradePathRepository>();
        upgradePaths.Setup(r => r.GetInstallationPatchStatusesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<InstallationPatchStatus>());
        var vulnerabilities = new Mock<IVulnerabilityRepository>();
        vulnerabilities.Setup(r => r.GetApplicationCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ApplicationCveMatch>());
        vulnerabilities.Setup(r => r.GetOperatingSystemCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<OperatingSystemCveMatch>());
        vulnerabilities.Setup(r => r.GetPackageCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<PackageCveMatch>());
        var packages = new Mock<IAgentPackageRepository>();
        packages.Setup(r => r.GetLatestPerPlatformAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<AgentPackage>());
        var failures = new Mock<IPatchFailureRepository>();
        failures.Setup(r => r.CountOutstandingByHostAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<Guid, int>());
        var events = new Mock<IHostEventRepository>();
        events.Setup(r => r.GetHealthEventsSinceAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<HealthEventRecord>());
        // Effective 20 days ago: the 14-day grace is over, and the baseline is still current (35 days).
        var baselines = new Mock<IWindowsPatchBaselineRepository>();
        baselines.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            WindowsPatchBaseline.Create("26200", 9974, DateTimeOffset.UtcNow.AddDays(-20)),
            WindowsPatchBaseline.Create("26300", 9974, DateTimeOffset.UtcNow.AddDays(-20)),
        });

        var result = (await new GetHostsQueryHandler(
                hosts.Object, upgradePaths.Object, vulnerabilities.Object, new Mock<IInstalledPackageRepository>().Object,
                packages.Object, failures.Object, events.Object, baselines.Object, SecurityAgentTestSupport.Repository(), SecurityAgentTestSupport.Expecting(), Mock.Of<IAssetRecordRepository>(), Mock.Of<IBitLockerKeyRepository>(), CoverageTestSupport.Devices(), CoverageTestSupport.FalconSettings(), CoverageTestSupport.SnipeAssets(), CoverageTestSupport.SnipeSettings())
            .Handle(new GetHostsQuery(), CancellationToken.None)).ToDictionary(h => h.Hostname);

        Assert.Equal("Pending", result["CBR-SP7-4114653"].Health);
        Assert.Equal(WindowsPatchCompliance.NonCompliant, result["CBR-SP7-4114653"].PatchCompliance);
        Assert.Equal("Healthy", result["current"].Health);
        Assert.Equal(WindowsPatchCompliance.Compliant, result["current"].PatchCompliance);
        Assert.Null(result["mac"].PatchCompliance);
    }
}
