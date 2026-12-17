using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.UpdateHistory.Queries.GetUpdateHistory;

public class GetUpdateHistoryQueryHandler : IRequestHandler<GetUpdateHistoryQuery, UpdateHistoryDto>
{
    private readonly IHostRepository _hosts;
    private readonly IHostUpdateHistoryRepository _history;
    private readonly IPatchFailureRepository _failures;
    private readonly IHostEventRepository _events;

    public GetUpdateHistoryQueryHandler(
        IHostRepository hosts, IHostUpdateHistoryRepository history, IPatchFailureRepository failures, IHostEventRepository events)
    {
        _hosts = hosts;
        _history = history;
        _failures = failures;
        _events = events;
    }

    public async Task<UpdateHistoryDto> Handle(GetUpdateHistoryQuery request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetByIdAsync(request.HostId, cancellationToken);
        if (host is null || host.DeletedAtUtc is not null)
        {
            throw new NotFoundException($"No host was found with id '{request.HostId}'.");
        }

        var rows = await _history.GetForHostAsync(host.Id, cancellationToken);
        var failure = (await _failures.GetOutstandingForApplicationAsync(host.Id, OperatingSystemUpdateFailure.Windows, cancellationToken)).FirstOrDefault();
        var entries = rows.OrderByDescending(r => r.OccurredUtc).Select(Row).ToList();
        var lastReported = rows.Count == 0 ? (DateTimeOffset?)null : rows.Max(r => r.CreatedAtUtc);
        if (failure is null)
        {
            return new UpdateHistoryDto(host.Id, host.Hostname, entries, lastReported);
        }

        var plan = UpdateHistoryFailureSync.Plan(await _events.GetForHostAsync(host.Id, 500, cancellationToken), failure, DateTimeOffset.UtcNow);
        return new UpdateHistoryDto(
            host.Id, host.Hostname, entries, lastReported,
            Retrying: true,
            AutoRetry: UpdateHistoryFailureSync.RetryCanHelp(failure.Details),
            RetriesUsed: plan.Used,
            MaxRetries: UpdateHistoryFailureSync.MaxRetries,
            NextRetryUtc: plan.Next,
            RetryStopped: plan.Stopped);
    }

    private static UpdateHistoryEntryDto Row(HostUpdateHistoryEntry r)
    {
        var cause = r.Operation == Domain.Enums.UpdateHistoryOperation.Install && UpdateHistoryFailureSync.IsFailure(r.Result)
            ? OperatingSystemUpdateFailure.Explain(OperatingSystemUpdateFailure.Windows, r.ErrorCode ?? string.Empty)
            : null;
        return new UpdateHistoryEntryDto(
            r.OccurredUtc, r.Title, r.Operation.ToString(), r.Result.ToString(), r.ErrorCode,
            cause?.Title, cause?.Explanation, cause?.SuggestedFix);
    }
}
