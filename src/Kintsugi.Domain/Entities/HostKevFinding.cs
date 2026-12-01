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
    public string? SourceHostname { get; private set; }
    public KevFindingState State { get; private set; }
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
        string? deviceId, string? sourceHostname, DateTimeOffset now)
    {
        HostId = hostId;
        State = state;
        Cve = Cut(cve, MaxFieldLength)!;
        Kb = kb;
        Remediation = Cut(remediation, MaxTextLength);
        DeviceId = Cut(deviceId, MaxFieldLength);
        SourceHostname = Cut(sourceHostname, MaxFieldLength);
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
