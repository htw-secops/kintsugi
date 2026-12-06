using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

/// <summary>The asset register's records, one per serial number (<see cref="AssetRecord"/>).</summary>
public interface IAssetRecordRepository
{
    /// <summary>Every record, read-only (the Hosts list, the CSV import).</summary>
    Task<IReadOnlyList<AssetRecord>> GetAllAsync(CancellationToken cancellationToken);

    /// <summary>Every record, tracked, for the pull to update in place.</summary>
    Task<IReadOnlyList<AssetRecord>> GetAllForUpdateAsync(CancellationToken cancellationToken);

    /// <summary>The record for one serial number (compared upper-cased and trimmed), or null.</summary>
    Task<AssetRecord?> GetBySerialNumberAsync(string serialNumber, CancellationToken cancellationToken);

    Task<int> CountAsync(CancellationToken cancellationToken);

    Task AddAsync(AssetRecord record, CancellationToken cancellationToken);

    void Remove(IEnumerable<AssetRecord> records);
}
