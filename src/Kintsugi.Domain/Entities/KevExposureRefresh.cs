namespace Kintsugi.Domain.Entities;

/// <summary>A successful native assessment, including one with zero matches. The marker and exposures
/// are committed together. SyncedAtUtc is also the optimistic concurrency token for competing workers.</summary>
public sealed class KevExposureRefresh
{
    public int Id { get; private set; } = 1;
    public DateTimeOffset SyncedAtUtc { get; private set; }
    // A writer that understands signed user versions must acknowledge this
    // generation while any current or held finding depends on those versions.
    public DateTimeOffset? SignedUserCopiesUtc { get; private set; }
    public DateTimeOffset ValidUntilUtc { get; private set; }
    public int Findings { get; private set; }
    public KevCoverage? Coverage { get; private set; }

    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DeliveryLead = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan CatalogueMaxAge = TimeSpan.FromHours(3);

    public void Record(DateTimeOffset now, DateTimeOffset catalogueUtc, int findings, KevCoverage? coverage = null,
        DateTimeOffset? evidenceExpiresUtc = null, bool hasSignedUserCopies = false)
    {
        var expiry = now + 3 * Interval;
        SyncedAtUtc = now;
        SignedUserCopiesUtc = hasSignedUserCopies ? now : null;
        ValidUntilUtc = catalogueUtc + CatalogueMaxAge < expiry ? catalogueUtc + CatalogueMaxAge : expiry;
        if (evidenceExpiresUtc is { } until && until < ValidUntilUtc) ValidUntilUtc = until;
        Coverage = coverage;
        Findings = findings;
    }

    public bool IsCurrent(DateTimeOffset now) => SyncedAtUtc <= now && now < ValidUntilUtc;

    public bool WaitingForCatalogue(DateTimeOffset now, DateTimeOffset catalogueUtc) =>
        IsCurrent(now) && ValidUntilUtc - now <= DeliveryLead && catalogueUtc + CatalogueMaxAge == ValidUntilUtc;

    // Allow time for delivery. An early pass can reuse the previous catalogue
    // with only a few seconds left. Check for its replacement by that expiry.
    public DateTimeOffset NextDueUtc(DateTimeOffset? attemptedUtc = null)
    {
        var lifetime = ValidUntilUtc - SyncedAtUtc;
        if (lifetime > TimeSpan.Zero && lifetime < Interval - DeliveryLead) return ValidUntilUtc;
        var advance = TimeSpan.FromTicks(Math.Clamp((Interval + DeliveryLead - lifetime).Ticks, 0, DeliveryLead.Ticks));
        var due = SyncedAtUtc + (Interval - advance);
        // A pass with no replacement gets one more chance inside the delivery
        // window, then one at expiry. An expired marker never requests a retry.
        if (attemptedUtc is { } tried && tried >= due && IsCurrent(tried) && ValidUntilUtc - tried <= DeliveryLead)
            return ValidUntilUtc - tried > DeliveryLead / 2 ? tried + DeliveryLead / 2 : ValidUntilUtc;
        return due;
    }
}
