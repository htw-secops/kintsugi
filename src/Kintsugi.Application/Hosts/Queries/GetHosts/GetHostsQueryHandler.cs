using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Coverage;
using Kintsugi.Application.DeviceHealth;
using Kintsugi.Application.SecurityAgents;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Hosts.Queries.GetHosts;

public class GetHostsQueryHandler : IRequestHandler<GetHostsQuery, IReadOnlyList<HostDto>>
{
    private readonly IHostRepository _hostRepository;
    private readonly IUpgradePathRepository _upgradePathRepository;
    private readonly IVulnerabilityRepository _vulnerabilityRepository;
    private readonly IInstalledPackageRepository _installedPackageRepository;
    private readonly IAgentPackageRepository _agentPackageRepository;
    private readonly IPatchFailureRepository _patchFailureRepository;
    private readonly IHostEventRepository _hostEventRepository;
    private readonly IWindowsPatchBaselineRepository _windowsPatchBaselineRepository;
    private readonly ISecurityAgentRepository _securityAgentRepository;
    private readonly ISecurityAgentExpectations _securityAgentExpectations;
    private readonly IAssetRecordRepository _assetRecords;
    private readonly IBitLockerKeyRepository _bitLockerKeys;
    private readonly IFalconDeviceRepository _falconDevices;
    private readonly IFalconSettingsRepository _falconSettings;
    private readonly ISnipeItAssetSnapshotRepository _snipeAssets;
    private readonly ISnipeItSettingsRepository _snipeSettings;

    /// <param name="patchFailureRepository">With <paramref name="hostEventRepository"/>, what the Health column is
    /// worked out from: the patch failures still outstanding and the device-health verdict. Required, not optional:
    /// a missing registration would otherwise quietly paint every host green.</param>
    /// <param name="windowsPatchBaselineRepository">The minimum update revision per Windows build, for the
    /// patch-compliance verdict on each Windows host.</param>
    /// <param name="assetRecords">The asset register's records, for each host's <c>Asset</c> (the list's site, device
    /// type and status filters).</param>
    /// <param name="bitLockerKeys">Which hosts hold a current BitLocker recovery key, for the "Key not escrowed" signal.</param>
    public GetHostsQueryHandler(
        IHostRepository hostRepository,
        IUpgradePathRepository upgradePathRepository,
        IVulnerabilityRepository vulnerabilityRepository,
        IInstalledPackageRepository installedPackageRepository,
        IAgentPackageRepository agentPackageRepository,
        IPatchFailureRepository patchFailureRepository,
        IHostEventRepository hostEventRepository,
        IWindowsPatchBaselineRepository windowsPatchBaselineRepository,
        ISecurityAgentRepository securityAgentRepository,
        ISecurityAgentExpectations securityAgentExpectations,
        IAssetRecordRepository assetRecords,
        IBitLockerKeyRepository bitLockerKeys,
        IFalconDeviceRepository falconDevices,
        IFalconSettingsRepository falconSettings,
        ISnipeItAssetSnapshotRepository snipeAssets,
        ISnipeItSettingsRepository snipeSettings)
    {
        _falconDevices = falconDevices;
        _falconSettings = falconSettings;
        _snipeAssets = snipeAssets;
        _snipeSettings = snipeSettings;
        _bitLockerKeys = bitLockerKeys;
        _securityAgentRepository = securityAgentRepository;
        _securityAgentExpectations = securityAgentExpectations;
        _assetRecords = assetRecords;
        _windowsPatchBaselineRepository = windowsPatchBaselineRepository;
        _patchFailureRepository = patchFailureRepository;
        _hostEventRepository = hostEventRepository;
        _hostRepository = hostRepository;
        _upgradePathRepository = upgradePathRepository;
        _vulnerabilityRepository = vulnerabilityRepository;
        _installedPackageRepository = installedPackageRepository;
        _agentPackageRepository = agentPackageRepository;
    }

