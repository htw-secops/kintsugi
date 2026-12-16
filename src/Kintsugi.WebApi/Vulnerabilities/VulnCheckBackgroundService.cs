using Kintsugi.Application.Vulnerabilities.Commands.PostVulnCheckAlert;
using Kintsugi.Application.Vulnerabilities.Commands.RunVulnerabilityAssessment;
using Kintsugi.Application.Vulnerabilities;
using MediatR;

namespace Kintsugi.WebApi.Vulnerabilities;

/// <summary>
/// Every quarter of an hour, reads VulnCheck's recent exploited-CVE list and scores what it added
/// (<see cref="RunVulnerabilityAssessmentCommand.VulnCheckOnly"/>). The hourly <see cref="KevCheckBackgroundService"/> reads it
/// too, but a CVE VulnCheck lists at 9:01 waited until about 10:00; now it is about fifteen minutes. VulnCheck has no way to
/// push to us, so a short timer is the way to be quick.
/// </summary>
/// <remarks>
/// It takes the same slot as the hourly pass, for the same reason: both write the CVE rows, and two writers adding one CVE would
/// trip the unique index on its id. A pass that finds the slot taken skips and tries again in a quarter of an hour. Without a
/// token the command does nothing, so a server that never set one makes no outside call from here.
/// </remarks>
public class VulnCheckBackgroundService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    private readonly VulnerabilityRunCoordinator _coordinator;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<VulnCheckBackgroundService> _logger;

    public VulnCheckBackgroundService(
        VulnerabilityRunCoordinator coordinator, IServiceScopeFactory scopeFactory, ILogger<VulnCheckBackgroundService> logger)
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

                VulnerabilityRunResultDto result;
                using var scope = _scopeFactory.CreateScope();
                var sender = scope.ServiceProvider.GetRequiredService<ISender>();
                try
                {
                    result = await sender.Send(new RunVulnerabilityAssessmentCommand(VulnCheckOnly: true), stoppingToken);
                }
                finally
                {
                    _coordinator.EndKevCheck();
                }

                if (result.Attempted && !result.Succeeded)
                {
                    _logger.LogWarning("The VulnCheck read had a problem: {Message}", result.Message);
                }

                // After the slot is released: a slow webhook must not hold up the hourly pass.
                if (result.NewVulnCheckCves is { Count: > 0 } added)
                {
                    var alert = await sender.Send(new PostVulnCheckAlertCommand(added), stoppingToken);
                    if (alert.RefusedBy is not null)
                    {
                        _logger.LogWarning("The VulnCheck alert was not accepted by the webhook ({Reason})", alert.RefusedBy);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The VulnCheck read failed");
            }
        }
    }
}
