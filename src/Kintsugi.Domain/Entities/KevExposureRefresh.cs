namespace Kintsugi.Domain.Entities;

/// <summary>A successful native assessment, including one with zero matches. The marker and exposures
/// are committed together. SyncedAtUtc is also the optimistic concurrency token for competing workers.</summary>
public sealed class KevExposureRefresh
{
    public int Id { get; private set; } = 1;
    public DateTimeOffset SyncedAtUtc { get; private set; }
    public DateTimeOffset ValidUntilUtc { get; private set; }
    public int Findings { get; private set; }
    public KevCoverage? Coverage { get; private set; }

    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan CatalogueMaxAge = TimeSpan.FromHours(3);

    public void Record(DateTimeOffset now, DateTimeOffset catalogueUtc, int findings, KevCoverage? coverage = null,
        DateTimeOffset? evidenceExpiresUtc = null)
    {
        var expiry = now + 3 * Interval;
        SyncedAtUtc = now;
        ValidUntilUtc = catalogueUtc + CatalogueMaxAge < expiry ? catalogueUtc + CatalogueMaxAge : expiry;
        if (evidenceExpiresUtc is { } until && until < ValidUntilUtc) ValidUntilUtc = until;
        Coverage = coverage;
        Findings = findings;
    }

    public bool IsCurrent(DateTimeOffset now) => SyncedAtUtc <= now && now < ValidUntilUtc;
}
