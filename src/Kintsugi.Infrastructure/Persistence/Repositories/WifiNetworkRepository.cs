using Microsoft.EntityFrameworkCore;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Infrastructure.Persistence.Repositories;

public class WifiNetworkRepository : IWifiNetworkRepository
{
    private readonly ApplicationDbContext _context;

    public WifiNetworkRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlyList<WifiNetwork>> GetAllAsync(CancellationToken cancellationToken) =>
        await _context.WifiNetworks.OrderBy(n => n.Ssid).ToListAsync(cancellationToken);

    public Task<WifiNetwork?> GetAsync(Guid id, CancellationToken cancellationToken) =>
        _context.WifiNetworks.FirstOrDefaultAsync(n => n.Id == id, cancellationToken);

    public Task<WifiNetwork?> FindBySsidAsync(string ssid, CancellationToken cancellationToken) =>
        _context.WifiNetworks.FirstOrDefaultAsync(n => n.Ssid.ToLower() == ssid.ToLower(), cancellationToken);

    public async Task AddAsync(WifiNetwork network, CancellationToken cancellationToken) =>
        await _context.WifiNetworks.AddAsync(network, cancellationToken);

    public void Remove(WifiNetwork network) => _context.WifiNetworks.Remove(network);

    public async Task<IReadOnlyList<HostWifiState>> GetStatesAsync(CancellationToken cancellationToken) =>
        await _context.HostWifiStates.ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<HostWifiState>> GetStatesForHostAsync(Guid hostId, CancellationToken cancellationToken) =>
        await _context.HostWifiStates.Where(s => s.HostId == hostId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<HostWifiState>> GetStatesForNetworkAsync(Guid networkId, CancellationToken cancellationToken) =>
        await _context.HostWifiStates.Where(s => s.WifiNetworkId == networkId).ToListAsync(cancellationToken);

    public async Task AddStateAsync(HostWifiState state, CancellationToken cancellationToken) =>
        await _context.HostWifiStates.AddAsync(state, cancellationToken);

    public void RemoveStates(IEnumerable<HostWifiState> states) => _context.HostWifiStates.RemoveRange(states);
}
