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
    }

    private readonly Dictionary<Guid, Review> _gaps = [];
    private readonly HashSet<(Guid HostId, string Name, string Version)> _liveUserCopies = [];
    private readonly HashSet<(Guid HostId, string Cve)> _missingOffers = [];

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
            if (!_devices.ContainsKey(id)) Gap(id, "missing_serial");
            if (_unresolved.Count > 0 || (_pending.Contains(id) && review.Reasons.Count == 0))
                Gap(id, "pending_advisories");
            if (review.Reasons.Count == 0) continue;
            result.Add(new(id, review.Reasons.Order(StringComparer.Ordinal).ToArray(),
                review.Candidates.Order(StringComparer.Ordinal).ToArray(), review.Examples.ToArray()));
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
            if (!_osCurrent.Contains(host.Id) || !UsableObservation(offer.LastReportedUtc) ||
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
            _matches.Add(new(host.Id, d.Cve, ".NET Framework", "", "msrc-framework", Kb: d.Kb));
        }
    }

    public void ObservedPackage(KevHost host, string name, string version, string source, string cve,
        DateTimeOffset? observed, DateTimeOffset assessed)
    {
        if (PackagesCurrent.Contains(host.Id)) return;
        // Older dpkg agents checked installed status and supplied the exact source version.
        // A row alone cannot establish the distribution used by OSV. Without a matching
        // recent registration it is only a request for verification.
        if (source != "dpkg" || host.OsId?.ToLowerInvariant() is not ("debian" or "ubuntu") ||
            host.Ecosystem == null || host.Receipt?.PackagesComplete != null) return;
        if (host.Receipt == null && observed is { } created && UsableObservation(created))
        {
            Gap(host.Id, "unverified_version", name, cve);
            return;
        }
        if (host.Receipt?.LegacyPackagesUtc is not { } at || !host.Receipt.HasCurrentRegistration() ||
            !UsableObservation(at) || !_osCurrent.Contains(host.Id) || observed > at) return;
        Limit(at + InventoryMaxAge);
        Limit(assessed + (_now - _cutoff));
        _assessed.Add(host.Id);
        _matches.Add(new(host.Id, cve, name, version, "osv-observed"));
    }
}
