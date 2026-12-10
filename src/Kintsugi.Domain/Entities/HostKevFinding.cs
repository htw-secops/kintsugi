using Kintsugi.Domain.Common;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// One open known-exploited (CISA KEV) finding that a vulnerability source reports for a device, as the
/// last sync saw it. The sync replaces the set each time, so a finding the source has closed disappears.
/// </summary>
/// <remarks>
/// <see cref="Remediation"/> is the source's free text, kept as it came; <see cref="Kb"/> is the one
/// strict match for "KB" and digits taken from it, or null (an application, or no fix yet).
/// <see cref="CompliantSinceUtc"/> is when the sync first saw the host COMPLIANT while this finding was open:
/// the grace period for the source to reassess runs from there.
/// </remarks>
public class HostKevFinding : BaseEntity
{
    public const int MaxTextLength = 1000;
    public const int MaxFieldLength = 128;

    public string Source { get; private set; } = default!;
    public string FindingId { get; private set; } = default!;
    public Guid? HostId { get; private set; }
    public string Cve { get; private set; } = default!;
    public string? Kb { get; private set; }
    public string? Remediation { get; private set; }
    public string? DeviceId { get; private set; }

    /// <summary>The affected product as the source names it ("Chrome Enterprise"); null for an OS finding.</summary>
    public string? Product { get; private set; }

    /// <summary>The product version the source found on the device.</summary>
    public string? InstalledVersion { get; private set; }

    /// <summary>The version that fixes it, read from the remediation text; null when none is named.</summary>
    public string? FixedVersion { get; private set; }

    /// <summary>The app Kintsugi acts on (<c>chrome</c> or <c>edge</c>) from an explicit name table, null for any
    /// other product, which is reported only.</summary>
    public string? AppKey { get; private set; }
    public string? SourceHostname { get; private set; }
    public KevFindingState State { get; private set; }
    /// <summary>When the source says it first found this on the device. Unlike <see cref="FirstSeenUtc"/>, which is only when
    /// this server's sync first saw it, this is the age a "open more than 14 days" rule needs. Null for rows synced before it was kept.</summary>
    public DateTimeOffset? FoundUtc { get; private set; }
    /// <summary>The source's own risk rating for the CVE (Falcon's ExPRT), upper-cased as it came; null when it sent none.
    /// Kept raw so the report decides what each word means.</summary>
    public string? ExprtRating { get; private set; }
    public DateTimeOffset FirstSeenUtc { get; private set; }
    public DateTimeOffset LastSeenUtc { get; private set; }
    public DateTimeOffset? CompliantSinceUtc { get; private set; }

    private HostKevFinding()
    {
    }

    public static HostKevFinding Create(string source, string findingId, DateTimeOffset now)
    {
        var finding = new HostKevFinding { Source = source, FindingId = findingId, FirstSeenUtc = now };
        return finding;
    }

    public void Refresh(
        Guid? hostId, KevFindingState state, string cve, string? kb, string? remediation,
        string? deviceId, string? sourceHostname, DateTimeOffset now,
        string? product = null, string? installedVersion = null, string? fixedVersion = null, string? appKey = null,
        DateTimeOffset? foundUtc = null, string? exprtRating = null)
    {
        FoundUtc = foundUtc ?? FoundUtc;
        ExprtRating = string.IsNullOrWhiteSpace(exprtRating) ? null : Cut(exprtRating.Trim().ToUpperInvariant(), 16);
        HostId = hostId;
        State = state;
        Cve = Cut(cve, MaxFieldLength)!;
        Kb = kb;
        Remediation = Cut(remediation, MaxTextLength);
        DeviceId = Cut(deviceId, MaxFieldLength);
        SourceHostname = Cut(sourceHostname, MaxFieldLength);
        Product = Cut(product, MaxFieldLength);
        InstalledVersion = Cut(installedVersion, 64);
        FixedVersion = Cut(fixedVersion, 64);
        AppKey = appKey;
        LastSeenUtc = now;
        if (state != KevFindingState.Open)
        {
            CompliantSinceUtc = null;
        }

        MarkUpdated();
    }

    /// <summary>Starts the grace clock when the host is COMPLIANT, and stops it when it is not.</summary>
    public void TrackCompliance(bool compliant, DateTimeOffset now)
    {
        CompliantSinceUtc = compliant ? CompliantSinceUtc ?? now : null;
    }

    private static string? Cut(string? value, int max) =>
        value is null ? null : (value.Length <= max ? value : value[..max]);
}
