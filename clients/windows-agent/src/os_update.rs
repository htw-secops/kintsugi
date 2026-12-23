use std::path::Path;
use std::process::Command;

use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};

use crate::config::Config;

/// The result of a standard OS-update check: whether one is pending, and a short description of
/// what it would bring the host to, when the check can determine that.
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub struct OsUpdateStatus {
    pub available: bool,
    pub latest_version: Option<String>,
    /// `(UpdateID, RevisionNumber)` of each pending update Windows says never restarts, for the
    /// silent pass. A Defender definitions update keeps its id and moves its revision, which is why
    /// both are kept.
    pub no_restart: Vec<(String, String)>,
    /// What the search itself said (result code, how many it found), for the diagnostics report. Not set when the
    /// output has no `RESULT=` line.
    pub scan: Option<crate::update_diagnostics::Scan>,
    /// `ISearchResult.ResultCode` of the search (2 = succeeded), and how many updates it found.
    /// Reported as scan facts by `update_state`; `None` when the output carried no such line.
    pub result_code: Option<i32>,
    pub updates_found: Option<u32>,
    /// `(UpdateID, Title)` of each feature upgrade Windows Update offers this PC ("Windows 11, version 26H2"). Not counted
    /// in `available`: only `feature_update` installs one, and only up to the release an administrator named.
    pub upgrades: Vec<(String, String)>,
    /// `UpdateID` of every pending update the search lists (feature upgrades excluded, they are in `upgrades`): what
    /// [`settle_pending_after_restart`] looks for, to tell an update that rolled back at restart from one that installed.
    pub offered_ids: Vec<String>,
}

impl OsUpdateStatus {
    /// Whether any pending update may restart: one the search did not list as never restarting. A scheduled
    /// cycle asks about the Windows update only then (`queue::PLAN_RESTARTING_UPDATES_ONLY`); the rest are the
    /// silent pass's. A malformed `NORESTART=` line is dropped by the parse, so it counts as "may", the
    /// direction that asks.
    pub fn may_restart(&self) -> bool {
        self.available && self.updates_found.map_or(true, |found| found as usize > self.no_restart.len())
    }
}

/// `Host.OperatingSystemLatestVersion` is `varchar(64)` and its command validator enforces the same
/// (see HostConfiguration / CreateHostCommandValidator) — a longer value is rejected outright, so
/// the description below is truncated here rather than failing the whole check-in.
const MAX_LATEST_VERSION_LENGTH: usize = 64;

/// Windows PowerShell (5.1), not `pwsh`: it ships with every supported version of Windows, whereas
/// PowerShell 7 has to be installed. The API server has the opposite constraint — see
/// `ScriptLanguages.Interpreter` — which is why the same script has to work under both.
pub const POWERSHELL: &str = "powershell";

/// The Windows Update Agent COM API, driven from PowerShell. This is the platform's own standard
/// way of asking what's outstanding — the direct counterpart to `softwareupdate -l` on macOS and a
/// distro's package manager on Linux.
///
/// Driven through PowerShell rather than through COM bindings in Rust on purpose: `IUpdateSearcher`
/// is a late-bound automation interface whose results are `IDispatch` collections, so calling it
/// from Rust means hand-rolling `IDispatch::Invoke` for every property read. PowerShell already
/// does exactly that, ships in the box, and leaves an invocation an administrator can paste into a
/// console to see the same answer this agent got.
const SEARCH_SCRIPT: &str = r#"
$ErrorActionPreference = 'Stop'
$session = New-Object -ComObject Microsoft.Update.Session
$searcher = $session.CreateUpdateSearcher()
# IsInstalled=0 and IsHidden=0: outstanding, and not something an administrator explicitly hid.
# Type='Software' excludes driver updates, which are not what a patching policy is about and which
# an unattended install has no business replacing.
$result = $searcher.Search("IsInstalled=0 and Type='Software' and IsHidden=0")
# A feature upgrade ("Windows 11, version 26H2") is not installed by the ordinary install (see the install script), so it
# is not an update that is available: left in, a PC with only an upgrade pending would read as behind, with nothing to
# install. It is listed as UPGRADE= instead, for feature_update, which installs one on its own up to a target release.
# Matched on the category id, not its name, which is localised.
$updates = @()
foreach ($update in $result.Updates) {
    $isUpgrade = $false
    foreach ($category in $update.Categories) { if ($category.CategoryID -eq $upgradesCategoryId) { $isUpgrade = $true } }
    if (-not $isUpgrade) { $updates += $update }
    else { Write-Output ("UPGRADE=" + $update.Identity.UpdateID + " " + $update.Title) }
}
Write-Output ("COUNT=" + $updates.Count)
Write-Output ("RESULT=" + [int]$result.ResultCode)
# The titles of the updates that may restart first (the cumulative update), then the rest, each in Windows' own order: the first
# title is what the server shows as the update waiting, and Windows lists the Malicious Software Removal Tool ahead of the
# cumulative update it ships beside. Two passes rather than Sort-Object, which is not stable in Windows PowerShell 5.1.
# RebootBehavior 0 is "never reboots"; 1 always does and 2 may.
foreach ($update in $updates) {
    if ($update.InstallationBehavior.RebootBehavior -ne 0) { Write-Output ("TITLE=" + $update.Title) }
}
# Every pending update's id, for `settle_pending_after_restart`: an update installed before a restart that is offered again
# after it rolled back.
foreach ($update in $updates) { Write-Output ("ID=" + $update.Identity.UpdateID) }
foreach ($update in $updates) {
    if ($update.InstallationBehavior.RebootBehavior -eq 0) {
        Write-Output ("TITLE=" + $update.Title)
        Write-Output ("NORESTART=" + $update.Identity.UpdateID + " " + $update.Identity.RevisionNumber)
    }
}
"#;

/// The install half. Downloads and installs everything the same search finds, except feature upgrades
/// (see [`UPGRADES_CATEGORY_ID`]), one download per update so a failure leaves the others alone — deliberately a fixed
/// script, so the queue request that triggers it (see `queue`) carries no instructions of its own
/// and can never be used to install something else. Its one variable, `$onlyIds`, is set by
/// [`install_script`] from what the service called, never from a request: `$null` installs
/// everything, and a list of update ids installs only those, and of those only the ones Windows
/// still says never restart (`RebootBehavior` 0; 1 always restarts and 2 may, so both are left out,
/// as is an update that does not say).
///
/// `$driverIds`, set by [`driver_install_script`] alone, turns the same script into the driver and
/// firmware install `hardware_check`'s `device-updates` asks for: it searches drivers instead of software,
/// and takes only the updates it names, of any `DriverClass` and whatever their restart behaviour (a
/// firmware capsule always needs one, which Windows applies at the person's next restart).
///
/// A failure is reported as one line per update with Windows' own error code, because the batch's
/// result code alone (4, "failed") names no cause and the server's `OperatingSystemUpdateFailure`
/// classifies by that code. And it is `Write-Output` then `exit 1`, never `Write-Error`: under
/// `-Command` an error record names the whole script as its command and prints it ahead of the
/// message, so a report used to be this script's own source with no cause left in it.
const INSTALL_SCRIPT: &str = r#"
$ErrorActionPreference = 'Stop'
# ResultCode 2 = Succeeded, 3 = SucceededWithErrors (some updates applied, others didn't). Anything
# else counts toward $failed, which decides the exit code at the end.
$failed = 0
function Write-UpdateResults($phase, $updates, $results) {
    for ($i = 0; $i -lt $updates.Count; $i++) {
        $r = $results.GetUpdateResult($i)
        Write-Output ("{0} result code {1}, 0x{2:X8}: {3}" -f $phase, $r.ResultCode, $r.HResult, $updates.Item($i).Title)
        if ($r.ResultCode -ne 2 -and $r.ResultCode -ne 3) {
            $script:failed++
            # The failed download's id, for `os_update::download_failures_in`; the line above keeps its format for the server.
            if ($phase -eq 'download') { Write-Output ("download failed {0} 0x{1:X8}" -f $updates.Item($i).Identity.UpdateID, $r.HResult) }
        }
        # For `os_update::restarting_updates_in`: which updates went in, whether each restarts, and their KB numbers.
        elseif ($phase -eq 'install') {
            $u = $updates.Item($i)
            Write-Output ("installed update {0} restart={1} kb={2}" -f $u.Identity.UpdateID, $u.InstallationBehavior.RebootBehavior, ((@($u.KBArticleIDs) | ForEach-Object { 'KB' + $_ }) -join ','))
        }
    }
}
$session = New-Object -ComObject Microsoft.Update.Session
$searcher = $session.CreateUpdateSearcher()
$criteria = "IsInstalled=0 and Type='Software' and IsHidden=0"
if ($null -ne $driverIds) { $criteria = "IsInstalled=0 and Type='Driver' and IsHidden=0" }
$result = $searcher.Search($criteria)

# EULA acceptance has to happen before the download, and only for updates that ask for one — this
# runs unattended, so an unaccepted EULA would otherwise stall the whole install silently.
$toInstall = New-Object -ComObject Microsoft.Update.UpdateColl
# Order only: priority KBs first, then security updates, then the rest. The filters below decide what is
# installed; this sort never adds an update to the batch.
function Test-SecurityCategory($update) {
    foreach ($category in $update.Categories) { if ($category.CategoryID -eq $securityCategoryId) { return $true } }
    return $false
}
$ordered = @($result.Updates | Sort-Object { -not (Test-PriorityKb $_) }, { -not (Test-SecurityCategory $_) })
foreach ($update in $ordered) {
    if ($null -ne $driverIds -and $driverIds -notcontains $update.Identity.UpdateID) { continue }
    if ($null -ne $upgradeId -and $update.Identity.UpdateID -ne $upgradeId) { continue }
    if ($null -ne $onlyIds -and ($onlyIds -notcontains $update.Identity.UpdateID -or $update.InstallationBehavior.RebootBehavior -ne 0)) { continue }
    # A feature upgrade ("Windows 11, version 26H2") is gigabytes and can fail for reasons a security
    # update never meets; in one batch it took the security update down with it. So it is only ever
    # installed alone, by feature_update, which names it as $upgradeId; every other install skips it.
    # Matched on the category id, not its name, which is localised.
    $isUpgrade = $false
    foreach ($category in $update.Categories) { if ($category.CategoryID -eq $upgradesCategoryId) { $isUpgrade = $true } }
    if ($isUpgrade -and $null -eq $upgradeId) { Write-Output ("skipped feature upgrade: " + $update.Title); continue }
    if ($null -ne $upgradeId -and -not $isUpgrade) { continue }
    if (-not $update.EulaAccepted) { $update.AcceptEula() }
    $null = $toInstall.Add($update)
}
if ($toInstall.Count -eq 0) {
    Write-Output 'nothing to install'
    exit 0
}

# One download per update, so one that cannot be fetched is reported and left out instead of
# cancelling the rest. A download that throws is reported the same way.
$ready = New-Object -ComObject Microsoft.Update.UpdateColl
foreach ($update in $toInstall) {
    $one = New-Object -ComObject Microsoft.Update.UpdateColl
    $null = $one.Add($update)
    try {
        $downloader = $session.CreateUpdateDownloader()
        $downloader.Updates = $one
        $downloadResult = $downloader.Download()
        if ($downloadResult.ResultCode -eq 2 -or $downloadResult.ResultCode -eq 3) { $null = $ready.Add($update) }
        else { Write-UpdateResults 'download' $one $downloadResult }
    } catch {
        $script:failed++
        Write-Output ("download result code 0, 0x{0:X8}: {1}" -f $_.Exception.HResult, $update.Title)
        Write-Output ("download failed {0} 0x{1:X8}" -f $update.Identity.UpdateID, $_.Exception.HResult)
    }
}

if ($ready.Count -gt 0) {
    $installer = $session.CreateUpdateInstaller()
    $installer.Updates = $ready
    $installResult = $installer.Install()
    Write-UpdateResults 'install' $ready $installResult
    if ($installResult.RebootRequired) { Write-Output 'a reboot is required to finish' }
}
Write-Output ("failed " + $failed + " of " + $toInstall.Count + " update(s)")
if ($failed -gt 0) { exit 1 }
exit 0
"#;

/// [`SEARCH_SCRIPT`] with `$upgradesCategoryId` set ahead of it, as [`install_script`] does.
fn search_script() -> String {
    format!("$upgradesCategoryId = '{UPGRADES_CATEGORY_ID}'\n{SEARCH_SCRIPT}")
}

/// [`INSTALL_SCRIPT`] with `$onlyIds` set ahead of it. The ids are quoted into the script, which is
/// safe only because [`is_update_id`] has already held each to a GUID's characters.
fn install_script(only_ids: Option<&[&str]>) -> String {
    install_script_for(only_ids, None)
}

/// [`INSTALL_SCRIPT`] limited to the driver and firmware updates `ids` names. Same quoting rule as
/// [`install_script`].
fn driver_install_script(ids: &[&str]) -> String {
    install_script_for(None, Some(ids))
}

fn install_script_for(only_ids: Option<&[&str]>, driver_ids: Option<&[&str]>) -> String {
    install_script_with_priority(only_ids, driver_ids, &crate::priority_updates::current())
}

/// [`INSTALL_SCRIPT`] limited to the one feature upgrade `id` names, which must still be offered and still be in the
/// Upgrades category. Same quoting rule as [`install_script`]: `id` has been held to a GUID's characters.
fn feature_upgrade_script(id: &str) -> String {
    script_with(None, None, Some(id), &[])
}

/// `priority_kbs` only orders the batch (see [`INSTALL_SCRIPT`]); each entry is re-validated by
/// `priority_updates::powershell_list` before it is quoted.
fn install_script_with_priority(only_ids: Option<&[&str]>, driver_ids: Option<&[&str]>, priority_kbs: &[String]) -> String {
    script_with(only_ids, driver_ids, None, priority_kbs)
}

/// [`INSTALL_SCRIPT`] with every variable it reads set ahead of it. `$upgradeId` is `$null` except for
/// [`feature_upgrade_script`]: with it set, the script takes that one feature upgrade and nothing else.
fn script_with(only_ids: Option<&[&str]>, driver_ids: Option<&[&str]>, upgrade_id: Option<&str>, priority_kbs: &[String]) -> String {
    let list = |ids: Option<&[&str]>| match ids {
        None => "$null".to_string(),
        Some(ids) => format!("@({})", ids.iter().map(|id| format!("'{id}'")).collect::<Vec<_>>().join(",")),
    };
    let upgrade = upgrade_id.map_or_else(|| "$null".to_string(), |id| format!("'{id}'"));
    format!(
        "$onlyIds = {}\n$driverIds = {}\n$upgradeId = {upgrade}\n$upgradesCategoryId = '{UPGRADES_CATEGORY_ID}'\n$securityCategoryId = '{SECURITY_CATEGORY_ID}'\n$priorityKbs = {}\n{}{INSTALL_SCRIPT}",
        list(only_ids),
        list(driver_ids),
        crate::priority_updates::powershell_list(priority_kbs),
        crate::priority_updates::POWERSHELL_TEST
    )
}

/// Windows Update's "Upgrades" category (feature upgrades such as "Windows 11, version 26H2"). A
/// fixed Microsoft id, so it is quoted into the script by [`install_script`], like `$onlyIds`.
pub(crate) const UPGRADES_CATEGORY_ID: &str = "3689bdc8-b205-4af4-8d4a-a63924c5e9d5";

/// Windows Update's "Security Updates" category, which is ordered ahead of the rest.
pub(crate) const SECURITY_CATEGORY_ID: &str = "0fa1201d-4330-4fa8-8ae9-b877473b6441";

/// A Windows Update `UpdateID`: a GUID, so hex digits and dashes only.
pub(crate) fn is_update_id(id: &str) -> bool {
    id.len() == 36 && id.bytes().all(|b| b.is_ascii_hexdigit() || b == b'-')
}

/// `pub(crate)` because other modules drive PowerShell too, for the same reason this one does — one place naming the
/// interpreter and its flags means the 5.1-vs-`pwsh` decision above is made once rather than per caller. Never for a
/// SYSTEM pass that inventories the machine: that goes through [`run_powershell_file_within`].
pub(crate) fn run_powershell(script: &str) -> Result<std::process::Output> {
    Command::new(POWERSHELL)
        .args(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script])
        .output()
        .context("failed to run powershell")
}

/// First line of any script whose output the agent decodes as UTF-8. Windows PowerShell 5.1 writes
/// redirected output in the console's OEM code page, so without this accented names, non-English event
/// text and curly quotes arrive as `?` or U+FFFD. The `try` is for a host with no console to set it on;
/// the script then still runs, in whatever encoding it has.
pub(crate) const UTF8_OUTPUT: &str = "try { [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false) } catch { }\n";

/// [`run_powershell`] with a deadline: the interpreter is **killed** when `budget` runs out, and the
/// error's [`std::io::ErrorKind`] is `TimedOut`. `output()` cannot do that, and a read that merely stops
/// being waited for leaves `powershell.exe` running as SYSTEM after the failure has been reported, with
/// the next request starting a second one beside it.
pub(crate) fn run_powershell_within(script: &str, budget: std::time::Duration) -> Result<std::process::Output> {
    let mut command = Command::new(POWERSHELL);
    command.args(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script]);
    run_within(command, budget)
}

/// [`run_powershell_within`] with the script in a file rather than on the command line: `script` is written, with a BOM,
/// to `path` in the agent's state directory, run with `-File` ([`powershell_file_command`]) and deleted afterwards,
/// whether it succeeded, failed, timed out or could not be written. **A SYSTEM pass that inventories the machine (WMI/CIM
/// hardware or system reads) goes through this, never inline**: as `-Command <script>` CrowdStrike Falcon refuses such a
/// process at creation ("Access is denied", a "ReconCommands" detection), which is right of it, since SYSTEM PowerShell
/// with recon commands on its command line is what a hijacked agent would run, and there is no Falcon exclusion, by
/// decision (IP-1134, 11 Dec 2026). Used by `hardware_inventory::collect`, `hardware_check::read` and, since IP-1166,
/// `disk_encryption::state`, `system_info::read_firmware_identity` and `maker_bios::tick`, and, since IP-1186,
/// `bitlocker_keys::read` and every call of `bitlocker.rs` (through its one `run`); each caller has a path of its
/// own in `config`, so two passes never share a file. It never creates the state directory: on an installed PC
/// the service and `install.ps1` have made and locked it, and one made here would inherit `%ProgramData%`'s ACL. `printers.rs::execute` predates it and writes an input
/// file beside its script, so it keeps its own copy of the pattern.
pub(crate) fn run_powershell_file_within(path: &Path, script: &str, budget: std::time::Duration) -> Result<std::process::Output> {
    if let Err(err) = write_powershell_file(path, script) {
        let _ = std::fs::remove_file(path);
        return Err(anyhow::Error::new(err).context(format!("could not write {}", path.display())));
    }
    let output = run_within(powershell_file_command(path), budget);
    let _ = std::fs::remove_file(path);
    output
}

