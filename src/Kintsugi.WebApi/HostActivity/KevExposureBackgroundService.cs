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
        // Each source has its own deadline. A second, shorter timeout here can
        // publish a Linux-only reading while Windows is still downloading.
        // A previous reading keeps its original expiry throughout startup.
        try
        {
            var due = await evidence.InitialRefresh.WaitAsync(stoppingToken);
            // If we restarted between scheduled passes, calling the handler
            // early would skip this pass and delay the next one by five minutes.
            if (due is { } next) await WaitUntilAsync(next, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var attempted = time.GetUtcNow();
            DateTimeOffset? committed = null;
            try
            {
                using var scope = scopes.CreateScope();
                var sender = scope.ServiceProvider.GetRequiredService<ISender>();
                if (await sender.Send(new RecordKevExposuresCommand(), stoppingToken) is { } syncedAt)
                {
                    committed = syncedAt;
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

            // Anchor the next run to the commit. Publication and the daily
            // snapshot have already consumed part of the available interval.
            var due = await KevRefreshSchedule.ReadNextDueAsync(scopes, time, logger, stoppingToken, attempted)
                ?? committed + KevExposureRefresh.Interval;
            var now = time.GetUtcNow();
            if (due == null || due > now + KevExposureRefresh.Interval || (committed == null && due <= attempted))
                await Task.Delay(KevExposureRefresh.Interval, time, stoppingToken);
            else
                await WaitUntilAsync(due.Value, stoppingToken);
        }
    }

    private async Task WaitUntilAsync(DateTimeOffset due, CancellationToken ct)
    {
        // A fractional millisecond early can lose a whole pass at the write guard.
        // Round up and recheck in case the platform timer fired early.
        while (!ct.IsCancellationRequested)
        {
            var delay = due - time.GetUtcNow();
            if (delay <= TimeSpan.Zero || delay > KevExposureRefresh.Interval) return;
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds)), time, ct);
        }
    }
}
