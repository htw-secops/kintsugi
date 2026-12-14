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
    /// <param name="Matched">Something real matched: an installed product, a package or an open CrowdStrike finding.</param>
    public record Input(bool Known, bool Scored, string? Vendor, string? Product, DateTimeOffset? FirstSeenUtc, bool Matched);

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
            tracked = mappings
                .Where(m => m.Status == CpeMappingStatus.Confirmed && SameProduct(m.Vendor, m.Product, vendorKey, productKey))
                .Any(m => summaries.TryGetValue(m.Id, out var s)
                    && s.LastError is null && s.LastAssessedUtc is { } at && input.FirstSeenUtc is { } seen && at >= seen);
            if (!tracked)
            {
                reasons.Add($"Kintsugi does not track {input.Vendor} {input.Product} (no confirmed match, or it was not assessed since this CVE appeared), so it cannot say whether any host has it.");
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

    /// <summary>Same vendor, and the same product or one that begins with the other (CISA's "Acrobat" and the CPE's
    /// "acrobat_dc"). A short name must match exactly, so "IIS" never matches a longer word that starts with it.</summary>
    internal static bool SameProduct(string? vendor, string? product, string vendorKey, string productKey)
    {
        if (Key(vendor) != vendorKey)
        {
            return false;
        }

        var p = Key(product);
        return p.Length > 0 && (p == productKey
            || (productKey.Length >= 4 && p.Length >= 4 && (p.StartsWith(productKey, StringComparison.Ordinal) || productKey.StartsWith(p, StringComparison.Ordinal))));
    }
}
