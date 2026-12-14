using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities.Commands.RunVulnerabilityAssessment;
using MediatR;

namespace Kintsugi.WebApi.Vulnerabilities;

/// <summary>
/// Every hour, refreshes CISA's exploited-CVE catalogue and asks NVD again about the products a newly listed CVE
/// names (<see cref="RunVulnerabilityAssessmentCommand.KevCheckOnly"/>). The full assessment runs on its own
/// interval, so a CVE CISA lists at 9am reached Kintsugi up to a day later; now it is about an hour.
/// </summary>
/// <remarks>
/// It skips a pass while the full run is going, because that run refreshes the same catalogue and two writers
/// adding the same CVE would trip the unique index on its id. It never touches the coordinator's clock, so it
/// cannot postpone the daily run.
/// </remarks>
public class KevCheckBackgroundService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly IVulnerabilityRunCoordinator _coordinator;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<KevCheckBackgroundService> _logger;

    public KevCheckBackgroundService(
        IVulnerabilityRunCoordinator coordinator, IServiceScopeFactory scopeFactory, ILogger<KevCheckBackgroundService> logger)
    {
        _coordinator = coordinator;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // After the wait, not before it: a restart loop must not raise a pass per restart.
                await Task.Delay(Interval, stoppingToken);

                if (_coordinator.GetStatus().Running)
                {
                    continue;
                }

                using var scope = _scopeFactory.CreateScope();
                var result = await scope.ServiceProvider.GetRequiredService<ISender>()
                    .Send(new RunVulnerabilityAssessmentCommand(KevCheckOnly: true), stoppingToken);

                if (result.Attempted && result.AssessmentsCompleted > 0)
                {
                    _logger.LogInformation("The hourly KEV check assessed {Count} products named by newly listed CVEs", result.AssessmentsCompleted);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The hourly KEV check failed");
            }
        }
    }
}
