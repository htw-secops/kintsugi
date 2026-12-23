using Moq;
using Kintsugi.Application.Autonomy;
using Kintsugi.Application.Autonomy.Commands.RecordKpiSnapshot;
using Kintsugi.Application.Autonomy.Queries.GetAutonomy;
using Kintsugi.Application.Autonomy.Queries.GetAutonomyCauseDevices;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application.Autonomy;

/// <summary>
/// IP-1129: the fleet's figures count end-user devices only. The fixture's three end-user devices are joined by a
/// server that would move every figure if it were counted: an OS update waiting, an application update waiting, a
/// failed update open, a restart waiting for weeks and not seen for days. Each test checks the figure is what the
/// three end-user devices alone give, which is also what it was before servers existed.
/// </summary>
public class ServersLeftOutOfFleetFiguresTests : AutonomyFleetFixture
{
    private readonly Host _server = new("srv", "SRV1", "Windows Server 2022 Datacenter", operatingSystemUpdateAvailable: true);

    public ServersLeftOutOfFleetFiguresTests()
    {
        _server.RecordRole(true);
        _server.RecordHeartbeat(HostStatus.Online);
        _server.RecordRestartState(true, "an update", DateTimeOffset.UtcNow.AddDays(-20));
        typeof(Host).GetProperty(nameof(Host.LastSeenUtc))!.SetValue(_server, DateTimeOffset.UtcNow.AddDays(-5));

        Hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { OnlineMac, OfflineWindows, OnlineWindows, _server });
        Failures.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([Failure(_server, "Windows", "ERROR 0x80070643", 3)]);
        Paths.Setup(r => r.GetInstallationPatchStatusesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new InstallationPatchStatus(_server.Id, "Firefox", "120.0", true)]);
    }

    [Fact]
    public void FleetFigures_KeepsEndUserDevicesInOrder_AndAHostThatNeverReportedARole()
    {
        var unreported = new Host("old-agent", "U1", "Windows 11 Pro");

        var kept = FleetFigures.EndUserDevices([OnlineMac, _server, unreported, OnlineWindows]);

        Assert.Equal(["online-mac", "old-agent", "online-pc"], kept.Select(h => h.Hostname));
    }

    [Fact]
    public async Task TheInputs_LeaveTheServerOut_WithItsFailuresAndUpdates()
    {
        var inputs = await AutonomyInputs.LoadAsync(Hosts.Object, Failures.Object, Paths.Object, Downloads.Object, ForcedRuns.Object, Baselines.Object, CancellationToken.None, Events.Object);

        Assert.DoesNotContain(inputs.Hosts, h => h.Id == _server.Id);
        Assert.Equal(3, inputs.Hosts.Count);
        Assert.Empty(inputs.OpenFailures);
    }

    [Fact]
    public async Task TheKpiSnapshot_CountsTheThreeEndUserDevicesOnly()
    {
        IReadOnlyList<KpiSnapshot> written = [];
        Snapshots.Setup(r => r.ExistsForDateAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        Snapshots.Setup(r => r.AddRangeAsync(It.IsAny<IEnumerable<KpiSnapshot>>(), It.IsAny<CancellationToken>()))
            .Callback<IEnumerable<KpiSnapshot>, CancellationToken>((s, _) => written = s.ToList())
            .Returns(Task.CompletedTask);

        await new RecordKpiSnapshotCommandHandler(Hosts.Object, Failures.Object, Paths.Object, Downloads.Object, ForcedRuns.Object, Baselines.Object, Events.Object, Snapshots.Object, new Mock<IUnitOfWork>().Object)
            .Handle(new RecordKpiSnapshotCommand(), CancellationToken.None);

        var byId = written.ToDictionary(s => s.KpiId);
        Assert.All(written, s => Assert.Equal(3, s.Denominator));
        Assert.Equal(0, byId["failures.open_failure_devices"].Numerator);
        // OfflineWindows has one; the server's does not count.
        Assert.Equal(1, byId["patching.os_update_waiting"].Numerator);
        Assert.Equal(0, byId["patching.app_update_waiting"].Numerator);
        Assert.Equal(0, byId["restarts.waiting_over_7_days"].Numerator);
        Assert.Equal(2, byId["reachability.checked_in_24h"].Numerator);
    }

    [Fact]
    public async Task AFleetOfServersOnly_WritesNoSnapshot_AsAnEmptyFleetDoes()
    {
        Snapshots.Setup(r => r.ExistsForDateAsync(It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        Hosts.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[] { _server });

        var count = await new RecordKpiSnapshotCommandHandler(Hosts.Object, Failures.Object, Paths.Object, Downloads.Object, ForcedRuns.Object, Baselines.Object, Events.Object, Snapshots.Object, new Mock<IUnitOfWork>().Object)
            .Handle(new RecordKpiSnapshotCommand(), CancellationToken.None);

        Assert.Equal(0, count);
    }

    [Fact]
    public async Task TheAutonomyPage_CountsTheThreeEndUserDevices_AndNoCauseHoldsTheServer()
    {
        var result = await new GetAutonomyQueryHandler(Hosts.Object, Events.Object, Failures.Object, Paths.Object, Downloads.Object, ForcedRuns.Object, Baselines.Object, Snapshots.Object, AiUsageEmpty())
            .Handle(new GetAutonomyQuery("7d"), CancellationToken.None);

        Assert.Equal(3, result.TotalHosts);
        var fleetKpis = AutonomyKpis.All.Select(k => k.Id).ToHashSet();
        Assert.All(result.Kpis.Where(k => fleetKpis.Contains(k.Id)), k => Assert.Equal(3, k.Denominator));
        // Only OfflineWindows is disconnected with something waiting; the server, five days unseen with updates, is not counted.
        Assert.Equal(1, result.DevicesDelayed);
    }

    [Fact]
    public async Task ACausesDevices_NeverListTheServer()
    {
        var page = await new GetAutonomyCauseDevicesQueryHandler(Hosts.Object, Failures.Object, Paths.Object, Downloads.Object, ForcedRuns.Object, Baselines.Object)
            .Handle(new GetAutonomyCauseDevicesQuery("disconnected", 0, 10, null), CancellationToken.None);

        Assert.Equal(["offline-pc"], page.Items.Select(d => d.Hostname));
    }
}
