using Kintsugi.Application.Hosts;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.RestartPolicy;

/// <summary>
/// Whether a PC's restart is urgent: it is a week or more out of date, so it is restarted one hour after its updates finish
/// (notice, a 30-minute warning, a 5-minute countdown, no snooze) instead of on the Restart Policy settings. Pure, and built on
/// <see cref="WindowsPatchCompliance"/>, so Patch Health and this read the same baseline row and cannot disagree.
/// </summary>
public static class RestartUrgency
{
    /// <summary>A monthly update that has been out this long, missing, makes the PC urgent.</summary>
    public const int OutOfDateDays = 7;

    /// <summary>A Windows client is urgent when its running build has a baseline row, its revision is below the row's minimum and
    /// Microsoft released that update <see cref="OutOfDateDays"/> or more ago (NON_COMPLIANT, DUE after a week, DETECTION_MISMATCH
    /// and REBOOT_REQUIRED alike), or its build is no longer serviced (UNSUPPORTED_OS). Not a server, a non-Windows host, a host with
    /// no revision, or a still-serviced build with no baseline row. How long ago the host last checked in does not matter: it is
    /// checking in now.</summary>
    public static bool IsUrgent(string? operatingSystem, string? operatingSystemVersionId, bool isServer, IReadOnlyList<WindowsPatchBaseline> baselines, DateTimeOffset now)
    {
        if (isServer)
        {
            return false;
        }

        if (WindowsPatchCompliance.Of(operatingSystem, operatingSystemVersionId, now, baselines, now)?.State == WindowsPatchCompliance.UnsupportedOs)
        {
            return true;
        }

        return WindowsPatchCompliance.BehindSince(operatingSystem, operatingSystemVersionId, baselines) is { } released
            && now - released >= TimeSpan.FromDays(OutOfDateDays);
    }
}
