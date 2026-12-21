using Kintsugi.Application.ScriptApproval.Commands.ImportApprovedScriptsFromSource;
using MediatR;

namespace Kintsugi.WebApi.UpgradePathScanning;

/// <summary>Two minutes after the server starts, and every fifteen after, does what Upgrade Scripts' Refresh button does:
/// reads the approval repository and signs local rows whose script it already approved
/// (<see cref="ImportApprovedScriptsFromSourceCommand"/>). So a merge reaches this server, and Remediation, without
/// anyone pressing a button. Adopting content this server does not have stays a person's decision; the import
/// never does that.</summary>
public class ApprovedScriptImportBackgroundService : BackgroundService
{
    private static readonly TimeSpan FirstRun = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ApprovedScriptImportBackgroundService> _logger;

    public ApprovedScriptImportBackgroundService(IServiceScopeFactory scopeFactory, ILogger<ApprovedScriptImportBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = FirstRun;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, stoppingToken);
                delay = Interval;

                using var scope = _scopeFactory.CreateScope();
                var result = await scope.ServiceProvider.GetRequiredService<ISender>()
                    .Send(new ImportApprovedScriptsFromSourceCommand(), stoppingToken);
                if (result.Imported > 0 || result.Blessed.Count > 0)
                {
                    _logger.LogInformation(
                        "Approval repository at {Commit}: {Imported} new approved scripts, {Blessed} local scripts signed",
                        result.CommitSha, result.Imported, result.Blessed.Count);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (InvalidOperationException ex)
            {
                // Not configured, or the repository could not be read: the same words the Upgrade Scripts page shows. Not an error each time.
                _logger.LogDebug("Approval repository not imported: {Reason}", ex.Message);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Importing the approval repository failed");
            }
        }
    }
}
