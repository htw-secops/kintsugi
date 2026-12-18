using MediatR;

namespace Kintsugi.Application.Vulnerabilities.Queries.GetCveImpact;

/// <summary>Every CVE CISA listed in the last <paramref name="Days"/> days, each with the same yes or no the single check gives.</summary>
public record GetCveImpactListQuery(int Days = GetCveImpactListQuery.DefaultDays) : IRequest<CveImpactListDto>
{
    public const int DefaultDays = 14;
    public const int MaxDays = 60;
    public const int MaxRows = 200;
}

public record CveImpactListDto(IReadOnlyList<CveImpactListItemDto> Items, int Days);

/// <param name="Reason">One line for the verdict: the first thing missing for an assumed yes, or how many things matched.</param>
/// <param name="ListedBy">Which exploited-CVE lists name it: <c>CISA</c>, <c>VulnCheck</c>, or both.</param>
/// <param name="FoundOn">Where it was found on this fleet: application, operating_system, package or a CrowdStrike source.</param>
public record CveImpactListItemDto(
    string CveId,
    bool Impacted,
    string Basis,
    string Reason,
    string? Vendor,
    string? Product,
    string? Name,
    DateTimeOffset? ListedUtc,
    double? CvssBaseScore,
    IReadOnlyList<string> FoundOn,
    IReadOnlyList<string> ListedBy);
