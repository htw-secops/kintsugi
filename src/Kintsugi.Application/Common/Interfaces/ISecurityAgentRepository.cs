using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface ISecurityAgentRepository
{
    /// <summary>What one host last reported, tracked so a report can update it in place.</summary>
    Task<IReadOnlyList<HostSecurityAgent>> GetForHostAsync(Guid hostId, CancellationToken cancellationToken);

    Task<IReadOnlyList<HostSecurityAgentDeviceId>> GetDeviceIdsForHostAsync(Guid hostId, CancellationToken cancellationToken);

    Task<IReadOnlyList<HostSecurityAgentDeviceId>> GetAllDeviceIdsAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<HostSecurityAgent>> GetAllAsync(CancellationToken cancellationToken);

    /// <summary>The (host, provider) pairs that have reported more than one device id.</summary>
    Task<IReadOnlyList<(Guid HostId, string Provider)>> GetChangedDeviceIdsAsync(CancellationToken cancellationToken);

    Task AddAsync(HostSecurityAgent agent, CancellationToken cancellationToken);
    Task AddDeviceIdAsync(HostSecurityAgentDeviceId deviceId, CancellationToken cancellationToken);
    void Remove(HostSecurityAgent agent);
}
