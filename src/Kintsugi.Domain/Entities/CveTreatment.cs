using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// What is being done about one exploited CVE that is open on the fleet: who is accountable, by when it should be fixed,
/// and what protects the devices until then. One per CVE, set by an administrator.
/// </summary>
/// <remarks>
/// Kintsugi knows a CVE is open and how old it is, but not who answers for it or what holds it off in the meantime, and a
/// customer or auditor asks for exactly those. It changes nothing about patching or about the counts: the same CVE stays
/// open until the match goes away. It is per CVE, not per device, because the owner and the control are decisions about
/// the vulnerability; the devices it reaches change with every inventory report.
/// </remarks>
public class CveTreatment : BaseEntity
{
    public const int MaxOwnerLength = 200;
    public const int MaxInterimControlLength = 1000;
    public const int MaxUpdatedByLength = 256;

    /// <summary>The CVE, upper case.</summary>
    public string CveId { get; private set; } = string.Empty;

    /// <summary>Who is accountable: a name or a role, in the administrator's words.</summary>
    public string Owner { get; private set; } = string.Empty;

    /// <summary>The day it should be fixed by. Null when none has been agreed.</summary>
    public DateOnly? TargetDate { get; private set; }

    /// <summary>What protects the devices until it is fixed. Null when there is none to state.</summary>
    public string? InterimControl { get; private set; }

    /// <summary>Who last changed it, from the admin session.</summary>
    public string UpdatedBy { get; private set; } = string.Empty;

    public DateTimeOffset UpdatedUtc { get; private set; }

    private CveTreatment()
    {
    }

    public static CveTreatment Record(string cveId, string owner, DateOnly? targetDate, string? interimControl, string updatedBy, DateTimeOffset now)
    {
        var cve = (cveId ?? string.Empty).Trim().ToUpperInvariant();
        if (!CveNotAffected.IsCveId(cve))
        {
            throw new DomainException($"'{cveId}' is not a CVE id.");
        }

        var treatment = new CveTreatment { CveId = cve };
        treatment.Apply(owner, targetDate, interimControl, updatedBy, now);
        return treatment;
    }

    public void Apply(string owner, DateOnly? targetDate, string? interimControl, string updatedBy, DateTimeOffset now)
    {
        var who = (owner ?? string.Empty).Trim();
        if (who.Length == 0 || who.Length > MaxOwnerLength)
        {
            throw new DomainException($"Name who is accountable, in at most {MaxOwnerLength} characters.");
        }

        var control = string.IsNullOrWhiteSpace(interimControl) ? null : interimControl.Trim();
        if (control is { Length: > MaxInterimControlLength })
        {
            throw new DomainException($"Describe the interim control in at most {MaxInterimControlLength} characters.");
        }

        var by = (updatedBy ?? string.Empty).Trim();
        if (by.Length == 0)
        {
            throw new DomainException("A change needs the name of who made it.");
        }

        Owner = who;
        TargetDate = targetDate;
        InterimControl = control;
        UpdatedBy = by.Length > MaxUpdatedByLength ? by[..MaxUpdatedByLength] : by;
        UpdatedUtc = now;
    }
}
