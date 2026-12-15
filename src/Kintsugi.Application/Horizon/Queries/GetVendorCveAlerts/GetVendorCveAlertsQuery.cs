using System.Text.Json.Serialization;
using MediatR;

namespace Kintsugi.Application.Horizon.Queries.GetVendorCveAlerts;

/// <summary>The CVEs CISA (and VulnCheck, when a token is set) has listed as exploited since a date, each with the vendor and product CISA names and whether
/// anything on this fleet is affected. Horizon matches the vendor to its own vendor list and tells that vendor.</summary>
/// <param name="SinceUtc">Only entries CISA added on or after this. Null means the last <see cref="DefaultDays"/> days.</param>
public record GetVendorCveAlertsQuery(DateTimeOffset? SinceUtc = null) : IRequest<VendorCveAlertsResponse>
{
    public const int DefaultDays = 14;

    /// <summary>One call holds at most this many alerts, newest first. CISA adds a few a day, so a caller that polls at
    /// least weekly never reaches it.</summary>
    public const int MaxAlerts = 500;
}

/// <summary>The names are snake_case on the wire and are a contract with Horizon: rename one and the reader gets nothing.</summary>
public record VendorCveAlertsResponse(
    [property: JsonPropertyName("generated_at")] DateTimeOffset GeneratedAt,
    [property: JsonPropertyName("since")] DateTimeOffset Since,
    [property: JsonPropertyName("alerts")] IReadOnlyList<VendorCveAlert> Alerts);

/// <summary>
/// One CISA-listed CVE. <see cref="Vendor"/> and <see cref="Product"/> are CISA's words, unchanged; <see cref="VendorKey"/>
/// is the vendor with everything but letters and digits dropped and lower-cased ("Microsoft Corp." becomes
/// "microsoftcorp"), only to make matching against another list easier: it is never a decision that two names are the
/// same vendor. <see cref="CvssScore"/> is null for a CVE NVD has not been asked about, which is every CVE that matched
/// nothing installed here. <see cref="AffectsFleet"/> says Kintsugi found the CVE on something it manages or that CrowdStrike
/// reports; false means "not found", never "not affected". <see cref="FleetSources"/> names where.
/// <see cref="Priority"/> is <c>critical</c>, <c>high</c> or <c>normal</c> and <see cref="PriorityReason"/> says why in a
/// sentence: every listing is already exploited in the wild, so what raises it is exposure, not a score. Critical: found on
/// this fleet. High: not found here, but used in ransomware or scored CVSS 9.0 or more. Normal: the rest. CVSS only ever
/// separates a listing that is not on the fleet, because it is often missing for days. <see cref="ExprtRating"/> is
/// CrowdStrike's own risk word for the CVE (the highest on any device), null when CrowdStrike holds none.
/// <see cref="Sources"/> is <c>cisa</c>, <c>vulncheck</c> or both; <see cref="DateAdded"/> is the earlier of the two dates
/// beside it. A CVE only VulnCheck lists has no <see cref="DueDate"/>, and <see cref="VulnCheckEvidence"/> says whether
/// VulnCheck's own honeypots saw it (<c>canary</c>, firsthand) or it rests on someone's report (<c>reported</c>, weaker).
/// </summary>
public record VendorCveAlert(
    [property: JsonPropertyName("cve")] string Cve,
    [property: JsonPropertyName("vendor")] string? Vendor,
    [property: JsonPropertyName("vendor_key")] string? VendorKey,
    [property: JsonPropertyName("product")] string? Product,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("date_added")] DateTimeOffset? DateAdded,
    [property: JsonPropertyName("due_date")] DateTimeOffset? DueDate,
    [property: JsonPropertyName("known_ransomware_use")] bool KnownRansomwareUse,
    [property: JsonPropertyName("short_description")] string? ShortDescription,
    [property: JsonPropertyName("required_action")] string? RequiredAction,
    [property: JsonPropertyName("cvss_score")] double? CvssScore,
    [property: JsonPropertyName("cvss_severity")] string? CvssSeverity,
    [property: JsonPropertyName("first_seen_at")] DateTimeOffset FirstSeenAt,
    [property: JsonPropertyName("affects_fleet")] bool AffectsFleet,
    [property: JsonPropertyName("fleet_sources")] IReadOnlyList<string> FleetSources,
    [property: JsonPropertyName("priority")] string Priority,
    [property: JsonPropertyName("priority_reason")] string PriorityReason,
    [property: JsonPropertyName("exprt_rating")] string? ExprtRating,
    [property: JsonPropertyName("sources")] IReadOnlyList<string> Sources,
    [property: JsonPropertyName("cisa_date_added")] DateTimeOffset? CisaDateAdded,
    [property: JsonPropertyName("vulncheck_date_added")] DateTimeOffset? VulnCheckDateAdded,
    [property: JsonPropertyName("vulncheck_evidence")] string? VulnCheckEvidence);
