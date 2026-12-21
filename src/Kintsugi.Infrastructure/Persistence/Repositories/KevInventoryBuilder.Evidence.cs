using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

internal sealed partial class KevInventoryBuilder
{
    private sealed class Review
    {
        public readonly HashSet<string> Reasons = [];
        public readonly HashSet<string> Candidates = [];
        public readonly SortedSet<string> Examples = new(StringComparer.Ordinal);
        public int StoredApplications, StoredSystems, StoredPackages;
        public readonly HashSet<string> StoredCandidates = [];
        public bool HasStoredChecks => StoredApplications + StoredSystems + StoredPackages > 0;
        public bool HasStoredEvidence => HasStoredChecks || StoredCandidates.Count > 0;
    }

    private readonly Dictionary<Guid, Review> _gaps = [];
    private readonly HashSet<(Guid HostId, string Name, string Version)> _liveUserCopies = [];
    private readonly HashSet<(Guid HostId, string Cve)> _missingOffers = [];
    private readonly HashSet<(Guid HostId, string Cve)> _frameworkConfirmations = [];

    private void StoredCandidate(Guid id, string name, string version, string cve)
    {
        if (!_catalogue.Contains(cve)) return;
        _gaps[id].StoredCandidates.Add(cve);
        Gap(id, "unverified_version", $"{name} {version}", cve);
    }

    private void Gap(Guid id, string reason, string? example = null, string? candidate = null)
    {
        var entry = _gaps[id];
        entry.Reasons.Add(reason);
        if (candidate != null && _catalogue.Contains(candidate)) entry.Candidates.Add(candidate);
        if (string.IsNullOrWhiteSpace(example) || example.Any(char.IsControl)) return;
        entry.Examples.Add(example.Trim());
        if (entry.Examples.Count > 5) entry.Examples.Remove(entry.Examples.Max!);
    }

    private IReadOnlyList<KevCoverageGap> BuildGaps()
    {
        foreach (var id in _unsupported) Gap(id, "unsupported");
        foreach (var (id, _) in _missingOffers) Gap(id, "framework_evidence");
        foreach (var (id, cve) in _uncertain) Gap(id, "pending_advisories", candidate: cve);
        var result = new List<KevCoverageGap>();
        foreach (var (id, review) in _gaps)
        {
            if (!_assessed.Contains(id)) Gap(id, "no_assessment");
            if (review.HasStoredEvidence) Gap(id, "last_known");
            if (!_devices.ContainsKey(id)) Gap(id, "missing_serial");
            if (_unresolved.Count > 0 || (_pending.Contains(id) && review.Reasons.Count == 0))
                Gap(id, "pending_advisories");
            if (review.Reasons.Count == 0) continue;
            result.Add(new(id, review.Reasons.Order(StringComparer.Ordinal).ToArray(),
                review.Candidates.Order(StringComparer.Ordinal).ToArray(), review.Examples.ToArray(),
                review.HasStoredEvidence ? new(review.StoredApplications, review.StoredSystems, review.StoredPackages,
                    review.StoredCandidates.Order(StringComparer.Ordinal).ToArray()) : null));
        }
        return result;
    }

    private bool UsableObservation(DateTimeOffset at) =>
        at <= _now && at > _now + KevExposureRefresh.Interval - InventoryMaxAge;

    public void RecentProfiles(KevHost host)
    {
        if (host.Platform != "windows" || !_appsCurrent.Contains(host.Id) || !_osCurrent.Contains(host.Id) ||
            host.Receipt is not { AllUserProfilesScanned: false, ApplicationsUtc: { } at } receipt ||
            receipt.RecentProfiles() is not { Applications: { Count: <= 512 } } recent ||
            recent.OperatingSystemVersionId != host.OsVersion || recent.OldestObservedUtc > at) return;

        // A recently observed copy can still require a fix. Even an explicit empty result
        // from every previously loaded profile cannot establish live removal.
        if (recent.AllProfilesCovered && UsableObservation(recent.OldestObservedUtc))
        {
            Limit(recent.OldestObservedUtc + InventoryMaxAge);
            _gaps[host.Id].Reasons.Remove("missing_profiles");
            Gap(host.Id, "recent_profiles");
        }
        foreach (var app in recent.Applications.OrderByDescending(a => a.ObservedUtc ?? recent.OldestObservedUtc))
        {
            var observed = app.ObservedUtc ?? recent.OldestObservedUtc;
            if (observed < recent.OldestObservedUtc || observed > at || !UsableObservation(observed)) continue;
            var subject = CpeMapping.Normalize(app.Name);
            if (!_liveUserCopies.Add((host.Id, subject, app.Version))) continue;
            _apps++;
            Subject(host, CpeSubjectKind.Application, subject, app.Name, app.Version, perUser: true, additional: true,
                observed: observed, historical: true);
        }
    }

