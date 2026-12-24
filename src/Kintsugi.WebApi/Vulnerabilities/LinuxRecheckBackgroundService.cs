using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Application.Vulnerabilities.Commands.RunVulnerabilityAssessment;

namespace Kintsugi.WebApi.Vulnerabilities;

/// <summary>
/// Re-checks a Linux host's packages minutes after a patch run instead of at the next full pass (IP-1341).
/// </summary>
/// <remarks>
/// Every five minutes it asks which Linux hosts reported <c>ReportOperatingSystemPatchedCommand</c> and then
/// reported their packages, and sends <see cref="RunVulnerabilityAssessmentCommand"/> with
/// <c>PackagesOnly</c> for just those hosts: the OSV stage and nothing else, so the new versions are assessed
/// and the device's counts (read from installed packages × assessments at request time) drop without waiting
/// for the hourly or daily pass. It takes the same run slot the hourly KEV pass takes and skips its turn when
/// that slot, or a full run, is busy: the next tick finds the same hosts, because a host is remembered only once
/// a pass has actually run for it.
/// </remarks>
public class LinuxRecheckBackgroundService : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    /// <summary>How far back a patch report is still worth acting on. A host whose packages arrive later than
    /// this is picked up by the ordinary pass.</summary>
    public static readonly TimeSpan Lookback = TimeSpan.FromHours(2);

    private readonly VulnerabilityRunCoordinator _coordinator;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<LinuxRecheckBackgroundService> _logger;
    private readonly TimeProvider _time;
    private readonly Dictionary<Guid, DateTimeOffset> _handled = [];
    private readonly DateTimeOffset _startedUtc;

    public LinuxRecheckBackgroundService(
        VulnerabilityRunCoordinator coordinator, IServiceScopeFactory scopeFactory,
        ILogger<LinuxRecheckBackgroundService> logger, TimeProvider time)
    {
        _coordinator = coordinator;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _time = time;
        _startedUtc = time.GetUtcNow();
    }

    /// <summary>The hosts to re-check: patched, then reported packages, and not already re-checked for that
    /// patch. Pure, so the trigger condition is a test and not a clock.</summary>
    public static IReadOnlyList<Guid> HostsToRecheck(
        IReadOnlyList<HostPatchedAt> candidates, IReadOnlyDictionary<Guid, DateTimeOffset> handled) =>
        candidates
            .Where(c => !handled.TryGetValue(c.HostId, out var done) || c.PatchedUtc > done)
            .Select(c => c.HostId).Distinct().ToList();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // After the wait, so a restart loop does not raise a pass per restart.
                await Task.Delay(Interval, stoppingToken);
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The Linux package re-check failed");
            }
        }
    }

    public async Task TickAsync(CancellationToken stoppingToken)
    {
        var now = _time.GetUtcNow();
        var since = now - Lookback > _startedUtc ? now - Lookback : _startedUtc;
        foreach (var stale in _handled.Where(h => h.Value <= since).Select(h => h.Key).ToList()) _handled.Remove(stale);

        using var scope = _scopeFactory.CreateScope();
        var candidates = await scope.ServiceProvider.GetRequiredService<IInstalledPackageRepository>()
            .GetLinuxHostsPatchedThenReportedPackagesAsync(since, stoppingToken);
        var hosts = HostsToRecheck(candidates, _handled);
        if (hosts.Count == 0) return;

        // The slot the hourly KEV pass takes: refused while a full run or another pass is going, and the hosts
        // stay unhandled so the next tick tries again.
        if (!_coordinator.TryStartKevCheck()) return;
        VulnerabilityRunResultDto result;
        try
        {
            result = await scope.ServiceProvider.GetRequiredService<ISender>()
                .Send(new RunVulnerabilityAssessmentCommand(PackagesOnly: true, PackagesOnlyHostIds: hosts), stoppingToken);
        }
        finally
        {
            _coordinator.EndKevCheck();
        }

        foreach (var c in candidates.Where(c => hosts.Contains(c.HostId))) _handled[c.HostId] = c.PatchedUtc;
        if (result.Attempted && (result.AssessmentsCompleted > 0 || !result.Succeeded))
        {
            _logger.LogInformation(
                "Re-checked the packages of {Hosts} patched Linux host(s): {Completed} assessed, {Failed} failed",
                hosts.Count, result.AssessmentsCompleted, result.AssessmentsFailed);
        }
    }
}
