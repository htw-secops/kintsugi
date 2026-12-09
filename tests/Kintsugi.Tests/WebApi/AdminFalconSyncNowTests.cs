using MediatR;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.VulnerabilitySources.Commands.SyncKevFindings;
using Kintsugi.Application.VulnerabilitySources.Commands.UpdateFalconSettings;
using Kintsugi.WebApi.Controllers;
using Kintsugi.WebApi.VulnerabilitySources;

namespace Kintsugi.Tests.WebApi;

/// <summary>The Falcon card's "Sync now": one sync at a time (409 otherwise), the gate always released, and a hung Falcon
/// answered with a reason.</summary>
public class AdminFalconSyncNowTests
{
    private readonly Mock<ISender> _sender = new();
    private readonly KevSyncGate _gate = new();

    private AdminFalconSettingsController Controller()
    {
        _sender.Setup(s => s.Send(It.IsAny<SyncKevFindingsCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KevSyncResult(0, 0, 0, []));
        return new AdminFalconSettingsController(_sender.Object, _gate);
    }

    [Fact]
    public async Task ASyncAlreadyRunning_Is409_AndRunsNothing()
    {
        var controller = Controller();
        await _gate.Lock.WaitAsync();

        await Assert.ThrowsAsync<ConflictException>(() => controller.SyncNow(CancellationToken.None));

        _sender.Verify(s => s.Send(It.IsAny<SyncKevFindingsCommand>(), It.IsAny<CancellationToken>()), Times.Never);
        // The caller's own hold is untouched: the refused press must not release it.
        Assert.Equal(0, _gate.Lock.CurrentCount);
    }

    [Fact]
    public async Task ASyncThatWorks_ReleasesTheGate_SoTheNextOneRuns()
    {
        var controller = Controller();

        await controller.SyncNow(CancellationToken.None);
        await controller.SyncNow(CancellationToken.None);

        _sender.Verify(s => s.Send(It.IsAny<SyncKevFindingsCommand>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        Assert.Equal(1, _gate.Lock.CurrentCount);
    }

    [Fact]
    public async Task ASyncThatThrows_ReleasesTheGate()
    {
        var controller = Controller();
        _sender.Setup(s => s.Send(It.IsAny<SyncKevFindingsCommand>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => controller.SyncNow(CancellationToken.None));

        Assert.Equal(1, _gate.Lock.CurrentCount);
    }

    [Fact]
    public async Task ADeadlineThatEndsTheRun_Is504WithAReason_NotAnException()
    {
        var controller = Controller();
        // The server's own deadline cancels a token the caller did not cancel.
        _sender.Setup(s => s.Send(It.IsAny<SyncKevFindingsCommand>(), It.IsAny<CancellationToken>())).ThrowsAsync(new OperationCanceledException());

        var result = await controller.SyncNow(CancellationToken.None);

        var problem = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(504, problem.StatusCode);
        Assert.Contains("did not answer", Assert.IsType<ProblemDetails>(problem.Value).Detail);
        Assert.Equal(1, _gate.Lock.CurrentCount);
    }
}
