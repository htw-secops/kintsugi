using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Singleton rules for tagging a host in CrowdStrike Falcon while it is behind on patches. Off by default: nothing
/// is read or written in Falcon until an administrator turns <see cref="Enabled"/> on.
/// </summary>
/// <remarks>
/// <para>The tag lets IT build a Falcon host group and attach a stricter prevention policy to it. Whether that policy
/// exists, and what it changes for the user, is IT's decision and is tested in Falcon first; Kintsugi only adds and
/// removes the one tag.</para>
/// <para>The three numbers exist to stop a mistake: a device must stay non-compliant for <see cref="ThresholdDays"/>
/// before it is tagged, must stay compliant for <see cref="ConfirmCompliantHours"/> before the tag is taken off (so a
/// device flipping between states does not flap in and out of the group), and one run never tags more than
/// <see cref="MaxPercent"/> of the devices Falcon knows (it raises an alert instead).</para>
/// </remarks>
public class FalconTagPolicy : BaseEntity
{
    public const int DefaultThresholdDays = 7;
    public const int DefaultMaxPercent = 10;
    public const int DefaultConfirmCompliantHours = 24;
    public const int MaxMessageLength = 1000;

    public bool Enabled { get; private set; }
    public int ThresholdDays { get; private set; } = DefaultThresholdDays;
    public int MaxPercent { get; private set; } = DefaultMaxPercent;
    public int ConfirmCompliantHours { get; private set; } = DefaultConfirmCompliantHours;

    public DateTimeOffset? LastRunUtc { get; private set; }
    public int? LastRunTagged { get; private set; }
    public int? LastRunUntagged { get; private set; }

    /// <summary>The last problem: a safety limit that stopped a run, or a Falcon call that failed. Cleared by the next clean run.</summary>
    public string? LastProblem { get; private set; }
    public DateTimeOffset? LastProblemUtc { get; private set; }

    private FalconTagPolicy()
    {
    }

    public static FalconTagPolicy Create(bool enabled, int? thresholdDays, int? maxPercent, int? confirmCompliantHours)
    {
        var policy = new FalconTagPolicy();
        policy.Apply(enabled, thresholdDays, maxPercent, confirmCompliantHours);
        return policy;
    }

    public void Update(bool enabled, int? thresholdDays, int? maxPercent, int? confirmCompliantHours)
    {
        Apply(enabled, thresholdDays, maxPercent, confirmCompliantHours);
        MarkUpdated();
    }

    /// <summary>One run's outcome. <paramref name="problem"/> null means the run was clean.</summary>
    public void RecordRun(int tagged, int untagged, string? problem, DateTimeOffset at)
    {
        LastRunUtc = at;
        LastRunTagged = tagged;
        LastRunUntagged = untagged;
        if (problem is null)
        {
            LastProblem = null;
            LastProblemUtc = null;
        }
        else
        {
            LastProblem = problem.Length > MaxMessageLength ? problem[..MaxMessageLength] : problem;
            LastProblemUtc = at;
        }

        MarkUpdated();
    }

    /// <summary>The most hosts one run may tag, out of <paramref name="fleet"/> devices Falcon knows. At least one,
    /// so a small fleet (a single test host) can still be tagged.</summary>
    public int AddLimit(int fleet) => Math.Max(1, fleet * MaxPercent / 100);

    private void Apply(bool enabled, int? thresholdDays, int? maxPercent, int? confirmCompliantHours)
    {
        if (thresholdDays is not null)
        {
            ThresholdDays = thresholdDays is >= 1 and <= 90 ? thresholdDays.Value : throw new DomainException("The threshold must be between 1 and 90 days.");
        }

        if (maxPercent is not null)
        {
            MaxPercent = maxPercent is >= 1 and <= 100 ? maxPercent.Value : throw new DomainException("The safety limit must be between 1 and 100 percent.");
        }

        if (confirmCompliantHours is not null)
        {
            ConfirmCompliantHours = confirmCompliantHours is >= 0 and <= 168 ? confirmCompliantHours.Value : throw new DomainException("The compliant wait must be between 0 and 168 hours.");
        }

        Enabled = enabled;
    }
}
