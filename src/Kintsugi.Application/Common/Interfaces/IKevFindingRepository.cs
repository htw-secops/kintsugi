using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface IKevFindingRepository
{
    /// <summary>Every row, tracked, so a sync can update and remove them in place.</summary>
    Task<IReadOnlyList<HostKevFinding>> GetAllAsync(CancellationToken cancellationToken);

    /// <summary>Every row, untracked, for a read-only feed.</summary>
    Task<IReadOnlyList<HostKevFinding>> GetAllReadOnlyAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<HostKevFinding>> GetForHostAsync(Guid hostId, CancellationToken cancellationToken);

    /// <summary>The KBs of findings counted against a device (state Open), upper case, sorted.</summary>
    Task<IReadOnlyList<string>> GetOpenKbsAsync(CancellationToken cancellationToken);

    Task AddAsync(HostKevFinding finding, CancellationToken cancellationToken);
    void Remove(HostKevFinding finding);
}

/// <summary>The one <see cref="Kintsugi.Domain.Entities.FalconSettings"/> row, if an administrator has saved it.</summary>
public interface IFalconSettingsRepository
{
    Task<FalconSettings?> GetAsync(CancellationToken cancellationToken);
    Task AddAsync(FalconSettings settings, CancellationToken cancellationToken);
}
