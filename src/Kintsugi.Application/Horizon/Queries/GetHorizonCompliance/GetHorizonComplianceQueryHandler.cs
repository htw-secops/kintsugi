using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Horizon.Queries.GetHorizonCompliance;

public class GetHorizonComplianceQueryHandler : IRequestHandler<GetHorizonComplianceQuery, IReadOnlyList<HorizonComplianceRow>>
{
    private readonly IHostRepository _hostRepository;
    private readonly IWindowsPatchBaselineRepository _baselineRepository;

    public GetHorizonComplianceQueryHandler(IHostRepository hostRepository, IWindowsPatchBaselineRepository baselineRepository)
    {
        _hostRepository = hostRepository;
        _baselineRepository = baselineRepository;
    }

    public async Task<IReadOnlyList<HorizonComplianceRow>> Handle(GetHorizonComplianceQuery request, CancellationToken cancellationToken)
    {
        // End-user devices only (IP-1129): the board's Windows compliance figure is the fleet's, and a server is
        // patched on its own terms. See Hosts.FleetFigures.
        var hosts = Hosts.FleetFigures.EndUserDevices(await _hostRepository.GetAllAsync(cancellationToken));
        var baselines = await _baselineRepository.GetAllAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;

        return hosts
            .OrderBy(h => h.SerialNumber, StringComparer.Ordinal)
            .Select(h => new HorizonComplianceRow(
                h.SerialNumber,
                h.Hostname,
                h.OperatingSystemVersionId,
                Hosts.WindowsPatchCompliance.Of(h.OperatingSystem, h.OperatingSystemVersionId, h.LastSeenUtc, baselines, now, h.RestartRequiredSinceUtc is not null, h.WuScanUpdatesFound, h.WuScanAtUtc)?.State,
                h.RestartRequiredSinceUtc is not null,
                h.LastSeenUtc))
            .ToList();
    }
}