    public void FrameworkOffer(KevHost host, HostUpdateDownload offer, IEnumerable<HostUpdateHistoryEntry> history)
    {
        if (host.Platform != "windows" || _windows == null ||
            OperatingSystemSubject.Derive(host.Os, host.OsId, host.OsVersion) is not { Version: not null } os ||
            !Guid.TryParseExact(offer.UpdateId, "D", out var update) || update == Guid.Empty) return;
        foreach (var d in _windows.EvaluateFrameworkOffer(os.SubjectKey, offer.Title))
        {
            if (d.Affected != true || d.Kb == null || !_microsoft.Contains(d.Cve)) continue;
            // A successful install or an ambiguous partial install conflicts with a pending
            // offer. A re-offer may be a repair, so neither side can certify current status.
            // On a pre-receipt host, require the independently verified build, the
            // same boot and an offer contemporaneous with that registration.
            var paired = _corroborated.Contains(host.Id) && host.RegistrationUtc is { } registered &&
                offer.LastReportedUtc >= host.BootUtc && (offer.LastReportedUtc - registered).Duration() <= Host.OnlineWindow;
            if ((!_osCurrent.Contains(host.Id) && !paired) || !UsableObservation(offer.LastReportedUtc) ||
                history.Any(e => e.Operation == UpdateHistoryOperation.Install &&
                    e.Result is UpdateHistoryResult.Succeeded or UpdateHistoryResult.SucceededWithErrors &&
                    (string.Equals(e.UpdateId, offer.UpdateId, StringComparison.OrdinalIgnoreCase) ||
                        e.Title.Contains($"({d.Kb})", StringComparison.OrdinalIgnoreCase))))
            {
                Gap(host.Id, "unverified_version", $".NET Framework {d.Kb}", d.Cve);
                _pending.Add(host.Id);
                continue;
            }
            _missingOffers.Remove((host.Id, d.Cve));
            Limit(offer.LastReportedUtc + InventoryMaxAge);
            _assessed.Add(host.Id);
            // Windows Update is offering this KB. The installed Framework version is
            // unknown. Never substitute an OS build or use the offer as a patch target.
            _matches.Add(new(host.Id, d.Cve, ".NET Framework", "", "msrc-framework", Kb: d.Kb,
                FrameworkOffer: new(update, os.SubjectKey, offer.LastReportedUtc)));
        }
    }

    public void FrameworkInstalled(KevHost host, IEnumerable<HostUpdateHistoryEntry> history)
    {
        if (!_osCurrent.Contains(host.Id) || _windows == null ||
            KevWindowsHistory.InstalledFramework(host, history, _now) is not { } installed ||
            OperatingSystemSubject.Derive(host.Os, host.OsId, host.OsVersion) is not { } os) return;
        foreach (var fix in _windows.FrameworkFixes(os.SubjectKey, installed.Title))
        {
            if (!_missingOffers.Contains((host.Id, fix.Cve)) || !_microsoft.Contains(fix.Cve)) continue;
            var prior = _prior[host.Id].Where(p => p.Source == "msrc-framework" && p.Cve == fix.Cve).ToArray();
            // An older offer recorded only the KB. Require a unique current MSRC
            // fix and direct installed-state proof after the last observation.
            if (prior.Any(p => p.Evidence?.Kb != fix.Kb || p.FirstSeen is not { } first ||
                installed.OccurredUtc <= first || p.LastSeen is not { } last || host.NoUpdatesScanUtc <= last ||
                (p.Evidence.FrameworkOffer is { } offer && (offer.SubjectKey != os.SubjectKey ||
                    offer.UpdateId != Guid.Parse(installed.UpdateId!) || installed.OccurredUtc <= offer.ReportedUtc)))) continue;
            _verified.UnionWith(prior);
            if (prior.Length > 0) _frameworkConfirmations.Add((host.Id, fix.Cve));
            _missingOffers.Remove((host.Id, fix.Cve));
            Limit(host.NoUpdatesScanUtc!.Value + InventoryMaxAge);
            _assessed.Add(host.Id);
        }
    }

    private readonly Dictionary<Guid, DateTimeOffset> _observedDpkg = [];
    private readonly HashSet<Guid> _storedPackages = [];

