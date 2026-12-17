using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Vulnerabilities.Queries.GetCveImpact;

public class GetCveImpactListQueryHandler : IRequestHandler<GetCveImpactListQuery, CveImpactListDto>
{
    private readonly IVulnerabilityRepository _vulnerabilities;
    private readonly IKevFindingRepository _falconFindings;
    private readonly TimeProvider _time;

    public GetCveImpactListQueryHandler(
        IVulnerabilityRepository vulnerabilities, IKevFindingRepository falconFindings, TimeProvider time)
    {
        _vulnerabilities = vulnerabilities;
        _falconFindings = falconFindings;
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

        // Read once for every row, narrowed to these CVE ids and not to CISA's flag: a CVE only VulnCheck lists
        // must be found too, or it would be answered "Not impacted".
        var found = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
        void Found(string cve, string source)
        {
            if (!found.TryGetValue(cve, out var set))
            {
                found[cve] = set = new SortedSet<string>(StringComparer.Ordinal);
            }

            set.Add(source);
        }

        foreach (var m in await _vulnerabilities.GetFleetCveSourcesAsync(rows.Select(r => r.CveId).ToList(), cancellationToken)) Found(m.CveId, m.Source);
        foreach (var f in await _falconFindings.GetAllReadOnlyAsync(cancellationToken))
        {
            if (f.State != KevFindingState.StaleDuplicate)
            {
                Found(f.Cve, f.Source);
            }
        }

        var mappings = await _vulnerabilities.GetMappingsAsync(cancellationToken);
        var summaries = await _vulnerabilities.GetAssessmentSummariesAsync(cancellationToken);

        var items = rows.Select(row =>
        {
            var sources = found.TryGetValue(row.CveId, out var set) ? set.ToList() : new List<string>();
            var outcome = ImpactRule.Assess(
                new ImpactRule.Input(true, row.CvssBaseScore is not null, row.Vendor, row.Product, row.FirstSeenUtc, sources.Count > 0),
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
                [.. row.CisaAddedUtc is null ? Array.Empty<string>() : ["CISA"], .. row.VulnCheckAddedUtc is null ? Array.Empty<string>() : ["VulnCheck"]]);
        })
        // Worst first: confirmed, then assumed, then the proved nos. Newest first within each.
        .OrderBy(i => i.Basis switch { CveImpactBasis.Confirmed => 0, CveImpactBasis.Assumed => 1, _ => 2 })
        .ThenByDescending(i => i.ListedUtc)
        .ThenBy(i => i.CveId, StringComparer.Ordinal)
        .ToList();

        return new CveImpactListDto(items, days);
    }
}
