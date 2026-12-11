using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface IKevExposureRepository
{
    /// <summary>Every row, tracked, so a record run can update and remove them in place.</summary>
    Task<IReadOnlyList<HostKevExposure>> GetAllAsync(CancellationToken cancellationToken);

    /// <summary>Every row, untracked, for a read-only feed.</summary>
    Task<IReadOnlyList<HostKevExposure>> GetAllReadOnlyAsync(CancellationToken cancellationToken);

    Task AddAsync(HostKevExposure exposure, CancellationToken cancellationToken);
    void Remove(HostKevExposure exposure);
}
