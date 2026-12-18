using System.Text.Json;

namespace Kintsugi.Domain.Entities;

/// <summary>A copy observed beside the primary installation. Never supplies patch instructions.</summary>
public sealed record ReportedApplicationVersion(string Name, string Version, bool PerUser = false);

/// <summary>An applications-only update has no bearing on the previous package scan.
/// Older inventories can populate the ordinary package list but do not certify its completeness.</summary>
public enum PackageScan { Omitted, Legacy, Incomplete, Complete }

/// <summary>Server receipt times for each inventory. A successful heartbeat cannot renew either one.</summary>
public sealed class SoftwareInventoryReceipt
{
    public Guid HostId { get; private set; }
    public DateTimeOffset? OperatingSystemUtc { get; private set; }
    public DateTimeOffset? ApplicationsUtc { get; private set; }
    public DateTimeOffset? PackagesUtc { get; private set; }
    public bool? ApplicationsComplete { get; private set; }
    public bool? PackagesComplete { get; private set; }
    public bool? AllUserProfilesScanned { get; private set; }
    public string? AdditionalVersionsJson { get; private set; }

    public IReadOnlyList<ReportedApplicationVersion> AdditionalVersions() => AdditionalVersionsJson == null ? [] :
        JsonSerializer.Deserialize<ReportedApplicationVersion[]>(AdditionalVersionsJson) ?? [];

    private SoftwareInventoryReceipt() { }

    public SoftwareInventoryReceipt(Guid hostId) => HostId = hostId;

    public void RecordOperatingSystem(DateTimeOffset? at, bool systemChanged = false)
    {
        OperatingSystemUtc = at;
        if (!systemChanged) return;

        // Registration and application inventory are separate requests. Never interpret an
        // earlier installation list against the new platform or distribution in between.
        ApplicationsUtc = PackagesUtc = null;
        ApplicationsComplete = PackagesComplete = AllUserProfilesScanned = null;
        AdditionalVersionsJson = null;
    }

    public void Record(DateTimeOffset now, bool applicationsComplete, PackageScan packages = PackageScan.Omitted,
        IReadOnlyList<ReportedApplicationVersion>? additionalVersions = null, bool? allUserProfilesScanned = null)
    {
        ApplicationsComplete = applicationsComplete;
        if (applicationsComplete)
        {
            ApplicationsUtc = now;
            AdditionalVersionsJson = additionalVersions is { Count: > 0 } ? JsonSerializer.Serialize(additionalVersions) : null;
            AllUserProfilesScanned = allUserProfilesScanned;
        }
        if (packages == PackageScan.Omitted) return;
        PackagesComplete = packages switch
        {
            PackageScan.Complete => true,
            PackageScan.Incomplete => false,
            _ => null
        };
        if (packages == PackageScan.Complete) PackagesUtc = now;
    }
}
