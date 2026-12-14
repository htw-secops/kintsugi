using System.Text.RegularExpressions;
using Kintsugi.Application.UpgradePaths;

namespace Kintsugi.Application.PatchFailures;

/// <summary>
/// Says, in plain words, why a failed <em>application</em> update failed, from the output the agent
/// captured. The operating-system twin is <see cref="OperatingSystemUpdateFailure"/>.
/// </summary>
/// <remarks>
/// Without this every application row showed the same fallback text, whatever the error was. Only a
/// code or message that really identifies the cause gets one here; anything else returns null so the
/// screens keep their honest "read the output" fallback. Adding a case is adding a block below.
/// </remarks>
public static class ApplicationUpdateFailure
{
    // Windows Installer's ERROR_INSTALL_ALREADY_RUNNING, which Chocolatey passes through as its exit code.
    private static readonly Regex InstallerBusy = new(@"exited with 1618(?!\d)", RegexOptions.Compiled);

    // Windows Installer's 1714 ("the older version cannot be removed") caused by 1612 ("the installation source for
    // this product is not available"), as the winget script now copies it out of the installer log. LibreOffice 7.6
    // to 26.8 failed this way: the major upgrade has to uninstall the old version, and Windows' cached copy of the
    // old MSI was gone. winget's own uninstall of the previous version meets the same missing copy as
    // "Uninstall failed with exit code: 1612" (Java 8 Update 491).
    private static readonly Regex OldVersionSourceMissing = new(@"Error 1714\b.*System Error 1612(?!\d)|Uninstall failed with exit code:?\s*1612(?!\d)", RegexOptions.Compiled);

    // The winget script's last line when it removed an application to reinstall it (0x8A150114 or
    // 0x8A15008E) and could not install the new version: the host is now without it.
    private static readonly Regex RemovedAndNotReinstalled = new(@"was uninstalled so that the new version could be installed, and the install failed", RegexOptions.Compiled);

    // The winget script's last line when it meant to remove an application and reinstall it (0x8A150114 or
    // 0x8A15008E) but could not download the new version first, so nothing was removed. Two codes are in that
    // output: the first is why it tried to reinstall, this one is what stopped it, and ExitCodeHints.Describe
    // would name the first (PDF Architect 9 on 27 hosts showed 0x8A150114 while 0x8A150011 stopped every run).
    private static readonly Regex ReinstallDownloadFailed = new(@"could not download the new version \((0x[0-9A-Fa-f]{8})\)", RegexOptions.Compiled);

    // The winget script's last line when the reinstall stopped before removing anything because the installed version's
    // uninstaller has no silent mode (PDF Architect 9, whose uninstaller waited in session 0 until it was
    // killed, 374 times on 28 PCs). Before the script checked, the same thing read as the uninstall "still running after
    // 20 minutes", and older scripts and other uninstallers can still say that.
    private static readonly Regex UninstallNeedsAClick = new(@"uninstaller has no silent mode|the uninstall of .+ was still running after 20 minutes and was stopped", RegexOptions.Compiled);

    // winget.exe would not start at all: the script's own line, or the PowerShell error an older script printed with a
    // stack trace (one PC, three applications in one run, Dec 2026).
    private static readonly Regex WingetCannotStart = new(@"winget cannot be started on this PC|winget\.exe.{0,200}is not a valid application for this OS platform", RegexOptions.Compiled | RegexOptions.Singleline);

    // The winget script's last line for 0x80070057 on an application installed as an MSIX package (Claude, the new Teams).
    private static readonly Regex InstalledAsMsix = new(@"is installed as an MSIX package", RegexOptions.Compiled);

    // The Windows and macOS agents' read-back after a script that exited 0 (upgrade.rs, check_version_after_patch).
    private static readonly Regex VersionUnchanged = new(@"exited successfully, but the application is still at version", RegexOptions.Compiled);

