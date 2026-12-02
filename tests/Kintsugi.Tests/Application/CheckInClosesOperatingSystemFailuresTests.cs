using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts.Commands.CreateHost;
using Kintsugi.Application.RestartPolicy;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Tests.Application;

/// <summary>A check-in whose own search found nothing pending closes the host's OS update failures (CreateHostCommandHandler).</summary>
public class CheckInClosesOperatingSystemFailuresTests
{
    private static readonly DateTimeOffset Failed = new(2026, 11, 29, 3, 18, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(false, PatchFailureResolution.FalsePositiveAutoResolved)]
    [InlineData(true, PatchFailureResolution.Outstanding)]
    [InlineData(null, PatchFailureResolution.Outstanding)]
    public async Task OnlyAnExplicitNothingPending_ClosesTheWindowsFailure(bool? available, PatchFailureResolution expected)
    {
        var host = new Host("h", "S1");
        var windows = PatchFailure.Open(host.Id, "Windows", null, null, null,
            "download result code 4, 0x8024001E: Windows 11, version 26H2", Failed);
        var application = PatchFailure.Open(host.Id, "PDF Architect 9", "pm:winget", "9.0", "9.1", "0x8A150114", Failed);

        await CheckIn(host, available, windows, application);

        Assert.Equal(expected, windows.Resolution);
        Assert.Equal(PatchFailureResolution.Outstanding, application.Resolution);
    }

    [Fact]
    public async Task MacOsAndLinuxFailuresCloseTheSameWay()
    {
        var host = new Host("h", "S1");
        var macOs = PatchFailure.Open(host.Id, "macOS", null, null, null, "could not download", Failed);
        var linux = PatchFailure.Open(host.Id, "Linux", null, null, null, "could not get lock", Failed);

        await CheckIn(host, false, macOs, linux);

        Assert.Equal(PatchFailureResolution.FalsePositiveAutoResolved, macOs.Resolution);
        Assert.Equal(PatchFailureResolution.FalsePositiveAutoResolved, linux.Resolution);
    }

    private static async Task CheckIn(Host host, bool? available, params PatchFailure[] outstanding)
    {
        var hosts = new Mock<IHostRepository>();
        hosts.Setup(r => r.GetBySerialNumberAsync("S1", It.IsAny<CancellationToken>())).ReturnsAsync(host);
        var failures = new Mock<IPatchFailureRepository>();
        failures.Setup(r => r.GetOutstandingForHostAsync(host.Id, It.IsAny<CancellationToken>())).ReturnsAsync(outstanding);
        var handler = new CreateHostCommandHandler(hosts.Object, Mock.Of<IUnitOfWork>(), Mock.Of<ICheckInLoadBalancer>(), failures.Object, Mock.Of<IRestartPolicyRepository>());

        await handler.Handle(new CreateHostCommand(host.Hostname, "S1", OperatingSystemUpdateAvailable: available), CancellationToken.None);
    }
}
