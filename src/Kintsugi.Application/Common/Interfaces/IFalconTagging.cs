using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

/// <summary>Adds or removes the one Kintsugi tag on devices in CrowdStrike Falcon. It can do nothing else to a host.</summary>
public interface IFalconHostTagger
{
    /// <summary>Idempotent: adding a tag a device has, or removing one it lacks, is not an error. Throws
    /// <c>ExternalServiceException</c> when Falcon refuses or cannot be reached at all, so the caller keeps its records and retries.
    /// Returns the device ids Falcon reported an error for, so one device it no longer knows does not hold back the others.</summary>
    Task<IReadOnlySet<string>> SetTagAsync(IReadOnlyCollection<string> deviceIds, bool add, CancellationToken cancellationToken);
}

public interface IFalconTagRepository
{
    Task<FalconTagPolicy?> GetPolicyAsync(CancellationToken cancellationToken);
    Task AddPolicyAsync(FalconTagPolicy policy, CancellationToken cancellationToken);
    Task<IReadOnlyList<HostFalconTag>> GetAllAsync(CancellationToken cancellationToken);
    Task AddAsync(HostFalconTag row, CancellationToken cancellationToken);
    void Remove(HostFalconTag row);
}