/// The script as [`run_powershell_file_within`] writes it: with a BOM, so Windows PowerShell 5.1 reads the file as UTF-8
/// (see `printers::with_bom`).
pub(crate) fn write_powershell_file(path: &Path, script: &str) -> std::io::Result<()> {
    std::fs::write(path, crate::printers::with_bom(script))
}

/// The launch [`run_powershell_file_within`] makes, with `printers.rs::execute`'s flags: the script is only ever the file
/// at `path`, so no `-Command`, no `-EncodedCommand` and no script text reaches the command line.
pub(crate) fn powershell_file_command(path: &Path) -> Command {
    let mut command = Command::new(POWERSHELL);
    command.args(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File"]).arg(path);
    command
}

/// The shape every file-run pass's test pins (IP-1163, IP-1166): `path` is `file_name` in the agent's state directory and
/// is no other pass's file; the launch is `-File` with that path and nothing inline (no `-Command`/`-EncodedCommand` in
/// any spelling, no script text); and what is written is the BOM, then `script` unchanged.
#[cfg(test)]
pub(crate) fn assert_runs_from_its_own_file(path: &Path, file_name: &str, script: &str) {
    let state = crate::config::hardware_inventory_state_path().to_string_lossy().into_owned();
    let in_state_dir = state.strip_suffix("hardware-inventory.json").unwrap().to_string() + file_name;
    assert_eq!(path.to_string_lossy(), in_state_dir, "in the agent's state directory");
    let others = [
        crate::config::hardware_inventory_script_path(),
        crate::config::hardware_check_script_path(),
        crate::config::iis_feature_script_path(),
        crate::config::disk_encryption_script_path(),
        crate::config::bitlocker_keys_script_path(),
        crate::config::bitlocker_script_path(),
        crate::config::repair_bitlocker_suspend_script_path(),
        crate::config::repair_bitlocker_resume_script_path(),
        crate::config::firmware_identity_script_path(),
        crate::config::maker_bios_check_script_path(),
        crate::config::printers_script_path(),
        crate::config::disk_cleanup_script_path(),
        crate::config::location_script_path(),
    ];
    assert_eq!(others.iter().filter(|other| other.as_path() == path).count(), 1, "no other pass's file");

    let command = powershell_file_command(path);
    assert_eq!(command.get_program(), POWERSHELL);
    let args: Vec<String> = command.get_args().map(|arg| arg.to_string_lossy().into_owned()).collect();
    assert_eq!(args, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", &path.to_string_lossy()]);
    for inline in ["-Command", "-EncodedCommand", "-c", "-ec", "-enc", "-e"] {
        assert!(!args.iter().any(|arg| arg.eq_ignore_ascii_case(inline)), "{inline}");
    }
    assert!(!args.iter().any(|arg| arg.contains("Get-CimInstance") || arg.contains(script.trim())), "no script text on the command line");

    let file = std::env::temp_dir().join(format!("kintsugi-{file_name}-test-{}.ps1", std::process::id()));
    write_powershell_file(&file, script).unwrap();
    let bytes = std::fs::read(&file).unwrap();
    let _ = std::fs::remove_file(&file);
    assert_eq!(&bytes[..3], &[0xEF, 0xBB, 0xBF]);
    assert_eq!(&bytes[3..], script.as_bytes());
}

/// The body of `signature`'s function in `source`, for the tests that check a pass calls the file runner and never the
/// inline one: those functions spawn PowerShell themselves, so the call is checked in the source.
#[cfg(test)]
pub(crate) fn function_body<'a>(source: &'a str, signature: &str) -> &'a str {
    let start = source.find(signature).unwrap_or_else(|| panic!("{signature} is where it was"));
    &source[start..start + source[start..].find("\n}\n").unwrap()]
}

/// Runs `command` with its output captured, polls for it to finish and kills it at the deadline. Both
/// pipes are drained on threads while it runs, so a script that prints more than a pipe holds cannot
/// stall waiting for a reader.
pub(crate) fn run_within(command: Command, budget: std::time::Duration) -> Result<std::process::Output> {
    run_within_with(command, budget, false)
}

/// [`run_powershell_within`] in a Job Object (IP-1336): the timeout ends everything the script started, and so does its
/// return. **Only for a script that starts no servicing work**: repair install (SetupHost), DISM, wusa and the disk
/// clean-up's DISM are meant to carry on after their script ends, and a job would kill them (see "Watchdog" in CLAUDE.md).
pub(crate) fn run_powershell_within_job(script: &str, budget: std::time::Duration) -> Result<std::process::Output> {
    let mut command = Command::new(POWERSHELL);
    command.args(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script]);
    run_within_with(command, budget, true)
}

fn run_within_with(mut command: Command, budget: std::time::Duration, in_job: bool) -> Result<std::process::Output> {
    use std::io::Read;
    use std::process::Stdio;
    use std::time::Instant;

    command.stdin(Stdio::null()).stdout(Stdio::piped()).stderr(Stdio::piped());
    // Only when asked (IP-1336): a job kills what the script left running, which servicing work relies on surviving.
    let (mut child, job) = if in_job {
        crate::job::spawn_in_job(&mut command).context("failed to run powershell")?
    } else {
        (command.spawn().context("failed to run powershell")?, None)
    };
    let mut stdout = child.stdout.take().context("no stdout pipe")?;
    let mut stderr = child.stderr.take().context("no stderr pipe")?;
    let out = std::thread::spawn(move || {
        let mut bytes = Vec::new();
        let _ = stdout.read_to_end(&mut bytes);
        bytes
    });
    let err = std::thread::spawn(move || {
        let mut bytes = Vec::new();
        let _ = stderr.read_to_end(&mut bytes);
        bytes
    });

    let deadline = Instant::now() + budget;
    let status = loop {
        if let Some(status) = child.try_wait().context("failed to wait for powershell")? {
            break status;
        }
        if Instant::now() >= deadline {
            crate::job::kill_job(&job);
            let _ = child.kill();
            let _ = child.wait();
            // The pipes close with the process, so the readers end.
            let _ = out.join();
            let _ = err.join();
            return Err(std::io::Error::new(std::io::ErrorKind::TimedOut, "powershell did not finish in time").into());
        }
        std::thread::sleep(std::time::Duration::from_millis(50));
    };

    // Before the readers are joined: anything the script left holding a pipe would otherwise keep them waiting.
    drop(job);
    Ok(std::process::Output { status, stdout: out.join().unwrap_or_default(), stderr: err.join().unwrap_or_default() })
}

/// True when [`run_within`] gave up on the command at its deadline.
pub(crate) fn timed_out(error: &anyhow::Error) -> bool {
    error.downcast_ref::<std::io::Error>().is_some_and(|e| e.kind() == std::io::ErrorKind::TimedOut)
}

/// Checks whether Windows Update has anything outstanding for this host.
///
/// Only ever called from the SYSTEM service. The macOS agent runs its equivalent from the *per-user*
/// process too (`softwareupdate -l` needs no elevation there), but on Windows the tray process asks
/// the service instead, via a `Plan` request — see `queue` for why that split exists at all.
pub fn check() -> Result<OsUpdateStatus> {
    let output = run_powershell(&search_script())?;

    if !output.status.success() {
        anyhow::bail!(
            "the Windows Update search exited with {}: {}",
            output.status,
            String::from_utf8_lossy(&output.stderr).trim()
        );
    }

    let status = parse_search_output(&String::from_utf8_lossy(&output.stdout));
    crate::logging::info(&format!(
        "checked for Windows updates: available={} latest_version={:?}",
        status.available, status.latest_version
    ));
    Ok(status)
}

/// The pure text-parsing half of [`check`], split out so it can be exercised directly against
/// sample output rather than only via a real (Windows-only) subprocess call — the same split the
/// macOS agent makes around `softwareupdate -l`.
fn parse_search_output(stdout: &str) -> OsUpdateStatus {
    let number = |key: &str| stdout.lines().find_map(|line| line.trim().strip_prefix(key)).map(str::trim);
    let reported = number("COUNT=").and_then(|value| value.parse::<u32>().ok());
    let result_code = number("RESULT=").and_then(|value| value.parse::<i32>().ok());
    let count = reported.unwrap_or(0) as usize;

    let has_count = stdout.lines().any(|line| line.trim().starts_with("COUNT="));
    let scan = result_code
        .filter(|_| has_count)
        .map(|result_code| crate::update_diagnostics::Scan { result_code, updates_found: count });

    let upgrades: Vec<(String, String)> = stdout
        .lines()
        .filter_map(|line| line.trim().strip_prefix("UPGRADE=")?.split_once(' '))
        .filter(|(id, title)| is_update_id(id) && !title.trim().is_empty())
        .map(|(id, title)| (id.to_string(), title.trim().to_string()))
        .collect();

    let offered_ids: Vec<String> =
        stdout.lines().filter_map(|line| line.trim().strip_prefix("ID=")).map(str::trim).filter(|id| is_update_id(id)).map(str::to_string).collect();

    if count == 0 {
        return OsUpdateStatus { scan, result_code, updates_found: reported, upgrades, offered_ids, ..OsUpdateStatus::default() };
    }

    // The first title is the most significant update in the search result. There's no single
    // "version" a set of Windows updates brings the host to the way a macOS point release has one,
    // so what's reported is the closest honest equivalent: what the administrator would see at the
    // top of the Windows Update page, plus how many others are queued behind it.
    let first_title = stdout
        .lines()
        .find_map(|line| line.trim().strip_prefix("TITLE="))
        .map(str::trim)
        .filter(|title| !title.is_empty());

    let latest_version = first_title.map(|title| latest_version_text(title, count));

    let no_restart = stdout
        .lines()
        .filter_map(|line| line.trim().strip_prefix("NORESTART=")?.split_once(' '))
        .filter(|(id, revision)| is_update_id(id) && !revision.is_empty() && revision.bytes().all(|b| b.is_ascii_digit()))
        .map(|(id, revision)| (id.to_string(), revision.to_string()))
        .collect();

    OsUpdateStatus { available: true, latest_version, no_restart, scan, result_code, updates_found: reported, upgrades, offered_ids }
}

/// What the server shows as the update waiting: the first title, and how many more are queued behind it. The title is
/// what is cut to fit the column, never the count: a title such as "Windows Malicious Software Removal Tool x64 - v5.148
/// (KB890830)" is 63 characters by itself, so cutting the whole text dropped "(+2 more)" and the cumulative update waiting
/// behind it was nowhere on the screen (IP-1182).
fn latest_version_text(title: &str, count: usize) -> String {
    if count <= 1 {
        return truncate_to_char_boundary(title, MAX_LATEST_VERSION_LENGTH);
    }
    let more = format!(" (+{} more)", count - 1);
    let room = MAX_LATEST_VERSION_LENGTH.saturating_sub(more.len());
    let title = truncate_to_char_boundary(title, room);
    format!("{title}{more}")
}

/// Trims `value` to at most `max_bytes`, never mid-character. A Windows update title routinely runs
/// well past the column's 64 characters ("2026-08 Cumulative Update for Windows 11 Version 24H2 for
/// x64-based Systems (KB5012345)"), and a plain byte slice could land inside a multi-byte character
/// and panic.
pub(crate) fn truncate_to_char_boundary(value: &str, max_bytes: usize) -> String {
    if value.len() <= max_bytes {
        return value.to_string();
    }

    let mut cut = max_bytes;
    while cut > 0 && !value.is_char_boundary(cut) {
        cut -= 1;
    }
    value[..cut].trim_end().to_string()
}

/// What the install script prints when Windows says the updates it just installed need a restart to
/// finish — `$installResult.RebootRequired`. [`install`] reads it back from the output, so the text
/// here and the line in [`INSTALL_SCRIPT`] have to agree; a test checks they do.
pub(crate) const REBOOT_REQUIRED_MARKER: &str = "a reboot is required to finish";

/// Whether Windows is waiting for a restart right now, from the two places it records that:
/// Component Based Servicing (OS updates and features) and Windows Update itself. Read live rather
/// than remembered, so it is true for an install this agent never ran and clears by itself after
/// the restart. A key that cannot be read counts as "not pending" — the same direction as the
/// other presence checks: a missed restart notice is better than a false one.
///
/// `PendingFileRenameOperations` is deliberately not read. Defender, Office, browser and driver
/// updaters queue file replacements there all the time, so it is non-empty on most machines most
/// of the day, and the dialog states a pending restart as a fact.
pub fn reboot_pending() -> bool {
    let (servicing, windows_update) = reboot_pending_keys();
    // Windows setup run with /noreboot sets neither key, nor does HP's BIOS flasher, so each says so itself; so does an
    // installer that said it needed one.
    servicing == Some(true) || windows_update == Some(true) || crate::repair_install::awaiting_restart() || crate::maker_bios::awaiting_restart()
        || restart_after_install_pending()
}

/// An installer (the security agent install) that ended with "restart needed" does not always write Windows' keys, so
/// the service leaves a marker, which counts as a pending restart until the host has restarted since it was written.
pub fn note_restart_needed_by_installer() {
    let path = crate::config::restart_after_install_marker_path();
    if let Err(err) = std::fs::write(&path, b"restart needed after an install\n") {
        crate::logging::warn(&format!("could not write {}: {err}", path.display()));
    }
}

/// Whether the marker exists and is newer than the last boot. An older one is a leftover from before the restart,
/// and is deleted.
fn restart_after_install_pending() -> bool {
    let path = crate::config::restart_after_install_marker_path();
    let Ok(modified) = std::fs::metadata(&path).and_then(|m| m.modified()) else { return false };
    // SAFETY: GetTickCount64 takes no arguments and cannot fail.
    let uptime = std::time::Duration::from_millis(unsafe { windows_sys::Win32::System::SystemInformation::GetTickCount64() });
    let booted = std::time::SystemTime::now().checked_sub(uptime);
    if booted.is_some_and(|boot| modified < boot) {
        let _ = std::fs::remove_file(&path);
        return false;
    }
    true
}

/// `(Component Based Servicing, Windows Update)`: whether each of the two keys [`reboot_pending`] reads exists,
/// kept apart so the reason sent to the server can say which. `None` is a key that could not be read for any
/// reason but "it is not there" (access denied, an I/O error): unknown, not "no restart".
fn reboot_pending_keys() -> (Option<bool>, Option<bool>) {
    use winreg::enums::{HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_64KEY};
    use winreg::RegKey;

    let hklm = RegKey::predef(HKEY_LOCAL_MACHINE);
    let key_exists = |path: &str| match hklm.open_subkey_with_flags(path, KEY_READ | KEY_WOW64_64KEY) {
        Ok(_) => Some(true),
        Err(err) if err.kind() == std::io::ErrorKind::NotFound => Some(false),
        Err(_) => None,
    };

    (
        key_exists(r"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending"),
        key_exists(r"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired"),
    )
}

/// Whether this host needs a restart, and why: what the server shows beside "Restart Needed"
/// (`Host.RestartRequired*`). `required` is `None` when the registry could not be read and nothing else
/// says yes: the report then leaves the field out, and the server keeps what it knew, where a `false`
/// would have cleared a real pending restart.
#[derive(Debug, PartialEq, Eq)]
pub struct RestartState {
    pub required: Option<bool>,
    pub because: Option<String>,
}

/// `install_said_so` is the install's own answer (`InstallOutcome::reboot_required`), passed only right
/// after an install, when Windows has said so but may not have written its registry keys yet. The first
/// reason that applies wins; they all mean the same thing to the person reading it.
pub fn restart_state(install_said_so: bool) -> RestartState {
    let (servicing, windows_update) = reboot_pending_keys();
    let state = restart_state_from(install_said_so, servicing, windows_update);
    // A staged repair install sets neither key (see `reboot_pending`); it is the reason only when nothing else is.
    if state.required != Some(true) && crate::repair_install::awaiting_restart() {
        return RestartState { required: Some(true), because: Some("an in-place repair install of Windows is waiting for a restart".to_string()) };
    }
    if state.required != Some(true) && crate::maker_bios::awaiting_restart() {
        return RestartState { required: Some(true), because: Some("a BIOS update from the PC's maker is waiting for a restart".to_string()) };
    }
    if state.required != Some(true) && restart_after_install_pending() {
        return RestartState { required: Some(true), because: Some("A security agent install is waiting for a restart".to_string()) };
    }
    state
}

fn restart_state_from(install_said_so: bool, servicing: Option<bool>, windows_update: Option<bool>) -> RestartState {
    let yes = |because: &str| RestartState { required: Some(true), because: Some(because.to_string()) };
    if install_said_so {
        yes("Windows updates were installed")
    } else if windows_update == Some(true) {
        yes("Windows Update is waiting for a restart")
    } else if servicing == Some(true) {
        yes("Windows servicing is waiting for a restart")
    } else if servicing == Some(false) && windows_update == Some(false) {
        RestartState { required: Some(false), because: None }
    } else {
        RestartState { required: None, because: None }
    }
}

/// What the install did, beyond "it worked".
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct InstallOutcome {
    /// Whether Windows said a restart is needed to finish. Most updates do not — a Defender
    /// definitions update never does — which is why a forced run restarts only when this is true.
    pub reboot_required: bool,
}

const FEATURE_UPGRADE_RUNNING: &str = "a Windows feature upgrade is installing; Windows updates wait for it";

/// How long a feature upgrade's download and install may take before it is killed. Gigabytes, and setup's own work after;
/// Windows Update keeps what it downloaded, so a later go resumes rather than starting over.
pub const FEATURE_UPGRADE_BUDGET: std::time::Duration = std::time::Duration::from_secs(4 * 60 * 60);

/// Why [`install_feature_upgrade`] did not start: another install of Windows was running when it came to start. Nothing ran,
/// so `feature_update::tick` neither files it on Failed Updates nor starts the three-day retry pause for it; the next hourly
/// tick tries again. Before IP-1177 these were reported as failed upgrades and paused like one.
#[derive(Debug)]
pub struct NotStarted(pub String);

impl std::fmt::Display for NotStarted {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(f, "the feature upgrade did not start: {}", self.0)
    }
}

impl std::error::Error for NotStarted {}

