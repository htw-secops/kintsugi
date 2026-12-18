using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class FalconSettingsRepository : IFalconSettingsRepository
{
    private readonly ApplicationDbContext _context;

    public FalconSettingsRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public Task<FalconSettings?> GetAsync(CancellationToken cancellationToken) =>
        _context.FalconSettings.FirstOrDefaultAsync(cancellationToken);

    public async Task AddAsync(FalconSettings settings, CancellationToken cancellationToken) =>
        await _context.FalconSettings.AddAsync(settings, cancellationToken);
}
