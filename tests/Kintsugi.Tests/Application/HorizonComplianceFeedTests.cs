using System.Text.Json;
using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Horizon.Queries.GetHorizonCompliance;
using Kintsugi.Application.Hosts;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application;

/// <summary>PR 6, part B: compliance per device for the Horizon report.</summary>
public class HorizonComplianceFeedTests
{
    private static Host Windows(string serial, string versionId, bool restart = false)
    {
        var host = new Host($"host-{serial}", serial, "Windows 11 Pro 25H2 (26200)", null, null, null, null, null, versionId);
        host.RecordHeartbeat(HostStatus.Online);
        host.RecordRestartState(restart ? true : null, restart ? "an update" : null, DateTimeOffset.UtcNow);
        return host;
    }

    private static async Task<IReadOnlyList<HorizonComplianceRow>> Run(params Host[] hosts)
    {
        var hostRepo = new Mock<IHostRepository>();
        hostRepo.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(hosts);
        var baselines = new Mock<IWindowsPatchBaselineRepository>();
        // Current baseline: released today, so a host below 9974 is Due and one at it is Compliant.
        baselines.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([WindowsPatchBaseline.Create("26200", 9974, DateTimeOffset.UtcNow.AddDays(-1))]);

        return await new GetHorizonComplianceQueryHandler(hostRepo.Object, baselines.Object)
            .Handle(new GetHorizonComplianceQuery(), CancellationToken.None);
    }

    [Fact]
    public async Task OneRowPerDevice_KeyedBySerial()
    {
        var rows = await Run(Windows("B2", "26200.9974"), Windows("A1", "26200.9457"));

        Assert.Equal(["A1", "B2"], rows.Select(r => r.Serial));
        Assert.Equal(["host-A1", "host-B2"], rows.Select(r => r.Hostname));
        Assert.Equal("26200.9457", rows[0].Build);
        Assert.Equal(WindowsPatchCompliance.Due, rows[0].ComplianceStatus);
        Assert.Equal(WindowsPatchCompliance.Compliant, rows[1].ComplianceStatus);
        Assert.All(rows, r => Assert.NotNull(r.LastSeen));
    }

    /// <summary>IP-1129: the board's Windows compliance figure is the fleet's, so a server is not a row of it.</summary>
    [Fact]
    public async Task AServerIsLeftOut_AndTheEndUserDevicesRowsAreUnchanged()
    {
        var server = Windows("S0", "26200.9457");
        server.RecordRole(true);

        var rows = await Run(Windows("B2", "26200.9974"), server, Windows("A1", "26200.9457"));

        Assert.Equal(["A1", "B2"], rows.Select(r => r.Serial));
        Assert.Equal(WindowsPatchCompliance.Due, rows[0].ComplianceStatus);
        Assert.Equal(WindowsPatchCompliance.Compliant, rows[1].ComplianceStatus);
    }

    [Fact]
    public async Task ARebootPendingHostIsReportedAsSuch()
    {
        var rows = await Run(Windows("A1", "26200.9457", restart: true), Windows("B2", "26200.9457"));

        Assert.True(rows[0].RebootRequired);
        Assert.Equal(WindowsPatchCompliance.RebootRequired, rows[0].ComplianceStatus);
        Assert.False(rows[1].RebootRequired);
    }

    [Fact]
    public async Task AHostThatIsNotWindowsIsListedWithNoVerdict()
    {
        var mac = new Host("mac", "M1", "macOS 15.1", null, null, null, null, null, null);

        var rows = await Run(mac);

        Assert.Single(rows);
        Assert.Null(rows[0].ComplianceStatus);
        Assert.Null(rows[0].Build);
    }

    [Fact]
    public async Task AScanThatFoundNothingOnABehindHostReadsDetectionMismatch()
    {
        var host = Windows("A1", "26200.9457");
        host.RecordWindowsUpdate(new WindowsUpdateReport(Scan: new WindowsUpdateScan(DateTimeOffset.UtcNow, 2, 0)));

        var rows = await Run(host);

        Assert.Equal(WindowsPatchCompliance.DetectionMismatch, rows[0].ComplianceStatus);
    }

    /// <summary>The names are a contract with the Horizon report.</summary>
    [Fact]
    public async Task TheJsonUsesTheNamesTheReportAsksFor()
    {
        var rows = await Run(Windows("A1", "26200.9974"));

        var json = JsonDocument.Parse(JsonSerializer.Serialize(rows[0], new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        Assert.Equal(["serial", "hostname", "build", "compliance_status", "reboot_required", "last_seen"],
            json.RootElement.EnumerateObject().Select(p => p.Name));
    }
}
