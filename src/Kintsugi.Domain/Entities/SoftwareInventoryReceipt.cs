using System.Text.Json;

namespace Kintsugi.Domain.Entities;

/// <summary>A copy observed beside the primary installation. Never supplies patch instructions.</summary>
public sealed record ReportedApplicationVersion(string Name, string Version, bool PerUser = false);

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

    public void RecordOperatingSystem(DateTimeOffset? at) => OperatingSystemUtc = at;

    public void Record(DateTimeOffset now, bool applicationsComplete, bool? packagesComplete,
        IReadOnlyList<ReportedApplicationVersion>? additionalVersions = null, bool? allUserProfilesScanned = null)
    {
        ApplicationsComplete = applicationsComplete;
        if (applicationsComplete)
        {
            ApplicationsUtc = now;
            AdditionalVersionsJson = additionalVersions is { Count: > 0 } ? JsonSerializer.Serialize(additionalVersions) : null;
            AllUserProfilesScanned = allUserProfilesScanned;
        }
        if (packagesComplete is { } complete)
        {
            PackagesComplete = complete;
            if (complete) PackagesUtc = now;
        }
    }
}
