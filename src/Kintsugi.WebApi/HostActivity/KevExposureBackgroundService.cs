using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Autonomy.Commands.RecordKevBacklogSnapshot;
using Kintsugi.Application.Autonomy.Commands.RecordKevExposures;
using Kintsugi.Domain.Entities;

namespace Kintsugi.WebApi.HostActivity;

/// <summary>Reconcile installed versions with stored assessments without triggering NVD or an agent scan.</summary>
public sealed class KevExposureBackgroundService(
    IServiceScopeFactory scopes, IKevRefreshPublisher publisher, ILogger<KevExposureBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var sender = scope.ServiceProvider.GetRequiredService<ISender>();
                if (await sender.Send(new RecordKevExposuresCommand(), stoppingToken) is { } syncedAt)
                {
                    try
                    {
                        await publisher.PublishAsync(syncedAt, stoppingToken);
                    }
                    catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                    {
                        // The next event or a subscriber's periodic reconciliation recovers a lost hint.
                        logger.LogWarning("KEV assessment committed, publication failed ({ErrorType})", ex.GetType().Name);
                    }
                    await sender.Send(new RecordKevBacklogSnapshotCommand(), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Recording native KEV exposures or the daily backlog failed");
            }

            await Task.Delay(KevExposureRefresh.Interval, stoppingToken);
        }
    }
}
