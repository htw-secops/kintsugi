using Kintsugi.Application.Common.Interfaces;
using Kintsugi.Application.UpgradePaths;
using Kintsugi.Domain.Entities;
using Kintsugi.Domain.Enums;

namespace Kintsugi.Application.PatchFailures;

/// <summary>How many outstanding failures were compared against inventory, and how many of those
/// turned out to be false positives and were closed.</summary>
public record ReconcileResult(int Checked, int Resolved);

/// <summary>
/// Compares outstanding patch failures with what the host's inventory now says is installed, and
/// closes the ones the inventory proves are not problems.
/// </summary>
/// <remarks>
/// <para>
/// Why this exists: a failure row is opened when an attempt fails, and until now only a success
/// report from the agent closed it. An application that updates itself afterwards (a self-updating
/// cask, a per-user install), or whose "failure" was a package manager exiting non-zero after the
/// upgrade actually worked, stayed on the Failed Updates screen forever with nobody able to act on
/// it.
/// </para>
/// <para>
/// The rule is conservative on purpose: close only when the host's reported version is provably the
/// same as or higher than the version the failed attempt was reaching for (or the upgrade path's
/// current latest), and the agent is not reporting an update still pending for it. An unreadable
/// version never resolves anything. A row is also stamped with the time it was checked, resolved or
/// not, so the screen can say "last verified".
/// </para>
/// <para>
/// It reads the last inventory the agent sent. It does not ask the device — a fresh read waits for
/// the agent's next hourly check-in.
/// </para>
/// </remarks>
public class PatchFailureReconciler
{
    private readonly IPatchFailureRepository _failures;
    private readonly IInstalledApplicationRepository _installed;
    private readonly IUpgradePathRepository _paths;
    private readonly ISoftwareTitleRepository _titles;
    private readonly IHostRepository _hosts;

    public PatchFailureReconciler(
        IPatchFailureRepository failures,
        IInstalledApplicationRepository installed,
        IUpgradePathRepository paths,
        ISoftwareTitleRepository titles,
        IHostRepository hosts)
    {
        _failures = failures;
        _installed = installed;
        _paths = paths;
        _titles = titles;
        _hosts = hosts;
    }

    /// <summary>Reconciles every outstanding failure, optionally narrowed to one host and/or one
    /// application. The caller saves.</summary>
    public async Task<ReconcileResult> ReconcileAsync(
        Guid? hostId, string? applicationName, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        var outstanding = hostId is { } id
            ? await _failures.GetOutstandingForHostAsync(id, cancellationToken)
            : await _failures.GetAllOutstandingAsync(cancellationToken);

        return await ReconcileAsync(
            outstanding.Where(f => string.IsNullOrWhiteSpace(applicationName)
                || string.Equals(f.ApplicationName, applicationName, StringComparison.OrdinalIgnoreCase)).ToList(),
            null, nowUtc, cancellationToken);
    }

