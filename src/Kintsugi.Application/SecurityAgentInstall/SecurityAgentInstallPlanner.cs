using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.SecurityAgentInstall;

/// <summary>
/// Decides whether a host gets an install job, and creates it. Called when a host's security agent report arrives, so
/// a job exists as soon as the server knows the agent is missing.
/// </summary>
/// <remarks>
/// A sensor that is stopped, degraded or unknown is never installed over: the host gets a flagged record for IT and
/// nothing else. Repairing or reinstalling a protected sensor needs a maintenance token and is out of scope.
/// </remarks>
public class SecurityAgentInstallPlanner
{
    public const string SensorStopped = "sensor_stopped";
    public const string SensorDegraded = "sensor_degraded";
    public const string SensorUnknown = "sensor_unknown";

    private readonly ISecurityAgentInstallRepository _repository;
    private readonly ISecurityAgentExpectations _expectations;

    private readonly IFalconRepairRouteRepository? _routes;

    /// <param name="routes">When given, a host with an open CrowdStrike repair route gets no job from here: the route owns putting
    /// Falcon back, and a job made while the repair install runs would reinstall Falcon under it (IP-1342).</param>
    public SecurityAgentInstallPlanner(ISecurityAgentInstallRepository repository, ISecurityAgentExpectations expectations, IFalconRepairRouteRepository? routes = null)
    {
        _repository = repository;
        _expectations = expectations;
        _routes = routes;
    }

    /// <summary>Why this host must not be installed to right now, or null when it may be. Pure.</summary>
    /// <param name="repairRouteJob">The job is the CrowdStrike repair route's reinstall (<see cref="SecurityAgentInstallJob.BypassReason"/>):
    /// it ignores the kill switch and the pinned version, and nothing else. A removed host, maintenance, a server and an excluded host still stop it.</param>
    public static string? WhyNot(Host host, SecurityAgentInstallPolicy policy, DateTimeOffset now, bool repairRouteJob = false)
    {
        if (!policy.InstallsEnabled && !repairRouteJob)
        {
            return "installs_off";
        }

        if (host.DeletedAtUtc is not null || host.RemovalRequested)
        {
            return "host_removed";
        }

        var platform = PlatformBucket.From(host.OperatingSystem);
        if (policy.PinnedVersionFor(platform) is null && !repairRouteJob)
        {
            return "no_pinned_version";
        }

        if (host.IsInMaintenance(now))
        {
            return "maintenance";
        }

        if (host.OperatingSystem?.Contains("server", StringComparison.OrdinalIgnoreCase) == true)
        {
            return "server";
        }

        var text = string.Join('\n', host.Department, host.Location, host.Hostname).ToLowerInvariant();
        return policy.ExcludeTermList().Any(t => text.Contains(t.ToLowerInvariant())) ? "excluded" : null;
    }

    public async Task PlanAsync(Host host, IReadOnlyCollection<HostSecurityAgent> reported, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var policy = await _repository.GetPolicyAsync(cancellationToken);
        if (policy is null || WhyNot(host, policy, now) is not null)
        {
            return;
        }

        if (_routes is not null && (await _routes.GetOpenAsync(cancellationToken)).Any(r => r.HostId == host.Id))
        {
            return;
        }

        var platform = PlatformBucket.From(host.OperatingSystem);
        var provider = policy.Provider;
        if (!_expectations.ExpectedFor(platform).Contains(provider, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        var row = reported.FirstOrDefault(r => string.Equals(r.Provider, provider, StringComparison.OrdinalIgnoreCase));
        if (row is null || row.Status == SecurityAgentStatus.Ok)
        {
            return;
        }

        var version = policy.PinnedVersionFor(platform)!;
        var latest = (await _repository.GetJobsForHostAsync(host.Id, cancellationToken)).FirstOrDefault();
        if (row.Status == SecurityAgentStatus.Missing)
        {
            if (latest is null || !Blocks(latest))
            {
                await _repository.AddJobAsync(SecurityAgentInstallJob.Create(host.Id, provider, platform, version, now), cancellationToken);
            }

            return;
        }

        var reason = row.Status switch
        {
            SecurityAgentStatus.Stopped => SensorStopped,
            SecurityAgentStatus.Degraded => SensorDegraded,
            _ => SensorUnknown,
        };
        if (latest is null || latest.Reason != reason || latest.Status != SecurityInstallStatus.PrechecksFailed)
        {
            await _repository.AddJobAsync(SecurityAgentInstallJob.Skipped(host.Id, provider, platform, version, reason, now), cancellationToken);
        }
    }

    /// <summary>A job that is still going, or that ended in a way a person has not looked at, stops a second one.
    /// A "sensor was stopped" record does not: the sensor may be gone by the next report.</summary>
    private static bool Blocks(SecurityAgentInstallJob job) =>
        job.IsActive || (job.FlaggedForIt && job.Reason?.StartsWith("sensor_", StringComparison.Ordinal) != true);
}
