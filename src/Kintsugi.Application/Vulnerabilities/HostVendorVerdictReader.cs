using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Vulnerabilities;

/// <summary>
/// Ubuntu's status for one finding on one host, as the screens show it (IP-1341).
/// </summary>
/// <param name="Status">Ubuntu's word for it: <c>released</c>, <c>deferred</c>, <c>ignored</c>, <c>needed</c>…</param>
/// <param name="Line">"Ubuntu: no fix released (deferred)", "Ubuntu: fixed in 1.2-3ubuntu1".</param>
/// <param name="NoVendorFix">True for deferred and ignored: the row reads "no fix available
/// from the vendor" rather than "patch failed", the wording IP-1263's containment section uses for "no update".</param>
/// <param name="NotAffected">Ubuntu says this release is not affected: the match stays listed but is not
/// counted as patchable.</param>
public record VendorVerdictDto(string Status, string? FixedVersion, string Line, bool NoVendorFix, bool NotAffected);

/// <summary>"Release upgrade needed: Ubuntu fixed CVE-… in 24.04 but not in 22.04 (status ignored)".</summary>
public record ReleaseUpgradeDto(string FromRelease, string ToRelease, IReadOnlyList<ReleaseUpgradeCveDto> Cves, string Summary);

public record ReleaseUpgradeCveDto(string Cve, string HostStatus, string TargetStatus, string Text);

/// <summary>What the vendor says about one host's findings, and whether only a release upgrade clears them.</summary>
public record HostVendorVerdicts(
    IReadOnlyDictionary<string, VendorVerdictDto> ByCve,
    ReleaseUpgradeDto? ReleaseUpgrade);

public class HostVendorVerdictReader
{
    private readonly IDistroCveStatusRepository _repository;

    public HostVendorVerdictReader(IDistroCveStatusRepository repository)
    {
        _repository = repository;
    }

    public static readonly HostVendorVerdicts None = new(new Dictionary<string, VendorVerdictDto>(), null);

    /// <summary>
    /// Verdicts for one host. <paramref name="extraCves"/> are findings the caller already holds (the
    /// native KEV detections), keyed by CVE and source package; the host's own stored package matches
    /// are read for the release-upgrade rule. A host that is not Ubuntu-family, or whose release is not
    /// in <see cref="UbuntuRelease"/>, gets nothing.
    /// </summary>
    public async Task<HostVendorVerdicts> ForHostAsync(
        Guid hostId, string? osId, string? osVersion, IReadOnlyCollection<(string Cve, string? Package)> extraCves,
        CancellationToken cancellationToken)
    {
        var codename = UbuntuRelease.CodenameFor(osId, osVersion);
        if (codename is null) return None;

        // The ecosystems this host's packages are assessed under: its own, and for a derivative the
        // Ubuntu one its verified packages are assessed under.
        var hostFindings = await FindingsAsync([new(hostId, osId, osVersion)], cancellationToken);

        var cves = hostFindings.Select(f => f.CveId)
            .Concat(extraCves.Select(e => e.Cve)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var statuses = (await _repository.GetAsync(cves, DistroCveStatus.Ubuntu, cancellationToken))
            .GroupBy(s => s.CveId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<DistroCveStatus>)g.ToList(), StringComparer.OrdinalIgnoreCase);

        // The package a finding names decides which row is its verdict; a finding on a package Ubuntu
        // lists no status for on this release shows nothing rather than a neighbour's.
        var packages = hostFindings.GroupBy(f => f.CveId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(f => f.SourcePackage).ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        foreach (var (cve, package) in extraCves)
        {
            if (package is null) continue;
            if (!packages.TryGetValue(cve, out var set)) packages[cve] = set = new(StringComparer.OrdinalIgnoreCase);
            set.Add(package);
        }

        var verdicts = new Dictionary<string, VendorVerdictDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var (cve, rows) in statuses)
        {
            var mine = rows.Where(r => r.Release == codename &&
                (packages.TryGetValue(cve, out var p) && p.Contains(r.SourcePackage))).ToList();
            if (mine.Count == 0) continue;

            // Of several packages on one CVE, the one that most needs saying: a fix beats nothing.
            var chosen = mine.OrderBy(Rank).First();
            verdicts[cve] = new VendorVerdictDto(
                chosen.Status, chosen.FixedVersion, UbuntuRelease.Describe(chosen.Status, chosen.FixedVersion, chosen.IsEsm),
                UbuntuRelease.NoVendorFix(chosen.Status), chosen.Status == "not-affected");
        }

        // The release-upgrade rule is for exploited or critical findings, which is all that is read.
        var release = UpgradeFor(codename, packages, cve => statuses.GetValueOrDefault(cve) ?? []);
        return new(verdicts, release);
    }

    /// <summary>One Ubuntu-family host's operating-system facts.</summary>
    public record HostFacts(Guid HostId, string? OsId, string? OsVersion);

