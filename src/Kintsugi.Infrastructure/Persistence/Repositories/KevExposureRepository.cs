using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public sealed class KevExposureRepository(
    ApplicationDbContext db, IVulnerabilityRepository vulnerabilities, IInstalledPackageRepository packages)
    : IKevExposureRepository
{
    public async Task<KevExposureRefresh> GetOrCreateRefreshAsync(CancellationToken cancellationToken)
    {
        var stamp = await db.KevExposureRefreshes.SingleOrDefaultAsync(cancellationToken);
        if (stamp != null) return stamp;
        var first = new KevExposureRefresh();
        db.KevExposureRefreshes.Add(first);
        return first;
    }

    public async Task<KevReading?> ReadAsync(CancellationToken cancellationToken)
    {
        var stamp = await db.KevExposureRefreshes.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (stamp == null) return null;

        // Pin the rows to the committed generation. A concurrent refresh or removal can only cause
        // an incomplete generation (rejected by IsCurrent), never a fabricated all-clear.
        var rows = await (
            from exposure in db.HostKevExposures.AsNoTracking()
            join host in db.Hosts on exposure.HostId equals host.Id
            join record in db.AssetRecords on host.SerialNumber.Trim().ToUpper() equals record.SerialNumber into register
            from asset in register.DefaultIfEmpty()
            join vulnerability in db.Vulnerabilities on exposure.Cve equals vulnerability.CveId into metadata
            from cve in metadata.DefaultIfEmpty()
            where host.DeletedAtUtc == null && exposure.LastSeenUtc == stamp.SyncedAtUtc
            select new { exposure.HostId, host.SerialNumber, host.Hostname, host.LastSeenUtc, exposure.Cve,
                exposure.FirstSeenUtc, exposure.Product, exposure.InstalledVersion, Due = cve == null ? null : cve.KevDueDateUtc,
                Vector = cve == null ? null : cve.CvssVector,
                // An old or missing register record must never exclude a managed detection.
                Status = asset != null && asset.ReceivedAtUtc >= stamp.SyncedAtUtc.AddHours(-24) ? asset.Status : null })
            .ToListAsync(cancellationToken);

        return new KevReading(stamp, rows.Select(r => new KevDetection(
            r.HostId, string.IsNullOrWhiteSpace(r.SerialNumber) ? null : AssetRecord.NormalizeSerial(r.SerialNumber),
            r.Hostname, r.LastSeenUtc, r.Cve, r.FirstSeenUtc, r.Product, r.InstalledVersion,
            r.Due is { } due ? DateOnly.FromDateTime(due.UtcDateTime) : null, r.Status, r.Vector)).ToList());
    }

    public async Task<KevInventory?> LoadInventoryAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var settings = await db.VulnerabilitySettings.AsNoTracking()
            .Select(s => new { s.Enabled, s.KevRefreshedUtc, s.SyncIntervalHours }).SingleOrDefaultAsync(cancellationToken);
        if (settings is not { Enabled: true, KevRefreshedUtc: { } catalogue } ||
            catalogue > now || now - catalogue >= KevExposureRefresh.CatalogueMaxAge) return null;

        var hosts = await db.Hosts.AsNoTracking().Where(h => h.DeletedAtUtc == null)
            .Select(h => new { h.Id, h.OperatingSystem, h.OperatingSystemId, h.OperatingSystemVersionId })
            .ToListAsync(cancellationToken);
        if (hosts.Count == 0 || !await db.Vulnerabilities.AnyAsync(v => v.KnownExploited, cancellationToken)) return null;

        // An orphaned assessment cannot certify that the current fleet has been scanned.
        // Join only active installations and confirmed mappings. The hourly catalogue
        // refresh is separate and does not renew the assessment clock.
        var cutoff = now.AddHours(-2 * settings.SyncIntervalHours);
        var confirmed = from a in db.CpeAssessments.AsNoTracking()
                        join mapping in db.CpeMappings on a.CpeMappingId equals mapping.Id
                        where mapping.Status == CpeMappingStatus.Confirmed
                        select new { a.Id, mapping.SubjectKind, mapping.SubjectKey, a.Version,
                            a.ApplicabilityChecked, a.LastAssessedUtc, a.LastError };
        var applications = from a in confirmed
                           join app in db.InstalledApplications on new { a.SubjectKey, a.Version }
                               equals new { SubjectKey = app.Name.ToLower(), app.Version }
                           join h in db.Hosts on app.HostId equals h.Id
                           where a.SubjectKind == CpeSubjectKind.Application && h.DeletedAtUtc == null
                           select new { Assessment = a, app.HostId, app.Name };
        var healthy = await applications.AnyAsync(i => i.Assessment.LastAssessedUtc >= cutoff &&
            i.Assessment.LastAssessedUtc <= now && i.Assessment.LastError == null &&
            i.Assessment.ApplicabilityChecked, cancellationToken);

        // Never publish a pre-upgrade, product-only match as verified. The assessment
        // queue prioritises those matches. A failed reassessment keeps their first sighting.
        var appMatches = await (
            from m in db.VulnerabilityMatches.AsNoTracking()
            join v in db.Vulnerabilities on m.VulnerabilityId equals v.Id
            join app in applications on m.CpeAssessmentId equals app.Assessment.Id
            where v.KnownExploited
            select new { app.HostId, v.CveId, app.Name, app.Assessment.Version, app.Assessment.ApplicabilityChecked })
            .Distinct().ToListAsync(cancellationToken);
        if (appMatches.Any(m => !m.ApplicabilityChecked)) return null;
        var matches = appMatches.Select(m => new KevMatch(m.HostId, m.CveId, m.Name, m.Version)).ToList();

        var osAssessments = (await confirmed.Where(a => a.SubjectKind == CpeSubjectKind.OperatingSystem)
            .ToListAsync(cancellationToken)).ToDictionary(a => (a.SubjectKey, a.Version));
        if (osAssessments.Count > 0)
        {
            var osMatches = (await vulnerabilities.GetKnownExploitedOperatingSystemCveMatchesAsync(cancellationToken))
                .ToLookup(m => (m.SubjectKey, m.Version));
            foreach (var host in hosts)
            {
                var os = OperatingSystemSubject.Derive(host.OperatingSystem, host.OperatingSystemId, host.OperatingSystemVersionId);
                if (os?.Version is not { } version || !osAssessments.TryGetValue((os.SubjectKey, version), out var a))
                    continue;
                healthy |= a.ApplicabilityChecked && a.LastAssessedUtc >= cutoff && a.LastAssessedUtc <= now && a.LastError == null;
                foreach (var match in osMatches[(os.SubjectKey, version)])
                {
                    if (!a.ApplicabilityChecked) return null;
                    matches.Add(new KevMatch(host.Id, match.CveId, os.DisplayName, version));
                }
            }
        }

        if (!healthy && !await HasRecentInstalledPackageAsync(cutoff, now, cancellationToken)) return null;

        var packageMatches = await vulnerabilities.GetKnownExploitedPackageCveMatchesAsync(cancellationToken);
        if (packageMatches.Count > 0)
        {
            var index = packageMatches.ToLookup(m => new PackageTriple(m.Ecosystem, m.Name, m.Version));
            var installed = await packages.GetHostPackageTriplesAsync(
                packageMatches.Select(m => m.Name).Distinct().ToList(),
                packageMatches.Select(m => m.Version).Distinct().ToList(), cancellationToken);
            foreach (var entry in installed)
                foreach (var match in index[entry.Triple])
                    matches.Add(new KevMatch(entry.HostId, match.CveId, entry.Triple.Name, entry.Triple.Version));
        }

        return new KevInventory(catalogue, matches);
    }

    private async Task<bool> HasRecentInstalledPackageAsync(
        DateTimeOffset cutoff, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Distro and major version both matter for OSV. Let the database deduplicate
        // the small set of platform pairs before applying the shared ecosystem rules.
        var platforms = await (
            from a in db.PackageAssessments.AsNoTracking()
            join p in db.InstalledPackages on new { a.Name, a.Version } equals new { p.Name, p.Version }
            join h in db.Hosts on p.HostId equals h.Id
            where h.DeletedAtUtc == null && a.LastError == null && a.LastAssessedUtc >= cutoff && a.LastAssessedUtc <= now
            select new { a.Ecosystem, h.OperatingSystemId, h.OperatingSystemVersionId })
            .Distinct().ToListAsync(cancellationToken);
        return platforms.Any(p => p.Ecosystem == OsvEcosystem.For(p.OperatingSystemId, p.OperatingSystemVersionId));
    }

    public async Task<IReadOnlyList<HostKevExposure>> GetAllAsync(CancellationToken cancellationToken) =>
        await db.HostKevExposures.ToListAsync(cancellationToken);

    public async Task AddAsync(HostKevExposure exposure, CancellationToken cancellationToken) =>
        await db.HostKevExposures.AddAsync(exposure, cancellationToken);

    public void Remove(HostKevExposure exposure) => db.HostKevExposures.Remove(exposure);
}
