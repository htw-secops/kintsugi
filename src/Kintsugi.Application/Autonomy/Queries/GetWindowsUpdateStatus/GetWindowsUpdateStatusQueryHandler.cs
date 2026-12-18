using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Autonomy.Queries.GetWindowsUpdateStatus;

public class GetWindowsUpdateStatusQueryHandler : IRequestHandler<GetWindowsUpdateStatusQuery, WindowsUpdateStatusDto>
{
    private readonly IHostRepository _hosts;
    private readonly IWindowsPatchBaselineRepository _baselines;
    private readonly IPatchFailureRepository _failures;
    private readonly IHostEventRepository _events;

    public GetWindowsUpdateStatusQueryHandler(
        IHostRepository hosts, IWindowsPatchBaselineRepository baselines, IPatchFailureRepository failures, IHostEventRepository events)
    {
        _hosts = hosts;
        _baselines = baselines;
        _failures = failures;
        _events = events;
    }

    public async Task<WindowsUpdateStatusDto> Handle(GetWindowsUpdateStatusQuery request, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var failing = (await _failures.GetAllOutstandingAsync(cancellationToken))
            .Where(f => f.ApplicationName == OperatingSystemUpdateFailure.Windows)
            .Select(f => f.HostId)
            .ToHashSet();
        // shortcut: the newest 50000 events of the day, all kinds; a busier fleet would need a query by kind. Fine at a few thousand PCs.
        var updated = (await _events.GetEventsSinceAsync(now.AddHours(-24), 50000, cancellationToken))
            .Where(e => e.Kind == HostEventKind.OperatingSystemPatched)
            .Select(e => e.HostId)
            .ToHashSet();

        return WindowsUpdateStatusBuilder.Build(
            await _hosts.GetAllAsync(cancellationToken), await _baselines.GetAllAsync(cancellationToken), now, failing, updated);
    }
}
