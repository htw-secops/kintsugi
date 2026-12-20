namespace Kintsugi.Application.PatchFailures;

/// <summary>
/// Recognises a failed <em>operating system</em> update among the Failed Updates rows and says, in
/// plain words, why it failed and what to do about it.
/// </summary>
/// <remarks>
/// <para>
/// The three agents file a failed OS update through the same route as a failed application, under
/// the application name <c>macOS</c>, <c>Windows</c> or <c>Linux</c> (<c>OS_FAILURE_APPLICATION_NAME</c>
/// in each agent's <c>os_update.rs</c>). Nothing but that name tells the two apart, so the names live
/// here once and the screen asks the server rather than guessing.
/// </para>
/// <para>
/// The explanation is read from the agent's captured output, which is whatever Windows Update, macOS
/// <c>softwareupdate</c> or the distribution's package manager printed. It is a best effort: the
/// patterns below are the failures actually seen in the field, and anything else gets an honest
/// "it failed, read the output" rather than a guess presented as a cause. Adding a pattern is adding
/// a row; nothing else has to change.
/// </para>
/// </remarks>
public static class OperatingSystemUpdateFailure
{
    public const string MacOs = "macOS";
    public const string Windows = "Windows";
    public const string Linux = "Linux";

    /// <summary>What the screen calls each one, since "Windows" alone in an Application column does
    /// not say it is the operating system rather than an application of that name.</summary>
    public static string? DisplayName(string applicationName) => applicationName switch
    {
        MacOs => "macOS update",
        Windows => "Windows Update",
        Linux => "Linux system update",
        _ => null
    };

    public static bool IsOperatingSystem(string applicationName) => DisplayName(applicationName) is not null;

    /// <summary>A short cause, a sentence saying why it happens, and what to do.</summary>
    /// <param name="KintsugiRepairs">The agent has a repair of its own still to try, so nothing is asked of a person yet.
    /// Failed Updates keeps such a row out of its outstanding queue for <see cref="Grace"/> (Shane, 2 Dec 2026: a
    /// failure is listed only when there is nothing else to try).</param>
    public sealed record Cause(string Title, string Explanation, string SuggestedFix, bool KintsugiRepairs = false)
    {
        /// <summary>How long a row Kintsugi is repairing stays out of the outstanding queue, counted from its first failure.</summary>
        public TimeSpan Grace { get; init; } = RepairGrace;
    }

    /// <summary>
    /// How long a failure the agent is still repairing stays out of the outstanding queue, counted from its first failure.
    /// Long enough for DISM and a second try; short enough that a repair which stalled still reaches a person.
    /// </summary>
    public static readonly TimeSpan RepairGrace = TimeSpan.FromDays(7);

    /// <summary>
    /// <see cref="RepairGrace"/> for a failure whose in-place repair install has been scheduled. The server cannot tell when
    /// that was, only when the row first failed, and a PC can fail for weeks before the install is scheduled: one that
    /// failed from 19 Nov 2026 had its repair install scheduled once Kintsugi had an ISO on 2 Dec, by when the week had long
    /// gone (Shane, 3 Dec 2026). Four weeks also covers waiting for mains power, the ISO's download and the restart prompt.
    /// A PC that is never restarted still reaches a person then.
    /// </summary>
    public static readonly TimeSpan RepairInstallGrace = TimeSpan.FromDays(28);

    /// <summary>Whether the agent is still repairing this failure by itself, so it is not yet a person's to look at.</summary>
    public static bool IsKintsugiRepairing(string applicationName, string details, DateTimeOffset firstFailedUtc, DateTimeOffset lastFailedUtc) =>
        Explain(applicationName, details) is { KintsugiRepairs: true } cause && lastFailedUtc - firstFailedUtc < cause.Grace;

