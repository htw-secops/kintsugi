using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Remediation.Commands;
using MediatR;

namespace Kintsugi.WebApi.UpgradePathScanning;

/// <summary>Runs the remediation check (<see cref="RunRemediationCheckCommand"/>) every three hours: it reads the
/// approval repository, then closes the tasks whose problem has gone. The first run waits until three hours after the
/// last check (two minutes at the least), so a restart neither skips a check nor runs two close together.</summary>
public class RemediationCheckBackgroundService : BackgroundService
{
    private static readonly TimeSpan Soonest = TimeSpan.FromMinutes(2);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<RemediationCheckBackgroundService> _logger;

    public RemediationCheckBackgroundService(IServiceScopeFactory scopeFactory, ILogger<RemediationCheckBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = Soonest;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var last = (await scope.ServiceProvider.GetRequiredService<IRemediationRepository>().GetCheckAsync(stoppingToken))?.CheckedUtc;
            if (last is { } at)
            {
                delay = TimeSpan.FromTicks(Math.Max(Soonest.Ticks, (at + RemediationCheckSchedule.Interval - DateTimeOffset.UtcNow).Ticks));
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Reading the last remediation check failed");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, stoppingToken);
                delay = RemediationCheckSchedule.Interval;

                using var scope = _scopeFactory.CreateScope();
                var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new RunRemediationCheckCommand(), stoppingToken);
                _logger.LogInformation("Remediation check: {Closed} tasks closed because the problem is gone", result.Closed);
                if (result.ImportNote is not null)
                {
                    _logger.LogDebug("Approval repository not read: {Reason}", result.ImportNote);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The remediation check failed");
                delay = RemediationCheckSchedule.Interval;
            }
        }
    }
}