    /// <summary>
    /// <paramref name="knownInventory"/>, when given, is the inventory to use for every failure
    /// passed in (they must all be one host's) instead of reading it back — the inventory handler
    /// has just replaced that host's rows and not yet saved, so a read would see the old ones.
    /// </summary>
    public async Task<ReconcileResult> ReconcileAsync(
        IReadOnlyList<PatchFailure> failures, IReadOnlyList<InstalledApplication>? knownInventory,
        DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        var resolved = 0;
        var inventoryByHost = new Dictionary<Guid, IReadOnlyList<InstalledApplication>>();
        var pathsByName = new Dictionary<string, IReadOnlyList<UpgradePath>>(StringComparer.OrdinalIgnoreCase);
        // Read only when a failed removal is among the failures, which most check-ins have none of.
        IReadOnlyList<SoftwareTitle>? titles = null;
        var hostsById = new Dictionary<Guid, Host?>();
        // Read only for a "Windows was shutting down" row, the one failure a boot closes.
        var bootByHost = new Dictionary<Guid, DateTimeOffset?>();

        foreach (var failure in failures)
        {
            if (failure.Resolution != PatchFailureResolution.Outstanding)
            {
                continue;
            }

            if (knownInventory is not null)
            {
                inventoryByHost[failure.HostId] = knownInventory;
            }

            if (!inventoryByHost.TryGetValue(failure.HostId, out var inventory))
            {
                inventory = await _installed.GetByHostIdAsync(failure.HostId, cancellationToken);
                inventoryByHost[failure.HostId] = inventory;
            }

            if (!pathsByName.TryGetValue(failure.ApplicationName, out var paths))
            {
                paths = await _paths.GetAllForApplicationAsync(failure.ApplicationName, cancellationToken);
                pathsByName[failure.ApplicationName] = paths;
            }

            var installed = inventory.FirstOrDefault(a =>
                string.Equals(a.Name, failure.ApplicationName, StringComparison.OrdinalIgnoreCase));
            // Only the path of the platform the failure happened on: another platform's latest version
            // is a different build and may be lower or a different shape, and is no proof about this one.
            // A failure with no platform (its path was gone when it was reported) has only the version
            // its own attempt was reaching for.
            var path = failure.Platform is null
                ? null
                : paths.FirstOrDefault(p => string.Equals(p.Platform, failure.Platform, StringComparison.OrdinalIgnoreCase));

            failure.MarkVerified(nowUtc);
            if (failure.FailureSignature is null)
            {
                // Rows reported before signatures existed pick one up on their next check. They are given the
                // text-rule category first, so the signature is the one a new report of the same problem
                // gets; hashed with a null category it would never match, and one problem would show as
                // two groups. A row the rules cannot name keeps ScriptError until the AI pass settles it,
                // and that pass re-signs it.
                if (failure.FailureCategory is null)
                {
                    failure.SetCategory(FailureClassifier.Classify(failure.Details));
                }

                failure.SetSignature(FailureText.Signature(failure.ApplicationName, failure.FailureCategory, failure.Details));
            }

            // The agent's own "update pending" verdict outranks any version comparison: Snap and Flatpak
            // ship rebuilds under an unchanged version string, so a failed same-version refresh would
            // otherwise read as already done (see InstalledApplication.UpdateAvailable).
            //
            // A per-user-only Windows application is no proof either: its version is the lowest among the
            // users signed in right now, so when user A (who failed to update) signs out, user B's newer copy
            // would make A's real failure read as fixed (see InstalledApplication.PerUserOnly).
            //
            // A failed install or uninstall (a software title's action row) is never closed by a version. A
            // failed uninstall leaves the app installed, often at the path's latest version, which
            // IsProvablyUpToDate would read as "done", so the row would close and reopen on every hourly retry.
            //
            // A failed uninstall is closed once the work list would never serve it again, though, because the agent's
            // success report will then never come (IsRemovalNoLongerServed). An Office 2010 whose files had gone,
            // removed by hand, sat on Failed Updates for good with 92 tries; so did a Splashtop removal on a server
            // after its title became an end-user devices' one (IP-1141), the app still listed but never served. A
            // failed install is still closed only by the agent's success report.
            if (IsRemovalFailure(failure.AttemptedVersion))
            {
                titles ??= await _titles.GetAllAsync(cancellationToken);
                if (!hostsById.TryGetValue(failure.HostId, out var host))
                {
                    host = await _hosts.GetByIdAsync(failure.HostId, cancellationToken);
                    hostsById[failure.HostId] = host;
                }

                if (host is not null && IsRemovalNoLongerServed(failure.ApplicationName, host, inventory, titles))
                {
                    failure.Resolve(PatchFailureResolution.NoLongerApplicable);
                    resolved++;
                }

                continue;
            }

            // "Windows was shutting down" says nothing about the update (OperatingSystemUpdateFailure), so once the PC has booted
            // since its last failure the shutdown is over: the row closes, and a next attempt that fails opens it again with the
            // real cause. It used to wait for the next install that worked, which kept it on Patch Health for days, and for good
            // on a PC that then went offline (IP-1153). Both times are the agent's clock. No reported boot leaves it alone.
            if (OperatingSystemUpdateFailure.IsShutdown(failure.ApplicationName, failure.Details))
            {
                if (!bootByHost.TryGetValue(failure.HostId, out var booted))
                {
                    booted = (await _hosts.GetByIdAsync(failure.HostId, cancellationToken))?.LastBootUtc;
                    bootByHost[failure.HostId] = booted;
                }

                if (booted > failure.LastFailedUtc)
                {
                    failure.Resolve(PatchFailureResolution.NoLongerApplicable);
                    resolved++;
                }

                continue;
            }

            // An operating-system failure ("macOS", "Windows", "Linux") is never in the application inventory,
            // so nothing below may read its absence as anything.
            if (IsActionFailure(failure.AttemptedVersion) || OperatingSystemUpdateFailure.IsOperatingSystem(failure.ApplicationName))
            {
                continue;
            }

            // An upgrade of an application a Prohibited title is removing from this host is closed (IP-1191): the work list
            // drops that upgrade row (GetUpgradeStatusesQueryHandler's `dropped`, which asks the same SoftwareTitle.Detects),
            // so no success report will come. PDF Architect 9 failed on 28 PCs, its uninstaller waiting for a click, while a
            // Prohibited "PDF Architect" removed it from all of them. Whether or not the app is still in the inventory: the
            // title's removal is what happens to it next, so the 7-day absence grace below (there to keep a broken upgrade's
            // host visible) has nothing to protect.
            titles ??= await _titles.GetAllAsync(cancellationToken);
            if (!hostsById.TryGetValue(failure.HostId, out var upgradeHost))
            {
                upgradeHost = await _hosts.GetByIdAsync(failure.HostId, cancellationToken);
                hostsById[failure.HostId] = upgradeHost;
            }

            if (upgradeHost is not null
                && IsUpgradeOfProhibitedApplication(failure.ApplicationName, installed?.ApplicationIdentifier, upgradeHost, inventory, titles))
            {
                failure.Resolve(PatchFailureResolution.NoLongerApplicable);
                resolved++;
                continue;
            }

            if (installed is not null
                && installed.UpdateAvailable != true
                && !installed.PerUserOnly
                && (IsProvablyUpToDate(installed.Version, failure.AttemptedVersion, path?.LatestVersion)
                    || InstallationRules.IsSuperseded(AsRule(installed), inventory.Select(AsRule), failure.AttemptedVersion, path?.LatestVersion)))
            {
                failure.Resolve(PatchFailureResolution.FalsePositiveAutoResolved);
                resolved++;
            }
            else if (installed is not null
                && !installed.PerUserOnly
                && InstallationRules.IsLowerEntryOfSameName(AsRule(installed), inventory.Select(AsRule)))
            {
                // The work list never serves the lower of two same-name entries (IP-1212), so no success report will come.
                failure.Resolve(PatchFailureResolution.FalsePositiveAutoResolved);
                resolved++;
            }
            else if (WillNeverBeRetried(failure, installed, inventory, path, nowUtc))
            {
                failure.Resolve(PatchFailureResolution.NoLongerApplicable);
                resolved++;
            }
        }

        return new ReconcileResult(failures.Count, resolved);
    }