/// Downloads and installs the one feature upgrade `id` names (see `feature_update`), alone: never in a batch with the
/// security updates it once took down with it. Never restarts: Windows finishes it at the next restart, which the restart
/// policy orders. Refused while anything else is installing Windows, as the ordinary install is, with a [`NotStarted`].
pub fn install_feature_upgrade(id: &str) -> Result<InstallOutcome> {
    if !is_update_id(id) {
        anyhow::bail!("refusing to install '{id}': not a Windows Update id");
    }
    if let Some(reason) = feature_upgrade_refusal() {
        return Err(NotStarted(reason.to_string()).into());
    }
    crate::logging::info(&format!("installing the Windows feature upgrade {id}"));
    // The retry runs inside the running mark, so setup.exe does not start between the clear and the second go.
    install_marked(&feature_upgrade_script(id), FEATURE_UPGRADE_BUDGET, |script, budget| {
        run_install(script, budget).or_else(|failure| retry_after_repeated_download_failure(script, budget, failure))
    })
}

/// Another install of Windows running now, which a feature upgrade waits for: the repair install, an update install, or a
/// `wusa` the repair ladder started. `feature_update::decide` asks it first (`other_install`), so the hourly report gives
/// the reason; [`install_feature_upgrade`] asks again as it starts, since one may have begun in between.
pub(crate) fn feature_upgrade_refusal() -> Option<&'static str> {
    if let Some(reason) = crate::repair_install::blocks_updates() {
        return Some(reason);
    }
    if install_running() {
        return Some("a Windows update install is running");
    }
    if crate::update_repair::package_install_running() {
        return Some(WUSA_RUNNING);
    }
    None
}

const WUSA_RUNNING: &str = "a standalone update package (wusa) started by an earlier repair is still installing; Windows updates wait for it";

/// Why [`install`] and [`install_without_restart`] did not start: a restart this service ordered is counting down. Callers
/// match on it ([`is_restart_refusal`]) so it is neither reported as a failed update nor counted as one: nothing ran, and the
/// next install after the restart takes the update.
pub const RESTART_UNDER_WAY: &str =
    "not started: Kintsugi has ordered a restart, and Windows refuses an update search while one counts down; the update installs after the restart";

/// When the restart this process last ordered goes off, in epoch seconds; 0 when it ordered none or took it back. In memory
/// only: every restart and every install runs in the service, and a service restart ends the countdown's relevance.
static RESTART_DUE_AT: std::sync::atomic::AtomicU64 = std::sync::atomic::AtomicU64::new(0);

/// How long past its due time a restart still holds installs back: Windows takes a moment to begin, and an install started in
/// that moment fails just the same.
const RESTART_DUE_GRACE_SECS: u64 = 120;

/// Whether a restart this service ordered (`shutdown.exe /r /t N`, [`restart`]) is counting down. Windows refuses an update
/// search for the whole countdown with "A system shutdown is in progress" (0x8007045B), not only once it goes off: on Patch
/// Tuesday, 9 Dec 2026, H5CD350KMVN's Restart now was ordered at 06:50:45 with five minutes to run, and an install started by
/// the check-in's nobody-logged-on pass after its person signed out failed its search at 06:53. `restart_watch` already holds
/// a restart while an install runs; this is the other order, an install that would start under a restart.
pub fn restart_under_way() -> bool {
    restart_under_way_at(RESTART_DUE_AT.load(std::sync::atomic::Ordering::SeqCst), crate::schedule::now_epoch())
}

fn restart_under_way_at(due_at: u64, now: u64) -> bool {
    due_at != 0 && now <= due_at.saturating_add(RESTART_DUE_GRACE_SECS)
}

/// Whether `error` is [`RESTART_UNDER_WAY`]: an install that never started, not a failed one.
pub fn is_restart_refusal(error: &anyhow::Error) -> bool {
    format!("{error:#}").contains(RESTART_UNDER_WAY)
}

/// Whether `install` is running, the repair ladder included. A caller that gave up waiting (the tray's timeout) does not stop it,
/// so `repair_install::tick` asks this before it starts a repair install: two installs of Windows must not run at once.
static INSTALL_RUNNING: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

pub fn install_running() -> bool {
    INSTALL_RUNNING.load(std::sync::atomic::Ordering::SeqCst)
}

/// Tests that read or set the global mark take this, or one test's mark shows up in another's assertion.
#[cfg(test)]
pub(crate) static MARK_TEST_LOCK: std::sync::Mutex<()> = std::sync::Mutex::new(());

/// Marks `install` as running until it is dropped, on every way out, a panic included.
pub(crate) struct InstallRunning;

impl InstallRunning {
    pub(crate) fn start() -> Self {
        INSTALL_RUNNING.store(true, std::sync::atomic::Ordering::SeqCst);
        Self
    }
}

impl Drop for InstallRunning {
    fn drop(&mut self) {
        INSTALL_RUNNING.store(false, std::sync::atomic::Ordering::SeqCst);
    }
}

/// Installs everything the search finds. Runs as SYSTEM, from the service — the one privileged step
/// the tray process explicitly hands off (see `queue`).
///
/// A failure [`repair_for`] recognises gets one repair and one more install, because a damaged
/// component store or a dead update service fails the same way every cycle until something repairs
/// it, and the repair is the one the server's own Failed Updates explanation tells an administrator
/// to run by hand (`OperatingSystemUpdateFailure.cs`). Once per call, never in a loop. What was tried
/// leads the reported text ("repaired with DISM, still failed: …"), so the screen tells a repair that
/// did not help from a failure nobody tried to fix, and the codes after it still match the server's
/// explanation.
///
/// Nothing is installed while an in-place repair install is running or waiting for its restart, and every result is
/// told to `repair_install`, which schedules one when the same breakage survives a restart.
pub fn install() -> Result<InstallOutcome> {
    if restart_under_way() {
        anyhow::bail!("{RESTART_UNDER_WAY}");
    }
    if let Some(reason) = crate::repair_install::blocks_updates() {
        anyhow::bail!("{reason}");
    }
    if crate::feature_update::running() {
        anyhow::bail!("{FEATURE_UPGRADE_RUNNING}");
    }
    if crate::update_repair::package_install_running() {
        anyhow::bail!("{WUSA_RUNNING}");
    }
    let _running = InstallRunning::start();
    // The tray's update card (IP-1278), written while the running mark is set so a poll never sees a gap. Only this install
    // shows one: the silent pass's no-restart installs and the driver and package installs never do.
    crate::update_notice::started(crate::update_notice::Kind::Updates);
    match install_and_repair() {
        Ok(outcome) => {
            let phase = if outcome.reboot_required { crate::update_notice::Phase::RestartNeeded } else { crate::update_notice::Phase::Completed };
            crate::update_notice::finished(crate::update_notice::Kind::Updates, phase);
            crate::repair_install::note_success();
            // A standalone package kept for another attempt is not needed any more (`update_repair::cached_or_fetched`).
            crate::update_repair::discard_packages();
            Ok(outcome)
        }
        Err(failure) => {
            crate::update_notice::finished(crate::update_notice::Kind::Updates, crate::update_notice::Phase::NotFinished);
            let text = format!("{failure:#}");
            // A reason for the disk clean-up to free space after the next check-in (`disk_cleanup::trigger`).
            if out_of_space(&text) {
                crate::update_repair::mark_short_of_space(None);
            }
            Err(match crate::repair_install::note_failure(&text) {
                Some(note) => failure.context(note),
                None => failure,
            })
        }
    }
}

/// Whether an install failed for disk space: the words the server's "Not enough disk space" explanation matches for
/// Windows (`OperatingSystemUpdateFailure`), so the clean-up starts for the failures that screen blames on space.
pub(crate) fn out_of_space(failure: &str) -> bool {
    let text = failure.to_ascii_lowercase();
    ["0x80070070", "not enough space", "not enough storage", "gb free on the system drive"].iter().any(|words| text.contains(words))
}

fn install_and_repair() -> Result<InstallOutcome> {
    crate::logging::info("installing pending Windows updates");
    let failure = match run_install(&install_script(None), None) {
        Ok(outcome) => {
            // An earlier give-up of the repair ladder is over: the store let an install through.
            crate::update_repair::clear_gave_up();
            return Ok(outcome);
        }
        Err(failure) => failure,
    };
    let text = format!("{failure:#}");
    // A damaged component store has its own ladder: a second install, DISM, the update's standalone package, and then
    // a clear NEEDS_REPAIR. See `update_repair`.
    if let Some(store) = crate::update_repair::store_failure(&text) {
        let (outcome, fixed_by) = crate::update_repair::run_ladder(failure, &store, &mut crate::update_repair::RealSteps)?;
        crate::logging::info(&format!("the Windows update install was fixed by {fixed_by}"));
        return Ok(outcome);
    }
    // A download refused because nobody was signed in (0x80246016) gets the update's standalone package instead, which does
    // not go through Windows Update's download manager. See `update_repair::install_package_instead`.
    if let Some(refused) = crate::update_repair::no_user_download(&text) {
        let (outcome, fixed_by) = crate::update_repair::install_package_instead(failure, &refused, &mut crate::update_repair::RealSteps)?;
        crate::update_repair::clear_gave_up();
        crate::logging::info(&format!("the Windows update install was fixed by {fixed_by}"));
        return Ok(outcome);
    }
    let Some(repair) = repair_for(&text) else {
        // Not a failure with a repair of its own: a second 0x80240034 for one update is the one case that gets the cache cleared.
        return retry_after_repeated_download_failure(&install_script(None), None, failure);
    };
    crate::logging::warn(&format!("the Windows update install failed; trying to {} and installing once more", repair.attempt));
    let repaired = if *repair == CLEAR_DOWNLOAD_CACHE { run_clear_download_cache() } else { run_repair(repair) };
    if let Err(err) = repaired {
        // No second install: it would fail on the same unrepaired store or service.
        return Err(failure.context(format!("tried to {}, which failed ({err:#})", repair.attempt)));
    }
    run_install(&install_script(None), None).map_err(|retry| retry.context(format!("{}, still failed", repair.done)))
}

/// The code whose second failure for the same update within three days clears the download cache (IP-1334): a download that
/// failed with it twice on a healthy PC and went through once `SoftwareDistribution\Download` was cleared (IP-1273 items 24 and 11).
const REPEATED_DOWNLOAD_CODE: &str = "0x80240034";

/// How long a download failure is remembered: a second 0x80240034 for the same update within three days is "repeated".
const REPEATED_DOWNLOAD_WINDOW_SECS: u64 = 3 * 24 * 60 * 60;

/// The last download failure of each update, by update id (the install script's `download failed <id> <code>` line), kept in
/// `download-failures.json` so the next install can tell a repeat from a first.
#[derive(Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
struct DownloadFailures {
    #[serde(default)]
    updates: std::collections::BTreeMap<String, DownloadFailure>,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
struct DownloadFailure {
    /// The code, lower case.
    code: String,
    /// When it last failed, epoch seconds.
    at: u64,
    /// Whether the cache was already cleared for this run of failures: once only, so a download that still fails after the
    /// clear does not clear it again every hour.
    #[serde(default)]
    cleared: bool,
}

impl DownloadFailures {
    fn load() -> Self {
        std::fs::read_to_string(crate::config::download_failures_path()).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default()
    }

    fn save(&self) {
        let written = serde_json::to_string(self).map_err(anyhow::Error::from).and_then(|text| std::fs::write(crate::config::download_failures_path(), text).map_err(Into::into));
        if let Err(err) = written {
            crate::logging::warn(&format!("could not save the download failures: {err:#}"));
        }
    }

