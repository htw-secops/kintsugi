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
        var now = time.GetUtcNow();
        if (await snapshots.ExistsForDateAsync(now, cancellationToken)) return false;
        var reading = await exposures.ReadAsync(cancellationToken);
        if (reading == null || !reading.IsCurrent(now)) return false;

        var p = KevBacklog.Compute(reading, now);
        await snapshots.AddAsync(
            KevBacklogSnapshot.Record(now, p.DevicesOpen, p.WithinTarget, p.Overdue, p.DueWithin24Hours,
                p.OverdueNotSeen7Days, p.TopCveId, p.TopCveDevices), cancellationToken);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return true;
    }
}
