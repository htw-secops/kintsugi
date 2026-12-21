using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.ManagedApplications;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class UpgradePathRepository : IUpgradePathRepository
{
    private readonly ApplicationDbContext _context;

    public UpgradePathRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    // Case-insensitive on ApplicationName: the scan planner groups installed-application variants
    // case-insensitively (PrepareUpgradePathScanQueryHandler), so the casing a given scan settles on
    // for e.g. a Homebrew cask can differ run to run depending on which host's data it happens to
    // see first. An exact, case-sensitive match here would miss an existing row stored under a
    // different casing and insert a brand new one instead of updating it — which, since the DB's
    // uniqueness constraint is itself case-sensitive, silently accumulates duplicate rows for the
    // same application until GetSummariesAsync's dictionary keying (also case-insensitive) collides
    // on them and throws. See BuildByNameAndPlatformLookup for the read-side half of this.
    public Task<UpgradePath?> GetAsync(string applicationName, string platform, CancellationToken cancellationToken) =>
        _context.UpgradePaths.FirstOrDefaultAsync(
            p => p.ApplicationName.ToLower() == applicationName.ToLower() && p.Platform == platform,
            cancellationToken);

    public Task<UpgradePath?> GetByApplicationIdentifierAsync(string applicationIdentifier, CancellationToken cancellationToken) =>
        _context.UpgradePaths.FirstOrDefaultAsync(p => p.ApplicationIdentifier == applicationIdentifier, cancellationToken);

    public async Task AddAsync(UpgradePath upgradePath, CancellationToken cancellationToken) =>
        await _context.UpgradePaths.AddAsync(upgradePath, cancellationToken);

    public async Task<IReadOnlyList<UpgradePath>> GetAllForApplicationAsync(string applicationName, CancellationToken cancellationToken) =>
        await _context.UpgradePaths
            .Where(p => p.ApplicationName.ToLower() == applicationName.ToLower())
            .ToListAsync(cancellationToken);

    public void Remove(UpgradePath upgradePath) => _context.UpgradePaths.Remove(upgradePath);

    public Task<string?> FindExistingSignatureForScriptAsync(string script, CancellationToken cancellationToken) =>
        _context.UpgradePaths
            .Where(p => p.Script == script && p.ScriptSignature != null)
            .Select(p => p.ScriptSignature)
            .FirstOrDefaultAsync(cancellationToken);

    public async Task<PackageManagerBucketScript?> GetSignedPackageManagerScriptAsync(string platform, CancellationToken cancellationToken)
    {
        // Grouped by text, not by (text, signature): ECDSA signatures are randomised, so the same
        // bytes signed twice carry two different strings, and any one of them verifies. Min() picks
        // one deterministically.
        var reviewed = await _context.UpgradePaths
            .Where(p => p.Platform == platform && p.Method == UpgradeMethod.Script && p.Script != null && p.ScriptSignature != null)
            .GroupBy(p => p.Script!)
            .Select(g => new { Script = g.Key, Signature = g.Min(p => p.ScriptSignature)!, Rows = g.Count() })
            .OrderByDescending(x => x.Rows)
            .ThenBy(x => x.Script)
            .FirstOrDefaultAsync(cancellationToken);

        return reviewed is null ? null : new PackageManagerBucketScript(reviewed.Script, reviewed.Signature);
    }

    public async Task<IReadOnlyList<UpgradePath>> GetRowsWithoutScriptSignatureAsync(CancellationToken cancellationToken) =>
        await _context.UpgradePaths
            .Where(p => p.ScriptSignature == null)
            .OrderBy(p => p.ApplicationName)
            .ThenBy(p => p.Platform)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<UpgradePath>> GetUnsignedRowsWithScriptAsync(string script, CancellationToken cancellationToken) =>
        await _context.UpgradePaths
            .Where(p => p.Script == script && p.ScriptSignature == null)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<UpgradeStatusDto>> GetStatusesAsync(string serialNumber, CancellationToken cancellationToken)
    {
        // Scoped to one host, so this is bounded by how many applications one machine has — small
        // regardless of fleet size.
        var installed = await _context.InstalledApplications
            .Join(_context.Hosts, a => a.HostId, h => h.Id, (a, h) => new
            {
                a.HostId,
                a.Name,
                a.Version,
                a.UpdateAvailable,
                a.ApplicationIdentifier,
                a.ParentApplicationId,
                a.PerUserOnly,
                h.Hostname,
                h.SerialNumber,
                h.OperatingSystem
            })
            .Where(x => x.SerialNumber == serialNumber)
            .ToListAsync(cancellationToken);

        // What Kintsugi last installed of each application whose version this host cannot read, so a successful
        // install settles it rather than repeating every run (InstallationRules.UpdateAvailableSinceKintsugiInstall).
        var lastInstalled = await LastInstalledVersionsAsync(
            installed.Where(x => !VersionComparer.IsReadable(x.Version)).Select(x => (x.HostId, x.Name)).ToList(), cancellationToken);

        // Only the rows ResolvePath can pick for this host: it keys on the lower-cased name, so no other row is
        // ever used. Loading the whole table here read every row's Script on every work-list request, about one
        // a second across the fleet; once the shared winget script sat on 418 rows that was tens of megabytes a
        // call, and it saturated the database and OOM-killed the Cloud SQL proxy (2026-11-26).
        var upgradePaths = await PathsNamedAsync(installed.Select(x => x.Name), cancellationToken);
        var byNameAndPlatform = BuildByNameAndPlatformLookup(upgradePaths);
        var packageManagerNames = await LoadPackageManagerNamesAsync(installed.Select(x => x.ParentApplicationId), cancellationToken);
        var managed = await LoadManagedNamesAsync(cancellationToken);
        var sameHost = installed.Select(x => new InstallationRules.Installation(x.Name, x.Version, x.ApplicationIdentifier, x.ParentApplicationId, x.UpdateAvailable, x.PerUserOnly)).ToList();

        var results = new List<UpgradeStatusDto>();

        foreach (var app in installed)
        {
            // What this returns is what the agent is told to patch. An application another tool patches
            // is left out, so the agent has no row for it and does nothing: Kintsugi stepping back is
            // the whole meaning of marking it. (Its script, if it has one, is kept — unmark it and the
            // agent sees it again.)
            if (managed.ContainsKey(app.Name))
            {
                continue;
            }

            var packageManager = PackageManagerOf(packageManagerNames, app.ParentApplicationId);
            var path = ResolvePath(byNameAndPlatform, app.Name, app.OperatingSystem, packageManager);
            if (path is null)
            {
                continue;
            }

            var row = new InstallationRules.Installation(app.Name, app.Version, app.ApplicationIdentifier, app.ParentApplicationId, app.UpdateAvailable, app.PerUserOnly);

            // Installed for one person only: SYSTEM cannot update it, so no script is served for it at all, as for an
            // application another tool patches (IP-1176). A software title's removal of it is an action row, added by
            // GetUpgradeStatusesQueryHandler apart from this, and is still served.
            if (!InstallationRules.IsServedAnUpgrade(row))
            {
                continue;
            }

            var updateAvailable = (InstallationRules.UpdateAvailableSinceKintsugiInstall(
                        app.Version, path.LatestVersion, lastInstalled.GetValueOrDefault(app.Name))
                    ?? ComputeUpdateAvailable(path, app.Version, app.UpdateAvailable))
                && !InstallationRules.IsSuperseded(row, sameHost, path.LatestVersion);

            results.Add(new UpgradeStatusDto(
                app.Name,
                app.Hostname,
                app.SerialNumber,
                app.Version,
                path.LatestVersion,
                updateAvailable,
                path.Status,
                path.Method,
                path.DownloadUrl,
                path.Command,
                path.Instructions,
                path.SourceUrl,
                path.Notes,
                path.CheckedUtc,
                path.Script,
                // An id the agent would refuse is not served: with none, `is_patchable` skips the row quietly,
                // where a refused one was fetched, refused and reported as a failed patch every cycle.
                InstallationRules.IsUsableIdentifier(app.ApplicationIdentifier) ? app.ApplicationIdentifier : null,
                path.ScriptSignature,
                path.CommandSignature,
                packageManager));
        }

        return results
            .OrderByDescending(r => r.UpdateAvailable)
            .ThenBy(r => r.ApplicationName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<UpgradePath?> ResolveForHostAsync(string serialNumber, string applicationName, CancellationToken cancellationToken)
    {
        // Deliberately the same three steps GetStatusesAsync takes, through the same ResolvePath —
        // this answers "which row would that agent have been served for this application?", and an
        // approximation of it (the host's OS bucket alone, say) is exactly the wrong answer for
        // every package-manager-managed installation.
        var app = await _context.InstalledApplications
            .Join(_context.Hosts, a => a.HostId, h => h.Id, (a, h) => new { a.Name, a.ParentApplicationId, h.SerialNumber, h.OperatingSystem })
            .Where(x => x.SerialNumber == serialNumber && x.Name.ToLower() == applicationName.ToLower())
            .FirstOrDefaultAsync(cancellationToken);

        if (app is null)
        {
            return null;
        }

        var upgradePaths = await PathsNamedAsync([app.Name], cancellationToken);
        var packageManagerNames = await LoadPackageManagerNamesAsync([app.ParentApplicationId], cancellationToken);

        return ResolvePath(
            BuildByNameAndPlatformLookup(upgradePaths),
            app.Name,
            app.OperatingSystem,
            PackageManagerOf(packageManagerNames, app.ParentApplicationId));
    }

    /// <summary>
    /// For each of one host's applications in <paramref name="apps"/>, the version its newest ApplicationPatched event
    /// says Kintsugi installed, keyed by name ignoring case. An application whose newest event carries no readable
    /// version ("removed", "installed") is left out: that event, not an older install, is the latest word on it.
    /// Read only for applications whose inventory version is unreadable, which on most hosts is none, so most work
    /// lists make no extra query. Events are kept for the activity retention (6 months by default); past it the
    /// application is installed once more, and remembered again.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>> LastInstalledVersionsAsync(
        IReadOnlyList<(Guid HostId, string Name)> apps, CancellationToken cancellationToken)
    {
        var remembered = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (apps.Count == 0)
        {
            return remembered;
        }

        // One host: GetStatusesAsync is scoped by serial number.
        var hostId = apps[0].HostId;
        var lowered = apps.Select(a => a.Name.ToLowerInvariant()).Distinct().ToList();
        var events = await _context.HostEvents.AsNoTracking()
            .Where(e => e.HostId == hostId && e.Kind == HostEventKind.ApplicationPatched && lowered.Contains(e.Subject.ToLower()))
            .OrderByDescending(e => e.OccurredUtc)
            .Select(e => new { e.Subject, e.ToVersion })
            .ToListAsync(cancellationToken);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in events)
        {
            if (seen.Add(e.Subject) && VersionComparer.IsReadable(e.ToVersion))
            {
                remembered[e.Subject] = e.ToVersion!;
            }
        }

        return remembered;
    }

    /// <summary>The upgrade paths whose name is one of <paramref name="names"/>, ignoring case: everything
    /// <see cref="ResolvePath"/> can choose from for those applications, and nothing else. One host's names, so
    /// bounded by what one machine has installed, not by the fleet.</summary>
    private async Task<List<UpgradePath>> PathsNamedAsync(IEnumerable<string> names, CancellationToken cancellationToken)
    {
        // shortcut: Postgres lower() and ToLowerInvariant agree on ASCII and ordinary accented letters; a name whose
        // case differs only in a letter they fold differently would miss its row. Add a lower(name) column if one does.
        var lowered = names.Select(n => n.ToLowerInvariant()).Distinct().ToList();
        return await _context.UpgradePaths
            .Where(p => lowered.Contains(p.ApplicationName.ToLower()))
            .ToListAsync(cancellationToken);
    }

    /// <summary>The names of the applications another tool patches, compared without regard to case.</summary>
    private async Task<ManagedOwnerLookup> LoadManagedNamesAsync(CancellationToken cancellationToken) =>
        new((await _context.ManagedApplications.Select(a => new { a.ApplicationName, a.Owner }).ToListAsync(cancellationToken))
            .Select(a => new KeyValuePair<string, string>(a.ApplicationName, a.Owner)));

    /// <inheritdoc />
    public async Task<IReadOnlyList<UpgradeStatusDto>> GetOutdatedStatusesAsync(CancellationToken cancellationToken)
    {
        var installed = await _context.InstalledApplications
            .Join(_context.Hosts, a => a.HostId, h => h.Id, (a, h) => new
            {
                a.Name,
                a.Version,
                a.UpdateAvailable,
                a.ApplicationIdentifier,
                a.ParentApplicationId,
                a.PerUserOnly,
                a.HostId,
                h.Hostname,
                h.SerialNumber,
                h.OperatingSystem,
                h.DeletedAtUtc
            })
            // A host pending removal is already hidden from the hosts list, so its applications must
            // not turn up here either — otherwise the Vanta sync would carry vulnerabilities for a
            // machine no component record is being synced for, and every one of them would name a
            // uniqueId Vanta does not hold.
            .Where(x => x.DeletedAtUtc == null)
            .ToListAsync(cancellationToken);

        var upgradePaths = await _context.UpgradePaths.ToListAsync(cancellationToken);
        var byNameAndPlatform = BuildByNameAndPlatformLookup(upgradePaths);
        var packageManagerNames = await LoadPackageManagerNamesAsync(installed.Select(x => x.ParentApplicationId), cancellationToken);
        var byHost = installed.ToLookup(
            x => x.HostId,
            x => new InstallationRules.Installation(x.Name, x.Version, x.ApplicationIdentifier, x.ParentApplicationId, x.UpdateAvailable, x.PerUserOnly));

        var results = new List<UpgradeStatusDto>();

        foreach (var app in installed)
        {
            var packageManager = PackageManagerOf(packageManagerNames, app.ParentApplicationId);
            var path = ResolvePath(byNameAndPlatform, app.Name, app.OperatingSystem, packageManager);
            if (path is null
                || !ComputeUpdateAvailable(path, app.Version, app.UpdateAvailable)
                || InstallationRules.IsSuperseded(
                    new(app.Name, app.Version, app.ApplicationIdentifier, app.ParentApplicationId, app.UpdateAvailable, app.PerUserOnly),
                    byHost[app.HostId],
                    path.LatestVersion))
            {
                continue;
            }

            results.Add(new UpgradeStatusDto(
                app.Name,
                app.Hostname,
                app.SerialNumber,
                app.Version,
                path.LatestVersion,
                true,
                path.Status,
                path.Method,
                path.DownloadUrl,
                path.Command,
                path.Instructions,
                path.SourceUrl,
                path.Notes,
                path.CheckedUtc,
                path.Script,
                app.ApplicationIdentifier,
                path.ScriptSignature,
                path.CommandSignature,
                packageManager));
        }

        return results;
    }

    public async Task<IReadOnlyList<UpgradePathStatusRow>> GetPathStatusesAsync(CancellationToken cancellationToken) =>
        await _context.UpgradePaths.AsNoTracking()
            .Select(p => new UpgradePathStatusRow(p.ApplicationName, p.Platform, p.Status, p.ScriptSignature != null || p.CommandSignature != null))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<UpgradePathSummaryDto>> GetSummariesAsync(CancellationToken cancellationToken)
    {
        // Host identity (not just an aggregate count) has to survive into this method now, so the
        // Applications page can flag exactly which hosts are behind on a given application — same
        // full materialization GetInstallationPatchStatusesAsync does below, and bounded the same
        // way (by total installed-application rows, not by anything larger).
        var installed = await _context.InstalledApplications
            .Join(_context.Hosts, a => a.HostId, h => h.Id, (a, h) => new { a.Name, a.Version, a.UpdateAvailable, a.HostId, a.ParentApplicationId, a.ApplicationIdentifier, a.PerUserOnly, h.Hostname, h.OperatingSystem })
            .ToListAsync(cancellationToken);

        // Every column the list shows, and whether a script exists and is signed, but never the script: whole
        // rows were 12 MB of script text on every Applications poll, and every tab polls each minute (2026-11-27).
        var heads = await _context.UpgradePaths
            .Select(p => new PathSummaryHead(
                p.ApplicationName, p.Platform, p.Status, p.LatestVersion, p.Method, p.DownloadUrl, p.Command,
                p.Instructions, p.SourceUrl, p.Notes, p.CheckedUtc, p.Script != null, p.ScriptSignature != null))
            .ToListAsync(cancellationToken);
        var byNameAndPlatform = BuildByNameAndPlatformLookup(heads, p => p.ApplicationName, p => p.Platform, p => p.CheckedUtc);
        var packageManagerNames = await LoadPackageManagerNamesAsync(installed.Select(x => x.ParentApplicationId), cancellationToken);
        var byHost = installed.ToLookup(
            x => x.HostId,
            x => new InstallationRules.Installation(x.Name, x.Version, x.ApplicationIdentifier, x.ParentApplicationId, x.UpdateAvailable, x.PerUserOnly));

        var results = new List<UpgradePathSummaryDto>();

        foreach (var appGroup in installed.GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
        {
            // Grouped by the row each installation actually resolves to, not by the host's OS
            // bucket: a package-manager-managed installation resolves to its *manager's* bucket, so
            // the same application name installed from Homebrew on a Mac and from winget on a PC is
            // two summary rows with two different scripts — which is exactly the distinction the
            // OS-only grouping used to collapse (and, before per-manager buckets, silently handed
            // the Windows host a bash script over).
            var resolved = appGroup
                .Select(x => (Row: x, Path: ResolvePath(byNameAndPlatform, x.Name, x.OperatingSystem, PackageManagerOf(packageManagerNames, x.ParentApplicationId))))
                .Where(x => x.Path is not null);

            foreach (var platformGroup in resolved.GroupBy(x => x.Path!.Platform, x => x.Row, StringComparer.Ordinal))
            {
                var path = byNameAndPlatform[(appGroup.Key.ToLowerInvariant(), platformGroup.Key)];

                var hostCount = platformGroup.Select(x => x.HostId).Distinct().Count();
                // Per installation, then per host: a host is behind if any of its installations
                // is, and current only when one is definitely current. An installation whose
                // status is unknown — no LatestVersion yet (an unresearched app, a self-update
                // command, an unrecognized package manager) and no verdict from its manager —
                // counts on neither side rather than being guessed at, which is why the two counts
                // need not sum to hostCount.
                var statuses = platformGroup
                    .Select(x => (x.HostId, x.Hostname, Status: InstallationUpdateStatus(
                        path.LatestVersion,
                        new(x.Name, x.Version, x.ApplicationIdentifier, x.ParentApplicationId, x.UpdateAvailable, x.PerUserOnly),
                        byHost[x.HostId])))
                    .ToList();
                var upToDateCount = statuses.Where(x => x.Status == false).Select(x => x.HostId).Distinct().Count();
                var updateAvailableCount = statuses.Where(x => x.Status == true).Select(x => x.HostId).Distinct().Count();
                // The hosts whose installation resolved to *this* bucket, which is not the
                // application-level host list the Applications page also holds: that one is keyed
                // on the application's name alone, so an application installed from Homebrew on a
                // Mac and from winget on a PC has one list spanning both while being two rows here.
                // Filtering the table on it kept the pm:Homebrew row on screen under a Windows
                // host filter.
                var hostNames = platformGroup
                    .Select(x => x.Hostname)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(h => h, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var hostNamesNeedingUpdate = statuses
                    .Where(x => x.Status == true)
                    .Select(x => x.Hostname)
                    .Distinct()
                    .OrderBy(h => h, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                results.Add(new UpgradePathSummaryDto(
                    appGroup.Key,
                    // The row's own bucket — an OS one for an AI-researched row, its manager's for a
                    // package-manager-managed one. This round-trips back to the API (e.g. the
                    // Applications page's per-row instructions panel) as the platform that has to
                    // match the item PrepareUpgradePathScanQueryHandler builds for it.
                    path.Platform,
                    path.Status,
                    path.LatestVersion,
                    path.Method,
                    path.DownloadUrl,
                    path.Command,
                    path.Instructions,
                    path.SourceUrl,
                    path.Notes,
                    path.CheckedUtc,
                    hostCount,
                    upToDateCount,
                    updateAvailableCount,
                    hostNames,
                    hostNamesNeedingUpdate,
                    path.HasScript,
                    path.ScriptSigned));
            }
        }

        return results
            .OrderByDescending(r => r.UpdateAvailableHostCount)
            .ThenBy(r => r.ApplicationName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<UpgradePath>> GetScriptUpgradePathsAsync(CancellationToken cancellationToken) =>
        await _context.UpgradePaths
            .Where(p => p.Method == UpgradeMethod.Script && p.Script != null)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<UpgradePath>> GetScriptUpgradePathsAsync(string platform, CancellationToken cancellationToken) =>
        await _context.UpgradePaths
            .Where(p => p.Method == UpgradeMethod.Script && p.Script != null && p.Platform == platform)
            .ToListAsync(cancellationToken);

    /// <summary>Whether each installed application is behind (unpatched), current (patched), or
    /// unknown, one row per (host, application) pairing. Unknown (<c>null</c>) is what an
    /// installation with no resolved upgrade path gets — nothing has researched it, so there is no
    /// verdict to give, as distinct from a resolved path that says the installed version is
    /// current.</summary>
    public async Task<IReadOnlyList<InstallationPatchStatus>> GetInstallationPatchStatusesAsync(CancellationToken cancellationToken)
    {
        // Fleet-wide, but bounded by total installed-application rows (like GetSummariesAsync's
        // join below), not by anything larger — safe to pull into memory for the per-host matching.
        var installed = await _context.InstalledApplications
            .Join(_context.Hosts, a => a.HostId, h => h.Id, (a, h) => new { a.HostId, a.Name, a.Version, a.UpdateAvailable, a.ParentApplicationId, a.PerUserOnly, h.OperatingSystem })
            .ToListAsync(cancellationToken);

        // Only the columns the verdict needs, and whether a signed script exists. The entity's Script is the bulk of the table (the shared
        // winget script sits on every winget row), and this runs on every Hosts, Patch Health and Autonomy load,
        // so reading whole rows here was tens of megabytes a page on a shared database (2026-11-26).
        var heads = await _context.UpgradePaths
            .Select(p => new PathHead(p.ApplicationName, p.Platform, p.CheckedUtc, p.LatestVersion, p.Script != null && p.ScriptSignature != null))
            .ToListAsync(cancellationToken);
        var byNameAndPlatform = BuildByNameAndPlatformLookup(heads, p => p.ApplicationName, p => p.Platform, p => p.CheckedUtc);
        var packageManagerNames = await LoadPackageManagerNamesAsync(installed.Select(x => x.ParentApplicationId), cancellationToken);
        var managed = await LoadManagedNamesAsync(cancellationToken);

        var statuses = new List<InstallationPatchStatus>(installed.Count);

        foreach (var app in installed)
        {
            var path = ResolvePath(byNameAndPlatform, app.Name, app.OperatingSystem, PackageManagerOf(packageManagerNames, app.ParentApplicationId));

            // Kintsugi gives no verdict on an application another tool patches — it is not Kintsugi's
            // to say whether it is behind — so it is "unknown", like one nothing has researched. That
            // keeps it out of a host's "app updates" count, which would otherwise show a product
            // CrowdStrike is about to update as waiting for Kintsugi. Unknown still counts a CVE
            // against it as unpatched (see GetHostsQueryHandler), which is the safe reading.
            var updateAvailable = path is null || managed.ContainsKey(app.Name)
                ? (bool?)null
                : InstallationUpdateStatus(path.LatestVersion, app.Version, app.UpdateAvailable) == true;

            statuses.Add(new InstallationPatchStatus(app.HostId, app.Name, app.Version, updateAvailable, path?.Platform, path?.Signed == true, app.PerUserOnly, path?.LatestVersion));
        }

        return statuses;
    }

    /// <summary>
    /// Names of the package managers referenced by <paramref name="parentIds"/> — the applications
    /// other reported applications name as their manager. Resolved in one query rather than per
    /// row, and bounded by how many distinct package managers a fleet has (in practice: one or two).
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, string>> LoadPackageManagerNamesAsync(IEnumerable<Guid?> parentIds, CancellationToken cancellationToken)
    {
        var ids = parentIds.Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToList();
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, string>();
        }

        return await _context.InstalledApplications
            .Where(a => ids.Contains(a.Id))
            .Select(a => new { a.Id, a.Name })
            .ToDictionaryAsync(a => a.Id, a => a.Name, cancellationToken);
    }

    private static string? PackageManagerOf(IReadOnlyDictionary<Guid, string> packageManagerNames, Guid? parentApplicationId) =>
        parentApplicationId.HasValue && packageManagerNames.TryGetValue(parentApplicationId.Value, out var name) ? name : null;

    /// <summary>
    /// The upgrade path one installed application resolves to, or null if none has been researched
    /// for it yet. Tries the bucket belonging to whichever package manager owns this installation
    /// first, then the host's own OS bucket.
    /// </summary>
    /// <remarks>
    /// The manager's lookup used to be a single shared <see cref="PlatformBucket.Generic"/> bucket,
    /// which only held Homebrew rows — so a Windows host with an application whose name happened to
    /// match a Homebrew formula would fall back onto a signed <c>#!/bin/bash</c> script and, since
    /// the signature is genuine, its agent would happily run it. Falling back to the *manager's*
    /// bucket instead means a row can only ever be inherited by an installation that manager
    /// actually manages. An application with no manager (<paramref name="packageManagerName"/> null)
    /// falls back to a bucket named after itself, which finds its own self-update row when the
    /// application is itself a package manager, and simply misses otherwise.
    /// </remarks>
    private static T? ResolvePath<T>(
        IReadOnlyDictionary<(string Name, string Platform), T> byNameAndPlatform,
        string applicationName,
        string? operatingSystem,
        string? packageManagerName)
        where T : class
    {
        var name = applicationName.ToLowerInvariant();

        // An installation a manager owns is patched through that manager, so its bucket comes first. The OS
        // bucket's AI script is written against a registry key name, but the agent passes a managed
        // installation's package id (Adobe.Acrobat.Reader.64-bit), so it failed "No uninstall registry key found"
        // on every winget host: Acrobat 237 rows, VC++ 2005 199 (2 Dec 2026).
        if (packageManagerName is not null
            && ManagerRunsOn(packageManagerName, operatingSystem)
            && byNameAndPlatform.TryGetValue((name, PlatformBucket.ForPackageManager(packageManagerName)), out var managed))
        {
            return managed;
        }

        if (byNameAndPlatform.TryGetValue((name, PlatformBucket.From(operatingSystem)), out var path))
        {
            return path;
        }

        // No manager: a bucket named after the application itself, which finds a package manager's own
        // self-update row.
        return packageManagerName is null
            && ManagerRunsOn(applicationName, operatingSystem)
            && byNameAndPlatform.TryGetValue((name, PlatformBucket.ForPackageManager(applicationName)), out path)
            ? path
            : null;
    }

    /// <summary>
    /// Whether a package manager's script can run on a host with this operating system. A recognized manager
    /// runs only on its own OS (winget on Windows, Homebrew on macOS, Flatpak on Linux), so a Mac that lists
    /// something named "winget" is not handed winget's PowerShell script, which could only ever fail there.
    /// A host whose OS is not recognized, or a name that is not a recognized manager, is not stopped here.
    /// </summary>
    private static bool ManagerRunsOn(string packageManagerName, string? operatingSystem)
    {
        var hostOs = PlatformBucket.From(operatingSystem);
        return hostOs == PlatformBucket.Generic
            || !PackageManagerCatalog.TryGet(packageManagerName, out var manager)
            || string.Equals(manager.OperatingSystem, hostOs, StringComparison.Ordinal);
    }

    // ApplicationName is matched case-insensitively (see GetAsync's own comment for why), but the
    // DB's uniqueness constraint on (ApplicationName, Platform) is case-sensitive, so two rows for
    // what's really the same application can exist at once, differing only by casing — a plain
    // ToDictionary over this key would throw on that collision. Picking the most recently checked
    // row per key means a live duplicate (however it got there) degrades to "the stale one is
    // ignored" instead of a 500 on every page load; it doesn't delete anything.
    private static Dictionary<(string Name, string Platform), UpgradePath> BuildByNameAndPlatformLookup(IEnumerable<UpgradePath> upgradePaths) =>
        BuildByNameAndPlatformLookup(upgradePaths, p => p.ApplicationName, p => p.Platform, p => p.CheckedUtc);

    /// <summary>The same lookup over any shape of row, so a read that needs only a few columns resolves exactly
    /// as the whole-row reads do.</summary>
    private static Dictionary<(string Name, string Platform), T> BuildByNameAndPlatformLookup<T>(
        IEnumerable<T> rows, Func<T, string> name, Func<T, string> platform, Func<T, DateTimeOffset> checkedUtc) =>
        rows
            .GroupBy(p => (name(p).ToLowerInvariant(), platform(p)))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(checkedUtc).First());

    /// <summary>An upgrade path's name, bucket, check time and latest version, without its Script.</summary>
    private sealed record PathHead(string ApplicationName, string Platform, DateTimeOffset CheckedUtc, string? LatestVersion, bool Signed);

    /// <summary>What the Applications list shows of an upgrade path: every column but the Script and its signature,
    /// which it reports only as present or not.</summary>
    private sealed record PathSummaryHead(
        string ApplicationName, string Platform, UpgradePathStatus Status, string? LatestVersion, UpgradeMethod Method,
        string? DownloadUrl, string? Command, string? Instructions, string? SourceUrl, string? Notes,
        DateTimeOffset CheckedUtc, bool HasScript, bool ScriptSigned);

    /// <summary>
    /// Whether one installation is behind: true, false, or null when nothing can say. The agent's
    /// package manager gets the first word — <see cref="InstalledApplication.UpdateAvailable"/> is
    /// what <c>flatpak remote-ls --updates</c> or <c>snap refresh --list</c> reported for exactly
    /// this installation, and it is right where a version comparison is not: Flatpak frequently
    /// has no version to print for a pending update, and both managers ship rebuilds under an
    /// unchanged version string, all of which compared as "current" and left a Linux host showing
    /// 0 app updates. It is also right in the other direction — a fleet-wide LatestVersion that
    /// came from the Snap Store's first stable entry can belong to another architecture (see
    /// <c>SnapUpgradeScript</c>), and the host's own manager saying "nothing pending" settles it.
    /// Only with no verdict does the comparison against the row's LatestVersion decide, and only
    /// when there is a LatestVersion to compare against — null there means nothing concrete is
    /// known yet (a self-update command, an unrecognized package manager, an app not yet
    /// researched), which is unknown rather than current.
    /// </summary>
    private static bool? InstallationUpdateStatus(UpgradePath path, string installedVersion, bool? reportedUpdateAvailable) =>
        InstallationUpdateStatus(path.LatestVersion, installedVersion, reportedUpdateAvailable);

    private static bool? InstallationUpdateStatus(string? latestVersion, string installedVersion, bool? reportedUpdateAvailable) =>
        reportedUpdateAvailable
            ?? (latestVersion is null ? null : VersionComparer.IsNewer(latestVersion, installedVersion));

    /// <summary>
    /// <see cref="InstallationUpdateStatus(UpgradePath, string, bool?)"/> with the rest of the host's
    /// inventory in view: a registration superseded by a current one of the same package is not behind
    /// (see <see cref="InstallationRules.IsSuperseded"/>), the verdict the agent's work list gives it too.
    /// </summary>
    private static bool? InstallationUpdateStatus(
        string? latestVersion, InstallationRules.Installation row, IEnumerable<InstallationRules.Installation> sameHost)
    {
        var status = InstallationUpdateStatus(latestVersion, row.Version, row.UpdateAvailable);
        return status == true && InstallationRules.IsSuperseded(row, sameHost, latestVersion) ? false : status;
    }

    /// <summary>The two-valued form of <see cref="InstallationUpdateStatus"/>: unknown reads as
    /// not available, so a host is never told to patch, and never counted as behind, on a guess.</summary>
    private static bool ComputeUpdateAvailable(UpgradePath path, string installedVersion, bool? reportedUpdateAvailable) =>
        InstallationUpdateStatus(path, installedVersion, reportedUpdateAvailable) == true;
}
