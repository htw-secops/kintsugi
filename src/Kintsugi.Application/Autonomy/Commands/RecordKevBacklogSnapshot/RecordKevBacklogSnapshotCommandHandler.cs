using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Autonomy.Commands.RecordKevBacklogSnapshot;

public sealed class RecordKevBacklogSnapshotCommandHandler(
    IKevBacklogSnapshotRepository snapshots, IKevExposureRepository exposures, IUnitOfWork unitOfWork, TimeProvider time)
    : IRequestHandler<RecordKevBacklogSnapshotCommand, bool>
{
    public async Task<bool> Handle(RecordKevBacklogSnapshotCommand request, CancellationToken cancellationToken)
    {
        var checkedDay = time.GetUtcNow();
        if (await snapshots.ExistsForDateAsync(checkedDay, cancellationToken)) return false;
        var reading = await exposures.ReadAsync(cancellationToken);
        if (reading == null) return false;

        // A slow read can cross the expiry or UTC midnight. Use the time after the last
        // database read both for age bands and for the day that receives this point.
        var now = time.GetUtcNow();
        if (checkedDay.UtcDateTime.Date != now.UtcDateTime.Date)
        {
            checkedDay = now;
            if (await snapshots.ExistsForDateAsync(checkedDay, cancellationToken)) return false;
            now = time.GetUtcNow();
        }
        if (!reading.IsCurrent(now) || checkedDay.UtcDateTime.Date != now.UtcDateTime.Date) return false;

        var p = KevBacklog.Compute(reading, now);
        await snapshots.AddAsync(
            KevBacklogSnapshot.Record(now, p.DevicesOpen, p.WithinTarget, p.Overdue, p.DueWithin24Hours,
                p.OverdueNotSeen7Days, p.TopCveId, p.TopCveDevices, reading.Refresh.Coverage,
                reading.Refresh.SyncedAtUtc), cancellationToken);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (unitOfWork.IsUniqueViolation(ex))
        {
            unitOfWork.DiscardChanges();
            if (await snapshots.ExistsForDateAsync(now, cancellationToken)) return false;
            throw;
        }
    }
}
