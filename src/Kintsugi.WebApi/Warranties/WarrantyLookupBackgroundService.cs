using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Warranties.Commands.LookUpWarranties;

namespace Kintsugi.WebApi.Warranties;

/// <summary>
/// Runs the warranty lookup shortly after start-up, every six hours, and within a minute of a settings save that
/// leaves it on. Inert until an administrator enables it: the command returns at once when there is nothing to do.
/// </summary>
/// <remarks>
/// Six hours because HP is asked a capped number of serials per run (<see cref="LookUpWarrantiesCommandHandler.HpLookupsPerRun"/>),
/// so a large fleet fills in over a day rather than over a week, while Microsoft's export, refreshed fortnightly,
/// costs one download a run. A failure is recorded on the settings page (<c>LastError</c>), never retried in a loop.
/// </remarks>
public class WarrantyLookupBackgroundService : BackgroundService, IWarrantyLookupTrigger
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    /// <summary>A save that comes while the service is waiting cuts the wait short; several saves still make one run.</summary>
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<WarrantyLookupBackgroundService> _logger;

    public WarrantyLookupBackgroundService(IServiceScopeFactory scopeFactory, ILogger<WarrantyLookupBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already woken.
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var wait = StartupDelay;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Long enough after start-up for the database migration to finish; a save cuts it short.
                await _wake.WaitAsync(wait, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            wait = Interval;
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new LookUpWarrantiesCommand(), stoppingToken);
                if (result is not null)
                {
                    // Both are the handler's own wording: counts, status codes and which call failed, never a secret.
                    _logger.LogInformation("Warranty lookup: {Summary}{Error}", result.Summary, result.Error is null ? string.Empty : $" ({result.Error})");
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The warranty lookup failed");
            }
        }
    }
}
