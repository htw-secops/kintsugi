using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Coverage;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Autonomy;

/// <summary>One host's exposure, for the <c>unassigned-exposed</c> cause: open known-exploited (KEV) CVEs, and CVE matches in all.</summary>
public readonly record struct HostExposure(int Kev, int Cves);

/// <summary>
/// What the stock and dead-agent causes are read from, besides the hosts (IP-1343): loaded by the caller so the analyzer stays pure.
/// </summary>
/// <param name="Membership">Every end-user device's <see cref="FleetMembership"/>, retiring stock included.</param>
/// <param name="RetiringHosts">The <see cref="FleetMembership.StockRetiring"/> hosts: left out of the counted hosts, listed only under the stock row.</param>
/// <param name="CrowdStrikeSeen">When CrowdStrike last saw the host (only hosts matched to a device it has seen).</param>
/// <param name="Exposure">Exposure of the hosts that could be unassigned and long offline: only those are read.</param>
/// <param name="SnipeAvailable">Whether a Snipe-IT snapshot exists. Without one nobody can be called unassigned.</param>
public record FleetHygiene(
    IReadOnlyDictionary<Guid, FleetMembership> Membership,
    IReadOnlyList<Host> RetiringHosts,
    IReadOnlyDictionary<Guid, DateTimeOffset> CrowdStrikeSeen,
    IReadOnlyDictionary<Guid, HostExposure> Exposure,
    bool SnipeAvailable)
{
    public static readonly FleetHygiene None = new(
        new Dictionary<Guid, FleetMembership>(), [], new Dictionary<Guid, DateTimeOffset>(), new Dictionary<Guid, HostExposure>(), false);

    /// <summary>CrowdStrike saw the host this much later than Kintsugi last heard from it: the agent is not reaching the server.</summary>
    public static readonly TimeSpan DeadAgentAfter = TimeSpan.FromHours(24);

    /// <summary>CrowdStrike counts as "online" only if it saw the device this recently.</summary>
    public static readonly TimeSpan CrowdStrikeOnline = TimeSpan.FromHours(24);

    /// <summary>An unassigned device offline longer than this, and exposed, is "wipe it or patch it".</summary>
    public static readonly TimeSpan UnassignedOfflineAfter = TimeSpan.FromDays(7);

    public const int ExposedCveThreshold = 1000;

    public FleetMembership MembershipOf(Guid hostId) => Membership.GetValueOrDefault(hostId, FleetMembership.InUse);

    public bool IsStock(Guid hostId) => MembershipOf(hostId) is FleetMembership.StockReady or FleetMembership.StockRetiring;

    /// <summary>The dead-agent rule, shared with the Coverage panel's sixth number: CrowdStrike saw the device in the last day and
    /// 24 hours or more after the host last checked in to Kintsugi.</summary>
    public static bool IsDeadAgent(DateTimeOffset? kintsugiLastSeen, DateTimeOffset? crowdStrikeLastSeen, DateTimeOffset now) =>
        kintsugiLastSeen is { } checkedIn && crowdStrikeLastSeen is { } seen
        && now - seen <= CrowdStrikeOnline && seen - checkedIn >= DeadAgentAfter;
}

/// <summary>Reads <see cref="FleetHygiene"/> for a set of end-user hosts. One concrete class so the four Autonomy callers take one optional dependency.</summary>
public sealed class FleetHygieneReader
{
    private readonly ISnipeItAssetSnapshotRepository _snipe;
    private readonly IFalconDeviceRepository _devices;
    private readonly ISecurityAgentRepository _agents;
    private readonly IKevExposureRepository _kev;
    private readonly IUpgradePathRepository _upgradePaths;
    private readonly IVulnerabilityRepository _vulnerabilities;
    private readonly IInstalledPackageRepository _packages;

    public FleetHygieneReader(
        ISnipeItAssetSnapshotRepository snipe, IFalconDeviceRepository devices, ISecurityAgentRepository agents, IKevExposureRepository kev,
        IUpgradePathRepository upgradePaths, IVulnerabilityRepository vulnerabilities, IInstalledPackageRepository packages)
    {
        _snipe = snipe;
        _devices = devices;
        _agents = agents;
        _kev = kev;
        _upgradePaths = upgradePaths;
        _vulnerabilities = vulnerabilities;
        _packages = packages;
    }

    public async Task<FleetHygiene> ReadAsync(IReadOnlyList<Host> hosts, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // A snapshot older than CrowdStrike's own view may be (the same 26 hours, `CrowdStrikeStatus.MaxViewAge`) is not trusted: a stopped
        // sync would otherwise keep a re-issued PC out of the figures with no sign. It reads as no snapshot: everything Unknown and counted,
        // still on the call lists, and no `unassigned-exposed`.
        var rows = await _snipe.GetAllAsync(cancellationToken);
        if (rows.Count > 0 && now - rows.Max(r => r.PulledUtc) > CrowdStrikeStatus.MaxViewAge)
        {
            rows = [];
        }

        var membership = FleetMembershipRules.Map(hosts, rows);
        var retiring = hosts.Where(h => membership[h.Id] == FleetMembership.StockRetiring).ToList();

        var match = FalconMatch.Build(
            hosts, await _agents.GetAllAsync(cancellationToken), await _agents.GetAllDeviceIdsAsync(cancellationToken),
            await _devices.GetAllAsync(cancellationToken));
        var seen = new Dictionary<Guid, DateTimeOffset>();
        foreach (var host in hosts)
        {
            if (match.DeviceFor(host)?.LastSeenUtc is { } at)
            {
                seen[host.Id] = at;
            }
        }

        // Exposure is read only for the PCs that could be called unassigned-exposed: not in use, and offline for the window.
        var snipeAvailable = rows.Count > 0;
        var candidates = snipeAvailable
            ? hosts.Where(h => membership[h.Id] != FleetMembership.InUse && h.LastSeenUtc is { } s && now - s > FleetHygiene.UnassignedOfflineAfter).ToList()
            : [];
        var exposure = new Dictionary<Guid, HostExposure>();
        if (candidates.Count > 0)
        {
            var ids = candidates.Select(h => h.Id).ToHashSet();
            var kev = (await _kev.GetAllAsync(cancellationToken)).Where(k => ids.Contains(k.HostId)).GroupBy(k => k.HostId)
                .ToDictionary(g => g.Key, g => g.Select(k => k.Cve).Distinct().Count());

            var statuses = await _upgradePaths.GetInstallationPatchStatusesAsync(cancellationToken);
            var unpatched = new Dictionary<Guid, HashSet<string>>();
            var patched = new Dictionary<Guid, HashSet<string>>();
            HostCveExposure.AddApplicationCveCounts(statuses, await _vulnerabilities.GetApplicationCveMatchesAsync(cancellationToken), unpatched, patched);
            HostCveExposure.AddOperatingSystemCveCounts(candidates, await _vulnerabilities.GetOperatingSystemCveMatchesAsync(cancellationToken), unpatched, patched);
            await HostCveExposure.AddPackageCveCountsAsync(
                _packages, candidates, await _vulnerabilities.GetPackageCveMatchesAsync(cancellationToken), unpatched, patched, cancellationToken);
            foreach (var host in candidates)
            {
                exposure[host.Id] = new HostExposure(kev.GetValueOrDefault(host.Id), unpatched.GetValueOrDefault(host.Id)?.Count ?? 0);
            }
        }

        return new FleetHygiene(membership, retiring, seen, exposure, snipeAvailable);
    }
}
