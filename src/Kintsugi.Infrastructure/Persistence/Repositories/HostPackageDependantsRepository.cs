using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class HostPackageDependantsRepository : IHostPackageDependantsRepository
{
    private readonly ApplicationDbContext _context;

    public HostPackageDependantsRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task ReplaceForHostAsync(
        Guid hostId, IReadOnlyDictionary<string, IReadOnlyList<string>> dependants, DateTimeOffset reportedAtUtc,
        CancellationToken cancellationToken)
    {
        var existing = await _context.HostPackageDependants.Where(d => d.HostId == hostId).ToListAsync(cancellationToken);
        _context.HostPackageDependants.RemoveRange(existing);
        // Removed and re-added rather than updated in place: the report is the whole truth for this host, and an
        // unchanged answer costing one delete and one insert is nothing beside the package report it arrives with.
        await _context.HostPackageDependants.AddRangeAsync(
            dependants.Select(d => HostPackageDependants.Create(hostId, d.Key, d.Value, reportedAtUtc)), cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
        (await _context.HostPackageDependants.AsNoTracking().Where(d => d.HostId == hostId).ToListAsync(cancellationToken))
            .ToDictionary(d => d.SourcePackage, d => (IReadOnlyList<string>)d.Dependants, StringComparer.OrdinalIgnoreCase);
}
