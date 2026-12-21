using System.Security.Cryptography;
using System.Text;

namespace Kintsugi.Domain.Entities;

/// <summary>The earliest open detection belongs to the managed device. A host record can disappear
/// between two inventories. Keep only a fingerprint, CVE and timestamps across that gap.</summary>
public sealed class KevDeviceClock
{
    public string DeviceKey { get; private set; } = default!;
    public string Cve { get; private set; } = default!;
    public DateTimeOffset FirstSeenUtc { get; private set; }
    public DateTimeOffset LastManagedUtc { get; private set; }

    private KevDeviceClock() { }

    public KevDeviceClock(string deviceKey, string cve, DateTimeOffset firstSeenUtc, DateTimeOffset now)
    {
        DeviceKey = deviceKey;
        Cve = cve;
        FirstSeenUtc = firstSeenUtc;
        LastManagedUtc = now;
    }

    public void Observe(DateTimeOffset firstSeenUtc, DateTimeOffset now)
    {
        if (firstSeenUtc < FirstSeenUtc) FirstSeenUtc = firstSeenUtc;
        LastManagedUtc = now;
    }

    public static string Key(string serial) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(AssetRecord.NormalizeSerial(serial))));
}
