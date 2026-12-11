using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.SoftwareTitles.Queries.GetHostSoftware;

public class GetHostSoftwareQueryHandler : IRequestHandler<GetHostSoftwareQuery, IReadOnlyList<HostSoftwareTitleDto>>
{
    private readonly ISoftwareTitleRepository _titles;
    private readonly IHostRepository _hosts;
    private readonly IInstalledApplicationRepository _installedApplications;
    private readonly IPatchFailureRepository _patchFailures;
    private readonly IForcedPatchRunRepository _forcedRuns;
    private readonly IUpgradePathRepository _upgradePaths;

    public GetHostSoftwareQueryHandler(
        ISoftwareTitleRepository titles,
        IHostRepository hosts,
        IInstalledApplicationRepository installedApplications,
        IPatchFailureRepository patchFailures,
        IForcedPatchRunRepository forcedRuns,
        IUpgradePathRepository upgradePaths)
    {
        _titles = titles;
        _hosts = hosts;
        _installedApplications = installedApplications;
        _patchFailures = patchFailures;
        _forcedRuns = forcedRuns;
        _upgradePaths = upgradePaths;
    }

    public async Task<IReadOnlyList<HostSoftwareTitleDto>> Handle(GetHostSoftwareQuery request, CancellationToken cancellationToken)
    {
        var host = await _hosts.GetByIdAsync(request.HostId, cancellationToken)
            ?? throw new NotFoundException($"No host with id '{request.HostId}'.");
        var osBucket = PlatformBucket.From(host.OperatingSystem);
        var titles = (await _titles.GetAllAsync(cancellationToken))
            // The host's own role's titles only (IP-1141): the push refuses the others (SoftwareTitle.WhyNotInstallableOn).
            .Where(t => t.Mode != SoftwareMode.Prohibited && t.Role == host.Role
                && string.Equals(t.OperatingSystem, osBucket, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (titles.Count == 0)
        {
            return Array.Empty<HostSoftwareTitleDto>();
        }

        var inventory = await _installedApplications.GetByHostIdAsync(host.Id, cancellationToken);
        var failed = (await _patchFailures.GetOutstandingForHostAsync(host.Id, cancellationToken))
            .Select(f => f.ApplicationName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Waiting to be collected, not merely unexpired: once the host has picked a push up, Failed or Installed
        // says more than Requested would.
        var waiting = (await _forcedRuns.GetCollectableForHostAsync(host.Id, DateTimeOffset.UtcNow, cancellationToken))
            .Select(r => (r.Platform, Name: r.ApplicationName.ToLowerInvariant()))
            .ToHashSet();
        var scripts = new SoftwareTitleScripts(_upgradePaths);

        var result = new List<HostSoftwareTitleDto>();
        foreach (var title in titles)
        {
            var state = title.IsInstalledOn(inventory) ? HostSoftwareState.Installed
                : !title.HasPackageManager(inventory) ? HostSoftwareState.NotApplicable
                : waiting.Contains((title.Platform, title.Name.ToLowerInvariant())) ? HostSoftwareState.Requested
                : failed.Contains(title.Name) ? HostSoftwareState.Failed
                : HostSoftwareState.NotInstalled;
            var script = await scripts.ResolveAsync(title, cancellationToken);
            result.Add(new HostSoftwareTitleDto(
                title.Id, title.Name, title.PackageManager, title.Mode, title.IsAssignedTo(host.Id, osBucket, host.Role), state, script.State));
        }

        return result;
    }
}
