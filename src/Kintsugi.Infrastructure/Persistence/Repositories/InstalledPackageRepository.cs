using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

/// <inheritdoc cref="IInstalledPackageRepository" />
/// <remarks>
/// <para>
/// <b>Every query groups in the database first, and that is not an optimization.</b> The raw
/// table is one row per (host, package) — a hundred Ubuntu hosts at ~1500 source packages each is
/// 150,000 rows — and the Vulnerabilities screen touches two of these methods on every page view.
/// Loading that cross product into memory to group it would make the screen slow in a way that
/// reads as a server problem.
/// </para>
/// <para>
/// The OSV ecosystem is still resolved in memory, because <c>OsvEcosystem.For</c> is where that
/// vocabulary lives and a LINQ translation of it would be a second copy to keep in step. That
/// costs nothing now: the grouping key includes the host's two os-release columns, so what comes
/// back is one row per distinct (distribution, package, version) — thousands at most — and the
/// mapping runs over that rather than over the cross product.
/// </para>
/// </remarks>
public class InstalledPackageRepository : IInstalledPackageRepository
{
    private readonly ApplicationDbContext _context;

    public InstalledPackageRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task RecordInventoryAsync(Guid hostId, DateTimeOffset now, bool applicationsComplete, PackageScan packages,
        IReadOnlyList<ReportedApplicationVersion> additionalVersions, bool? allUserProfilesScanned,
        RecentUserProfileInventory? recentProfiles, WindowsPackageInventory? windowsPackages, CancellationToken cancellationToken)
    {
        var receipt = await _context.SoftwareInventoryReceipts.FindAsync([hostId], cancellationToken);
        if (receipt == null)
        {
            receipt = new SoftwareInventoryReceipt(hostId);
            _context.SoftwareInventoryReceipts.Add(receipt);
        }
        receipt.Record(now, applicationsComplete, packages, additionalVersions, allUserProfilesScanned, recentProfiles, windowsPackages);
    }

    public async Task ReplaceForHostAsync(Guid hostId, IEnumerable<InstalledPackage> packages, CancellationToken cancellationToken)
    {
        // The KEV reader must never see an empty inventory between delete and insert. Preserve
        // unchanged rows and commit the delta with the host's inventory, including explicit clears.
        static (string, string, string, bool?, string?) Key(InstalledPackage p) =>
            (p.Name, p.Version, p.Source, p.UpdateAvailable, p.UbuntuArchive);
        var pending = packages.DistinctBy(Key).ToDictionary(Key);
        var previous = await _context.InstalledPackages.Where(p => p.HostId == hostId).ToListAsync(cancellationToken);
        foreach (var package in previous)
        {
            if (!pending.Remove(Key(package))) _context.InstalledPackages.Remove(package);
        }
        await _context.InstalledPackages.AddRangeAsync(pending.Values, cancellationToken);
    }

    public async Task<IReadOnlyList<PackageTriple>> GetDistinctPackageTriplesAsync(CancellationToken cancellationToken) =>
        (await GroupedAsync(cancellationToken))
            .Select(g => Triple(g))
            .Where(t => t is not null)
            .Select(t => t!)
            .Distinct()
            .ToList();

    public async Task<int> GetUnsupportedPackageHostCountAsync(CancellationToken cancellationToken)
    {
        // One row per host and distinct archive claim. A derivative can have
        // both supported and unsupported packages, and counts at most once.
        var sources = await (
            from package in _context.InstalledPackages.AsNoTracking()
            join host in _context.Hosts.AsNoTracking() on package.HostId equals host.Id
            where host.DeletedAtUtc == null
            select new
            {
                package.HostId, host.OperatingSystemId, host.OperatingSystemVersionId,
                Archive = package.Source == "dpkg" ? package.UbuntuArchive : null
            }).Distinct().ToListAsync(cancellationToken);

        return sources.Where(s => OsvEcosystem.ForPackage(s.OperatingSystemId, s.OperatingSystemVersionId, s.Archive) == null)
            .Select(s => s.HostId).Distinct().Count();
    }

