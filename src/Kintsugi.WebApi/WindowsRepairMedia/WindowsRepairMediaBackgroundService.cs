using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.WebApi.WindowsRepairMedia;

/// <summary>
/// Downloads the Windows repair ISO an administrator asked for (<see cref="IWindowsRepairMedia.ProcessQueuedAsync"/>).
/// Looks every 15 seconds, which costs one small file read, so a request starts almost at once without the controller
/// holding a download that can take an hour. A download left part-way by a restart is taken up again on the first look.
/// </summary>
public class WindowsRepairMediaBackgroundService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<WindowsRepairMediaBackgroundService> _logger;

    public WindowsRepairMediaBackgroundService(IServiceScopeFactory scopeFactory, ILogger<WindowsRepairMediaBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IWindowsRepairMedia>().ProcessQueuedAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // The mirror records a failed download on its job; this is anything it could not record.
                _logger.LogError(ex, "Processing the Windows repair media download failed");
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
