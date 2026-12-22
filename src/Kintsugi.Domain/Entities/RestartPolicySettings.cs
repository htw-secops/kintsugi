using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Singleton fleet-wide restart policy for Windows hosts that have installed updates and are waiting for a restart: how long
/// they have, when a quiet restart may happen, what a person can choose, and how long the warnings run. The Windows agent
/// reads its own copy, resolved for its department (see <c>RestartPolicyResolver</c>), in the check-in response.
/// </summary>
/// <remarks>
/// The values are the agent's (<c>restart_policy.rs</c>), written here once so an administrator changes them in one place.
/// The limits are the server's and stricter than the agent's, because they protect people: a deadline of at least an hour, a
/// last countdown of at least five minutes, quiet hours that are a night of at most ten hours, at least one snooze option, and a
/// call hold that cannot be turned off. The agent still accepts a wider range, so an older server's policy keeps working. Which hosts are
/// prompted or restarted at all is <see cref="Rollout"/>, for the whole fleet; a host's own switch file still turns it on alone.
/// </remarks>
public class RestartPolicySettings : BaseEntity
{
    /// <summary>0 means "restart as soon as Windows has finished installing", with Windows' own one-minute notice (set the final
    /// warning and the countdown to 0 as well). Otherwise at least an hour, so the hourly reminder is seen at least once before
    /// the final warning. It was two days, to leave a working day to find a good moment; it came down so the policy can match an
    /// RMM's 8 hours with a reminder every hour, which is what people were used to when Kintsugi took over Windows restarts from it.</summary>
    public const int MinDeadlineHours = 0;
    public const int MaxDeadlineHours = 60 * 24;
    public const int MaxBusyExtensionHours = 168;
    public const int MinFinalWarningMinutes = 0;
    public const int MaxFinalWarningMinutes = 240;
    /// <summary>The last countdown cannot be dismissed, so it leaves time to save work. 0 hands the notice to Windows: its own
    /// 60 seconds before the restart.</summary>
    public const int MinCountdownMinutes = 0;
    public const int MaxCountdownMinutes = 30;
    /// <summary>The longest <see cref="MaxUptimeDays"/> an administrator may set: past three months the limit would never bite.</summary>
    public const int MaxMaxUptimeDays = 90;

    /// <summary>Quiet hours are when an idle PC may be restarted silently, so the window must be a night, not a lunch break:
    /// it starts between <see cref="QuietStartEarliestHour"/>:00 and <see cref="QuietStartLatestHour"/>:00 the next morning, and
    /// lasts at most <see cref="MaxQuietHours"/> hours.</summary>
    public const int QuietStartEarliestHour = 18;
    public const int QuietStartLatestHour = 2;
    /// <summary>The window must also end at night: from <see cref="QuietStartEarliestHour"/>:00 round to this hour the next morning.
    /// Without it 02:00-12:00 (ten hours) would pass, and a restart could happen at 11:00.</summary>
    public const int QuietEndLatestHour = 8;
    public const int MaxQuietHours = 10;

    /// <summary>The snooze choices a person may be offered, in the words the agent reads.</summary>
    public static readonly IReadOnlyList<string> AllowedSnoozeOptions = ["1h", "4h", "tonight"];

    /// <summary>Hours from when a restart became necessary to the forced restart (the final warning runs up to it). An agent
    /// older than Windows 0.78.0 reads only days, so <see cref="DeadlineDaysForOlderAgents"/> is sent beside it.</summary>
    public int DeadlineHours { get; private set; }

    /// <summary>The window of the day, in the device's own local time, when an idle device may be restarted silently:
    /// <c>"22:00-05:00"</c>. May cross midnight.</summary>
    public string QuietHours { get; private set; } = default!;

    /// <summary>Comma-separated from <see cref="AllowedSnoozeOptions"/>: what the reminder offers besides "Restart now".</summary>
    public string SnoozeOptions { get; private set; } = default!;