    // There is no completeness attestation on a legacy report. A source version can
    // still be checked independently if we can establish its exact OSV distribution.
    public void PackageEvidence(KevHost host, int count, int ready, DateTimeOffset? first, DateTimeOffset? last,
        bool originalDpkg, IEnumerable<(string Name, string Version)> markers)
    {
        if (PackagesCurrent.Contains(host.Id) || host.Ecosystem == null || first == null || last == null || last > _now)
            return;
        var receipt = host.Receipt;
        if (receipt?.OperatingSystemUtc > _now || receipt?.PackagesUtc > _now || receipt?.LegacyPackagesUtc > _now) return;
        if (originalDpkg && count is > 0 and < 5000 &&
            host.OsId is "ubuntu" or "debian" && receipt?.PackagesComplete == null)
        {
            // ReplaceForHostAsync retains unchanged rows. A dated report re-observes
            // all of them. Without one, require every row and the registration to be
            // fresh independently and use the earliest of those times. Release markers
            // must agree across the whole set, including during a distribution upgrade.
            DateTimeOffset? observed = null;
            if (receipt?.LegacyPackagesUtc is { } at && receipt.HasCurrentRegistration() &&
                _osCurrent.Contains(host.Id) && UsableObservation(at) && last <= at)
                observed = at;
            else if (receipt == null && host.RegistrationUtc is { } registered && UsableObservation(registered) &&
                UsableObservation(first.Value) && UbuntuRelease(host, markers))
                observed = registered < first.Value ? registered : first.Value;
            if (observed.HasValue)
            {
                _observedDpkg.Add(host.Id, observed.Value);
                Gap(host.Id, "observed_packages");
                return;
            }
        }
        // The OS can change independently of the package list. A reset or downgrade
        // invalidates the association even for the offline review.
        if (receipt == null)
        {
            if (!originalDpkg || !UbuntuRelease(host, markers)) return;
        }
        else
        {
            if (!receipt.HasCurrentRegistration()) return;
            var supplied = receipt.PackagesComplete switch
            {
                true => receipt.PackagesUtc,
                false when receipt.RetainedPackagesUtc == receipt.PackagesUtc => receipt.RetainedPackagesUtc,
                null when originalDpkg && host.OsId is "ubuntu" or "debian" => receipt.LegacyPackagesUtc,
                _ => null
            };
            if (supplied == null || last > supplied) return;
        }
        _storedPackages.Add(host.Id);
        _gaps[host.Id].StoredPackages = ready;
    }

    private static bool UbuntuRelease(KevHost host, IEnumerable<(string Name, string Version)> markers)
    {
        if (host.OsId != "ubuntu" || host.OsVersion is not { } release ||
            !System.Text.RegularExpressions.Regex.IsMatch(release, @"\A[0-9]{2}\.(?:04|10)\z") ||
            host.Os == null || !(host.Os.StartsWith($"Ubuntu {release}.", StringComparison.Ordinal) ||
                host.Os.StartsWith($"Ubuntu {release} ", StringComparison.Ordinal))) return false;
        var rows = markers.ToArray();
        var exact = System.Text.RegularExpressions.Regex.Escape(release);
        return rows.Length == 3 &&
            rows.Any(p => p.Name == "base-files" && System.Text.RegularExpressions.Regex.IsMatch(p.Version,
                @"\A[0-9]+ubuntu[0-9]+(?:\.[0-9]+)*\z")) &&
            rows.Any(p => p.Name == "ubuntu-release-upgrader" && System.Text.RegularExpressions.Regex.IsMatch(p.Version,
                $@"\A1:{exact}\.[0-9]+\z")) &&
            rows.Any(p => p.Name == "distro-info-data" && System.Text.RegularExpressions.Regex.IsMatch(p.Version,
                $@"\A[0-9]+(?:\.[0-9]+)*-0ubuntu0\.{exact}\.[0-9]+\z"));
    }

    public void ObservedPackage(KevHost host, string name, string version, string source, string cve,
        DateTimeOffset? observed, DateTimeOffset assessed)
    {
        if (PackagesCurrent.Contains(host.Id)) return;
        if (_storedPackages.Contains(host.Id))
        {
            StoredCandidate(host.Id, name, version, cve);
            Limit(assessed + (_now - _cutoff));
            return;
        }
        if (source != "dpkg" || observed == null || !_observedDpkg.TryGetValue(host.Id, out var at)) return;
        Limit(at + InventoryMaxAge);
        Limit(assessed + (_now - _cutoff));
        _assessed.Add(host.Id);
        _matches.Add(new(host.Id, cve, name, version, "osv-observed"));
    }
}
