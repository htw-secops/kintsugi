using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Autonomy.Commands.RecordKevBacklogSnapshot;
using Kintsugi.Application.Autonomy.Commands.RecordKevExposures;
using Kintsugi.Domain.Entities;
using Kintsugi.Infrastructure.Vulnerabilities;

namespace Kintsugi.WebApi.HostActivity;

/// <summary>Reconcile installed versions with stored assessments without triggering NVD or an agent scan.</summary>
public sealed class KevExposureBackgroundService(
    IServiceScopeFactory scopes, IKevRefreshPublisher publisher, KevEvidenceStore evidence, TimeProvider time,
    ILogger<KevExposureBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The previous committed generation keeps its original expiry while the in-memory
        // indexes warm up. Never replace it with an empty cold-start pass just because the
        // ledger worker won the startup race. Bound the wait so OSV can operate independently.
        try
        {
            await evidence.InitialRefresh.WaitAsync(TimeSpan.FromMinutes(2), time, stoppingToken);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("Initial KEV advisory refresh is still running. Checking available evidence.");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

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

            await Task.Delay(KevExposureRefresh.Interval, time, stoppingToken);
        }
    }
}
