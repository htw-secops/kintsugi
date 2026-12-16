using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface IHostUpdateHistoryRepository
{
    /// <summary>Everything one host last reported, newest first, tracked so a new report can replace it.</summary>
    Task<IReadOnlyList<HostUpdateHistoryEntry>> GetForHostAsync(Guid hostId, CancellationToken cancellationToken);

    Task AddAsync(HostUpdateHistoryEntry entry, CancellationToken cancellationToken);

    void Remove(HostUpdateHistoryEntry entry);
}
