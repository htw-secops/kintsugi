using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.Application;

/// <summary>Fakes for the four Coverage dependencies of the Hosts list (IP-1320): by default nothing is held, so a host
/// carries no CrowdStrike cloud view and no Snipe-IT status.</summary>
internal static class CoverageTestSupport
{
    public static IFalconDeviceRepository Devices(params FalconDevice[] devices)
    {
        var repository = new Mock<IFalconDeviceRepository>();
        repository.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(devices);
        return repository.Object;
    }

    public static IFalconSettingsRepository FalconSettings(FalconSettings? settings = null)
    {
        var repository = new Mock<IFalconSettingsRepository>();
        repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(settings);
        return repository.Object;
    }

    public static ISnipeItAssetSnapshotRepository SnipeAssets(params SnipeItAssetSnapshot[] assets)
    {
        var repository = new Mock<ISnipeItAssetSnapshotRepository>();
        repository.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(assets);
        return repository.Object;
    }

    public static ISnipeItSettingsRepository SnipeSettings(SnipeItSettings? settings = null)
    {
        var repository = new Mock<ISnipeItSettingsRepository>();
        repository.Setup(r => r.GetAsync(It.IsAny<CancellationToken>())).ReturnsAsync(settings);
        return repository.Object;
    }
}
