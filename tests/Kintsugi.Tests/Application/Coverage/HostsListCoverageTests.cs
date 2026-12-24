using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Coverage;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.Hosts.Queries.GetHosts;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using static Kintsugi.Tests.Application.Coverage.CoverageTestData;

namespace Kintsugi.Tests.Application.Coverage;

/// <summary>The Hosts list's CrowdStrike word and Snipe-IT status, joined from the two snapshots (IP-1320).</summary>
public class HostsListCoverageTests
{
    private static async Task<Dictionary<string, HostDto>> List(
        IReadOnlyList<Host> hostList, IReadOnlyList<HostSecurityAgent> rows, IFalconDeviceRepository devices, IFalconSettingsRepository falcon,
        ISnipeItAssetSnapshotRepository snipe, ISnipeItSettingsRepository snipeSettings, params string[] expected)
    {
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(hostList);
        var upgradePaths = new Mock<IUpgradePathRepository>();
        upgradePaths.Setup(r => r.GetInstallationPatchStatusesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var vulnerabilities = new Mock<IVulnerabilityRepository>();
        vulnerabilities.Setup(r => r.GetApplicationCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        vulnerabilities.Setup(r => r.GetOperatingSystemCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        vulnerabilities.Setup(r => r.GetPackageCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var packages = new Mock<IAgentPackageRepository>();
        packages.Setup(r => r.GetLatestPerPlatformAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var failures = new Mock<IPatchFailureRepository>();
        failures.Setup(r => r.CountOutstandingByHostAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<Guid, int>());
        var events = new Mock<IHostEventRepository>();
        events.Setup(r => r.GetHealthEventsSinceAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var baselines = new Mock<IWindowsPatchBaselineRepository>();
        baselines.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var result = await new GetHostsQueryHandler(
                hosts.Object, upgradePaths.Object, vulnerabilities.Object, new Mock<IInstalledPackageRepository>().Object, packages.Object,
                failures.Object, events.Object, baselines.Object, SecurityAgentTestSupport.Repository(rows), SecurityAgentTestSupport.Expecting(expected),
                Mock.Of<IAssetRecordRepository>(), Mock.Of<IBitLockerKeyRepository>(), devices, falcon, snipe, snipeSettings)
            .Handle(new GetHostsQuery(), CancellationToken.None);
        return result.ToDictionary(h => h.Hostname);
    }

    private static FalconSettings Pulled()
    {
        var settings = FalconSettings.Create(true, "client-id", "client-secret-made-up", "https://api.crowdstrike.com", null);
        settings.RecordDevicePull(1, DateTimeOffset.UtcNow);
        return settings;
    }

    [Fact]
    public async Task TheCrowdStrikeWord_CombinesTheDeviceViewWithTheCloudRecord_AndTheSnipeStatusComesFromTheSnapshot()
    {
        var ok = AHost("PC-0001", "SERIAL0001");
        var gone = AHost("PC-0002", "SERIAL0002");
        var contained = AHost("PC-0003", "SERIAL0003");
        var now = DateTimeOffset.UtcNow;
        var devices = CoverageTestSupport.Devices(
            ADevice("aid-1", lastSeen: now.AddHours(-2)), ADevice("aid-3", lastSeen: now, containment: "contained"));

        var list = await List(
            [ok, gone, contained], [Falcon(ok.Id, "aid-1"), Falcon(gone.Id, "aid-2"), Falcon(contained.Id, "aid-3")], devices,
            CoverageTestSupport.FalconSettings(Pulled()),
            CoverageTestSupport.SnipeAssets(AnAsset(1, "SERIAL0001", checkedOut: true), AnAsset(2, "SERIAL0003", "undeployable")),
            CoverageTestSupport.SnipeSettings(), "crowdstrike_falcon");

        Assert.Equal(CrowdStrikeStatus.Ok, list["PC-0001"].CrowdStrike);
        Assert.Contains("On the device: running (7.18). In CrowdStrike: last seen 2 hours ago, normal.", list["PC-0001"].CrowdStrikeReason);
        Assert.Equal(CrowdStrikeStatus.NotInCrowdStrike, list["PC-0002"].CrowdStrike);
        Assert.Equal(CrowdStrikeStatus.Contained, list["PC-0003"].CrowdStrike);
        // The device-view word is still carried, for the code that reads it.
        Assert.Equal("OK", list["PC-0001"].SecurityAgents);

        Assert.Equal(SnipeMatch.Matched, list["PC-0001"].Snipe!.State);
        Assert.True(list["PC-0001"].Snipe!.CheckedOut);
        Assert.Equal("TAG-1", list["PC-0001"].Snipe!.AssetTag);
        Assert.Equal(SnipeMatch.NotInSnipe, list["PC-0002"].Snipe!.State);
        Assert.Equal("undeployable", list["PC-0003"].Snipe!.StatusType);
    }

    [Fact]
    public async Task NothingIsClaimed_WhenNoSnapshotExists_OrFalconIsNotExpected_OrTheCloudViewIsStale()
    {
        var host = AHost("PC-0001", "SERIAL0001");

        var notExpected = await List([host], [Falcon(host.Id, "aid-1")], CoverageTestSupport.Devices(), CoverageTestSupport.FalconSettings(Pulled()),
            CoverageTestSupport.SnipeAssets(), CoverageTestSupport.SnipeSettings());
        Assert.Null(notExpected["PC-0001"].CrowdStrike);
        Assert.Null(notExpected["PC-0001"].Snipe); // no snapshot yet: the cell is empty

        // No pull has ever worked: only the device view counts, and the reason says so.
        var noCloud = await List([host], [Falcon(host.Id, "aid-1")], CoverageTestSupport.Devices(), CoverageTestSupport.FalconSettings(),
            CoverageTestSupport.SnipeAssets(), CoverageTestSupport.SnipeSettings(), "crowdstrike_falcon");
        Assert.Equal(CrowdStrikeStatus.Ok, noCloud["PC-0001"].CrowdStrike);
        Assert.Contains("CrowdStrike's own view is not available", noCloud["PC-0001"].CrowdStrikeReason);
    }

    [Fact]
    public async Task AServerHasNoSnipeStatus_WhileAnEndUserDeviceWithNoAssetIsNotInSnipe()
    {
        var server = AHost("SRV-0001", "SERIAL0001", server: true);
        var pc = AHost("PC-0001", "SERIAL0002");

        var list = await List([server, pc], [], CoverageTestSupport.Devices(), CoverageTestSupport.FalconSettings(),
            CoverageTestSupport.SnipeAssets(AnAsset(9, "SERIAL0099")), CoverageTestSupport.SnipeSettings());

        Assert.Null(list["SRV-0001"].Snipe);
        Assert.Equal(SnipeMatch.NotInSnipe, list["PC-0001"].Snipe!.State);
    }
}
