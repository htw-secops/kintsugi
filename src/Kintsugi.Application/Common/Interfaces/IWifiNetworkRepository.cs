using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

/// <summary>Wi-Fi networks and what each agent last reported about them.</summary>
public interface IWifiNetworkRepository
{
    Task<IReadOnlyList<WifiNetwork>> GetAllAsync(CancellationToken cancellationToken);

    Task<WifiNetwork?> GetAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>The network with this SSID, ignoring case: a Windows profile is named by its SSID, and those names ignore case.</summary>
    Task<WifiNetwork?> FindBySsidAsync(string ssid, CancellationToken cancellationToken);

    Task AddAsync(WifiNetwork network, CancellationToken cancellationToken);

    void Remove(WifiNetwork network);

    Task<IReadOnlyList<HostWifiState>> GetStatesAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<HostWifiState>> GetStatesForHostAsync(Guid hostId, CancellationToken cancellationToken);

    Task<IReadOnlyList<HostWifiState>> GetStatesForNetworkAsync(Guid networkId, CancellationToken cancellationToken);

    Task AddStateAsync(HostWifiState state, CancellationToken cancellationToken);

    void RemoveStates(IEnumerable<HostWifiState> states);
}
