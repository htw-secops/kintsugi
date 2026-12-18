using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Autonomy.Queries.GetWindowsUpdateStatus;

public class GetWindowsUpdateStatusQueryHandler : IRequestHandler<GetWindowsUpdateStatusQuery, WindowsUpdateStatusDto>
{
    private readonly IHostRepository _hosts;
    private readonly IWindowsPatchBaselineRepository _baselines;

    public GetWindowsUpdateStatusQueryHandler(IHostRepository hosts, IWindowsPatchBaselineRepository baselines)
    {
        _hosts = hosts;
        _baselines = baselines;
    }

    public async Task<WindowsUpdateStatusDto> Handle(GetWindowsUpdateStatusQuery request, CancellationToken cancellationToken) =>
        WindowsUpdateStatusBuilder.Build(
            await _hosts.GetAllAsync(cancellationToken),
            await _baselines.GetAllAsync(cancellationToken),
            DateTimeOffset.UtcNow);
}
