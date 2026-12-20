using System.Text.Json;

namespace Kintsugi.Domain.Entities;

/// <summary>A copy observed beside the primary installation. Never supplies patch instructions.
/// <see cref="Running"/>: a browser version a running process still holds after a newer one was staged
/// (the Windows agent's <c>browser_probe::stale_running</c>). Its absence proves a restart only when the
/// receipt's <see cref="SoftwareInventoryReceipt.RunningBrowsersComplete"/> is true.</summary>
public sealed record ReportedApplicationVersion(string Name, string Version, bool PerUser = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Publisher = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool Running = false);

/// <summary>The observation belongs to this exact per-user copy. Older reports
/// without an individual timestamp use the oldest time in the batch.</summary>
public sealed record RecentProfileVersion(string Name, string Version, DateTimeOffset? ObservedUtc = null);

/// <summary>Observation from a previously loaded Windows profile. It cannot certify a removal,
/// start an upgrade, or refresh the live inventory. No account identifiers leave the agent.</summary>
public sealed record RecentUserProfileInventory(string OperatingSystemVersionId, DateTimeOffset OldestObservedUtc,
    bool AllProfilesCovered, IReadOnlyList<RecentProfileVersion> Applications);

/// <summary>Windows Store or System signed package family for an independently reported
/// application. No certificate subject, account, installation path or patch capability.</summary>
public sealed record WindowsPackageFamily(string Name, string Version, bool? PerUser, string Family)
{
    // PackageFullName and PackageFamilyName are different Windows identities. Do
    // not infer a family from a display name, a clipped table column or a resource.
    public static bool Matches(string? name, string? version, string? family)
    {
        if (name is not { Length: >= 3 and <= 50 } || family is not { Length: >= 17 and <= 64 } ||
            family[^14] != '_' || version is not { Length: >= 7 and <= 23 } ||
            version.Split('.') is not { Length: 4 } parts ||
            !parts.All(s => s.Length is > 0 and <= 5 && s.All(char.IsAsciiDigit) &&
                ushort.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _)))
            return false;
        if (name.Equals("Microsoft Store", StringComparison.OrdinalIgnoreCase))
            return family.Equals("Microsoft.WindowsStore_8wekyb3d8bbwe", StringComparison.OrdinalIgnoreCase);
        return name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-') &&
            name.Equals(family[..^14], StringComparison.OrdinalIgnoreCase) &&
            family[^13..].All(c => char.IsAscii(c) && "0123456789abcdefghjkmnpqrstvwxyz".Contains(char.ToLowerInvariant(c)));
    }

    public static string? FromWinget(string name, string version, string identifier)
    {
        if (identifier.Length > 102 || !identifier.StartsWith(@"MSIX\", StringComparison.OrdinalIgnoreCase) ||
            identifier[5..].Split('_') is not [var package, var build, "x86" or "x64" or "arm" or "arm64" or "neutral", "", var id] ||
            version != build) return null;
        var family = package + "_" + id;
        return Matches(name, version, family) ? family.ToLowerInvariant() : null;
    }
}
/// <summary>Disputes apply only to the primary row on this receipt. An absent
/// family on an older client differs from a family rejected for that title.
/// SignedUserCopies describes other installed versions for reporting only.</summary>
public sealed record WindowsPackageInventory(bool Complete, IReadOnlyList<WindowsPackageFamily> Families,
    IReadOnlyList<string>? InstallerCodes = null, IReadOnlyList<string>? DisputedTitles = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<WindowsPackageFamily>? SignedUserCopies = null);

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
    /// <summary>The agent listed and read every running browser process for this application report.
    /// Null (an older agent, a failed read or an incomplete report) is unknown, never "nothing running".</summary>
    public bool? RunningBrowsersComplete { get; private set; }
    public bool? IisWebServerInstalled { get; private set; }
    // An older server can advance OperatingSystemUtc without knowing any of the new
    // fields. A mismatched timestamp invalidates them even after the server upgrades again.
    public DateTimeOffset? OperatingSystemEvidenceUtc { get; private set; }
    public bool HasCurrentRegistration() => OperatingSystemUtc != null && OperatingSystemEvidenceUtc == OperatingSystemUtc;
    public string? RecentProfilesJson { get; private set; }
    public string? WindowsPackagesJson { get; private set; }
    public DateTimeOffset? LegacyPackagesUtc { get; private set; }
    // Only the last successful scan can bind retained package rows to its release.
    // PackagesUtc survives a legacy replacement for audit and cannot do this alone.
    public DateTimeOffset? RetainedPackagesUtc { get; private set; }
    public string? AdditionalVersionsJson { get; private set; }

    public IReadOnlyList<ReportedApplicationVersion> AdditionalVersions() => AdditionalVersionsJson == null ? [] :
        JsonSerializer.Deserialize<ReportedApplicationVersion[]>(AdditionalVersionsJson) ?? [];

    private sealed record ProfileReceipt(long ReceivedMicroseconds, RecentUserProfileInventory Inventory);
    private sealed record WindowsReceipt(long ReceivedMicroseconds, WindowsPackageInventory Inventory);

    public WindowsPackageInventory? WindowsPackages()
    {
        if (WindowsPackagesJson == null || ApplicationsUtc is not { } at || !HasCurrentRegistration()) return null;
        var receipt = JsonSerializer.Deserialize<WindowsReceipt>(WindowsPackagesJson);
        return receipt?.ReceivedMicroseconds == at.UtcTicks / TimeSpan.TicksPerMicrosecond ? receipt.Inventory : null;
    }

    public RecentUserProfileInventory? RecentProfiles()
    {
        if (RecentProfilesJson == null || ApplicationsUtc is not { } at || !HasCurrentRegistration()) return null;
        var receipt = JsonSerializer.Deserialize<ProfileReceipt>(RecentProfilesJson);
        return receipt?.ReceivedMicroseconds == at.UtcTicks / TimeSpan.TicksPerMicrosecond ? receipt.Inventory : null;
    }

    private SoftwareInventoryReceipt() { }

    public SoftwareInventoryReceipt(Guid hostId) => HostId = hostId;

    public void RecordOperatingSystem(DateTimeOffset? at, bool systemChanged = false, bool? iisWebServerInstalled = null)
    {
        if (at == null || !HasCurrentRegistration())
        {
            LegacyPackagesUtc = null;
            RetainedPackagesUtc = null;
            RecentProfilesJson = null;
            WindowsPackagesJson = null;
        }
        OperatingSystemEvidenceUtc = OperatingSystemUtc = at;
        IisWebServerInstalled = at == null ? null : iisWebServerInstalled;
        if (!systemChanged) return;

        // Registration and application inventory are separate requests. Never interpret an
        // earlier installation list against the new platform or distribution in between.
        ApplicationsUtc = PackagesUtc = null;
        ApplicationsComplete = PackagesComplete = AllUserProfilesScanned = RunningBrowsersComplete = null;
        AdditionalVersionsJson = null;
        RecentProfilesJson = null;
        WindowsPackagesJson = null;
        LegacyPackagesUtc = null;
        RetainedPackagesUtc = null;
    }

    public void Record(DateTimeOffset now, bool applicationsComplete, PackageScan packages = PackageScan.Omitted,
        IReadOnlyList<ReportedApplicationVersion>? additionalVersions = null, bool? allUserProfilesScanned = null,
        RecentUserProfileInventory? recentProfiles = null, WindowsPackageInventory? windowsPackages = null,
        bool? runningBrowsersComplete = null)
    {
        ApplicationsComplete = applicationsComplete;
        RecentProfilesJson = applicationsComplete && allUserProfilesScanned == false && recentProfiles != null && HasCurrentRegistration()
            ? JsonSerializer.Serialize(new ProfileReceipt(now.UtcTicks / TimeSpan.TicksPerMicrosecond, recentProfiles)) : null;
        if (applicationsComplete)
        {
            ApplicationsUtc = now;
            WindowsPackagesJson = windowsPackages != null && HasCurrentRegistration()
                ? JsonSerializer.Serialize(new WindowsReceipt(now.UtcTicks / TimeSpan.TicksPerMicrosecond, windowsPackages)) : null;
            AdditionalVersionsJson = additionalVersions is { Count: > 0 } ? JsonSerializer.Serialize(additionalVersions) : null;
            AllUserProfilesScanned = allUserProfilesScanned;
            RunningBrowsersComplete = runningBrowsersComplete == true ? true : null;
        }
        if (packages == PackageScan.Omitted) return;
        RetainedPackagesUtc = packages == PackageScan.Incomplete && HasCurrentRegistration()
            ? PackagesComplete switch { true => PackagesUtc, false => RetainedPackagesUtc, null => null }
            : null;
        // A downgrade after an attested scan must not present a weaker scan as a
        // continuation of that evidence. Keep the original complete timestamp for audit.
        LegacyPackagesUtc = packages == PackageScan.Legacy && PackagesUtc == null && HasCurrentRegistration() ? now : null;
        PackagesComplete = packages switch
        {
            PackageScan.Complete => true,
            PackageScan.Incomplete => false,
            _ => null
        };
        if (packages == PackageScan.Complete) PackagesUtc = now;
    }
}
