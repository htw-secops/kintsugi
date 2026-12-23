using Kintsugi.Application.Hosts.Commands.ChaseBehindWindowsHosts;
using MediatR;

namespace Kintsugi.WebApi.Hosts;

/// <summary>Every fifteen minutes, raises Patch now for each Windows PC that is behind the patch baseline and checking in, and
/// asks for the repair install of one that Windows Update offers nothing to (<see cref="ChaseBehindWindowsHostsCommand"/>).
/// Fifteen minutes so a PC switched on after weeks away is chased soon after its first check-in; a run lives a day, so most
/// passes find nothing to do.</summary>
public class BehindHostChaseBackgroundService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan FirstRunDelay = TimeSpan.FromMinutes(3);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<BehindHostChaseBackgroundService> _logger;

    public BehindHostChaseBackgroundService(IServiceScopeFactory scopeFactory, ILogger<BehindHostChaseBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = FirstRunDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // After the wait, not before it: a restart loop must not raise a pass per restart.
                await Task.Delay(delay, stoppingToken);
                delay = Interval;

                using var scope = _scopeFactory.CreateScope();
                var raised = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new ChaseBehindWindowsHostsCommand(), stoppingToken);
                if (raised > 0)
                {
                    _logger.LogInformation("Chased {Count} Windows PCs that are behind on updates", raised);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Chasing Windows PCs that are behind on updates failed");
            }
        }
    }
}
