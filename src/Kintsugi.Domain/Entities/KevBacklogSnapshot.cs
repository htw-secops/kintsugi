using Kintsugi.Domain.Common;

namespace Kintsugi.Domain.Entities;

/// <summary>A frozen daily reading under one detection policy. Legacy releases use a separate table.</summary>
public class KevBacklogSnapshot : BaseEntity
{
    /// <summary>Midnight UTC of the day it describes. Unique within the policy and assessment method.</summary>
    public DateTimeOffset SnapshotDateUtc { get; private set; }

    /// <summary>Devices with at least one exploited CVE open: within target plus overdue.</summary>
    public int DevicesOpen { get; private set; }
    public KevCoverage? Coverage { get; private set; }
    public DateTimeOffset? SourceSyncedAtUtc { get; private set; }

    public int DevicesWithinTarget { get; private set; }

    public int DevicesOverdue { get; private set; }

    public const string NativeBasis = "kintsugi-detection-48h-v1";
    // The public clock policy is stable. Qualify only the stored series so the
    // existing (Basis, SnapshotDateUtc) key preserves both points on a switch
    // day. The previous binary still reads and writes the unsuffixed series.
    public const string CurrentSeries = NativeBasis + "/" + KevCoverage.Version;
    public string Basis { get; private set; } = CurrentSeries;
    public int DevicesDueWithin24Hours { get; private set; }

    /// <summary>Overdue devices not seen for 7 days or more: patching cannot reach them while they are off.</summary>
    public int OverdueNotSeen7Days { get; private set; }

    /// <summary>The open exploited CVE on the most devices that day, with how many.</summary>
    public string? TopCveId { get; private set; }

    public int TopCveDevices { get; private set; }

    public const int MaxCveIdLength = 32;

    private KevBacklogSnapshot()
    {
    }

    public static KevBacklogSnapshot Record(
        DateTimeOffset dateUtc,
        int devicesOpen,
        int devicesWithinTarget,
        int devicesOverdue,
        int devicesDueWithin24Hours,
        int overdueNotSeen7Days,
        string? topCveId,
        int topCveDevices, KevCoverage? coverage = null, DateTimeOffset? sourceSyncedAtUtc = null) =>
        new()
        {
            SnapshotDateUtc = new DateTimeOffset(dateUtc.UtcDateTime.Date, TimeSpan.Zero),
            DevicesOpen = devicesOpen,
            Coverage = coverage,
            SourceSyncedAtUtc = sourceSyncedAtUtc,
            DevicesWithinTarget = devicesWithinTarget,
            DevicesOverdue = devicesOverdue,
            DevicesDueWithin24Hours = devicesDueWithin24Hours,
            OverdueNotSeen7Days = overdueNotSeen7Days,
            TopCveId = topCveId is { Length: > MaxCveIdLength } ? topCveId[..MaxCveIdLength] : topCveId,
            TopCveDevices = topCveDevices,
        };
}
