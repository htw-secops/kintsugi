using MediatR;
using Kintsugi.Application.FalconTagging;

namespace Kintsugi.WebApi.FalconTagging;

/// <summary>
/// Once an hour: the Falcon tagging run (see <see cref="RunFalconTaggingCommand"/>). Inert while the policy is off. Every
/// tag change is logged here, and a safety-limit stop or a failed Falcon call is logged as an error: that is the alert.
/// </summary>
public class FalconTagBackgroundService : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<FalconTagBackgroundService> _logger;

    public FalconTagBackgroundService(IServiceScopeFactory scopeFactory, ILogger<FalconTagBackgroundService> logger)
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
                    var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new RunFalconTaggingCommand(), stoppingToken);
                    foreach (var change in result.Changes)
                    {
                        _logger.LogInformation(
                            "Falcon tag {Tag} {Action} for host {Hostname} (host {HostId}, device {DeviceId}): {Reason}",
                            FalconTag.Name, change.Added ? "added" : "removed", change.Hostname, change.HostId, change.DeviceId, change.Reason);
                    }

                    if (result.Problem is not null)
                    {
                        _logger.LogError("Falcon tagging: {Problem}", result.Problem);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "The Falcon tagging run failed");
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
