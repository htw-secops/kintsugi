using Kintsugi.Application.SecurityAgents;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Coverage;

public sealed record CrowdStrikeVerdict(string Word, string Reason);

/// <summary>
/// The one word the Hosts page's CrowdStrike column shows (IP-1320), pure: the worse of what the Kintsugi agent sees on the
/// device and what CrowdStrike's own cloud says. The first of these that applies wins, which is the severity order.
/// See "Coverage: CrowdStrike and Snipe-IT against Kintsugi" in src/CLAUDE.md.
/// </summary>
public static class CrowdStrikeStatus
{
    public const string Contained = "contained";
    public const string NotInstalled = "notInstalled";
    public const string Stopped = "stopped";
    public const string NotInCrowdStrike = "notInCrowdStrike";
    public const string NotSeen = "notSeen";
    public const string ReducedFunctionality = "reducedFunctionality";
    public const string Degraded = "degraded";
    public const string Unknown = "unknown";
    public const string Ok = "ok";

    /// <summary>CrowdStrike last saw the device longer than this before the host's own last check-in: Kintsugi hears from the
    /// device and CrowdStrike does not. A host that is simply off is not flagged.</summary>
    public static readonly TimeSpan NotSeenAfter = TimeSpan.FromDays(7);

    /// <summary>The pull runs hourly; a view older than this is not trusted.</summary>
    public static readonly TimeSpan MaxViewAge = TimeSpan.FromHours(26);

    public const string ViewUnavailable = "CrowdStrike's own view is not available";

    /// <summary>Whether CrowdStrike's cloud view can be trusted: set up, enabled, and a pull has worked in the last 26 hours.</summary>
    public static bool ViewAvailable(FalconSettings? settings, DateTimeOffset now) =>
        settings is { Enabled: true, IsConfigured: true, LastSuccessUtc: { } at } && now - at <= MaxViewAge;

    /// <param name="falconExpected">Whether <c>crowdstrike_falcon</c> is expected on the host's platform. When not, the word is null.</param>
    /// <param name="deviceView">The device view: <see cref="SecurityAgentCoverage"/>'s word for the Falcon provider alone, or null if none.</param>
    /// <param name="deviceVersion">The version the Kintsugi agent saw.</param>
    /// <param name="device">CrowdStrike's record for the host (<see cref="FalconMatch.DeviceFor"/>), null when none matched.</param>
    /// <param name="viewAvailable">See <see cref="ViewAvailable"/>. When false, only the device view counts.</param>
    /// <param name="hostLastSeen">The host's own last check-in.</param>
    public static CrowdStrikeVerdict? Of(
        bool falconExpected, string? deviceView, string? deviceVersion, FalconDevice? device, bool viewAvailable,
        DateTimeOffset? hostLastSeen, DateTimeOffset now)
    {
        if (!falconExpected)
        {
            return null;
        }

        var reason = Describe(deviceView, deviceVersion, device, viewAvailable, now);
        var cloud = viewAvailable;
        if (cloud && device is not null && device.Containment != FalconDevice.ContainmentNormal)
        {
            return new(Contained, reason);
        }

        if (deviceView == SecurityAgentCoverage.Missing)
        {
            return new(NotInstalled, reason);
        }

        if (deviceView == SecurityAgentCoverage.Stopped)
        {
            return new(Stopped, reason);
        }

        if (cloud && device is null)
        {
            return new(NotInCrowdStrike, reason);
        }

        if (cloud && device!.LastSeenUtc is { } seen && hostLastSeen is { } checkedIn && checkedIn - seen > NotSeenAfter)
        {
            return new(NotSeen, reason);
        }

        if (cloud && device!.ReducedFunctionality)
        {
            return new(ReducedFunctionality, reason);
        }

        if (deviceView == SecurityAgentCoverage.Degraded)
        {
            return new(Degraded, reason);
        }

        return new(deviceView == SecurityAgentCoverage.Unknown || deviceView is null ? Unknown : Ok, reason);
    }

    private static string Describe(string? deviceView, string? version, FalconDevice? device, bool viewAvailable, DateTimeOffset now)
    {
        var onDevice = deviceView switch
        {
            SecurityAgentCoverage.Ok => "running" + (string.IsNullOrWhiteSpace(version) ? string.Empty : $" ({version})"),
            SecurityAgentCoverage.Missing => "not installed",
            SecurityAgentCoverage.Stopped => "stopped",
            SecurityAgentCoverage.Degraded => "degraded",
            _ => "not reported yet",
        };
        var cloud = !viewAvailable
            ? ViewUnavailable
            : device is null
                ? "no record of this device"
                : $"{(device.LastSeenUtc is { } seen ? $"last seen {Ago(now - seen)}" : "never seen")}, "
                    + (device.Containment == FalconDevice.ContainmentNormal ? "normal" : device.Containment.Replace('_', ' '))
                    + (device.ReducedFunctionality ? ", reduced functionality" : string.Empty);
        return viewAvailable ? $"On the device: {onDevice}. In CrowdStrike: {cloud}." : $"On the device: {onDevice}. {cloud}.";
    }

    private static string Ago(TimeSpan span) => span.TotalMinutes < 1 ? "just now"
        : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} minutes ago"
        : span.TotalDays < 1 ? $"{(int)span.TotalHours} hours ago"
        : $"{(int)span.TotalDays} days ago";
}
