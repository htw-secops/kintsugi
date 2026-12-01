using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class WarrantySettingsRepository : IWarrantySettingsRepository
{
    private readonly ApplicationDbContext _context;

    public WarrantySettingsRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public Task<WarrantySettings?> GetAsync(CancellationToken cancellationToken) =>
        _context.WarrantySettings.FirstOrDefaultAsync(cancellationToken);

    public async Task AddAsync(WarrantySettings settings, CancellationToken cancellationToken) =>
        await _context.WarrantySettings.AddAsync(settings, cancellationToken);
}
