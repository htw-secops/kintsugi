namespace Kintsugi.Application.UpgradePaths;

/// <summary>
/// Two facts about one installation that decide whether patching it can ever work, shared by the
/// agent's work list (<c>UpgradePathRepository.GetStatusesAsync</c>) and the failure reconciler
/// (<c>PatchFailureReconciler</c>) so the two never disagree about the same row.
/// </summary>
public static class InstallationRules
{
    /// <summary>
    /// Whether an agent will pass <paramref name="identifier"/> to a script as <c>--appId</c>. The mirror
    /// of each agent's <c>upgrade::reject_unsafe_script_argument</c>: empty, a dot entry, a path
    /// separator or a control character is refused there, after the script has been fetched and the
    /// failure reported. winget names a package it could not match to any source by a local id that
    /// always carries a backslash (<c>ARP\Machine\X64\{GUID}</c>, <c>MSIX\Name_1.0_x64__hash</c>), and
    /// winget cannot upgrade by such an id anyway, so serving one made a failed patch every cycle.
    /// </summary>
    public static bool IsUsableIdentifier(string? identifier) =>
        !string.IsNullOrEmpty(identifier)
        && identifier is not "." and not ".."
        && !identifier.Any(c => c is '/' or '\\' || char.IsControl(c));

    /// <summary>
    /// Whether the agent may be served an upgrade for <paramref name="row"/> at all: false for an application the Windows
    /// agent found only in per-user installs (<see cref="Installation.PerUserOnly"/>), never machine-wide (IP-1176).
    /// </summary>
    /// <remarks>
    /// Every upgrade an agent runs runs as SYSTEM (or root), and SYSTEM cannot update a copy one person installed for
    /// themselves: an AI-written script finds no machine-wide install and exits 1 ("installed per user only", IP-1169's
    /// Docker Desktop, DBeaver and Firefox scripts), and winget as SYSTEM installs a Scope: user package for SYSTEM and
    /// leaves the person's copy where it was (Logi Tune, IAP Desktop, IP-1170). So the row failed at every hourly check-in
    /// for ever. The second kind reaches this rule only from the Windows agent that flags a winget row whose name is in a
    /// user hive and in no HKLM view (<c>system_info::per_user_registry_names</c>); an older agent sends it as an ordinary
    /// winget row, which this cannot tell apart. Running the update as the signed-in person was rejected in IP-941, and IP-1165 forbids SYSTEM acting on
    /// anything taken from a user hive, so the work list leaves the upgrade out instead. An application installed both
    /// machine-wide and per user is not per-user-only (the agent sends the flag only when no machine-wide copy exists), so
    /// the machine copy is still served. Only the upgrade: a software title's removal of a per-user app is an action row,
    /// built apart from this, and IP-1165's per-user removals (<c>msiexec /x {GUID}</c>, the exact AppData folder) depend
    /// on it. Visibility is unchanged: the inventory, the counts, the Vulnerabilities screens and Vanta still read the
    /// installation as behind, because it is.
    /// </remarks>
    public static bool IsServedAnUpgrade(Installation row) => !row.PerUserOnly;

    /// <summary>One installation as these rules need to see it.</summary>
    public readonly record struct Installation(
        string Name, string Version, string? Identifier, Guid? ParentApplicationId, bool? UpdateAvailable, bool PerUserOnly);

    /// <summary>
    /// Whether <paramref name="row"/> is an older registration of a package another row on the same host
    /// already holds at <paramref name="target"/> (or <paramref name="alternativeTarget"/>) or newer.
    /// </summary>
    /// <remarks>
    /// A Visual C++ v14 runtime upgraded by a newer bundle can leave the old bundle's uninstall entry
    /// behind ("2015-2019 ... 14.28" beside "v14 ... 14.52"), and winget lists both under one id,
    /// Microsoft.VCRedist.2015+.x64. `winget upgrade` finds the package current and exits 0, the old entry
    /// stays, and the agent reported "still at 14.28" every cycle. Same manager, same catalog id and a
    /// different name is what marks it; the other row must be a version the agent itself vouches for
    /// (no pending-update verdict, not per-user only, which reports the lowest of whoever is signed in).
    /// <para>
    /// The other mark is a name that differs only in the build at its end (<see cref="IsLaterBuildOfSameName"/>).
    /// Each Visual C++ 2008 SP1 build is its own MSI product with its own uninstall entry, so
    /// "... x64 9.0.30729.6161" installs beside "... x64 9.0.30729.17", which keeps its registry key as its id
    /// and its version for good: 680 PCs read as behind and 188 failed every cycle, though 661 had 6161.
    /// </para>
    /// </remarks>
    public static bool IsSuperseded(
        Installation row, IEnumerable<Installation> sameHost, string? target, string? alternativeTarget = null) =>
        IsLowerEntryOfSameName(row, sameHost)
        || sameHost.Any(other =>
            other.ParentApplicationId == row.ParentApplicationId
            && !string.Equals(other.Name, row.Name, StringComparison.OrdinalIgnoreCase)
            && ((row.ParentApplicationId is not null
                    && IsUsableIdentifier(row.Identifier)
                    && string.Equals(other.Identifier, row.Identifier, StringComparison.OrdinalIgnoreCase))
                || IsLaterBuildOfSameName(row.Name, other.Name))
            && other.UpdateAvailable != true
            && !other.PerUserOnly
            && (VersionComparer.IsAtLeast(other.Version, target) || VersionComparer.IsAtLeast(other.Version, alternativeTarget)));

