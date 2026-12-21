using Kintsugi.Application.PatchFailures;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Vulnerabilities;

/// <summary>
/// The eligibility facts shared by the automatic forcing pass (<c>PatchKnownExploitedCommandHandler</c>) and the
/// per-CVE remediation planner (<see cref="CveRemediationPlanner"/>). They must agree: the planner tells an
/// administrator what the pass will do, so a rule that drifted between them would promise a fix the pass never raises.
/// </summary>
public static class ForcedRunRules
{
    /// <summary>Failures a retry can fix. Any other outstanding failure holds the forcing back until it is repaired.</summary>
    internal static readonly IReadOnlySet<string> Passing = new HashSet<string>(StringComparer.Ordinal)
    {
        FailureClassifier.NetworkOrCertificate, FailureClassifier.FileInUse, FailureClassifier.DiskSpace,
    };

    /// <summary>
    /// An outstanding failure of an AI-written script (the Windows and macOS buckets) that is the script's fault.
    /// Forcing a script known to fail only shows the warning again.
    /// </summary>
    internal static bool IsScriptFault(PatchFailure f) =>
        f.Platform is PlatformBucket.Windows or PlatformBucket.MacOs
        && (f.FailureCategory is null || !Passing.Contains(f.FailureCategory));

    /// <summary>Not in maintenance, and seen within a forced run's lifetime: a laptop shut in a bag would otherwise
    /// collect a run and a timeline event a day for nothing.</summary>
    public static bool IsReachable(Host host, DateTimeOffset now) =>
        !host.IsInMaintenance(now) && host.LastSeenUtc is { } seen && now - seen <= ForcedPatchRun.DefaultLifetime;

    /// <summary>A detected server uses its configured patch mode or explicit operator action.
    /// Older Windows agents may only identify the server in the operating system name.</summary>
    public static bool IsServer(Host host) => host.Role == HostRole.Server ||
        host.OperatingSystem?.Contains("Windows Server", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// The name of the OS run ("Windows", "macOS") when this host is a Windows PC or Mac with an operating-system
    /// update waiting, or null (Server, Linux, anything else, or nothing waiting). The name is the one each agent's
    /// <c>run_forced</c> reads as "install the OS update" (<c>os_update::OS_FAILURE_APPLICATION_NAME</c>), and the
    /// one Patch Health's Patch now sends.
    /// </summary>
    public static string? OperatingSystemRunName(Host host)
    {
        var platform = PlatformBucket.From(host.OperatingSystem);
        if (platform is not (PlatformBucket.Windows or PlatformBucket.MacOs)
            || host.OperatingSystemUpdateAvailable != true
            || host.OperatingSystem!.Contains("Server", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return platform;
    }
}
