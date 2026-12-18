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

/// <param name="UpdateState">Whether Kintsugi knows of a newer version of this installed application: <c>available</c>,
/// <c>none</c> (every installation of it is current as far as Kintsugi's latest version goes: nothing to install yet, so
/// mitigate) or <c>unknown</c> (not researched, no match by name, or not an application). <c>none</c> says Kintsugi found
/// no newer version, not that the vendor has none.</param>
public record ImpactFixDto(string Name, string Version, int HostCount, string Kind, string UpdateState = ImpactUpdateState.Unknown);

public static class ImpactUpdateState
{
    public const string Available = "available";
    public const string None = "none";
    public const string Unknown = "unknown";
}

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
