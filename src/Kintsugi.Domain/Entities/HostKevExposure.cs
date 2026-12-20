using Kintsugi.Domain.Common;

namespace Kintsugi.Domain.Entities;

/// <summary>Identity of the offer on the device. Re-reading it does not renew its timestamp.</summary>
public sealed record FrameworkUpdate(Guid UpdateId, string SubjectKey, DateTimeOffset ReportedUtc);

public sealed record KevProductEvidence(string Product, string Version, string? Source,
    string? SubjectKey, Guid? MappingId, bool OperatingSystem, string? FixedVersion, string? Kb,
    bool PerUser = false, bool Held = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool SignedUserCopy = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    FrameworkUpdate? FrameworkOffer = null,
    // A browser version a running process held after a newer one was staged. Closed only by a complete read.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    bool RunningBrowser = false)
{
    public static bool IsPackageSource(string? source) => source is "osv" or "osv-observed";
}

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

    // Agent evidence can resolve a Framework offer for one reading. Retain the
    // original server observation and clock if proof expires or is contradicted.
    public DateTimeOffset? FrameworkConfirmedUtc { get; private set; }

    public void ConfirmFrameworkForReading(DateTimeOffset generation) => FrameworkConfirmedUtc = generation;

    public string? Product { get; private set; }
    public string? InstalledVersion { get; private set; }
    public string? EvidenceSource { get; private set; }
    public string? FixedVersion { get; private set; }
    public string? Kb { get; private set; }
    // One clock per host/CVE, retaining all the contributing installations for investigation.
    public string? ProductsJson { get; private set; }

    public bool HasSignedUserCopy() => ProductsJson != null &&
        System.Text.Json.JsonSerializer.Deserialize<KevProductEvidence[]>(ProductsJson)?.Any(p => p.SignedUserCopy) == true;

    private HostKevExposure()
    {
    }

    public static HostKevExposure Create(Guid hostId, string cve, DateTimeOffset now) =>
        new() { HostId = hostId, Cve = cve.ToUpperInvariant(), FirstSeenUtc = now, LastSeenUtc = now };

    public void Seen(DateTimeOffset now, string product, string version, DateTimeOffset? firstSeen = null,
        string? evidenceSource = null, string? fixedVersion = null, string? kb = null,
        IReadOnlyList<KevProductEvidence>? products = null)
    {
        if (firstSeen is { } first && first < FirstSeenUtc) FirstSeenUtc = first;
        LastSeenUtc = now;
        FrameworkConfirmedUtc = null;
        EvidenceSource = evidenceSource;
        FixedVersion = fixedVersion;
        Kb = kb;
        ProductsJson = products == null ? null : System.Text.Json.JsonSerializer.Serialize(products);
        Product = product;
        InstalledVersion = version;
    }
}
