using System.Data;
using Kintsugi.Application.Horizon.Queries.GetHorizonFleet;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

/// <summary>Pin hosts, open failures, baselines and the last register pull to the same database snapshot.</summary>
public sealed class HorizonFleetReader(ApplicationDbContext db) : IHorizonFleetReader
{
    public async Task<FleetInventory> ReadAsync(CancellationToken cancellationToken)
    {
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken)
            : null;
        var hosts = await db.Hosts.AsNoTracking().Where(h => h.DeletedAtUtc == null)
            .Select(h => new FleetHost(h.Id, h.SerialNumber, h.Role, h.OperatingSystem, h.OperatingSystemId,
                h.OperatingSystemVersionId, h.LastSeenUtc, h.RestartRequiredSinceUtc != null, h.WuScanUpdatesFound, h.WuScanAtUtc))
            .ToListAsync(cancellationToken);
        var failures = await db.PatchFailures.AsNoTracking().Where(f => f.Resolution == PatchFailureResolution.Outstanding)
            .Select(f => new FleetFailure(f.HostId, f.ApplicationName, f.Details, f.FirstFailedUtc, f.LastFailedUtc))
            .ToListAsync(cancellationToken);
        var baselines = await db.WindowsPatchBaselines.AsNoTracking().ToListAsync(cancellationToken);
        var register = await db.AssetRegisterSettings.AsNoTracking()
            .Where(r => r.Enabled && r.LastPullStatus == AssetRegisterSettings.StatusOk)
            .Select(r => new { r.LastPullUtc, r.LastPullCount }).SingleOrDefaultAsync(cancellationToken);
        var assets = register == null ? [] : await db.AssetRecords.AsNoTracking()
            .Select(r => new FleetAsset(r.SerialNumber, r.Status, r.ReceivedAtUtc)).ToListAsync(cancellationToken);
        if (transaction != null) await transaction.CommitAsync(cancellationToken);
        return new FleetInventory(hosts, failures, baselines, assets, register?.LastPullUtc, register?.LastPullCount);
    }
}
