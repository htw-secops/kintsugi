using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Autonomy.Commands.RecordKevExposures;

/// <summary>
/// Brings the held exposures in line with Kintsugi's own assessment: a new row for each exploited CVE now open on a
/// device (stamped with today), a refreshed <c>LastSeenUtc</c> for each still open, and the row removed once it closes.
/// Returns false when there is no fleet, so an empty server does not wipe the history.
/// </summary>
public record RecordKevExposuresCommand : IRequest<bool>;

public class RecordKevExposuresCommandHandler : IRequestHandler<RecordKevExposuresCommand, bool>
{
    private readonly IHostRepository _hosts;
    private readonly IUpgradePathRepository _upgradePaths;
    private readonly IVulnerabilityRepository _vulnerabilities;
    private readonly IInstalledPackageRepository _installedPackages;
    private readonly IKevExposureRepository _exposures;
    private readonly IUnitOfWork _unitOfWork;
    private readonly TimeProvider _time;

    public RecordKevExposuresCommandHandler(
        IHostRepository hosts, IUpgradePathRepository upgradePaths, IVulnerabilityRepository vulnerabilities,
        IInstalledPackageRepository installedPackages, IKevExposureRepository exposures, IUnitOfWork unitOfWork, TimeProvider time)
    {
        _hosts = hosts;
        _upgradePaths = upgradePaths;
        _vulnerabilities = vulnerabilities;
        _installedPackages = installedPackages;
        _exposures = exposures;
        _unitOfWork = unitOfWork;
        _time = time;
    }

    public async Task<bool> Handle(RecordKevExposuresCommand request, CancellationToken cancellationToken)
    {
        var hosts = await _hosts.GetAllAsync(cancellationToken);
        if (hosts.Count == 0)
        {
            return false;
        }

        var now = _time.GetUtcNow();
        var open = await HostCveExposure.LoadOpenExploitedAsync(hosts, _upgradePaths, _vulnerabilities, _installedPackages, cancellationToken);
        var held = (await _exposures.GetAllAsync(cancellationToken)).ToDictionary(e => (e.HostId, e.Cve.ToUpperInvariant()));

        var stillOpen = new HashSet<(Guid, string)>();
        foreach (var (hostId, cves) in open)
        {
            foreach (var cve in cves)
            {
                var key = (hostId, cve.ToUpperInvariant());
                if (!stillOpen.Add(key))
                {
                    continue;
                }

                if (held.TryGetValue(key, out var row))
                {
                    row.Seen(now);
                }
                else
                {
                    await _exposures.AddAsync(HostKevExposure.Create(hostId, cve, now), cancellationToken);
                }
            }
        }

        foreach (var (key, row) in held)
        {
            if (!stillOpen.Contains(key))
            {
                _exposures.Remove(row);
            }
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return true;
    }
}
