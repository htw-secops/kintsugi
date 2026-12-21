using System.Data;
using Kintsugi.Application.Horizon.Queries.GetHorizonFleet;
using Kintsugi.Application.Vulnerabilities.Queries.GetKevCoverageGaps;
using Kintsugi.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public sealed class KevCoverageGapReader(ApplicationDbContext db) : IKevCoverageGapReader
{
    public async Task<CoverageGapInventory> ReadAsync(CancellationToken cancellationToken)
    {
        await using var transaction = db.Database.IsRelational()
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken)
            : null;
        var stamp = await db.KevExposureRefreshes.AsNoTracking()
            .Where(_ => db.VulnerabilitySettings.Any(s => s.Enabled && s.KevValidatedUtc != null &&
                s.KevValidatedUtc == s.KevRefreshedUtc))
            .SingleOrDefaultAsync(cancellationToken);
        var review = stamp == null ? null : await db.KevCoverageReviews.AsNoTracking()
            .SingleOrDefaultAsync(r => r.SyncedAtUtc == stamp.SyncedAtUtc, cancellationToken);
        var hosts = await db.Hosts.AsNoTracking().Where(h => h.DeletedAtUtc == null)
            .Select(h => new CoverageHost(h.Id, h.SerialNumber, h.Hostname, h.OperatingSystem, h.OperatingSystemId,
                h.LastSeenUtc, h.AgentVersion)).ToListAsync(cancellationToken);
        var exposures = review == null ? [] : await db.HostKevExposures.AsNoTracking()
            .Where(e => e.FrameworkConfirmedUtc != review.SyncedAtUtc)
            .Select(e => new CoverageExposure(e.HostId, e.Cve, e.LastSeenUtc)).ToListAsync(cancellationToken);
        var register = await db.AssetRegisterSettings.AsNoTracking()
            .Where(r => r.Enabled && r.LastPullStatus == AssetRegisterSettings.StatusOk)
            .Select(r => new { r.LastPullUtc, r.LastPullCount }).SingleOrDefaultAsync(cancellationToken);
        var assets = register == null ? [] : await db.AssetRecords.AsNoTracking()
            .Select(r => new FleetAsset(r.SerialNumber, r.Status, r.ReceivedAtUtc)).ToListAsync(cancellationToken);
        if (transaction != null) await transaction.CommitAsync(cancellationToken);
        return new(stamp, review, hosts, exposures, register?.LastPullUtc, register?.LastPullCount, assets);
    }
}
