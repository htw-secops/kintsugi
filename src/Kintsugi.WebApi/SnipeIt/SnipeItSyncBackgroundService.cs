using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.SnipeIt.Commands.SyncSnipeItAssets;

namespace Kintsugi.WebApi.SnipeIt;

/// <summary>
/// Runs the Snipe-IT PC asset sync hourly while it is switched on, and at once when "Sync now" signals the coordinator.
/// <c>VantaSyncBackgroundService</c>'s loop with a fixed hour: the wait is capped at five minutes so switching the sync
/// on takes effect without a restart, and the first run of a process waits a minute so a deploy's migration is done.
/// </summary>
public class SnipeItSyncBackgroundService : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(1);

    private readonly SnipeItSyncCoordinator _coordinator;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SnipeItSyncBackgroundService> _logger;

    public SnipeItSyncBackgroundService(
        SnipeItSyncCoordinator coordinator, IServiceScopeFactory scopeFactory, ILogger<SnipeItSyncBackgroundService> logger)
    {
        _coordinator = coordinator;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var startedUtc = DateTimeOffset.UtcNow;

        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan wait;
            try
            {
                wait = await NextWaitAsync(startedUtc, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not read the Snipe-IT settings; retrying shortly");
                wait = MaxWait;
            }

            bool signalled;
            try
            {
                signalled = await _coordinator.WaitForSignalAsync(wait, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!signalled && (wait > TimeSpan.Zero || !_coordinator.TryStartScheduledRun()))
            {
                continue;
            }

            try
            {
                using var scope = _scopeFactory.CreateScope();
                var report = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new SyncSnipeItAssetsCommand(), stoppingToken);
                if (!report.Succeeded)
                {
                    _logger.LogWarning("Snipe-IT sync did not complete: {Error}", report.Error);
                }

                _coordinator.Complete(report.Error ?? (report.DryRun ? "Dry run finished." : "Sync finished."));
            }
            catch (OperationCanceledException)
            {
                _coordinator.Complete("The sync was cancelled because the server is shutting down.");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Snipe-IT sync failed unexpectedly");
                _coordinator.Complete("The sync failed unexpectedly; see the server log.");
            }
        }
    }

    private async Task<TimeSpan> NextWaitAsync(DateTimeOffset processStartedUtc, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        var settings = await scope.ServiceProvider.GetRequiredService<ISnipeItSettingsRepository>().GetAsync(cancellationToken);
        if (settings is not { Enabled: true, IsConnected: true })
        {
            return MaxWait;
        }

        var last = _coordinator.LastCompletedUtc;
        var due = last is null ? processStartedUtc + StartupDelay : last.Value + Interval;
        var remaining = due - DateTimeOffset.UtcNow;
        return remaining <= TimeSpan.Zero ? TimeSpan.Zero : (remaining < MaxWait ? remaining : MaxWait);
    }
}
