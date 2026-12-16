using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Application.Vulnerabilities.Commands.RunVulnerabilityAssessment;
using MediatR;

namespace Kintsugi.WebApi.Vulnerabilities;

/// <summary>
/// Every hour, refreshes CISA's exploited-CVE catalogue and asks NVD again about the products a newly listed CVE
/// names (<see cref="RunVulnerabilityAssessmentCommand.KevCheckOnly"/>). The full assessment runs on its own
/// interval, so a CVE CISA lists at 9am reached Kintsugi up to a day later; now it is about an hour.
/// </summary>
/// <remarks>
/// It holds the coordinator's KEV slot while it works, so a full run (daily or "Assess now") cannot start in the
/// middle of it and a pass skips while a full run is going: both refresh the same catalogue, and two writers adding
/// the same CVE would trip the unique index on its id. It does not complete a run on the coordinator, so it never
/// moves the daily run's clock or the settings screen's status. An administrator's Cancel does not reach it; it is
/// bounded to the pairs a new listing named.
/// </remarks>
public class KevCheckBackgroundService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly VulnerabilityRunCoordinator _coordinator;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<KevCheckBackgroundService> _logger;

    public KevCheckBackgroundService(
        VulnerabilityRunCoordinator coordinator, IServiceScopeFactory scopeFactory, ILogger<KevCheckBackgroundService> logger)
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

                if (!_coordinator.TryStartKevCheck())
                {
                    continue;
                }

                using var scope = _scopeFactory.CreateScope();
                var sender = scope.ServiceProvider.GetRequiredService<ISender>();
                VulnerabilityRunResultDto result;
                try
                {
                    result = await sender.Send(new RunVulnerabilityAssessmentCommand(KevCheckOnly: true), stoppingToken);

                    if (result.Attempted && result.AssessmentsCompleted > 0)
                    {
                        _logger.LogInformation("The hourly KEV check assessed {Count} products named by newly listed CVEs", result.AssessmentsCompleted);
                    }
                }
                finally
                {
                    _coordinator.EndKevCheck();
                }

                // This pass reads VulnCheck too and stamps what it finds, so it must say so: the quarter-hourly pass would not see it as new.
                await VulnCheckAlertPoster.PostAsync(sender, result, _logger, stoppingToken);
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