    /// Records this install's download failures (`(code, title)`, [`download_failures_in`]) and says whether one is a repeated
    /// 0x80240034: the same update's previous failure within three days had the same code, and the cache was not cleared for
    /// it already. Entries older than the window are dropped.
    fn note(&mut self, failures: &[(String, String)], now: u64) -> bool {
        self.updates.retain(|_, known| now.saturating_sub(known.at) < REPEATED_DOWNLOAD_WINDOW_SECS);
        let mut repeated = false;
        for (code, title) in failures {
            let before = self.updates.get(title).filter(|known| known.code == *code);
            let repeat = code == REPEATED_DOWNLOAD_CODE && before.is_some_and(|known| !known.cleared);
            let cleared = repeat || before.is_some_and(|known| known.cleared);
            self.updates.insert(title.clone(), DownloadFailure { code: code.clone(), at: now, cleared });
            repeated |= repeat;
        }
        repeated
    }
}

/// The download failures in an install's output: one `(code, update id)` per `download failed <id> 0x<8 hex>` line, the code
/// lower case. The line is the script's own, beside the unchanged `download result code` one the server classifies. The first
/// such line may carry the failure's own prefix, so the text is searched, not anchored.
fn download_failures_in(text: &str) -> Vec<(String, String)> {
    const MARK: &str = "download failed ";
    text.lines()
        .filter_map(|line| {
            let mut words = line[line.find(MARK)? + MARK.len()..].split_whitespace();
            let (id, code) = (words.next()?, words.next()?);
            let valid = is_update_id(id) && code.len() == 10 && code.starts_with("0x") && code[2..].bytes().all(|b| b.is_ascii_hexdigit());
            valid.then(|| (code.to_ascii_lowercase(), id.to_ascii_lowercase()))
        })
        .collect()
}

/// A failed install whose download of one update failed with 0x80240034 for the second time within three days
/// (IP-1334): clears Windows Update's download cache ([`run_clear_download_cache`]) and runs `script` once more at once.
/// The first 0x80240034 is retried the ordinary way (the next install), and a failure of any other kind comes back as it is.
/// Evidence: IP-1273 items 24 and 11 (a feature upgrade that failed to download twice with it).
fn retry_after_repeated_download_failure(script: &str, budget: Option<std::time::Duration>, failure: anyhow::Error) -> Result<InstallOutcome> {
    let failures = download_failures_in(&format!("{failure:#}"));
    if failures.is_empty() {
        return Err(failure);
    }
    let mut known = DownloadFailures::load();
    let repeated = known.note(&failures, crate::schedule::now_epoch());
    known.save();
    if !repeated {
        return Err(failure);
    }
    crate::logging::warn(&format!("a download failed with {REPEATED_DOWNLOAD_CODE} for the second time in three days; clearing Windows Update's download cache and installing once more"));
    if let Err(err) = run_clear_download_cache() {
        return Err(failure.context(format!("tried to {}, which failed ({err:#})", CLEAR_DOWNLOAD_CACHE.attempt)));
    }
    run_install(script, budget).map_err(|retry| retry.context(format!("{} after a repeated {REPEATED_DOWNLOAD_CODE}, still failed", CLEAR_DOWNLOAD_CACHE.done)))
}

/// One repair [`install`] may make before its second try.
#[derive(Debug, PartialEq, Eq)]
pub(crate) struct Repair {
    /// What the failure text says was tried, as "tried to …" and "trying to …".
    attempt: &'static str,
    /// What it says when the repair ran and the install still failed, as "…, still failed".
    done: &'static str,
    script: &'static str,
    budget: std::time::Duration,
}

/// `DISM /Online /Cleanup-Image /RestoreHealth`, Microsoft's documented repair for a component store an
/// update cannot be applied to: it checks the store, replaces damaged files from Windows Update and
/// leaves healthy ones alone, so running it again is harmless. Started with `Start-Process` without
/// `-NoNewWindow` or a redirect, which Windows PowerShell does through ShellExecute and so hands DISM
/// none of this PowerShell's handles. That is what lets [`run_within`] keep its deadline: a DISM holding
/// our output pipe would keep the reader threads waiting after PowerShell was killed. It also means
/// DISM is not killed with it and finishes the repair by itself, the safe direction for a servicing
/// operation; the next cycle then installs on the repaired store. Exit 3010 is success that wants a
/// restart. Errors are caught and printed for the same reason [`INSTALL_SCRIPT`] never uses
/// `Write-Error`.
pub(crate) const RESTORE_HEALTH: Repair = Repair {
    attempt: "repair Windows' component store with DISM",
    done: "repaired with DISM",
    script: r#"
try {
    # The disk clean-up leaves DISM /StartComponentCleanup running on purpose (`disk_cleanup`), and two DISMs cannot service
    # the store at once: this one would fail on a healthy PC and send it down the heavy rungs. Wait for it, 20 minutes at
    # most (the 45-minute budget below still leaves a full repair's time), and say so if it is still going.
    $waited = 0
    while ((Get-Process -Name Dism -ErrorAction SilentlyContinue) -and $waited -lt 1200) {
        Start-Sleep -Seconds 10
        $waited += 10
    }
    if (Get-Process -Name Dism -ErrorAction SilentlyContinue) {
        Write-Output 'DISM_BUSY: another DISM was still running after 20 minutes'
        exit 1
    }
    $dism = Join-Path $env:SystemRoot 'System32\Dism.exe'
    $p = Start-Process -FilePath $dism -ArgumentList '/Online', '/Cleanup-Image', '/RestoreHealth' -WindowStyle Hidden -Wait -PassThru -ErrorAction Stop
} catch {
    Write-Output $_.Exception.Message
    exit 1
}
Write-Output ('DISM exit code 0x{0:X8}' -f $p.ExitCode)
if ($p.ExitCode -ne 0 -and $p.ExitCode -ne 3010) { exit 1 }
exit 0
"#,
    // RestoreHealth usually takes 15–30 minutes, longer on a slow link since it downloads its repair
    // files; 45 is half again the slow end. Waiting longer costs more than it buys: the service thread
    // drains no queue and checks in nowhere meanwhile, and running out costs only this install's retry,
    // as DISM carries on (above). Whatever waits on the whole install allows for it through
    // [`PROMPTED_INSTALL_WORST_CASE`].
    budget: std::time::Duration::from_secs(45 * 60),
};

/// The longest [`install`] can take, for everything that waits on it: the tray's `OS_UPDATE_TIMEOUT`
/// (patch_cycle.rs), which otherwise gives up before the result and so never asks for a forced run's
/// restart, and the self-update restart helper's `STOP_TIMEOUT` (self_update.rs), since the service
/// drains its queue, this install included, before it stops. The worst case is the whole repair ladder
/// (`update_repair`): the first install and three more (a second, one after DISM, one after the standalone
/// package) at 60 minutes each, [`RESTORE_HEALTH`]'s 45-minute budget, the standalone package step's own
/// worst case (`update_repair::MSU_STEP_WORST_CASE`), and 15 minutes for the check-in or queue request the
/// install may wait behind: 240 + 45 + 294 + 15 = 594 minutes. Computed from the budgets, so they move
/// together. [`RESTART_SERVICES`]' and [`CLEAR_DOWNLOAD_CACHE`]'s 5 minutes fit inside it.
pub const PROMPTED_INSTALL_WORST_CASE: std::time::Duration = std::time::Duration::from_secs(
    4 * 60 * 60 + RESTORE_HEALTH.budget.as_secs() + crate::update_repair::MSU_STEP_WORST_CASE.as_secs() + 15 * 60,
);

/// Restarts the Windows Update service and the Windows Modules Installer, for an install whose
/// service fell over mid-way. `Restart-Service` works through the service control manager and starts
/// nothing of its own, so the deadline here kills all of it — needed, since it waits for ever on a
/// service stuck stopping.
const RESTART_SERVICES: Repair = Repair {
    attempt: "restart the Windows Update services",
    done: "restarted the Windows Update services",
    script: r#"
try {
    Restart-Service -Name wuauserv, TrustedInstaller -Force -ErrorAction Stop
} catch {
    Write-Output $_.Exception.Message
    exit 1
}
exit 0
"#,
    budget: std::time::Duration::from_secs(5 * 60),
};

/// Empties Windows Update's download cache, `SoftwareDistribution\Download`, for a download that failed on a missing
/// or corrupt cached file: Windows fetches each update again on the next install. Only that folder: the rest of
/// SoftwareDistribution (DataStore holds the update history), catroot2 and the registry are left alone, which a test
/// holds. Shane allowed this one exception to "never reset SoftwareDistribution" on 1 Dec 2026, after a
/// fleet PC's Defender platform update failed to download with 0x80070002.
///
/// **It cannot hang, and it never leaves Windows Update stopped** (IP-1210). It used to `Stop-Service` both services,
/// which waits for ever on a busy `wuauserv`, then delete the folder's contents, so on a PC that was mid-install it ran
/// into its 5-minute budget ("did not finish in time") and the kill could leave `wuauserv` and BITS stopped. Now each
/// service is asked to stop with `.Stop()` and polled every 2 seconds for up to 120; one still running after that means
/// Windows Update is busy and the script says so and deletes nothing. The folder is then renamed to
/// `Download.kintsugi-old` (one rename, so nothing holds the time a recursive delete takes while the services are
/// stopped) and an empty `Download` made; the services start again in `finally`, and only then is the old folder deleted
/// with `rd /s /q`. A delete cut short is harmless: the next clear removes the old folder first, and the old folder is
/// the `Download` folder renamed, not another path. `os_update::run_clear_download_cache` starts both services again when
/// the budget kills the script anyway.
const CLEAR_DOWNLOAD_CACHE: Repair = Repair {
    attempt: "clear Windows Update's download cache",
    done: "cleared Windows Update's download cache",
    script: r#"
$download = Join-Path $env:SystemRoot 'SoftwareDistribution\Download'
$old = $download + '.kintsugi-old'
$failed = $null
try {
    $services = @(Get-Service -Name wuauserv, bits -ErrorAction Stop)
    foreach ($service in $services) {
        if ($service.Status -ne 'Stopped') { try { $service.Stop() } catch { } }
    }
    $waited = 0
    while ($waited -lt 120) {
        $running = @($services | ForEach-Object { $_.Refresh(); $_ } | Where-Object { $_.Status -ne 'Stopped' })
        if ($running.Count -eq 0) { break }
        Start-Sleep -Seconds 2
        $waited += 2
    }
    if ($running.Count -ne 0) {
        $failed = 'Windows Update was busy and did not stop within 2 minutes'
    } elseif (Test-Path -LiteralPath $download) {
        if (Test-Path -LiteralPath $old) { cmd /c rd /s /q "$old" | Out-Null }
        Rename-Item -LiteralPath $download -NewName 'Download.kintsugi-old' -ErrorAction Stop
        try {
            New-Item -ItemType Directory -Path $download -ErrorAction Stop | Out-Null
        } catch {
            # The rename worked and the new folder did not: put the old one back, so Windows Update is not left with none.
            $failed = "could not create a new Download folder: $($_.Exception.Message)"
            try {
                Rename-Item -LiteralPath $old -NewName 'Download' -ErrorAction Stop
                $failed += '; the old Download folder was put back'
            } catch {
                $failed += "; and it could not be put back: $($_.Exception.Message)"
            }
        }
    }
} catch {
    $failed = $_.Exception.Message
} finally {
    Start-Service -Name bits, wuauserv -ErrorAction SilentlyContinue
}
if (Test-Path -LiteralPath $old) { cmd /c rd /s /q "$old" | Out-Null }
if ($failed) {
    Write-Output $failed
    exit 1
}
exit 0
"#,
    budget: std::time::Duration::from_secs(5 * 60),
};

/// [`CLEAR_DOWNLOAD_CACHE`] through [`run_repair`], and when the script was killed at its budget (a timeout, not a failure
/// it reported) Windows Update's two services are started again before the error goes back, so a killed script never leaves
/// them stopped. Within [`SERVICES_START_BUDGET`]; whether that start worked is not asked.
fn run_clear_download_cache() -> Result<()> {
    let result = run_repair(&CLEAR_DOWNLOAD_CACHE);
    if result.as_ref().is_err_and(timed_out) {
        let _ = run_powershell_within(START_UPDATE_SERVICES, SERVICES_START_BUDGET);
    }
    result
}

const START_UPDATE_SERVICES: &str = "Start-Service -Name bits, wuauserv -ErrorAction SilentlyContinue";
const SERVICES_START_BUDGET: std::time::Duration = std::time::Duration::from_secs(60);

/// The codes that send a failure to [`RESTORE_HEALTH`]: the markers `OperatingSystemUpdateFailure.cs`
/// (src/Kintsugi.Application/PatchFailures/) explains as "Windows' update files are damaged", lower
/// case as there, plus 0x800f0922 (CBS_E_INSTALLERS_FAILED, servicing failing part-way), which the
/// server does not classify yet. Its 0x80070bc9 is left out on purpose: that is ERROR_FAIL_REBOOT_REQUIRED,
/// which a restart clears and DISM does not, and each DISM run holds the service for up to its budget.
///
/// The last four are the same damage met by a cumulative update, which went to a person until December 2026: 0x800f0993
/// (Microsoft's "rebase hydration" failure on PCs upgraded in place, beside 0x80073712 in its own advisory) and 0x80070306,
/// which it prints with it; 0x800f0989 (PSFX_E_MATCHING_BINARY_MISSING), which Microsoft fixes with an in-place upgrade; and
/// 0x800736b3 (ERROR_SXS_ASSEMBLY_NOT_FOUND). On Patch Tuesday, 9 Dec 2026, 13 PCs failed KB5135566 with one of them. The
/// ladder's standalone package (checkpoint included) is the fix the server already suggested by hand, and its last rung, the
/// repair install, is Microsoft's.
///
/// 0x800f0991 is not a documented code. Six PCs failed KB5135566 with it on 10 and 11 Dec 2026, one of them a day after it
/// failed with 0x80070306, and the fixes reported for it on Microsoft Q&A are this family's: the update's standalone package
/// from the catalog, or an in-place repair install.
pub(crate) const DAMAGED_STORE_CODES: [&str; 9] =
    ["0x80073712", "0x800f0831", "0x800f081f", "0x800f0922", "0x800f0993", "0x80070306", "0x800f0989", "0x800736b3", "0x800f0991"];

/// The codes that send a failure to [`RESTART_SERVICES`]: RPC_S_CALL_FAILED and RPC_S_SERVER_UNAVAILABLE,
/// what Windows Update's COM client reports when the service behind it died mid-call.
pub(crate) const SERVICE_DIED_CODES: [&str; 2] = ["0x800706be", "0x800706ba"];

/// The codes that send a failure to [`CLEAR_DOWNLOAD_CACHE`]: a cached file missing (ERROR_FILE_NOT_FOUND,
/// ERROR_PATH_NOT_FOUND) or unusable (WU_E_DM_NOTDOWNLOADED, WU_E_UH_NEEDANOTHERDOWNLOAD, and CRYPT_E_NOT_FOUND when
/// a downloaded file's signature cannot be found).
pub(crate) const DOWNLOAD_CACHE_CODES: [&str; 5] = ["0x80070002", "0x80070003", "0x80246007", "0x8024200d", "0x80092004"];

/// Which repair a failed install's text calls for, if any. The install script prints codes upper case
/// (`0x{2:X8}` in [`INSTALL_SCRIPT`]), so the text is lowered to match. A damaged component store is not here: it has its
/// own ladder (`update_repair`), which `install_and_repair` tries first with exactly the same codes, so nothing carrying
/// one ever reaches this function. A dead service wins over the download cache.
fn repair_for(failure: &str) -> Option<&'static Repair> {
    let failure = failure.to_ascii_lowercase();
    let names = |codes: &[&str]| codes.iter().any(|code| failure.contains(code));
    if names(&SERVICE_DIED_CODES) {
        Some(&RESTART_SERVICES)
    } else if names(&DOWNLOAD_CACHE_CODES) {
        Some(&CLEAR_DOWNLOAD_CACHE)
    } else {
        None
    }
}

pub(crate) fn run_repair(repair: &Repair) -> Result<()> {
    let output = run_powershell_within(repair.script, repair.budget)?;
    let combined = format!("{}{}", String::from_utf8_lossy(&output.stdout), String::from_utf8_lossy(&output.stderr));
    crate::logging::info(&format!("tried to {} (exit {}): {}", repair.attempt, output.status, combined.trim()));
    if !output.status.success() {
        anyhow::bail!("{}", combined.trim());
    }
    Ok(())
}

/// How long the silent pass's install may run before it is killed. The pass runs on the service
/// thread, which drains the queue and hears a stop only between steps, so a Windows Update that hangs
/// must not hold it; a definitions update takes a minute or two. [`install`] has none: somebody asked
/// for it, and a cumulative update can take most of an hour.
const SILENT_INSTALL_BUDGET: std::time::Duration = std::time::Duration::from_secs(15 * 60);

/// Installs only the updates `ids` names (from [`OsUpdateStatus::no_restart`]), and of those only
/// the ones Windows still says never restart — Defender definitions and the like — for the
/// service's silent pass (`service::install_windows_updates_without_restart`). Everything else
/// stays pending for the tray's prompt. No repair here, unlike [`install`]: a DISM run alone can
/// outlast [`SILENT_INSTALL_BUDGET`], so a failure waits for the prompted install, which repairs it.
pub fn install_without_restart(ids: &[&str]) -> Result<InstallOutcome> {
    if let Some(id) = ids.iter().find(|id| !is_update_id(id)) {
        anyhow::bail!("refusing to install '{id}': not a Windows Update id");
    }
    if restart_under_way() {
        anyhow::bail!("{RESTART_UNDER_WAY}");
    }
    if let Some(reason) = crate::repair_install::blocks_updates() {
        anyhow::bail!("{reason}");
    }
    if crate::feature_update::running() {
        anyhow::bail!("{FEATURE_UPGRADE_RUNNING}");
    }
    if crate::update_repair::package_install_running() {
        anyhow::bail!("{WUSA_RUNNING}");
    }
    crate::logging::info(&format!("installing {} pending Windows update(s) that need no restart", ids.len()));
    install_marked(&install_script(Some(ids)), SILENT_INSTALL_BUDGET, run_install)
}

/// Runs one install with [`install_running`] true, so `repair_install::tick` does not start setup.exe under the hourly
/// silent pass (`install` marks its own, and the two never nest: a nested drop would clear the other's mark).
fn install_marked(
    script: &str,
    budget: std::time::Duration,
    run: impl FnOnce(&str, Option<std::time::Duration>) -> Result<InstallOutcome>,
) -> Result<InstallOutcome> {
    let _running = InstallRunning::start();
    run(script, Some(budget))
}

/// Installs the driver and firmware updates Windows Update offers this device, by update id
/// (`hardware_check`'s `device-updates`). Only a driver update Windows Update still offers and whose id
/// is listed is taken, so a forged or stale id installs nothing. Never restarts: what needs one (a
/// firmware capsule always does, and Windows suspends BitLocker for it) is finished at the next restart.
/// No repair, like [`install_without_restart`]: it runs on the service thread under its own budget.
pub fn install_device_updates(ids: &[&str]) -> Result<InstallOutcome> {
    if ids.is_empty() {
        anyhow::bail!("no driver or firmware update to install");
    }
    if let Some(id) = ids.iter().find(|id| !is_update_id(id)) {
        anyhow::bail!("refusing to install '{id}': not a Windows Update id");
    }
    crate::logging::info(&format!("installing {} driver or firmware update(s) from Windows Update: {}", ids.len(), ids.join(", ")));
    run_install(&driver_install_script(ids), Some(crate::hardware_check::DEVICE_UPDATES_INSTALL_BUDGET))
}

/// How long one of the ladder's own installs may run before it is killed: the 60 minutes per install that
/// [`PROMPTED_INSTALL_WORST_CASE`] allows for. Without it a hung install in the ladder held the service thread for good.
pub(crate) const LADDER_INSTALL_BUDGET: std::time::Duration = std::time::Duration::from_secs(60 * 60);

/// One install of everything pending, no repair: the ladder's own installs (`update_repair`), each bounded.
pub(crate) fn install_pending() -> Result<InstallOutcome> {
    run_install(&install_script(None), Some(LADDER_INSTALL_BUDGET))
}

pub(crate) fn run_install(script: &str, budget: Option<std::time::Duration>) -> Result<InstallOutcome> {
    let output = match budget {
        Some(budget) => run_powershell_within(script, budget)?,
        None => run_powershell(script)?,
    };
    let combined = format!(
        "{}{}",
        String::from_utf8_lossy(&output.stdout),
        String::from_utf8_lossy(&output.stderr)
    );

    crate::logging::info(&format!(
        "Windows update install finished (exit {}): {}",
        output.status,
        combined.trim()
    ));

    if !output.status.success() {
        anyhow::bail!("the Windows Update install exited with {}: {}", output.status, combined.trim());
    }

    let reboot_required = combined.contains(REBOOT_REQUIRED_MARKER);
    if reboot_required {
        save_pending_after_restart(&combined);
    }
    Ok(InstallOutcome { reboot_required })
}

/// The updates an install put in that need a restart to finish, saved when it said a restart is required, until the first
/// check-in after a later boot says whether any rolled back (IP-1334). Kintsugi used to show only "InProgress 0x80242014" for an
/// ordinary update that rolled back at restart, while CBS named the failing advanced installer and its HRESULT (IP-1273 T1).
#[derive(Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
struct PendingAfterRestart {
    /// `UpdateID` of each update that restarts.
    #[serde(default)]
    ids: Vec<String>,
    /// Their KB numbers ("KB5135566").
    #[serde(default)]
    kbs: Vec<String>,
    /// The Windows build when they installed: a build that moved means a feature upgrade went in, not a rollback.
    #[serde(default)]
    build: u32,
    /// When the install finished, epoch seconds: a boot after it is "a later boot".
    #[serde(default)]
    at: u64,
}

/// How many times each KB has rolled back at restart, so the second says so. Dropped once the KB stops being offered.
#[derive(Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
struct RollbackCounts {
    #[serde(default)]
    kbs: std::collections::BTreeMap<String, u32>,
}

/// The updates in an install's output that restart: `installed update <id> restart=<n> kb=<KB1,KB2>` lines
/// ([`INSTALL_SCRIPT`]), where `n` is Windows' `RebootBehavior` (0 never, 1 always, 2 may). Never-restarting updates are left
/// out: a Defender definitions update keeps its id and is offered again each day, which would read as a rollback.
fn restarting_updates_in(output: &str) -> (Vec<String>, Vec<String>) {
    let (mut ids, mut kbs) = (Vec::new(), Vec::new());
    for line in output.lines() {
        let Some(rest) = line.trim().strip_prefix("installed update ") else { continue };
        let mut words = rest.split_whitespace();
        let (Some(id), Some(restart), kb) = (words.next(), words.next().and_then(|w| w.strip_prefix("restart=")), words.next()) else { continue };
        if !is_update_id(id) || restart == "0" || !restart.bytes().all(|b| b.is_ascii_digit()) {
            continue;
        }
        ids.push(id.to_string());
        for kb in kb.and_then(|w| w.strip_prefix("kb=")).unwrap_or("").split(',') {
            let digits = kb.strip_prefix("KB").unwrap_or("");
            if !digits.is_empty() && digits.bytes().all(|b| b.is_ascii_digit()) && !kbs.contains(&kb.to_string()) {
                kbs.push(kb.to_string());
            }
        }
    }
    (ids, kbs)
}

/// Saves `pending-after-restart.json` from an install's output that said a restart is required. Two installs before one restart
/// add to the same file. Nothing is saved when no update in the output restarts, or the build cannot be read; failing to save is
/// logged and never fails the install.
fn save_pending_after_restart(output: &str) {
    let (ids, kbs) = restarting_updates_in(output);
    if ids.is_empty() {
        return;
    }
    let Ok(build) = crate::repair_install::current_build() else { return };
    let path = crate::config::pending_after_restart_path();
    let mut pending: PendingAfterRestart = std::fs::read_to_string(&path).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default();
    for id in ids {
        if !pending.ids.contains(&id) {
            pending.ids.push(id);
        }
    }
    for kb in kbs {
        if !pending.kbs.contains(&kb) {
            pending.kbs.push(kb);
        }
    }
    pending.build = build;
    pending.at = crate::schedule::now_epoch();
    let written = serde_json::to_string(&pending).map_err(anyhow::Error::from).and_then(|text| std::fs::write(&path, text).map_err(Into::into));
    if let Err(err) = written {
        crate::logging::warn(&format!("could not save the updates that wait for a restart: {err:#}"));
    }
}

/// How much of the end of `CBS.log` (and of the newest `CbsPersist_*.log`) is read for a failing installer. CBS.log runs to
/// hundreds of megabytes on a PC that has serviced for months, and the failure is at its end.
const CBS_TAIL_BYTES: u64 = 4 << 20;

/// The last installer CBS reports failing, and the first HRESULT after it: the last `Failed execution of queue item
/// Installer: <name> (` in `log`, then the first `HRESULT_FROM_WIN32(<n>)` or `0x<8 hex digits>` after that. The HRESULT is
/// printed as CBS writes it (`HRESULT_FROM_WIN32(15010)`), or `0x800F0922` in upper case. None when nothing in `log` failed.
fn cbs_failure_in(log: &str) -> Option<(String, Option<String>)> {
    const MARK: &str = "Failed execution of queue item Installer: ";
    let after = &log[log.rfind(MARK)? + MARK.len()..];
    let name = after[..after.find(" (")?].trim();
    if name.is_empty() || name.contains('\n') {
        return None;
    }
    // This log line and the next only, cut on a character boundary (a log can hold anything): a later line's code is not this one's.
    let two_lines = after[name.len()..].splitn(3, '\n').take(2).collect::<Vec<_>>().join("\n");
    let rest = &truncate_to_char_boundary(&two_lines, 2_000);
    let win32 = rest.find("HRESULT_FROM_WIN32(").and_then(|at| {
        let digits: String = rest[at + "HRESULT_FROM_WIN32(".len()..].chars().take_while(char::is_ascii_digit).collect();
        (!digits.is_empty()).then(|| (at, format!("HRESULT_FROM_WIN32({digits})")))
    });
    let hex = rest.match_indices("0x").find_map(|(at, _)| {
        let digits = rest.get(at + 2..at + 10)?;
        digits.bytes().all(|b| b.is_ascii_hexdigit()).then(|| (at, format!("0x{}", digits.to_ascii_uppercase())))
    });
    let code = match (win32, hex) {
        (Some(a), Some(b)) => Some(if a.0 <= b.0 { a.1 } else { b.1 }),
        (a, b) => a.or(b).map(|(_, code)| code),
    };
    Some((name.to_string(), code))
}

