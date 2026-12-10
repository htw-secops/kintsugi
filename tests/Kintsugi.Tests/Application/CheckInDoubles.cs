using Moq;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Tests.Application;

/// <summary>What <c>CreateHostCommandHandler</c> needs beside the repositories each test sets up itself.</summary>
internal static class CheckInDoubles
{
    /// <summary>The Windows patch baselines the check-in judges <c>WindowsNoLongerServiced</c> by; none unless given.</summary>
    public static IWindowsPatchBaselineRepository Baselines(params WindowsPatchBaseline[] baselines)
    {
        var repository = new Mock<IWindowsPatchBaselineRepository>();
        repository.Setup(r => r.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync(baselines);
        return repository.Object;
    }
}
