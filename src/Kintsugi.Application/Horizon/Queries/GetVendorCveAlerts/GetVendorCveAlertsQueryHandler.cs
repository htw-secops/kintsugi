using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Horizon.Queries.GetVendorCveAlerts;

public class GetVendorCveAlertsQueryHandler : IRequestHandler<GetVendorCveAlertsQuery, VendorCveAlertsResponse>
{
    private readonly IVulnerabilityRepository _vulnerabilities;
    private readonly IKevFindingRepository _falconFindings;
    private readonly TimeProvider _time;

    public GetVendorCveAlertsQueryHandler(
        IVulnerabilityRepository vulnerabilities, IKevFindingRepository falconFindings, TimeProvider time)
    {
        _vulnerabilities = vulnerabilities;
        _falconFindings = falconFindings;
        _time = time;
    }

    public async Task<VendorCveAlertsResponse> Handle(GetVendorCveAlertsQuery request, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        var since = request.SinceUtc ?? now.AddDays(-GetVendorCveAlertsQuery.DefaultDays);

        var rows = await _vulnerabilities.GetKevAlertsAsync(since, GetVendorCveAlertsQuery.MaxAlerts, cancellationToken);
        if (rows.Count == 0)
        {
            return new VendorCveAlertsResponse(now, since, Array.Empty<VendorCveAlert>());
        }

        // Where each CVE was found on this fleet. Three reads that are already narrowed to exploited CVEs in SQL, plus the
        // open CrowdStrike findings: a handful of rows each, never every match of every severity.
        var sources = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
        void Found(string cve, string source)
        {
            if (!sources.TryGetValue(cve, out var set))
            {
                sources[cve] = set = new SortedSet<string>(StringComparer.Ordinal);
            }

            set.Add(source);
        }

        foreach (var match in await _vulnerabilities.GetKnownExploitedApplicationCveMatchesAsync(cancellationToken))
        {
            Found(match.CveId, "application");
        }

        foreach (var match in await _vulnerabilities.GetKnownExploitedOperatingSystemCveMatchesAsync(cancellationToken))
        {
            Found(match.CveId, "operating_system");
        }

        foreach (var match in await _vulnerabilities.GetKnownExploitedPackageCveMatchesAsync(cancellationToken))
        {
            Found(match.CveId, "package");
        }

        foreach (var finding in await _falconFindings.GetAllReadOnlyAsync(cancellationToken))
        {
            // Not a stale duplicate (an old record of a reinstalled device). An unmatched device still counts: CrowdStrike
            // sees it, Kintsugi does not manage it, and it is real exposure.
            if (finding.State != KevFindingState.StaleDuplicate)
            {
                Found(finding.Cve, finding.Source);
            }
        }

        var alerts = rows.Select(row =>
        {
            var found = sources.TryGetValue(row.CveId, out var set) ? set.ToList() : new List<string>();
            return new VendorCveAlert(
                row.CveId, row.Vendor, VendorKey(row.Vendor), row.Product, row.Name, row.DateAddedUtc, row.DueDateUtc,
                row.KnownRansomwareUse, row.ShortDescription, row.RequiredAction, row.CvssBaseScore, row.CvssSeverity,
                row.FirstSeenUtc, found.Count > 0, found);
        }).ToList();

        return new VendorCveAlertsResponse(now, since, alerts);
    }

    /// <summary>Letters and digits only, lower-cased. Null when nothing is left, so "no vendor" is never the empty string.</summary>
    public static string? VendorKey(string? vendor)
    {
        var key = new string((vendor ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        return key.Length == 0 ? null : key;
    }
}