    private static InstallationRules.Installation AsRule(InstalledApplication a) =>
        new(a.Name, a.Version, a.ApplicationIdentifier, a.ParentApplicationId, a.UpdateAvailable, a.PerUserOnly);

    /// <summary>How long after its last failure an absent application's failure stays open: long enough for a
    /// broken upgrade that removed the app to be seen on Failed Updates; the daily reconcile closes it after.</summary>
    public static readonly TimeSpan AbsenceGracePeriod = TimeSpan.FromDays(7);

    /// <summary>
    /// Whether the agent will never run this failure's patch again, so no success report will ever close it:
    /// the application is gone from an inventory that would have listed it, it is still there with no
    /// identifier the agent will pass to a Script row's <c>--appId</c>, its own package manager says it has
    /// no update pending, or it is installed for one person only (<see cref="InstallationRules.IsServedAnUpgrade"/>).
    /// </summary>
    /// <remarks>
    /// "Would have listed it" is the guard against a scan that half-failed. A package-manager failure counts an
    /// absence only when that manager's row is in the inventory with at least one package under it, so a
    /// `winget list` that failed on one check-in cannot close every winget failure the host has. A failure with
    /// no platform (nothing resolved when it was reported) has no path to be retried on in the first place,
    /// and the screen already says it cannot offer a fix, so it is left alone.
    /// <para>
    /// An absence also closes a failure only once it is older than <see cref="AbsenceGracePeriod"/>: an upgrade that
    /// removed the old version and then failed to install the new one (an MSI major upgrade, a brew cask) leaves
    /// the app absent too, and that host must stay on Failed Updates rather than close on its next check-in.
    /// </para>
    /// </remarks>
    public static bool WillNeverBeRetried(
        PatchFailure failure, InstalledApplication? installed, IReadOnlyList<InstalledApplication> inventory, UpgradePath? path,
        DateTimeOffset nowUtc)
    {
        if (failure.Platform is null)
        {
            return false;
        }

        if (installed is null)
        {
            if (nowUtc - failure.LastFailedUtc <= AbsenceGracePeriod)
            {
                return false;
            }

            if (PlatformBucket.PackageManagerNameFrom(failure.Platform) is not { } manager)
            {
                return inventory.Any(a => a.ParentApplicationId is null);
            }

            var managerRow = inventory.FirstOrDefault(a =>
                a.ParentApplicationId is null && string.Equals(PackageManagerCatalog.Canonicalize(a.Name), manager, StringComparison.OrdinalIgnoreCase));
            return managerRow is not null && inventory.Any(a => a.ParentApplicationId == managerRow.Id);
        }

        // Installed for one person only: the work list serves it no upgrade (InstallationRules.IsServedAnUpgrade), so the
        // agent will never run this patch again and no success report will come (IP-1176). Failed Updates says why.
        if (!InstallationRules.IsServedAnUpgrade(AsRule(installed)))
        {
            return true;
        }

        // The host's own package manager says nothing is pending for this installation, so the work list
        // serves it no patch (UpgradePathRepository.InstallationUpdateStatus). Several winget packages share
        // the name "Node.js": PCs on the newest Node 24 failed every cycle against Node 26's 26.12.1.
        if (installed.UpdateAvailable == false)
        {
            return true;
        }

        return path?.Method == UpgradeMethod.Script && !InstallationRules.IsUsableIdentifier(installed.ApplicationIdentifier);
    }

