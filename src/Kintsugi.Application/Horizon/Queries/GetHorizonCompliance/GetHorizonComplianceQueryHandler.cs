using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Horizon.Queries.GetHorizonCompliance;

public class GetHorizonComplianceQueryHandler : IRequestHandler<GetHorizonComplianceQuery, IReadOnlyList<HorizonComplianceRow>>
{
    private readonly IHostRepository _hostRepository;
    private readonly IWindowsPatchBaselineRepository _baselineRepository;
    private readonly ISnipeItAssetSnapshotRepository? _snipe;

    public GetHorizonComplianceQueryHandler(IHostRepository hostRepository, IWindowsPatchBaselineRepository baselineRepository, ISnipeItAssetSnapshotRepository? snipe = null)
    {
        _snipe = snipe;
        _hostRepository = hostRepository;
        _baselineRepository = baselineRepository;
    }

    public async Task<IReadOnlyList<HorizonComplianceRow>> Handle(GetHorizonComplianceQuery request, CancellationToken cancellationToken)
    {
        // End-user devices only (IP-1129): the board's Windows compliance figure is the fleet's, and a server is
        // patched on its own terms. See Hosts.FleetFigures.
        var hosts = Hosts.FleetFigures.EndUserDevices(await _hostRepository.GetAllAsync(cancellationToken));

        // Stock waiting for a wipe or disposal is nobody's PC and is not in the figure (IP-1343).
        if (_snipe is not null)
        {
            var membership = Hosts.FleetMembershipRules.Map(hosts, await _snipe.GetAllAsync(cancellationToken));
            hosts = hosts.Where(h => membership[h.Id] != Hosts.FleetMembership.StockRetiring).ToList();
        }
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
