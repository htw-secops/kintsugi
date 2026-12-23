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
        var updated = await _events.GetHostIdsWithEventSinceAsync(HostEventKind.OperatingSystemPatched, now.AddHours(-24), cancellationToken);

        return WindowsUpdateStatusBuilder.Build(
            await _hosts.GetAllAsync(cancellationToken), await _baselines.GetAllAsync(cancellationToken), now, failing, updated);
    }
}
