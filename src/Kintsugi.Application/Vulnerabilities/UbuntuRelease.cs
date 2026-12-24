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
    /// <remarks>Not <c>not-affected</c>: that release has nothing to fix, which is a different thing to say.</remarks>
    public static bool NoVendorFix(string status) => status is "deferred" or "ignored";

    /// <summary>The line shown beside a finding.</summary>
    public static string Describe(string status, string? fixedVersion, bool esm = false) => status switch
    {
        "released" when esm => $"Ubuntu: fixed in {(fixedVersion is { Length: > 0 } ? fixedVersion : "a newer version")} through Ubuntu Pro (ESM) only: "
            + "a patch run clears it only on a device attached to Ubuntu Pro",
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

    /// <summary>The release-upgrade rule, for one CVE and one host release. This release will not fix it
    /// (<c>ignored</c> or <c>deferred</c>, and nothing <c>released</c> or <c>needed</c>), and a later LTS really does:
    /// some package there is <c>released</c> or <c>not-affected</c>, and **no** package of the CVE there is
    /// <c>ignored</c>, <c>deferred</c> or <c>needed</c>. A later-release row counts only for a package that is not
    /// already released or not-affected on the host's own release: firefox being "not affected" everywhere says
    /// nothing about the package the host is actually stuck on.
    /// <para>Checked against the saved real CVE-2024-9680: mozjs91 is ignored on 22.04 and gone from 24.04, but
    /// GNOME's mozjs115 and mozjs102 are ignored there, so an upgrade fixes nothing and this returns null. The
    /// finding's own Ubuntu status (ignored) is what says why it is still open.</para>
    /// Computed at read time and never stored; nothing runs an upgrade.</summary>
    public static (string Version, string Codename, string Status)? UpgradeThatClears(
        string hostCodename, IReadOnlyCollection<DistroCveStatus> statusesForCve)
    {
        var mine = statusesForCve.Where(s => s.Release == hostCodename).ToList();
        // A fix released only through ESM is not a normal fix, here or on a later release (see DistroCveStatus.IsEsm).
        if (!mine.Any(s => s.Status is "ignored" or "deferred") || mine.Any(s => s.Status == "needed" || (s.Status == "released" && !s.IsEsm))) return null;
        var alreadyClearHere = mine.Where(s => s.Status is "not-affected" || (s.Status == "released" && !s.IsEsm))
            .Select(s => s.SourcePackage).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var later in LaterLts(hostCodename))
        {
            var there = statusesForCve.Where(s => s.Release == later.Codename).ToList();
            if (there.Any(s => s.Status is "ignored" or "deferred" or "needed" or "needs-triage" or "pending")) continue;
            var cleared = there.FirstOrDefault(s => (s.Status == "not-affected" || (s.Status == "released" && !s.IsEsm)) && !alreadyClearHere.Contains(s.SourcePackage));
            if (cleared is not null) return (later.Version, later.Codename, cleared.Status);
        }

        return null;
    }
}
