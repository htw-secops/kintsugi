using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Autonomy.Queries.GetSystemUpdateStatus;

public class GetSystemUpdateStatusQueryHandler : IRequestHandler<GetSystemUpdateStatusQuery, SystemUpdateStatusDto>
{
    private readonly IHostRepository _hosts;
    private readonly IPatchFailureRepository _failures;
    private readonly IHostEventRepository _events;

    public GetSystemUpdateStatusQueryHandler(IHostRepository hosts, IPatchFailureRepository failures, IHostEventRepository events)
    {
        _hosts = hosts;
        _failures = failures;
        _events = events;
    }

    public async Task<SystemUpdateStatusDto> Handle(GetSystemUpdateStatusQuery request, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var failing = (await _failures.GetAllOutstandingAsync(cancellationToken))
            .Where(f => f.ApplicationName == request.System)
            .Select(f => f.HostId)
            .ToHashSet();
        var updated = await _events.GetHostIdsWithEventSinceAsync(HostEventKind.OperatingSystemPatched, now.AddHours(-24), cancellationToken);

        return SystemUpdateStatusBuilder.Build(request.System, await _hosts.GetAllAsync(cancellationToken), now, failing, updated);
    }
}