    /// <summary>How long the once-per-cycle "I'm busy" extension postpones the deadline. 0 offers none, so the restart happens at
    /// the deadline: an RMM's "8 hours, then you restart". An agent older than Windows 0.78.0 refuses 0 and uses its own 24.</summary>
    public int BusyExtensionHours { get; private set; }

    public int FinalWarningMinutes { get; private set; }

    public int CountdownMinutes { get; private set; }

    /// <summary>Whether a camera, microphone or presentation holds a restart back (once, at the deadline). Always true: a forced
    /// restart must not hit a live call, so an administrator cannot turn the hold off (the field stays for the wire shape).</summary>
    public bool DeferDuringCalls { get; private set; }

    /// <summary>How far the policy is switched on across the fleet. <see cref="RestartRollout.Off"/> until an administrator
    /// chooses otherwise, because turning it on starts restarting people's computers.</summary>
    public RestartRollout Rollout { get; private set; }

    /// <summary>A host up for this many days counts as needing a restart, as if Windows had asked for one: the same reminders,
    /// deadline and forced restart follow. 0 is off, which it is until an administrator sets it, because a PC nobody has restarted
    /// in a week is most of the fleet on the day it is turned on. Uptime is Windows' own, which a shutdown with Fast Startup does
    /// not reset, so a PC switched off every night still reaches the limit: only a restart starts the count again.</summary>
    public int MaxUptimeDays { get; private set; }

    private RestartPolicySettings()
    {
    }

    /// <summary>The agreed values, used until an administrator saves some. Not stored.</summary>
    public static RestartPolicySettings Defaults() => Create(72, "22:00-05:00", ["1h", "4h", "tonight"], 24, 30, 5, true);

    public static RestartPolicySettings Create(
        int deadlineHours, string quietHours, IReadOnlyList<string> snoozeOptions, int busyExtensionHours, int finalWarningMinutes, int countdownMinutes, bool deferDuringCalls)
    {
        var settings = new RestartPolicySettings();
        settings.Update(deadlineHours, quietHours, snoozeOptions, busyExtensionHours, finalWarningMinutes, countdownMinutes, deferDuringCalls);
        return settings;
    }

    public void Update(
        int deadlineHours, string quietHours, IReadOnlyList<string> snoozeOptions, int busyExtensionHours, int finalWarningMinutes, int countdownMinutes, bool deferDuringCalls)
    {
        if (deadlineHours is < MinDeadlineHours or > MaxDeadlineHours)
        {
            throw new DomainException(DeadlineMessage);
        }

        if (!IsValidQuietHours(quietHours))
        {
            throw new DomainException(QuietHoursMessage);
        }

        if (snoozeOptions.Count == 0 || snoozeOptions.Any(option => !AllowedSnoozeOptions.Contains(option)) || snoozeOptions.Distinct().Count() != snoozeOptions.Count)
        {
            throw new DomainException(SnoozeOptionsMessage);
        }

        if (!deferDuringCalls)
        {
            throw new DomainException(DeferDuringCallsMessage);
        }

        if (busyExtensionHours is < 0 or > MaxBusyExtensionHours)
        {
            throw new DomainException($"The busy extension must be between 0 (none) and {MaxBusyExtensionHours} hours.");
        }

        if (finalWarningMinutes is < MinFinalWarningMinutes or > MaxFinalWarningMinutes)
        {
            throw new DomainException($"The final warning must be between {MinFinalWarningMinutes} and {MaxFinalWarningMinutes} minutes.");
        }

        if (countdownMinutes is < MinCountdownMinutes or > MaxCountdownMinutes)
        {
            throw new DomainException($"The countdown must be between {MinCountdownMinutes} and {MaxCountdownMinutes} minutes.");
        }

        DeadlineHours = deadlineHours;
        QuietHours = quietHours;
        SnoozeOptions = string.Join(",", snoozeOptions);
        BusyExtensionHours = busyExtensionHours;
        FinalWarningMinutes = finalWarningMinutes;
        CountdownMinutes = countdownMinutes;
        DeferDuringCalls = deferDuringCalls;
        MarkUpdated();
    }