/// What to file for the updates that rolled back at restart: "<KB> rolled back at restart: Windows' '<installer>' step failed
/// (<HRESULT>)." with the log's cause, or "<KB> rolled back at restart; the CBS log names no failing step." without. The second
/// rollback of one KB ends "It has rolled back twice."
fn rollback_text(kbs: &[String], cause: Option<(String, Option<String>)>, twice: bool) -> String {
    let which = if kbs.is_empty() { "an update".to_string() } else { kbs.join(", ") };
    let mut text = match cause {
        Some((installer, Some(code))) => format!("{which} rolled back at restart: Windows' '{installer}' step failed ({code})."),
        Some((installer, None)) => format!("{which} rolled back at restart: Windows' '{installer}' step failed."),
        None => format!("{which} rolled back at restart; the CBS log names no failing step."),
    };
    if twice {
        text.push_str(" It has rolled back twice.");
    }
    text
}

/// The last `max` bytes of a file as text (invalid UTF-8 replaced). A plain read, no PowerShell.
fn read_tail(path: &Path, max: u64) -> Option<String> {
    use std::io::{Read, Seek, SeekFrom};
    let mut file = std::fs::File::open(path).ok()?;
    let length = file.metadata().ok()?.len();
    file.seek(SeekFrom::Start(length.saturating_sub(max))).ok()?;
    let mut bytes = Vec::new();
    file.take(max).read_to_end(&mut bytes).ok()?;
    Some(String::from_utf8_lossy(&bytes).into_owned())
}

/// The newest `CbsPersist_*.log` in `logs` by modified time.
fn newest_cbs_persist(logs: &Path) -> Option<std::path::PathBuf> {
    std::fs::read_dir(logs)
        .ok()?
        .filter_map(|entry| entry.ok())
        .filter(|entry| {
            let name = entry.file_name().to_string_lossy().to_ascii_lowercase();
            name.starts_with("cbspersist_") && name.ends_with(".log")
        })
        .filter_map(|entry| Some((entry.metadata().ok()?.modified().ok()?, entry.path())))
        .max()
        .map(|(_, path)| path)
}

/// What CBS says failed: the newest `CbsPersist_*.log` and then the tail of `CBS.log` in `logs`, read as one text so the last
/// failure in it is the newest.
fn cbs_failure_on_disk(logs: &Path) -> Option<(String, Option<String>)> {
    let mut text = newest_cbs_persist(logs).and_then(|path| read_tail(&path, CBS_TAIL_BYTES)).unwrap_or_default();
    text.push('\n');
    text.push_str(&read_tail(&logs.join("CBS.log"), CBS_TAIL_BYTES).unwrap_or_default());
    cbs_failure_in(&text)
}

/// Run on the check-in's search (`Agent::check_in`, with its `offered` ids): the first one after a boot that follows an install
/// that asked for a restart says whether any of those updates rolled back (IP-1334). It did when the search offers one of their
/// ids again and the build has not moved. Returns the failure to file under [`OS_FAILURE_APPLICATION_NAME`], from CBS's own log;
/// the file is deleted once read, a boot or not. The next install retries the update as usual.
pub fn settle_pending_after_restart(offered: &[String]) -> Option<String> {
    let path = crate::config::pending_after_restart_path();
    let text = std::fs::read_to_string(&path).ok()?;
    let Ok(pending) = serde_json::from_str::<PendingAfterRestart>(&text) else {
        let _ = std::fs::remove_file(&path);
        return None;
    };
    if crate::repair_install::boot_epoch() <= pending.at {
        return None;
    }
    let _ = std::fs::remove_file(&path);
    let counts_path = crate::config::rolled_back_updates_path();
    let mut counts: RollbackCounts = std::fs::read_to_string(&counts_path).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default();
    let rolled_back = pending.ids.iter().any(|id| offered.contains(id)) && crate::repair_install::current_build().ok() == Some(pending.build);
    if !rolled_back {
        // They took: a KB that rolled back before and installed now starts from none.
        if counts.kbs.keys().any(|kb| pending.kbs.contains(kb)) {
            counts.kbs.retain(|kb, _| !pending.kbs.contains(kb));
            save_json(&counts_path, &counts);
        }
        return None;
    }
    for kb in &pending.kbs {
        *counts.kbs.entry(kb.clone()).or_insert(0) += 1;
    }
    let twice = pending.kbs.iter().any(|kb| counts.kbs.get(kb).copied().unwrap_or(0) >= 2);
    save_json(&counts_path, &counts);
    let text = rollback_text(&pending.kbs, cbs_failure_on_disk(&crate::config::windows_logs_dir().join("CBS")), twice);
    crate::logging::warn(&text);
    Some(text)
}

fn save_json<T: Serialize>(path: &Path, value: &T) {
    let written = serde_json::to_string(value).map_err(anyhow::Error::from).and_then(|text| std::fs::write(path, text).map_err(Into::into));
    if let Err(err) = written {
        crate::logging::warn(&format!("could not save {}: {err:#}", path.display()));
    }
}

/// Whether a failed install still left a restart to make: one update in the batch failed and another installed and asked
/// for a restart. The failure text carries the script's whole output, which has [`REBOOT_REQUIRED_MARKER`] in that case.
/// The failure is still reported as a failure; this only keeps the restart from being lost with it.
pub fn failure_needs_restart(error: &anyhow::Error) -> bool {
    format!("{error:#}").contains(REBOOT_REQUIRED_MARKER)
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct ReportOsPatchResultRequest<'a> {
    serial_number: &'a str,
    /// Mirrors `ReportOperatingSystemPatchedCommand.RestartRequired` / `RestartBecause`. A plain `false`
    /// is what clears a restart the server was told about before, so it is sent only when both registry
    /// keys were read and absent; unreadable is left out and the server changes nothing.
    #[serde(skip_serializing_if = "Option::is_none")]
    restart_required: Option<bool>,
    #[serde(skip_serializing_if = "Option::is_none")]
    restart_because: Option<&'a str>,
}

/// Tells the server this host's pending Windows updates were just successfully installed, so its
/// pending-update flag and target version clear immediately rather than waiting on this host's next
/// check-in to re-derive them from a fresh search. Best-effort, the same as
/// `upgrade::report_patch_result`: the update already succeeded locally by the time this is called,
/// so a failure here is only logged, never treated as undoing the install.
///
/// Also says whether the host now needs a restart (`restartRequired`), from the install's own answer and
/// the registry: until it restarts the updates are not all in effect, so "installed" must not be read as
/// "patched". The agent only reports it; nothing here restarts the host.
pub fn report_patched(client: &reqwest::blocking::Client, config: &Config, serial_number: &str, install_said_restart: bool) {
    let state = restart_state(install_said_restart);
    let request = ReportOsPatchResultRequest { serial_number, restart_required: state.required, restart_because: state.because.as_deref() };

    match client.post(config.os_patch_result_url()).json(&request).send() {
        Ok(response) if response.status().is_success() => {
            crate::logging::info("reported successful Windows update install to the server");
        }
        Ok(response) => {
            crate::logging::warn(&format!("server rejected OS patch-result report (HTTP {})", response.status()));
        }
        Err(err) => {
            crate::logging::warn(&format!("could not report the successful Windows update install to the server: {err:#}"));
        }
    }
}

/// The name a failed Windows update install is filed under on the admin UI's Failed Updates screen.
///
/// The same arrangement the macOS agent has: the application-failure route is already in nginx's
/// agent-certificate regex and already carries `[RequireAgentIdentity]`, and
/// `ReportPatchFailureCommandHandler` files a name that resolves to no upgrade path with a null
/// platform, which the screen shows as a failure it cannot offer an AI repair for — right for an
/// OS update, which has no script to repair. `ReportOperatingSystemPatchedCommandHandler` closes
/// the row when a success is reported, so the two have to agree on this string.
pub const OS_FAILURE_APPLICATION_NAME: &str = "Windows";

/// Starts a restart of this host in `delay_seconds`, with Windows' own on-screen countdown.
///
/// Run by the service only (`queue::RequestKind::Restart`), after an administrator's forced Windows
/// update has installed *and Windows said it needs a restart to finish*: an update that is waiting on
/// a restart is not finished, and "patched" with the old files still in use is the thing a forced run
/// exists to avoid. Not asked for after an update that does not need one — a Defender definitions
/// update is the common case, and restarting a computer for a signature file buys nothing. The delay is
/// chosen by the service, never by the request (`queue::restart_decision`): five minutes when everybody
/// logged on is at their desk, one when nobody is logged on at all — and no restart at all while anybody
/// is logged on but locked or disconnected. The restart cards' "Restart now" (`restart_watch::restart_now`) comes here too,
/// through `queue::restart_now_decision`: one minute when the person who clicked it is the only one signed in (IP-1180).
///
/// `shutdown.exe /r /t` rather than a restart API, so Windows itself shows the countdown and the
/// message to whoever is signed in, with nothing for this agent to draw. The command line is fixed
/// and the message has no parameters, so nothing a request carries can change what runs. Whoever is
/// at the machine can still run `shutdown /a` to abort it, as with any Windows restart notice; this
/// is a warning, not a lock.
pub fn restart(delay_seconds: u64, origin: Origin) -> Result<()> {
    let loop_path = crate::config::restart_loop_path();
    let mut loop_state = LoopState::load(&loop_path);
    if origin == Origin::Policy {
        // Before anything runs: a PC that has been restarted three times for the same pending update is not restarted a
        // fourth. An unreadable build never blocks (nothing to compare), and nothing counts without a restart pending.
        let build = crate::system_info::operating_system_build();
        let pending = build.is_some() && reboot_pending();
        if let Some(build) = build.as_deref().filter(|_| pending) {
            if let Err(message) = loop_state.count_restart(build, origin, true, crate::schedule::now_epoch() as i64, boot_epoch()) {
                loop_state.report_message.get_or_insert_with(|| {
                    format!(
                        "Kintsugi restarted this PC {LOOP_MAX_RESTARTS} times in 24 hours for the same pending update and it is still on {build}. Restart pending because: {}. Kintsugi has stopped restarting it until the build changes or somebody presses Patch now.",
                        restart_state(false).because.unwrap_or_else(|| "Windows asked for a restart".to_string())
                    )
                });
                loop_state.save(&loop_path);
                return Err(anyhow::Error::new(RestartHeld(message)));
            }
        }
    }
    // The last line, whatever the caller decided: `/t 0` closes every open application at once with
    // no chance to save, so nothing below the minimum reaches shutdown.exe.
    if !crate::queue::restart_delay_in_bounds(delay_seconds) {
        anyhow::bail!(
            "refusing a restart delay of {delay_seconds} second(s); it must be between {} and {}",
            crate::queue::MIN_RESTART_DELAY_SECONDS,
            crate::queue::MAX_RESTART_DELAY_SECONDS
        );
    }

    let system_root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let shutdown = std::path::Path::new(&system_root).join("System32").join("shutdown.exe");

    crate::logging::info(&format!("restarting this host in {delay_seconds} second(s)"));

    let output = Command::new(&shutdown)
        .args([
            "/r",
            "/t",
            &delay_seconds.to_string(),
            "/c",
            // Not "to finish installing updates": the restart policy also restarts a host for having been up too long.
            RESTART_MESSAGE,
        ])
        .output()
        .with_context(|| format!("could not run {}", shutdown.display()))?;

    if !output.status.success() {
        anyhow::bail!(
            "shutdown.exe exited with {}: {}{}",
            output.status,
            String::from_utf8_lossy(&output.stdout).trim(),
            String::from_utf8_lossy(&output.stderr).trim()
        );
    }

    RESTART_DUE_AT.store(crate::schedule::now_epoch() + delay_seconds, std::sync::atomic::Ordering::SeqCst);
    // Counted only once Windows took the order, so a `shutdown.exe` that failed is not a restart that changed nothing.
    if origin == Origin::Policy {
        loop_state.save(&loop_path);
    }
    Ok(())
}

/// The fixed text of every restart this agent orders, which is what the user sees in Windows' own notice.
const RESTART_MESSAGE: &str = "Kintsugi is restarting this computer. Please save your work.";

/// Orders a restart a second way, for a PC where [`restart`]'s `shutdown.exe /r` returned success and nothing happened
/// (the restart policy found no System event 1074 after the order: [`restart_logged_since`]). `Win32ShutdownTracker`
/// with a 60-second timeout, flags 6 (restart and force), the same reason code and the same fixed message. Run by
/// `restart_watch` only, once per order, after the policy's own countdown, so the 60 seconds are the only extra wait.
/// A fixed script from System32 by full path with no parameters from outside.
pub fn restart_fallback() -> Result<()> {
    let system_root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let powershell = std::path::Path::new(&system_root).join("System32").join("WindowsPowerShell").join("v1.0").join("powershell.exe");
    let script = format!(
        "Invoke-CimMethod -ClassName Win32_OperatingSystem -MethodName Win32ShutdownTracker -Arguments @{{ Timeout = [uint32]60; Comment = '{RESTART_MESSAGE}'; ReasonCode = [uint32]0x80020011; Flags = [int]6 }} | Out-Null"
    );
    let output = Command::new(&powershell)
        .args(["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", &script])
        .output()
        .with_context(|| format!("could not run {}", powershell.display()))?;
    if !output.status.success() {
        anyhow::bail!("the fallback restart exited with {}: {}", output.status, String::from_utf8_lossy(&output.stderr).trim());
    }
    RESTART_DUE_AT.store(crate::schedule::now_epoch() + 60, std::sync::atomic::Ordering::SeqCst);
    Ok(())
}

/// Whether Windows logged a System event 1074 (a restart or shutdown was started) at or after `epoch_secs`. `Ok(false)` is
/// the answer "no event": the restart that was ordered did not start. `wevtutil.exe` from System32 by full path with
/// fixed arguments; the timestamp is the only variable part and is formatted here from a number.
pub fn restart_logged_since(epoch_secs: i64) -> Result<bool> {
    let system_root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let wevtutil = std::path::Path::new(&system_root).join("System32").join("wevtutil.exe");
    let output = Command::new(&wevtutil)
        .args(["qe", "System", &event_1074_query(epoch_secs), "/c:1", "/rd:true", "/f:text"])
        .output()
        .with_context(|| format!("could not run {}", wevtutil.display()))?;
    if !output.status.success() {
        anyhow::bail!("wevtutil exited with {}: {}", output.status, String::from_utf8_lossy(&output.stderr).trim());
    }
    Ok(!String::from_utf8_lossy(&output.stdout).trim().is_empty())
}

/// The `/q:` argument of [`restart_logged_since`]: event 1074 at or after the UTC instant `epoch_secs`.
fn event_1074_query(epoch_secs: i64) -> String {
    format!("/q:*[System[(EventID=1074) and TimeCreated[@SystemTime>='{}']]]", utc_iso8601(epoch_secs))
}

/// Unix seconds as `YYYY-MM-DDTHH:MM:SS.000Z` (proleptic Gregorian, UTC), the form the event log's `@SystemTime` compares.
fn utc_iso8601(epoch_secs: i64) -> String {
    let days = epoch_secs.div_euclid(86_400);
    let secs = epoch_secs.rem_euclid(86_400);
    // Civil-from-days (Howard Hinnant's algorithm).
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z.rem_euclid(146_097);
    let yoe = (doe - doe / 1_460 + doe / 36_524 - doe / 146_096) / 365;
    let year = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = doy - (153 * mp + 2) / 5 + 1;
    let month = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = if month <= 2 { year + 1 } else { year };
    format!("{year:04}-{month:02}-{day:02}T{:02}:{:02}:{:02}.000Z", secs / 3_600, secs % 3_600 / 60, secs % 60)
}

/// Who asked for a restart. Only the restart policy's own restarts are counted by the loop guard and only they are ever
/// refused by it: a person's Restart now, or an administrator's, is never held back.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Origin {
    /// `restart_watch`'s quiet, forced and uptime restarts, and a forced run's restart (`queue::restart_decision`).
    Policy,
    /// Somebody asked: the cards' Restart now (`queue::restart_now_decision`), or a server patch run's own restart.
    Person,
}

/// A restart the loop guard refused: carried as the error's source so a caller can log it quietly.
#[derive(Debug)]
pub struct RestartHeld(pub String);

impl std::fmt::Display for RestartHeld {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.0)
    }
}

impl std::error::Error for RestartHeld {}

/// Restarts for one pending update that change nothing, before the policy stops: the third is allowed, the fourth refused.
pub const LOOP_MAX_RESTARTS: u32 = 3;
/// The window a count lasts for, from its first restart.
const LOOP_WINDOW_SECS: i64 = 24 * 60 * 60;

/// What `restart-loop.json` keeps: the build the policy has been restarting for, how many times, since when, and whether it
/// has stopped (and told the server).
#[derive(Debug, Clone, Default, PartialEq, Eq, serde::Serialize, serde::Deserialize)]
pub struct LoopState {
    pub build: String,
    pub count: u32,
    pub first_at: i64,
    pub held_since: Option<i64>,
    pub reported: bool,
    /// When the last counted order was made. The next order counts only if the PC has booted since: a repeat order on a PC
    /// that never restarted (somebody ran `shutdown /a`, or the restart did not happen) is not a restart that changed nothing.
    #[serde(default)]
    pub last_counted_at: i64,
    /// The text of the failure to file once ([`report_loop_hold`]); set when the hold starts.
    #[serde(default)]
    pub report_message: Option<String>,
}

impl LoopState {
    fn load(path: &Path) -> Self {
        std::fs::read_to_string(path).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default()
    }

    fn save(&self, path: &Path) {
        if let Err(err) = serde_json::to_string(self).map_err(anyhow::Error::from).and_then(|text| std::fs::write(path, text).map_err(Into::into)) {
            crate::logging::warn(&format!("could not save the restart loop guard's state: {err:#}"));
        }
    }

