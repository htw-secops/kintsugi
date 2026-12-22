using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

/// <summary>
/// The Linux operating-system package inventory.
/// </summary>
/// <remarks>
/// Separate from <see cref="IInstalledApplicationRepository"/> so that nothing reading
/// applications can accidentally read packages. That is the enforcement mechanism for "these
/// never appear on the Applications screen" — see <see cref="InstalledPackage"/>.
/// </remarks>
public interface IInstalledPackageRepository
{
    /// <summary>Committed with the inventory. A failed or partial report never advances its last complete time.</summary>
    Task RecordInventoryAsync(Guid hostId, DateTimeOffset now, bool applicationsComplete, PackageScan packages,
        IReadOnlyList<ReportedApplicationVersion> additionalVersions, bool? allUserProfilesScanned,
        RecentUserProfileInventory? recentProfiles, WindowsPackageInventory? windowsPackages, CancellationToken cancellationToken);

    /// <summary>Replaces a host's whole package list. Agents report a full snapshot, so a
    /// package that has been removed disappears by not being in the new one.</summary>
    Task ReplaceForHostAsync(Guid hostId, IEnumerable<InstalledPackage> packages, CancellationToken cancellationToken);

    /// <summary>
    /// Every distinct (ecosystem, source package, version) triple installed across live hosts,
    /// with the ecosystem resolved per host from its os-release facts.
    /// </summary>
    /// <remarks>
    /// The ecosystem is a property of the *host*, not of the package row, so this join is what
    /// turns "openssl 3.0.2-0ubuntu1.19 on four machines" into one question for OSV. Hosts whose
    /// distribution has no OSV ecosystem are excluded here and counted separately — see
    /// <see cref="GetUnsupportedPackageHostCountAsync"/>.
    /// </remarks>
    Task<IReadOnlyList<PackageTriple>> GetDistinctPackageTriplesAsync(CancellationToken cancellationToken);

    /// <summary>How many live hosts have reported packages that cannot be assessed, because
    /// their distribution has no OSV ecosystem. A stated gap on the screen rather than an
    /// absence.</summary>
    Task<int> GetUnsupportedPackageHostCountAsync(CancellationToken cancellationToken);

    /// <summary>How many live hosts run one (ecosystem, package, version) triple — what sizes a
    /// finding without loading the whole cross product.</summary>
    Task<IReadOnlyDictionary<PackageTriple, int>> GetHostCountsByTripleAsync(CancellationToken cancellationToken);

    /// <summary>The ids of live hosts running any of these triples. Ids rather than a count,
    /// so a host exposed by both a package and an application is counted once.</summary>
    Task<IReadOnlyList<Guid>> GetHostIdsForTriplesAsync(
        IReadOnlyCollection<PackageTriple> triples, CancellationToken cancellationToken);

    /// <summary>
    /// Every live host running one of these (source package, version) pairs, each with its
    /// resolved triple and that installation's own <see cref="InstalledPackage.UpdateAvailable"/>
    /// — one row per (host, triple), for the Hosts screen's CVE columns to fold package findings
    /// in without loading the whole host × package cross product. Filtered by name and version
    /// first in the database, the same way <see cref="GetHostIdsForTriplesAsync"/> is, since only
    /// packages a caller already knows have a CVE match are worth resolving an ecosystem for.
    /// </summary>
    Task<IReadOnlyList<HostPackageTriple>> GetHostPackageTriplesAsync(
        IReadOnlyCollection<string> names, IReadOnlyCollection<string> versions, CancellationToken cancellationToken);

    /// <summary>The distinct (ecosystem, source package, version) triples these hosts have installed — the
    /// same resolution as <see cref="GetDistinctPackageTriplesAsync"/>, narrowed to the hosts. For the Linux
    /// re-check (IP-1341), which assesses only what a patch run just changed.</summary>
    Task<IReadOnlyList<PackageTriple>> GetPackageTriplesForHostsAsync(
        IReadOnlyCollection<Guid> hostIds, CancellationToken cancellationToken);

    /// <summary>
    /// Linux hosts that reported <c>ReportOperatingSystemPatchedCommand</c> after <paramref name="sinceUtc"/> and
    /// then reported their packages (IP-1341): the patch ran, and the inventory that shows what it changed has
    /// arrived. A host whose packages have not yet arrived is left for a later pass.
    /// </summary>
    Task<IReadOnlyList<HostPatchedAt>> GetLinuxHostsPatchedThenReportedPackagesAsync(
        DateTimeOffset sinceUtc, CancellationToken cancellationToken);
}

/// <summary>A host and when its latest operating-system patch report arrived.</summary>
public record HostPatchedAt(Guid HostId, DateTimeOffset PatchedUtc);

/// <param name="Ecosystem">The OSV ecosystem, resolved from the host's os-release facts by
/// <c>OsvEcosystem.For</c> — e.g. <c>Ubuntu:24.04</c>.</param>
/// <param name="Name">The source package name.</param>
public record PackageTriple(string Ecosystem, string Name, string Version);

/// <param name="UpdateAvailable">This installation's own verdict — see
/// <see cref="InstalledPackage.UpdateAvailable"/>. Null falls back to the host's aggregate
/// <c>OperatingSystemUpdateAvailable</c> in <c>GetHostsQueryHandler</c>.</param>
public record HostPackageTriple(Guid HostId, PackageTriple Triple, bool? UpdateAvailable);
