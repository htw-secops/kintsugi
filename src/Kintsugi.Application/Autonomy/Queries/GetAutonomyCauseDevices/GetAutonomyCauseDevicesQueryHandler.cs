using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Autonomy.Queries.GetAutonomyCauseDevices;

public class GetAutonomyCauseDevicesQueryHandler : IRequestHandler<GetAutonomyCauseDevicesQuery, AutonomyDevicesPageDto>
{
    private readonly IHostRepository _hosts;
    private readonly IPatchFailureRepository _failures;
    private readonly IUpgradePathRepository _upgradePaths;
    private readonly Vulnerabilities.HostVendorVerdictReader? _verdicts;
    private readonly IHostUpdateDownloadRepository _downloads;
    private readonly IForcedPatchRunRepository _forcedRuns;
    private readonly IWindowsPatchBaselineRepository _baselines;

    private readonly IFalconRepairRouteRepository? _falconRoutes;
    private readonly FleetHygieneReader? _hygieneReader;

    public GetAutonomyCauseDevicesQueryHandler(IHostRepository hosts, IPatchFailureRepository failures, IUpgradePathRepository upgradePaths, IHostUpdateDownloadRepository downloads, IForcedPatchRunRepository forcedRuns, IWindowsPatchBaselineRepository baselines, IFalconRepairRouteRepository? falconRoutes = null,
        Vulnerabilities.HostVendorVerdictReader? verdicts = null, FleetHygieneReader? hygieneReader = null)
    {
        _hygieneReader = hygieneReader;
        _falconRoutes = falconRoutes;
        _verdicts = verdicts;
        _hosts = hosts;
        _failures = failures;
        _upgradePaths = upgradePaths;
        _downloads = downloads;
        _forcedRuns = forcedRuns;
        _baselines = baselines;
    }

    public async Task<AutonomyDevicesPageDto> Handle(GetAutonomyCauseDevicesQuery request, CancellationToken cancellationToken)
    {
        var inputs = await AutonomyInputs.LoadAsync(_hosts, _failures, _upgradePaths, _downloads, _forcedRuns, _baselines, cancellationToken, null, _falconRoutes, _verdicts, _hygieneReader);
        var cause = inputs.Causes(DateTimeOffset.UtcNow).FirstOrDefault(c => c.Key == request.Key)
            ?? throw new NotFoundException($"No cause '{request.Key}' is holding patching up.");

        var matching = string.IsNullOrWhiteSpace(request.Search)
            ? cause.Devices
            : cause.Devices.Where(d => d.Hostname.Contains(request.Search.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();

        return new AutonomyDevicesPageDto(
            matching.Count,
            matching.Skip(request.Skip).Take(request.Take)
                .Select(d => new AutonomyDeviceDto(d.HostId, d.Hostname, d.Detail, d.Connected, d.PatchNowEligible))
                .ToList());
    }
}