    /// The loop guard's rule, pure. Counts a restart ordered for `build` and says whether it may go ahead. Only a
    /// [`Origin::Policy`] restart with a restart pending counts or is refused. Same build and inside the 24 hours of
    /// `first_at`: one more; anything else starts again at 1. When the count is already [`LOOP_MAX_RESTARTS`] for this
    /// build inside the window the restart is refused (`Err`) and `held_since` is set. The caller saves the state only
    /// when the restart then really started, so a refused or failed order leaves the count as it was. **An order counts
    /// only when the PC has booted since the last counted one** (`booted_at` is when it last booted): the policy repeats an
    /// order every ten minutes on a PC that is still up, and those repeats are one restart that has not happened yet, not
    /// three that changed nothing. They are neither counted nor refused.
    pub fn count_restart(&mut self, build: &str, origin: Origin, pending: bool, now: i64, booted_at: i64) -> std::result::Result<(), String> {
        if origin != Origin::Policy || !pending {
            return Ok(());
        }
        let inside = self.build == build && now - self.first_at < LOOP_WINDOW_SECS && self.count > 0;
        if !inside {
            *self = LoopState { build: build.to_string(), count: 1, first_at: now, last_counted_at: now, ..LoopState::default() };
            return Ok(());
        }
        if booted_at <= self.last_counted_at {
            return Ok(());
        }
        if self.count >= LOOP_MAX_RESTARTS {
            self.held_since.get_or_insert(now);
            return Err(format!("held: restarted {LOOP_MAX_RESTARTS} times for the same pending update and Windows is still on {build}"));
        }
        self.count += 1;
        self.last_counted_at = now;
        Ok(())
    }

    /// The hold ends when the running build is not the one counted: the update went in, or something else changed it.
    /// Whether anything was cleared.
    pub fn clear_if_build_changed(&mut self, running_build: &str) -> bool {
        if self.build.is_empty() || self.build == running_build {
            return false;
        }
        *self = LoopState::default();
        true
    }
}

/// When this PC last booted (epoch seconds), from the tick count, which a restart resets.
fn boot_epoch() -> i64 {
    // SAFETY: GetTickCount64 takes no arguments and cannot fail.
    let uptime_secs = unsafe { windows_sys::Win32::System::SystemInformation::GetTickCount64() } / 1000;
    crate::schedule::now_epoch() as i64 - uptime_secs as i64
}

/// Clears the loop guard when the running build is not the one it counted. Called at service start and by each restart-watch
/// tick; a cheap read when the file is absent.
pub fn clear_loop_hold_if_build_changed() {
    let path = crate::config::restart_loop_path();
    if !path.exists() {
        return;
    }
    let Some(build) = crate::system_info::operating_system_build() else { return };
    let mut state = LoopState::load(&path);
    if state.clear_if_build_changed(&build) {
        crate::logging::info(&format!("restart policy: Windows is on {build} now, so the restart loop guard starts again"));
        state.save(&path);
    }
}

/// An administrator's Patch now for Windows (the forced run named `Windows`) lifts the hold, and the count with it.
pub fn clear_loop_hold() {
    let path = crate::config::restart_loop_path();
    if path.exists() {
        let _ = std::fs::remove_file(&path);
        crate::logging::info("an administrator's Patch now cleared the restart loop guard");
    }
}

/// Files the loop guard's hold on Failed Updates, once: a failed Windows update under [`OS_FAILURE_APPLICATION_NAME`]. Run
/// by the service at the check-in, where the identity is (the restart watch has none). Best effort.
pub fn report_loop_hold(client: &reqwest::blocking::Client, config: &Config, serial_number: &str) {
    let path = crate::config::restart_loop_path();
    let mut state = LoopState::load(&path);
    let (Some(_), false, Some(message)) = (state.held_since, state.reported, state.report_message.clone()) else { return };
    // Marked first: a report that is not accepted is not retried every hour for a PC that cannot be reached.
    state.reported = true;
    state.save(&path);
    crate::logging::warn(&message);
    report_failed_unchecked(client, config, serial_number, &anyhow::anyhow!(message));
}

/// Aborts a restart that is counting down (`shutdown /a`). A fixed command with no input, from System32 by full path.
pub fn abort_restart() -> Result<()> {
    let system_root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    let shutdown = std::path::Path::new(&system_root).join("System32").join("shutdown.exe");
    let output = Command::new(&shutdown).arg("/a").output().with_context(|| format!("could not run {}", shutdown.display()))?;
    if !output.status.success() {
        anyhow::bail!("shutdown /a exited with {}: {}", output.status, String::from_utf8_lossy(&output.stderr).trim());
    }
    RESTART_DUE_AT.store(0, std::sync::atomic::Ordering::SeqCst);
    Ok(())
}

/// Files a failed Windows update install on the Failed Updates screen, under
/// [`OS_FAILURE_APPLICATION_NAME`], with the install's captured output.
///
/// Before this existed the failure was logged on the host and nowhere else, so the Hosts screen
/// showed a machine that simply never updated, indistinguishable from one waiting for its next
/// patch cycle.
///
/// Called from the service only (`service::AgentService::install_os_updates`), which is the one
/// place `install` runs and the side holding the identity — the tray reaches it through `queue` and
/// reports nothing, so a failure is never recorded twice.
pub fn report_failed(
    client: &reqwest::blocking::Client,
    config: &Config,
    serial_number: &str,
    error: &anyhow::Error,
) {
    let installed_version = crate::system_info::operating_system().unwrap_or_else(|_| "unknown".to_string());

    crate::upgrade::report_failure(client, config, serial_number, OS_FAILURE_APPLICATION_NAME, &installed_version, None, error);
}

/// [`report_failed`] without its shutdown check, for a failure the caller has already judged real: `feature_update`'s
/// `record_failure` asks `shutting_down` once and decides, so asking again here would only open a window in which a
/// restart request landing between the two calls starts the wait but drops the report. It is also how the
/// [`crate::feature_update::SHUTDOWN_DROPS_BEFORE_REPORT`]th failure in a row under a restart request is filed at all.
pub fn report_failed_unchecked(client: &reqwest::blocking::Client, config: &Config, serial_number: &str, error: &anyhow::Error) {
    let installed_version = crate::system_info::operating_system().unwrap_or_else(|_| "unknown".to_string());

    crate::upgrade::send_failure_report(client, config, serial_number, OS_FAILURE_APPLICATION_NAME, &installed_version, None, error);
}

#[cfg(test)]
mod tests {
    #[test]
    fn a_restart_holds_installs_back_from_its_order_until_shortly_after_it_goes_off() {
        assert!(!restart_under_way_at(0, 1_000), "no restart ordered");
        assert!(restart_under_way_at(1_300, 1_000), "counting down");
        assert!(restart_under_way_at(1_300, 1_300 + RESTART_DUE_GRACE_SECS), "Windows is only just beginning");
        assert!(!restart_under_way_at(1_300, 1_301 + RESTART_DUE_GRACE_SECS), "long gone: this service outlived it");
    }

    /// The install that failed H5CD350KMVN's search on Patch Tuesday: started under a restart this service had ordered.
    /// It must refuse before running anything, and in words its callers recognise, so it is not filed as a failed update.
    #[test]
    fn no_install_starts_while_a_restart_is_counting_down() {
        let _guard = MARK_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        RESTART_DUE_AT.store(crate::schedule::now_epoch() + 300, std::sync::atomic::Ordering::SeqCst);

        let prompted = install().expect_err("an install under a restart's countdown");
        let silent = install_without_restart(&["7a3c0d6e-1f2b-4c5d-8e9f-0a1b2c3d4e5f"]).expect_err("the silent pass's too");
        RESTART_DUE_AT.store(0, std::sync::atomic::Ordering::SeqCst);

        assert!(is_restart_refusal(&prompted), "{prompted:#}");
        assert!(is_restart_refusal(&silent), "{silent:#}");
        assert!(!install_running(), "refused before the install was marked running");
        assert!(!is_restart_refusal(&anyhow::anyhow!("the Windows Update install exited with exit code: 1: A system shutdown is in progress.")));
    }

    /// The hourly silent pass (`install_without_restart`) is an install too: `repair_install::tick` asks `install_running`
    /// before it starts setup.exe, and without the mark it started one under this pass.
    #[test]
    fn the_silent_pass_install_is_marked_running_while_it_runs_and_not_after() {
        let _guard = MARK_TEST_LOCK.lock().unwrap_or_else(|e| e.into_inner());
        assert!(!install_running());

        let result = install_marked("script", std::time::Duration::from_secs(1), |script, budget| {
            assert_eq!(script, "script");
            assert_eq!(budget, Some(std::time::Duration::from_secs(1)));
            assert!(install_running(), "setup.exe could start now");
            Ok(InstallOutcome { reboot_required: false })
        });

        assert!(result.is_ok());
        assert!(!install_running());
        let failed = install_marked("script", std::time::Duration::from_secs(1), |_, _| anyhow::bail!("exit 1"));
        assert!(failed.is_err());
        assert!(!install_running(), "a failed install clears the mark too");
    }

    /// The deadline is enforced by killing the child, not by ceasing to wait for it. `ping -n` against
    /// localhost is a command every Windows has that runs for about a second per count.
    #[test]
    fn a_command_that_outlives_its_deadline_is_killed_and_reported_as_timed_out() {
        let started = std::time::Instant::now();
        let mut command = Command::new("ping");
        command.args(["-n", "60", "127.0.0.1"]);

        let result = run_within(command, std::time::Duration::from_millis(500));

        assert!(timed_out(&result.expect_err("it should time out")));
        assert!(started.elapsed() < std::time::Duration::from_secs(20), "it waited for the command to finish");
    }

    #[test]
    fn a_command_that_finishes_gives_its_output_and_exit_status() {
        let mut command = Command::new("cmd");
        command.args(["/C", "echo hello"]);

        let output = run_within(command, std::time::Duration::from_secs(30)).expect("cmd should run");

        assert!(output.status.success());
        assert!(String::from_utf8_lossy(&output.stdout).contains("hello"));
    }

    use super::*;

    const ID_A: &str = "7a3c0d6e-1f2b-4c5d-8e9f-0a1b2c3d4e5f";
    const ID_B: &str = "11111111-2222-3333-4444-555555555555";
    const ID_C: &str = "99999999-8888-7777-6666-555555555555";

    /// IP-1334: only updates that restart are kept (a Defender definitions update never does and is offered again every day).
    #[test]
    fn the_updates_that_restart_are_read_from_the_install_output() {
        let output = format!(
            "install result code 2, 0x00000000: 2026-12 Cumulative Update (KB5135566)\ninstalled update {ID_A} restart=2 kb=KB5135566\ninstall result code 2, 0x00000000: Defender definitions\ninstalled update {ID_B} restart=0 kb=KB2267602\ninstalled update {ID_C} restart=1 kb=\ninstalled update not-an-id restart=1 kb=KB1\ninstalled update {ID_A} restart=x kb=KB9\na reboot is required to finish\n"
        );
        let (ids, kbs) = restarting_updates_in(&output);
        assert_eq!(ids, vec![ID_A.to_string(), ID_C.to_string()]);
        assert_eq!(kbs, vec!["KB5135566".to_string()]);
        assert_eq!(restarting_updates_in("nothing to install"), (vec![], vec![]));
    }

    /// A short synthetic excerpt in CBS's wording, not a real PC's log.
    const CBS_EXCERPT: &str = "2026-12-20 10:00:01, Info CBS Exec: Processing complete\n\
2026-12-20 10:00:02, Error CBS Failed execution of queue item Installer: Earlier Installer ({00000000-0000-0000-0000-000000000000}) with HRESULT HRESULT_FROM_WIN32(1603). Failure will not be ignored.\n\
2026-12-20 10:05:11, Info CBS Exec: Processing started\n\
2026-12-20 10:05:12, Error CBS Failed execution of queue item Installer: CSI Advanced Installer ({11111111-2222-3333-4444-555555555555}) with HRESULT HRESULT_FROM_WIN32(15010). Failure will not be ignored: A requisite component failed. [HRESULT = 0x800F0922 - CBS_E_INSTALLERS_FAILED]\n\
2026-12-20 10:05:13, Info CBS Done\n";

    #[test]
    fn the_last_failing_installer_and_its_first_hresult_are_read_from_cbs() {
        assert_eq!(cbs_failure_in(CBS_EXCERPT), Some(("CSI Advanced Installer".to_string(), Some("HRESULT_FROM_WIN32(15010)".to_string()))));
        let hex = "Error CBS Failed execution of queue item Installer: Windows Servicing Installer (x) with HRESULT 0x800f0922. Failure will not be ignored";
        assert_eq!(cbs_failure_in(hex), Some(("Windows Servicing Installer".to_string(), Some("0x800F0922".to_string()))));
        let no_code = "Failed execution of queue item Installer: Plain Installer ({x}) and nothing else";
        assert_eq!(cbs_failure_in(no_code), Some(("Plain Installer".to_string(), None)));
        assert_eq!(cbs_failure_in("2026-12-20 Info CBS Exec: Processing complete"), None);
        assert_eq!(cbs_failure_in(""), None);
    }

    #[test]
    fn a_rollback_is_filed_with_the_step_that_failed_or_says_the_log_names_none() {
        let kbs = vec!["KB5135566".to_string()];
        let cause = cbs_failure_in(CBS_EXCERPT);
        assert_eq!(
            rollback_text(&kbs, cause.clone(), false),
            "KB5135566 rolled back at restart: Windows' 'CSI Advanced Installer' step failed (HRESULT_FROM_WIN32(15010))."
        );
        assert_eq!(
            rollback_text(&kbs, cause, true),
            "KB5135566 rolled back at restart: Windows' 'CSI Advanced Installer' step failed (HRESULT_FROM_WIN32(15010)). It has rolled back twice."
        );
        assert_eq!(rollback_text(&kbs, None, false), "KB5135566 rolled back at restart; the CBS log names no failing step.");
        assert_eq!(rollback_text(&kbs, None, true), "KB5135566 rolled back at restart; the CBS log names no failing step. It has rolled back twice.");
        assert_eq!(rollback_text(&[], None, false), "an update rolled back at restart; the CBS log names no failing step.");
    }

    #[test]
    fn the_search_lists_the_ids_it_offers() {
        let status = parse_search_output(&format!("COUNT=2\nRESULT=2\nTITLE=Cumulative (KB1)\nID={ID_A}\nID={ID_B}\nID=junk\nUPGRADE={ID_C} Windows 11\n"));
        assert_eq!(status.offered_ids, vec![ID_A.to_string(), ID_B.to_string()]);
        assert!(parse_search_output("COUNT=0\nRESULT=2\n").offered_ids.is_empty());
    }

    const DOWNLOAD_FAILED: &str = "the Windows Update install exited with exit code: 1: download result code 4, 0x80240034: Windows 11, version 26H2\ndownload failed 7a3c0d6e-1f2b-4c5d-8e9f-0a1b2c3d4e5f 0x80240034\nfailed 1 of 1 update(s)";
    const T0: u64 = 1_800_000_000;
    const THREE_DAYS: u64 = REPEATED_DOWNLOAD_WINDOW_SECS;

    #[test]
    fn download_failures_are_read_from_the_install_output() {
        assert_eq!(download_failures_in(DOWNLOAD_FAILED), vec![("0x80240034".to_string(), ID_A.to_string())]);
        let two = format!("download result code 4, 0x8024200D: Update A\ndownload failed {ID_B} 0x8024200D\nskipped feature upgrade: x\ndownload failed {ID_C} 0x80240034\ninstall result code 4, 0x80240034: Update C");
        assert_eq!(
            download_failures_in(&two),
            vec![("0x8024200d".to_string(), ID_B.to_string()), ("0x80240034".to_string(), ID_C.to_string())],
            "the old title lines and install lines are not read"
        );
        assert!(download_failures_in(&format!("download failed {ID_A} 0x8024\ndownload failed not-an-id 0x80240034\ndownload failed")).is_empty());
    }

    /// IP-1334: the first 0x80240034 clears nothing; the second for the same update within three days does; after three days it is a first.
    #[test]
    fn a_second_0x80240034_for_one_update_within_three_days_clears_the_cache() {
        let failure = vec![("0x80240034".to_string(), "Windows 11, version 26H2".to_string())];
        let mut known = DownloadFailures::default();
        assert!(!known.note(&failure, T0), "the first is retried the ordinary way");
        assert!(known.note(&failure, T0 + 3600), "the second within three days clears and retries");
        assert!(!known.note(&failure, T0 + 7200), "once only: it still fails after the clear, and the cache is not cleared every hour");
        assert!(!known.updates["Windows 11, version 26H2"].code.is_empty());

        let mut late = DownloadFailures::default();
        assert!(!late.note(&failure, T0));
        assert!(!late.note(&failure, T0 + THREE_DAYS), "after three days it is a first again");
        assert!(late.note(&failure, T0 + THREE_DAYS + 60));
    }

    #[test]
    fn the_repeat_must_be_the_same_update_and_the_same_code() {
        let mut known = DownloadFailures::default();
        assert!(!known.note(&[("0x80240034".into(), "Update A".into())], T0));
        assert!(!known.note(&[("0x80240034".into(), "Update B".into())], T0 + 60), "another update's first");
        assert!(!known.note(&[("0x8024200d".into(), "Update A".into())], T0 + 120), "a different code is no repeat of 0x80240034");
        assert!(!known.note(&[("0x8024200d".into(), "Update A".into())], T0 + 180), "and only 0x80240034 clears on a repeat");
        assert!(known.note(&[("0x80240034".into(), "Update B".into())], T0 + 240));
        let text = serde_json::to_string(&known).unwrap();
        assert_eq!(serde_json::from_str::<DownloadFailures>(&text).unwrap(), known);
    }


    #[test]
    fn the_install_script_prints_the_line_install_reads_back() {
        assert!(INSTALL_SCRIPT.contains(REBOOT_REQUIRED_MARKER), "or a restart that Windows asked for would never be seen");
    }

    /// A misspelt `$onlyIds` would read as `$null` — install everything, restarts included — so the
    /// name set and the name read are pinned together. `$null -ne` first, because with an array on
    /// the left PowerShell's `-ne` filters the array instead of comparing it.
    #[test]
    fn the_install_script_sets_the_filter_it_reads() {
        assert!(install_script(None).starts_with("$onlyIds = $null\n"));
        let id = "0b6d3f9a-4c1e-4e2b-9a57-2f0c8d1e6b3a";
        assert!(install_script(Some(&[id, id])).starts_with(&format!("$onlyIds = @('{id}','{id}')\n")));
        assert!(INSTALL_SCRIPT.contains("$null -ne $onlyIds -and ($onlyIds -notcontains $update.Identity.UpdateID -or $update.InstallationBehavior.RebootBehavior -ne 0)"));
        assert!(install_script(Some(&[id])).contains("\n$driverIds = $null\n"), "an ordinary install never searches drivers");
    }

