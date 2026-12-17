using Kintsugi.Application.Vulnerabilities.Commands.DraftContainmentAdvice;
using MediatR;

namespace Kintsugi.WebApi.Vulnerabilities;

/// <summary>Every hour, drafts cited containment advice for known-exploited and Critical CVEs Kintsugi cannot fully patch
/// (<see cref="DraftContainmentAdviceCommand"/>), at most five a pass. Hourly because inventory, signatures and NVD
/// changes move the answer at about that rate; the first pass is five minutes after start so a deploy does not wait an
/// hour for drafts. It does nothing when no AI provider is configured.</summary>
public class ContainmentAdviceBackgroundService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(5);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ContainmentAdviceBackgroundService> _logger;

    public ContainmentAdviceBackgroundService(IServiceScopeFactory scopeFactory, ILogger<ContainmentAdviceBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = FirstDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // After the wait, not before it: a restart loop must not run a pass per restart.
                await Task.Delay(delay, stoppingToken);
                delay = Interval;

                using var scope = _scopeFactory.CreateScope();
                var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new DraftContainmentAdviceCommand(), stoppingToken);
                foreach (var warning in result.Warnings)
                {
                    _logger.LogWarning("Containment advice: {Warning}", warning);
                }

                if (result.Drafted > 0)
                {
                    _logger.LogInformation("Drafted containment advice for {Count} CVEs", result.Drafted);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                delay = Interval;
                _logger.LogError(ex, "Drafting containment advice failed");
            }
        }
    }
}
