using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class AssetRecordRepository : IAssetRecordRepository
{
    private readonly ApplicationDbContext _context;

    public AssetRecordRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<AssetRecord>> GetAllAsync(CancellationToken cancellationToken) =>
        await _context.AssetRecords.AsNoTracking().ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<AssetRecord>> GetAllForUpdateAsync(CancellationToken cancellationToken) =>
        await _context.AssetRecords.ToListAsync(cancellationToken);

    public Task<AssetRecord?> GetBySerialNumberAsync(string serialNumber, CancellationToken cancellationToken)
    {
        var serial = AssetRecord.NormalizeSerial(serialNumber);
        return _context.AssetRecords.AsNoTracking().FirstOrDefaultAsync(r => r.SerialNumber == serial, cancellationToken);
    }

    public Task<int> CountAsync(CancellationToken cancellationToken) => _context.AssetRecords.CountAsync(cancellationToken);

    public async Task AddAsync(AssetRecord record, CancellationToken cancellationToken) =>
        await _context.AssetRecords.AddAsync(record, cancellationToken);

    public void Remove(IEnumerable<AssetRecord> records) => _context.AssetRecords.RemoveRange(records);
}
