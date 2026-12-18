using System.Text.RegularExpressions;
using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>An administrator's documented exclusion for the matched versions of one confirmed
/// product. A new version or a mapping repoint requires a fresh decision. Older decisions without
/// product and version evidence stay visible for review.</summary>
public class CveNotAffected : BaseEntity
{
    public const int MaxReasonLength = 1000;
    public const int MaxDecidedByLength = 256;

    private static readonly Regex CveIdShape = new(@"^CVE-\d{4}-\d{4,}$", RegexOptions.Compiled);

    public Guid CpeMappingId { get; private set; }

    /// <summary>The CVE, upper case, as NVD and CISA write it.</summary>
    public string CveId { get; private set; } = string.Empty;

    /// <summary>Why it does not apply, in the administrator's words. Required: the next person to see a CVE missing from
    /// a product needs to know it was a decision and what it rested on.</summary>
    public string Reason { get; private set; } = string.Empty;

    /// <summary>Who decided, from the admin session.</summary>
    public string DecidedBy { get; private set; } = string.Empty;

    public string? Vendor { get; private set; }
    public string? Product { get; private set; }
    public string[]? Versions { get; private set; }

    public void Bind(CpeMapping mapping, IEnumerable<string> versions)
    {
        if (mapping.Id != CpeMappingId) throw new DomainException("The decision belongs to a different product.");
        Vendor = mapping.Vendor;
        Product = mapping.Product;
        Versions = versions.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    public bool AppliesTo(CpeMapping mapping, string version) => mapping.IsAssessable && mapping.Id == CpeMappingId &&
        mapping.Vendor == Vendor && mapping.Product == Product && Versions?.Contains(version, StringComparer.Ordinal) == true;

    private CveNotAffected()
    {
    }

    public static CveNotAffected Record(Guid cpeMappingId, string cveId, string reason, string decidedBy)
    {
        if (cpeMappingId == Guid.Empty)
        {
            throw new DomainException("A not-affected decision needs a CPE mapping.");
        }

        var cve = (cveId ?? string.Empty).Trim().ToUpperInvariant();
        if (!IsCveId(cve))
        {
            throw new DomainException($"'{cveId}' is not a CVE id.");
        }

        var why = (reason ?? string.Empty).Trim();
        if (why.Length == 0 || why.Length > MaxReasonLength)
        {
            throw new DomainException($"Say why the CVE does not apply, in at most {MaxReasonLength} characters.");
        }

        var who = (decidedBy ?? string.Empty).Trim();
        if (who.Length == 0)
        {
            throw new DomainException("A not-affected decision needs the name of who made it.");
        }

        return new CveNotAffected
        {
            CpeMappingId = cpeMappingId,
            CveId = cve,
            Reason = why,
            DecidedBy = who.Length > MaxDecidedByLength ? who[..MaxDecidedByLength] : who,
        };
    }

    /// <summary>Whether <paramref name="cveId"/> has a CVE id's shape, upper case.</summary>
    public static bool IsCveId(string? cveId) => cveId is not null && CveIdShape.IsMatch(cveId);
}
