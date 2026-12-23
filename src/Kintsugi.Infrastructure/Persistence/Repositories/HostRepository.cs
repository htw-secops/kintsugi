using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class HostRepository : IHostRepository
{
    private readonly ApplicationDbContext _context;

    public HostRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task RecordOperatingSystemAsync(Guid hostId, DateTimeOffset? reportedAt, bool systemChanged,
        bool? iisWebServerInstalled, CancellationToken cancellationToken)
    {
        var receipt = await _context.SoftwareInventoryReceipts.FindAsync([hostId], cancellationToken);
        if (receipt == null)
        {
            receipt = new SoftwareInventoryReceipt(hostId);
            _context.SoftwareInventoryReceipts.Add(receipt);
        }
        receipt.RecordOperatingSystem(reportedAt, systemChanged, iisWebServerInstalled);
    }

    public Task<Host?> GetByIdAsync(Guid id, CancellationToken cancellationToken) =>
        _context.Hosts.FirstOrDefaultAsync(h => h.Id == id, cancellationToken);

    public Task<Host?> GetBySerialNumberAsync(string serialNumber, CancellationToken cancellationToken) =>
        _context.Hosts.FirstOrDefaultAsync(h => h.SerialNumber == serialNumber, cancellationToken);

    public Task<Host?> GetBySerialNumberIncludingRemovedAsync(string normalisedSerial, CancellationToken cancellationToken) =>
        _context.Hosts
            .Where(h => h.SerialNumber.Trim().ToUpper() == normalisedSerial)
            .OrderBy(h => h.DeletedAtUtc != null)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<Host?> GetByHostnameAsync(string hostname, CancellationToken cancellationToken) =>
        _context.Hosts.FirstOrDefaultAsync(h => h.Hostname == hostname, cancellationToken);

    public async Task<IReadOnlyList<Host>> GetAllAsync(CancellationToken cancellationToken) =>
        await _context.Hosts.AsNoTracking().Where(h => h.DeletedAtUtc == null).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Host>> GetAllIncludingRemovedAsync(CancellationToken cancellationToken) =>
        await _context.Hosts.AsNoTracking().ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Host>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        await _context.Hosts.Where(h => h.DeletedAtUtc == null && ids.Contains(h.Id)).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<Host>> GetBySerialNumbersAsync(IReadOnlyCollection<string> serialNumbers, CancellationToken cancellationToken)
    {
        var lowered = serialNumbers.Select(s => s.ToLowerInvariant()).ToList();
        return await _context.Hosts.Where(h => h.DeletedAtUtc == null && lowered.Contains(h.SerialNumber.Trim().ToLower())).ToListAsync(cancellationToken);
    }

    public async Task AddAsync(Host host, CancellationToken cancellationToken) =>
        await _context.Hosts.AddAsync(host, cancellationToken);

    public async Task DeleteAsync(Host host, CancellationToken cancellationToken)
    {
        // A CrowdStrike repair route holds the only record of the Falcon policy and group it made and of a PC it took CrowdStrike off, and its
        // foreign key restricts the delete. Refused while one is open (a removal, or the hostname merge that deletes the old holder); a
        // finished one is history and goes with the host.
        var routes = await _context.FalconRepairRoutes.Where(r => r.HostId == host.Id).ToListAsync(cancellationToken);
        if (routes.Any(r => r.IsOpen))
        {
            throw new Kintsugi.Application.Common.Exceptions.ConflictException("A CrowdStrike repair route is still open for this host, so it is not removed. Cancel the route and let it finish first.");
        }

        _context.FalconRepairRoutes.RemoveRange(routes);
        _context.Hosts.Remove(host);
    }
}
