using System.Text.Json;
using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.Hosts.Commands.CreateHost;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application;

/// <summary>IP-1128: each agent says whether it is on a server, and the server keeps it as <see cref="Host.Role"/>.</summary>
public class HostRoleTests
{
    /// <summary>The agents' own field name (`RegisterHostRequest.is_server`, renamed `isServer`) binds the way the API
    /// reads bodies, and a body without it (macOS, an older agent) binds as null.</summary>
    [Theory]
    [InlineData("""{"hostname":"h","serialNumber":"S1","isServer":true}""", true)]
    [InlineData("""{"hostname":"h","serialNumber":"S1","isServer":false}""", false)]
    [InlineData("""{"hostname":"h","serialNumber":"S1"}""", null)]
    public void TheAgentsJson_BindsIntoTheCommand(string json, bool? expected)
    {
        var command = JsonSerializer.Deserialize<CreateHostCommand>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal(expected, command!.IsServer);
    }

    [Fact]
    public void ANewHost_IsAnEndUserDevice()
    {
        Assert.Equal(HostRole.EndUserDevice, new Host("h", "S1").Role);
    }

    /// <summary>Null keeps the stored role: an old build checking in must not turn a server back into a laptop.</summary>
    [Fact]
    public void NoAnswer_KeepsTheStoredRole()
    {
        var host = new Host("h", "S1");

        host.RecordRole(true);
        host.RecordRole(null);
        Assert.Equal(HostRole.Server, host.Role);

        host.RecordRole(false);
        Assert.Equal(HostRole.EndUserDevice, host.Role);
        host.RecordRole(null);
        Assert.Equal(HostRole.EndUserDevice, host.Role);
    }

    /// <summary>On the wire by name, which is what host_mapper.dart reads.</summary>
    [Fact]
    public void TheDto_CarriesTheRoleByName()
    {
        var host = new Host("h", "S1");
        host.RecordRole(true);

        var dto = HostDto.FromEntity(host);
        var json = JsonSerializer.Serialize(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        Assert.Equal(HostRole.Server, dto.Role);
        Assert.Equal("Server", JsonDocument.Parse(json).RootElement.GetProperty("role").GetString());
        Assert.Equal(
            "EndUserDevice",
            JsonDocument.Parse(JsonSerializer.Serialize(HostDto.FromEntity(new Host("h", "S2")), new JsonSerializerOptions(JsonSerializerDefaults.Web)))
                .RootElement.GetProperty("role").GetString());
    }

    [Fact]
    public async Task TheCheckIn_SetsTheRoleForANewHostAndAnExistingOne_AndAMissingAnswerLeavesItAlone()
    {
        Host? added = null;
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.AddAsync(It.IsAny<Host>(), It.IsAny<CancellationToken>()))
            .Callback<Host, CancellationToken>((h, _) => added = h);
        var failures = new Mock<IPatchFailureRepository>();
        failures.Setup(r => r.GetOutstandingForHostAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var handler = new CreateHostCommandHandler(hosts.Object, Mock.Of<IUnitOfWork>(), Mock.Of<ICheckInLoadBalancer>(), failures.Object, Mock.Of<IRestartPolicyRepository>(), CheckInDoubles.Baselines(), Mock.Of<ILocationSettingsRepository>());

        var created = await handler.Handle(new CreateHostCommand("h", "S1", IsServer: true), CancellationToken.None);
        hosts.Setup(r => r.GetBySerialNumberAsync("S1", It.IsAny<CancellationToken>())).ReturnsAsync(added);
        var silent = await handler.Handle(new CreateHostCommand("h", "S1"), CancellationToken.None);
        var workstation = await handler.Handle(new CreateHostCommand("h", "S1", IsServer: false), CancellationToken.None);

        Assert.Equal(HostRole.Server, created.Host.Role);
        Assert.Equal(HostRole.Server, silent.Host.Role);
        Assert.Equal(HostRole.EndUserDevice, workstation.Host.Role);
        Assert.Equal(HostRole.EndUserDevice, added!.Role);
    }

    /// <summary>The unchanged path: a host whose agent never says (every Mac) is created as, and stays, an end-user device.</summary>
    [Fact]
    public async Task AHostThatNeverSays_IsAnEndUserDevice()
    {
        var hosts = new Mock<IHostRepository>();
        var handler = new CreateHostCommandHandler(hosts.Object, Mock.Of<IUnitOfWork>(), Mock.Of<ICheckInLoadBalancer>(), Mock.Of<IPatchFailureRepository>(), Mock.Of<IRestartPolicyRepository>(), CheckInDoubles.Baselines(), Mock.Of<ILocationSettingsRepository>());

        var created = await handler.Handle(new CreateHostCommand("mac", "S3", OperatingSystem: "macOS 15.0"), CancellationToken.None);

        Assert.Equal(HostRole.EndUserDevice, created.Host.Role);
    }
}