    // A Windows script's own line when it found the application only in a person's hive, not machine-wide (IP-1169's
    // Docker Desktop, DBeaver and Firefox scripts: "installed per user only (...)").
    private static readonly Regex InstalledPerUserOnly = new(@"installed per user only", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// The cause for an application installed for one person only (IP-1176): the Windows agent found it only in a user's own
    /// hive. The work list serves no upgrade for it (<c>InstallationRules.IsServedAnUpgrade</c>), and the reconciler closes
    /// its failure as no longer applicable, so this is what the row says about why it stopped.
    /// </summary>
    public static readonly OperatingSystemUpdateFailure.Cause PerUserOnly = new(
        "Installed for one person only",
        "This application is installed in one person's own account on this PC, not for the whole PC. Kintsugi updates applications as SYSTEM, which cannot update a copy that belongs to one person, so Kintsugi does not update it and has stopped trying. It still shows as out of date wherever Kintsugi reports it.",
        "Most applications installed this way update themselves when they are opened, or the person can update it from inside the application. To have Kintsugi update it, reinstall it for the whole PC: uninstall it in the person's account, then install the machine-wide version (a Required software title can do this).");

    // What to do, only for the codes whose meaning leaves no doubt. Every other documented code still
    // gets Microsoft's description; a guessed remedy would be worse than none.
    private static readonly Dictionary<uint, string> FixFor = new()
    {
        [0x8A15008E] = "Nothing at first: the winget script removes the old version and installs the new one itself, once it has downloaded and checked the new installer. If this keeps failing, the output below says which step stopped.",
        [0x8A150114] = "Nothing at first: the winget script removes the old version and installs the new one itself, once it has downloaded and checked the new installer. If this keeps failing, the output below says which step stopped.",
        [0x8A150011] = "Nothing on the host fixes this: the installer's hash in winget's package list does not match the vendor's file, so winget refuses it. It clears once winget's package list is corrected. Until then, a Required software title can install the application.",
        [0x8A150086] = "Check the host's network (proxy, SSL inspection), then patch again.",
        [0x8A150109] = "Restart the host to finish the installation.",
        [0x8A15002B] = "Nothing to do: the application is already current.",
    };

    /// <param name="applicationName">The failure's application.</param>
    /// <param name="details">The output the agent captured.</param>
    /// <param name="installedPerUserOnly">The host's inventory has this application for one person only
    /// (<c>InstalledApplication.PerUserOnly</c>). That fact explains the failure whatever the output says, so it comes first.</param>
    /// <returns>The cause, or null for an operating-system update or an output nothing recognises.</returns>
    public static OperatingSystemUpdateFailure.Cause? Explain(string applicationName, string? details, bool installedPerUserOnly = false)
    {
        if (OperatingSystemUpdateFailure.IsOperatingSystem(applicationName))
        {
            return null;
        }

        if (installedPerUserOnly || (details is not null && InstalledPerUserOnly.IsMatch(details)))
        {
            return PerUserOnly;
        }

        if (string.IsNullOrWhiteSpace(details))
        {
            return null;
        }

        if (RemovedAndNotReinstalled.IsMatch(details))
        {
            return new OperatingSystemUpdateFailure.Cause(
                "Removed to reinstall, and the new version did not install",
                "winget could not upgrade this application in place, so the old version was removed to install the new one, and that install failed twice. This host no longer has the application.",
                "Read the output below for why the install failed, fix that, then install the application again: a Required software title for it, or the vendor's installer.");
        }

        if (UninstallNeedsAClick.IsMatch(details))
        {
            return new OperatingSystemUpdateFailure.Cause(
                "Its uninstaller needs somebody to click",
                "winget cannot upgrade this application in place, so Kintsugi would remove the old version and install the new one. The old version's uninstaller has no silent mode: run unattended it waits for a click nobody can give, so Kintsugi does not start it, and the old version is still installed.",
                "Uninstall the old version at the PC (Settings > Apps, signed in as an administrator), then install the new one with a Required software title or the vendor's installer. Kintsugi tries this at most once a day meanwhile.");
        }

        if (WingetCannotStart.IsMatch(details))
        {
            return new OperatingSystemUpdateFailure.Cause(
                "winget could not be started",
                "Windows would not run winget.exe on this PC (\"not a valid application for this OS platform\"), so no winget update could start. App Installer, which carries winget, was part-way through an update, or its files are damaged.",
                "Usually nothing: the next cycle tries again once App Installer has finished updating. If it keeps failing, reinstall App Installer on the PC from the Microsoft Store.");
        }

        if (InstalledAsMsix.IsMatch(details))
        {
            return new OperatingSystemUpdateFailure.Cause(
                "Kintsugi cannot update this MSIX app",
                "The application is installed as an MSIX package, which Windows keeps separately for each person who uses the PC. Kintsugi runs winget as SYSTEM, and winget cannot upgrade a per-person MSIX package from there (0x80070057, \"the parameter is incorrect\"). Nothing on the PC is wrong.",
                "Nothing on the PC: the application updates itself, or through the Microsoft Store, when the person uses it. Kintsugi tries this at most once a day. To stop the attempts, mark the application as managed elsewhere.");
        }

        if (VersionUnchanged.IsMatch(details))
        {
            return new OperatingSystemUpdateFailure.Cause(
                "The update ran, but the version did not change",
                "The update script finished without an error, yet the PC still reports the old version. Usual reasons: two copies of the application are installed side by side and the update reached the other one (an older Visual C++ runtime beside the new one), the installed copy belongs to one person and the update was installed for the whole PC, the installer hands the work to a background updater that had not finished, or the new version is waiting for a restart.",
                "Look on the PC at Settings > Apps for two entries of this application or one installed for a single person. Restart if an update is waiting. If it is still behind after that, remove the extra copy.");
        }

        if (ReinstallDownloadFailed.Match(details) is { Success: true } download)
        {
            var hex = download.Groups[1].Value.ToUpperInvariant().Replace("0X", "0x");
            var code = Convert.ToUInt32(hex[2..], 16);
            var documented = WingetReturnCodes.All.GetValueOrDefault(code);
            return new OperatingSystemUpdateFailure.Cause(
                "The new version could not be downloaded",
                $"winget cannot upgrade this application in place, so the script tried to reinstall it, but the new version could not be downloaded"
                    + $"{(documented is null ? "" : $": {documented.Description}")} (winget code {hex}). Nothing was removed and the old version is still installed.",
                FixFor.GetValueOrDefault(code)
                    ?? $"Read the output below. Run `winget error {hex}` on the host for Microsoft's own description.");
        }

        if (OldVersionSourceMissing.IsMatch(details))
        {
            return new OperatingSystemUpdateFailure.Cause(
                "The old version's installer is missing",
                "The new version has to remove the old one first, and Windows Installer needs the old version's own installer to do that. Its cached copy is gone from this PC (Windows Installer errors 1714 and 1612), so every upgrade stops here.",
                "Remove the old version on the host with Microsoft's Program Install and Uninstall troubleshooter, or repair it from the old version's original installer, then patch again.");
        }

        if (InstallerBusy.IsMatch(details))
        {
            return new OperatingSystemUpdateFailure.Cause(
                "Another installer was running",
                "Windows allows one installation at a time, and another one (often the previous package in the same patch run) had not finished.",
                "Usually nothing: the agent retries on its own. If it keeps failing, check the host for a stuck msiexec or a pending restart.");
        }

        // winget exits with an HRESULT. A person cannot act on "exited with -1978335138", so say the code
        // the documents print, what winget itself says it means, and what to do where that is clear.
        if (details.Contains("winget", StringComparison.OrdinalIgnoreCase)
            && ExitCodeHints.Describe(details) is { } described)
        {
            var hex = described.Split(' ')[0];
            var code = Convert.ToUInt32(hex[2..], 16);
            ExitCodeHints.TryExplain(code, out _, out var ourHint);
            var documented = WingetReturnCodes.All.GetValueOrDefault(code);

            return new OperatingSystemUpdateFailure.Cause(
                documented is null ? $"winget failed with {hex}" : $"winget: {documented.Title}",
                // Our own hint is the more specific one where both exist (0x8A15005E).
                ourHint ?? (documented is null
                    ? $"winget reported {hex}, which is not in winget's list of documented codes."
                    : $"{documented.Description} (winget code {hex})."),
                FixFor.GetValueOrDefault(code)
                    ?? $"Read the output below for what winget printed before it stopped. Run `winget error {hex}` on the host for Microsoft's own description.");
        }

        return null;
    }
}
