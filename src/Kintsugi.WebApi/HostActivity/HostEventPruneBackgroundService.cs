using Kintsugi.Application.HostActivity;

namespace Kintsugi.WebApi.HostActivity;

/// <summary>Once a day, deletes host activity older than the configured retention, collected logs past 30 days, and
/// BitLocker recovery keys past <c>BitLockerKeyPruner.RetentionMonths</c>.</summary>
public class HostEventPruneBackgroundService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<HostEventPruneBackgroundService> _logger;

    public HostEventPruneBackgroundService(IServiceScopeFactory scopeFactory, ILogger<HostEventPruneBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A short wait first so a restart loop does not run it on every start, then daily.
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var pruner = scope.ServiceProvider.GetRequiredService<HostEventPruner>();
                var removed = await pruner.PruneAsync(DateTimeOffset.UtcNow, stoppingToken);
                if (removed > 0)
                {
                    _logger.LogInformation("Removed {Count} host activity events past their retention", removed);
                }

                // Device-location readings past their retention (IP-1218): the same daily loop, not a second hosted service.
                var locations = scope.ServiceProvider.GetRequiredService<Kintsugi.Application.Location.HostLocationPruner>();
                var removedLocations = await locations.PruneAsync(DateTimeOffset.UtcNow, stoppingToken);
                if (removedLocations > 0)
                {
                    _logger.LogInformation("Removed {Count} device location readings past their retention", removedLocations);
                }

                var logs = scope.ServiceProvider.GetRequiredService<Kintsugi.Application.LogCollections.LogCollectionPruner>();
                var removedLogs = await logs.PruneAsync(DateTimeOffset.UtcNow, stoppingToken);
                if (removedLogs > 0)
                {
                    _logger.LogInformation("Removed {Count} collected device logs past their 30 days", removedLogs);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Host activity cleanup failed");
            }

            // Superseded BitLocker keys and removed hosts' keys, 12 months on (IP-1158). Their reveals are kept. A try of its
            // own, in its own scope, so a failed event or log prune does not skip the key prune that day, nor the other way.
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var keys = scope.ServiceProvider.GetRequiredService<Kintsugi.Application.BitLockerKeys.BitLockerKeyPruner>();
                var removedKeys = await keys.PruneAsync(DateTimeOffset.UtcNow, stoppingToken);
                if (removedKeys > 0)
                {
                    _logger.LogInformation("Removed {Count} BitLocker recovery keys past their 12 months", removedKeys);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "BitLocker recovery key cleanup failed");
            }

            // A removed host's escrowed local administrator passwords, 12 months on (IP-1272). Their reveals are kept. A try of
            // its own for the same reason as the keys'.
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var passwords = scope.ServiceProvider.GetRequiredService<Kintsugi.Application.Laps.LocalAdminPasswordPruner>();
                var removedPasswords = await passwords.PruneAsync(DateTimeOffset.UtcNow, stoppingToken);
                if (removedPasswords > 0)
                {
                    _logger.LogInformation("Removed {Count} escrowed local administrator passwords past their 12 months", removedPasswords);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Local administrator password cleanup failed");
            }

            try
            {
                await Task.Delay(Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