    /// Priority KBs only reorder the batch: they are sorted first and never select an update.
    #[test]
    fn the_install_orders_priority_kbs_first_and_never_selects_by_them() {
        let kbs = vec!["KB5132061".to_string()];
        let script = install_script_with_priority(None, None, &kbs);
        assert!(script.contains("\n$priorityKbs = @('KB5132061')\n"));
        assert!(script.contains("Sort-Object { -not (Test-PriorityKb $_) }, { -not (Test-SecurityCategory $_) }"));
        // The sort comes before the filters, and the filters (not the priority list) decide what is added.
        assert!(script.find("$ordered = ").unwrap() < script.find("$toInstall.Add($update)").unwrap());
        assert!(script.contains("foreach ($update in $ordered)"));
        assert_eq!(script.matches("$priorityKbs").count(), 2, "only the assignment and the sort helper read it");
        assert!(install_script_with_priority(None, None, &[]).contains("\n$priorityKbs = @()\n"));
        let evil = vec!["KB1'; Remove-Item C:\\ #".to_string()];
        assert!(!install_script_with_priority(None, None, &evil).contains("Remove-Item"));
    }

    /// The device-update install searches drivers and takes only the ids it was given, which are the ones
    /// the same search offered a minute before: whatever their class, but never anything else.
    #[test]
    fn the_device_update_install_takes_only_the_listed_drivers() {
        let id = "0b6d3f9a-4c1e-4e2b-9a57-2f0c8d1e6b3a";
        let script = driver_install_script(&[id]);

        assert!(script.starts_with(&format!("$onlyIds = $null\n$driverIds = @('{id}')\n")));
        assert!(INSTALL_SCRIPT.contains("if ($null -ne $driverIds) { $criteria = \"IsInstalled=0 and Type='Driver' and IsHidden=0\" }"));
        assert!(INSTALL_SCRIPT.contains("$null -ne $driverIds -and $driverIds -notcontains $update.Identity.UpdateID"));
        let filter = INSTALL_SCRIPT.find("$driverIds -notcontains").unwrap();
        let add = INSTALL_SCRIPT.find("$toInstall.Add($update)").unwrap();
        assert!(filter < add);
        assert!(!script.contains("Restart-Computer") && !script.contains("shutdown"), "a device-update install never restarts");
        assert!(install_device_updates(&["x');Remove-Item C:\\"]).is_err());
        assert!(install_device_updates(&[]).is_err());
    }

    /// The ids end up quoted inside a script that runs as SYSTEM, so only GUID-shaped ones and
    /// numeric revisions survive the parse, and the install refuses anything else.
    #[test]
    fn parse_search_output_keeps_only_well_formed_no_restart_ids() {
        let stdout = "COUNT=3\nTITLE=Cumulative Update\nTITLE=Security Intelligence Update\nNORESTART=0b6d3f9a-4c1e-4e2b-9a57-2f0c8d1e6b3a 212\nNORESTART=x');Remove-Item C:\\ 1\nNORESTART=0b6d3f9a-4c1e-4e2b-9a57-2f0c8d1e6b3a 2x\n";

        let status = parse_search_output(stdout);

        assert_eq!(status.no_restart, vec![("0b6d3f9a-4c1e-4e2b-9a57-2f0c8d1e6b3a".to_string(), "212".to_string())]);
        assert!(install_without_restart(&["x');Remove-Item C:\\"]).is_err());
    }

    /// Only an update Windows says never restarts is left out of a scheduled cycle's question.
    #[test]
    fn may_restart_is_false_only_when_every_pending_update_never_restarts() {
        let id = "0b6d3f9a-4c1e-4e2b-9a57-2f0c8d1e6b3a";
        let only_definitions = format!("COUNT=1\nRESULT=2\nTITLE=Security Intelligence Update\nNORESTART={id} 212\n");
        let with_cumulative = format!("COUNT=2\nRESULT=2\nTITLE=Cumulative Update\nTITLE=Security Intelligence Update\nNORESTART={id} 212\n");
        let malformed = "COUNT=1\nRESULT=2\nTITLE=Security Intelligence Update\nNORESTART=not-an-id 1\n";

        assert!(!parse_search_output(&only_definitions).may_restart());
        assert!(parse_search_output(&with_cumulative).may_restart());
        assert!(parse_search_output(malformed).may_restart(), "an id the parse refused counts as one that may restart");
        assert!(!parse_search_output("COUNT=0\nRESULT=2\n").may_restart(), "nothing pending is nothing to ask about");
    }

    /// The feature upgrades the search lists, for `feature_update`: never counted as available, read whether or not
    /// anything else is waiting, and an id that is not a GUID is dropped like the NORESTART ones.
    #[test]
    fn the_offered_feature_upgrades_are_read_apart_from_the_updates() {
        let id = "11111111-2222-3333-4444-555555555555";
        let only_upgrade = format!("UPGRADE={id} Windows 11, version 26H2\nCOUNT=0\nRESULT=2\n");
        let status = parse_search_output(&only_upgrade);
        assert!(!status.available);
        assert_eq!(status.upgrades, vec![(id.to_string(), "Windows 11, version 26H2".to_string())]);

        let with_update = format!("UPGRADE={id} Windows 11, version 26H2\nUPGRADE=not-a-guid Windows 11\nCOUNT=1\nRESULT=2\nTITLE=2026-11 Security Update (KB5132061)\n");
        let status = parse_search_output(&with_update);
        assert!(status.available);
        assert_eq!(status.upgrades.len(), 1);
    }

    #[test]
    fn the_feature_upgrade_script_takes_that_one_upgrade_and_every_other_install_skips_upgrades() {
        let id = "11111111-2222-3333-4444-555555555555";
        let script = feature_upgrade_script(id);
        assert!(script.starts_with(&format!("$onlyIds = $null\n$driverIds = $null\n$upgradeId = '{id}'\n")), "{}", &script[..120]);
        assert!(install_script(None).contains("\n$upgradeId = $null\n"));
        assert!(driver_install_script(&[id]).contains("\n$upgradeId = $null\n"));
        // Taken only if it is still an upgrade: an update id from any other category is left out.
        assert!(script.contains("if ($null -ne $upgradeId -and -not $isUpgrade) { continue }"));
        assert!(SEARCH_SCRIPT.contains("UPGRADE="));
    }

    #[test]
    fn a_failed_install_reports_each_updates_error_code_and_not_the_script() {
        assert!(INSTALL_SCRIPT.contains("GetUpdateResult") && INSTALL_SCRIPT.contains("HResult"), "or the report names no cause");
        assert!(!INSTALL_SCRIPT.contains("Write-Error"), "it prints the whole script into the report");
    }

    /// The install always asks Windows Update to download each update, never skipping on "already
    /// downloaded": `Download()` returns at once for one on disk and fetches it again if Windows cleared
    /// its cache, so a pre-download (see `update_download`) can never leave the install without files.
    #[test]
    fn the_install_downloads_each_update_so_a_cleared_cache_is_refetched() {
        assert!(INSTALL_SCRIPT.contains("$downloader.Download()"));
        assert!(!INSTALL_SCRIPT.contains("IsDownloaded"), "skipping on IsDownloaded would trust a cache Windows may have cleared");
    }

    /// A feature upgrade pending beside a security update must not be installed by this run: the
    /// category test sits before the update joins `$toInstall`, and the id is the one Microsoft gives
    /// the "Upgrades" category. The PowerShell itself needs a real device (see the PR's test notes).
    #[test]
    fn a_feature_upgrade_is_left_out_before_it_can_join_the_install() {
        let script = install_script(None);
        assert!(script.contains("$upgradesCategoryId = '3689bdc8-b205-4af4-8d4a-a63924c5e9d5'\n"));
        let skip = script.find("if ($isUpgrade -and $null -eq $upgradeId)").expect("the upgrade test");
        assert!(script.contains("$upgradeId = $null\n"), "the ordinary install names no upgrade, so it skips every one");
        let add = script.find("$toInstall.Add($update)").expect("the add");
        assert!(skip < add, "an upgrade would be added before it is skipped");
        assert!(script.contains("-eq $upgradesCategoryId"), "matched on the id, not the localised name");
    }

    /// A feature upgrade alone must not read as an available update: the search leaves it out by the same category id.
    #[test]
    fn the_search_leaves_out_a_feature_upgrade_by_category_id() {
        let script = search_script();
        assert!(script.starts_with("$upgradesCategoryId = '3689bdc8-b205-4af4-8d4a-a63924c5e9d5'\n"));
        let skip = script.find("-eq $upgradesCategoryId").expect("the category test");
        let count = script.find("COUNT=").expect("the count");
        assert!(skip < count, "the count would include the upgrade");
        assert!(script.contains("NORESTART="), "the no-restart list is still written");
    }

    /// One update failed and another installed and wants a restart: the failure is reported, and the restart is not lost.
    #[test]
    fn a_failure_that_also_needs_a_restart_says_so() {
        let both = anyhow::anyhow!("the Windows Update install exited with exit code: 1: install result code 2, 0x00000000: A\r\ninstall result code 4, 0x80070005: B\r\na reboot is required to finish\r\nfailed 1 of 2 update(s)");
        let only_failed = anyhow::anyhow!("the Windows Update install exited with exit code: 1: install result code 4, 0x80070005: B\r\nfailed 1 of 1 update(s)");
        assert!(failure_needs_restart(&both));
        assert!(!failure_needs_restart(&only_failed));
    }

    /// One failed download used to `exit 1` before anything installed, which is how a failed 26H2
    /// download left the November security update uninstalled.
    #[test]
    fn a_failed_download_leaves_the_other_updates_to_install() {
        let script = install_script(None);
        let download = script.find("$downloader.Download()").expect("the download");
        let install = script.find("$installer.Install()").expect("the install");
        assert!(download < install);
        assert!(!script[download..install].contains("exit 1"), "a failed download must not end the run");
        assert!(script.contains("$installer.Updates = $ready"), "only what downloaded is installed");
        assert!(script.contains("catch {"), "a download that throws is reported, not fatal");
    }

    /// The run fails only at the end, once every update was tried, and each update's result is one
    /// line with its HRESULT for the report. A host with nothing pending exits 0 and reports nothing.
    #[test]
    fn the_run_fails_once_after_every_update_was_tried() {
        let script = install_script(None);
        assert_eq!(script.matches("exit 1").count(), 1);
        assert!(script.ends_with("if ($failed -gt 0) { exit 1 }\nexit 0\n"));
        assert!(script.contains("-f $phase, $r.ResultCode, $r.HResult"));
        assert!(script.contains("Write-Output 'nothing to install'\n    exit 0"));
    }

    /// What a batch of three with one failure prints must still name its cause, since that text is what the server's Failed
    /// Updates screen shows. The ladder takes it (a damaged-store code), so `repair_for` has nothing to say about it.
    #[test]
    fn the_failed_update_in_a_mixed_batch_is_named_with_its_hresult() {
        let output = "skipped feature upgrade: Windows 11, version 26H2\r\n\
            install result code 2, 0x00000000: 2026-11 Security Update (KB5132061)\r\n\
            install result code 4, 0x800F081F: 2026-11 .NET Update (KB5130001)\r\n\
            install result code 2, 0x00000000: Security Intelligence Update (KB2267602)\r\n\
            failed 1 of 3 update(s)";
        assert_eq!(crate::update_repair::store_failure(output).unwrap().hresult, "0x800F081F");
        assert_eq!(repair_for(output), None);
        assert!(output.contains("0x800F081F: 2026-11 .NET Update (KB5130001)"));
    }

    /// The two production failures this repair was written for, as the service reports them.
    #[test]
    fn a_damaged_store_goes_to_the_ladder_and_a_dead_service_is_repaired_by_restarting_it() {
        let failure = |code: &str| {
            format!("the Windows Update install exited with exit code: 1: install result code 4, {code}: 2026-11 Security Update (KB5132061)\r\ninstalled 1 update(s), result code 4\r\ninstall failed with result code 4")
        };

        assert_eq!(repair_for(&failure("0x800706BE")), Some(&RESTART_SERVICES));
        // `install_and_repair` asks the ladder first, so these never reach `repair_for`: every damaged-store code is the
        // ladder's, and none is also a repair here (the RESTORE_HEALTH arm that once was could not be reached).
        for code in DAMAGED_STORE_CODES {
            assert!(crate::update_repair::store_failure(&failure(&code.to_ascii_uppercase())).is_some(), "{code}");
            assert_eq!(repair_for(&failure(&code.to_ascii_uppercase())), None, "{code}");
        }
        for code in SERVICE_DIED_CODES {
            assert_eq!(repair_for(&failure(&code.to_ascii_uppercase())), Some(&RESTART_SERVICES), "{code}");
        }
        // A damaged store beside a dead service: the ladder takes it before `repair_for` is asked.
        assert!(crate::update_repair::store_failure(&format!("{}\n{}", failure("0x800706BE"), failure("0x80073712"))).is_some());
    }

    /// A fleet PC's failure on 29 Nov 2026, as the service reported it.
    #[test]
    fn a_download_that_lost_its_cached_file_clears_the_download_cache() {
        let failure = "the Windows Update install exited with exit code: 1: download result code 4, 0x80070002: Update for Windows Security platform - KB5007651 (Version 10.0.29680.1000) - Current Channel (Broad)\r\ndownload failed with result code 4";

        assert_eq!(repair_for(failure), Some(&CLEAR_DOWNLOAD_CACHE));
        for code in DOWNLOAD_CACHE_CODES {
            assert_eq!(repair_for(&format!("download result code 4, {}: Update", code.to_ascii_uppercase())), Some(&CLEAR_DOWNLOAD_CACHE), "{code}");
        }
        assert!(crate::update_repair::store_failure(&format!("{failure}\ninstall result code 4, 0x800F081F: B")).is_some(), "the ladder takes it first");
        assert_eq!(repair_for(&format!("{failure}\ninstall result code 4, 0x800706BE: B")), Some(&RESTART_SERVICES));
    }

    #[test]
    fn an_install_that_ran_out_of_room_is_told_apart() {
        assert!(out_of_space("install result code 4, 0x80070070: Cumulative Update"));
        assert!(out_of_space("There is NOT ENOUGH SPACE on the disk."));
        assert!(out_of_space("it needs 25 GB free on the system drive and there are 8 GB"));
        assert!(!out_of_space("install result code 4, 0x800f0922: Cumulative Update"));
    }

    #[test]
    fn a_failure_no_repair_fixes_is_left_alone() {
        assert_eq!(repair_for("install result code 4, 0x80070070: Cumulative Update"), None, "disk space");
        assert_eq!(repair_for("install result code 4, 0x80070BC9: Cumulative Update"), None, "wants a restart");
        assert_eq!(repair_for("install result code 2, 0x00000000: Cumulative Update"), None);
        assert_eq!(repair_for("failed to run powershell"), None);
    }

    /// Resetting SoftwareDistribution or catroot2, or editing the registry, is what the usual
    /// "reset Windows Update" scripts do and what this agent never does unattended. The one exception,
    /// [`CLEAR_DOWNLOAD_CACHE`], is held to its own folder below.
    #[test]
    fn a_repair_only_runs_dism_or_restarts_services() {
        for repair in [&RESTORE_HEALTH, &RESTART_SERVICES] {
            let script = repair.script.to_ascii_lowercase();
            for forbidden in ["softwaredistribution", "catroot", "remove-item", "rename-item", "hklm", "registry", "reg.exe", "-itemproperty"] {
                assert!(!script.contains(forbidden), "{} mentions {forbidden}", repair.attempt);
            }
        }
        assert!(RESTORE_HEALTH.script.contains("'/Online', '/Cleanup-Image', '/RestoreHealth'"));

        let clear = CLEAR_DOWNLOAD_CACHE.script.to_ascii_lowercase();
        for forbidden in ["catroot", "datastore", "hklm", "registry", "reg.exe", "-itemproperty", "stop-service", "remove-item"] {
            assert!(!clear.contains(forbidden), "the download cache repair mentions {forbidden}");
        }
        // The only path is the download folder: everything else is that folder's own renamed copy.
        assert_eq!(clear.matches("softwaredistribution").count(), 1, "one path, and it is the download folder");
        assert!(clear.contains(r"join-path $env:systemroot 'softwaredistribution\download'"));
        assert!(clear.contains("test-path -literalpath $download"));
        assert_eq!(clear.matches("rename-item").count(), 2, "the rename, and the rename back");
        assert!(clear.contains("rename-item -literalpath $download -newname 'download.kintsugi-old'"));
        assert!(!RESTORE_HEALTH.script.contains("-NoNewWindow") && !RESTORE_HEALTH.script.contains("-Redirect"), "DISM would hold the output pipe past the deadline");
    }

    /// IP-1210: the clear used to `Stop-Service` (which waits for ever on a busy service) and delete the folder's contents,
    /// so on a busy PC it ran out its budget and a kill could leave Windows Update stopped. The script text is what pins the
    /// replacement: ask to stop and poll, rename instead of delete, start in `finally`, delete the renamed folder last.
    #[test]
    fn the_download_cache_clear_polls_renames_and_always_starts_the_services_again() {
        let script = CLEAR_DOWNLOAD_CACHE.script;
        assert!(script.contains(".Stop()") && !script.contains("Stop-Service"), "a request to stop, never a wait for it");
        assert!(script.contains("$waited -lt 120") && script.contains("Start-Sleep -Seconds 2"), "polled every 2 s for up to 120 s");
        assert!(script.contains("Windows Update was busy and did not stop within 2 minutes"));
        let busy = script.find("did not stop within 2 minutes").unwrap();
        let rename = script.find("Rename-Item").unwrap();
        assert!(busy < rename, "busy services skip the rename");
        let finally = script.find("} finally {").unwrap();
        let start = script.find("Start-Service -Name bits, wuauserv").unwrap();
        assert!(rename < finally && finally < start, "started in finally, after the rename");
        // The renamed folder is deleted after the services are back, and an older one first.
        let last_delete = script.rfind("cmd /c rd /s /q").unwrap();
        assert!(start < last_delete);
        assert!(script.matches("cmd /c rd /s /q").count() == 2);
        assert!(script.contains("exit 1") && script.trim_end().ends_with("exit 0"));
        assert!(!script.to_ascii_lowercase().contains("remove-item"), "no recursive delete of Download");
    }

    /// Roman's review of IP-1210: if the rename works but the new `Download` cannot be created, the old folder goes back and the
    /// failure says so (it reaches the log through `run_repair`).
    #[test]
    fn a_download_cache_clear_that_cannot_make_the_new_folder_puts_the_old_one_back() {
        let script = CLEAR_DOWNLOAD_CACHE.script;
        let rename = script.find("Rename-Item -LiteralPath $download -NewName 'Download.kintsugi-old'").unwrap();
        let create = script.find("New-Item -ItemType Directory -Path $download").unwrap();
        let back = script.find("Rename-Item -LiteralPath $old -NewName 'Download' -ErrorAction Stop").unwrap();
        assert!(rename < create && create < back, "the put-back follows a failed create");
        assert!(script.contains("could not create a new Download folder") && script.contains("the old Download folder was put back"));
        let finally = script.find("} finally {").unwrap();
        assert!(back < finally, "inside the try, before the services start again");
        assert!(script.contains("exit 1"), "reported as a failure");
    }

