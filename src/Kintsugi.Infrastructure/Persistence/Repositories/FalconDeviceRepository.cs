using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class FalconDeviceRepository : IFalconDeviceRepository
{
    private readonly ApplicationDbContext _context;

    public FalconDeviceRepository(ApplicationDbContext context) => _context = context;

    public async Task<IReadOnlyList<FalconDevice>> GetAllAsync(CancellationToken cancellationToken) =>
        await _context.FalconDevices.AsNoTracking().ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<FalconDevice>> GetAllForUpdateAsync(CancellationToken cancellationToken) =>
        await _context.FalconDevices.ToListAsync(cancellationToken);

    public async Task AddAsync(FalconDevice device, CancellationToken cancellationToken) =>
        await _context.FalconDevices.AddAsync(device, cancellationToken);

    public void Remove(IEnumerable<FalconDevice> devices) => _context.FalconDevices.RemoveRange(devices);
}

public class SnipeItAssetSnapshotRepository : ISnipeItAssetSnapshotRepository
{
    private readonly ApplicationDbContext _context;

    public SnipeItAssetSnapshotRepository(ApplicationDbContext context) => _context = context;

    public async Task<IReadOnlyList<SnipeItAssetSnapshot>> GetAllAsync(CancellationToken cancellationToken) =>
        await _context.SnipeItAssets.AsNoTracking().ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<SnipeItAssetSnapshot>> GetAllForUpdateAsync(CancellationToken cancellationToken) =>
        await _context.SnipeItAssets.ToListAsync(cancellationToken);

    public async Task AddAsync(SnipeItAssetSnapshot asset, CancellationToken cancellationToken) =>
        await _context.SnipeItAssets.AddAsync(asset, cancellationToken);

    public void Remove(IEnumerable<SnipeItAssetSnapshot> assets) => _context.SnipeItAssets.RemoveRange(assets);
}
