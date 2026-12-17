using MediatR;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Horizon.Queries.GetVendorCveAlerts;

public class GetVendorCveAlertsQueryHandler : IRequestHandler<GetVendorCveAlertsQuery, VendorCveAlertsResponse>
{
    private readonly IVulnerabilityRepository _vulnerabilities;
    private readonly TimeProvider _time;

    public GetVendorCveAlertsQueryHandler(
        IVulnerabilityRepository vulnerabilities, TimeProvider time)
    {
        _vulnerabilities = vulnerabilities;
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

        // Where each CVE was found on this fleet: one read narrowed to the alerts' own CVE ids (not to CISA's flag, so a CVE only
        // VulnCheck lists is found too).
        var sources = new Dictionary<string, SortedSet<string>>(StringComparer.OrdinalIgnoreCase);
        void Found(string cve, string source)
        {
            if (!sources.TryGetValue(cve, out var set))
            {
                sources[cve] = set = new SortedSet<string>(StringComparer.Ordinal);
            }

            set.Add(source);
        }

        foreach (var match in await _vulnerabilities.GetFleetCveSourcesAsync(rows.Select(r => r.CveId).ToList(), cancellationToken))
        {
            Found(match.CveId, match.Source);
        }

        var alerts = rows.Select(row =>
        {
            var found = sources.TryGetValue(row.CveId, out var set) ? set.ToList() : new List<string>();
            var (priority, reason) = Prioritise(row, found);
            var listedBy = new List<string>();
            if (row.CisaAddedUtc is not null)
            {
                listedBy.Add("cisa");
            }

            if (row.VulnCheckAddedUtc is not null)
            {
                listedBy.Add("vulncheck");
            }

            var added = row.CisaAddedUtc is { } c && row.VulnCheckAddedUtc is { } n ? (c < n ? c : n) : row.CisaAddedUtc ?? row.VulnCheckAddedUtc;
            return new VendorCveAlert(
                row.CveId, row.Vendor, VendorKey(row.Vendor), row.Product, row.Name, added, row.DueDateUtc,
                row.KnownRansomwareUse, row.ShortDescription, row.RequiredAction, row.CvssBaseScore, row.CvssSeverity,
                row.FirstSeenUtc, found.Count > 0, found, priority, reason, null,
                listedBy, row.CisaAddedUtc, row.VulnCheckAddedUtc, row.VulnCheckEvidence);
        }).ToList();

        return new VendorCveAlertsResponse(now, since, alerts);
    }

    /// <summary>The one rule for how urgent an alert is. Everything here is exploited in the wild already (that is why it is
    /// listed), so the question is whether it is ours: found on this fleet is critical, whatever the score. Otherwise a
    /// listing used in ransomware, or scored 9.0 or more, is high. A missing score never lowers anything.</summary>
    public static (string Priority, string Reason) Prioritise(KevAlertRow row, IReadOnlyList<string> foundOn)
    {
        if (foundOn.Count > 0)
        {
            return ("critical", $"{Where(row)} and found on this fleet ({string.Join(", ", foundOn)}).");
        }

        if (row.KnownRansomwareUse)
        {
            return ("high", $"{Where(row)} and known to be used in ransomware; not found on this fleet.");
        }

        if (row.CvssBaseScore is >= 9.0)
        {
            return ("high", $"{Where(row)} and scored CVSS {row.CvssBaseScore:0.0}; not found on this fleet.");
        }

        return ("normal", $"{Where(row)}; not found on this fleet.");
    }

    private static string Where(KevAlertRow row) => (row.CisaAddedUtc, row.VulnCheckAddedUtc) switch
    {
        (not null, not null) => "On CISA's and VulnCheck's exploited lists",
        (not null, null) => "On CISA's exploited list",
        _ => row.VulnCheckEvidence == "canary"
            ? "On VulnCheck's exploited list (seen by its honeypots, not yet on CISA's)"
            : "On VulnCheck's exploited list (reported, not yet on CISA's)",
    };

    /// <summary>Letters and digits only, lower-cased. Null when nothing is left, so "no vendor" is never the empty string.</summary>
    public static string? VendorKey(string? vendor)
    {
        var key = new string((vendor ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        return key.Length == 0 ? null : key;
    }
}
