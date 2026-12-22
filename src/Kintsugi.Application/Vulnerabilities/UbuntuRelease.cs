using Kintsugi.Domain.Entities;

namespace Kintsugi.Application.Vulnerabilities;

/// <summary>
/// Ubuntu's release codenames and what its security team's status for one means to an administrator
/// (IP-1341). The one table of version → codename in the code; Ubuntu keys its CVE data on the
/// codename, and OSV and <see cref="OsvEcosystem"/> on the version.
/// </summary>
public static class UbuntuRelease
{
    /// <summary>The LTS releases, oldest first. 26.04's codename is read from Ubuntu's own CVE data
    /// (<c>resolute</c>); add the next LTS here the day Ubuntu names it.</summary>
    private static readonly (string Version, string Codename)[] Lts =
    [
        ("20.04", "focal"),
        ("22.04", "jammy"),
        ("24.04", "noble"),
        ("26.04", "resolute"),
    ];

    /// <summary>The codename for a host's os-release facts, or null for a distribution that is not
    /// Ubuntu-family or a version not in the table — in which case no verdict is shown rather than
    /// a guessed one. Pop!_OS shares Ubuntu's version numbers.</summary>
    public static string? CodenameFor(string? osId, string? osVersion)
    {
        if (!string.Equals(osId?.Trim(), "ubuntu", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(osId?.Trim(), "pop", StringComparison.OrdinalIgnoreCase))
            return null;
        var version = osVersion?.Trim();
        foreach (var (v, codename) in Lts)
            if (v == version) return codename;
        return null;
    }

    /// <summary>The LTS releases newer than <paramref name="codename"/>, nearest first.</summary>
    public static IReadOnlyList<(string Version, string Codename)> LaterLts(string codename)
    {
        var index = Array.FindIndex(Lts, l => l.Codename == codename);
        return index < 0 ? [] : Lts[(index + 1)..];
    }

    public static string? VersionOf(string codename) =>
        Lts.Where(l => l.Codename == codename).Select(l => l.Version).FirstOrDefault();

    /// <summary>"no fix available from the vendor" for these. It is the same wording IP-1263's
    /// containment steps use for a finding with no update.</summary>
    public static bool NoVendorFix(string status) => status is "deferred" or "ignored" or "not-affected";

    /// <summary>The line shown beside a finding.</summary>
    public static string Describe(string status, string? fixedVersion) => status switch
    {
        "released" => fixedVersion is { Length: > 0 } ? $"Ubuntu: fixed in {fixedVersion}" : "Ubuntu: fix released",
        "deferred" => "Ubuntu: no fix released (deferred)",
        "ignored" => "Ubuntu: no fix released (ignored)",
        "needed" => "Ubuntu: no fix released (needed)",
        "not-affected" => "Ubuntu: not affected",
        "needs-triage" => "Ubuntu: no fix released (not yet triaged)",
        "pending" => "Ubuntu: fix pending",
        "DNE" => "Ubuntu: package does not exist on this release",
        _ => $"Ubuntu: {status}",
    };

    /// <summary>The release-upgrade rule, for one CVE and one host release: its status is
    /// <c>ignored</c> or <c>deferred</c> and a later LTS has <c>released</c> or <c>not-affected</c>.
    /// Computed at read time and never stored; nothing runs an upgrade.</summary>
    public static (string Version, string Codename, string Status)? UpgradeThatClears(
        string hostCodename, IReadOnlyCollection<DistroCveStatus> statusesForCve)
    {
        var mine = statusesForCve.Where(s => s.Release == hostCodename).Select(s => s.Status).ToList();
        if (!mine.Any(s => s is "ignored" or "deferred") || mine.Any(s => s is "released" or "needed")) return null;
        foreach (var later in LaterLts(hostCodename))
        {
            var cleared = statusesForCve.FirstOrDefault(s => s.Release == later.Codename && s.Status is "released" or "not-affected");
            if (cleared is not null) return (later.Version, later.Codename, cleared.Status);
        }

        return null;
    }
}
