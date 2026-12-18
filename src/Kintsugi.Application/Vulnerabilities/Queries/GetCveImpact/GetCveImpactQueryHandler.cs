using System.Text.RegularExpressions;
using MediatR;
using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Vulnerabilities.Queries.GetVulnerabilityOverview;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Vulnerabilities.Queries.GetCveImpact;

/// <summary>
/// The one rule for "are we impacted". A real match (an installed application, the operating system or a package) is a confirmed yes. With no match, the answer is still yes unless every condition below holds, because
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
    private readonly IUpgradePathRepository _paths;
    private readonly ISender _sender;

    public GetCveImpactQueryHandler(
        IVulnerabilityRepository vulnerabilities, IUpgradePathRepository paths, ISender sender)
    {
        _vulnerabilities = vulnerabilities;
        _paths = paths;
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
                KnownExploitedOnly: vuln?.KnownExploited == true, Page: 0, PageSize: 1, CveSearch: cveId, CveExact: true),
            cancellationToken);
        var finding = overview.Findings.FirstOrDefault(f => string.Equals(f.CveId, cveId, StringComparison.OrdinalIgnoreCase));

        var evidence = new List<ImpactEvidenceDto>();
        var facts = new CveImpactFactsDto(
            vuln?.CvssBaseScore, vuln?.CvssSeverity, vuln?.KnownExploited ?? false, vuln?.KevDateAddedUtc,
            vuln?.CreatedAtUtc, vuln?.KevVendorProject ?? vuln?.VulnCheckVendorProject, vuln?.KevProduct ?? vuln?.VulnCheckProduct, vuln?.KevName,
            vuln?.KevShortDescription ?? vuln?.Description);

        var scored = vuln?.CvssBaseScore is not null;
        var matched = finding is { HostCount: > 0 } && (vuln?.KnownExploited != true || overview.KevAvailable);
        if (matched && vuln?.KnownExploited != true)
            matched = (await _vulnerabilities.GetFleetCveSourcesAsync([cveId], cancellationToken)).Count > 0;
        if (!matched) finding = null;
        var complete = overview.KevAvailable && overview.Coverage is { Partial: false };
        var outcome = ImpactRule.Assess(
            new ImpactRule.Input(vuln is not null, scored, vuln?.KevVendorProject ?? vuln?.VulnCheckVendorProject, vuln?.KevProduct ?? vuln?.VulnCheckProduct, vuln?.CreatedAtUtc, matched, complete),
            await _vulnerabilities.GetMappingsAsync(cancellationToken),
            await _vulnerabilities.GetAssessmentSummariesAsync(cancellationToken));
        var reasons = outcome.Reasons.ToList();
        var tracked = outcome.Tracked;
        var name = $"{vuln?.KevVendorProject ?? vuln?.VulnCheckVendorProject} {vuln?.KevProduct ?? vuln?.VulnCheckProduct}".Trim();

        if (vuln is null)
        {
            evidence.Add(new(
                "CVE record", ImpactEvidenceResult.NotVisible, "Kintsugi only reads CVEs that CISA lists or that matched something installed."));
        }
        else if (!scored)
        {
            evidence.Add(new("CVE record", ImpactEvidenceResult.NotVisible, "NVD has not analysed it. This often takes days for a new CVE."));
        }
        else
        {
            evidence.Add(new("CVE record", ImpactEvidenceResult.Clear, $"NVD scored it {vuln.CvssBaseScore:0.0} ({vuln.CvssSeverity ?? "unrated"})."));
        }

        if (!outcome.ProductNamed)
        {
            evidence.Add(new("Product", ImpactEvidenceResult.NotVisible, "No vendor and product name is known for this CVE."));
        }
        else if (tracked)
        {
            evidence.Add(new("Product", ImpactEvidenceResult.Clear, $"{name} is tracked. Its installed versions were assessed after Kintsugi saw this CVE."));
        }
        else
        {
            evidence.Add(new("Product", ImpactEvidenceResult.NotVisible, $"Current checks cannot account for every installed version of {name}."));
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
            : new("Linux packages", complete ? ImpactEvidenceResult.Clear : ImpactEvidenceResult.NotVisible,
                complete ? "No installed package matches this CVE." : "No verified match. Coverage is incomplete."));
        if (finding is not null)
        {
            // A real match settles the verdict, so "we do not track this product" is no longer evidence worth showing.
            evidence.RemoveAll(e => e.Source == "Product"
                || (e.Source == "Applications and operating system" && e.Result != ImpactEvidenceResult.Found));
        }

        // Only an installed application can say whether a newer version exists: the operating system and a Linux package
        // carry their own update flags that this answer does not read, so they stay unknown rather than guessed.
        var statuses = subjects.Any(s => s.SubjectKind == VulnerabilitySubjectKind.Application && s.SubjectKey.Length > 0)
            ? (await _paths.GetInstallationPatchStatusesAsync(cancellationToken)).ToLookup(p => (p.ApplicationName.ToLowerInvariant(), p.Version))
            : null;
        var fixes = subjects.Select(s => new ImpactFixDto(
            s.DisplayName, s.Version, s.HostCount, s.SubjectKind == VulnerabilitySubjectKind.OperatingSystemPackage ? "package" : "application",
            UpdateStateOf(s, statuses))).ToList();
        var action = vuln?.KevRequiredAction;

        if (outcome.Basis == CveImpactBasis.Confirmed)
        {
            var headline = $"Impacted. {finding?.HostCount ?? 0} host(s) run an affected version.";
            return new(cveId, true, CveImpactBasis.Confirmed, headline, Array.Empty<string>(), evidence, fixes, action, facts);
        }

        if (outcome.Impacted)
        {
            return new(cveId, true, CveImpactBasis.Assumed,
                "Impact unknown. Kintsugi cannot rule out an affected device.", reasons, evidence, fixes, action, facts);
        }

        return new(cveId, false, CveImpactBasis.Checked,
            $"Not impacted. {name} is tracked, NVD has scored the CVE, the product was assessed after it appeared, and no host runs an affected version.",
            Array.Empty<string>(), evidence, fixes, action, facts);
    }

    /// <summary>"Nothing to install" only when every installation of this application at this version was checked and is
    /// current. One that is behind is <c>available</c>; one nobody researched (a null flag) leaves it <c>unknown</c>.</summary>
    private static string UpdateStateOf(AffectedSubjectDto subject, ILookup<(string, string), InstallationPatchStatus>? statuses)
    {
        if (subject.SubjectKind != VulnerabilitySubjectKind.Application || statuses is null || subject.SubjectKey.Length == 0)
        {
            return ImpactUpdateState.Unknown;
        }

        var installs = statuses[(subject.SubjectKey.ToLowerInvariant(), subject.Version)].ToList();
        if (installs.Any(p => p.UpdateAvailable == true))
        {
            return ImpactUpdateState.Available;
        }

        return installs.Count > 0 && installs.All(p => p.UpdateAvailable == false) ? ImpactUpdateState.None : ImpactUpdateState.Unknown;
    }
}
