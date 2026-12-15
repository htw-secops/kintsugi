using Kintsugi.Application.PatchFailures.Commands;
using MediatR;

namespace Kintsugi.WebApi.HostActivity;

/// <summary>Every hour, asks whether the daily Failed Updates digest is due (<see cref="PostPatchFailureDigestCommand"/>).
/// The rule for "due" (08:00 Sydney, once a day, only on something new or a Monday) lives in <c>PatchFailureDigest.IsDue</c>;
/// the hourly loop is also the retry limit after a webhook refusal.</summary>
public class PatchFailureDigestBackgroundService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PatchFailureDigestBackgroundService> _logger;

    public PatchFailureDigestBackgroundService(IServiceScopeFactory scopeFactory, ILogger<PatchFailureDigestBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Interval, stoppingToken);

                using var scope = _scopeFactory.CreateScope();
                var outcome = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new PostPatchFailureDigestCommand(), stoppingToken);
                if (outcome.Posted)
                {
                    _logger.LogInformation("Posted the Failed Updates digest to chat");
                }
                else if (outcome.RefusedBy is { } type)
                {
                    _logger.LogWarning("The webhook did not accept the Failed Updates digest ({Type}); trying again next hour", type);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Posting the Failed Updates digest failed");
            }
        }
    }
}
