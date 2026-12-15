using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Location;

/// <summary>Deletes location readings captured before the configured retention. Called from the daily loop in
/// <c>HostEventPruneBackgroundService</c>.</summary>
public class HostLocationPruner
{
    private readonly IHostLocationRepository _readings;
    private readonly ILocationSettingsRepository _settings;

    public HostLocationPruner(IHostLocationRepository readings, ILocationSettingsRepository settings)
    {
        _readings = readings;
        _settings = settings;
    }

    public async Task<int> PruneAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var days = (await _settings.GetAsync(cancellationToken))?.RetentionDays ?? LocationSettings.DefaultRetentionDays;
        return await _readings.DeleteOlderThanAsync(now.AddDays(-days), cancellationToken);
    }
}
