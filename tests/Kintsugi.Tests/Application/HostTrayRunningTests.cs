using System.Text.Json;
using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.Hosts.Commands.CreateHost;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.Application;

/// <summary>IP-994: a Windows PC whose signed-in user has no tray app stops reading as healthy.</summary>
public class HostTrayRunningTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The Windows agent's own field name (`service::RegisterHostRequest`) binds the way the API reads bodies.</summary>
    [Theory]
    [InlineData("""{"hostname":"h","serialNumber":"S1","trayRunning":false}""", false)]
    [InlineData("""{"hostname":"h","serialNumber":"S1","trayRunning":true}""", true)]
    [InlineData("""{"hostname":"h","serialNumber":"S1"}""", null)]
    public void TheAgentsJson_BindsIntoTheCommand(string json, bool? expected)
    {
        var command = JsonSerializer.Deserialize<CreateHostCommand>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal(expected, command!.TrayRunning);
    }

    /// <summary>A check-in with nobody signed in, or from an agent that does not report it, keeps the last answer.</summary>
    [Fact]
    public void NoAnswer_KeepsTheLastOne()
    {
        var host = new Host("h", "S1");
        Assert.Null(host.TrayRunning);

        host.RecordTrayRunning(false);
        host.RecordTrayRunning(null);
        Assert.False(host.TrayRunning);

        host.RecordTrayRunning(true);
        Assert.True(host.TrayRunning);
    }

    [Fact]
    public void AMissingTray_IsPending_AndUnknownIsNot()
    {
        Assert.Equal(("Pending", HostStanding.NoTrayApp), HostStanding.Of(0, AgentUpdateState.Current, Now, Now, trayRunning: false));
        Assert.Equal(("Healthy", (string?)null), HostStanding.Of(0, AgentUpdateState.Current, Now, Now, trayRunning: true));
        Assert.Equal(("Healthy", (string?)null), HostStanding.Of(0, AgentUpdateState.Current, Now, Now, trayRunning: null));
        // A failed patch still outranks it, as it does every amber reason.
        Assert.Equal(("Problem", "1 failed patch"), HostStanding.Of(1, AgentUpdateState.Current, Now, Now, trayRunning: false));
        Assert.Equal(("Pending", $"Agent behind, {HostStanding.NoTrayApp}"), HostStanding.Of(0, AgentUpdateState.Behind, Now, Now, trayRunning: false));
    }

    [Fact]
    public void TheDto_CarriesItAndReadsPending()
    {
        var host = new Host("h", "S1");
        host.RecordHeartbeat(Kintsugi.Domain.Enums.HostStatus.Online);
        host.RecordTrayRunning(false);

        var dto = HostDto.FromEntity(host);

        Assert.False(dto.TrayRunning);
        Assert.Equal(HostStanding.Pending, dto.Health);
        Assert.Equal(HostStanding.NoTrayApp, dto.HealthReason);
    }

    [Fact]
    public async Task TheCheckIn_RecordsItForANewHostAndAnExistingOne()
    {
        Host? added = null;
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.AddAsync(It.IsAny<Host>(), It.IsAny<CancellationToken>()))
            .Callback<Host, CancellationToken>((h, _) => added = h);
        var handler = new CreateHostCommandHandler(hosts.Object, Mock.Of<IUnitOfWork>(), Mock.Of<ICheckInLoadBalancer>(), Mock.Of<IPatchFailureRepository>(), Mock.Of<IRestartPolicyRepository>(), CheckInDoubles.Baselines(), Mock.Of<ILocationSettingsRepository>());

        var created = await handler.Handle(new CreateHostCommand("h", "S1", TrayRunning: false), CancellationToken.None);
        hosts.Setup(r => r.GetBySerialNumberAsync("S1", It.IsAny<CancellationToken>())).ReturnsAsync(added);
        var unknown = await handler.Handle(new CreateHostCommand("h", "S1"), CancellationToken.None);
        var back = await handler.Handle(new CreateHostCommand("h", "S1", TrayRunning: true), CancellationToken.None);

        Assert.False(created.Host.TrayRunning);
        Assert.False(unknown.Host.TrayRunning);
        Assert.True(back.Host.TrayRunning);
    }
}
