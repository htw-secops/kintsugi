using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Remediation;
using Kintsugi.Application.Remediation.Commands;
using Kintsugi.Application.Remediation.Queries;
using Kintsugi.Application.ScriptApproval.Commands.ImportApprovedScriptsFromSource;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using MediatR;
using Moq;

namespace Kintsugi.Tests.Application.Remediation;

public class RunRemediationCheckCommandHandlerTests
{
    private readonly Mock<ISender> _sender = new();
    private readonly Mock<IRemediationRepository> _repo = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly List<RemediationTaskState> _states = [];
    private RemediationCheck? _check;
    private RemediationDto _board = new([], DateTimeOffset.UtcNow.AddHours(1));

    public RunRemediationCheckCommandHandlerTests()
    {
        _sender.Setup(s => s.Send(It.IsAny<GetRemediationQuery>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => _board);
        _repo.Setup(r => r.GetCheckAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _check);
        _repo.Setup(r => r.AddCheckAsync(It.IsAny<RemediationCheck>(), It.IsAny<CancellationToken>()))
            .Callback<RemediationCheck, CancellationToken>((c, _) => _check = c).Returns(Task.CompletedTask);
        _repo.Setup(r => r.GetByKeyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string k, CancellationToken _) => _states.FirstOrDefault(s => s.Key == k));
        _repo.Setup(r => r.AddAsync(It.IsAny<RemediationTaskState>(), It.IsAny<CancellationToken>()))
            .Callback<RemediationTaskState, CancellationToken>((s, _) => _states.Add(s)).Returns(Task.CompletedTask);
    }

    private static RemediationTaskDto OpenTask(string key, string status = "open") =>
        new(key, "now", "kev", "Update " + key, "", "", "", "patch", status, null, null, null, false);

    private Task<RemediationCheckResultDto> Run() =>
        new RunRemediationCheckCommandHandler(_sender.Object, _repo.Object, _unitOfWork.Object)
            .Handle(new RunRemediationCheckCommand(), CancellationToken.None);

    [Fact]
    public async Task TheFirstCheckOnlyRecordsWhatIsOpen()
    {
        _board = _board with { Tasks = [OpenTask("app:chrome")] };

        var result = await Run();

        Assert.Equal(0, result.Closed);
        Assert.NotNull(_check);
        Assert.Empty(_states);
    }

    [Fact]
    public async Task ATaskThatWasOpenAndHasGoneIsClosedByTheCheck()
    {
        _board = _board with { Tasks = [OpenTask("app:chrome"), OpenTask("app:zoom")] };
        await Run();
        _board = _board with { Tasks = [OpenTask("app:zoom")] };

        var result = await Run();

        Assert.Equal(1, result.Closed);
        var state = Assert.Single(_states);
        Assert.Equal(("app:chrome", RemediationTaskStatus.Done, RemediationTasks.CheckOwner), (state.Key, state.Status, state.Owner));
        // Closed once: the same board a third time closes nothing more.
        Assert.Equal(0, (await Run()).Closed);
    }

    [Fact]
    public async Task APersonWhoStartedItStaysItsOwner()
    {
        _board = _board with { Tasks = [OpenTask("app:chrome")] };
        await Run();
        var started = RemediationTaskState.Create("app:chrome", "Update Chrome", "kev");
        started.Start("Sam", DateTimeOffset.UtcNow);
        _states.Add(started);
        _board = _board with { Tasks = [] };

        await Run();

        Assert.Equal(("Sam", RemediationTaskStatus.Done), (started.Owner, started.Status));
    }

    [Fact]
    public async Task AnUnavailableDeviceCountIsNotEvidenceThatTheProblemIsGone()
    {
        _board = _board with { Tasks = [OpenTask("devices:kev")] };
        await Run();
        _board = new RemediationDto([], null);   // no verified KEV count, so the task is missing for lack of data

        var result = await Run();

        Assert.Equal(0, result.Closed);
        Assert.Empty(_states);
        // ...and it is still remembered as open, so it closes once a reading shows it gone.
        _board = new RemediationDto([], DateTimeOffset.UtcNow.AddHours(1));
        Assert.Equal(1, (await Run()).Closed);
    }

    [Fact]
    public async Task AnUnreadableApprovalRepositoryDoesNotStopTheCheck()
    {
        _sender.Setup(s => s.Send(It.IsAny<ImportApprovedScriptsFromSourceCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("not set up"));

        var result = await Run();

        Assert.Equal("not set up", result.ImportNote);
        Assert.NotNull(_check);
    }
}
