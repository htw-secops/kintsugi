using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.UpdateHistory.Queries.GetUpdateHistory;

public class GetUpdateHistoryQueryHandler : IRequestHandler<GetUpdateHistoryQuery, UpdateHistoryDto>
{
    private readonly IHostRepository _hosts;
    private readonly IHostUpdateHistoryRepository _history;

    public GetUpdateHistoryQueryHandler(IHostRepository hosts, IHostUpdateHistoryRepository history)
    {
        _hosts = hosts;
        _history = history;
    }

    public async Task<UpdateHistoryDto> Handle(GetUpdateHistoryQuery request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetByIdAsync(request.HostId, cancellationToken);
        if (host is null || host.DeletedAtUtc is not null)
        {
            throw new NotFoundException($"No host was found with id '{request.HostId}'.");
        }

        var rows = await _history.GetForHostAsync(host.Id, cancellationToken);
        return new UpdateHistoryDto(
            host.Id,
            host.Hostname,
            rows.OrderByDescending(r => r.OccurredUtc)
                .Select(r => new UpdateHistoryEntryDto(r.OccurredUtc, r.Title, r.Operation.ToString(), r.Result.ToString(), r.ErrorCode))
                .ToList(),
            rows.Count == 0 ? null : rows.Max(r => r.CreatedAtUtc));
    }
}