    /// <summary>The hosts, among these, that only a release upgrade can bring up to date, each with the
    /// text for its row. Bulk, for the Autonomy page: two queries however many hosts there are.</summary>
    public async Task<IReadOnlyDictionary<Guid, ReleaseUpgradeDto>> ReleaseUpgradesAsync(
        IReadOnlyCollection<HostFacts> hosts, CancellationToken cancellationToken)
    {
        var ubuntu = hosts.Where(h => UbuntuRelease.CodenameFor(h.OsId, h.OsVersion) is not null).ToList();
        var findings = await FindingsAsync(ubuntu, cancellationToken);
        var statuses = (await _repository.GetAsync(
                findings.Select(f => f.CveId).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), DistroCveStatus.Ubuntu, cancellationToken))
            .ToLookup(s => s.CveId, StringComparer.OrdinalIgnoreCase);

        var result = new Dictionary<Guid, ReleaseUpgradeDto>();
        foreach (var host in ubuntu)
        {
            var codename = UbuntuRelease.CodenameFor(host.OsId, host.OsVersion)!;
            var mineFindings = findings.Where(f => f.HostId == host.HostId)
                .GroupBy(f => f.CveId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(f => f.SourcePackage).ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
            var upgrade = UpgradeFor(codename, mineFindings, cve => statuses[cve].ToList());
            if (upgrade is not null) result[host.HostId] = upgrade;
        }

        return result;
    }

    private async Task<IReadOnlyList<HostPackageFinding>> FindingsAsync(
        IReadOnlyCollection<HostFacts> hosts, CancellationToken cancellationToken)
    {
        var ecosystems = hosts.Select(h => OsvEcosystem.For("ubuntu", h.OsVersion)).Where(e => e is not null).Cast<string>().Distinct().ToList();
        var raw = await _repository.GetHostPackageFindingsAsync(hosts.Select(h => h.HostId).ToList(), ecosystems, cancellationToken);
        var byHost = hosts.ToDictionary(h => h.HostId);
        // A host's own ecosystem only, and for a derivative only the packages verified against the Ubuntu archive.
        return raw.Where(f => byHost.TryGetValue(f.HostId, out var h) &&
            f.Ecosystem == OsvEcosystem.For("ubuntu", h.OsVersion) &&
            (string.Equals(h.OsId?.Trim(), "ubuntu", StringComparison.OrdinalIgnoreCase) || f.Archive == OsvEcosystem.UbuntuArchiveFor(h.OsId, h.OsVersion))).ToList();
    }

    private static ReleaseUpgradeDto? UpgradeFor(
        string codename, IReadOnlyDictionary<string, HashSet<string>> packagesByCve,
        Func<string, IReadOnlyList<DistroCveStatus>> statusesOf)
    {
        var upgrades = new List<(ReleaseUpgradeCveDto Cve, string TargetVersion)>();
        foreach (var (cve, packages) in packagesByCve)
        {
            var rows = statusesOf(cve);
            var mine = rows.Where(r => r.Release == codename && packages.Contains(r.SourcePackage)).ToList();
            if (mine.Count == 0) continue;
            var chosen = mine.OrderBy(Rank).First();
            // Only a host whose own packages Ubuntu will not fix on this release: Rank puts released, needed and pending
            // ahead of ignored and deferred, so none of this host's packages is in those states. Without this, another
            // package of the CVE that the host does not have could meet the rule's check for it.
            if (chosen.Status is not ("ignored" or "deferred")) continue;
            if (UbuntuRelease.UpgradeThatClears(codename, rows) is { } u)
                upgrades.Add((new(cve, chosen.Status, u.Status,
                    $"Release upgrade needed: Ubuntu fixed {cve} in {u.Version} but not in {UbuntuRelease.VersionOf(codename)} (status {chosen.Status})"),
                    u.Version));
        }

        if (upgrades.Count == 0) return null;
        var from = UbuntuRelease.VersionOf(codename)!;
        // The newest of the nearest releases that clear each CVE: the one upgrade that clears them all.
        var target = upgrades.Select(x => x.TargetVersion).OrderBy(v => v, StringComparer.Ordinal).Last();
        return new(from, target, upgrades.Select(x => x.Cve).OrderBy(x => x.Cve, StringComparer.Ordinal).ToList(),
            $"Release upgrade needed: Ubuntu {from} will not get fixes for {upgrades.Count} exploited or critical " +
            $"vulnerabilit{(upgrades.Count == 1 ? "y" : "ies")}; Ubuntu {target} or later clears {(upgrades.Count == 1 ? "it" : "them")}.");
    }

    private static int Rank(DistroCveStatus row) => row.Status switch
    {
        // A normal fix first, then one that needs Ubuntu Pro, then the rest.
        "released" => row.IsEsm ? 1 : 0,
        "needed" => 2,
        "pending" => 3,
        "deferred" => 4,
        "ignored" => 5,
        "needs-triage" => 6,
        "not-affected" => 7,
        _ => 8,
    };
}
