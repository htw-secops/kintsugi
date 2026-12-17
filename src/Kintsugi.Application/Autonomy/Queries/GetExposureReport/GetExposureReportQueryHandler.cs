using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts;

namespace Kintsugi.Application.Autonomy.Queries.GetExposureReport;

/// <summary>
/// Reads what the KEV backlog reads (<see cref="HostCveExposure.LoadOpenExploitedAsync"/>), so the two never disagree,
/// then adds each CVE's own dates from its row, Kintsugi's first-seen date from <c>HostKevExposure</c>, and the recorded
/// daily counts for the estimate.
/// </summary>
public class GetExposureReportQueryHandler : IRequestHandler<GetExposureReportQuery, ExposureReportDto>
{
    private readonly IHostRepository _hosts;
    private readonly IUpgradePathRepository _upgradePaths;
    private readonly IVulnerabilityRepository _vulnerabilities;
    private readonly IInstalledPackageRepository _installedPackages;
    private readonly IKevBacklogSnapshotRepository _snapshots;
    private readonly IKevExposureRepository _exposures;
    private readonly ICveTreatmentRepository _treatments;

    public GetExposureReportQueryHandler(
        IHostRepository hosts,
        IUpgradePathRepository upgradePaths,
        IVulnerabilityRepository vulnerabilities,
        IInstalledPackageRepository installedPackages,
        IKevBacklogSnapshotRepository snapshots,
        IKevExposureRepository exposures,
        ICveTreatmentRepository treatments)
    {
        _hosts = hosts;
        _upgradePaths = upgradePaths;
        _vulnerabilities = vulnerabilities;
        _installedPackages = installedPackages;
        _snapshots = snapshots;
        _exposures = exposures;
        _treatments = treatments;
    }

    public async Task<ExposureReportDto> Handle(GetExposureReportQuery request, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var hosts = await _hosts.GetAllAsync(cancellationToken);
        var open = await HostCveExposure.LoadOpenExploitedAsync(hosts, _upgradePaths, _vulnerabilities, _installedPackages, cancellationToken);
        var cves = await _vulnerabilities.GetVulnerabilitiesByCveIdAsync(open.Values.SelectMany(s => s).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), cancellationToken);
        var firstSeen = (await _exposures.GetAllReadOnlyAsync(cancellationToken))
            .GroupBy(e => (e.HostId, e.Cve))
            .ToDictionary(g => g.Key, g => g.Min(e => e.FirstSeenUtc));
        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var history = (await _snapshots.GetSinceAsync(today.AddDays(-ExposureReport.TrendDays), cancellationToken))
            .Where(s => s.SnapshotDateUtc < today)
            .Select(s => (s.SnapshotDateUtc, s.DevicesOpen))
            .ToList();

        var treatments = (await _treatments.GetAllReadOnlyAsync(cancellationToken)).ToDictionary(t => t.CveId, StringComparer.OrdinalIgnoreCase);

        return ExposureReport.Build(now, hosts, open, cves, firstSeen, history, treatments);
    }
}
