using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

/// <summary>The one <see cref="Kintsugi.Domain.Entities.FalconSettings"/> row, if an administrator has saved it.</summary>
public interface IFalconSettingsRepository
{
    Task<FalconSettings?> GetAsync(CancellationToken cancellationToken);
    Task AddAsync(FalconSettings settings, CancellationToken cancellationToken);
}
