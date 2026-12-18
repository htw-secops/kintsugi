using MediatR;
using Kintsugi.Application.Autonomy.Queries.GetMostExposedDevices;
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
        var start = new DateTimeOffset(time.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero).AddDays(-days);
        var stored = await snapshots.GetSinceAsync(start, cancellationToken);
        var reading = await exposures.ReadAsync(cancellationToken);
        var now = time.GetUtcNow();
        var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);
        var series = stored
            .Where(s => s.Basis == KevBacklogSnapshot.CurrentSeries && s.SnapshotDateUtc >= today.AddDays(-days) && s.SnapshotDateUtc < today)
            .Select(s => new KevBacklogPointDto(s.SnapshotDateUtc, s.DevicesOpen, s.DevicesWithinTarget,
                s.DevicesOverdue, s.DevicesDueWithin24Hours, s.OverdueNotSeen7Days, s.TopCveId, s.TopCveDevices,
                s.Coverage, s.SourceSyncedAtUtc))
            .ToList();

        KevBacklogPointDto? live = null;
        IReadOnlyList<MostExposedDeviceDto>? devices = null;
        if (reading != null && reading.IsCurrent(now))
        {
            var p = KevBacklog.Compute(reading, now);
            // The dashboard must show the same generation in the card and the chart, even during a refresh.
            devices = GetMostExposedDevicesQueryHandler.Top(reading, 5).Devices;
            live = new(today, p.DevicesOpen, p.WithinTarget, p.Overdue, p.DueWithin24Hours,
                p.OverdueNotSeen7Days, p.TopCveId, p.TopCveDevices, reading.Refresh.Coverage, reading.Refresh.SyncedAtUtc);
        }

        return new KevBacklogDto(series, live, TargetText, reading?.Refresh.SyncedAtUtc,
            live == null ? null : reading?.Refresh.ValidUntilUtc, devices, reading?.Refresh.Coverage);
    }
}
