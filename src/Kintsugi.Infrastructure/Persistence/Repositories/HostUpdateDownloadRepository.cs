using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class HostUpdateDownloadRepository : IHostUpdateDownloadRepository
{
    private readonly ApplicationDbContext _context;

    public HostUpdateDownloadRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<HostUpdateDownload>> GetForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
        await _context.HostUpdateDownloads.Where(d => d.HostId == hostId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<HostUpdateDownload>> GetBlockedAsync(CancellationToken cancellationToken) =>
        await _context.HostUpdateDownloads.AsNoTracking().Where(d => d.State == UpdateDownloadState.Blocked).ToListAsync(cancellationToken);

    public async Task AddAsync(HostUpdateDownload download, CancellationToken cancellationToken) =>
        await _context.HostUpdateDownloads.AddAsync(download, cancellationToken);

    public void Remove(HostUpdateDownload download) => _context.HostUpdateDownloads.Remove(download);
}