    public async Task<IReadOnlyDictionary<PackageTriple, int>> GetHostCountsByTripleAsync(CancellationToken cancellationToken)
    {
        var counts = new Dictionary<PackageTriple, int>();

        foreach (var group in await GroupedAsync(cancellationToken))
        {
            var triple = Triple(group);
            if (triple is null)
            {
                continue;
            }

            // Summed rather than assigned: two distributions can map to one ecosystem (a point
            // release and its major, say), so the same triple can arrive from two groups.
            counts[triple] = counts.GetValueOrDefault(triple) + group.HostCount;
        }

        return counts;
    }

    public async Task<IReadOnlyList<Guid>> GetHostIdsForTriplesAsync(
        IReadOnlyCollection<PackageTriple> triples, CancellationToken cancellationToken)
    {
        if (triples.Count == 0)
        {
            return Array.Empty<Guid>();
        }

        // Filtered in the database on the package half of the triple first, so only rows that
        // could possibly match are read; the ecosystem half is checked in memory afterwards,
        // since it is the part OsvEcosystem has to resolve.
        var names = triples.Select(t => t.Name).Distinct().ToList();
        var versions = triples.Select(t => t.Version).Distinct().ToList();
        var wanted = triples.ToHashSet();

        var rows = await (
            from package in _context.InstalledPackages.AsNoTracking()
            join host in _context.Hosts.AsNoTracking() on package.HostId equals host.Id
            where host.DeletedAtUtc == null
                  && names.Contains(package.Name)
                  && versions.Contains(package.Version)
            select new
            {
                package.HostId,
                package.Name,
                UbuntuArchive = package.Source == "dpkg" ? package.UbuntuArchive : null,
                package.Version,
                host.OperatingSystemId,
                host.OperatingSystemVersionId
            })
            .Distinct()
            .ToListAsync(cancellationToken);

        return rows
            .Where(r =>
            {
                var ecosystem = OsvEcosystem.ForPackage(r.OperatingSystemId, r.OperatingSystemVersionId, r.UbuntuArchive);
                return ecosystem is not null && wanted.Contains(new PackageTriple(ecosystem, r.Name, r.Version));
            })
            .Select(r => r.HostId)
            .Distinct()
            .ToList();
    }

    public async Task<IReadOnlyList<PackageTriple>> GetPackageTriplesForHostsAsync(
        IReadOnlyCollection<Guid> hostIds, CancellationToken cancellationToken)
    {
        if (hostIds.Count == 0) return [];
        var rows = await (
            from package in _context.InstalledPackages.AsNoTracking()
            join host in _context.Hosts.AsNoTracking() on package.HostId equals host.Id
            where host.DeletedAtUtc == null && hostIds.Contains(host.Id)
            select new
            {
                package.Name, package.Version,
                UbuntuArchive = package.Source == "dpkg" ? package.UbuntuArchive : null,
                host.OperatingSystemId, host.OperatingSystemVersionId
            }).Distinct().ToListAsync(cancellationToken);
        return rows
            .Select(r => (Ecosystem: OsvEcosystem.ForPackage(r.OperatingSystemId, r.OperatingSystemVersionId, r.UbuntuArchive), r.Name, r.Version))
            .Where(t => t.Ecosystem is not null)
            .Select(t => new PackageTriple(t.Ecosystem!, t.Name, t.Version))
            .Distinct().ToList();
    }

