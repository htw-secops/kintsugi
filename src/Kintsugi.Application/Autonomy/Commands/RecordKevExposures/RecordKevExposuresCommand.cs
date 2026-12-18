using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Autonomy.Commands.RecordKevExposures;

/// <summary>Refresh the native exposure record from installed versions. A failed read must
/// neither reset a device's detection clock nor certify an empty fleet.</summary>
public record RecordKevExposuresCommand : IRequest<DateTimeOffset?>;

public sealed class RecordKevExposuresCommandHandler(
    IKevExposureRepository exposures, IUnitOfWork unitOfWork, TimeProvider time)
    : IRequestHandler<RecordKevExposuresCommand, DateTimeOffset?>
{
    public Task<DateTimeOffset?> Handle(RecordKevExposuresCommand request, CancellationToken cancellationToken) =>
        exposures.WithRefreshSnapshotAsync(ReconcileAsync, cancellationToken);

    private async Task<DateTimeOffset?> ReconcileAsync(KevExposureRefresh stamp, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (now - stamp.SyncedAtUtc < KevExposureRefresh.Interval) return null;

        var inventory = await exposures.LoadInventoryAsync(now, cancellationToken);
        if (inventory == null) return null;

        var held = (await exposures.GetAllAsync(cancellationToken)).ToDictionary(e => (e.HostId, e.Cve));
        if (inventory.PendingHosts is { Count: > 0 } pending)
        {
            // Withhold a generation that would close a detection on an incompletely assessed host.
            // Check before changing tracked rows so even a subsequent save cannot reset its clock.
            var present = inventory.Matches.Select(m => (m.HostId, m.Cve.Trim().ToUpperInvariant())).ToHashSet();
            if (held.Keys.Any(key => pending.Contains(key.HostId) && !present.Contains(key))) return null;
        }
        // PostgreSQL stores microseconds. Use exactly the same instant in the event and the feed.
        now = time.GetUtcNow();
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        var seen = new HashSet<(Guid, string)>();
        foreach (var match in inventory.Matches.OrderBy(m => m.Product, StringComparer.Ordinal)
                     .ThenBy(m => m.Version, StringComparer.Ordinal))
        {
            var cve = match.Cve.Trim().ToUpperInvariant();
            var key = (match.HostId, cve);
            if (!seen.Add(key)) continue;
            if (!held.Remove(key, out var row))
            {
                row = HostKevExposure.Create(match.HostId, cve, now);
                await exposures.AddAsync(row, cancellationToken);
            }
            row.Seen(now, match.Product, match.Version);
        }
        foreach (var closed in held.Values) exposures.Remove(closed);

        stamp.Record(now, inventory.CatalogueUtc, seen.Count);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return now;
    }
}
