using MediatR;
using Kintsugi.Application.Vulnerabilities;
using Kintsugi.Application.Common.Interfaces;

namespace Kintsugi.Application.Horizon.Queries.GetVendorCveAlerts;

public class GetVendorCveAlertsQueryHandler : IRequestHandler<GetVendorCveAlertsQuery, VendorCveAlertsResponse>
{
    private readonly IVulnerabilityRepository _vulnerabilities;
    private readonly TimeProvider _time;
    private readonly IKevExposureRepository _exposures;

    public GetVendorCveAlertsQueryHandler(
        IVulnerabilityRepository vulnerabilities, TimeProvider time, IKevExposureRepository exposures)
    {
        _vulnerabilities = vulnerabilities;
        _time = time;
        _exposures = exposures;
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

        var fleet = await CurrentFleetMatches.ReadAsync(rows, _vulnerabilities, _exposures, _time, cancellationToken);
        var alerts = rows.Select(row =>
        {
            var found = fleet.Sources[row.CveId].ToList();
            var (priority, reason) = Prioritise(row, found);
            var listedBy = new List<string>();
            if (row.IsCisa)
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

        return new VendorCveAlertsResponse(now, since, alerts, Partial: !fleet.Complete);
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
            return ("high", $"{Where(row)} and known to be used in ransomware. No current fleet match.");
        }

        if (row.CvssBaseScore is >= 9.0)
        {
            return ("high", $"{Where(row)} and scored CVSS {row.CvssBaseScore:0.0}. No current fleet match.");
        }

        return ("normal", $"{Where(row)}. No current fleet match.");
    }

    private static string Where(KevAlertRow row) => (row.IsCisa, row.VulnCheckAddedUtc) switch
    {
        (true, not null) => "On CISA's and VulnCheck's exploited lists",
        (true, null) => "On CISA's exploited list",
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
