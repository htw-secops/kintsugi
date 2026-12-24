using MediatR;
using Kintsugi.Application.Common.Exceptions;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Applications.Commands.RegisterApplications;

public class RegisterApplicationsCommandHandler : IRequestHandler<RegisterApplicationsCommand, RegisterApplicationsResult>
{
    private readonly IHostRepository _hostRepository;
    private readonly IInstalledApplicationRepository _installedApplicationRepository;
    private readonly IInstalledPackageRepository _installedPackageRepository;
    private readonly IUpgradePathRepository _upgradePathRepository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly PatchFailures.PatchFailureReconciler _reconciler;
    private readonly IPatchFailureRepository _patchFailureRepository;
    private readonly IHostPackageDependantsRepository _dependants;

    public RegisterApplicationsCommandHandler(
        IHostRepository hostRepository,
        IInstalledApplicationRepository installedApplicationRepository,
        IInstalledPackageRepository installedPackageRepository,
        IUpgradePathRepository upgradePathRepository,
        IUnitOfWork unitOfWork,
        PatchFailures.PatchFailureReconciler reconciler,
        IPatchFailureRepository patchFailureRepository,
        IHostPackageDependantsRepository dependants)
    {
        _dependants = dependants;
        _hostRepository = hostRepository;
        _installedApplicationRepository = installedApplicationRepository;
        _installedPackageRepository = installedPackageRepository;
        _upgradePathRepository = upgradePathRepository;
        _unitOfWork = unitOfWork;
        _reconciler = reconciler;
        _patchFailureRepository = patchFailureRepository;
    }

    public async Task<RegisterApplicationsResult> Handle(RegisterApplicationsCommand request, CancellationToken cancellationToken)
    {
        var host = await _hostRepository.GetBySerialNumberAsync(request.SerialNumber, cancellationToken)
            ?? throw new NotFoundException($"No host is registered with serial number '{request.SerialNumber}'.");

        // Explicit failure preserves both the primary installations and their hidden copies.
        // Older agents cannot attest to an empty scan. Never reconcile patch failures from one.
        var complete = request.ApplicationInventoryComplete ?? request.Applications.Count > 0;
        var additional = new List<ReportedApplicationVersion>();
        var publishers = Publishers(host, request);
        var applicationCount = complete
            ? await ReplaceApplicationsAsync(host.Id, request.Applications, request.AdditionalApplicationVersions,
                additional, publishers, cancellationToken) : 0;

        // Operating-system packages, if the agent sent any. Note what does *not* happen to them:
        // no upgrade path is upserted, no package manager is recognized, nothing is linked as a
        // parent. They are inventory for the vulnerability assessment and are invisible
        // everywhere else — see InstalledPackage.
        // Before the completeness flag, Linux sent [] on command failure and truncated at 5,000.
        // Retain the last trustworthy inventory in both cases, including during a rolling upgrade.
        var packages = PackageStatus(host.OperatingSystemId, request);
        var packageCount = packages is PackageScan.Complete or PackageScan.Legacy
            ? await ReplacePackagesAsync(host, request.Packages!, packages == PackageScan.Complete, cancellationToken) : 0;
        var now = DateTimeOffset.UtcNow;
        await _installedPackageRepository.RecordInventoryAsync(host.Id, now, complete,
            packages, additional, request.ApplicationInventoryComplete == true ? request.AllUserProfilesScanned : null,
            RecentProfiles(host, request, now), WindowsPackages(host, request, publishers), cancellationToken);

        // What needs the packages the server asked about (IP-1341). Linux only; absent leaves the stored answer alone.
        if (request.PackageDependants is { } dependants && !string.IsNullOrWhiteSpace(host.OperatingSystemId))
        {
            await _dependants.ReplaceForHostAsync(host.Id, dependants, now, cancellationToken);
        }

        await _unitOfWork.SaveChangesAsync(cancellationToken);
        return new RegisterApplicationsResult(host.Id, applicationCount, packageCount);
    }

