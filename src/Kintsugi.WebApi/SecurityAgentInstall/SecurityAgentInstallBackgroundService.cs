using MediatR;
using Kintsugi.Application.SecurityAgentInstall;

namespace Kintsugi.WebApi.SecurityAgentInstall;

/// <summary>
/// Once a minute: fetch the installers the install queue is waiting for (each once, hash-checked) and settle the jobs that
/// were installed or never reported back. Inert when there is nothing to do, and it never touches a device.
/// </summary>
/// <remarks>A refused installer (hash mismatch) is logged as an error: that is the alert, and the jobs that wanted it are
/// flagged for IT. Nothing here logs a customer id; the provider never puts one in a message.</remarks>
public class SecurityAgentInstallBackgroundService : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SecurityAgentInstallBackgroundService> _logger;

    public SecurityAgentInstallBackgroundService(IServiceScopeFactory scopeFactory, ILogger<SecurityAgentInstallBackgroundService> logger)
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
                    var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new RunSecurityAgentInstallMaintenanceCommand(), stoppingToken);
                    foreach (var problem in result.Problems)
                    {
                        _logger.LogError("Security agent install: {Problem}", problem);
                    }

                    if (result.Cached + result.Rejected + result.Verified + result.TimedOut > 0)
                    {
                        _logger.LogInformation(
                            "Security agent install: {Cached} installers cached, {Rejected} refused, {Verified} installs verified, {TimedOut} timed out",
                            result.Cached, result.Rejected, result.Verified, result.TimedOut);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "The security agent install run failed");
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