    /// <summary>
    /// The <c>attemptedVersion</c> values the agents send for a software title's action row (IP-881's
    /// <c>report_outcome</c>): "installed" for an install, "removed" for an uninstall. A real version
    /// is never one of these words, so they mark the failure as an action's.
    /// </summary>
    public static readonly IReadOnlySet<string> ActionAttemptedVersions =
        new HashSet<string>(["installed", "removed"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a failure came from a software title's install or uninstall rather than an upgrade.</summary>
    public static bool IsActionFailure(string? attemptedVersion) =>
        attemptedVersion is not null && ActionAttemptedVersions.Contains(attemptedVersion.Trim());

    /// <summary>Whether a failure came from a software title's uninstall.</summary>
    public static bool IsRemovalFailure(string? attemptedVersion) =>
        string.Equals(attemptedVersion?.Trim(), "removed", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the work list would no longer serve a failed removal to its host, so no success report will ever close
    /// it: no Prohibited title of its name both applies to the host (<see cref="SoftwareTitle.AppliesTo"/>: assigned
    /// to it, for its role and operating system, its package manager present) and detects something in its inventory
    /// (<see cref="SoftwareTitle.IsInstalledOn"/>). That is the rule <c>GetUpgradeStatusesQueryHandler</c> serves a
    /// removal by; a push never serves one (<see cref="SoftwareTitle.WhyNotInstallableOn"/> refuses a Prohibited
    /// title). So the software having gone closes the row, and so does the title no longer applying to this host while
    /// the software stays. An empty inventory proves nothing.
    /// </summary>
    /// <remarks>
    /// No grace period, unlike an upgrade's absence (<see cref="AbsenceGracePeriod"/>): there, absence can mean the
    /// upgrade broke the app; here it is the outcome the removal wanted. A scan that missed the app, or a title
    /// unassigned for a moment, closes the row for one check-in at most: the next work list that serves the removal
    /// again leads to a new failure, which reopens the row with its count and first-failed date.
    /// </remarks>
    public static bool IsRemovalNoLongerServed(
        string applicationName, Host host, IReadOnlyList<InstalledApplication> inventory, IEnumerable<SoftwareTitle> titles) =>
        inventory.Count > 0
        && !titles.Any(t => t.Mode == SoftwareMode.Prohibited
            && string.Equals(t.Name, applicationName, StringComparison.OrdinalIgnoreCase)
            && t.AppliesTo(host.Id, PlatformBucket.From(host.OperatingSystem), host.Role, inventory)
            && t.IsInstalledOn(inventory));

    /// <summary>
    /// Whether a Prohibited title both applies to the host (<see cref="SoftwareTitle.AppliesTo"/>) and detects an application
    /// of this name (<see cref="SoftwareTitle.Detects"/>, the matcher <see cref="SoftwareTitle.IsInstalledOn"/> uses): the
    /// application is being removed, so the work list serves it no upgrade (<c>GetUpgradeStatusesQueryHandler</c> drops the
    /// rows <see cref="SoftwareTitle.DetectedIn"/> finds under the same two conditions). Unlike
    /// <see cref="IsRemovalNoLongerServed"/> it does not need the app in the inventory.
    /// </summary>
    public static bool IsUpgradeOfProhibitedApplication(
        string applicationName, string? applicationIdentifier, Host host, IReadOnlyList<InstalledApplication> inventory,
        IEnumerable<SoftwareTitle> titles) =>
        titles.Any(t => t.Mode == SoftwareMode.Prohibited
            && t.Detects(applicationName, applicationIdentifier)
            && t.AppliesTo(host.Id, PlatformBucket.From(host.OperatingSystem), host.Role, inventory));

    /// <summary>Installed is at least the version the failed attempt was reaching for, or at least
    /// the path's current latest. Either known target being met is enough; neither being known (or
    /// readable) means no proof.</summary>
    public static bool IsProvablyUpToDate(string installedVersion, string? attemptedVersion, string? latestVersion) =>
        VersionComparer.IsAtLeast(installedVersion, attemptedVersion)
        || VersionComparer.IsAtLeast(installedVersion, latestVersion);
}
