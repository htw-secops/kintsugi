using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Common.Interfaces;

public interface ILocationSettingsRepository
{
    /// <summary>The saved fleet setting, or null when none has been saved (<see cref="LocationSettings.Defaults"/> applies).</summary>
    Task<LocationSettings?> GetAsync(CancellationToken cancellationToken);

    Task AddAsync(LocationSettings settings, CancellationToken cancellationToken);
}