    /// <summary>
    /// Whether another installation on the same host has exactly <paramref name="row"/>'s name (trimmed, any case) and
    /// a higher version, so that only the highest one is judged (IP-1212).
    /// </summary>
    /// <remarks>
    /// The Visual C++ 2005 x64 SP1 install (8.0.61000) leaves the RTM entry (8.0.50727.42) beside it, under one name. Only
    /// the lower one is ever "behind", so it was offered, "patched" and offered again every day on several PCs for ever.
    /// Only the highest version of a name is evaluated; the others are never served and never counted as pending, and a
    /// failure on one is closed by the reconciler like any other superseded registration. Two different names are two
    /// applications and are both judged. Both versions must be readable, and the higher one must not be a per-user-only
    /// row, whose version is the lowest among whoever is signed in and so proves nothing.
    /// </remarks>
    public static bool IsLowerEntryOfSameName(Installation row, IEnumerable<Installation> sameHost) =>
        VersionComparer.IsReadable(row.Version)
        && sameHost.Any(other =>
            other.ParentApplicationId == row.ParentApplicationId
            && string.Equals(other.Name.Trim(), row.Name.Trim(), StringComparison.OrdinalIgnoreCase)
            && !other.PerUserOnly
            && VersionComparer.IsReadable(other.Version)
            && VersionComparer.IsNewer(other.Version, row.Version));

    /// <summary>
    /// Whether two names are the same up to a trailing dotted version, and those versions differ only in their
    /// last component: "... x64 9.0.30729.17" and "... x64 9.0.30729.6161". Requiring the rest to match keeps
    /// side-by-side lines apart, since "Runtime 6.0.36" beside "Runtime 8.0.11" are two applications, not two builds.
    /// Which of the two is newer is left to the caller's version check.
    /// </summary>
    public static bool IsLaterBuildOfSameName(string name, string other)
    {
        var a = name.Trim();
        var b = other.Trim();
        var cutA = a.LastIndexOf(' ');
        var cutB = b.LastIndexOf(' ');
        if (cutA <= 0 || cutB <= 0 || !string.Equals(a[..cutA], b[..cutB], StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var partsA = a[(cutA + 1)..].Split('.');
        var partsB = b[(cutB + 1)..].Split('.');
        return partsA.Length >= 2
            && partsA.Length == partsB.Length
            && partsA.Concat(partsB).All(part => part.Length > 0 && part.All(char.IsAsciiDigit))
            && partsA[..^1].SequenceEqual(partsB[..^1]);
    }

    /// <summary>
    /// Whether an installation whose version cannot be read is behind, judged against the version Kintsugi itself last
    /// installed on this host: true or false when that settles it, null when it does not apply and the usual verdict
    /// (the package manager's, then the version comparison) stands.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An application whose uninstall entry has no DisplayVersion is reported as "Unknown" (winget) or "unknown" (the
    /// agent's own fallback), and both usual verdicts call that behind whatever the latest is: winget orders Unknown
    /// below every version and sets the Available column, and <see cref="VersionComparer.IsNewer"/> says yes to a version
    /// it cannot read. Neither changes after an install, because the install does not add the DisplayVersion either. So
    /// Google Cloud SDK on a Windows server was reinstalled at 595.0.0 at every hourly check-in, each one reported as a
    /// success (the agent's read-back takes an unreadable version on the script's word), and the next inventory said
    /// "Unknown" again (IP-1152).
    /// </para>
    /// <para>
    /// The fix is to remember what was installed rather than to trust a reading that cannot change: once a Kintsugi
    /// install of this application on this host succeeded and reported a readable version (the newest ApplicationPatched
    /// event for it), only a latest version newer than that is offered. So it is installed once, not every run, and a
    /// genuinely newer release (a security fix included) is still offered and installed, after which that one is
    /// remembered. Before Kintsugi has ever installed it, nothing is known and the usual verdict stands, so it is
    /// installed once as before. A readable installed version is never second-guessed: this applies only when the
    /// inventory cannot say. Visibility is unchanged: the inventory row still reads "Unknown", and the host page's
    /// pending list (the agent's own verdict, <see cref="Kintsugi.Domain.Entities.InstalledApplication.UpdateAvailable"/>)
    /// still lists it.
    /// </para>
    /// </remarks>
    /// <param name="installedVersion">The version the inventory reports.</param>
    /// <param name="latestVersion">The upgrade path's latest version.</param>
    /// <param name="lastInstalledByKintsugi">The version the newest successful Kintsugi install of it on this host
    /// reported, or null when there is none (or it reported no readable version, such as "removed").</param>
    public static bool? UpdateAvailableSinceKintsugiInstall(string installedVersion, string? latestVersion, string? lastInstalledByKintsugi) =>
        VersionComparer.IsReadable(installedVersion) || !VersionComparer.IsReadable(lastInstalledByKintsugi)
            ? null
            : VersionComparer.IsNewer(latestVersion, lastInstalledByKintsugi!);
}
