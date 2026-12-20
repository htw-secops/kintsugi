using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public sealed record KevMatch(Guid HostId, string Cve, string Product, string Version,
    string? EvidenceSource = null, string? FixedVersion = null, string? Kb = null,
    string? SubjectKey = null, Guid? MappingId = null, bool OperatingSystem = false, bool PerUser = false,
    bool SignedUserCopy = false, FrameworkUpdate? FrameworkOffer = null, bool RunningBrowser = false);
public sealed record KevInventory(DateTimeOffset CatalogueUtc, IReadOnlyList<KevMatch> Matches,
    IReadOnlySet<Guid>? PendingHosts = null, KevCoverage? Coverage = null,
    IReadOnlyDictionary<Guid, string>? DeviceKeys = null, IReadOnlySet<string>? Catalogue = null,
    IReadOnlySet<(Guid HostId, string Cve)>? VerifiedClosures = null, DateTimeOffset? EvidenceExpiresUtc = null,
    ILookup<(Guid HostId, string Cve), KevProductEvidence>? HeldProducts = null,
    IReadOnlyList<KevCoverageGap>? Gaps = null,
    IReadOnlySet<(Guid HostId, string Cve)>? FrameworkConfirmations = null)
{
    public bool CanClose(Guid hostId, string cve) => Catalogue?.Contains(cve) == false ||
        (FrameworkConfirmations?.Contains((hostId, cve)) != true &&
            (PendingHosts?.Contains(hostId) != true || VerifiedClosures?.Contains((hostId, cve)) == true));
}
public sealed record KevDetection(Guid HostId, string? Serial, string Hostname, DateTimeOffset? LastSeenUtc,
    string Cve, DateTimeOffset FoundAt, string? Product, string? Version, DateOnly? CatalogueDueDate = null,
    string? AssetStatus = null, string? CvssVector = null, string? EvidenceSource = null,
    string? FixedVersion = null, string? Kb = null, string? OperatingSystem = null,
    IReadOnlyList<KevProductEvidence>? Products = null);

public sealed record KevReading(KevExposureRefresh Refresh, IReadOnlyList<KevDetection> Findings)
{
    public bool IsCurrent(DateTimeOffset now) => Refresh.IsCurrent(now) && Findings.Count == Refresh.Findings
        && Refresh.Coverage is { AssessmentVersion: KevCoverage.Version }
        && Findings.All(f => f.FoundAt <= Refresh.SyncedAtUtc)
        && (Refresh.Coverage is { Partial: false } || Findings.Any(f => !string.IsNullOrWhiteSpace(f.Serial)));

    // Re-enrolment can give one device more than one host id. Keep the earliest open native pair.
    public IEnumerable<KevDetection> Managed() => Findings.Where(f => !string.IsNullOrWhiteSpace(f.Serial))
        .GroupBy(f => (Serial: AssetRecord.NormalizeSerial(f.Serial!), f.Cve)).Select(g =>
        {
            var first = g.MinBy(f => f.FoundAt)!;
            var latest = g.MaxBy(f => f.LastSeenUtc) ?? first;
            return latest with
            {
                Serial = g.Key.Serial, FoundAt = first.FoundAt,
                Products = g.SelectMany(f => f.Products ?? []).Distinct().ToArray()
            };
        });
}

public interface IKevExposureRepository
{
    Task<KevInventory?> LoadInventoryAsync(DateTimeOffset now, CancellationToken cancellationToken);
    Task RecordGapsAsync(DateTimeOffset syncedAtUtc, IReadOnlyList<KevCoverageGap> gaps, CancellationToken cancellationToken);
    Task<KevReading?> ReadAsync(CancellationToken cancellationToken);
    /// <summary>Read the marker, inventory and held detections, then save their reconciliation
    /// against one database snapshot. Return a timestamp only after the transaction commits.</summary>
    Task<DateTimeOffset?> WithRefreshSnapshotAsync(
        Func<KevExposureRefresh, CancellationToken, Task<DateTimeOffset?>> reconcile, CancellationToken cancellationToken);
    Task<IReadOnlyList<HostKevExposure>> GetAllAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<KevDeviceClock>> GetClocksAsync(CancellationToken cancellationToken);
    void AddClock(KevDeviceClock clock);
    void RemoveClock(KevDeviceClock clock);
    Task AddAsync(HostKevExposure exposure, CancellationToken cancellationToken);
    void Remove(HostKevExposure exposure);
}

public interface IKevRefreshPublisher
{
    Task PublishAsync(DateTimeOffset syncedAt, CancellationToken cancellationToken);
}
