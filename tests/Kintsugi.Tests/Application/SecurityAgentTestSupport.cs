using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.Application;

/// <summary>Fakes for the two security agent dependencies of the Hosts list.</summary>
internal static class SecurityAgentTestSupport
{
    /// <summary>A repository holding these rows and device id changes; no argument means an empty one.</summary>
    public static ISecurityAgentRepository Repository(IReadOnlyList<HostSecurityAgent>? rows = null, IReadOnlyList<(Guid, string)>? changed = null, IReadOnlyList<HostSecurityAgentDeviceId>? deviceIds = null)
    {
        var repository = new Mock<ISecurityAgentRepository>();
        repository.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(rows ?? []);
        repository.Setup(r => r.GetAllDeviceIdsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(deviceIds ?? []);
        repository.Setup(r => r.GetChangedDeviceIdsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(changed ?? []);
        return repository.Object;
    }

    /// <summary>Expects these providers on every platform; no argument means nothing is expected.</summary>
    public static ISecurityAgentExpectations Expecting(params string[] providers)
    {
        var expectations = new Mock<ISecurityAgentExpectations>();
        expectations.Setup(e => e.ExpectedFor(It.IsAny<string>())).Returns(providers);
        return expectations.Object;
    }
}
