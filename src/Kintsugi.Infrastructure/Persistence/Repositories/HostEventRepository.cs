using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Autonomy;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class HostEventRepository : IHostEventRepository
{
    private readonly ApplicationDbContext _context;

    public HostEventRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task AddAsync(HostEvent hostEvent, CancellationToken cancellationToken) =>
        await _context.HostEvents.AddAsync(hostEvent, cancellationToken);

    public async Task<HostEvent?> GetLatestForSubjectAsync(Guid hostId, string subject, CancellationToken cancellationToken)
    {
        // An event added earlier in this same unit of work is not in the database yet, so the
        // tracked ones are looked at first: two failures reported in one request must fold too.
        var pending = _context.ChangeTracker.Entries<HostEvent>()
            .Where(e => e.State == EntityState.Added && e.Entity.HostId == hostId && e.Entity.Subject == subject)
            .Select(e => e.Entity)
            .OrderByDescending(e => e.OccurredUtc)
            .FirstOrDefault();
        if (pending is not null)
        {
            return pending;
        }

        return await _context.HostEvents
            .Where(e => e.HostId == hostId && e.Subject == subject)
            .OrderByDescending(e => e.OccurredUtc)
            .ThenByDescending(e => e.CreatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<HostEvent>> GetForHostAsync(Guid hostId, int take, CancellationToken cancellationToken) =>
        await _context.HostEvents
            .AsNoTracking()
            .Where(e => e.HostId == hostId)
            .OrderByDescending(e => e.OccurredUtc)
            .ThenByDescending(e => e.CreatedAtUtc)
            .Take(take)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<PatchActivityRecord>> GetPatchActivitySinceAsync(DateTimeOffset sinceUtc, CancellationToken cancellationToken) =>
        await _context.HostEvents
            .AsNoTracking()
            .Where(e => e.OccurredUtc >= sinceUtc
                && (e.Kind == HostEventKind.ApplicationPatched
                    || e.Kind == HostEventKind.OperatingSystemPatched
                    || e.Kind == HostEventKind.PatchNowPickedUp
                    || e.Kind == HostEventKind.PatchNowRequested))
            .Select(e => new PatchActivityRecord(e.HostId, e.Kind, e.Subject, e.OccurredUtc, e.Actor))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<HostEvent>> GetEventsSinceAsync(DateTimeOffset sinceUtc, int take, CancellationToken cancellationToken) =>
        await _context.HostEvents
            .AsNoTracking()
            .Where(e => e.OccurredUtc >= sinceUtc)
            .OrderByDescending(e => e.OccurredUtc)
            .Take(take)
            .ToListAsync(cancellationToken);

    private static readonly HostEventKind[] HealthKinds =
    [
        HostEventKind.UnexpectedShutdown,
        HostEventKind.HardwareErrorFatal,
        HostEventKind.HardwareErrorCorrected,
    ];

    // What an agent reports through the health route, so a retried report is recognised. Only the de-duplication
    // reads it: the assessment, the device report and the investigation read HealthKinds alone.
    private static readonly HostEventKind[] ReportedKinds = [.. HealthKinds, HostEventKind.DiskCleanup];

    public async Task<IReadOnlyList<Kintsugi.Application.DeviceHealth.HealthEventRecord>> GetHealthEventsSinceAsync(DateTimeOffset sinceUtc, CancellationToken cancellationToken) =>
        await _context.HostEvents
            .AsNoTracking()
            .Where(e => e.OccurredUtc >= sinceUtc && HealthKinds.Contains(e.Kind))
            .Select(e => new Kintsugi.Application.DeviceHealth.HealthEventRecord(e.HostId, e.Kind, e.OccurredUtc))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Kintsugi.Application.DeviceHealth.HealthEventRecord>> GetHealthEventsForHostSinceAsync(Guid hostId, DateTimeOffset sinceUtc, CancellationToken cancellationToken)
    {
        // Events added earlier in this unit of work are not in the database yet: they count too.
        var pending = _context.ChangeTracker.Entries<HostEvent>()
            .Where(e => e.State == EntityState.Added && e.Entity.HostId == hostId && ReportedKinds.Contains(e.Entity.Kind) && e.Entity.OccurredUtc >= sinceUtc)
            .Select(e => new Kintsugi.Application.DeviceHealth.HealthEventRecord(e.Entity.HostId, e.Entity.Kind, e.Entity.OccurredUtc))
            .ToList();

        var stored = await _context.HostEvents
            .AsNoTracking()
            .Where(e => e.HostId == hostId && e.OccurredUtc >= sinceUtc && ReportedKinds.Contains(e.Kind))
            .Select(e => new Kintsugi.Application.DeviceHealth.HealthEventRecord(e.HostId, e.Kind, e.OccurredUtc))
            .ToListAsync(cancellationToken);

        return stored.Concat(pending).ToList();
    }

    public Task<DateTimeOffset?> GetOldestEventUtcAsync(CancellationToken cancellationToken) =>
        _context.HostEvents
            .OrderBy(e => e.OccurredUtc)
            .Select(e => (DateTimeOffset?)e.OccurredUtc)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken) =>
        // The local-administrator kinds are exempt (IP-1272): the audit of who read a break-glass password is not retention-bound.
        Prunable(_context.HostEvents, cutoffUtc).ExecuteDeleteAsync(cancellationToken);

    /// <summary>The events retention may delete: older than the cutoff and not one of <see cref="HostEvent.NeverPruned"/>.
    /// Public so a test can run the filter, which an InMemory database cannot do through <c>ExecuteDelete</c>.</summary>
    public static IQueryable<HostEvent> Prunable(IQueryable<HostEvent> events, DateTimeOffset cutoffUtc) =>
        events.Where(e => e.OccurredUtc < cutoffUtc && !NeverPrunedKinds.Contains(e.Kind));

    private static readonly HostEventKind[] NeverPrunedKinds = [.. HostEvent.NeverPruned];
}
