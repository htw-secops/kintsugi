using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Autonomy.Queries.GetKevBacklog;

public sealed class GetKevBacklogQueryHandler(
    IKevBacklogSnapshotRepository snapshots, IKevExposureRepository exposures, TimeProvider time)
    : IRequestHandler<GetKevBacklogQuery, KevBacklogDto>
{
    public const string TargetText = "Kintsugi counts each managed serial once. A device is overdue more than 48 hours after its earliest open detection.";

    public async Task<KevBacklogDto> Handle(GetKevBacklogQuery request, CancellationToken cancellationToken)
    {
        var days = request.Days is >= 7 and <= 365 ? request.Days : 60;
        var reading = await exposures.ReadAsync(cancellationToken);
        var now = time.GetUtcNow();
        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var stored = await snapshots.GetSinceAsync(today.AddDays(-days), cancellationToken);
        var series = stored
            .Where(s => s.Basis == KevBacklogSnapshot.NativeBasis && s.SnapshotDateUtc < today)
            .Select(s => new KevBacklogPointDto(s.SnapshotDateUtc, s.DevicesOpen, s.DevicesWithinTarget,
                s.DevicesOverdue, s.DevicesDueWithin24Hours, s.OverdueNotSeen7Days, s.TopCveId, s.TopCveDevices))
            .ToList();

        KevBacklogPointDto? live = null;
        if (reading != null && reading.IsCurrent(now))
        {
            var p = KevBacklog.Compute(reading, now);
            live = new(today, p.DevicesOpen, p.WithinTarget, p.Overdue, p.DueWithin24Hours,
                p.OverdueNotSeen7Days, p.TopCveId, p.TopCveDevices);
        }

        return new KevBacklogDto(series, live, TargetText, reading?.Refresh.SyncedAtUtc,
            live == null ? null : reading?.Refresh.ValidUntilUtc);
    }
}