    public async Task<IReadOnlyList<HostPatchedAt>> GetLinuxHostsPatchedThenReportedPackagesAsync(
        DateTimeOffset sinceUtc, CancellationToken cancellationToken)
    {
        // The latest patch event per host after the cut, compared with when that host's packages last arrived.
        var patched = await _context.HostEvents.AsNoTracking()
            .Where(e => e.Kind == HostEventKind.OperatingSystemPatched && e.OccurredUtc > sinceUtc)
            .GroupBy(e => e.HostId)
            .Select(g => new { HostId = g.Key, At = g.Max(e => e.OccurredUtc) })
            .ToListAsync(cancellationToken);
        if (patched.Count == 0) return [];

        var ids = patched.Select(p => p.HostId).ToList();
        var linux = await (
            from host in _context.Hosts.AsNoTracking()
            join receipt in _context.SoftwareInventoryReceipts.AsNoTracking() on host.Id equals receipt.HostId
            where ids.Contains(host.Id) && host.DeletedAtUtc == null && host.OperatingSystemId != null && host.OperatingSystemId != ""
            select new { host.Id, receipt.PackagesUtc }).ToListAsync(cancellationToken);
        var patchedAt = patched.ToDictionary(p => p.HostId, p => p.At);
        return linux.Where(l => l.PackagesUtc is { } at && at > patchedAt[l.Id]).Select(l => new HostPatchedAt(l.Id, patchedAt[l.Id])).ToList();
    }

    public async Task<IReadOnlyList<HostPackageTriple>> GetHostPackageTriplesAsync(
        IReadOnlyCollection<string> names, IReadOnlyCollection<string> versions, CancellationToken cancellationToken)
    {
        if (names.Count == 0 || versions.Count == 0)
        {
            return Array.Empty<HostPackageTriple>();
        }

        // Filtered on the package half in the database first, the same way GetHostIdsForTriplesAsync
        // is — only rows a caller already knows have a CVE match are worth resolving an ecosystem
        // for, so this never touches the full host × package cross product.
        var rows = await (
            from package in _context.InstalledPackages.AsNoTracking()
            join host in _context.Hosts.AsNoTracking() on package.HostId equals host.Id
            where host.DeletedAtUtc == null
                  && names.Contains(package.Name)
                  && versions.Contains(package.Version)
            select new
            {
                package.HostId,
                package.Name,
                UbuntuArchive = package.Source == "dpkg" ? package.UbuntuArchive : null,
                package.Version,
                package.UpdateAvailable,
                host.OperatingSystemId,
                host.OperatingSystemVersionId
            })
            .Distinct()
            .ToListAsync(cancellationToken);

        return rows
            .Select(r => new { r.HostId, r.Name, r.Version, r.UpdateAvailable, Ecosystem = OsvEcosystem.ForPackage(r.OperatingSystemId, r.OperatingSystemVersionId, r.UbuntuArchive) })
            .Where(r => r.Ecosystem is not null)
            .Select(r => new HostPackageTriple(r.HostId, new PackageTriple(r.Ecosystem!, r.Name, r.Version), r.UpdateAvailable))
            .ToList();
    }

    /// <summary>
    /// One row per (distribution, package, version) across live hosts, with how many hosts carry
    /// it — grouped by the database, so the result is thousands of rows rather than the
    /// host × package cross product.
    /// </summary>
    private async Task<List<PackageGroup>> GroupedAsync(CancellationToken cancellationToken) =>
        await (
            from package in _context.InstalledPackages.AsNoTracking()
            join host in _context.Hosts.AsNoTracking() on package.HostId equals host.Id
            where host.DeletedAtUtc == null
            group host.Id by new
            {
                host.OperatingSystemId,
                host.OperatingSystemVersionId,
                package.Name,
                UbuntuArchive = package.Source == "dpkg" ? package.UbuntuArchive : null,
                package.Version
            } into grouped
            select new PackageGroup(
                grouped.Key.OperatingSystemId,
                grouped.Key.OperatingSystemVersionId,
                grouped.Key.Name,
                grouped.Key.UbuntuArchive,
                grouped.Key.Version,
                grouped.Distinct().Count()))
            .ToListAsync(cancellationToken);

    private static PackageTriple? Triple(PackageGroup group)
    {
        var ecosystem = OsvEcosystem.ForPackage(group.OsId, group.OsVersionId, group.UbuntuArchive);
        return ecosystem is null ? null : new PackageTriple(ecosystem, group.Name, group.Version);
    }

    private record PackageGroup(string? OsId, string? OsVersionId, string Name, string? UbuntuArchive, string Version, int HostCount);
}
