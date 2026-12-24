using MediatR;
using Kintsugi.Application.FalconRepair;

namespace Kintsugi.WebApi.FalconRepair;

/// <summary>
/// Every two minutes: moves each open CrowdStrike repair route one step (<see cref="AdvanceFalconRepairRoutesCommand"/>). Inert, and
/// calls nothing, while no route is open, which is always unless an administrator clicked. Every change is logged here as well as on
/// the host's timeline.
/// </summary>
public class FalconRepairRouteBackgroundService : BackgroundService
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(2);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<FalconRepairRouteBackgroundService> _logger;

    public FalconRepairRouteBackgroundService(IServiceScopeFactory scopeFactory, ILogger<FalconRepairRouteBackgroundService> logger)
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
                    var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new AdvanceFalconRepairRoutesCommand(), stoppingToken);
                    foreach (var note in result.Notes)
                    {
                        _logger.LogInformation("{Note}", note);
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "The CrowdStrike repair route run failed");
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
