using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

/// <summary>The one <see cref="AssetRegisterSettings"/> row, if an administrator has saved it.</summary>
public interface IAssetRegisterSettingsRepository
{
    Task<AssetRegisterSettings?> GetAsync(CancellationToken cancellationToken);

    Task AddAsync(AssetRegisterSettings settings, CancellationToken cancellationToken);
}
