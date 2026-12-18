using Kintsugi.Domain.Common;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// One known-exploited (CISA KEV) CVE that Kintsugi's own assessment finds open on a device: the NIST-based
/// mapping, with no third-party scanner. It exists to remember <see cref="FirstSeenUtc"/>, the day Kintsugi first
/// saw the CVE open on that device, which the assessment itself does not keep. A row is removed when the CVE closes.
/// </summary>
public class HostKevExposure : BaseEntity
{
    public Guid HostId { get; private set; }
    public string Cve { get; private set; } = default!;
    public DateTimeOffset FirstSeenUtc { get; private set; }
    public DateTimeOffset LastSeenUtc { get; private set; }

    public string? Product { get; private set; }
    public string? InstalledVersion { get; private set; }

    private HostKevExposure()
    {
    }

    public static HostKevExposure Create(Guid hostId, string cve, DateTimeOffset now) =>
        new() { HostId = hostId, Cve = cve.ToUpperInvariant(), FirstSeenUtc = now, LastSeenUtc = now };

    public void Seen(DateTimeOffset now, string product, string version)
    {
        LastSeenUtc = now;
        Product = product;
        InstalledVersion = version;
    }
}
