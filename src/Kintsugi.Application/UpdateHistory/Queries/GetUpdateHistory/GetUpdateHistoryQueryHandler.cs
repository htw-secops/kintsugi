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

    public GetUpdateHistoryQueryHandler(IHostRepository hosts, IHostUpdateHistoryRepository history, IPatchFailureRepository failures)
    {
        _hosts = hosts;
        _history = history;
        _failures = failures;
    }

    public async Task<UpdateHistoryDto> Handle(GetUpdateHistoryQuery request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetByIdAsync(request.HostId, cancellationToken);
        if (host is null || host.DeletedAtUtc is not null)
        {
            throw new NotFoundException($"No host was found with id '{request.HostId}'.");
        }

        var rows = await _history.GetForHostAsync(host.Id, cancellationToken);
        var retrying = (await _failures.GetOutstandingForApplicationAsync(host.Id, OperatingSystemUpdateFailure.Windows, cancellationToken)).Count > 0;
        return new UpdateHistoryDto(
            host.Id,
            host.Hostname,
            rows.OrderByDescending(r => r.OccurredUtc).Select(Row).ToList(),
            rows.Count == 0 ? null : rows.Max(r => r.CreatedAtUtc),
            retrying);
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
