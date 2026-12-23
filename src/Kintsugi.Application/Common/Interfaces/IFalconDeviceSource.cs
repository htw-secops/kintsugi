using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

/// <summary>
/// CrowdStrike's own list of devices (IP-1320), implemented by <c>FalconDeviceSource</c>. Read-only. A short read throws
/// <see cref="Exceptions.ExternalServiceException"/> rather than returning a partial list, because a partial list would
/// look like devices that CrowdStrike does not have. The message never carries the token.
/// </summary>
public interface IFalconDeviceSource
{
    Task<IReadOnlyList<FalconDeviceInfo>> ListAsync(CancellationToken cancellationToken);
}

/// <summary>One device as CrowdStrike answers it, fields already read from its names (see <see cref="FalconDevice"/>).</summary>
public sealed record FalconDeviceInfo(
    string DeviceId, string? Hostname, string? Serial, string? Platform, string? ProductType, DateTimeOffset? FirstSeenUtc,
    DateTimeOffset? LastSeenUtc, string? Containment, bool ReducedFunctionality, string? AgentVersion);

/// <summary>The held snapshot of CrowdStrike's devices (<c>falcon_devices</c>).</summary>
public interface IFalconDeviceRepository
{
    Task<IReadOnlyList<FalconDevice>> GetAllAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<FalconDevice>> GetAllForUpdateAsync(CancellationToken cancellationToken);
    Task AddAsync(FalconDevice device, CancellationToken cancellationToken);
    void Remove(IEnumerable<FalconDevice> devices);
}

/// <summary>The held snapshot of Snipe-IT's assets (<c>snipe_it_assets</c>).</summary>
public interface ISnipeItAssetSnapshotRepository
{
    Task<IReadOnlyList<SnipeItAssetSnapshot>> GetAllAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<SnipeItAssetSnapshot>> GetAllForUpdateAsync(CancellationToken cancellationToken);
    Task AddAsync(SnipeItAssetSnapshot asset, CancellationToken cancellationToken);
    void Remove(IEnumerable<SnipeItAssetSnapshot> assets);
}
