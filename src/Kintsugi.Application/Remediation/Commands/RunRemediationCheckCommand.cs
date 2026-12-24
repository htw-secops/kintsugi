using System.Text.Json;
using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Remediation.Queries;
using Kintsugi.Application.ScriptApproval.Commands.ImportApprovedScriptsFromSource;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Remediation.Commands;

/// <summary>How often the check runs by itself. The Remediation screen says "next check" from this.</summary>
public static class RemediationCheckSchedule
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(3);
}

/// <summary>
/// The check: read the approval repository (so a merged script is on this server), work out the tasks, and close the
/// ones that were open at the last check and are gone now. It runs every three hours and when an administrator
/// presses "Check now", because a script can be approved at any moment.
/// </summary>
public record RunRemediationCheckCommand : IRequest<RemediationCheckResultDto>;

/// <param name="Closed">Tasks closed because the problem is gone.</param>
/// <param name="ImportNote">Why the approval repository was not read, or null when it was.</param>
public record RemediationCheckResultDto(DateTimeOffset CheckedUtc, int Closed, string? ImportNote);

public class RunRemediationCheckCommandHandler : IRequestHandler<RunRemediationCheckCommand, RemediationCheckResultDto>
{
    /// <summary>The key that stands for "the exploited-CVE device count": it is missing from a board when the count is
    /// unavailable, which says nothing about the problem, so it is never closed on that evidence.</summary>
    private const string DevicesKey = "devices:kev";

    private record OpenTask(string Key, string Title, string Kind);

    private readonly ISender _sender;
    private readonly IRemediationRepository _states;
    private readonly IUnitOfWork _unitOfWork;

    public RunRemediationCheckCommandHandler(ISender sender, IRemediationRepository states, IUnitOfWork unitOfWork)
    {
        _sender = sender;
        _states = states;
        _unitOfWork = unitOfWork;
    }

    public async Task<RemediationCheckResultDto> Handle(RunRemediationCheckCommand request, CancellationToken cancellationToken)
    {
        string? importNote = null;
        try
        {
            await _sender.Send(new ImportApprovedScriptsFromSourceCommand(), cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            // Not set up, or unreadable: the same words Upgrade Scripts shows. The tasks are still worth checking.
            importNote = ex.Message;
        }

        var board = await _sender.Send(new GetRemediationQuery(), cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var previous = await _states.GetCheckAsync(cancellationToken);
        var before = previous is null
            ? new List<OpenTask>()
            : JsonSerializer.Deserialize<List<OpenTask>>(previous.OpenTasksJson) ?? new List<OpenTask>();

        var present = board.Tasks.Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
        var devicesUnknown = board.DevicesValidUntilUtc is null;
        var closed = 0;

        foreach (var task in before.Where(t => !present.Contains(t.Key) && !(devicesUnknown && t.Key == DevicesKey)))
        {
            var state = await _states.GetByKeyAsync(task.Key, cancellationToken);
            if (state is null)
            {
                state = RemediationTaskState.Create(task.Key, task.Title, task.Kind);
                await _states.AddAsync(state, cancellationToken);
            }
            else if (state.Status == Domain.Enums.RemediationTaskStatus.Done)
            {
                continue;
            }

            // A person who started it stays its owner; a task nobody had started is the check's.
            state.MarkDone(state.Owner is null ? RemediationTasks.CheckOwner : null, now);
            closed++;
        }

        var open = board.Tasks.Where(t => t.Status != "done").Select(t => new OpenTask(t.Key, t.Title, t.Kind)).ToList();
        if (devicesUnknown && before.FirstOrDefault(t => t.Key == DevicesKey) is { } kept && open.All(t => t.Key != DevicesKey))
        {
            open.Add(kept);
        }

        var json = JsonSerializer.Serialize(open);
        if (previous is null)
        {
            await _states.AddCheckAsync(RemediationCheck.Create(now, json), cancellationToken);
        }
        else
        {
            previous.Record(now, json);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return new RemediationCheckResultDto(now, closed, importNote);
    }
}
