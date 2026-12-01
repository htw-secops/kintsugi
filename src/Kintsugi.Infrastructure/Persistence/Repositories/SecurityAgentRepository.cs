using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class SecurityAgentRepository : ISecurityAgentRepository
{
    private readonly ApplicationDbContext _context;

    public SecurityAgentRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<HostSecurityAgent>> GetForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
        await _context.HostSecurityAgents.Where(a => a.HostId == hostId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<HostSecurityAgentDeviceId>> GetDeviceIdsForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
        await _context.HostSecurityAgentDeviceIds.Where(a => a.HostId == hostId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<HostSecurityAgentDeviceId>> GetAllDeviceIdsAsync(CancellationToken cancellationToken) =>
        await _context.HostSecurityAgentDeviceIds.AsNoTracking().ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<HostSecurityAgent>> GetAllAsync(CancellationToken cancellationToken) =>
        await _context.HostSecurityAgents.AsNoTracking().ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<(Guid HostId, string Provider)>> GetChangedDeviceIdsAsync(CancellationToken cancellationToken) =>
        (await _context.HostSecurityAgentDeviceIds.AsNoTracking()
            .GroupBy(d => new { d.HostId, d.Provider })
            .Where(g => g.Count() > 1)
            .Select(g => new { g.Key.HostId, g.Key.Provider })
            .ToListAsync(cancellationToken))
        .Select(g => (g.HostId, g.Provider)).ToList();

    public async Task AddAsync(HostSecurityAgent agent, CancellationToken cancellationToken) =>
        await _context.HostSecurityAgents.AddAsync(agent, cancellationToken);

    public async Task AddDeviceIdAsync(HostSecurityAgentDeviceId deviceId, CancellationToken cancellationToken) =>
        await _context.HostSecurityAgentDeviceIds.AddAsync(deviceId, cancellationToken);

    public void Remove(HostSecurityAgent agent) => _context.HostSecurityAgents.Remove(agent);
}