    private static WindowsPackageInventory? WindowsPackages(Host host, RegisterApplicationsCommand request,
        Dictionary<(string, string, bool), string?> publishers)
    {
        if (request is not { ApplicationInventoryComplete: true, WindowsPackageInventory: { } report } ||
            !string.IsNullOrWhiteSpace(host.OperatingSystemId) || PlatformBucket.From(host.OperatingSystem) != PlatformBucket.Windows)
            return null;

        var primary = request.Applications.DistinctBy(a => CpeMapping.Normalize(a.Name))
            .ToDictionary(a => CpeMapping.Normalize(a.Name));
        var byTitle = new Dictionary<string, WindowsPackageFamily>();
        var rejected = new HashSet<string>();
        var complete = report.Complete && report.Families is { Count: <= 512 } &&
            report.DisputedTitles is null or { Count: 0 };
        // Keep only keys from this inventory. The agent can reject a binding,
        // never introduce a title, by reporting an ambiguous version or scope.
        if (report.DisputedTitles is { Count: > 0 and <= 512 } disputes)
            foreach (var name in disputes)
                if (name is { Length: > 0 and <= 255 } && primary.TryGetValue(CpeMapping.Normalize(name), out var app))
                    rejected.Add(CpeMapping.Normalize(app.Name));
        // An invalid package cannot vouch for another copy with the same
        // name. Preserve independently verified titles and the separate MSI read.
        foreach (var row in report.Families is { Count: <= 512 } families ? families : [])
        {
            if (row?.Name is not { Length: > 0 and <= 255 }) { complete = false; continue; }
            var title = CpeMapping.Normalize(row.Name);
            if (rejected.Contains(title)) continue;
            if (row.PerUser is not { } perUser || !WindowsPackageFamily.Matches(row.Name, row.Version, row.Family) ||
                !primary.TryGetValue(title, out var app) || app.Version != row.Version ||
                (app.PerUserOnly == true) != perUser || (app.ApplicationIdentifier != null &&
                    !string.Equals(app.PackageManager, "winget", StringComparison.OrdinalIgnoreCase)) ||
                (app.ApplicationIdentifier is { } id && id.StartsWith(@"MSIX\", StringComparison.OrdinalIgnoreCase) &&
                    !row.Family.Equals(WindowsPackageFamily.FromWinget(app.Name, app.Version, id), StringComparison.OrdinalIgnoreCase)) ||
                (byTitle.TryGetValue(title, out var existing) && !row.Family.Equals(existing.Family, StringComparison.OrdinalIgnoreCase)))
            {
                complete = false;
                if (primary.ContainsKey(title)) rejected.Add(title);
                byTitle.Remove(title);
                continue;
            }
            byTitle[title] = new(app.Name, app.Version, perUser, row.Family.ToLowerInvariant());
        }
        var copies = SignedUserCopies(report, primary, byTitle, rejected, ref complete);
        // The optional second registry read can only corroborate an existing
        // machine MSI. No new identifier can be supplied by this extension.
        var verified = new List<string>();
        if (report.InstallerCodes is { Count: > 0 and <= 512 } codes)
        {
            var claimed = codes.Where(s => s is { Length: 38 }).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var installers = request.Applications.Where(a => a.ApplicationIdentifier is { Length: 38 } key && claimed.Contains(key))
                .GroupBy(a => a.ApplicationIdentifier!, StringComparer.OrdinalIgnoreCase);
            foreach (var group in installers)
            {
                var app = group.First();
                var title = CpeMapping.Normalize(app.Name);
                if (group.Count() != 1 || primary[title] != app || app.PerUserOnly == true || app.PackageManager != null ||
                    !Guid.TryParseExact(group.Key, "B", out var code) || code == Guid.Empty ||
                    publishers.GetValueOrDefault((title, app.Version, false)) == null) continue;
                verified.Add(code.ToString("B"));
            }
        }
        return new(complete, byTitle.Values.ToArray(), verified.Count > 0 ? verified : null,
            rejected.Count > 0 ? rejected.Order(StringComparer.Ordinal).ToArray() : null, copies);
    }

    // An explicit empty list distinguishes a successful read from an older agent.
    // Check whole groups so a late publisher conflict invalidates earlier rows, too.
    private static IReadOnlyList<WindowsPackageFamily>? SignedUserCopies(WindowsPackageInventory report,
        IReadOnlyDictionary<string, ApplicationEntry> primary, Dictionary<string, WindowsPackageFamily> bound,
        HashSet<string> rejected, ref bool complete)
    {
        if (report.SignedUserCopies is not { } signed) return null;
        if (signed.Count > 512 || report.Families is not { Count: <= 512 } || report.DisputedTitles is { Count: > 512 })
        {
            complete = false;
            return null;
        }
        if (signed.Count == 0) return complete ? [] : null;
        var claimed = report.Families.Where(r => r?.Name is { Length: > 0 and <= 255 })
            .Select(r => CpeMapping.Normalize(r.Name)).ToHashSet();
        var rows = signed.Where(r => r?.Name is { Length: > 0 and <= 255 }).ToArray();
        if (rows.Length != signed.Count) complete = false;
        var copies = new List<WindowsPackageFamily>();
        foreach (var group in rows.GroupBy(r => CpeMapping.Normalize(r.Name)))
        {
            // A primary without proof needs an explicit agent dispute and no
            // attempted binding. Never restore a family rejected by the server.
            var title = group.Key;
            var binding = bound.GetValueOrDefault(title);
            if (!primary.TryGetValue(title, out var app) ||
                (binding == null && (!rejected.Contains(title) || claimed.Contains(title))))
            {
                complete = false;
                continue;
            }
            var family = binding?.Family ?? group.First().Family;
            if (group.Any(row => !MatchesSignedCopy(app, row) || !row.Family.Equals(family, StringComparison.OrdinalIgnoreCase)))
            {
                complete = false;
                if (bound.Remove(title)) rejected.Add(title);
                continue;
            }
            foreach (var row in group.DistinctBy(r => r.Version))
                copies.Add(new(app.Name, row.Version, true, row.Family.ToLowerInvariant()));
        }
        return copies.Count > 0 ? copies : null;
    }

    private static bool MatchesSignedCopy(ApplicationEntry app, WindowsPackageFamily copy)
    {
        if (copy.PerUser != true || !copy.Name.Equals(app.Name, StringComparison.OrdinalIgnoreCase) ||
            !WindowsPackageFamily.Matches(copy.Name, copy.Version, copy.Family) ||
            !WindowsPackageFamily.Matches(app.Name, app.Version, copy.Family) ||
            copy.Version == app.Version || !Canonical(copy.Version) || !Canonical(app.Version)) return false;
        if (app.PackageManager == null) return app.ApplicationIdentifier == null;
        return app.PackageManager.Equals("winget", StringComparison.OrdinalIgnoreCase) &&
            (app.ApplicationIdentifier == null || copy.Family.Equals(
                WindowsPackageFamily.FromWinget(app.Name, app.Version, app.ApplicationIdentifier), StringComparison.OrdinalIgnoreCase));

        static bool Canonical(string version) => version.Split('.').All(s => s.Length == 1 || s[0] != '0');
    }

    // A signed-out profile can contain an application absent from the live report. Keep
    // that evidence out of upgrades and failure reconciliation, with its ORIGINAL age.
    private static RecentUserProfileInventory? RecentProfiles(Host host, RegisterApplicationsCommand request, DateTimeOffset now)
    {
        if (request is not { ApplicationInventoryComplete: true, AllUserProfilesScanned: false,
                RecentUserProfileInventory: { Applications: { Count: <= 512 } } recent } ||
            !string.IsNullOrWhiteSpace(host.OperatingSystemId) || PlatformBucket.From(host.OperatingSystem) != PlatformBucket.Windows ||
            OperatingSystemSubject.Derive(host)?.Version == null || recent.OperatingSystemVersionId != host.OperatingSystemVersionId ||
            recent.OldestObservedUtc == default || recent.OldestObservedUtc > now) return null;

        static bool Valid(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max &&
            !value.Any(char.IsControl) && !value.Contains('\\') && !value.Contains('@') &&
            !value.Contains("S-1-", StringComparison.OrdinalIgnoreCase);
        var cutoff = now.AddHours(-24);
        var copies = new Dictionary<(string Name, string Version), RecentProfileVersion>();
        var covered = recent.AllProfilesCovered && recent.OldestObservedUtc > cutoff;
        foreach (var app in recent.Applications)
        {
            if (app == null || !Valid(app.Name, 255) || !Valid(app.Version, 64)) return null;
            var at = (app.ObservedUtc ?? recent.OldestObservedUtc).ToUniversalTime();
            if (at < recent.OldestObservedUtc || at > now || at <= cutoff)
            {
                covered = false;
                continue;
            }
            var key = (Name: app.Name.Trim(), Version: app.Version.Trim());
            if (!copies.TryGetValue(key, out var previous) || at > previous.ObservedUtc)
                copies[key] = new(key.Name, key.Version, at);
        }
        if (!covered && copies.Count == 0) return null;
        return recent with { Applications = copies.Values.ToArray(), AllProfilesCovered = covered,
            OldestObservedUtc = recent.OldestObservedUtc.ToUniversalTime() };
    }

    private static PackageScan PackageStatus(string? distribution, RegisterApplicationsCommand request)
    {
        if (request.Packages == null)
            return request.PackageInventoryComplete == null ? PackageScan.Omitted : PackageScan.Incomplete;
        if (request.PackageInventoryComplete == false) return PackageScan.Incomplete;

        // A legacy scan could fall through to a different manager on failure. An RPM
        // reported as a Debian package (or vice versa) cannot establish applicability.
        var source = distribution?.Trim().ToLowerInvariant() switch
        {
            "ubuntu" or "debian" or "pop" => "dpkg",
            "rocky" or "almalinux" or "rhel" or "redhat" or "sles" or "sled" or "opensuse-leap" => "rpm",
            "alpine" => "apk",
            _ => null
        };
        if (source != null && request.Packages.Any(p => p.Source != source)) return PackageScan.Incomplete;
        if (request.PackageInventoryComplete == true) return PackageScan.Complete;
        return request.Packages.Count is > 0 and < 5000 ? PackageScan.Legacy : PackageScan.Incomplete;
    }

    // Only attach a publisher to a separately reported installation. This extension
    // cannot create a version, affect the update path or make an incomplete scan valid.
    private static Dictionary<(string, string, bool), string?> Publishers(Host host, RegisterApplicationsCommand request)
    {
        var result = new Dictionary<(string, string, bool), string?>();
        if (request is not { ApplicationInventoryComplete: true, ApplicationPublishers: { Count: <= 512 } rows } ||
            !string.IsNullOrWhiteSpace(host.OperatingSystemId) || PlatformBucket.From(host.OperatingSystem) != PlatformBucket.Windows)
            return result;

        foreach (var row in rows)
        {
            if (row?.PerUser is not { } perUser || row.Name is not { Length: > 0 and <= 255 } ||
                row.Version is not { Length: > 0 and <= 64 }) continue;
            var key = (CpeMapping.Normalize(row.Name), row.Version, perUser);
            var value = row.Publisher?.Trim();
            if (string.IsNullOrEmpty(value) || value.Length > 128 || InstalledApplication.IsPlaceholderPublisher(value) ||
                value.Any(c => char.IsControl(c) || c is '\\' or '/' or '@' or ':') ||
                value.Contains("S-1-", StringComparison.OrdinalIgnoreCase) ||
                (result.TryGetValue(key, out var previous) && !string.Equals(value, previous, StringComparison.OrdinalIgnoreCase)))
                value = null;
            result[key] = value;
        }
        return result;
    }

    private async Task<int> ReplaceApplicationsAsync(Guid hostId, IReadOnlyList<ApplicationEntry> applications,
        IReadOnlyList<ReportedApplicationVersion>? observations, List<ReportedApplicationVersion> additional,
        Dictionary<(string, string, bool), string?> publishers,
        CancellationToken cancellationToken)
    {
        var previouslyReported = await _installedApplicationRepository.GetByHostIdAsync(hostId, cancellationToken);
        _installedApplicationRepository.RemoveRange(previouslyReported);

        // First pass: construct every entity (deduping repeated names) so
        // each has an assigned Id before any parent linking is attempted —
        // a child can be reported before or after its package manager.
        var entitiesByName = new Dictionary<string, InstalledApplication>(StringComparer.OrdinalIgnoreCase);
        var newlyReported = new List<InstalledApplication>();
        foreach (var entry in applications)
        {
            if (entitiesByName.ContainsKey(entry.Name))
            {
                continue;
            }

            var publisher = publishers.GetValueOrDefault((CpeMapping.Normalize(entry.Name), entry.Version, entry.PerUserOnly == true));
            var entity = new InstalledApplication(hostId, entry.Name, entry.Version, entry.ApplicationIdentifier,
                entry.UpdateAvailable, entry.PerUserOnly == true, publisher);
            entitiesByName[entry.Name] = entity;
            newlyReported.Add(entity);
        }

        // Second pass: link each entry naming a PackageManager to that
        // manager's own entity, if it was included in this same report.
        // An unmatched or self-referencing PackageManager is left standalone
        // rather than rejected — the report as a whole shouldn't fail over
        // one mistagged entry.
        foreach (var entry in applications)
        {
            if (string.IsNullOrEmpty(entry.PackageManager))
            {
                continue;
            }

            if (entitiesByName.TryGetValue(entry.Name, out var entity)
                && entitiesByName.TryGetValue(entry.PackageManager, out var managerEntity)
                && managerEntity != entity)
            {
                entity.SetParent(managerEntity.Id);
            }
        }

        await _installedApplicationRepository.AddRangeAsync(newlyReported, cancellationToken);

        await UpsertPackageManagerUpgradePathsAsync(applications, cancellationToken);

        // Canonicalize the name against this report. An extra version cannot create a new
        // managed application, grant an update capability, or redirect the primary installation.
        var copies = applications.Select(a => new ReportedApplicationVersion(a.Name, a.Version, a.PerUserOnly == true))
            .Concat(observations ?? []);
        var seen = new HashSet<ReportedApplicationVersion>();
        foreach (var copy in copies)
        {
            if (!entitiesByName.TryGetValue(copy.Name, out var primary) ||
                (primary.Version == copy.Version && primary.PerUserOnly == copy.PerUser)) continue;
            var observation = copy with { Name = primary.Name,
                Publisher = publishers.GetValueOrDefault((CpeMapping.Normalize(primary.Name), copy.Version, copy.PerUser)) };
            if (seen.Add(observation)) additional.Add(observation);
        }

        // A fresh inventory is the evidence a failure was a false alarm (the application updated
        // itself, or the "failure" was a non-zero exit after a successful upgrade). Checked against
        // the entities just built, so this needs no round trip and runs on every report.
        var outstandingHere = await _patchFailureRepository.GetOutstandingForHostAsync(hostId, cancellationToken);
        if (outstandingHere.Count > 0)
        {
            await _reconciler.ReconcileAsync(outstandingHere, newlyReported, DateTimeOffset.UtcNow, cancellationToken);
        }

        return newlyReported.Count;
    }

    /// <summary>
    /// A package-manager-managed entry that reports its own <see cref="ApplicationEntry.AvailableVersion"/>
    /// (straight from that manager's catalog) is authoritative — seed or refresh that application's
    /// <see cref="UpgradePath"/> directly from it rather than waiting on a separate AI research scan
    /// to (re-)discover the same information less reliably. An entry whose manager reports a
    /// pending update <em>without</em> a version (<see cref="ApplicationEntry.UpdateAvailable"/>
    /// true, <see cref="ApplicationEntry.AvailableVersion"/> null — Flatpak on a host whose
    /// appstream cache has nothing to say) seeds the row too, since the row is what makes the
    /// installation patchable at all: the agent's <c>is_patchable</c> runs nothing but a signed
    /// Script row, and the Hosts screen counts nothing that has no row to resolve to. Such a row
    /// keeps whatever <see cref="UpgradePath.LatestVersion"/> it already had rather than having it
    /// erased by a report that simply did not know one.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The manager's <em>own</em> row ("Homebrew", "winget", ...) is seeded here as well, whether or
    /// not it reports a version — every agent reports its manager with <c>available_version</c>
    /// unset, since no manager lists itself in its own outdated report. It is the same script as
    /// every application under it (see <c>RecognizedPackageManager.BuildScript</c>), and the
    /// Applications screen nests those applications under the manager's row and shows the script
    /// there once on behalf of all of them — so a manager with no row reads as "not checked yet"
    /// above a list of applications that each plainly have one. Before this the manager's row
    /// existed only once somebody pressed "Find Upgrade Paths". Its <see cref="UpgradePath.LatestVersion"/>
    /// stays whatever it was — the update-check coordinator fills it from the script's own
    /// <c>--update-version</c>; an agent check-in is no place for a call to GitHub.
    /// </para>
    /// <para>
    /// Stored under the same
    /// <see cref="PlatformBucket.ForPackageManager"/> bucket and <see cref="UpgradeMethod.Script"/>
    /// shape <c>ResearchApplicationUpgradePathCommandHandler</c> uses (never the real per-host OS
    /// platform, and never <see cref="UpgradeMethod.PackageManagerCommand"/>) — otherwise this row
    /// would never match the key the scan planner and the Applications page's per-row panel both
    /// look it up by, and an agent would never recognize it as patchable.
    /// An entry naming a manager this system doesn't recognize is left entirely alone here: there
    /// is no script to write for it, and the scan is what resolves it to NotFound with a note.
    /// A row with no signature yet (brand new, or never reviewed) takes whatever the rest of its
    /// bucket already runs — the bucket's signed script and its signature, when there is one — so a
    /// human still has to review and sign the very first script per manager, but every application
    /// that turns up afterwards joins that reviewed script at once. See <see cref="PackageManagerBucketScript"/>.
    /// </para>
    /// <para>
    /// A row that already carries a <see cref="UpgradePath.ScriptSignature"/> keeps its script
    /// exactly as reviewed; only its <see cref="UpgradePath.LatestVersion"/> moves. This used to
    /// rewrite <see cref="UpgradePath.Script"/> from the builder unconditionally, under the belief
    /// that "the script content for a given manager never changes". It does
    /// change — every time one of the <c>*UpgradeScript.Build</c> bodies is edited — so what that
    /// actually meant was that a routine inventory report could swap the content of a signed row,
    /// content the fleet's agents may be executing right now, on the strength of a deployment
    /// nobody was watching. It is the same thing <see cref="UpgradePath.AdoptApprovedScript"/>
    /// refuses to do, for the same reason, and a background report has less business doing it than
    /// a human pressing Adopt does.
    ///
    /// So a signed script survives a server upgrade, and taking a newer server-written one is a
    /// deliberate act: the Upgrade Scripts page shows which scripts this build would now write
    /// differently (<see cref="PackageManagerCatalog.CurrentScriptFor"/>) and
    /// <c>TakeServerWrittenScriptCommand</c> replaces one — on every row holding it — unsigned, for
    /// review. Until somebody does, a row seeded after the deployment gets the <em>reviewed</em> text
    /// rather than the builder's, or the bucket would split in two and the new rows would sit
    /// unsigned and unpatchable — which is exactly what happened.
    /// </para>
    /// </remarks>
    /// <summary>
    /// Replaces this host's operating-system package list.
    /// </summary>
    /// <remarks>
    /// A null <c>Packages</c> means "this agent does not report them" and leaves whatever is
    /// stored alone; an empty list means "this host has none" and clears it. The distinction
    /// matters on a mixed fleet: a macOS or Windows agent, or a Linux agent predating the field,
    /// must not wipe what a newer Linux agent reported from the same machine after a downgrade
    /// or a reinstall. It is the same null-means-not-reported rule Host.Reregister follows.
    /// </remarks>
    private async Task<int> ReplacePackagesAsync(
        Host host, IReadOnlyList<PackageEntry> packages, bool attested, CancellationToken cancellationToken)
    {
        var archive = attested ? OsvEcosystem.UbuntuArchiveFor(host.OperatingSystemId, host.OperatingSystemVersionId) : null;
        // Deduped on (name, version): several binary packages routinely share one source
        // package, and the agent reports source names, so "openssl 3.0.2-0ubuntu1.19" arrives
        // once for the CLI and once for the library — each carrying its own binary's
        // UpdateAvailable verdict, folded below rather than taking whichever arrived first, or a
        // pending binary could be shadowed by an already-current one sharing its source.
        var entities = packages
            .Where(p => !string.IsNullOrWhiteSpace(p.Name) && !string.IsNullOrWhiteSpace(p.Version))
            // Debian and RPM versions are case-sensitive. Only identical source versions
            // can share archive proof or an update verdict.
            .GroupBy(p => (p.Name.Trim(), p.Version.Trim()))
            .Select(g => new InstalledPackage(host.Id, g.Key.Item1, g.Key.Item2, g.First().Source, MergeUpdateAvailable(g),
                archive != null && g.All(p => p.UbuntuArchive == archive && p.Source == "dpkg" &&
                    p.Name == g.Key.Item1 && p.Version == g.Key.Item2) ? archive : null))
            .ToList();

        await _installedPackageRepository.ReplaceForHostAsync(host.Id, entities, cancellationToken);
        return entities.Count;
    }

    /// <summary>
    /// True if any binary sharing this source package is pending an update, false only if every
    /// one of them confirmed none is, null if none said anything — the same fold the Linux agent
    /// already applies before sending, kept here too since the agent's own dedupe is defense in
    /// depth rather than a guarantee this handler may assume.
    /// </summary>
    private static bool? MergeUpdateAvailable(IEnumerable<PackageEntry> group)
    {
        var verdicts = group.Select(p => p.UpdateAvailable).ToList();
        if (verdicts.Any(v => v == true))
        {
            return true;
        }

        return verdicts.All(v => v == false) ? false : null;
    }

    private async Task UpsertPackageManagerUpgradePathsAsync(IReadOnlyList<ApplicationEntry> applications, CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // One lookup per manager per report, not per application: a fresh host reports a hundred
        // Homebrew rows and every one of them gets the same answer. Nothing written in this loop is
        // saved before the report finishes, so the answer cannot change under it either.
        var bucketScripts = new Dictionary<string, PackageManagerBucketScript>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in applications)
        {
            RecognizedPackageManager packageManager;
            if (!string.IsNullOrEmpty(entry.PackageManager))
            {
                var reportsUpdate = !string.IsNullOrEmpty(entry.AvailableVersion) || entry.UpdateAvailable == true;
                if (!reportsUpdate || !PackageManagerCatalog.TryGet(entry.PackageManager, out packageManager))
                {
                    continue;
                }
            }
            else if (!PackageManagerCatalog.TryGet(entry.Name, out packageManager))
            {
                // Neither managed nor a manager: an application the scan researches, not this.
                continue;
            }

            if (!seen.Add(entry.Name))
            {
                continue;
            }

            var platform = PlatformBucket.ForPackageManager(packageManager.Name);

            // Retires rows from either superseded shape this same application may still carry: one
            // written directly under the host's real OS platform as
            // UpgradeMethod.PackageManagerCommand (before package-manager rows moved to a fixed
            // Script shape), and one under the old shared "generic" bucket (before they moved to a
            // per-manager bucket). Left in place, either would keep winning GetSummariesAsync's
            // per-host platform lookup — checked before the package-manager fallback — and
            // permanently shadow the row this method writes now.
            var legacyRows = (await _upgradePathRepository.GetAllForApplicationAsync(entry.Name, cancellationToken))
                .Where(p => p.Platform != platform
                    && ((p.Platform != PlatformBucket.Generic && p.Method == UpgradeMethod.PackageManagerCommand)
                        || p.Platform == PlatformBucket.Generic))
                .ToList();
            foreach (var legacyRow in legacyRows)
            {
                _upgradePathRepository.Remove(legacyRow);
            }

            // winget and Chocolatey address a package by its id; Homebrew has none, so the package
            // name stands in. Either way this is only ever handed straight back to the script as
            // --appId — see the *UpgradeScript builders.
            var applicationIdentifier = entry.ApplicationIdentifier ?? entry.Name;
            var existing = await _upgradePathRepository.GetAsync(entry.Name, platform, cancellationToken);

            // A reviewed script is left exactly as it was reviewed — see the remarks above. A row
            // nobody has signed yet, and a row that does not exist, gets what the rest of its bucket
            // already runs: the bucket's signed script and signature when there is one, the builder's
            // text only when nothing in the bucket has been reviewed. Asking the builder first is what
            // used to split a bucket after a deployment — see PackageManagerBucketScript.
            if (existing?.ScriptSignature is not null)
            {
                existing.Update(
                    UpgradePathStatus.Found, entry.AvailableVersion ?? existing.LatestVersion, UpgradeMethod.Script,
                    downloadUrl: null, command: null, instructions: null, sourceUrl: null, notes: null,
                    script: existing.Script, applicationIdentifier: applicationIdentifier);
                continue;
            }

            if (!bucketScripts.TryGetValue(packageManager.Name, out var bucketScript))
            {
                bucketScript = await PackageManagerBucketScript.ResolveAsync(_upgradePathRepository, packageManager, cancellationToken);
                bucketScripts[packageManager.Name] = bucketScript;
            }

            if (existing is null)
            {
                var created = UpgradePath.Create(
                    entry.Name, platform, UpgradePathStatus.Found, entry.AvailableVersion,
                    UpgradeMethod.Script, downloadUrl: null, command: null, instructions: null, sourceUrl: null, notes: null,
                    script: bucketScript.Script, applicationIdentifier: applicationIdentifier);
                created.SetSignatures(bucketScript.Signature, null);
                await _upgradePathRepository.AddAsync(created, cancellationToken);
            }
            else
            {
                existing.Update(
                    UpgradePathStatus.Found, entry.AvailableVersion ?? existing.LatestVersion, UpgradeMethod.Script,
                    downloadUrl: null, command: null, instructions: null, sourceUrl: null, notes: null,
                    script: bucketScript.Script, applicationIdentifier: applicationIdentifier);
                existing.SetSignatures(bucketScript.Signature, existing.CommandSignature);
            }
        }
    }
}
