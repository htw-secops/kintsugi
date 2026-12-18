using Kintsugi.Application.Common.Interfaces;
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
/// One call reads each source once and answers for every CVE in <c>cveIds</c>, which is how the detail panel (one CVE),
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

    public CveRemediationPlanner(
        IVulnerabilityRepository vulnerabilities, IUpgradePathRepository paths, IManagedApplicationRepository managed,
        IPatchFailureRepository failures, IHostRepository hosts, IForcedPatchRunRepository forcedRuns,
        IInstalledPackageRepository packages)
    {
        _vulnerabilities = vulnerabilities;
        _paths = paths;
        _managed = managed;
        _failures = failures;
        _hosts = hosts;
        _forcedRuns = forcedRuns;
        _packages = packages;
    }

    /// <summary>The statuses Kintsugi has a fix on its way for. Everything else needs containment.</summary>
    public static bool IsPatchable(RemediationStatus status) =>
        status is RemediationStatus.PatchNowRaised or RemediationStatus.PatchingOnSchedule
            or RemediationStatus.DistributionUpdates or RemediationStatus.Offline;

    // shortcut: loads fleet-wide rows per call; fine at a few thousand hosts, move to per-CVE queries if the panel gets slow.
    public async Task<IReadOnlyDictionary<string, CvePlan>> PlanAsync(
        IReadOnlyCollection<string> cveIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var wanted = cveIds.Select(c => c.ToUpperInvariant()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var plans = wanted.ToDictionary(c => c, _ => new CvePlanBuilder(), StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0)
        {
            return new Dictionary<string, CvePlan>();
        }

        var appMatches = (await _vulnerabilities.GetApplicationCveMatchesAsync(cancellationToken)).Where(m => wanted.Contains(m.CveId)).ToList();
        var osMatches = (await _vulnerabilities.GetOperatingSystemCveMatchesAsync(cancellationToken)).Where(m => wanted.Contains(m.CveId)).ToList();
        var packageMatches = (await _vulnerabilities.GetPackageCveMatchesAsync(cancellationToken)).Where(m => wanted.Contains(m.CveId)).ToList();

        var hosts = (await _hosts.GetAllAsync(cancellationToken)).ToDictionary(h => h.Id);
        var installations = (await _paths.GetInstallationPatchStatusesAsync(cancellationToken))
            .Where(s => hosts.ContainsKey(s.HostId))
            .ToLookup(s => (s.ApplicationName.ToLowerInvariant(), s.Version));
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

        // ---- applications ----
        foreach (var match in appMatches)
        {
            var rows = installations[(match.SubjectKey, match.Version)]
                .DistinctBy(s => (s.HostId, s.ApplicationName.ToLowerInvariant())).ToList();
            if (rows.Count == 0)
            {
                continue; // matched, but nothing installed at that version: nobody to remediate
            }

            var subject = plans[match.CveId].Subject(VulnerabilitySubjectKind.Application, match.SubjectKey, rows[0].ApplicationName, match.Version);
            foreach (var row in rows)
            {
                var host = hosts[row.HostId];
                var owner = default(string);
                var name = row.ApplicationName;
                RemediationStatus status;
                if (managed.Find(name) is { } managedRow)
                {
                    status = RemediationStatus.ManagedElsewhere;
                    owner = managedRow.Owner;
                }
                else if (host.IsInMaintenance(now))
                {
                    status = RemediationStatus.InMaintenance;
                }
                else if (runs.Contains((host.Id, name.ToLowerInvariant())))
                {
                    status = RemediationStatus.PatchNowRaised;
                }
                else if (row.PerUserOnly)
                {
                    status = RemediationStatus.PerUserInstall;
                }
                else if (row.Platform is null)
                {
                    status = pathStatuses.TryGetValue(name, out var found)
                        && !found.Contains(UpgradePathStatus.Found)
                        && found.Any(s => s is UpgradePathStatus.NotFound or UpgradePathStatus.Failed)
                        ? RemediationStatus.NoUpgradePath
                        : RemediationStatus.NotResearched;
                }
                else if (!row.Signed)
                {
                    status = RemediationStatus.WaitingForSignature;
                }
                else if (scriptFailing.Contains((host.Id, name.ToLowerInvariant())))
                {
                    status = RemediationStatus.ScriptFailing;
                }
                else if (row.UpdateAvailable == true)
                {
                    status = ForcedRunRules.IsReachable(host, now) ? RemediationStatus.PatchingOnSchedule : RemediationStatus.Offline;
                    if (status == RemediationStatus.PatchingOnSchedule)
                    {
                        plans[match.CveId].Targets.Add(new PatchTarget(host.Id, name, row.Platform));
                    }
                }
                else
                {
                    status = RemediationStatus.NoFixYet;
                }

                subject.Add(status, owner);
            }
        }

        // ---- operating systems ----
        if (osMatches.Count > 0)
        {
            var byOs = hosts.Values
                .Select(h => (Host: h, Subject: OperatingSystemSubject.Derive(h)))
                .Where(x => x.Subject is { Version: not null })
                .ToLookup(x => (x.Subject!.SubjectKey, x.Subject.Version!));
            foreach (var match in osMatches)
            {
                var members = byOs[(match.SubjectKey, match.Version)].ToList();
                if (members.Count == 0)
                {
                    continue;
                }

                var subject = plans[match.CveId].Subject(VulnerabilitySubjectKind.OperatingSystem, match.SubjectKey, members[0].Subject!.DisplayName, match.Version);
                foreach (var (host, _) in members)
                {
                    RemediationStatus status;
                    var runName = host.OperatingSystem is { } os && PlatformBucket.From(os) is PlatformBucket.Windows or PlatformBucket.MacOs
                        ? PlatformBucket.From(os) : null;
                    if (host.IsInMaintenance(now))
                    {
                        status = RemediationStatus.InMaintenance;
                    }
                    else if (runName is not null && runs.Contains((host.Id, runName.ToLowerInvariant())))
                    {
                        status = RemediationStatus.PatchNowRaised;
                    }
                    else if (PlatformBucket.From(host.OperatingSystem) == PlatformBucket.Linux)
                    {
                        status = RemediationStatus.DistributionUpdates;
                    }
                    else if (runName is null)
                    {
                        status = RemediationStatus.NoUpgradePath;
                    }
                    else if (host.OperatingSystem!.Contains("Server", StringComparison.OrdinalIgnoreCase))
                    {
                        status = RemediationStatus.ServerWindow;
                    }
                    else if (diskFull.Contains(host.Id))
                    {
                        status = RemediationStatus.DiskFull;
                    }
                    else if (ForcedRunRules.OperatingSystemRunName(host) is { } run)
                    {
                        status = ForcedRunRules.IsReachable(host, now) ? RemediationStatus.PatchingOnSchedule : RemediationStatus.Offline;
                        if (status == RemediationStatus.PatchingOnSchedule)
                        {
                            plans[match.CveId].Targets.Add(new PatchTarget(host.Id, run, run));
                        }
                    }
                    else
                    {
                        status = RemediationStatus.NoFixYet;
                    }

                    subject.Add(status, null);
                }
            }
        }

        // ---- Linux packages: the distribution's own updater, host count only ----
        if (packageMatches.Count > 0)
        {
            var counts = await _packages.GetHostCountsByTripleAsync(cancellationToken);
            foreach (var match in packageMatches)
            {
                var count = counts.GetValueOrDefault(new PackageTriple(match.Ecosystem, match.Name, match.Version));
                if (count > 0)
                {
                    plans[match.CveId].Subject(VulnerabilitySubjectKind.OperatingSystemPackage, $"{match.Ecosystem}/{match.Name}", match.Name, match.Version)
                        .Add(RemediationStatus.DistributionUpdates, null, count);
                }
            }
        }

        return plans.ToDictionary(p => p.Key, p => p.Value.Build(), StringComparer.OrdinalIgnoreCase);
    }

    private sealed class CvePlanBuilder
    {
        private readonly Dictionary<(VulnerabilitySubjectKind, string, string), SubjectBuilder> _subjects = new();

        public List<PatchTarget> Targets { get; } = new();

        public SubjectBuilder Subject(VulnerabilitySubjectKind kind, string key, string displayName, string version)
        {
            if (!_subjects.TryGetValue((kind, key, version), out var builder))
            {
                _subjects[(kind, key, version)] = builder = new SubjectBuilder(kind, displayName, version);
            }

            return builder;
        }

        public CvePlan Build() => new(
            _subjects.Values.Select(s => s.Build())
                .OrderByDescending(s => s.Statuses.Sum(c => c.HostCount))
                .ThenBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.Version, StringComparer.Ordinal)
                .ToList(),
            Targets.DistinctBy(t => (t.HostId, t.Name.ToLowerInvariant())).ToList());
    }

    private sealed class SubjectBuilder
    {
        private readonly VulnerabilitySubjectKind _kind;
        private readonly string _displayName;
        private readonly string _version;
        private readonly Dictionary<RemediationStatus, (int Count, string? Owner)> _counts = new();

        public SubjectBuilder(VulnerabilitySubjectKind kind, string displayName, string version)
        {
            _kind = kind;
            _displayName = displayName;
            _version = version;
        }

        public void Add(RemediationStatus status, string? owner, int count = 1)
        {
            var current = _counts.GetValueOrDefault(status);
            _counts[status] = (current.Count + count, current.Owner ?? owner);
        }

        public SubjectRemediationDto Build() => new(
            _kind, _displayName, _version,
            _counts
                .OrderByDescending(c => IsPatchable(c.Key))
                .ThenByDescending(c => c.Value.Count)
                .ThenBy(c => c.Key)
                .Select(c => new RemediationCountDto(c.Key, c.Value.Count, c.Key == RemediationStatus.ManagedElsewhere ? c.Value.Owner : null))
                .ToList());
    }
}

/// <summary>One CVE's plan: its subjects with per-status host counts, and the (host, subject) pairs a Patch now would raise.</summary>
public record CvePlan(IReadOnlyList<SubjectRemediationDto> Subjects, IReadOnlyList<PatchTarget> Targets)
{
    public static readonly CvePlan Empty = new([], []);

    /// <summary>Any host in a status a Kintsugi patch will not fix.</summary>
    public bool NeedsContainment => Subjects.Any(s => s.Statuses.Any(c => c.HostCount > 0 && !CveRemediationPlanner.IsPatchable(c.Status)));
}

/// <summary>A (host, run name, platform bucket) Patch now would raise: an application's own path, or the OS named for itself.</summary>
public record PatchTarget(Guid HostId, string Name, string Platform);
