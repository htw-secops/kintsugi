using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public sealed record KevMatch(Guid HostId, string Cve, string Product, string Version);
public sealed record KevInventory(DateTimeOffset CatalogueUtc, IReadOnlyList<KevMatch> Matches,
    IReadOnlySet<Guid>? PendingHosts = null);
public sealed record KevDetection(Guid HostId, string? Serial, string Hostname, DateTimeOffset? LastSeenUtc,
    string Cve, DateTimeOffset FoundAt, string? Product, string? Version, DateOnly? CatalogueDueDate = null,
    string? AssetStatus = null, string? CvssVector = null);

public sealed record KevReading(KevExposureRefresh Refresh, IReadOnlyList<KevDetection> Findings)
{
    public bool IsCurrent(DateTimeOffset now) => Refresh.IsCurrent(now) && Findings.Count == Refresh.Findings
        && Findings.All(f => f.FoundAt <= Refresh.SyncedAtUtc);

    // Re-enrolment can give one device more than one host id. Keep the earliest open native pair.
    public IEnumerable<KevDetection> Managed() => Findings.Where(f => !string.IsNullOrWhiteSpace(f.Serial))
        .GroupBy(f => (f.Serial, f.Cve)).Select(g =>
        {
            var first = g.MinBy(f => f.FoundAt)!;
            var latest = g.MaxBy(f => f.LastSeenUtc) ?? first;
            return first with { HostId = latest.HostId, LastSeenUtc = latest.LastSeenUtc, Hostname = latest.Hostname };
        });
}

public interface IKevExposureRepository
{
    Task<KevInventory?> LoadInventoryAsync(DateTimeOffset now, CancellationToken cancellationToken);
    Task<KevReading?> ReadAsync(CancellationToken cancellationToken);
    /// <summary>Read the marker, inventory and held detections, then save their reconciliation
    /// against one database snapshot. Return a timestamp only after the transaction commits.</summary>
    Task<DateTimeOffset?> WithRefreshSnapshotAsync(
        Func<KevExposureRefresh, CancellationToken, Task<DateTimeOffset?>> reconcile, CancellationToken cancellationToken);
    Task<IReadOnlyList<HostKevExposure>> GetAllAsync(CancellationToken cancellationToken);
    Task AddAsync(HostKevExposure exposure, CancellationToken cancellationToken);
    void Remove(HostKevExposure exposure);
}

public interface IKevRefreshPublisher
{
    Task PublishAsync(DateTimeOffset syncedAt, CancellationToken cancellationToken);
}
