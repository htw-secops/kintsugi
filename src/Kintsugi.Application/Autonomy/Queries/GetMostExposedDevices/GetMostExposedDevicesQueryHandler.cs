using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Autonomy.Queries.GetMostExposedDevices;

public class GetMostExposedDevicesQueryHandler : IRequestHandler<GetMostExposedDevicesQuery, MostExposedDevicesDto>
{
    public const int MaxTake = 500;

    private readonly IHostRepository _hosts;
    private readonly IUpgradePathRepository _upgradePaths;
    private readonly IVulnerabilityRepository _vulnerabilities;
    private readonly IInstalledPackageRepository _installedPackages;

    public GetMostExposedDevicesQueryHandler(
        IHostRepository hosts,
        IUpgradePathRepository upgradePaths,
        IVulnerabilityRepository vulnerabilities,
        IInstalledPackageRepository installedPackages)
    {
        _hosts = hosts;
        _upgradePaths = upgradePaths;
        _vulnerabilities = vulnerabilities;
        _installedPackages = installedPackages;
    }

    public async Task<MostExposedDevicesDto> Handle(GetMostExposedDevicesQuery request, CancellationToken cancellationToken)
    {
        var hosts = await _hosts.GetAllAsync(cancellationToken);
        // The same "open exploited CVEs per device" the KEV backlog counts, so the two figures agree.
        var open = await HostCveExposure.LoadOpenExploitedAsync(hosts, _upgradePaths, _vulnerabilities, _installedPackages, cancellationToken);
        return Top(hosts, open, request.Take is >= 1 and <= MaxTake ? request.Take : 5);
    }

    public static MostExposedDevicesDto Top(IReadOnlyList<Host> hosts, IReadOnlyDictionary<Guid, HashSet<string>> openByHost, int take)
    {
        var exposed = hosts
            .Where(h => openByHost.TryGetValue(h.Id, out var cves) && cves.Count > 0)
            .Select(h => new MostExposedDeviceDto(h.Id, h.Hostname, openByHost[h.Id].Count))
            .OrderByDescending(d => d.ExploitedCveCount)
            .ThenBy(d => d.Hostname, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new MostExposedDevicesDto(exposed.Take(take).ToList(), exposed.Count);
    }
}
