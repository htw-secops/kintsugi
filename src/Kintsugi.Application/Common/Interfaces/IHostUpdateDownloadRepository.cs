using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface IHostUpdateDownloadRepository
{
    /// <summary>Everything one host last reported, tracked so the report can update it in place.</summary>
    Task<IReadOnlyList<HostUpdateDownload>> GetForHostAsync(Guid hostId, CancellationToken cancellationToken);

    Task AddAsync(HostUpdateDownload download, CancellationToken cancellationToken);

    void Remove(HostUpdateDownload download);
}
