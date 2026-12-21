using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts;
using Kintsugi.Application.ManagedApplications;
using Kintsugi.Application.PatchFailures;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Vulnerabilities;

/// <summary>
/// For each CVE asked about, where every affected host stands: will Kintsugi fix it, and if not, why not. Computed on
/// read, never stored, because every input (a host's inventory, a signature, a forced run, a failure) changes under it.
/// </summary>
/// <remarks>
/// <para>
/// One call reads each source once and answers for every CVE in <c>vulnerabilities</c>, which is how the detail panel (one CVE),
/// Patch now for one CVE, and the hourly draft pass (every automatic CVE) all share it.
/// </para>
/// <para>
/// <b>The rules mirror what the hourly pass does, in the order that pass would hit them</b> (see
/// <c>PatchKnownExploitedCommand</c> and <see cref="ForcedRunRules"/>), so the panel never promises a fix the pass will
/// not raise. The first rule that matches a host wins; the order is the point. Another tool's ownership beats
/// everything, because Kintsugi must not touch what it does not own; maintenance beats a raised run, because a run
/// raised before maintenance began will not be acted on; a per-user install comes before the path check, because no
/// agent is served its upgrade whatever research found.
/// </para>
/// </remarks>
public class CveRemediationPlanner
{
    private readonly IVulnerabilityRepository _vulnerabilities;
    private readonly IUpgradePathRepository _paths;
    private readonly IManagedApplicationRepository _managed;
    private readonly IPatchFailureRepository _failures;
    private readonly IHostRepository _hosts;
    private readonly IForcedPatchRunRepository _forcedRuns;
    private readonly IInstalledPackageRepository _packages;
    private readonly IKevExposureRepository _exposures;
    private readonly IAutomaticPatchGuard _guard;
    private readonly TimeProvider _time;

    public CveRemediationPlanner(
        IVulnerabilityRepository vulnerabilities, IUpgradePathRepository paths, IManagedApplicationRepository managed,
        IPatchFailureRepository failures, IHostRepository hosts, IForcedPatchRunRepository forcedRuns,
        IInstalledPackageRepository packages, IKevExposureRepository exposures, IAutomaticPatchGuard guard, TimeProvider time)
    {
        _vulnerabilities = vulnerabilities;
        _paths = paths;
        _managed = managed;
        _failures = failures;
        _hosts = hosts;
        _forcedRuns = forcedRuns;
        _packages = packages;
        _exposures = exposures;
        _guard = guard;
        _time = time;
    }

    /// <summary>The statuses Kintsugi has a fix on its way for. Everything else needs containment.</summary>
    public static bool IsPatchable(RemediationStatus status) =>
        status is RemediationStatus.PatchNowRaised or RemediationStatus.PatchingOnSchedule
            or RemediationStatus.DistributionUpdates or RemediationStatus.Offline;

