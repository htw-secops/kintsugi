using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class KevExposureRepository : IKevExposureRepository
{
    private readonly ApplicationDbContext _context;

    public KevExposureRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<HostKevExposure>> GetAllAsync(CancellationToken cancellationToken) =>
        await _context.HostKevExposures.ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<HostKevExposure>> GetAllReadOnlyAsync(CancellationToken cancellationToken) =>
        await _context.HostKevExposures.AsNoTracking().ToListAsync(cancellationToken);

    public async Task AddAsync(HostKevExposure exposure, CancellationToken cancellationToken) =>
        await _context.HostKevExposures.AddAsync(exposure, cancellationToken);

    public void Remove(HostKevExposure exposure) => _context.HostKevExposures.Remove(exposure);
}
