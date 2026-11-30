using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Singleton fleet-wide restart policy for Windows hosts that have installed updates and are waiting for a restart: how long
/// they have, when a quiet restart may happen, what a person can choose, and how long the warnings run. The Windows agent
/// reads its own copy, resolved for its department (see <c>RestartPolicyResolver</c>), in the check-in response.
/// </summary>
/// <remarks>
/// The values and their limits are the agent's (<c>restart_policy.rs</c>), written here once so an administrator changes
/// them in one place. Which hosts are prompted or restarted at all is still decided on each host by two switch files.
/// </remarks>
public class RestartPolicySettings : BaseEntity
{
    public const int MinDeadlineDays = 1;
    public const int MaxDeadlineDays = 60;
    public const int MaxBusyExtensionHours = 168;
    public const int MinFinalWarningMinutes = 5;
    public const int MaxFinalWarningMinutes = 240;
    public const int MinCountdownMinutes = 1;
    public const int MaxCountdownMinutes = 30;

    /// <summary>The snooze choices a person may be offered, in the words the agent reads.</summary>
    public static readonly IReadOnlyList<string> AllowedSnoozeOptions = ["1h", "4h", "tonight"];

    /// <summary>Days from when a restart became necessary to the final warning and the forced restart.</summary>
    public int DeadlineDays { get; private set; }

    /// <summary>The window of the day, in the device's own local time, when an idle device may be restarted silently:
    /// <c>"22:00-05:00"</c>. May cross midnight.</summary>
    public string QuietHours { get; private set; } = default!;

    /// <summary>Comma-separated from <see cref="AllowedSnoozeOptions"/>: what the reminder offers besides "Restart now".</summary>
    public string SnoozeOptions { get; private set; } = default!;

    /// <summary>How long the once-per-cycle "I'm busy" extension postpones the deadline.</summary>
    public int BusyExtensionHours { get; private set; }

    public int FinalWarningMinutes { get; private set; }

    public int CountdownMinutes { get; private set; }

    /// <summary>Whether a camera, microphone or presentation holds a restart back (once, at the deadline).</summary>
    public bool DeferDuringCalls { get; private set; }

    private RestartPolicySettings()
    {
    }

    /// <summary>The agreed values, used until an administrator saves some. Not stored.</summary>
    public static RestartPolicySettings Defaults() => Create(3, "22:00-05:00", ["1h", "4h", "tonight"], 24, 30, 5, true);

    public static RestartPolicySettings Create(
        int deadlineDays, string quietHours, IReadOnlyList<string> snoozeOptions, int busyExtensionHours, int finalWarningMinutes, int countdownMinutes, bool deferDuringCalls)
    {
        var settings = new RestartPolicySettings();
        settings.Update(deadlineDays, quietHours, snoozeOptions, busyExtensionHours, finalWarningMinutes, countdownMinutes, deferDuringCalls);
        return settings;
    }

    public void Update(
        int deadlineDays, string quietHours, IReadOnlyList<string> snoozeOptions, int busyExtensionHours, int finalWarningMinutes, int countdownMinutes, bool deferDuringCalls)
    {
        if (deadlineDays is < MinDeadlineDays or > MaxDeadlineDays)
        {
            throw new DomainException($"The deadline must be between {MinDeadlineDays} and {MaxDeadlineDays} days.");
        }

        if (!IsValidQuietHours(quietHours))
        {
            throw new DomainException("Quiet hours must look like 22:00-05:00, and start and end at different times.");
        }

        if (snoozeOptions.Any(option => !AllowedSnoozeOptions.Contains(option)) || snoozeOptions.Distinct().Count() != snoozeOptions.Count)
        {
            throw new DomainException($"Snooze options can only be {string.Join(", ", AllowedSnoozeOptions)}, each at most once.");
        }

        if (busyExtensionHours is < 1 or > MaxBusyExtensionHours)
        {
            throw new DomainException($"The busy extension must be between 1 and {MaxBusyExtensionHours} hours.");
        }

        if (finalWarningMinutes is < MinFinalWarningMinutes or > MaxFinalWarningMinutes)
        {
            throw new DomainException($"The final warning must be between {MinFinalWarningMinutes} and {MaxFinalWarningMinutes} minutes.");
        }

        if (countdownMinutes is < MinCountdownMinutes or > MaxCountdownMinutes)
        {
            throw new DomainException($"The countdown must be between {MinCountdownMinutes} and {MaxCountdownMinutes} minutes.");
        }

        DeadlineDays = deadlineDays;
        QuietHours = quietHours;
        SnoozeOptions = string.Join(",", snoozeOptions);
        BusyExtensionHours = busyExtensionHours;
        FinalWarningMinutes = finalWarningMinutes;
        CountdownMinutes = countdownMinutes;
        DeferDuringCalls = deferDuringCalls;
        MarkUpdated();
    }

    public IReadOnlyList<string> SnoozeOptionList =>
        SnoozeOptions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary><c>HH:MM-HH:MM</c>, 24-hour, ends not equal. The same rule as the agent's <c>QuietHours::parse</c>.</summary>
    public static bool IsValidQuietHours(string? text)
    {
        var parts = text?.Split('-');
        return parts is { Length: 2 } && parts[0] != parts[1] && IsClock(parts[0]) && IsClock(parts[1]);
    }

    private static bool IsClock(string text) =>
        text.Length == 5 && text[2] == ':' && int.TryParse(text.AsSpan(0, 2), out var hours) && int.TryParse(text.AsSpan(3, 2), out var minutes)
        && hours is >= 0 and < 24 && minutes is >= 0 and < 60;
}
