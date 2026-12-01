using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class AssetRegisterSettingsRepository : IAssetRegisterSettingsRepository
{
    private readonly ApplicationDbContext _context;

    public AssetRegisterSettingsRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public Task<AssetRegisterSettings?> GetAsync(CancellationToken cancellationToken) =>
        _context.AssetRegisterSettings.FirstOrDefaultAsync(cancellationToken);

    public async Task AddAsync(AssetRegisterSettings settings, CancellationToken cancellationToken) =>
        await _context.AssetRegisterSettings.AddAsync(settings, cancellationToken);
}
