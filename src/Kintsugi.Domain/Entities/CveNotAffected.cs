using System.Text.RegularExpressions;
using Kintsugi.Domain.Common;
using Kintsugi.Domain.Exceptions;

namespace Kintsugi.Domain.Entities;

/// <summary>
/// An administrator's decision that one CVE does not affect one product (a <see cref="CpeMapping"/>), at any version,
/// whatever NVD's search answers.
/// </summary>
/// <remarks>
/// <para>
/// NVD evaluates the version ranges and nothing here second-guesses them (see "Vulnerability assessment" in
/// src/CLAUDE.md). This is the one way round a wrong answer, and it is a person's call, made with a reason, like
/// confirming a mapping. It exists because NVD's own API matched CVE-2011-0609, a 2011 Flash Player bug whose record
/// limits Acrobat to 9.0-10.0.1, against every Acrobat version, the newest included. That one false match was the
/// fleet's only known-exploited finding: the KEV backlog could never reach zero, and the known-exploited pass forced
/// an Acrobat update every day for the wrong reason.
/// </para>
/// <para>
/// Per product, not per version, because what it corrects is a claim about the product. The assessment stage drops
/// the CVE from NVD's answer for every version of the mapping, and recording one deletes the matches it already
/// produced, so every count and screen reads the same rows as before (<c>vulnerability_matches</c>).
/// </para>
/// </remarks>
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
