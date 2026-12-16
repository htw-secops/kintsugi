using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class LocationSettingsRepository : ILocationSettingsRepository
{
    private readonly ApplicationDbContext _context;

    public LocationSettingsRepository(ApplicationDbContext context) => _context = context;

    public Task<LocationSettings?> GetAsync(CancellationToken cancellationToken) =>
        _context.LocationSettings.FirstOrDefaultAsync(cancellationToken);

    public async Task AddAsync(LocationSettings settings, CancellationToken cancellationToken) =>
        await _context.LocationSettings.AddAsync(settings, cancellationToken);
}
