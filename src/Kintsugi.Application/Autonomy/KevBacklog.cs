using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.Hosts;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.Autonomy;

/// <summary>One day of the KEV backlog, worked out or stored.</summary>
public record KevBacklogPoint(
    int DevicesOpen,
    int WithinTarget,
    int Overdue,
    int DueWithin7Days,
    int OverdueNotSeen7Days,
    string? TopCveId,
    int TopCveDevices);

/// <summary>
/// The KEV backlog: devices that still have a Known Exploited Vulnerability open, split by whether 14 days have passed
/// since it was found on that device. One rule, here, for the daily record and the live "today" point.
/// </summary>
/// <remarks>
/// <para>
/// <b>The target is 14 days from the day CrowdStrike Falcon found the CVE on that device</b> (<see cref="HostKevFinding.FoundUtc"/>,
/// or the sync's first sight of it when Falcon sent no date), the rule Horizon and the CrowdStrike page use, so the pages agree
/// (Shane's decision, 10 Dec 2026). Where Falcon has not reported that CVE on that device, the clock runs from the day Kintsugi's
/// own assessment first saw it open there (<see cref="HostKevExposure.FirstSeenUtc"/>, kept every 6 hours): on a new server that
/// starts every clock at the first run, so overdue is under-counted until history builds up. Only a CVE with neither falls back to the day CISA
/// added it to its list (<see cref="Vulnerability.KevDateAddedUtc"/>), which counts a CVE added long ago as overdue on a device
/// that only just acquired it. It is never CISA's own due date, which differs per entry. A device is overdue when any open exploited CVE on it is past its target, and it is
/// counted once however many it has. A CVE with neither date never makes a device overdue.
/// </para>
/// <para>
/// "Open" is every live device running an affected version of software CVE mapping has assessed, whether or not
/// Kintsugi thinks an update exists (<see cref="HostCveExposure.LoadOpenExploitedAsync"/>): the Vulnerabilities screen's rule.
/// A device whose software was never mapped is not counted, so these figures can sit below another tool's.
/// </para>
/// </remarks>
public static class KevBacklog
{
    /// <summary>Days from the day a CVE was found on a device (or CISA added it) until a device that still has it open is overdue.</summary>
    public const int TargetDays = 14;

    public const int DueSoonDays = 7;
    public const int NotSeenDays = 7;

    public static KevBacklogPoint Compute(
        IReadOnlyList<Host> hosts,
        IReadOnlyDictionary<Guid, HashSet<string>> openByHost,
        IReadOnlyList<KevListing> exploited,
        DateTimeOffset now,
        IReadOnlyDictionary<(Guid HostId, string Cve), DateTimeOffset>? foundByHostAndCve = null)
    {
        var dueByCve = exploited.ToDictionary(
            v => v.CveId,
            v => v.KevDateAddedUtc is { } added ? added.UtcDateTime.Date.AddDays(TargetDays) : (DateTime?)null,
            StringComparer.OrdinalIgnoreCase);
        var today = now.UtcDateTime.Date;
        var devicesByCve = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int open = 0, overdue = 0, dueSoon = 0, notSeen = 0;

        foreach (var host in hosts)
        {
            if (!openByHost.TryGetValue(host.Id, out var cves))
            {
                continue;
            }

            DateTime? earliestDue = null;
            var any = false;
            foreach (var cve in cves)
            {
                if (!dueByCve.TryGetValue(cve, out var due))
                {
                    continue;   // not on the exploited list
                }

                if (foundByHostAndCve is not null && foundByHostAndCve.TryGetValue((host.Id, cve.ToUpperInvariant()), out var found))
                {
                    due = found.UtcDateTime.Date.AddDays(TargetDays);
                }

                any = true;
                devicesByCve[cve] = devicesByCve.GetValueOrDefault(cve) + 1;
                if (due is { } d && (earliestDue is null || d < earliestDue))
                {
                    earliestDue = d;
                }
            }

            if (!any)
            {
                continue;
            }

            open++;
            if (earliestDue is { } e && e < today)
            {
                overdue++;
                if (host.LastSeenUtc is null || now - host.LastSeenUtc.Value >= TimeSpan.FromDays(NotSeenDays))
                {
                    notSeen++;
                }
            }
            else if (earliestDue is { } soon && soon <= today.AddDays(DueSoonDays))
            {
                dueSoon++;
            }
        }

        var top = devicesByCve.OrderByDescending(p => p.Value).ThenBy(p => p.Key, StringComparer.Ordinal).Select(p => (KeyValuePair<string, int>?)p).FirstOrDefault();
        return new KevBacklogPoint(open, open - overdue, overdue, dueSoon, notSeen, top?.Key, top?.Value ?? 0);
    }

    /// <summary>
    /// When Falcon found each open CVE on each device it matched: the date the CrowdStrike page counts from
    /// (<c>FalconSummaryHandler</c>), the earliest where there are two rows. The CVE is upper-cased for the lookup.
    /// </summary>
    public static IReadOnlyDictionary<(Guid HostId, string Cve), DateTimeOffset> FoundDates(IEnumerable<HostKevFinding> findings) =>
        findings
            .Where(f => f.State == KevFindingState.Open && f.HostId is not null)
            .GroupBy(f => (HostId: f.HostId!.Value, Cve: f.Cve.ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.Min(f => f.FoundUtc ?? f.FirstSeenUtc));

    /// <summary>
    /// The day Kintsugi's own assessment first saw each open CVE on each device (<see cref="HostKevExposure"/>), for the
    /// devices Falcon has not reported. The CVE is upper-cased for the lookup.
    /// </summary>
    public static IReadOnlyDictionary<(Guid HostId, string Cve), DateTimeOffset> OwnFoundDates(IEnumerable<HostKevExposure> exposures) =>
        exposures.ToDictionary(e => (e.HostId, e.Cve.ToUpperInvariant()), e => e.FirstSeenUtc);

    /// <summary>Reads what the Hosts list reads, and the found dates, and works out today's point.</summary>
    public static async Task<KevBacklogPoint> LoadAsync(
        IReadOnlyList<Host> hosts,
        IUpgradePathRepository upgradePaths,
        IVulnerabilityRepository vulnerabilities,
        IInstalledPackageRepository installedPackages,
        IKevFindingRepository kevFindings,
        IKevExposureRepository exposures,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var open = await HostCveExposure.LoadOpenExploitedAsync(hosts, upgradePaths, vulnerabilities, installedPackages, cancellationToken);
        var exploited = await vulnerabilities.GetKevListingsAsync(cancellationToken);
        // Falcon's own found date wins where it has one; Kintsugi's first-seen date comes next; CISA's added date is the last resort.
        var found = OwnFoundDates(await exposures.GetAllReadOnlyAsync(cancellationToken)).ToDictionary(p => p.Key, p => p.Value);
        foreach (var (key, date) in FoundDates(await kevFindings.GetAllReadOnlyAsync(cancellationToken)))
        {
            found[key] = date;
        }

        return Compute(hosts, open, exploited, now, found);
    }
}
