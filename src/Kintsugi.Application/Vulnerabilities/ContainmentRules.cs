using System.Globalization;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Vulnerabilities;

/// <summary>
/// The containment steps for a CVE Kintsugi cannot fully patch, picked by rule from facts: CISA's required action, why
/// Kintsugi cannot patch each host (<see cref="RemediationStatus"/>), and what the CVSS vector says about how the CVE is
/// attacked. No model is involved here; the AI's CVE-specific draft is a separate, labelled thing
/// (<see cref="CveContainmentDraft"/>).
/// </summary>
/// <remarks>
/// Order: CISA's action first (the one authoritative instruction), then one step per non-patchable status in
/// <see cref="RemediationStatus"/> order, then the step the CVSS vector selects, then the compromise advice for an
/// exploited CVE last. Each step appears at most once. Empty when nothing needs containment.
/// </remarks>
public static class ContainmentRules
{
    public static IReadOnlyList<ContainmentStepDto> Steps(Vulnerability v, IReadOnlyList<SubjectRemediationDto> subjects)
    {
        var needing = subjects
            .SelectMany(s => s.Statuses.Where(c => c.HostCount > 0 && !CveRemediationPlanner.IsPatchable(c.Status)).Select(c => (Subject: s, Count: c)))
            .ToList();
        if (needing.Count == 0)
        {
            return [];
        }

        var steps = new List<ContainmentStepDto>();
        void Add(string text, ContainmentBasis basis)
        {
            if (!steps.Any(s => s.Text == text))
            {
                steps.Add(new ContainmentStepDto(text, basis));
            }
        }

        if (v.KnownExploited)
        {
            if (!string.IsNullOrWhiteSpace(v.KevRequiredAction))
            {
                Add($"CISA's required action: {v.KevRequiredAction.Trim()}", ContainmentBasis.Cisa);
            }

            if (v.KevDueDateUtc is { } due)
            {
                Add($"CISA's due date for federal agencies: {due.ToString("d MMMM yyyy", CultureInfo.InvariantCulture)}.", ContainmentBasis.Cisa);
            }
        }

        foreach (var status in Enum.GetValues<RemediationStatus>().Where(s => !CveRemediationPlanner.IsPatchable(s)))
        {
            // NoFixYet reads differently for an application and for an operating system, so each kind gets its own step.
            var kinds = status == RemediationStatus.NoFixYet
                ? needing.Where(n => n.Count.Status == status).Select(n => n.Subject.SubjectKind == VulnerabilitySubjectKind.Application).Distinct().ToList()
                : [true];
            foreach (var isApp in kinds)
            {
                var group = needing.Where(n => n.Count.Status == status
                    && (status != RemediationStatus.NoFixYet || (n.Subject.SubjectKind == VulnerabilitySubjectKind.Application) == isApp)).ToList();
                if (group.Count == 0)
                {
                    continue;
                }

                var n = group.Sum(g => g.Count.HostCount);
                var app = Names(group.Select(g => g.Subject.DisplayName));
                var owner = group.Select(g => g.Count.Owner).FirstOrDefault(o => !string.IsNullOrWhiteSpace(o)) ?? "Another tool";
                Add(StatusStep(status, isApp, app, n, owner, v.CveId), ContainmentBasis.Kintsugi);
            }
        }

        if (VectorStep(v.CvssVector) is { } vector)
        {
            Add(vector, ContainmentBasis.CvssVector);
        }

        if (v.KnownExploited)
        {
            Add("CISA lists this as exploited in the wild. If a host shows signs of compromise, network-contain it from the Falcon console and investigate.",
                ContainmentBasis.Kintsugi);
        }

        return steps;
    }

    private static string StatusStep(RemediationStatus status, bool isApp, string app, int n, string owner, string cveId) => status switch
    {
        RemediationStatus.ReviewFix =>
            $"Verify the vendor fix for {cveId} against the installed version on {n} affected hosts. Check the inventory again after patching.",
        RemediationStatus.NoFixYet when isApp =>
            $"No fixed version of {app} is out yet: the newest version Kintsugi knows of is installed. Use the vendor's workaround below, or remove {app} from hosts that don't need it (a Prohibited title on Software uninstalls it).",
        RemediationStatus.NoFixYet =>
            $"No operating system update is waiting on {n} hosts. Check Patch Health for those hosts.",
        RemediationStatus.NoUpgradePath =>
            $"Kintsugi can't update {app}. Update it by hand on {n} hosts, or remove it where it isn't needed (a Prohibited title on Software).",
        RemediationStatus.NotResearched =>
            $"Kintsugi hasn't researched an update for {app} yet. Research it on Applications, then sign the script on Upgrade Scripts.",
        RemediationStatus.WaitingForSignature =>
            $"An update script for {app} is waiting for a signature. Review and sign it on Upgrade Scripts; agents run only signed scripts.",
        RemediationStatus.ScriptFailing =>
            $"The update for {app} is failing on {n} hosts. Review and sign the drafted repair on Failed Updates.",
        RemediationStatus.ManagedElsewhere =>
            $"{owner} patches {app}, not Kintsugi. Send them {cveId} and the host count ({n}).",
        RemediationStatus.PerUserInstall =>
            $"{app} is installed for one user only on {n} hosts, which Kintsugi doesn't update. Ask those users to update it, or remove it.",
        RemediationStatus.ServerWindow =>
            "Windows Server isn't updated unattended. Install the update in each server's patch window, or use Do now on the host.",
        RemediationStatus.InMaintenance =>
            $"{n} hosts are in maintenance mode, so nothing is forced on them. Patch them when maintenance ends.",
        RemediationStatus.DiskFull =>
            $"{n} hosts don't have room for the operating system update. Free disk space; Windows retries by itself once there is room.",
        _ => string.Empty,
    };

    /// <summary>The step the vector's attack vector (AV) and user interaction (UI) select. CVSS v2, v3.x and v4.0 all spell
    /// them AV:x and UI:x, so splitting on '/' reads any of them; a v2 vector has no UI, which counts as none.</summary>
    private static string? VectorStep(string? vector)
    {
        if (string.IsNullOrWhiteSpace(vector))
        {
            return null;
        }

        var metrics = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in vector.Trim().Split('/'))
        {
            var colon = part.IndexOf(':');
            if (colon > 0 && colon < part.Length - 1)
            {
                metrics.TryAdd(part[..colon], part[(colon + 1)..]);
            }
        }

        if (!metrics.TryGetValue("AV", out var av) || av.Length == 0)
        {
            return null;
        }

        var noInteraction = !metrics.TryGetValue("UI", out var ui) || ui.Equals("N", StringComparison.OrdinalIgnoreCase);
        switch (char.ToUpperInvariant(av[0]))
        {
            case 'N' when noInteraction:
                return "It can be attacked over the network with no action by the user. Until it's patched, block inbound access to it at the host firewall, or stop the service if nothing needs it.";
            case 'N' or 'A':
                return noInteraction
                    ? null
                    : "It needs someone to open a file, link or page. Tell the people on these hosts not to open unexpected files or links with it until it's patched.";
            case 'L' or 'P':
                return "An attacker needs access to the machine first. Limit who can sign in to these hosts until it's patched.";
            default:
                return null;
        }
    }

    /// <summary>"A", "A and B", "A, B and C".</summary>
    private static string Names(IEnumerable<string> names)
    {
        var list = names.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return list.Count <= 1 ? string.Concat(list) : $"{string.Join(", ", list.Take(list.Count - 1))} and {list[^1]}";
    }
}
