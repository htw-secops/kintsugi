using MediatR;
using Kintsugi.Application.AssetRegister.Commands.PullAssetRegister;

namespace Kintsugi.WebApi.AssetRegister;

/// <summary>
/// Pulls the asset register once shortly after start-up and then hourly (IP-1011). Inert until an administrator saves
/// and enables it: the command returns at once when there is nothing to do. A failed pull keeps every record and is
/// reported on the settings page (<c>LastError</c>), never retried in a tight loop. Shaped like
/// <c>OutlookSignaturePullBackgroundService</c>.
/// </summary>
public class AssetRegisterPullBackgroundService : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<AssetRegisterPullBackgroundService> _logger;

    public AssetRegisterPullBackgroundService(IServiceScopeFactory scopeFactory, ILogger<AssetRegisterPullBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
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
                var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new PullAssetRegisterCommand(), stoppingToken);
                if (result is not null)
                {
                    // The handler's own wording: status codes and which check failed, never a token or a device's data.
                    _logger.LogInformation(
                        "Asset register pull: {Status}, {Count} records held{Error}",
                        result.Status, result.Count, result.Error is null ? string.Empty : $" ({result.Error})");
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The asset register pull failed");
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
