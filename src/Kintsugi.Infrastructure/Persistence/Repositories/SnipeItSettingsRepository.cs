using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class SnipeItSettingsRepository : ISnipeItSettingsRepository
{
    private readonly ApplicationDbContext _context;

    public SnipeItSettingsRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public Task<SnipeItSettings?> GetAsync(CancellationToken cancellationToken) =>
        _context.SnipeItSettings.FirstOrDefaultAsync(cancellationToken);

    public async Task AddAsync(SnipeItSettings settings, CancellationToken cancellationToken) =>
        await _context.SnipeItSettings.AddAsync(settings, cancellationToken);
}