    public async Task<IReadOnlyList<HostDto>> Handle(GetHostsQuery request, CancellationToken cancellationToken)
    {
        var hosts = await _hostRepository.GetAllAsync(cancellationToken);

        var patchStatuses = await _upgradePathRepository.GetInstallationPatchStatusesAsync(cancellationToken);
        var appCveMatches = await _vulnerabilityRepository.GetApplicationCveMatchesAsync(cancellationToken);
        var osCveMatches = await _vulnerabilityRepository.GetOperatingSystemCveMatchesAsync(cancellationToken);
        var packageCveMatches = await _vulnerabilityRepository.GetPackageCveMatchesAsync(cancellationToken);

        var appUpdateCounts = BuildAppUpdateCountsByHost(patchStatuses);

        var unpatched = new Dictionary<Guid, HashSet<string>>();
        var patched = new Dictionary<Guid, HashSet<string>>();

        HostCveExposure.AddApplicationCveCounts(patchStatuses, appCveMatches, unpatched, patched);
        HostCveExposure.AddOperatingSystemCveCounts(hosts, osCveMatches, unpatched, patched);
        await HostCveExposure.AddPackageCveCountsAsync(_installedPackageRepository, hosts, packageCveMatches, unpatched, patched, cancellationToken);

        // One read of the newest package per platform, then a comparison per host — see
        // AgentVersionDrift for why it is per platform and where "not updating" comes from.
        var latestByPlatform = (await _agentPackageRepository.GetLatestPerPlatformAsync(cancellationToken)
                ?? Array.Empty<AgentPackage>())
            .ToDictionary(p => p.Platform, p => new PublishedAgent(p.Version, p.CreatedAtUtc), StringComparer.OrdinalIgnoreCase);
        var now = DateTimeOffset.UtcNow;
        var known = hosts.Select(h => h.Id).ToHashSet();

        // The same two sources the Autonomy page reads, so a host the Hosts list calls a Problem is one that page
        // counts too: patch failures nobody has dealt with, and the device-health verdict over the last 30 days. The
        // failures are counted in the database rather than loaded whole, because this list is polled every 30 seconds
        // by every open tab (AutonomyInputs loads them whole because it needs the rows, not just the count).
        var failedByHost = await _patchFailureRepository.CountOutstandingByHostAsync(cancellationToken);
        var unstableHosts = HostHealthAssessor
            .AssessAll(
                (await _hostEventRepository.GetHealthEventsSinceAsync(now.AddDays(-30), cancellationToken)).Where(e => known.Contains(e.HostId)),
                now)
            .Where(a => a.Health == HostHealth.Unstable)
            .Select(a => a.HostId)
            .ToHashSet();

        // A handful of rows, read once per list. Required for the same reason as the two above: without it
        // no Windows host would ever be judged, and every one would read Healthy.
        var windowsBaselines = await _windowsPatchBaselineRepository.GetAllAsync(cancellationToken);

        var securityRows = (await _securityAgentRepository.GetAllAsync(cancellationToken)).ToLookup(r => r.HostId);
        var idChanged = (await _securityAgentRepository.GetChangedDeviceIdsAsync(cancellationToken)).Select(c => c.HostId).ToHashSet();

        // One read per list, joined by serial in memory; the register keys by serial, upper-cased and trimmed.
        var assets = (await _assetRecords.GetAllAsync(cancellationToken) ?? [])
            .ToDictionary(r => r.SerialNumber, StringComparer.Ordinal);

        // IP-1320: the CrowdStrike word and the Snipe-IT status, from the two snapshots the hourly pulls keep, joined in memory.
        // Read once per list, like the asset register above. The same CoverageContext feeds the Autonomy page's Coverage panel.
        var securityList = securityRows.SelectMany(g => g).ToList();
        var coverageContext = CoverageContext.Build(
            hosts, securityList, await _securityAgentRepository.GetAllDeviceIdsAsync(cancellationToken),
            await _falconDevices.GetAllAsync(cancellationToken), await _falconSettings.GetAsync(cancellationToken),
            await _snipeAssets.GetAllAsync(cancellationToken), _securityAgentExpectations, now);
        var snipeUrl = (await _snipeSettings.GetAsync(cancellationToken))?.Url;

        // One read of the host ids holding a current key, not one per host: this list is polled.
        var escrowed = await _bitLockerKeys.GetHostIdsWithCurrentKeyAsync(cancellationToken) ?? new HashSet<Guid>();

        return hosts
            .Select(host =>
            {
                var crowdStrike = coverageContext.CrowdStrikeFor(host);
                var coverage = SecurityAgentCoverage.Of(
                    _securityAgentExpectations.ExpectedFor(PlatformBucket.From(host.OperatingSystem)), securityRows[host.Id].ToList());
                var (agentState, latestAgent) = AgentVersionDrift.Evaluate(host, latestByPlatform, now);
                var dto = HostDto.FromEntity(
                    host,
                    appUpdateCounts.GetValueOrDefault(host.Id),
                    unpatched.GetValueOrDefault(host.Id)?.Count ?? 0,
                    patched.GetValueOrDefault(host.Id)?.Count ?? 0,
                    latestAgent,
                    agentState,
                    failedByHost.GetValueOrDefault(host.Id),
                    unstableHosts.Contains(host.Id),
                    windowsBaselines,
                    assets.GetValueOrDefault(AssetRecord.NormalizeSerial(host.SerialNumber))) with
                {
                    SecurityAgents = coverage?.State,
                    SecurityAgentsReason = coverage?.Reason,
                    SecurityAgentDeviceIdChanged = idChanged.Contains(host.Id),
                    CrowdStrike = crowdStrike?.Word,
                    CrowdStrikeReason = crowdStrike?.Reason,
                    // Empty for a server, as for numbers 3 to 5 of the Coverage panel: servers are VMs Snipe-IT does not hold, so "Not in Snipe-IT" would be noise.
                    Snipe = coverageContext.SnipePulledUtc is null || host.Role != HostRole.EndUserDevice ? null : HostSnipeDto.From(coverageContext.SnipeFor(host), snipeUrl, coverageContext.SnipePulledUtc.Value),
                    Membership = coverageContext.SnipePulledUtc is null ? null : FleetMembershipRules.Word(FleetMembershipRules.Of(host, coverageContext.SnipeFor(host))),
                    SecurityTools = securityRows[host.Id]
                        .OrderBy(r => r.Provider, StringComparer.Ordinal)
                        .Select(r => new SecurityToolDto(r.Provider, r.Status.ToString().ToLowerInvariant(), r.StatusReason, r.Version, r.CheckedAtUtc, r.LastReportedUtc, r.InstallEnabled))
                        .ToList(),
                };
                return dto.WithRecoveryKey(escrowed.Contains(host.Id));
            })
            .ToList();
    }

    private static IReadOnlyDictionary<Guid, int> BuildAppUpdateCountsByHost(
        IReadOnlyList<InstallationPatchStatus> patchStatuses)
    {
        var counts = new Dictionary<Guid, int>();
        foreach (var status in patchStatuses.Where(s => s.UpdateAvailable == true))
        {
            counts[status.HostId] = counts.GetValueOrDefault(status.HostId) + 1;
        }

        return counts;
    }
}