    // shortcut: loads fleet-wide rows per call; fine at a few thousand hosts, move to per-CVE queries if the panel gets slow.
    public async Task<IReadOnlyDictionary<string, CvePlan>> PlanAsync(
        IReadOnlyCollection<Vulnerability> vulnerabilities, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // All three callers already have the CVE rows. Use that classification throughout
        // this plan so a missing ledger can never fall through to historic CPE matches.
        var wanted = vulnerabilities.Select(v => v.CveId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plans = wanted.ToDictionary(c => c, _ => new CvePlanBuilder(), StringComparer.OrdinalIgnoreCase);
        var cisa = vulnerabilities.Where(v => v.KnownExploited).Select(v => v.CveId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reading = cisa.Count == 0 ? null : await _exposures.ReadAsync(cancellationToken);
        if (reading?.IsCurrent(_time.GetUtcNow()) != true) reading = null;
        wanted.ExceptWith(cisa);
        if (wanted.Count == 0 && reading == null)
            return plans.ToDictionary(p => p.Key, _ => CvePlan.Incomplete, StringComparer.OrdinalIgnoreCase);

        var hosts = (await _hosts.GetAllAsync(cancellationToken)).Where(h => h.DeletedAtUtc == null).ToDictionary(h => h.Id);
        var installations = (await _paths.GetInstallationPatchStatusesAsync(cancellationToken))
            .Where(s => hosts.ContainsKey(s.HostId))
            .DistinctBy(s => (s.HostId, CpeMapping.Normalize(s.ApplicationName), s.Version))
            .ToList();
        var pathStatuses = (await _paths.GetPathStatusesAsync(cancellationToken))
            .GroupBy(p => p.ApplicationName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(p => p.Status).ToList(), StringComparer.OrdinalIgnoreCase);
        var managed = new ManagedApplicationMatcher(await _managed.GetAllAsync(cancellationToken));
        var outstanding = await _failures.GetAllOutstandingAsync(cancellationToken);
        var scriptFailing = outstanding.Where(ForcedRunRules.IsScriptFault)
            .Select(f => (f.HostId, Name: f.ApplicationName.ToLowerInvariant())).ToHashSet();
        var diskFull = outstanding.Where(f => OperatingSystemUpdateFailure.IsDiskSpace(f.ApplicationName, f.Details))
            .Select(f => f.HostId).ToHashSet();
        var runs = (await _forcedRuns.GetUnexpiredAsync(now, cancellationToken))
            .Select(r => (r.HostId, Name: r.ApplicationName.ToLowerInvariant())).ToHashSet();

        // Every native product belongs to a specific detection. Joining by title and
        // version alone would expand a single finding to other machines and platforms.
        if (reading != null)
        {
            var byHost = installations.ToDictionary(s => (s.HostId, CpeMapping.Normalize(s.ApplicationName), s.Version));
            foreach (var finding in reading.Managed().Where(f => cisa.Contains(f.Cve)))
            {
                var plan = plans[finding.Cve];
                if (!hosts.TryGetValue(finding.HostId, out var host) || finding.Products is not { Count: > 0 } products ||
                    AssetRecord.NormalizeSerial(host.SerialNumber) != finding.Serial)
                {
                    plan.Incomplete = true;
                    continue;
                }

                // Multiple copies on one host count once per version. A machine-wide
                // update cannot be assumed to fix another copy in a user profile.
                foreach (var item in products.Where(p => !p.Held)
                    .GroupBy(p => (p.OperatingSystem, Package: KevProductEvidence.IsPackageSource(p.Source), Key: p.SubjectKey ?? p.Product, p.Version)))
                {
                    var p = item.OrderByDescending(x => x.PerUser).First();
                    var kind = item.Key.Package ? VulnerabilitySubjectKind.OperatingSystemPackage
                        : p.OperatingSystem ? VulnerabilitySubjectKind.OperatingSystem : VulnerabilitySubjectKind.Application;
                    var subject = plan.Subject(kind, item.Key.Key, p.Product, p.Version);
                    if (item.Key.Package)
                    {
                        // An affected distribution package is not proof that the updater
                        // has offered the vendor's fixed build.
                        subject.Add(RemediationStatus.ReviewFix, null, host: host);
                    }
                    else if (p.OperatingSystem)
                    {
                        var os = OperatingSystemSubject.Derive(host);
                        if (os?.SubjectKey != p.SubjectKey || os?.Version != p.Version)
                            subject.Add(RemediationStatus.ReviewFix, null, host: host);
                        else
                            await AddOsAsync(finding.Cve, host, subject, p);
                    }
                    else if (p.PerUser)
                        subject.Add(RemediationStatus.PerUserInstall, null, host: host);
                    else if (byHost.TryGetValue((host.Id, item.Key.Key, p.Version), out var row))
                        await AddAppAsync(finding.Cve, host, subject, row, p);
                    else
                        subject.Add(RemediationStatus.ReviewFix, null, host: host);
                }
            }
        }

        // Non-CISA CVEs retain their existing remediation and manual patch paths.
        if (wanted.Count > 0)
        {
            var apps = installations.ToLookup(s => (CpeMapping.Normalize(s.ApplicationName), s.Version));
            foreach (var match in await _vulnerabilities.GetApplicationCveMatchesAsync(cancellationToken))
            {
                if (!wanted.Contains(match.CveId)) continue;
                foreach (var row in apps[(match.SubjectKey, match.Version)])
                {
                    var subject = plans[match.CveId].Subject(VulnerabilitySubjectKind.Application,
                        match.SubjectKey, row.ApplicationName, match.Version);
                    await AddAppAsync(match.CveId, hosts[row.HostId], subject, row, null);
                }
            }

            var osMatches = (await _vulnerabilities.GetOperatingSystemCveMatchesAsync(cancellationToken))
                .Where(m => wanted.Contains(m.CveId)).ToList();
            if (osMatches.Count > 0)
            {
                var byOs = hosts.Values.Select(h => (Host: h, Subject: OperatingSystemSubject.Derive(h)))
                    .Where(x => x.Subject is { Version: not null })
                    .ToLookup(x => (x.Subject!.SubjectKey, x.Subject.Version!));
                foreach (var match in osMatches)
                foreach (var (host, os) in byOs[(match.SubjectKey, match.Version)])
                {
                    var subject = plans[match.CveId].Subject(VulnerabilitySubjectKind.OperatingSystem,
                        match.SubjectKey, os!.DisplayName, match.Version);
                    await AddOsAsync(match.CveId, host, subject, null);
                }
            }

            var packageMatches = (await _vulnerabilities.GetPackageCveMatchesAsync(cancellationToken))
                .Where(m => wanted.Contains(m.CveId)).ToList();
            if (packageMatches.Count > 0)
            {
                var counts = await _packages.GetHostCountsByTripleAsync(cancellationToken);
                foreach (var match in packageMatches)
                {
                    var count = counts.GetValueOrDefault(new PackageTriple(match.Ecosystem, match.Name, match.Version));
                    if (count > 0)
                        plans[match.CveId].Subject(VulnerabilitySubjectKind.OperatingSystemPackage,
                            $"{match.Ecosystem}/{match.Name}", match.Name, match.Version)
                            .Add(RemediationStatus.DistributionUpdates, null, count);
                }
            }
        }

        // Long plans can cross the validity deadline. Never offer a target from an expired reading.
        var current = reading?.IsCurrent(_time.GetUtcNow()) == true;
        return plans.ToDictionary(p => p.Key, p => cisa.Contains(p.Key) && !current ? CvePlan.Incomplete :
            p.Value.Build(cisa.Contains(p.Key) && reading?.Refresh.Coverage?.Partial != false), StringComparer.OrdinalIgnoreCase);

        async Task AddAppAsync(string cve, Host host, SubjectBuilder subject, InstallationPatchStatus row,
            KevProductEvidence? evidence)
        {
            var name = row.ApplicationName;
            var key = (host.Id, name.ToLowerInvariant());
            string? owner = null;
            RemediationStatus status;
            if (managed.Find(name) is { } managedRow)
            {
                status = RemediationStatus.ManagedElsewhere;
                owner = managedRow.Owner;
            }
            else if (host.IsInMaintenance(now)) status = RemediationStatus.InMaintenance;
            else if (evidence == null && runs.Contains(key)) status = RemediationStatus.PatchNowRaised;
            else if (row.PerUserOnly) status = RemediationStatus.PerUserInstall;
            else if (row.Platform is null)
                status = pathStatuses.TryGetValue(name, out var found)
                    && !found.Contains(UpgradePathStatus.Found)
                    && found.Any(s => s is UpgradePathStatus.NotFound or UpgradePathStatus.Failed)
                    ? RemediationStatus.NoUpgradePath : RemediationStatus.NotResearched;
            else if (!row.Signed) status = RemediationStatus.WaitingForSignature;
            else if (scriptFailing.Contains(key)) status = RemediationStatus.ScriptFailing;
            else if (row.UpdateAvailable == true)
                status = await TargetAsync(cve, host, name, row.Platform, row, evidence);
            else status = evidence == null ? RemediationStatus.NoFixYet : RemediationStatus.ReviewFix;
            subject.Add(status, owner, host: host);
        }

        async Task AddOsAsync(string cve, Host host, SubjectBuilder subject, KevProductEvidence? evidence)
        {
            var platform = PlatformBucket.From(host.OperatingSystem);
            RemediationStatus status;
            if (host.IsInMaintenance(now)) status = RemediationStatus.InMaintenance;
            else if (evidence == null && platform is PlatformBucket.Windows or PlatformBucket.MacOs &&
                     runs.Contains((host.Id, platform.ToLowerInvariant()))) status = RemediationStatus.PatchNowRaised;
            else if (platform == PlatformBucket.Linux)
                status = evidence == null ? RemediationStatus.DistributionUpdates : RemediationStatus.ReviewFix;
            else if (platform is not (PlatformBucket.Windows or PlatformBucket.MacOs)) status = RemediationStatus.NoUpgradePath;
            else if (host.OperatingSystem!.Contains("Server", StringComparison.OrdinalIgnoreCase)) status = RemediationStatus.ServerWindow;
            else if (diskFull.Contains(host.Id)) status = RemediationStatus.DiskFull;
            else if (ForcedRunRules.OperatingSystemRunName(host) is { } run)
                status = await TargetAsync(cve, host, run, run, null, evidence);
            else status = evidence == null ? RemediationStatus.NoFixYet : RemediationStatus.ReviewFix;
            subject.Add(status, null, host: host);
        }

        async Task<RemediationStatus> TargetAsync(string cve, Host host, string name, string platform,
            InstallationPatchStatus? row, KevProductEvidence? evidence)
        {
            if (evidence != null && (evidence.MappingId == null || reading == null ||
                !await _guard.HasVerifiedFixAsync(host, name, platform, row, cve, reading, cancellationToken)))
                return RemediationStatus.ReviewFix;
            if (runs.Contains((host.Id, name.ToLowerInvariant()))) return RemediationStatus.PatchNowRaised;
            if (!ForcedRunRules.IsReachable(host, now)) return RemediationStatus.Offline;
            plans[cve].Targets.Add(new PatchTarget(host.Id, name, platform));
            return RemediationStatus.PatchingOnSchedule;
        }
    }

    private sealed class CvePlanBuilder
    {
        private readonly Dictionary<(VulnerabilitySubjectKind, string, string), SubjectBuilder> _subjects = new();

        public List<PatchTarget> Targets { get; } = new();
        public bool Incomplete { get; set; }

        public SubjectBuilder Subject(VulnerabilitySubjectKind kind, string key, string displayName, string version)
        {
            if (!_subjects.TryGetValue((kind, key, version), out var builder))
            {
                _subjects[(kind, key, version)] = builder = new SubjectBuilder(kind, displayName, version);
            }

            return builder;
        }

        public CvePlan Build(bool partial) => new(
            _subjects.Values.Select(s => s.Build())
                .OrderByDescending(s => s.Statuses.Sum(c => c.HostCount))
                .ThenBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Version, StringComparer.Ordinal)
                .ToList(),
            Targets.DistinctBy(t => (t.HostId, t.Name.ToLowerInvariant())).ToList(), partial || Incomplete);
    }

    private sealed class SubjectBuilder
    {
        private readonly VulnerabilitySubjectKind _kind;
        private readonly string _displayName;
        private readonly string _version;
        private readonly Dictionary<RemediationStatus, (int Count, string? Owner)> _counts = new();
        // Beside the count, not derived from it: a package-triple count has hosts it never names.
        private readonly Dictionary<RemediationStatus, Dictionary<Guid, Host>> _hosts = new();

        public SubjectBuilder(VulnerabilitySubjectKind kind, string displayName, string version)
        {
            _kind = kind;
            _displayName = displayName;
            _version = version;
        }

        public void Add(RemediationStatus status, string? owner, int count = 1, Host? host = null)
        {
            var current = _counts.GetValueOrDefault(status);
            _counts[status] = (current.Count + count, current.Owner ?? owner);
            if (host == null) return;
            if (!_hosts.TryGetValue(status, out var named)) _hosts[status] = named = new();
            named[host.Id] = host;
        }

        // A status that names its hosts counts distinct hosts, so the line's number is the rows listed under it: Add counts once
        // per row, and a host with two installs of one application in one status (or the same host reached by two findings)
        // would otherwise read "4 hosts" above 3 rows. A package-triple count names none and keeps its summed count.
        private int CountFor(RemediationStatus status) =>
            _hosts.TryGetValue(status, out var named) ? named.Count : _counts[status].Count;

        public SubjectRemediationDto Build() => new(
            _kind, _displayName, _version,
            _counts
                .Select(c => (Status: c.Key, Count: CountFor(c.Key), c.Value.Owner))
                .OrderByDescending(c => IsPatchable(c.Status))
                .ThenByDescending(c => c.Count)
                .ThenBy(c => c.Status)
                .Select(c => new RemediationCountDto(c.Status, c.Count, c.Status == RemediationStatus.ManagedElsewhere ? c.Owner : null, HostsFor(c.Status)))
                .ToList());

        private List<RemediationHostDto>? HostsFor(RemediationStatus status) =>
            _hosts.TryGetValue(status, out var named)
                ? named.Values.OrderBy(h => h.Hostname, StringComparer.OrdinalIgnoreCase)
                    .Select(h => new RemediationHostDto(h.Id, h.Hostname, h.LastLoggedInUser,
                        AssignedPerson.ShortName(h.AssignedName), h.LastSeenUtc, null) { SerialNumber = h.SerialNumber })
                    .ToList()
                : null;
    }
}

/// <summary>One CVE's plan: its subjects with per-status host counts, and the (host, subject) pairs a Patch now would raise.</summary>
public record CvePlan(IReadOnlyList<SubjectRemediationDto> Subjects, IReadOnlyList<PatchTarget> Targets, bool CoverageIncomplete = false)
{
    public static readonly CvePlan Empty = new([], []);
    public static readonly CvePlan Incomplete = new([], [], true);

    /// <summary>Any host in a status a Kintsugi patch will not fix.</summary>
    public bool NeedsContainment => Subjects.Any(s => s.Statuses.Any(c => c.HostCount > 0 && !CveRemediationPlanner.IsPatchable(c.Status)));
}

/// <summary>A (host, run name, platform bucket) Patch now would raise: an application's own path, or the OS named for itself.</summary>
public record PatchTarget(Guid HostId, string Name, string Platform);
