using System.Text.RegularExpressions;
using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities.Queries.GetVulnerabilityOverview;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Vulnerabilities.Queries.GetCveImpact;

/// <summary>
/// The one rule for "are we impacted". A real match (an installed application, the operating system, a package, or an open
/// CrowdStrike finding) is a confirmed yes. With no match, the answer is still yes unless every condition below holds, because
/// "nothing matched" is only evidence when Kintsugi was able to look:
/// <list type="number">
/// <item>The CVE row exists and NVD has scored it, so its affected products are published.</item>
/// <item>CISA names a vendor and product for it.</item>
/// <item>A confirmed CPE mapping covers that vendor and product, so the fleet's installed versions were assessed against it.</item>
/// <item>That assessment ran without error after Kintsugi first saw the CVE.</item>
/// </list>
/// Nothing here reads a list of "known blind spots": a product Kintsugi does not track fails condition 3 by itself, so a
/// product nobody thought to list is still a yes.
/// </summary>
public class GetCveImpactQueryHandler : IRequestHandler<GetCveImpactQuery, CveImpactDto>
{
    private static readonly Regex CveShape = new(@"^CVE-\d{4}-\d{4,}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly IVulnerabilityRepository _vulnerabilities;
    private readonly IKevFindingRepository _falconFindings;
    private readonly ISender _sender;

    public GetCveImpactQueryHandler(
        IVulnerabilityRepository vulnerabilities, IKevFindingRepository falconFindings, ISender sender)
    {
        _vulnerabilities = vulnerabilities;
        _falconFindings = falconFindings;
        _sender = sender;
    }

    public async Task<CveImpactDto> Handle(GetCveImpactQuery request, CancellationToken cancellationToken)
    {
        var cveId = (request.CveId ?? string.Empty).Trim().ToUpperInvariant();
        if (!CveShape.IsMatch(cveId))
        {
            throw new ArgumentException("Not a CVE id.", nameof(request));
        }

        var rows = await _vulnerabilities.GetVulnerabilitiesByCveIdAsync(new[] { cveId }, cancellationToken);
        rows.TryGetValue(cveId, out var vuln);

        var overview = await _sender.Send(
            new GetVulnerabilityOverviewQuery(
                KnownExploitedOnly: false, Page: 0, PageSize: 1, CveSearch: cveId, CveExact: true),
            cancellationToken);
        var finding = overview.Findings.FirstOrDefault(f => string.Equals(f.CveId, cveId, StringComparison.OrdinalIgnoreCase));

        var falconDevices = (await _falconFindings.GetAllReadOnlyAsync(cancellationToken))
            .Where(f => f.State != KevFindingState.StaleDuplicate && string.Equals(f.Cve, cveId, StringComparison.OrdinalIgnoreCase))
            .Select(f => f.HostId?.ToString() ?? f.DeviceId ?? f.SourceHostname ?? f.FindingId)
            .Distinct()
            .Count();

        var evidence = new List<ImpactEvidenceDto>();
        var reasons = new List<string>();
        var facts = new CveImpactFactsDto(
            vuln?.CvssBaseScore, vuln?.CvssSeverity, vuln?.KnownExploited ?? false, vuln?.KevDateAddedUtc,
            vuln?.CreatedAtUtc, vuln?.KevVendorProject, vuln?.KevProduct, vuln?.KevName,
            vuln?.KevShortDescription ?? vuln?.Description);

        // Condition 1: Kintsugi knows the CVE, and NVD has published its products.
        var scored = vuln?.CvssBaseScore is not null;
        if (vuln is null)
        {
            reasons.Add("Kintsugi has not seen this CVE yet, so it knows nothing about the products it affects.");
            evidence.Add(new(
                "CVE record", ImpactEvidenceResult.NotVisible, "Kintsugi only reads CVEs that CISA lists or that matched something installed."));
        }
        else if (!scored)
        {
            reasons.Add("NVD has not scored this CVE yet, so its list of affected products is not published.");
            evidence.Add(new("CVE record", ImpactEvidenceResult.NotVisible, "NVD has not analysed it. This often takes days for a new CVE."));
        }
        else
        {
            evidence.Add(new("CVE record", ImpactEvidenceResult.Clear, $"NVD scored it {vuln!.CvssBaseScore:0.0} ({vuln.CvssSeverity ?? "unrated"})."));
        }

        // Conditions 2 to 4: the product is one Kintsugi tracks, and it was assessed after the CVE was seen.
        var tracked = false;
        var vendorKey = Key(vuln?.KevVendorProject);
        var productKey = Key(vuln?.KevProduct);
        if (vendorKey.Length == 0 || productKey.Length == 0)
        {
            reasons.Add("Kintsugi does not know which vendor and product this CVE is about (CISA does not list it).");
            evidence.Add(new("Product", ImpactEvidenceResult.NotVisible, "No vendor and product name is known for this CVE."));
        }
        else
        {
            var summaries = await _vulnerabilities.GetAssessmentSummariesAsync(cancellationToken);
            var mapping = (await _vulnerabilities.GetMappingsAsync(cancellationToken))
                .Where(m => m.Status == CpeMappingStatus.Confirmed && SameProduct(m.Vendor, m.Product, vendorKey, productKey))
                .FirstOrDefault(m => summaries.TryGetValue(m.Id, out var s)
                    && s.LastError is null && s.LastAssessedUtc is { } at && vuln is not null && at >= vuln.CreatedAtUtc);
            tracked = mapping is not null;
            var name = $"{vuln!.KevVendorProject} {vuln.KevProduct}";
            if (tracked)
            {
                evidence.Add(new("Product", ImpactEvidenceResult.Clear, $"{name} is tracked. Its installed versions were assessed after Kintsugi saw this CVE."));
            }
            else
            {
                reasons.Add($"Kintsugi does not track {name} (no confirmed match, or it was not assessed since this CVE appeared), so it cannot say whether any host has it.");
                evidence.Add(new("Product", ImpactEvidenceResult.NotVisible, $"{name} is not in the confirmed product list, so installed copies would not be found."));
            }
        }

        // Real matches.
        var subjects = finding?.AffectedSubjects ?? Array.Empty<AffectedSubjectDto>();
        var local = subjects.Where(s => s.SubjectKind != VulnerabilitySubjectKind.OperatingSystemPackage).ToList();
        var packages = subjects.Where(s => s.SubjectKind == VulnerabilitySubjectKind.OperatingSystemPackage).ToList();
        evidence.Add(local.Count > 0
            ? new("Applications and operating system", ImpactEvidenceResult.Found,
                $"{local.Sum(s => s.HostCount)} installation(s) across {local.Count} product version(s).")
            : new("Applications and operating system", tracked ? ImpactEvidenceResult.Clear : ImpactEvidenceResult.NotVisible,
                tracked ? "No installed version is in the affected range." : "Not checked for this product."));
        evidence.Add(packages.Count > 0
            ? new("Linux packages", ImpactEvidenceResult.Found, $"{packages.Sum(s => s.HostCount)} installation(s) across {packages.Count} package version(s).")
            : new("Linux packages", ImpactEvidenceResult.Clear, "No installed package matches this CVE."));
        evidence.Add(falconDevices > 0
            ? new("CrowdStrike", ImpactEvidenceResult.Found, $"{falconDevices} device(s) with an open finding.")
            : new("CrowdStrike", ImpactEvidenceResult.Clear, "No open finding in the last sync. Nothing here if CrowdStrike is not connected."));

        if (finding is not null || falconDevices > 0)
        {
            // A real match settles the verdict, so "we do not track this product" is no longer evidence worth showing.
            evidence.RemoveAll(e => e.Source == "Product"
                || (e.Source == "Applications and operating system" && e.Result != ImpactEvidenceResult.Found));
        }

        var fixes = subjects.Select(s => new ImpactFixDto(
            s.DisplayName, s.Version, s.HostCount, s.SubjectKind == VulnerabilitySubjectKind.OperatingSystemPackage ? "package" : "application")).ToList();
        var action = vuln?.KevRequiredAction;

        if (finding is not null || falconDevices > 0)
        {
            var hosts = finding?.HostCount ?? 0;
            var headline = hosts > 0
                ? $"Impacted. {hosts} host(s) run an affected version."
                : $"Impacted. CrowdStrike reports an open finding on {falconDevices} device(s).";
            return new(cveId, true, CveImpactBasis.Confirmed, headline, Array.Empty<string>(), evidence, fixes, action, facts);
        }

        if (reasons.Count > 0)
        {
            return new(cveId, true, CveImpactBasis.Assumed,
                "Impacted (assumed). Kintsugi cannot prove that no host is affected.", reasons, evidence, fixes, action, facts);
        }

        return new(cveId, false, CveImpactBasis.Checked,
            $"Not impacted. {vuln!.KevVendorProject} {vuln.KevProduct} is tracked, NVD has scored the CVE, the product was assessed after it appeared, and no host runs an affected version.",
            Array.Empty<string>(), evidence, fixes, action, facts);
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
