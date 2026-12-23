using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface IHostUpdateDownloadRepository
{
    /// <summary>Everything one host last reported, tracked so the report can update it in place.</summary>
    Task<IReadOnlyList<HostUpdateDownload>> GetForHostAsync(Guid hostId, CancellationToken cancellationToken);

    /// <summary>Every row the agents say they did not try (<c>BLOCKED</c>), for every host, read-only: the Autonomy page's causes.</summary>
    Task<IReadOnlyList<HostUpdateDownload>> GetBlockedAsync(CancellationToken cancellationToken);

    Task AddAsync(HostUpdateDownload download, CancellationToken cancellationToken);

    void Remove(HostUpdateDownload download);
}
