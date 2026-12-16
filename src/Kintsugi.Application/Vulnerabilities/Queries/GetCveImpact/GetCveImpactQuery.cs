using MediatR;

namespace Kintsugi.Application.Vulnerabilities.Queries.GetCveImpact;

/// <summary>"Are we impacted by this CVE?" Answers yes or no. A "no" is only given when Kintsugi can prove it; any doubt is a yes.</summary>
public record GetCveImpactQuery(string CveId) : IRequest<CveImpactDto>;

/// <param name="Impacted">The verdict. False only when <see cref="Basis"/> is <see cref="CveImpactBasis.Checked"/>.</param>
/// <param name="Basis">How solid the verdict is: confirmed (a real match), assumed (a yes because a "no" cannot be proved), or
/// checked (a no, with every condition met).</param>
/// <param name="Headline">One sentence for the verdict.</param>
/// <param name="Reasons">Why a yes is only assumed, one per missing condition. Empty for a confirmed or checked verdict.</param>
/// <param name="RequiredAction">CISA's own required action, when the CVE is on its list.</param>
public record CveImpactDto(
    string CveId,
    bool Impacted,
    string Basis,
    string Headline,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<ImpactEvidenceDto> Evidence,
    IReadOnlyList<ImpactFixDto> Fixes,
    string? RequiredAction,
    CveImpactFactsDto Facts);

/// <param name="Result"><see cref="ImpactEvidenceResult"/>.</param>
public record ImpactEvidenceDto(string Source, string Result, string Detail);

public record ImpactFixDto(string Name, string Version, int HostCount, string Kind);

public record CveImpactFactsDto(
    double? CvssBaseScore,
    string? CvssSeverity,
    bool KnownExploited,
    DateTimeOffset? KevDateAddedUtc,
    DateTimeOffset? FirstSeenUtc,
    string? Vendor,
    string? Product,
    string? Name,
    string? Summary);

public static class CveImpactBasis
{
    public const string Confirmed = "confirmed";
    public const string Assumed = "assumed";
    public const string Checked = "checked";
}

public static class ImpactEvidenceResult
{
    public const string Found = "found";
    public const string Clear = "clear";
    public const string NotVisible = "not_visible";
}
