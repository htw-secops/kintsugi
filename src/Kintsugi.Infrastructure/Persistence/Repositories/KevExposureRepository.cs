using System.Data;
using Microsoft.EntityFrameworkCore;
using Kintsugi.Infrastructure.Vulnerabilities;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public sealed class KevExposureRepository(
    ApplicationDbContext db, KevEvidenceStore evidence)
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

    public async Task RecordGapsAsync(DateTimeOffset syncedAtUtc, IReadOnlyList<KevCoverageGap> gaps, CancellationToken cancellationToken)
    {
        var review = await db.KevCoverageReviews.SingleOrDefaultAsync(cancellationToken);
        if (review == null)
        {
            review = new KevCoverageReview();
            db.KevCoverageReviews.Add(review);
        }
        review.Record(syncedAtUtc, gaps);
    }

    public async Task<KevReading?> ReadAsync(CancellationToken cancellationToken)
    {
        var stamp = await db.KevExposureRefreshes.AsNoTracking()
            .Where(_ => db.VulnerabilitySettings.Any(s => s.Enabled && s.KevValidatedUtc != null &&
                s.KevValidatedUtc == s.KevRefreshedUtc))
            .SingleOrDefaultAsync(cancellationToken);
        if (stamp == null) return null;

        // Only a confirmation committed with this marker can suppress an older
        // Framework observation. Pin the marker and held count in one statement.
        if (stamp.Findings == 0)
        {
            var held = stamp.Coverage?.HeldFindings ?? 0;
            return await db.KevExposureRefreshes.AnyAsync(r => r.SyncedAtUtc == stamp.SyncedAtUtc &&
                db.HostKevExposures.Count(e => e.FrameworkConfirmedUtc != r.SyncedAtUtc) == held &&
                !db.HostKevExposures.Any(e => e.LastSeenUtc == r.SyncedAtUtc), cancellationToken) ? new KevReading(stamp, []) : null;
        }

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
                exposure.FirstSeenUtc, exposure.Product, exposure.InstalledVersion, exposure.EvidenceSource,
                exposure.FixedVersion, exposure.Kb, exposure.ProductsJson, host.OperatingSystem, Due = cve == null ? null : cve.KevDueDateUtc,
                Vector = cve == null ? null : cve.CvssVector,
                // An old or missing register record must never exclude a managed detection.
                Status = asset != null && asset.ReceivedAtUtc >= stamp.SyncedAtUtc.AddHours(-24) ? asset.Status : null })
            .ToListAsync(cancellationToken);

        return new KevReading(stamp, rows.Select(r => new KevDetection(
            r.HostId, string.IsNullOrWhiteSpace(r.SerialNumber) ? null : AssetRecord.NormalizeSerial(r.SerialNumber),
            r.Hostname, r.LastSeenUtc, r.Cve, r.FirstSeenUtc, r.Product, r.InstalledVersion,
            r.Due is { } due ? DateOnly.FromDateTime(due.UtcDateTime) : null, r.Status, r.Vector, r.EvidenceSource, r.FixedVersion, r.Kb, r.OperatingSystem,
            Products(r.ProductsJson)?.Where(p => !p.Held).ToArray())).ToList());
    }

    private static KevProductEvidence[]? Products(string? json) =>
        json == null ? null : System.Text.Json.JsonSerializer.Deserialize<KevProductEvidence[]>(json);

    public async Task<KevInventory?> LoadInventoryAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var settings = await db.VulnerabilitySettings.AsNoTracking().Where(s => s.KevValidatedUtc != null && s.KevValidatedUtc == s.KevRefreshedUtc)
            .Select(s => new { s.Enabled, s.KevRefreshedUtc, s.KevCatalogVersion, s.SyncIntervalHours })
            .SingleOrDefaultAsync(cancellationToken);
        if (settings is not { Enabled: true, KevRefreshedUtc: { } catalogue } ||
            catalogue > now || now - catalogue >= KevExposureRefresh.CatalogueMaxAge) return null;

        var entries = await db.Vulnerabilities.AsNoTracking().Where(v => v.KnownExploited)
            .Select(v => new { v.CveId, v.KevVendorProject, v.KevProduct }).ToListAsync(cancellationToken);
        if (entries.Count == 0) return null;
        var hosts = await (
            from host in db.Hosts.AsNoTracking()
            where host.DeletedAtUtc == null
            join receipt in db.SoftwareInventoryReceipts on host.Id equals receipt.HostId into received
            from receipt in received.DefaultIfEmpty()
            // On pre-receipt agents the server timestamp of a definite encryption read
            // was written only by registration. It dates the request, never the build.
            select new KevHost(host.Id, host.SerialNumber, host.OperatingSystem, host.OperatingSystemId,
                host.OperatingSystemVersionId, receipt, host.DiskEncryptionReadUtc, host.LastBootUtc,
                host.WuScanResultCode == 2 && host.WuScanUpdatesFound == 0 && host.OperatingSystemUpdateAvailable == false &&
                    host.RestartRequiredSinceUtc == null ? host.WuScanAtUtc : null,
                host.LastFrameworkOfferUtc, host.RunningKernel)).ToListAsync(cancellationToken);
        if (hosts.Count == 0) return null;
        var byId = hosts.ToDictionary(h => h.Id);
        var previous = await db.HostKevExposures.AsNoTracking()
            .Select(e => new { e.HostId, e.Cve, e.Product, e.EvidenceSource, e.ProductsJson, e.FirstSeenUtc, e.LastSeenUtc })
            .ToListAsync(cancellationToken);
        var prior = previous.SelectMany(e => Products(e.ProductsJson) is { Length: > 0 } products
            ? products.Select(p => new KevPrior(e.HostId, e.Cve, p.Product, p.Source, p, e.FirstSeenUtc, e.LastSeenUtc))
            : [new KevPrior(e.HostId, e.Cve, e.Product, e.EvidenceSource)]).ToList();
        var mappings = await db.CpeMappings.AsNoTracking().ToListAsync(cancellationToken);
        var overrides = await db.CveNotAffected.AsNoTracking().ToListAsync(cancellationToken);
        var assessments = await db.CpeAssessments.AsNoTracking()
            .Select(a => new KevAssessment(a.CpeMappingId, a.Version, a.LastAssessedUtc,
                a.ApplicabilityCheckedUtc, a.LastError != null)).ToListAsync(cancellationToken);
        var proofs = await (
            from match in db.VulnerabilityMatches.AsNoTracking()
            join v in db.Vulnerabilities on match.VulnerabilityId equals v.Id
            join a in db.CpeAssessments on match.CpeAssessmentId equals a.Id
            where v.KnownExploited
            select new KevProof(a.CpeMappingId, a.Version, v.CveId, match.VersionProvenUtc))
            .ToListAsync(cancellationToken);
        var cutoff = now.AddHours(-2 * settings.SyncIntervalHours);
        var readyAfter = cutoff + KevExposureRefresh.Interval;
        var cisaIds = entries.Select(e => e.CveId).ToArray();
        var catalogueIds = cisaIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var inventory = new KevInventoryBuilder(now, cutoff, catalogue, settings.KevCatalogVersion,
            catalogueIds,
            entries.Where(e => string.Equals(e.KevVendorProject, "Microsoft", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.CveId).ToHashSet(StringComparer.OrdinalIgnoreCase),
            hosts, prior, mappings, overrides, assessments, proofs, evidence.Current,
            entries.Select(e => (e.CveId, e.KevVendorProject, e.KevProduct)));
        var observedAfter = now + KevExposureRefresh.Interval - KevInventoryBuilder.InventoryMaxAge;
        var legacyIds = hosts.Where(h => h.Receipt == null && h.Platform == "windows" &&
            h.RegistrationUtc > observedAfter && h.RegistrationUtc <= now && h.BootUtc != null)
            .Select(h => h.Id).ToArray();
        // Include conflicting operations too. The agent replaces its bounded history as
        // a unit. One query for the whole cohort, skipped once clients have checked in.
        var legacyHistory = legacyIds.Length == 0 ? null : (await db.HostUpdateHistory.AsNoTracking()
            .Where(e => legacyIds.Contains(e.HostId)).ToListAsync(cancellationToken)).ToLookup(e => e.HostId);
        foreach (var host in hosts)
        {
            inventory.OperatingSystem(host, legacyHistory?[host.Id]);
            inventory.AdditionalApplications(host);
        }

        // Project only the installed facts. Reuse one decision per product/version/platform.
        var apps = from app in db.InstalledApplications.AsNoTracking()
                   join h in db.Hosts on app.HostId equals h.Id
                   join manager in db.InstalledApplications on app.ParentApplicationId equals manager.Id into managers
                   from manager in managers.DefaultIfEmpty()
                   where h.DeletedAtUtc == null
                   select new { app.HostId, app.Name, app.Version, app.PerUserOnly, app.Publisher,
                       Installer = app.ParentApplicationId == null && app.UpdatedAtUtc == null ? app.ApplicationIdentifier : null,
                       ManagesPackages = app.ParentApplicationId == null && app.ApplicationIdentifier != null &&
                           app.ApplicationIdentifier.ToLower() == app.Name.ToLower() &&
                           db.InstalledApplications.Any(child => child.ParentApplicationId == app.Id && child.HostId == app.HostId),
                       Winget = manager != null && manager.HostId == app.HostId && manager.Name.ToLower() == "winget"
                           ? app.ApplicationIdentifier : null,
                       Observed = app.UpdatedAtUtc == null ? (DateTimeOffset?)app.CreatedAtUtc : null };
        await foreach (var app in apps.AsAsyncEnumerable().WithCancellation(cancellationToken))
            inventory.Application(byId[app.HostId], app.Name, app.Version, app.PerUserOnly, observed: app.Observed,
                winget: app.Winget, publisher: app.Publisher, installer: app.Installer, managesPackages: app.ManagesPackages);

        foreach (var host in hosts)
            if (host.Receipt?.RecentProfilesJson != null) inventory.RecentProfiles(host);

        // Read once for all Windows hosts. No contact with Microsoft, per-host queries,
        // or data from the agent's retained WindowsUpdateState JSON during reconciliation.
        if (hosts.Any(h => h.Platform == "windows"))
        {
            var offers = await db.HostUpdateDownloads.AsNoTracking()
                .Where(d => d.Title.ToLower().Contains(".net framework") && d.LastReportedUtc <= now)
                .ToListAsync(cancellationToken);
            if (offers.Count > 0)
            {
                var offerHosts = offers.Select(o => o.HostId).Distinct().ToArray();
                var updates = offers.Select(o => o.UpdateId.ToLowerInvariant()).Distinct().ToArray();
                var history = (await db.HostUpdateHistory.AsNoTracking()
                    .Where(e => offerHosts.Contains(e.HostId) && e.Operation == UpdateHistoryOperation.Install &&
                        (e.Result == UpdateHistoryResult.Succeeded || e.Result == UpdateHistoryResult.SucceededWithErrors) &&
                        (e.Title.ToLower().Contains(".net framework") || (e.UpdateId != null && updates.Contains(e.UpdateId.ToLower()))))
                    .ToListAsync(cancellationToken)).ToLookup(e => e.HostId);
                foreach (var offer in offers)
                    if (byId.TryGetValue(offer.HostId, out var host)) inventory.FrameworkOffer(host, offer, history[host.Id]);
            }

            // Set queries, including competing operations. An old report without a
            // positive installed-state read cannot establish a repair. Even a differently
            // titled pending update blocks certification from a supposedly empty scan.
            var checkedIds = hosts.Where(h => h.Platform == "windows" && h.NoUpdatesScanUtc > observedAfter &&
                h.Receipt?.HasCurrentRegistration() == true).Select(h => h.Id).ToArray();
            if (checkedIds.Length != 0)
            {
                var installed = await db.HostUpdateHistory.AsNoTracking().Where(e => checkedIds.Contains(e.HostId) &&
                    e.InstalledOnBuild != null && e.CreatedAtUtc > observedAfter && e.CreatedAtUtc <= now &&
                    !db.HostUpdateDownloads.Any(d => d.HostId == e.HostId))
                    .Select(e => new { e.HostId, e.UpdateId }).ToListAsync(cancellationToken);
                if (installed.Count != 0)
                {
                    var ids = installed.Select(i => i.HostId).Distinct().ToArray();
                    var keys = installed.Select(i => i.UpdateId?.ToLowerInvariant()).OfType<string>().Distinct().ToArray();
                    var snapshots = await db.HostUpdateHistory.AsNoTracking().Where(e => ids.Contains(e.HostId) &&
                        (e.InstalledOnBuild != null || e.Operation == UpdateHistoryOperation.Uninstall ||
                        e.Title.ToLower().Contains("framework") || (e.UpdateId != null && keys.Contains(e.UpdateId.ToLower()))))
                        .ToListAsync(cancellationToken);
                    foreach (var snapshot in snapshots.GroupBy(e => e.HostId))
                        inventory.FrameworkInstalled(byId[snapshot.Key], snapshot);
                }
            }
        }

        // Aggregate the package cross-product in SQL, including missing queue rows. Fetch individual
        // installations only for KEVs and the previous products whose closure needs proof.
        foreach (var platform in hosts.Where(h => h.Platform == "linux").GroupBy(h => (h.Ecosystem, h.Archive)))
        {
            var ids = platform.Select(h => h.Id).ToArray();
            var installed = db.InstalledPackages.AsNoTracking().Where(p => ids.Contains(p.HostId));
            var archive = platform.Key.Archive;
            if (platform.Key.Ecosystem is not { } ecosystem)
            {
                foreach (var group in await installed.GroupBy(p => p.HostId)
                    .Select(g => new { Id = g.Key, Count = g.Count() }).ToListAsync(cancellationToken))
                    inventory.PackageTotals(group.Id, group.Count, 0, 0, 0, null);
                continue;
            }

            var queue = db.PackageAssessments.AsNoTracking().Where(a => a.Ecosystem == ecosystem);
            var packages = from p in installed
                           join a in queue on new { p.Name, p.Version } equals new { a.Name, a.Version } into assessmentsForVersion
                           from a in assessmentsForVersion.DefaultIfEmpty()
                           select new
                           {
                               p.HostId, p.Name, p.Version, p.Source, AssessmentId = (Guid?)a.Id,
                               Observed = p.UpdatedAtUtc == null ? (DateTimeOffset?)p.CreatedAtUtc : null,
                               Eligible = archive == null || (p.UbuntuArchive == archive && p.Source == "dpkg"),
                               Failed = a.LastError != null, Assessed = a.LastAssessedUtc,
                               Ready = (archive == null || (p.UbuntuArchive == archive && p.Source == "dpkg")) &&
                                   a.LastAssessedUtc > readyAfter && a.LastAssessedUtc <= now && a.LastError == null &&
                                   a.ResolutionCheckedUtc != null && a.ResolutionCheckedUtc == a.LastAssessedUtc
                           };
            var totals = await packages.GroupBy(p => p.HostId).Select(g => new
            {
                HostId = g.Key, Count = g.Count(), Ready = g.Count(p => p.Ready),
                Unsupported = g.Count(p => !p.Eligible), Failed = g.Count(p => p.Eligible && p.Failed),
                Stale = g.Count(p => p.Eligible && (p.Assessed <= readyAfter || p.Assessed > now)),
                FirstRow = g.Min(p => p.Observed), LastRow = g.Max(p => p.Observed),
                OriginalDpkg = g.Count(p => p.Observed != null && p.Source == "dpkg"),
                Oldest = g.Min(p => p.Ready ? p.Assessed : null)
            }).ToListAsync(cancellationToken);
            var preReceipt = platform.Where(h => h.Receipt == null && h.OsId == "ubuntu")
                .Select(h => h.Id).ToArray();
            var markers = preReceipt.Length == 0 ? null : (await installed
                .Where(p => preReceipt.Contains(p.HostId) && (p.Name == "ubuntu-release-upgrader" ||
                    p.Name == "distro-info-data" || p.Name == "base-files"))
                .Select(p => new { p.HostId, p.Name, p.Version }).ToListAsync(cancellationToken))
                .ToLookup(p => p.HostId, p => (p.Name, p.Version));
            foreach (var t in totals)
            {
                inventory.PackageEvidence(byId[t.HostId], t.Count, t.Ready, t.FirstRow, t.LastRow,
                    t.OriginalDpkg == t.Count, markers?[t.HostId] ?? []);
                inventory.PackageTotals(t.HostId, t.Count, t.Ready, t.Failed, t.Stale, t.Oldest, t.Unsupported);
            }
            // IP-1340: a kernel package is hidden as "installed, not running" only on a host whose own packages show the running
            // kernel's ABI (KernelPackages.IsHidden); on Debian the source version never does, so all are counted.
            var kernelHosts = platform.Where(h => h.RunningKernel != null).Select(h => h.Id).ToArray();
            var kernelRows = kernelHosts.Length == 0 ? [] : await installed
                .Where(p => kernelHosts.Contains(p.HostId) && p.Name.StartsWith("linux"))
                .Select(p => new { p.HostId, p.Name, p.Version }).ToListAsync(cancellationToken);
            var kernelVersions = kernelRows.Where(p => KernelPackages.IsKernelPackage(p.Name))
                .ToLookup(p => p.HostId, p => (string?)p.Version);
            bool Hidden(Guid host, string name, string version) =>
                KernelPackages.IsHidden(name, version, byId[host].RunningKernel, kernelVersions.Contains(host) ? kernelVersions[host] : []);
            var matches = await (
                from p in packages
                join m in db.PackageVulnerabilityMatches on p.AssessmentId equals m.PackageAssessmentId
                join v in db.Vulnerabilities on m.VulnerabilityId equals v.Id
                where p.Ready && v.KnownExploited
                select new { p.HostId, p.Name, p.Version, p.Source, p.Observed, p.Assessed, v.CveId }).ToListAsync(cancellationToken);
            foreach (var p in matches)
            {
                // A kernel package of another ABI than the running kernel is installed, not running (IP-1340): not an open KEV.
                // Left out here, the ordinary closure below (PackageChecked) retires a finding it held before.
                if (Hidden(p.HostId, p.Name, p.Version)) continue;
                inventory.PackageMatch(p.HostId, p.Name, p.Version, p.CveId);
                inventory.ObservedPackage(byId[p.HostId], p.Name, p.Version, p.Source, p.CveId, p.Observed, p.Assessed!.Value);
            }

            // Keep independently established positives when another notice is unresolved.
            // Restrict the SQL join to affected package versions. Never use a partial result
            // for negative evidence or count the package as completely assessed.
            var candidates = queue.Where(a => a.LastError != null && a.PartialCveIds != null &&
                a.PartialEvidenceUtc == a.LastAssessedUtc && a.PartialEvidenceUtc > readyAfter &&
                a.PartialEvidenceUtc <= now);
            // Npgsql translates this prefilter to array overlap. Other providers still use
            // the exact same catalogue intersection below.
            if (db.Database.IsNpgsql())
                candidates = candidates.Where(a => a.PartialCveIds!.Any(c => cisaIds.Contains(c)));
            var partial = await (
                from a in candidates
                join p in installed on new { a.Name, a.Version } equals new { p.Name, p.Version }
                where archive == null || (p.UbuntuArchive == archive && p.Source == "dpkg")
                select new { p.HostId, p.Name, p.Version, p.Source, a.PartialEvidenceUtc, a.PartialCveIds,
                    Observed = p.UpdatedAtUtc == null ? (DateTimeOffset?)p.CreatedAtUtc : null })
                .ToListAsync(cancellationToken);
            foreach (var p in partial.Where(p => !Hidden(p.HostId, p.Name, p.Version)))
                foreach (var cve in p.PartialCveIds!.Where(catalogueIds.Contains))
                {
                    inventory.PartialPackageMatch(p.HostId, p.Name, p.Version, cve, p.PartialEvidenceUtc!.Value);
                    inventory.ObservedPackage(byId[p.HostId], p.Name, p.Version, p.Source, cve, p.Observed, p.PartialEvidenceUtc.Value);
                }

            var held = prior.Where(p => p.IsPackage && p.Product != null && ids.Contains(p.HostId)).ToList();
            if (held.Count == 0) continue;
            var names = held.Select(p => p.Product!).Distinct().ToArray();
            var incomplete = (await packages.Where(p => names.Contains(p.Name) && !p.Ready)
                .Select(p => new { p.HostId, p.Name }).Distinct().ToListAsync(cancellationToken))
                .Select(p => (p.HostId, p.Name)).ToHashSet();
            foreach (var p in held)
                if (!incomplete.Contains((p.HostId, p.Product!))) inventory.PackageChecked(p.HostId, p.Product!);
        }
        return inventory.Build();
    }

    public async Task<IReadOnlyList<KevDeviceClock>> GetClocksAsync(CancellationToken cancellationToken) =>
        await db.KevDeviceClocks.ToListAsync(cancellationToken);

    public void AddClock(KevDeviceClock clock) => db.KevDeviceClocks.Add(clock);
    public void RemoveClock(KevDeviceClock clock) => db.KevDeviceClocks.Remove(clock);

    public async Task<IReadOnlyList<HostKevExposure>> GetAllAsync(CancellationToken cancellationToken) =>
        await db.HostKevExposures.ToListAsync(cancellationToken);

    public async Task AddAsync(HostKevExposure exposure, CancellationToken cancellationToken) =>
        await db.HostKevExposures.AddAsync(exposure, cancellationToken);

    public void Remove(HostKevExposure exposure) => db.HostKevExposures.Remove(exposure);
}
