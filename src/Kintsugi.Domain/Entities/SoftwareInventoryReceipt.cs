using System.Text.Json;

namespace Kintsugi.Domain.Entities;

/// <summary>A copy observed beside the primary installation. Never supplies patch instructions.</summary>
public sealed record ReportedApplicationVersion(string Name, string Version, bool PerUser = false);

/// <summary>Observation from a previously loaded Windows profile. It cannot certify a removal,
/// start an upgrade, or refresh the live inventory. No account identifiers leave the agent.</summary>
public sealed record RecentUserProfileInventory(string OperatingSystemVersionId, DateTimeOffset OldestObservedUtc,
    bool AllProfilesCovered, IReadOnlyList<ReportedApplicationVersion> Applications);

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
    public bool? IisWebServerInstalled { get; private set; }
    public string? RecentProfilesJson { get; private set; }
    public DateTimeOffset? LegacyPackagesUtc { get; private set; }
    public string? AdditionalVersionsJson { get; private set; }

    public IReadOnlyList<ReportedApplicationVersion> AdditionalVersions() => AdditionalVersionsJson == null ? [] :
        JsonSerializer.Deserialize<ReportedApplicationVersion[]>(AdditionalVersionsJson) ?? [];

    public RecentUserProfileInventory? RecentProfiles() => RecentProfilesJson == null ? null :
        JsonSerializer.Deserialize<RecentUserProfileInventory>(RecentProfilesJson);

    private SoftwareInventoryReceipt() { }

    public SoftwareInventoryReceipt(Guid hostId) => HostId = hostId;

    public void RecordOperatingSystem(DateTimeOffset? at, bool systemChanged = false, bool? iisWebServerInstalled = null)
    {
        OperatingSystemUtc = at;
        IisWebServerInstalled = at == null ? null : iisWebServerInstalled;
        if (at == null) RecentProfilesJson = null;
        if (!systemChanged) return;

        // Registration and application inventory are separate requests. Never interpret an
        // earlier installation list against the new platform or distribution in between.
        ApplicationsUtc = PackagesUtc = null;
        ApplicationsComplete = PackagesComplete = AllUserProfilesScanned = null;
        AdditionalVersionsJson = null;
        RecentProfilesJson = null;
        LegacyPackagesUtc = null;
    }

    public void Record(DateTimeOffset now, bool applicationsComplete, PackageScan packages = PackageScan.Omitted,
        IReadOnlyList<ReportedApplicationVersion>? additionalVersions = null, bool? allUserProfilesScanned = null,
        RecentUserProfileInventory? recentProfiles = null)
    {
        ApplicationsComplete = applicationsComplete;
        RecentProfilesJson = applicationsComplete && allUserProfilesScanned == false && recentProfiles != null
            ? JsonSerializer.Serialize(recentProfiles) : null;
        if (applicationsComplete)
        {
            ApplicationsUtc = now;
            AdditionalVersionsJson = additionalVersions is { Count: > 0 } ? JsonSerializer.Serialize(additionalVersions) : null;
            AllUserProfilesScanned = allUserProfilesScanned;
        }
        if (packages == PackageScan.Omitted) return;
        // A downgrade after an attested scan must not present a weaker scan as a
        // continuation of that evidence. Keep the original complete timestamp for audit.
        LegacyPackagesUtc = packages == PackageScan.Legacy && PackagesUtc == null ? now : null;
        PackagesComplete = packages switch
        {
            PackageScan.Complete => true,
            PackageScan.Incomplete => false,
            _ => null
        };
        if (packages == PackageScan.Complete) PackagesUtc = now;
    }
}
