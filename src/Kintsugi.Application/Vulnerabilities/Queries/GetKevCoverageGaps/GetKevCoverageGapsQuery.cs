using Kintsugi.Application.Horizon.Queries.GetHorizonFleet;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using MediatR;

namespace Kintsugi.Application.Vulnerabilities.Queries.GetKevCoverageGaps;

public sealed record GetKevCoverageGapsQuery : IRequest<KevCoverageGaps>;
public sealed record KevCoverageGaps(DateTimeOffset? SyncedAtUtc, DateTimeOffset? ValidUntilUtc,
    bool Available, bool RegisterCurrent, IReadOnlyList<KevCoverageGapItem> Items);

public sealed record KevCoverageGapItem(Guid? HostId, string? Hostname, string Serial, string? Platform,
    DateTimeOffset? LastSeenUtc, string? AgentVersion, string[] Reasons, int HeldFindings, string[] CandidateCves,
    string[] Examples, KevStoredChecks? StoredChecks = null);

public sealed record CoverageHost(Guid Id, string Serial, string Hostname, string? Os, string? OsId,
    DateTimeOffset? LastSeenUtc, string? AgentVersion);
public sealed record CoverageExposure(Guid HostId, string Cve, DateTimeOffset LastSeenUtc);
public sealed record CoverageGapInventory(KevExposureRefresh? Stamp, KevCoverageReview? Review,
    IReadOnlyList<CoverageHost> Hosts, IReadOnlyList<CoverageExposure> Exposures, DateTimeOffset? Pulled,
    int? RegisterCount, IReadOnlyList<FleetAsset> Assets);

public interface IKevCoverageGapReader
{
    Task<CoverageGapInventory> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>Only the admin review contains host identities. A partial zero still has a useful
/// worklist. It cannot certify a clean fleet. The register is checked independently.</summary>
public sealed class GetKevCoverageGapsQueryHandler(IKevCoverageGapReader reader, TimeProvider time)
    : IRequestHandler<GetKevCoverageGapsQuery, KevCoverageGaps>
{
    public async Task<KevCoverageGaps> Handle(GetKevCoverageGapsQuery request, CancellationToken cancellationToken)
    {
        var inventory = await reader.ReadAsync(cancellationToken);
        var stamp = inventory.Stamp;
        var now = time.GetUtcNow();
        var review = inventory.Review;
        var available = stamp is { Coverage.AssessmentVersion: KevCoverage.Version } && stamp.IsCurrent(now) &&
            review?.SyncedAtUtc == stamp.SyncedAtUtc &&
            inventory.Exposures.Count(e => e.LastSeenUtc == stamp.SyncedAtUtc) == stamp.Findings &&
            inventory.Exposures.Count == stamp.Findings + stamp.Coverage.HeldFindings;
        var register = FleetRegister.Current(inventory.Pulled, inventory.RegisterCount, inventory.Assets, now);
        var gaps = available ? review!.Gaps().ToDictionary(g => g.HostId) : [];
        var rows = new List<KevCoverageGapItem>();
        var exposures = inventory.Exposures.ToLookup(e => e.HostId);
        var serials = new HashSet<string>(StringComparer.Ordinal);
        // One device can have several host ids. Keep blank serials separate and never
        // show an already confirmed CVE on a duplicate host as an extra candidate.
        foreach (var group in inventory.Hosts.GroupBy(h => string.IsNullOrWhiteSpace(h.Serial)
            ? (Serial: "", Id: h.Id) : (Serial: AssetRecord.NormalizeSerial(h.Serial), Id: Guid.Empty)))
        {
            if (group.Key.Serial != "") serials.Add(group.Key.Serial);
            if (!available) continue;
            var latest = group.OrderByDescending(h => h.LastSeenUtc).ThenBy(h => h.Id).First();
            var issues = group.Where(h => gaps.ContainsKey(h.Id)).Select(h => gaps[h.Id]).ToArray();
            var findings = group.SelectMany(h => exposures[h.Id]).ToArray();
            var current = findings.Where(e => e.LastSeenUtc == stamp!.SyncedAtUtc).Select(e => e.Cve).ToHashSet();
            var held = findings.Select(e => e.Cve).Except(current).ToArray();
            var reasons = issues.SelectMany(g => g.Reasons).ToHashSet();
            if (held.Length != 0) reasons.Add("held");
            if (group.Key.Serial == "") reasons.Add("missing_serial");
            if (reasons.Count == 0) continue;
            var candidates = issues.SelectMany(g => g.CandidateCves).Concat(held).Except(current)
                .OrderDescending(StringComparer.Ordinal).ToArray();
            var examples = issues.SelectMany(g => g.Examples).Distinct().Order(StringComparer.Ordinal).Take(5).ToArray();
            var stored = issues.Select(g => g.StoredChecks).OfType<KevStoredChecks>().ToArray();
            if (issues.Length < group.Count() || issues.Any(g => !g.Reasons.Contains("no_assessment")))
                reasons.Remove("no_assessment");
            var checks = stored.Length == 0 ? null : new KevStoredChecks(stored.Sum(s => s.Applications),
                stored.Sum(s => s.OperatingSystems), stored.Sum(s => s.Packages),
                stored.SelectMany(s => s.CandidateCves).Except(current).OrderDescending(StringComparer.Ordinal).ToArray());
            // A partial advisory may be the only stored evidence. A duplicate
            // host's current finding can supersede that last candidate.
            if (checks is { Applications: 0, OperatingSystems: 0, Packages: 0, CandidateCves.Length: 0 })
            {
                checks = null;
                reasons.Remove("last_known");
            }
            var platform = !string.IsNullOrWhiteSpace(latest.OsId) ? PlatformBucket.Linux : PlatformBucket.From(latest.Os);
            rows.Add(new(latest.Id, latest.Hostname, group.Key.Serial, platform, latest.LastSeenUtc,
                latest.AgentVersion, reasons.Order(StringComparer.Ordinal).ToArray(), held.Length, candidates, examples, checks));
        }

        if (register != null)
            foreach (var (serial, status) in register)
                if (status == "in_use" && !serials.Contains(serial))
                    rows.Add(new(null, null, serial, null, null, null, ["missing_agent"], 0, [], []));

        return new(stamp?.SyncedAtUtc, stamp?.ValidUntilUtc, available, register != null,
            rows.OrderByDescending(r => r.CandidateCves.Length != 0).ThenByDescending(r => r.HeldFindings)
                .ThenBy(r => r.Serial, StringComparer.Ordinal).ThenBy(r => r.HostId).ToArray());
    }
}
