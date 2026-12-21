using MediatR;
using Kintsugi.Application.Coverage;

namespace Kintsugi.WebApi.FalconDevices;

/// <summary>
/// Once an hour: the read of CrowdStrike's device list (see <see cref="RefreshFalconDevicesCommand"/>, IP-1320). Inert while
/// Settings > CrowdStrike is missing, off or not configured. Read-only against Falcon. A failed pull is logged as an error and
/// recorded on the settings; the held list stays. Shaped like <c>FalconTagBackgroundService</c>, starting five minutes after start.
/// </summary>
public class FalconDeviceBackgroundService : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<FalconDeviceBackgroundService> _logger;

    public FalconDeviceBackgroundService(IServiceScopeFactory scopeFactory, ILogger<FalconDeviceBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new RefreshFalconDevicesCommand(), stoppingToken);
                    if (result is { Ran: true, Succeeded: false })
                    {
                        _logger.LogError("Falcon device list: {Problem}", result.Problem);
                    }
                    else if (result.Ran)
                    {
                        _logger.LogInformation("Falcon device list read: {Devices} devices", result.Devices);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "The Falcon device list pull failed");
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
