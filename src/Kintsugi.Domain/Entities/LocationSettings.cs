using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// Singleton: the fleet's device-location setting (IP-1218). Off unless an administrator turns it on, and a host can
/// override both the switch and the interval (<see cref="Host.LocationEnabledOverride"/>); the one rule for which wins is
/// <c>LocationPolicyResolver</c> in the application layer.
/// </summary>
public class LocationSettings : BaseEntity
{
    public const int DefaultIntervalMinutes = 60;
    public const int MinIntervalMinutes = 5;
    public const int MaxIntervalMinutes = 1440;
    public const int DefaultRetentionDays = 30;
    public const int MinRetentionDays = 1;
    public const int MaxRetentionDays = 365;

    public bool Enabled { get; private set; }

    public int IntervalMinutes { get; private set; } = DefaultIntervalMinutes;

    public int RetentionDays { get; private set; } = DefaultRetentionDays;

    private LocationSettings()
    {
    }

    /// <summary>What applies until an administrator saves something. Not stored.</summary>
    public static LocationSettings Defaults() => new();

    public static LocationSettings Create(bool enabled, int intervalMinutes, int retentionDays)
    {
        var settings = new LocationSettings();
        settings.Apply(enabled, intervalMinutes, retentionDays);
        return settings;
    }

    public void Update(bool enabled, int intervalMinutes, int retentionDays)
    {
        Apply(enabled, intervalMinutes, retentionDays);
        MarkUpdated();
    }

    /// <summary>Whether an interval is one an agent may be told to use. Shared with the per-host override.</summary>
    public static bool IsValidInterval(int minutes) => minutes is >= MinIntervalMinutes and <= MaxIntervalMinutes;

    private void Apply(bool enabled, int intervalMinutes, int retentionDays)
    {
        if (!IsValidInterval(intervalMinutes))
        {
            throw new DomainException($"The interval must be between {MinIntervalMinutes} and {MaxIntervalMinutes} minutes.");
        }

        if (retentionDays is < MinRetentionDays or > MaxRetentionDays)
        {
            throw new DomainException($"Retention must be between {MinRetentionDays} and {MaxRetentionDays} days.");
        }

        Enabled = enabled;
        IntervalMinutes = intervalMinutes;
        RetentionDays = retentionDays;
    }
}
