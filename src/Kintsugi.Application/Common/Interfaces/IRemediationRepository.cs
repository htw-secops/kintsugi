using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface IRemediationRepository
{
    Task<IReadOnlyList<RemediationTaskState>> GetAllAsync(CancellationToken cancellationToken);

    /// <summary>Tracked, so the caller can change it.</summary>
    Task<RemediationTaskState?> GetByKeyAsync(string key, CancellationToken cancellationToken);

    Task AddAsync(RemediationTaskState state, CancellationToken cancellationToken);

    void Remove(RemediationTaskState state);

    /// <summary>The last check's record, tracked so the next check can replace it. Null before the first check.</summary>
    Task<RemediationCheck?> GetCheckAsync(CancellationToken cancellationToken);

    Task AddCheckAsync(RemediationCheck check, CancellationToken cancellationToken);
}