    /// <summary>Kept apart from <see cref="Update"/> because it is a different decision: the numbers say how the policy
    /// behaves, this says whether it acts at all.</summary>
    public void SetRollout(RestartRollout rollout)
    {
        if (!Enum.IsDefined(rollout))
        {
            throw new DomainException("Choose how far the restart policy is switched on.");
        }

        Rollout = rollout;
        MarkUpdated();
    }

    /// <summary>Kept apart from <see cref="Update"/>, like <see cref="SetRollout"/>: it decides what starts a restart, not how
    /// the restart then goes.</summary>
    public void SetMaxUptimeDays(int days)
    {
        if (days is < 0 or > MaxMaxUptimeDays)
        {
            throw new DomainException(MaxUptimeDaysMessage);
        }

        MaxUptimeDays = days;
        MarkUpdated();
    }

    public static readonly string MaxUptimeDaysMessage = $"The days before a restart must be between 0 (off) and {MaxMaxUptimeDays}.";

    public static readonly string DeadlineMessage = $"The deadline must be between {MinDeadlineHours} and {MaxDeadlineHours} hours.";

    /// <summary>The deadline as an agent older than Windows 0.78.0 reads it, in whole days, rounded up so it never restarts
    /// sooner than the hours say: 8 hours is 1 day there. That agent refuses less than 1 and falls back to its default, so a
    /// deadline of 0 hours sends 0 days and an old agent uses its default (72 hours): it never restarts sooner than before.</summary>
    public static int DeadlineDaysForOlderAgents(int deadlineHours) => (deadlineHours + 23) / 24;

    public const string QuietHoursMessage = "Quiet hours must look like 22:00-05:00: a night that starts between 18:00 and 02:00, ends by 08:00 (or before midnight) and lasts at most 10 hours.";
    public static readonly string SnoozeOptionsMessage = $"Choose at least one snooze option, from {string.Join(", ", AllowedSnoozeOptions)}, each at most once.";
    public const string DeferDuringCallsMessage = "The hold for a call or presentation cannot be turned off.";

    public IReadOnlyList<string> SnoozeOptionList =>
        SnoozeOptions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary><c>HH:MM-HH:MM</c>, 24-hour, ends not equal (the agent's <c>QuietHours::parse</c>), and a night: the start is from
    /// 18:00 to 02:00, the end is no later than 08:00 (or is in the evening) and the window lasts at most <see cref="MaxQuietHours"/> hours. The agent accepts more; the server
    /// only ever sends this.</summary>
    public static bool IsValidQuietHours(string? text)
    {
        var parts = text?.Split('-');
        if (parts is not { Length: 2 } || parts[0] == parts[1] || !IsClock(parts[0]) || !IsClock(parts[1]))
        {
            return false;
        }

        var start = Minutes(parts[0]);
        var length = (Minutes(parts[1]) - start + 24 * 60) % (24 * 60);
        var end = Minutes(parts[1]);
        var startsAtNight = start >= QuietStartEarliestHour * 60 || start <= QuietStartLatestHour * 60;
        var endsAtNight = end >= QuietStartEarliestHour * 60 || end <= QuietEndLatestHour * 60;
        return startsAtNight && endsAtNight && length <= MaxQuietHours * 60;
    }

    private static int Minutes(string clock) => int.Parse(clock[..2]) * 60 + int.Parse(clock[3..]);

    private static bool IsClock(string text) =>
        text.Length == 5 && text[2] == ':' && int.TryParse(text.AsSpan(0, 2), out var hours) && int.TryParse(text.AsSpan(3, 2), out var minutes)
        && hours is >= 0 and < 24 && minutes is >= 0 and < 60;
}
