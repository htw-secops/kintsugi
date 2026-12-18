using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public sealed class KevExposureRepository(
    ApplicationDbContext db, IVulnerabilityRepository vulnerabilities, IInstalledPackageRepository packages,
    ILogger<KevExposureRepository>? logger = null)
    : IKevExposureRepository
{
    public async Task<DateTimeOffset?> WithRefreshSnapshotAsync(
        Func<KevExposureRefresh, CancellationToken, Task<DateTimeOffset?>> reconcile, CancellationToken cancellationToken)
    {
        // PostgreSQL's default READ COMMITTED takes a new snapshot per statement. A mapping
        // reset between coverage and match queries could otherwise turn a positive into a zero.
        // All three repositories and the unit of work share this scoped context. Only the
        // in-memory test provider lacks transactions.
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken)
            : null;
        try
        {
            var existing = await db.KevExposureRefreshes.SingleOrDefaultAsync(cancellationToken);
            var stamp = existing ?? new KevExposureRefresh();
            if (existing == null) db.KevExposureRefreshes.Add(stamp);
            var committed = await reconcile(stamp, cancellationToken);
            if (committed == null)
            {
                // An unavailable first reading must leave no marker for a later save.
                if (existing == null) db.Entry(stamp).State = EntityState.Detached;
                return null;
            }
            if (transaction != null) await transaction.CommitAsync(cancellationToken);
            return committed;
        }
        catch
        {
            // A competing refresh can win the write. Never reuse the losing generation.
            db.DiscardChanges();
            throw;
        }
    }

    public async Task<KevReading?> ReadAsync(CancellationToken cancellationToken)
    {
        var stamp = await db.KevExposureRefreshes.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (stamp == null) return null;

        // A zero has no rows to pin. Confirm the marker and the empty table in one statement
        // so a concurrent positive refresh cannot look like an all-clear.
        if (stamp.Findings == 0)
            return await db.KevExposureRefreshes.AnyAsync(r => r.SyncedAtUtc == stamp.SyncedAtUtc &&
                !db.HostKevExposures.Any(), cancellationToken) ? new KevReading(stamp, []) : null;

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
        // A reset removes the old assessment before a reviewer has decided what replaces it.
        // Keep that installation pending. Never-mapped and deliberately excluded titles are
        // outside coverage and must not prevent a refresh.
        var cutoff = now.AddHours(-2 * settings.SyncIntervalHours);
        var tracked = db.CpeMappings.AsNoTracking().Where(m => m.Status == CpeMappingStatus.Confirmed ||
            (m.ReconfirmationPending && (m.Status == CpeMappingStatus.Unmapped || m.Status == CpeMappingStatus.Suggested)));
        var current = db.CpeAssessments.AsNoTracking().Where(a =>
            a.ApplicabilityCheckedUtc != null && a.ApplicabilityCheckedUtc == a.LastAssessedUtc &&
            a.LastAssessedUtc >= cutoff && a.LastAssessedUtc <= now && a.LastError == null);
        // Start from installations so a newly installed version without even a queue row is pending.
        // A positive on one subject cannot establish that a different subject tested negative.
        var applications = from m in tracked
                           join app in db.InstalledApplications on m.SubjectKey equals app.Name.ToLower()
                           join h in db.Hosts on app.HostId equals h.Id
                           where m.SubjectKind == CpeSubjectKind.Application && h.DeletedAtUtc == null
                           select new { MappingId = m.Id, m.Status, app.HostId, app.Name, app.Version };
        var coverage = await applications.Select(i => new
        {
            i.HostId,
            Ready = i.Status == CpeMappingStatus.Confirmed &&
                current.Any(a => a.CpeMappingId == i.MappingId && a.Version == i.Version)
        }).Distinct().ToListAsync(cancellationToken);
        var pending = coverage.Where(i => !i.Ready).Select(i => i.HostId).ToHashSet();
        var healthy = coverage.Any(i => i.Ready);

        // Never publish a pre-upgrade, product-only match as verified. The assessment
        // queue prioritises those matches. A failed reassessment keeps their first sighting.
        var appMatches = await (
            from m in db.VulnerabilityMatches.AsNoTracking()
            join v in db.Vulnerabilities on m.VulnerabilityId equals v.Id
            join a in db.CpeAssessments on m.CpeAssessmentId equals a.Id
            join app in applications on new { MappingId = a.CpeMappingId, a.Version } equals new { app.MappingId, app.Version }
            where v.KnownExploited && app.Status == CpeMappingStatus.Confirmed
            select new { app.HostId, v.CveId, app.Name, app.Version, AssessmentId = a.Id, a.ApplicabilityCheckedUtc,
                a.LastAssessedUtc, a.LastError })
            .Distinct().ToListAsync(cancellationToken);
        var blocked = appMatches.FirstOrDefault(m => m.ApplicabilityCheckedUtc != m.LastAssessedUtc || m.LastError != null ||
            m.LastAssessedUtc is not { } at || at < cutoff || at > now);
        if (blocked != null)
        {
            // One assessment can affect many devices. Log its key once and keep inventory,
            // device identifiers and upstream error text out of the diagnostic.
            var reason = blocked.LastError != null ? "failed" :
                blocked.ApplicabilityCheckedUtc == null || blocked.ApplicabilityCheckedUtc != blocked.LastAssessedUtc
                    ? "version check pending" : "outside freshness window";
            logger?.LogWarning("Native KEV refresh waiting for application assessment {AssessmentId} ({Reason})",
                blocked.AssessmentId, reason);
            return null;
        }
        var matches = appMatches.Select(m => new KevMatch(m.HostId, m.CveId, m.Name, m.Version)).ToList();

        var osMappings = tracked.Where(m => m.SubjectKind == CpeSubjectKind.OperatingSystem);
        var osKeys = (await osMappings.Select(m => m.SubjectKey).ToListAsync(cancellationToken)).ToHashSet();
        if (osKeys.Count > 0)
        {
            var ready = (await (from a in current
                               join m in osMappings on a.CpeMappingId equals m.Id
                               where m.Status == CpeMappingStatus.Confirmed
                               select new { m.SubjectKey, a.Version }).ToListAsync(cancellationToken))
                .Select(a => (a.SubjectKey, a.Version)).ToHashSet();
            var osMatches = (await vulnerabilities.GetKnownExploitedOperatingSystemCveMatchesAsync(cancellationToken))
                .ToLookup(m => (m.SubjectKey, m.Version));
            foreach (var host in hosts)
            {
                var os = OperatingSystemSubject.Derive(host.OperatingSystem, host.OperatingSystemId, host.OperatingSystemVersionId);
                if (os == null || !osKeys.Contains(os.SubjectKey)) continue;
                if (os.Version is not { } version || !ready.Contains((os.SubjectKey, version)))
                {
                    pending.Add(host.Id);
                    if (os.Version != null && osMatches.Contains((os.SubjectKey, os.Version))) return null;
                    continue;
                }
                healthy = true;
                foreach (var match in osMatches[(os.SubjectKey, version)])
                    matches.Add(new KevMatch(host.Id, match.CveId, os.DisplayName, version));
            }
        }

        // One grouped query per supported distribution, never per package or host. The exact
        // ecosystem must answer for that installed version, even when it has no KEV matches.
        var currentPackages = db.PackageAssessments.AsNoTracking().Where(a =>
            a.LastAssessedUtc >= cutoff && a.LastAssessedUtc <= now && a.LastError == null);
        foreach (var platform in hosts.GroupBy(h => OsvEcosystem.For(h.OperatingSystemId, h.OperatingSystemVersionId)))
        {
            if (platform.Key is not { } ecosystem) continue;
            var ids = platform.Select(h => h.Id).ToArray();
            var checkedPackages = await db.InstalledPackages.AsNoTracking().Where(p => ids.Contains(p.HostId))
                .Select(p => new
                {
                    p.HostId,
                    Ready = currentPackages.Any(a => a.Ecosystem == ecosystem && a.Name == p.Name && a.Version == p.Version)
                }).Distinct().ToListAsync(cancellationToken);
            healthy |= checkedPackages.Any(p => p.Ready);
            pending.UnionWith(checkedPackages.Where(p => !p.Ready).Select(p => p.HostId));
        }
        if (!healthy) return null;

        var packageMatches = await vulnerabilities.GetKnownExploitedPackageCveMatchesAsync(cancellationToken);
        if (packageMatches.Count > 0)
        {
            var ready = (await currentPackages.Select(a => new { a.Ecosystem, a.Name, a.Version })
                .ToListAsync(cancellationToken)).Select(a => new PackageTriple(a.Ecosystem, a.Name, a.Version)).ToHashSet();
            var index = packageMatches.ToLookup(m => new PackageTriple(m.Ecosystem, m.Name, m.Version));
            var installed = await packages.GetHostPackageTriplesAsync(
                packageMatches.Select(m => m.Name).Distinct().ToList(),
                packageMatches.Select(m => m.Version).Distinct().ToList(), cancellationToken);
            foreach (var entry in installed)
                foreach (var match in index[entry.Triple])
                {
                    if (!ready.Contains(entry.Triple)) return null;
                    matches.Add(new KevMatch(entry.HostId, match.CveId, entry.Triple.Name, entry.Triple.Version));
                }
        }

        // An incomplete host must never lose an existing detection or contribute to an all-clear.
        if (pending.Count > 0 && matches.Count == 0) return null;
        return new KevInventory(catalogue, matches, pending);
    }

    public async Task<IReadOnlyList<HostKevExposure>> GetAllAsync(CancellationToken cancellationToken) =>
        await db.HostKevExposures.ToListAsync(cancellationToken);

    public async Task AddAsync(HostKevExposure exposure, CancellationToken cancellationToken) =>
        await db.HostKevExposures.AddAsync(exposure, cancellationToken);

    public void Remove(HostKevExposure exposure) => db.HostKevExposures.Remove(exposure);
}
