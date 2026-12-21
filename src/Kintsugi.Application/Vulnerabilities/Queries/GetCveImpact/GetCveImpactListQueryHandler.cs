using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Vulnerabilities.Queries.GetCveImpact;

public class GetCveImpactListQueryHandler : IRequestHandler<GetCveImpactListQuery, CveImpactListDto>
{
    private readonly IVulnerabilityRepository _vulnerabilities;
    private readonly TimeProvider _time;
    private readonly IKevExposureRepository _exposures;

    public GetCveImpactListQueryHandler(
        IVulnerabilityRepository vulnerabilities, TimeProvider time, IKevExposureRepository exposures)
    {
        _exposures = exposures;
        _vulnerabilities = vulnerabilities;
        _time = time;
    }

    public async Task<CveImpactListDto> Handle(GetCveImpactListQuery request, CancellationToken cancellationToken)
    {
        var days = Math.Clamp(request.Days, 1, GetCveImpactListQuery.MaxDays);
        var rows = await _vulnerabilities.GetKevAlertsAsync(
            _time.GetUtcNow().AddDays(-days), GetCveImpactListQuery.MaxRows, cancellationToken);
        if (rows.Count == 0)
        {
            return new CveImpactListDto(Array.Empty<CveImpactListItemDto>(), days);
        }

        var mappings = await _vulnerabilities.GetMappingsAsync(cancellationToken);
        var summaries = await _vulnerabilities.GetAssessmentSummariesAsync(cancellationToken);

        var fleet = await CurrentFleetMatches.ReadAsync(rows, _vulnerabilities, _exposures, _time, cancellationToken);
        var items = rows.Select(row =>
        {
            var sources = fleet.Sources[row.CveId].ToList();
            var outcome = ImpactRule.Assess(
                new ImpactRule.Input(true, row.CvssBaseScore is not null, row.Vendor, row.Product, row.FirstSeenUtc, sources.Count > 0, fleet.Complete),
                mappings, summaries);
            var reason = outcome.Basis switch
            {
                CveImpactBasis.Confirmed => $"Found on this fleet ({string.Join(", ", sources)}).",
                CveImpactBasis.Assumed => outcome.Reasons[0],
                _ => "Every affected product was checked. Nothing here runs an affected version.",
            };
            return new CveImpactListItemDto(
                row.CveId, outcome.Impacted, outcome.Basis, reason, row.Vendor, row.Product, row.Name, row.CisaAddedUtc ?? row.VulnCheckAddedUtc,
                row.CvssBaseScore, sources,
                [.. !row.IsCisa ? Array.Empty<string>() : ["CISA"], .. row.VulnCheckAddedUtc is null ? Array.Empty<string>() : ["VulnCheck"]]);
        })
        // Worst first: confirmed, then assumed, then the proved nos. Newest first within each.
        .OrderBy(i => i.Basis switch { CveImpactBasis.Confirmed => 0, CveImpactBasis.Assumed => 1, _ => 2 })
        .ThenByDescending(i => i.ListedUtc)
        .ThenBy(i => i.CveId, StringComparer.Ordinal)
        .ToList();

        return new CveImpactListDto(items, days);
    }
}