    /// Roman's review of IP-1210: DISM /RestoreHealth must not run beside the clean-up's DISM, which is left running on purpose.
    #[test]
    fn restore_health_waits_for_a_running_dism_and_says_when_it_is_still_busy() {
        let script = RESTORE_HEALTH.script;
        let check = script.find("Get-Process -Name Dism").unwrap();
        let run = script.find("Start-Process").unwrap();
        assert!(check < run, "looked for before DISM is started");
        assert!(script.contains("$waited -lt 1200"), "bounded at 20 minutes");
        assert!(script.contains("DISM_BUSY"), "the marker `update_repair::DISM_BUSY` reads");
        let busy = script.find("DISM_BUSY").unwrap();
        assert!(busy < run && script[busy..run].contains("exit 1"), "a busy DISM ends the script before DISM is started");
        assert!(RESTORE_HEALTH.budget.as_secs() >= 45 * 60, "the budget is unchanged");
    }

    #[test]
    fn a_killed_download_cache_clear_starts_the_services_and_a_failed_one_does_not_need_to() {
        assert!(START_UPDATE_SERVICES.contains("Start-Service") && START_UPDATE_SERVICES.contains("bits, wuauserv"));
        assert!(SERVICES_START_BUDGET <= std::time::Duration::from_secs(60));
        assert!(timed_out(&anyhow::Error::from(std::io::Error::new(std::io::ErrorKind::TimedOut, "powershell did not finish in time"))));
    }

    /// `ReportOperatingSystemPatchedCommandHandler.WindowsFailureApplicationName` closes the rows
    /// filed under this name when a success is reported, and nothing checks the two agree.
    #[test]
    fn a_failed_install_is_filed_under_the_name_the_server_closes_on_success() {
        assert_eq!(OS_FAILURE_APPLICATION_NAME, "Windows");
    }

    /// Which reason the server is shown: the install's own answer first (the registry keys may not be written
    /// yet), then Windows Update's key, then servicing's; none at all is `None`, which is what sends `false`.
    #[test]
    fn the_restart_state_names_the_first_thing_that_needs_one_and_is_false_only_when_both_keys_read_absent() {
        let state = |said, servicing, update| restart_state_from(said, servicing, update);
        let yes = |why: &str| RestartState { required: Some(true), because: Some(why.to_string()) };
        let no = RestartState { required: Some(false), because: None };
        let unknown = RestartState { required: None, because: None };
        let (t, f, u) = (Some(true), Some(false), None);

        assert_eq!(state(false, f, f), no);
        assert_eq!(state(true, f, f), yes("Windows updates were installed"));
        assert_eq!(state(true, t, t), yes("Windows updates were installed"));
        assert_eq!(state(false, f, t), yes("Windows Update is waiting for a restart"));
        assert_eq!(state(false, t, f), yes("Windows servicing is waiting for a restart"));
        assert_eq!(state(false, t, t), yes("Windows Update is waiting for a restart"));
        // A key that cannot be read is not "no restart": nothing is said, so the server keeps what it knew.
        assert_eq!(state(false, u, u), unknown);
        assert_eq!(state(false, f, u), unknown);
        assert_eq!(state(false, u, f), unknown);
        // A yes stands even when the other key could not be read.
        assert_eq!(state(false, u, t), yes("Windows Update is waiting for a restart"));
        assert_eq!(state(true, u, u), yes("Windows updates were installed"));
    }

    /// The JSON `ReportOperatingSystemPatchedCommand` reads: camelCase. `restartRequired: false` is what clears a
    /// restart reported earlier, so it is present for a known answer and left out for an unknown one.
    #[test]
    fn the_patched_report_carries_the_restart_state_in_the_servers_field_names() {
        let needed = serde_json::to_value(ReportOsPatchResultRequest { serial_number: "S1", restart_required: Some(true), restart_because: Some("why") }).unwrap();
        assert_eq!(needed, serde_json::json!({ "serialNumber": "S1", "restartRequired": true, "restartBecause": "why" }));

        let done = serde_json::to_value(ReportOsPatchResultRequest { serial_number: "S1", restart_required: Some(false), restart_because: None }).unwrap();
        assert_eq!(done, serde_json::json!({ "serialNumber": "S1", "restartRequired": false }));

        let unknown = serde_json::to_value(ReportOsPatchResultRequest { serial_number: "S1", restart_required: None, restart_because: None }).unwrap();
        assert_eq!(unknown, serde_json::json!({ "serialNumber": "S1" }));
    }

    #[test]
    fn the_search_script_prints_the_result_code_the_parser_reads() {
        assert!(SEARCH_SCRIPT.contains(r#"Write-Output ("RESULT=" + [int]$result.ResultCode)"#));
    }

    #[test]
    fn a_search_that_found_nothing_still_reports_its_result_and_count() {
        let scan = parse_search_output("RESULT=2\nCOUNT=0\n").scan;

        assert_eq!(scan, Some(crate::update_diagnostics::Scan { result_code: 2, updates_found: 0 }));
    }

    #[test]
    fn a_search_that_found_updates_reports_how_many() {
        let scan = parse_search_output("RESULT=2\nCOUNT=2\nTITLE=a\nTITLE=b\n").scan;

        assert_eq!(scan.map(|s| s.updates_found), Some(2));
    }

    /// An agent output with no `RESULT=` or no `COUNT=` is not a scan: a made-up "found 0" would read as a mismatch.
    #[test]
    fn output_without_a_result_or_a_count_is_not_a_scan() {
        assert_eq!(parse_search_output("COUNT=0\n").scan, None);
        assert_eq!(parse_search_output("RESULT=2\n").scan, None);
    }

    #[test]
    fn parse_search_output_no_updates_available() {
        let status = parse_search_output("COUNT=0\nRESULT=2\n");

        assert_eq!(
            status,
            OsUpdateStatus {
                result_code: Some(2),
                updates_found: Some(0),
                scan: Some(crate::update_diagnostics::Scan { result_code: 2, updates_found: 0 }),
                ..OsUpdateStatus::default()
            }
        );
        assert!(!status.available);
    }

    #[test]
    fn parse_search_output_reports_the_result_code_and_count_with_updates() {
        let status = parse_search_output("COUNT=2\nRESULT=2\nTITLE=Cumulative Update\n");

        assert_eq!((status.result_code, status.updates_found), (Some(2), Some(2)));
    }

    #[test]
    fn parse_search_output_one_update_reports_its_title() {
        let stdout = "COUNT=1\nTITLE=2026-08 Cumulative Update (KB5012345)\n";

        let status = parse_search_output(stdout);

        assert!(status.available);
        assert_eq!(status.latest_version.as_deref(), Some("2026-08 Cumulative Update (KB5012345)"));
    }

    #[test]
    fn parse_search_output_several_updates_names_the_first_and_counts_the_rest() {
        let stdout = "COUNT=3\nTITLE=Cumulative Update\nTITLE=Defender definitions\nTITLE=.NET rollup\n";

        let status = parse_search_output(stdout);

        assert_eq!(status.latest_version.as_deref(), Some("Cumulative Update (+2 more)"));
    }

    /// The two PCs that stopped installing Windows in December 2026 showed only the Malicious Software Removal Tool as their
    /// waiting update: its title filled the column and the count of the others was cut off with it (IP-1182).
    #[test]
    fn a_long_first_title_is_shortened_and_the_count_of_the_rest_is_kept() {
        let msrt = "Windows Malicious Software Removal Tool x64 - v5.148 (KB890830)";
        let stdout = format!("COUNT=3\nTITLE={msrt}\nTITLE=Cumulative Update\nTITLE=Defender definitions\n");

        let reported = parse_search_output(&stdout).latest_version.expect("a title");

        assert!(reported.len() <= MAX_LATEST_VERSION_LENGTH, "{reported}");
        assert!(reported.ends_with(" (+2 more)"), "{reported}");
        assert!(msrt.starts_with(reported.trim_end_matches(" (+2 more)")), "{reported}");
    }

    /// The search names an update that may restart (the cumulative update) ahead of one that never does, so the first title,
    /// the one the server shows, is the cumulative update and not the Malicious Software Removal Tool Windows lists first.
    #[test]
    fn the_search_lists_the_titles_of_updates_that_may_restart_first() {
        let script = search_script();
        let restarting = script.find("RebootBehavior -ne 0) { Write-Output (\"TITLE=\"").expect("a pass for updates that may restart");
        let never = script.find("RebootBehavior -eq 0) {\n        Write-Output (\"TITLE=\"").expect("a pass for those that never restart");
        assert!(restarting < never);
        assert_eq!(script.matches("Write-Output (\"TITLE=\"").count(), 2, "each update's title is printed once");
    }

    #[test]
    fn parse_search_output_truncates_a_title_to_the_columns_length() {
        // The server's own validator rejects anything longer, which would fail the entire check-in
        // — not just this one field — over a long update title.
        let long_title = "2026-08 Cumulative Update for Windows 11 Version 24H2 for x64-based Systems (KB5012345)";
        let stdout = format!("COUNT=1\nTITLE={long_title}\n");

        let status = parse_search_output(&stdout);

        let reported = status.latest_version.expect("a title should still be reported");
        assert!(reported.len() <= MAX_LATEST_VERSION_LENGTH);
        assert!(long_title.starts_with(&reported));
    }

    #[test]
    fn parse_search_output_reports_available_even_with_no_parseable_title() {
        // Available but undescribed is still available — the same shape the macOS agent's own
        // "available but no parseable version" case has.
        let status = parse_search_output("COUNT=2\n");

        assert!(status.available);
        assert_eq!(status.latest_version, None);
    }

    #[test]
    fn parse_search_output_unrecognized_text_reports_not_available() {
        // Neither a count nor a title — treated as "nothing available" rather than a false
        // positive that would prompt the user to patch nothing.
        let status = parse_search_output("Access is denied.\n");

        assert!(!status.available);
    }

    #[test]
    fn truncate_to_char_boundary_never_splits_a_character() {
        let value = "Mise à jour cumulative pour Windows 11 — version 24H2 (KB5012345)";

        for limit in 1..value.len() {
            let truncated = truncate_to_char_boundary(value, limit);
            assert!(truncated.len() <= limit);
            assert!(value.starts_with(truncated.trim_end()));
        }
    }

    #[test]
    fn truncate_to_char_boundary_leaves_a_short_value_alone() {
        assert_eq!(truncate_to_char_boundary("KB5012345", MAX_LATEST_VERSION_LENGTH), "KB5012345");
    }

    const LOOP_T0: i64 = 1_800_000_000;
    const HOUR: i64 = 3_600;

    /// An order with a boot a minute before it, i.e. one after the previous order's restart really happened.
    fn counted(state: &mut LoopState, build: &str, now: i64) -> std::result::Result<(), String> {
        state.count_restart(build, Origin::Policy, true, now, now - 60)
    }

    #[test]
    fn the_third_restart_for_one_update_is_allowed_and_the_fourth_is_refused() {
        let mut state = LoopState::default();
        for (n, hours) in [0, 2, 4].into_iter().enumerate() {
            assert_eq!(counted(&mut state, "26200.9974", LOOP_T0 + hours * HOUR), Ok(()), "restart {}", n + 1);
            assert_eq!(state.count, n as u32 + 1);
        }
        let refused = counted(&mut state, "26200.9974", LOOP_T0 + 6 * HOUR).unwrap_err();
        assert_eq!(refused, "held: restarted 3 times for the same pending update and Windows is still on 26200.9974");
        assert_eq!(state.held_since, Some(LOOP_T0 + 6 * HOUR));
        assert_eq!(state.count, 3, "a refused restart is not counted");
        // Still refused later, and the hold keeps its first time.
        assert!(counted(&mut state, "26200.9974", LOOP_T0 + 8 * HOUR).is_err());
        assert_eq!(state.held_since, Some(LOOP_T0 + 6 * HOUR));
    }

    #[test]
    fn repeat_orders_on_a_pc_that_never_booted_count_once_and_are_never_refused() {
        let build = "26200.9974";
        let mut state = LoopState::default();
        let boot = LOOP_T0 - HOUR; // booted long before the first order: nothing restarted since
        // The first order, then the policy's repeat every ten minutes after somebody ran `shutdown /a`.
        for minutes in [0, 10, 20, 30, 40, 50] {
            assert_eq!(state.count_restart(build, Origin::Policy, true, LOOP_T0 + minutes * 60, boot), Ok(()), "order at +{minutes} min");
        }
        assert_eq!((state.count, state.held_since), (1, None), "three or more orders with no boot between them count once");

        // Even after the guard is full, a repeat of the third order is not a fourth restart.
        let mut full = LoopState { build: build.into(), count: 3, first_at: LOOP_T0, last_counted_at: LOOP_T0 + HOUR, ..LoopState::default() };
        assert_eq!(full.count_restart(build, Origin::Policy, true, LOOP_T0 + HOUR + 600, LOOP_T0 + HOUR - 600), Ok(()));
        assert_eq!((full.count, full.held_since), (3, None));
    }

    #[test]
    fn the_fourth_order_is_refused_after_three_real_boots() {
        let build = "26200.9974";
        let mut state = LoopState::default();
        // Order, boot, order, boot, order, boot, order.
        assert_eq!(state.count_restart(build, Origin::Policy, true, LOOP_T0, LOOP_T0 - HOUR), Ok(()));
        assert_eq!(state.count_restart(build, Origin::Policy, true, LOOP_T0 + 2 * HOUR, LOOP_T0 + HOUR), Ok(()));
        assert_eq!(state.count_restart(build, Origin::Policy, true, LOOP_T0 + 4 * HOUR, LOOP_T0 + 3 * HOUR), Ok(()));
        assert_eq!(state.count, 3);
        let refused = state.count_restart(build, Origin::Policy, true, LOOP_T0 + 6 * HOUR, LOOP_T0 + 5 * HOUR).unwrap_err();
        assert!(refused.starts_with("held: restarted 3 times"), "{refused}");
        assert_eq!(state.held_since, Some(LOOP_T0 + 6 * HOUR));
    }

    #[test]
    fn a_new_build_or_a_new_day_starts_the_count_again() {
        let mut state = LoopState::default();
        for hours in [0, 1, 2] {
            counted(&mut state, "26200.9974", LOOP_T0 + hours * HOUR).unwrap();
        }
        assert!(counted(&mut state, "26200.9974", LOOP_T0 + 3 * HOUR).is_err());

        // The build changed: the update went in.
        assert_eq!(counted(&mut state, "26200.9980", LOOP_T0 + 4 * HOUR), Ok(()));
        assert_eq!((state.build.as_str(), state.count, state.first_at, state.held_since, state.reported), ("26200.9980", 1, LOOP_T0 + 4 * HOUR, None, false));

        // 24 hours after the first restart of the count, the same build starts again at 1.
        let mut state = LoopState::default();
        for hours in [0, 1, 2] {
            counted(&mut state, "26200.9974", LOOP_T0 + hours * HOUR).unwrap();
        }
        assert_eq!(counted(&mut state, "26200.9974", LOOP_T0 + 24 * HOUR), Ok(()));
        assert_eq!((state.count, state.first_at), (1, LOOP_T0 + 24 * HOUR));
        assert_eq!(counted(&mut state, "26200.9974", LOOP_T0 + 24 * HOUR + 120), Ok(()));
        assert_eq!(state.count, 2);
    }

    #[test]
    fn a_person_is_never_counted_or_refused_and_nor_is_a_restart_with_nothing_pending() {
        let mut held = LoopState { build: "26200.9974".into(), count: 3, first_at: LOOP_T0, ..LoopState::default() };
        let before = held.clone();
        assert_eq!(held.count_restart("26200.9974", Origin::Person, true, LOOP_T0 + HOUR, LOOP_T0 + HOUR - 60), Ok(()), "Restart now is never refused");
        assert_eq!(held, before, "and never counted");
        assert_eq!(held.count_restart("26200.9974", Origin::Policy, false, LOOP_T0 + HOUR, LOOP_T0 + HOUR - 60), Ok(()), "an uptime restart with nothing pending is not the loop");
        assert_eq!(held, before);

        let mut fresh = LoopState::default();
        fresh.count_restart("26200.9974", Origin::Person, true, LOOP_T0, LOOP_T0 - 60).unwrap();
        fresh.count_restart("26200.9974", Origin::Policy, false, LOOP_T0, LOOP_T0 - 60).unwrap();
        assert_eq!(fresh, LoopState::default());
    }

    #[test]
    fn the_hold_clears_only_when_the_running_build_is_not_the_counted_one() {
        let mut state = LoopState { build: "26200.9974".into(), count: 3, first_at: LOOP_T0, held_since: Some(LOOP_T0), reported: true, last_counted_at: LOOP_T0, report_message: Some("x".into()) };
        assert!(!state.clear_if_build_changed("26200.9974"));
        assert_eq!(state.count, 3);
        assert!(state.clear_if_build_changed("26200.9980"));
        assert_eq!(state, LoopState::default());
        assert!(!state.clear_if_build_changed("26200.9980"), "nothing counted, nothing to clear");
    }

    #[test]
    fn the_loop_state_survives_being_saved_and_a_file_without_the_message_still_loads() {
        let dir = std::env::temp_dir().join(format!("kintsugi-restart-loop-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("restart-loop.json");
        let state = LoopState { build: "26200.9974".into(), count: 2, first_at: LOOP_T0, held_since: None, reported: false, last_counted_at: LOOP_T0, report_message: None };
        state.save(&path);
        assert_eq!(LoopState::load(&path), state);
        std::fs::write(&path, r#"{"build":"26200.9974","count":1,"first_at":5,"held_since":null,"reported":false}"#).unwrap();
        assert_eq!(LoopState::load(&path).count, 1);
        std::fs::write(&path, "not json").unwrap();
        assert_eq!(LoopState::load(&path), LoopState::default());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn the_event_log_query_names_event_1074_and_a_utc_time_the_agent_formats() {
        assert_eq!(utc_iso8601(0), "1970-01-01T00:00:00.000Z");
        assert_eq!(utc_iso8601(951_782_400), "2000-02-29T00:00:00.000Z", "a leap day");
        assert_eq!(utc_iso8601(1_800_000_000), "2027-01-15T08:00:00.000Z");
        assert_eq!(utc_iso8601(1_800_003_661), "2027-01-15T09:01:01.000Z");
        assert_eq!(event_1074_query(1_800_000_000), "/q:*[System[(EventID=1074) and TimeCreated[@SystemTime>='2027-01-15T08:00:00.000Z']]]");
    }
}
