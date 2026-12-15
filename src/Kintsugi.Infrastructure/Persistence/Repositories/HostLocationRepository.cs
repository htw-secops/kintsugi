using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class HostLocationRepository : IHostLocationRepository
{
    private readonly ApplicationDbContext _context;

    public HostLocationRepository(ApplicationDbContext context) => _context = context;

    public async Task<IReadOnlySet<DateTimeOffset>> GetExistingCapturedAsync(
        Guid hostId, IReadOnlyCollection<DateTimeOffset> capturedUtc, CancellationToken cancellationToken) =>
        (await _context.HostLocations
            .AsNoTracking()
            .Where(l => l.HostId == hostId && capturedUtc.Contains(l.CapturedUtc))
            .Select(l => l.CapturedUtc)
            .ToListAsync(cancellationToken)).ToHashSet();

    public Task AddRangeAsync(IEnumerable<HostLocation> readings, CancellationToken cancellationToken) =>
        _context.HostLocations.AddRangeAsync(readings, cancellationToken);

    public async Task<IReadOnlyList<HostLocation>> GetLatestPerHostAsync(DateTimeOffset sinceUtc, CancellationToken cancellationToken) =>
        // Each host's newest row on the (HostId, CapturedUtc) index.
        await _context.HostLocations
            .AsNoTracking()
            .Where(l => l.CapturedUtc >= sinceUtc
                && l.CapturedUtc == _context.HostLocations.Where(o => o.HostId == l.HostId).Max(o => o.CapturedUtc))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<HostLocation>> GetForHostAsync(
        Guid hostId, DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken) =>
        await _context.HostLocations
            .AsNoTracking()
            .Where(l => l.HostId == hostId && l.CapturedUtc >= fromUtc && l.CapturedUtc < toUtc)
            .OrderBy(l => l.CapturedUtc)
            .ToListAsync(cancellationToken);

    public Task<HostLocation?> GetLatestForHostAsync(Guid hostId, DateTimeOffset sinceUtc, CancellationToken cancellationToken) =>
        _context.HostLocations
            .AsNoTracking()
            .Where(l => l.HostId == hostId && l.CapturedUtc >= sinceUtc)
            .OrderByDescending(l => l.CapturedUtc)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoffUtc, CancellationToken cancellationToken) =>
        _context.HostLocations.Where(l => l.CapturedUtc < cutoffUtc).ExecuteDeleteAsync(cancellationToken);
}
