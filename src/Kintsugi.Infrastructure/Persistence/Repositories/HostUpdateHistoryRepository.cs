using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class HostUpdateHistoryRepository : IHostUpdateHistoryRepository
{
    private readonly ApplicationDbContext _context;

    public HostUpdateHistoryRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<HostUpdateHistoryEntry>> GetForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
        await _context.HostUpdateHistory.Where(e => e.HostId == hostId).OrderByDescending(e => e.OccurredUtc).ToListAsync(cancellationToken);

    public async Task AddAsync(HostUpdateHistoryEntry entry, CancellationToken cancellationToken) =>
        await _context.HostUpdateHistory.AddAsync(entry, cancellationToken);

    public void Remove(HostUpdateHistoryEntry entry) => _context.HostUpdateHistory.Remove(entry);
}
