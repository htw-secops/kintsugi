using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Application.Vulnerabilities.Queries.GetCveRemediation;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.Vulnerabilities;

/// <summary>The device list in a CVE's detail panel: who, where, and the register's status, with the assigned person short.</summary>
public class GetCveRemediationHostsTests
{
    private const string Cve = "CVE-2026-0001";

    [Fact]
    public async Task TheDtoListsAffectedHostsByHostname_WithShortAssignedNameAndTheRegistersStatusJoinedBySerial()
    {
        var zed = new Host("zed-laptop", "sn-zed ", "Windows 11");
        var abe = new Host("Abe-laptop", "SN-ABE", "Windows 11");
        zed.SetProfile(assignedName: "Alex Morgan", assignedEmail: "alex@example.com");
        zed.RecordLoggedInUser("DOMAIN\\alex");
        foreach (var h in new[] { zed, abe }) h.RecordHeartbeat(HostStatus.Online);

        var vulnerabilities = new Mock<IVulnerabilityRepository>();
        var vulnerability = Vulnerability.Create(Cve);
        vulnerabilities.Setup(v => v.GetVulnerabilitiesByCveIdAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, Vulnerability> { [Cve] = vulnerability });
        vulnerabilities.Setup(v => v.GetApplicationCveMatchesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ApplicationCveMatch("7-zip", "23.01", Cve)]);
        vulnerabilities.Setup(v => v.GetOperatingSystemCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        vulnerabilities.Setup(v => v.GetPackageCveMatchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(h => h.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([zed, abe]);
        var paths = new Mock<IUpgradePathRepository>();
        paths.Setup(p => p.GetInstallationPatchStatusesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new InstallationPatchStatus(zed.Id, "7-Zip", "23.01", true, "pm:winget", true),
            new InstallationPatchStatus(abe.Id, "7-Zip", "23.01", true, "pm:winget", true),
        ]);
        paths.Setup(p => p.GetPathStatusesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var managed = new Mock<IManagedApplicationRepository>();
        managed.Setup(m => m.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var failures = new Mock<IPatchFailureRepository>();
        failures.Setup(f => f.GetAllOutstandingAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var runs = new Mock<IForcedPatchRunRepository>();
        runs.Setup(r => r.GetUnexpiredAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var packages = new Mock<IInstalledPackageRepository>();
        packages.Setup(p => p.GetHostCountsByTripleAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new Dictionary<PackageTriple, int>());
        var drafts = new Mock<ICveContainmentDraftRepository>();
        var assets = new Mock<IAssetRecordRepository>();
        assets.Setup(a => a.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            AssetRecord.Create("SN-ZED", Facts("Deployed"), DateTimeOffset.UtcNow),
            AssetRecord.Create("sn-abe", Facts("In stock"), DateTimeOffset.UtcNow),
        ]);
        var planner = new CveRemediationPlanner(vulnerabilities.Object, paths.Object, managed.Object, failures.Object,
            hosts.Object, runs.Object, packages.Object, Mock.Of<IKevExposureRepository>(), Mock.Of<IAutomaticPatchGuard>(), TimeProvider.System);

        var dto = await new GetCveRemediationQueryHandler(vulnerabilities.Object, planner, drafts.Object, assets.Object)
            .Handle(new GetCveRemediationQuery(Cve), CancellationToken.None);

        Assert.NotNull(dto.Hosts);
        Assert.Equal(["Abe-laptop", "zed-laptop"], dto.Hosts!.Select(h => h.Hostname));
        var first = dto.Hosts[0];
        Assert.Equal("In stock", first.AssetStatus);
        Assert.Null(first.AssignedShortName);
        var second = dto.Hosts[1];
        Assert.Equal("Alex M.", second.AssignedShortName);
        Assert.Equal("Deployed", second.AssetStatus);
        Assert.Equal(zed.LastLoggedInUser, second.LastLoggedInUser);
        Assert.Equal(zed.LastSeenUtc, second.LastSeenUtc);
        Assert.DoesNotContain("Morgan", System.Text.Json.JsonSerializer.Serialize(dto.Hosts));
        Assert.DoesNotContain("alex@example.com", System.Text.Json.JsonSerializer.Serialize(dto.Hosts));
    }

    private static AssetFacts Facts(string status) =>
        new(null, status, null, null, null, null, null, null, null, null, null, null, null);
}
