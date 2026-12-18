using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Vulnerabilities.Queries.GetCveImpact;

/// <summary>
/// The one rule behind every "impacted" answer, used by the single-CVE check and by the recent-CVEs list so the two can never
/// disagree. A real match is a confirmed yes. With no match the answer is still yes unless all four conditions hold:
/// the CVE row exists and NVD has scored it; CISA names a vendor and product; a confirmed CPE mapping covers that product;
/// and that mapping was assessed without error after Kintsugi first saw the CVE.
/// </summary>
public static class ImpactRule
{
    /// <param name="Known">Kintsugi holds a row for the CVE.</param>
    /// <param name="Scored">NVD has scored it, so its affected products are published.</param>
    /// <param name="FirstSeenUtc">When Kintsugi first saw it (the row's creation time).</param>
    /// <param name="Matched">Something real matched: an installed product, the operating system or a package.</param>
    public record Input(bool Known, bool Scored, string? Vendor, string? Product, DateTimeOffset? FirstSeenUtc, bool Matched,
        bool CoverageComplete);

    public record Outcome(bool Impacted, string Basis, IReadOnlyList<string> Reasons, bool ProductNamed, bool Tracked);

    public static Outcome Assess(
        Input input, IReadOnlyList<CpeMapping> mappings, IReadOnlyDictionary<Guid, AssessmentSummary> summaries)
    {
        var reasons = new List<string>();
        if (!input.Known)
        {
            reasons.Add("Kintsugi has not seen this CVE yet, so it knows nothing about the products it affects.");
        }
        else if (!input.Scored)
        {
            reasons.Add("NVD has not scored this CVE yet, so its list of affected products is not published.");
        }

        var vendorKey = Key(input.Vendor);
        var productKey = Key(input.Product);
        var named = vendorKey.Length > 0 && productKey.Length > 0;
        var tracked = false;
        if (!named)
        {
            reasons.Add("Kintsugi does not know which vendor and product this CVE is about (CISA does not list it).");
        }
        else
        {
            var products = mappings.Where(m => m.Status == CpeMappingStatus.Confirmed &&
                SameProduct(m.Vendor, m.Product, vendorKey, productKey)).ToList();
            tracked = input.CoverageComplete && products.Count > 0 &&
                products.All(m => summaries.TryGetValue(m.Id, out var s) && s.LastError == null &&
                    s.AllInstalledSinceUtc is { } at && input.FirstSeenUtc is { } seen && at >= seen);
            if (!tracked)
            {
                reasons.Add($"Kintsugi cannot verify every installed version of {input.Vendor} {input.Product} with current evidence collected since this CVE appeared.");
            }
        }

        if (input.Matched)
        {
            return new(true, CveImpactBasis.Confirmed, Array.Empty<string>(), named, tracked);
        }

        return reasons.Count > 0
            ? new(true, CveImpactBasis.Assumed, reasons, named, tracked)
            : new(false, CveImpactBasis.Checked, Array.Empty<string>(), named, tracked);
    }

    /// <summary>Letters and digits only, lower-cased.</summary>
    internal static string Key(string? value) =>
        new string((value ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    /// <summary>A similar name is insufficient evidence for an unaffected verdict.</summary>
    internal static bool SameProduct(string? vendor, string? product, string vendorKey, string productKey) =>
        Key(vendor) == vendorKey && Key(product) == productKey;
}