    /// <summary>
    /// The cause of this failure, or null when <paramref name="applicationName"/> is an ordinary
    /// application. An operating-system failure whose output matches nothing known still gets a cause,
    /// an honest generic one.
    /// </summary>
    public static Cause? Explain(string applicationName, string details)
    {
        if (!IsOperatingSystem(applicationName))
        {
            return null;
        }

        var text = details ?? string.Empty;

        foreach (var rule in Rules)
        {
            if (rule.AppliesTo is not null && rule.AppliesTo != applicationName)
            {
                continue;
            }

            if (rule.Markers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            {
                return rule.Cause;
            }
        }

        return new Cause(
            "The update ran and failed",
            "The host started installing its operating system updates and the installer reported an error. "
            + "Kintsugi does not recognise this particular message.",
            "Read the output below for the exact error. If it keeps failing, the host's own update log has more.");
    }

    /// <summary>
    /// Whether this is the disk-space failure, which freeing space fixes with nothing else to do. The server retries a
    /// Windows one by itself once the agent's download report shows room again (<c>ReportUpdateDownloadsCommandHandler</c>).
    /// </summary>
    public static bool IsDiskSpace(string applicationName, string details) => Explain(applicationName, details)?.Title == DiskSpaceTitle;

    /// <summary>
    /// Whether this is the Windows failure that a shutdown cut short, which says nothing about the update itself.
    /// <c>PatchFailureReconciler</c> closes it once the PC has booted since (IP-1153).
    /// </summary>
    public static bool IsShutdown(string applicationName, string details) => Explain(applicationName, details)?.Title == ShutdownTitle;

    /// <summary>
    /// Whether this is the Windows agent's own feature-upgrade repair failing (<c>feature_repair.rs</c>, IP-1125): Windows'
    /// upgrade check could not be repaired, or the in-place upgrade from Kintsugi's ISO did not take. A check-in that finds
    /// no ordinary update waiting says nothing about either, so <c>CreateHostCommandHandler</c> does not close these rows.
    /// </summary>
    public static bool IsFeatureUpgradeRepair(string applicationName, string details) =>
        applicationName == Windows && FeatureUpgradeMarkers.Any(marker => (details ?? string.Empty).Contains(marker, StringComparison.OrdinalIgnoreCase));

    /// <summary>The start of each failure text: <c>feature_repair::FAILURE_MARKER</c> and
    /// <c>repair_install::UPGRADE_FAILURE_MARKER</c> in the Windows agent.</summary>
    private const string AppraiserRepairMarker = "upgrade check (its compatibility appraiser) could not be repaired";
    private const string IsoUpgradeMarker = "in-place upgrade from kintsugi's windows iso did not take";
    private static readonly string[] FeatureUpgradeMarkers = [AppraiserRepairMarker, IsoUpgradeMarker];

    private const string DiskSpaceTitle = "Not enough disk space";
    private const string ShutdownTitle = "Windows was shutting down";

    private sealed record Rule(string? AppliesTo, string[] Markers, Cause Cause);

    // Order matters: the first rule that matches wins, so the more specific ones come first.
    private static readonly Rule[] Rules =
    [
        // Windows
        // The agent's feature-upgrade repair (feature_repair.rs, IP-1125). First, because the text carries exit codes from the
        // appraiser, DISM and SFC that other rows match, and its own words are the cause.
        new(Windows, [AppraiserRepairMarker],
            new Cause("Windows' upgrade check could not be repaired",
                "Windows Update offers this PC no upgrade to the target release because Windows has never judged it ready: its "
                + "compatibility appraiser has not run, or fails. Kintsugi ran the appraiser, then DISM and SFC and the appraiser "
                + "again, and it still failed. A debloat script that removed parts of Windows is a likely cause.",
                "Nothing yet: Kintsugi tries again every three days, and if this Windows build is no longer serviced it upgrades the "
                + "PC from its own Windows ISO, which brings its own appraiser. It is listed as outstanding only if that has not "
                + "worked within a week: then check the PC has a Windows ISO for its language on the Clients screen, or reset it. "
                // feature_repair.rs's FALCON_ISO_SKIP, added to the output on such a PC.
                + "On a PC with CrowdStrike Falcon the ISO upgrade is not tried, because the one ISO run so far rolled back on "
                + "Falcon's CSBoot.sys, and the output says so: if the repairs do not work, reset the PC, or ask CrowdStrike how "
                + "to upgrade Windows in place with Falcon installed.",
                KintsugiRepairs: true)),
        new(Windows, [IsoUpgradeMarker],
            new Cause("Windows could not be upgraded from Kintsugi's ISO",
                "Windows Update would not offer this PC the target release, and its build is no longer serviced, so Kintsugi ran "
                + "Windows setup from its own copy of Microsoft's ISO. Setup failed, or Windows rolled the upgrade back at the "
                + "restart. For a rollback the output below gives setup's result and any driver setup could not copy.",
                // Two cases, split plainly: on 18 Dec 2026 a tech read the CSBoot.sys example on a PC whose output named no driver
                // and went looking for a CrowdStrike block that did not exist.
                "Look in the output below for a driver setup could not copy. If it names one, the software that driver belongs to "
                + "stopped the upgrade: ask its vendor how to upgrade Windows in place with it installed. A newer ISO on the Clients "
                + "screen gets the PC another try. CrowdStrike\\CSBoot.sys (CrowdStrike Falcon's) is only an example of such a driver. "
                + "If it names no driver, no software has been shown to have stopped the upgrade, so there is no vendor to ask: "
                + "reset or reimage the PC.")),
        // "GB free on the system drive" is repair_install.rs waiting for room to download its ISO and run setup.
        new(Windows, ["0x80070070", "not enough space", "not enough storage", "gb free on the system drive"],
            new Cause(DiskSpaceTitle,
                "Windows needs free space on the system drive to download and install the update, and there was not enough.",
                "Free up space on C: (temporary files, the Windows Update download cache), then patch again.")),
        // 0x80070bc9 is ERROR_FAIL_REBOOT_REQUIRED, which a restart clears and DISM does not (os_update.rs leaves it out of
        // DAMAGED_STORE_CODES for that reason).
        new(Windows, ["exit code: 3010", "0x80240fff", "0x80070bc9", "restart is required", "restart required", "reboot required"],
            new Cause("A restart is needed first",
                "An earlier update is waiting for the host to restart before anything else can install.",
                "Restart the host, then patch again. A forced restart with its 5-minute warning clears it.")),
        new(Windows, ["0x80072ee2", "0x80072efd", "0x80072ee7", "0x80244022", "0x8024402c", "0x80240438"],
            new Cause("Windows Update could not be reached",
                "The host could not connect to Microsoft's update servers, usually because of the network, a proxy or DNS.",
                "Check the host's internet access, proxy and DNS, then patch again.")),
        // The Windows agent repairs a damaged update store by itself: DISM (os_update.rs), then, once the same failure has
        // survived a restart, an in-place repair install from Kintsugi's ISO (repair_install.rs). Each step puts where it
        // stands at the start of the failure text. These two rows are where it stops and a person is needed; they go before
        // the NEEDS_REPAIR and damaged-store rows, since the same text still holds that marker and those codes.
        new(Windows, ["has no windows iso for"],
            new Cause("Waiting for a Windows ISO",
                "Windows' update store is damaged and DISM did not fix it, so Kintsugi wants to reinstall Windows over itself, "
                + "keeping apps and files. It has no Windows ISO for this PC's build and language, or only one it already tried here.",
                "Add Microsoft's ISO for the build and language named in the output below on the Clients screen, under Windows repair "
                + "media. Kintsugi then repairs this PC, and every other one waiting for the same ISO, by itself. If that ISO is "
                + "already there, the reinstall did not take on this PC: reset or reimage it.")),
        new(Windows, ["in-place repair install failed and is not tried again", "in-place repair install was tried and did not take"],
            new Cause("Windows could not repair itself",
                "Windows' update store is damaged. Kintsugi ran DISM and then reinstalled Windows over itself from Microsoft's ISO, "
                + "and neither fixed it: setup failed, or Windows rolled the reinstall back at the restart. For a rollback the output "
                + "below gives setup's result and any driver setup could not copy into the new Windows.",
                // CSBoot.sys: the first rollback in the fleet (4 Dec 2026), named by repair_install.rs's rollback_reason.
                "Look in the output below for a driver setup could not copy into the new Windows. If it names one, the software that "
                + "driver belongs to stopped the reinstall: ask its vendor how to upgrade Windows in place with it installed, then add "
                + "a newer Windows ISO on the Clients screen, which gets the PC one more repair install. CrowdStrike\\CSBoot.sys "
                + "(CrowdStrike Falcon's) is only an example of such a driver. If it names no driver, no software has been shown to "
                + "have stopped the reinstall, so there is no vendor to ask: reset or reimage the PC, because Kintsugi has nothing "
                + "left to try.")),
        // Between those two ends the repair install is under way, and the failure text leads with its stage:
        // repair_install.rs's notes while it is wanted, and os_update.rs's refusal to install while setup runs or waits for
        // its restart. Before the NEEDS_REPAIR and damaged-store rows, whose codes the same text holds, so the longer grace
        // applies. Waiting for disk space is the disk-space row's, above.
        new(Windows, ["in-place repair install of windows is waiting for a restart", "in-place repair install is staged and waiting for a restart"],
            new Cause("Windows is repaired at the next restart",
                "Windows' update store was damaged, so Kintsugi has reinstalled Windows over itself from Microsoft's ISO, keeping apps "
                + "and files. The restart finishes it, and Windows updates wait until then.",
                "Nothing, while the PC's restart prompts ask for the restart. It is listed as outstanding only if nobody has restarted "
                + "it within four weeks of the first failure: then restart the PC.",
                KintsugiRepairs: true) { Grace = RepairInstallGrace }),
        new(Windows, ["in-place repair install is scheduled", "in-place repair install of windows is running", "asked for an in-place repair install"],
            new Cause("Kintsugi is reinstalling Windows over itself",
                "Windows' update store is damaged and DISM did not fix it, so Kintsugi is reinstalling Windows over itself from "
                + "Microsoft's ISO, keeping apps and files. It downloads the ISO and runs Windows setup only on mains power, then asks for a restart.",
                "Nothing, while Kintsugi repairs it. It is listed as outstanding only if that has not finished within four weeks of "
                + "the first failure: then plug the PC in, restart it, and read the output below for what the reinstall is waiting on.",
                KintsugiRepairs: true) { Grace = RepairInstallGrace }),
        // The Windows agent's repair ladder (update_repair.rs) ends with this marker once a second install, DISM and the
        // update's standalone package have all failed. It names the KB and the code and goes before the damaged-store rows: the same
        // text also holds those codes, which would otherwise say to run the repair that was just run. The disk-space,
        // restart and unreachable rules still come first, so a NEEDS_REPAIR text that also names one of those shows that cause.
        // KintsugiRepairs: repair_install.rs takes a NEEDS_REPAIR failure as its cue to reinstall Windows over itself.
        new(Windows, ["NEEDS_REPAIR"],
            new Cause("Kintsugi will reinstall Windows over itself",
                "Windows' update store is damaged beyond what the agent can fix. It tried a second install, DISM /RestoreHealth and "
                + "the update's standalone package from the Microsoft Update Catalog, and the update still would not install.",
                "Nothing to do by hand. If the update still fails after the next restart, Kintsugi reinstalls Windows over itself from its own copy of "
                + "Microsoft's ISO, keeping files and apps, and asks for a restart. That needs an ISO for this Windows build and language on the "
                + "Clients screen. The KB and error code are at the start of the output below.",
                KintsugiRepairs: true)),
        // The ladder stopped because a step was cut short (update_repair.rs's REPAIR_INTERRUPTED, IP-1153): it ran out of time or
        // lost the network, which says nothing about the store. Four PCs ended in NEEDS_REPAIR in December 2026 with no step
        // ever finishing. The agent carries on at the next install from the step after the one that was cut short (IP-1188: a
        // cut-short download of the standalone package is tried again, since a slow PC was cut off by the same fixed budget on
        // every run and looped on the second install), and the third interrupted run in a row goes through the remaining steps
        // regardless, so the week's grace is plenty. The text carries no error code, so no row below can match it.
        new(Windows, ["REPAIR_INTERRUPTED"],
            new Cause("Kintsugi's repair of Windows Update was interrupted",
                "Windows' update store is damaged, and Kintsugi was repairing it when a step did not finish: the PC slept, shut "
                + "down or lost its network part-way, or the step ran out of time. That is not counted as a repair that failed.",
                "Nothing, while Kintsugi repairs it: at the next install it carries on from the step after the one that was cut short "
                + "(a cut-short download of the standalone package is tried again). After three interrupted tries in a row it goes "
                + "through the remaining steps regardless. It is listed as outstanding only if that has not worked within a week.",
                KintsugiRepairs: true)),
        // 0x800f0922 (CBS_E_INSTALLERS_FAILED) is in the agent's DAMAGED_STORE_CODES too, so it gets the same repairs.
        // 0x80070bc9 is not: it is in the restart row above.
        //
        // The last four joined the agent's ladder in December 2026. 0x800f0993 and 0x80070306 had a row of their own, "An
        // earlier base update is missing" (seen through the NinjaOne repair runbook: a monthly update whose checkpoint is
        // missing or half-registered), which told a person to install the full package from the catalog. That is the
        // ladder's third step, so the row went, and it had to: it sat above NEEDS_REPAIR and the repair install's rows, so a
        // ladder working on one of these codes would have read as a person's job at every stage. 0x800f0989
        // (PSFX_E_MATCHING_BINARY_MISSING) and 0x800736b3 (ERROR_SXS_ASSEMBLY_NOT_FOUND) matched nothing. On Patch Tuesday,
        // 9 Dec 2026, 13 PCs failed KB5135566 with one of the four. 0x800f0991 is undocumented; six PCs failed the same update
        // with it in the next two days and it joined the ladder with them (IP-1153; the agent's DAMAGED_STORE_CODES says why).
        new(Windows, ["0x80073712", "0x800f0831", "0x800f081f", "0x800f0922", "0x800f0993", "0x80070306", "0x800f0989", "0x800736b3", "0x800f0991"],
            new Cause("Windows' update files are damaged",
                "Part of Windows' own update store is corrupt or missing, so the update cannot be applied.",
                "Nothing, while Kintsugi repairs it. It runs DISM, and if the update still fails after a restart it reinstalls Windows "
                + "over itself from Microsoft's ISO, keeping apps and files, and asks for a restart. It is listed as outstanding only "
                + "if that has not worked within a week: then restart the PC, since the reinstall waits for a second boot, and read "
                + "the output below for where it stopped.",
                KintsugiRepairs: true)),
        // 0x8007045B is ERROR_SHUTDOWN_IN_PROGRESS ("A system shutdown is in progress", what PowerShell prints when the search
        // itself throws) and 0x8024001E is WU_E_SERVICE_STOP: Windows, or its Windows Update service, was going down mid-run.
        // Patch Tuesday 9 Dec 2026 filed ten PCs this way within two hours of Microsoft's release. Nothing about the update is
        // wrong, so the agent's next run is the repair, and a check-in that finds nothing pending closes the row. Two days of
        // grace, not seven: a PC that keeps going down during its updates has something a person should find. After the
        // damaged-store and NEEDS_REPAIR rows, so a batch that also hit one of those shows that cause.
        // 0x800704C7 (ERROR_CANCELLED), 0x800F0820 (CBS_E_CANCEL) and 0x8024000B (WU_E_CALL_CANCELLED) are the same shutdown
        // met by an install already running: Windows holds the restart until servicing can stop, then cancels the install,
        // and the rest of the batch is 0x80240035 ("not processed"). The same morning's event logs showed each one minutes
        // after shutdown.exe logged Kintsugi's own restart, then the restart itself, and two batches carried 0x800F0820 beside
        // 0x8007045B. The agent never cancels an install (its budgets kill PowerShell, which prints no result), so a
        // cancellation in its output is Windows'.
        // PatchFailureReconciler closes this row once the PC has booted since its last failure (IP-1153), so it no longer waits
        // for the next install that works: days, and for good on a PC that then went offline.
        new(Windows, ["0x8007045b", "0x8024001e", "a system shutdown is in progress", "0x800704c7", "0x800f0820", "0x8024000b"],
            new Cause(ShutdownTitle,
                "Windows, or its Windows Update service, was shutting down while the update ran, so it stopped part-way "
                + "or Windows cancelled it. Nothing is wrong with the update itself.",
                "Nothing: the row closes once the PC has restarted, and Kintsugi tries again at the next patch run. It is listed as "
                + "outstanding only if it keeps happening for two days: then look for something restarting the PC, or stopping the "
                + "Windows Update service, during updates.",
                KintsugiRepairs: true) { Grace = TimeSpan.FromDays(2) }),
        // The agent's other two repairs run inside the same install, so a failure that went through one already says so
        // ("…, still failed"). Without that the repair is still to come: the silent pass never repairs (the prompted install
        // does), and an agent too old to repair gets one from its self-update.
        new(Windows, ["restarted the windows update services, still failed"],
            new Cause("Windows Update's service keeps stopping",
                "The Windows Update service stopped part-way through the install. Kintsugi restarted it and installed again, and it stopped again.",
                "Restart the PC. If it keeps happening, check endpoint protection or a policy for something stopping the Windows Update service.")),
        new(Windows, ["0x800706be", "0x800706ba"],
            new Cause("Windows Update's service stopped",
                "The Windows Update service stopped part-way through the install.",
                "Nothing, while Kintsugi repairs it: it restarts the Windows Update services and installs again.",
                KintsugiRepairs: true)),
        new(Windows, ["cleared windows update's download cache, still failed"],
            new Cause("An update would not download",
                "A downloaded update was missing or unusable. Kintsugi emptied Windows Update's download cache and tried again, and it failed again.",
                "Check the PC's internet access and anything filtering downloads from Microsoft, then patch again.")),
        new(Windows, ["0x80070002", "0x80070003", "0x80246007", "0x8024200d", "0x80092004"],
            new Cause("A downloaded update was missing or damaged",
                "Windows Update's copy of an update it downloaded is missing or unusable.",
                "Nothing, while Kintsugi repairs it: it empties Windows Update's download cache and downloads the update again.",
                KintsugiRepairs: true)),
        // 0x80246016 is WU_E_DM_UNAUTHORIZED_NO_USER in the Windows SDK's wuerror.h: Windows Update's download manager
        // refused the download because nobody was signed in. Microsoft's published lists do not have it; "Common Windows
        // Update errors" has its neighbour 0x80246017 (WU_E_DM_UNAUTHORIZED_LOCAL_USER). One PC failed KB5143579 with it
        // twice in December 2026 (IP-1182). The Windows agent now installs the update's standalone package from the
        // Microsoft Update Catalog instead, which does not use the download manager (update_repair.rs's
        // install_package_instead), and says so at the start of the text when that failed too. That row first, since
        // its text still holds the code.
        new(Windows, ["standalone package from the microsoft update catalog was tried instead"],
            new Cause("The update would not download, and its standalone package failed",
                "Windows Update refused to download the update because nobody was signed in to the PC (0x80246016). Kintsugi "
                + "then downloaded the update's standalone package from the Microsoft Update Catalog and installed it itself, and "
                + "that did not work either.",
                "Read the output below for why the package failed. Patching the PC while somebody is signed in lets Windows "
                + "Update download it.")),
        new(Windows, ["0x80246016"],
            new Cause("The update would not download with nobody signed in",
                "Windows Update refused to download the update because nobody was signed in to the PC (0x80246016). Nothing "
                + "is wrong with the update or the PC.",
                "Nothing, while Kintsugi works round it: the next Windows agent installs the update's standalone package from the "
                + "Microsoft Update Catalog instead, which needs nobody signed in. It is listed as outstanding only if that has "
                + "not worked within a week.",
                KintsugiRepairs: true)),
        // 0xC1900401 is MOSETUP_E_UA_NO_PACKAGES_TO_DOWNLOAD, "No packages to be downloaded", in Microsoft's "Windows 10
        // upgrade resolution procedures" (Modern setup errors): Windows Update's update agent, which installs the newest
        // cumulative updates the same way as an upgrade, found no package to fetch for the update it was installing.
        // Microsoft documents no cause or fix. One PC failed KB5135566 with it in December 2026 (IP-1182). Kintsugi's next
        // patch run searches and installs afresh, so nothing is done by hand at first.
        new(Windows, ["0xc1900401"],
            new Cause("Windows Update found nothing to download for the update",
                "Windows Update's installer was installing the update and found no package to download for it (0xC1900401, "
                + "\"No packages to be downloaded\"). Microsoft does not say why; usually Windows Update's record of the update "
                + "is out of step with what it has downloaded.",
                "Patch the PC again: Kintsugi's next run searches for the update afresh. If it keeps failing with this code, "
                + "restart the PC and patch again, or install the update's standalone package from the Microsoft Update Catalog.")),
        // Seen on a real host: a Microsoft Store app's update (myHP) failing with this code on and off
        // for days, then installing by itself on a later try.
        new(Windows, ["0x80073d02"],
            new Cause("An app was open and blocked the update",
                "The update is for an app that was running, so Windows could not replace its files. This usually clears on a later try.",
                "Close the app, or restart the host, then patch again.")),
        new(Windows, ["0x80070005", "access is denied"],
            new Cause("Access was denied",
                "The installer was refused permission, often because security software or a policy blocked it.",
                "Check endpoint protection and group policy on the host for something blocking Windows Update.")),
        new(Windows, ["0x80070643"],
            new Cause("The installer reported a fatal error",
                "Windows Update started the installation and it failed part-way. This code covers several causes, a "
                + "broken previous install and a stopped Windows Installer service among them.",
                "Restart the Windows Update and Windows Installer services, restart the host, then patch again.")),
        new(Windows, ["failed to run powershell", "failed to run \"powershell"],
            new Cause("PowerShell could not be started",
                "The agent drives Windows Update through PowerShell, and it could not be launched.",
                "Check that Windows PowerShell is present and not blocked by policy on the host.")),

        // macOS
        new(MacOs, ["not authorized", "authorization", "secure token", "requires authentication"],
            new Cause("macOS would not authorise the install",
                "macOS refuses an unattended update unless the host holds the right credentials, which usually means no "
                + "user with a secure token has been available.",
                "Make sure a user with a secure token has logged in on the host, then patch again.")),
        new(MacOs, ["no space", "not enough free", "insufficient space", "disk space"],
            new Cause(DiskSpaceTitle,
                "macOS needs free space to download and stage the update, and there was not enough.",
                "Free up disk space on the host, then patch again.")),
        new(MacOs, ["could not download", "download failed", "failed to download", "network connection was lost", "could not connect"],
            new Cause("The update could not be downloaded",
                "The host could not finish downloading the update from Apple.",
                "Check the host's internet access, then patch again.")),

        // Linux
        new(Linux, ["could not get lock", "unable to acquire the dpkg", "lock-frontend", "another process", "is held by process"],
            new Cause("Another package manager is running",
                "The distribution's package database is locked because another update or install is in progress.",
                "Wait for the other process to finish, or check for a stuck apt, dpkg or dnf process, then patch again.")),
        new(Linux, ["dpkg was interrupted", "dpkg --configure -a"],
            new Cause("An earlier install was interrupted",
                "dpkg was stopped half-way through a previous run and has to be repaired before it will install anything.",
                "Run 'dpkg --configure -a' on the host, then patch again.")),
        new(Linux, ["no space left", "not enough free space", "insufficient disk space"],
            new Cause(DiskSpaceTitle,
                "There was not enough free space to download and unpack the updates.",
                "Free up space (apt-get clean, old kernels, logs), then patch again.")),
        new(Linux, ["could not resolve", "temporary failure resolving", "failed to fetch", "network is unreachable", "connection timed out", "cannot find a valid baseurl"],
            new Cause("The package repositories could not be reached",
                "The host could not download from its configured repositories, because of the network, DNS or a repository that has moved.",
                "Check the host's internet access and its repository list, then patch again.")),
        new(Linux, ["held broken packages", "unmet dependencies", "conflicting requests", "problem: "],
            new Cause("Package dependencies cannot be resolved",
                "Some installed packages conflict with the updates, so the package manager refused to continue.",
                "Run the package manager by hand on the host to see which package is blocking, and fix or remove it.")),
        new(Linux, ["no_pubkey", "gpg error", "signature verification failed", "gpg check failed"],
            new Cause("A repository's signing key is missing or expired",
                "The package manager does not trust one of the repositories, so it stopped.",
                "Update the repository's signing key on the host, then patch again.")),
        new(Linux, ["no supported distribution package manager"],
            new Cause("This distribution is not supported",
                "The agent could not find a package manager it knows how to drive on this host.",
                "Kintsugi supports apt, dnf, yum, zypper, pacman and apk. This host will have to be updated another way.")),
    ];
}
