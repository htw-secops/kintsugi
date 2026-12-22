//! Downloads pending Windows updates ahead of the install, so a slow or failed download is found on
//! an ordinary hour and not on the day patching has to work (KB5132061's downloads failed that way).
//!
//! **Download only.** Nothing here installs: the script has no `Install` call, and a test says so.
//! [`os_update::INSTALL_SCRIPT`] still downloads each update itself, which is what makes a cache
//! Windows cleared harmless: `Download()` on an update that is already on disk returns at once, and on
//! one that is not it fetches it again.
//!
//! Run by the service's loop after each check-in, with a deadline, like the silent pass. A download
//! that does not finish in time is not lost: Windows Update (BITS underneath) keeps what it has and
//! the next check-in carries on, which is also how a reboot, sleep or lost connection is resumed. So
//! "keep trying until ready" is one more attempt per check-in, not a retry loop of our own.
//!
//! Which updates: the check-in's own search, less feature upgrades. A feature upgrade is only meant to
//! be fetched ahead when the device's ring is approved, and no ring exists yet, so none is: the
//! `$isUpgrade` test in [`SCRIPT`] is where that decision goes when it does.

use anyhow::{Context, Result};
use serde::Serialize;
use windows_sys::Win32::Storage::FileSystem::GetDiskFreeSpaceExW;
use windows_sys::Win32::System::Power::{GetSystemPowerStatus, SYSTEM_POWER_STATUS};

use crate::config::Config;
use crate::os_update::{is_update_id, run_powershell_within, truncate_to_char_boundary, SECURITY_CATEGORY_ID, UPGRADES_CATEGORY_ID, UTF8_OUTPUT};

/// How long one pass may run. The service thread drains the queue and checks in nowhere meanwhile, so
/// it is bounded like the silent install's 15 minutes; whatever is unfinished carries on next hour.
const BUDGET: std::time::Duration = std::time::Duration::from_secs(10 * 60);

/// Below this much free space on the system drive nothing is downloaded. A cumulative update needs
/// several GB to download and unpack, so a drive that is nearly full is reported rather than filled.
/// `disk_cleanup::trigger` frees space below it too.
pub(crate) const MIN_FREE_BYTES: u64 = 10 * 1024 * 1024 * 1024;

/// On battery at or below this percentage nothing is downloaded. Plugged in, any charge is fine.
const MIN_BATTERY_PERCENT: u8 = 30;

/// Why a pass did not download, in the words the server's BLOCKED reason will use.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Blocked {
    LowDisk,
    LowBattery,
    Metered,
}

impl Blocked {
    pub fn as_str(self) -> &'static str {
        match self {
            Blocked::LowDisk => "low_disk",
            Blocked::LowBattery => "low_battery",
            Blocked::Metered => "metered",
        }
    }

    fn parse(value: &str) -> Option<Self> {
        [Blocked::LowDisk, Blocked::LowBattery, Blocked::Metered].into_iter().find(|b| b.as_str() == value)
    }
}

/// Where one update stands, as the script last saw it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum DownloadState {
    /// Started and not reported finished: the pass ran out of time or was stopped part way. Windows
    /// Update keeps the partial file. No percentage: the download call is synchronous and has none.
    Downloading,
    Ready,
    /// The HRESULT as `0x80240022`.
    Failed(String),
    Blocked(Blocked),
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UpdateDownload {
    pub id: String,
    pub title: String,
    pub state: DownloadState,
}

/// What stops a download before it starts. `None` for "could not read it": a reading that fails must
/// not stop updates for ever, the same direction as the other checks in `presence`. Metered is the
/// script's own check, as it is read through Windows' network cost API.
pub(crate) fn blocked_reason(free_bytes: Option<u64>, battery: Option<(bool, u8)>) -> Option<Blocked> {
    if free_bytes.is_some_and(|free| free < MIN_FREE_BYTES) {
        return Some(Blocked::LowDisk);
    }
    // `(on battery, percent)`.
    if battery.is_some_and(|(on_battery, percent)| on_battery && percent <= MIN_BATTERY_PERCENT) {
        return Some(Blocked::LowBattery);
    }
    None
}

pub(crate) fn free_bytes_on_system_drive() -> Option<u64> {
    system_drive_space().map(|(free, _)| free)
}

/// The system drive's free space and its size, in bytes.
pub(crate) fn system_drive_space() -> Option<(u64, u64)> {
    let root = crate::win32::wide(&format!("{}\\", std::env::var("SystemDrive").unwrap_or_else(|_| "C:".to_string())));
    let (mut free, mut size): (u64, u64) = (0, 0);
    // SAFETY: `root` is NUL-terminated and outlives the call; the out-pointer we do not want is documented as optional.
    let ok = unsafe { GetDiskFreeSpaceExW(root.as_ptr(), &mut free, &mut size, std::ptr::null_mut()) };
    (ok != 0).then_some((free, size))
}

/// `(on battery, percent)`; `None` when Windows does not say (255 is "unknown" for both fields).
pub(crate) fn battery() -> Option<(bool, u8)> {
    // SAFETY: an all-zero SYSTEM_POWER_STATUS is a valid value, and the call fills it in.
    let mut status: SYSTEM_POWER_STATUS = unsafe { std::mem::zeroed() };
    if unsafe { GetSystemPowerStatus(&mut status) } == 0 || status.ACLineStatus == 255 || status.BatteryLifePercent == 255 {
        return None;
    }
    Some((status.ACLineStatus == 0, status.BatteryLifePercent))
}

/// The download half of Windows Update, driven like `os_update::SEARCH_SCRIPT`. Its variables are set
/// by [`script`]: `$blocked` (a reason, or empty) and the two category ids. One line per update, in
/// the order it is dealt with, priority KBs (`$priorityKbs`, see `priority_updates`) first, then security updates: `UPDATE|<id>|<STATE>|<detail>|<title>`. A
/// `DOWNLOADING` line is printed before each download, so a pass that is cut off leaves the update it
/// was on as `DOWNLOADING` rather than saying nothing.
const SCRIPT: &str = r#"
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
function Write-Update($update, $state, $detail) {
    Write-Output ("UPDATE|{0}|{1}|{2}|{3}" -f $update.Identity.UpdateID, $state, $detail, $update.Title)
}
$session = New-Object -ComObject Microsoft.Update.Session
$searcher = $session.CreateUpdateSearcher()
$result = $searcher.Search("IsInstalled=0 and Type='Software' and IsHidden=0")

# Fixed and Variable are the two costed kinds; Unknown and Unrestricted are not. A failure to read it
# (no connection profile, no WinRT) leaves it unblocked: Windows Update applies its own metered rules.
if (-not $blocked) {
    try {
        $null = [Windows.Networking.Connectivity.NetworkInformation, Windows.Networking.Connectivity, ContentType = WindowsRuntime]
        $netProfile = [Windows.Networking.Connectivity.NetworkInformation]::GetInternetConnectionProfile()
        if ($null -ne $netProfile) {
            $cost = $netProfile.GetConnectionCost()
            if ("$($cost.NetworkCostType)" -eq 'Fixed' -or "$($cost.NetworkCostType)" -eq 'Variable') { $blocked = 'metered' }
        }
    } catch { }
}

$pending = @()
foreach ($update in $result.Updates) {
    $isUpgrade = $false
    $isSecurity = $false
    foreach ($category in $update.Categories) {
        if ($category.CategoryID -eq $upgradesCategoryId) { $isUpgrade = $true }
        if ($category.CategoryID -eq $securityCategoryId) { $isSecurity = $true }
    }
    # A feature upgrade is fetched ahead only when the device's ring is approved. There is no ring
    # yet, so it never is; this is where that test goes.
    if ($isUpgrade) { continue }
    $pending += [pscustomobject]@{ Update = $update; Security = $isSecurity; Priority = (Test-PriorityKb $update) }
}

foreach ($item in @($pending | Sort-Object { -not $_.Priority }, { -not $_.Security })) {
    $update = $item.Update
    if ($update.IsDownloaded) { Write-Update $update 'READY' ''; continue }
    if ($blocked) { Write-Update $update 'BLOCKED' $blocked; continue }
    Write-Update $update 'DOWNLOADING' ''
    try {
        if (-not $update.EulaAccepted) { $update.AcceptEula() }
        $one = New-Object -ComObject Microsoft.Update.UpdateColl
        $null = $one.Add($update)
        $downloader = $session.CreateUpdateDownloader()
        # 1 is dpLow: background priority, so a download does not take the person's bandwidth.
        $downloader.Priority = 1
        $downloader.Updates = $one
        $downloadResult = $downloader.Download()
        $r = $downloadResult.GetUpdateResult(0)
        if ($r.ResultCode -eq 2) { Write-Update $update 'READY' '' }
        else { Write-Update $update 'FAILED' ('0x{0:X8}' -f $r.HResult) }
    } catch {
        Write-Update $update 'FAILED' ('0x{0:X8}' -f $_.Exception.HResult)
    }
}
exit 0
"#;

/// [`SCRIPT`] with its variables set ahead of it, as `os_update::install_script` does for `$onlyIds`.
/// Every value is one of ours: a fixed GUID or a `Blocked` word.
fn script(blocked: Option<Blocked>, priority_kbs: &[String]) -> String {
    format!(
        "{UTF8_OUTPUT}$blocked = '{}'\n$upgradesCategoryId = '{UPGRADES_CATEGORY_ID}'\n$securityCategoryId = '{SECURITY_CATEGORY_ID}'\n$priorityKbs = {}\n{}{SCRIPT}",
        blocked.map_or("", Blocked::as_str),
        crate::priority_updates::powershell_list(priority_kbs),
        crate::priority_updates::POWERSHELL_TEST
    )
}

/// The lines [`SCRIPT`] printed, one entry per update. An update that appears twice (`DOWNLOADING`,
/// then `READY`) is kept once, in the position of its first line, in its last state. A line with an id
/// that is not a GUID or a state this agent does not know is dropped.
fn parse_output(stdout: &str) -> Vec<UpdateDownload> {
    let mut updates: Vec<UpdateDownload> = Vec::new();
    for line in stdout.lines() {
        let mut parts = line.trim().splitn(5, '|');
        let (Some("UPDATE"), Some(id), Some(state), Some(detail), Some(title)) =
            (parts.next(), parts.next(), parts.next(), parts.next(), parts.next())
        else {
            continue;
        };
        let state = match state {
            "DOWNLOADING" => DownloadState::Downloading,
            "READY" => DownloadState::Ready,
            "FAILED" => DownloadState::Failed(detail.to_string()),
            "BLOCKED" => match Blocked::parse(detail) {
                Some(reason) => DownloadState::Blocked(reason),
                None => continue,
            },
            _ => continue,
        };
        if !is_update_id(id) {
            continue;
        }
        match updates.iter_mut().find(|u| u.id == id) {
            Some(existing) => existing.state = state,
            None => updates.push(UpdateDownload { id: id.to_string(), title: title.to_string(), state }),
        }
    }
    updates
}

/// Whether a pass is running. The restart worker runs beside the service thread and holds the restart and its cards while
/// it does (`restart_watch::servicing_under_way`): on 9 Dec 2026 Windows raised its restart flag five minutes into a pass,
/// the reminder said the updates were installed, and Restart now cut the download short, so the person was restarted
/// once for nothing and again after the real install.
static RUNNING: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);

pub fn running() -> bool {
    RUNNING.load(std::sync::atomic::Ordering::SeqCst)
}

/// Marks a pass as running until it is dropped, on every way out, a panic included. Passes never nest: the service
/// thread runs them one at a time.
pub(crate) struct Running;

impl Running {
    pub(crate) fn start() -> Self {
        RUNNING.store(true, std::sync::atomic::Ordering::SeqCst);
        Running
    }
}

impl Drop for Running {
    fn drop(&mut self) {
        RUNNING.store(false, std::sync::atomic::Ordering::SeqCst);
    }
}

/// One pass: checks disk and battery, then lets the script search, check the network and download.
pub fn predownload(priority_kbs: &[String]) -> Result<Vec<UpdateDownload>> {
    let _running = Running::start();
    let blocked = blocked_reason(free_bytes_on_system_drive(), battery());
    let output = run_powershell_within(&script(blocked, priority_kbs), BUDGET).context("the update pre-download did not run")?;
    if !output.status.success() {
        anyhow::bail!(
            "the update pre-download exited with {}: {}",
            output.status,
            String::from_utf8_lossy(&output.stderr).trim()
        );
    }
    Ok(parse_output(&String::from_utf8_lossy(&output.stdout)))
}

/// Most updates one report carries. The server accepts 200 (`ReportUpdateDownloadsCommandValidator.MaxUpdates`);
/// this stays below it, since a report over the line is a 400 that loses all of them. The list is already in
/// the order it was dealt with, security first, so what is cut is the least important.
const MAX_REPORTED_UPDATES: usize = 100;

/// A title is cut to this many bytes, below the server's 512-character limit
/// (`HostUpdateDownload.MaxTitleLength`): raise the server's first.
const MAX_TITLE_BYTES: usize = 500;

/// What the server reads for a failure whose code the script could not give: E_FAIL, "unspecified error".
const UNKNOWN_ERROR_CODE: &str = "0x80004005";

/// One entry of `POST /api/update-downloads`, mirroring `UpdateDownloadInput` on the server by hand.
#[derive(Debug, Serialize, PartialEq, Eq)]
#[serde(rename_all = "camelCase")]
struct UpdateDownloadInput {
    update_id: String,
    title: String,
    state: &'static str,
    #[serde(skip_serializing_if = "Option::is_none")]
    detail: Option<String>,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct ReportUpdateDownloadsRequest<'a> {
    serial_number: &'a str,
    updates: Vec<UpdateDownloadInput>,
    /// Free space on the system drive as the report is sent. The server keeps the least since a Windows update failed
    /// for disk space and retries it once this is 5 GB above that (`ReportUpdateDownloadsCommandHandler`), which the
    /// `low_disk` word alone cannot show for a disk that was already past `MIN_FREE_BYTES` when the install failed.
    #[serde(skip_serializing_if = "Option::is_none")]
    system_drive_free_bytes: Option<u64>,
}

/// `0x` and 1 to 16 hex digits, the only form the server accepts for a failure.
fn is_error_code(code: &str) -> bool {
    code.strip_prefix("0x").is_some_and(|hex| (1..=16).contains(&hex.len()) && hex.bytes().all(|b| b.is_ascii_hexdigit()))
}

/// The words the server's validator lists (`ReportUpdateDownloadsCommandValidator.WireNames`), with the
/// detail each takes. `NOT_STARTED` is one of them and is never sent: the first pass starts the download.
fn to_wire(update: &UpdateDownload) -> UpdateDownloadInput {
    let (state, detail) = match &update.state {
        DownloadState::Downloading => ("DOWNLOADING", None),
        DownloadState::Ready => ("READY", None),
        DownloadState::Failed(code) if is_error_code(code) => ("FAILED", Some(code.clone())),
        DownloadState::Failed(_) => ("FAILED", Some(UNKNOWN_ERROR_CODE.to_string())),
        DownloadState::Blocked(reason) => ("BLOCKED", Some(reason.as_str().to_string())),
    };
    // The server refuses an empty title, which would cost the whole report.
    let title = truncate_to_char_boundary(update.title.trim(), MAX_TITLE_BYTES);
    UpdateDownloadInput {
        update_id: update.id.clone(),
        title: if title.is_empty() { update.id.clone() } else { title },
        state,
        detail,
    }
}

fn report_body<'a>(serial_number: &'a str, updates: &[UpdateDownload], free_bytes: Option<u64>) -> ReportUpdateDownloadsRequest<'a> {
    ReportUpdateDownloadsRequest {
        serial_number,
        updates: updates.iter().take(MAX_REPORTED_UPDATES).map(to_wire).collect(),
        system_drive_free_bytes: free_bytes,
    }
}

/// Tells the server the whole current list, which is how it knows an update that is gone was installed. An
/// empty list is sent too: it is how a host with nothing pending clears what it reported before.
fn report(client: &reqwest::blocking::Client, config: &Config, serial_number: &str, updates: &[UpdateDownload]) -> Result<()> {
    let response = client
        .post(config.update_downloads_url())
        // Read now, after the pass's downloads took their space.
        .json(&report_body(serial_number, updates, free_bytes_on_system_drive()))
        .send()
        .context("the report could not be sent")?;
    if !response.status().is_success() {
        anyhow::bail!("the server rejected the report (HTTP {})", response.status());
    }
    Ok(())
}

/// [`predownload`], with everything it learned logged and, when `report_to` is given, sent to the server.
/// Any failure is swallowed: nothing here may stop a check-in or the pass after it. A server from before
/// the route existed answers 404, which is logged like any other refusal and costs one request an hour.
pub fn run(report_to: Option<(&reqwest::blocking::Client, &Config, &str)>) {
    // A pass that does not finish leaves "unknown" for `reserved_storage`, never last hour's answer.
    crate::reserved_storage::begin_pass();
    // Once per pass; fail open (an empty list is the normal order). The install passes reuse it.
    if let Some((client, config, _)) = report_to {
        crate::priority_updates::refresh(client, config);
    }
    match predownload(&crate::priority_updates::current()) {
        Ok(updates) => {
            for update in &updates {
                crate::logging::info(&format!("update pre-download: {:?}: {}", update.state, update.title));
            }
            crate::reserved_storage::note_download_pass(&updates);
            if let Some((client, config, serial_number)) = report_to {
                if let Err(err) = report(client, config, serial_number, &updates) {
                    crate::logging::warn(&format!("could not report the update downloads to the server: {err:#}"));
                }
            }
        }
        Err(err) if crate::os_update::timed_out(&err) => {
            crate::logging::info("the update pre-download ran out of time; Windows Update keeps what it fetched and the next check-in carries on")
        }
        Err(err) => crate::logging::warn(&format!("could not pre-download Windows updates: {err:#}")),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const ID: &str = "0b6d3f9a-4c1e-4e2b-9a57-2f0c8d1e6b3a";
    const OTHER: &str = "1c7e4a0b-5d2f-4f3c-8b68-3a1d9e2f7c4b";
    const GB: u64 = 1024 * 1024 * 1024;

    /// Not enough room, or a battery about to run out, stops the pass before it starts; neither is an
    /// error and neither reaches Windows Update.
    #[test]
    fn low_disk_and_low_battery_block_and_unreadable_readings_do_not() {
        assert_eq!(blocked_reason(Some(2 * GB), Some((false, 100))), Some(Blocked::LowDisk));
        assert_eq!(blocked_reason(Some(50 * GB), Some((true, 20))), Some(Blocked::LowBattery));
        assert_eq!(blocked_reason(Some(50 * GB), Some((false, 20))), None, "plugged in, any charge will do");
        assert_eq!(blocked_reason(Some(50 * GB), Some((true, 80))), None);
        assert_eq!(blocked_reason(None, None), None, "a reading that fails must not stop updates for ever");
        assert_eq!(blocked_reason(Some(2 * GB), Some((true, 10))), Some(Blocked::LowDisk));
    }

    #[test]
    fn a_block_reason_reaches_the_script_in_the_words_the_server_will_use() {
        assert!(script(Some(Blocked::LowDisk), &[]).contains("$blocked = 'low_disk'\n"));
        assert!(script(Some(Blocked::LowBattery), &[]).contains("$blocked = 'low_battery'\n"));
        assert!(script(None, &[]).contains("$blocked = ''\n"));
        assert_eq!(Blocked::Metered.as_str(), "metered");
        assert!(SCRIPT.contains("$blocked = 'metered'"), "the script sets metered itself");
    }

    /// Blocked updates are listed, not dropped, and nothing is downloaded for them. An update that is
    /// already on disk is READY even on a metered line or a low battery: there is nothing to fetch.
    #[test]
    fn a_blocked_pass_lists_each_update_as_blocked_with_its_reason() {
        let stdout = format!("UPDATE|{ID}|BLOCKED|low_disk|2026-11 Security Update (KB5132061)\r\nUPDATE|{OTHER}|BLOCKED|low_disk|Cumulative Update\r\n");
        let updates = parse_output(&stdout);
        assert_eq!(updates.len(), 2);
        assert!(updates.iter().all(|u| u.state == DownloadState::Blocked(Blocked::LowDisk)));
        assert!(SCRIPT.find("IsDownloaded").unwrap() < SCRIPT.find("'BLOCKED'").unwrap());
        assert!(SCRIPT.find("if ($blocked)").unwrap() < SCRIPT.find("$downloader.Download()").unwrap());
    }

    #[test]
    fn a_metered_connection_blocks_with_that_reason() {
        let updates = parse_output(&format!("UPDATE|{ID}|BLOCKED|metered|Security Update\n"));
        assert_eq!(updates[0].state, DownloadState::Blocked(Blocked::Metered));
        assert!(SCRIPT.contains("GetConnectionCost") && SCRIPT.contains("'Fixed'") && SCRIPT.contains("'Variable'"));
    }

    /// Download only: the script has no way to install.
    #[test]
    fn the_script_never_installs_and_fetches_at_low_priority() {
        // "IsInstalled=0" is the search query, so match the install calls themselves.
        assert!(!SCRIPT.contains("CreateUpdateInstaller") && !SCRIPT.contains(".Install()") && !SCRIPT.contains("UpdateInstaller"));
        assert!(SCRIPT.contains("$downloader.Priority = 1"));
        assert!(SCRIPT.contains("$update.IsDownloaded"), "what is already on disk is not fetched again");
    }

    /// Feature upgrades are left out before anything is downloaded, and security updates go first.
    #[test]
    fn a_feature_upgrade_is_never_fetched_and_security_updates_come_first() {
        let s = script(None, &["KB5132061".to_string()]);
        assert!(s.contains("$upgradesCategoryId = '3689bdc8-b205-4af4-8d4a-a63924c5e9d5'\n"));
        assert!(s.find("if ($isUpgrade) { continue }").unwrap() < s.find("$downloader.Download()").unwrap());
        assert!(s.contains("Sort-Object { -not $_.Priority }, { -not $_.Security }"));
        assert!(s.contains("\n$priorityKbs = @('KB5132061')\n"));
        assert!(s.contains("$update.KBArticleIDs"));
        assert!(!s.contains("CreateUpdateInstaller") && !s.contains(".Install()"), "priority is order only");
        assert!(script(None, &[]).contains("\n$priorityKbs = @()\n"));
        assert!(s.contains("$securityCategoryId = '0fa1201d-4330-4fa8-8ae9-b877473b6441'\n"));
    }

    /// A pass cut off mid-download leaves that update as DOWNLOADING; the next pass sees it is not
    /// downloaded, fetches it again (Windows Update resumes from the partial file) and it is READY.
    #[test]
    fn an_interrupted_download_is_downloading_and_then_ready_on_the_next_pass() {
        let first = parse_output(&format!("UPDATE|{ID}|READY||Already here\nUPDATE|{OTHER}|DOWNLOADING||Big Update\n"));
        assert_eq!(first[1].state, DownloadState::Downloading);

        let second = parse_output(&format!("UPDATE|{OTHER}|DOWNLOADING||Big Update\nUPDATE|{OTHER}|READY||Big Update\n"));
        assert_eq!(second, vec![UpdateDownload { id: OTHER.to_string(), title: "Big Update".to_string(), state: DownloadState::Ready }]);
    }

    /// A failure carries its HRESULT; the next pass tries again, because everything not yet READY is.
    #[test]
    fn a_failed_download_keeps_its_hresult_and_is_tried_again_next_pass() {
        let failed = parse_output(&format!("UPDATE|{ID}|DOWNLOADING||KB5132061\nUPDATE|{ID}|FAILED|0x80240022|KB5132061\n"));
        assert_eq!(failed[0].state, DownloadState::Failed("0x80240022".to_string()));

        let retried = parse_output(&format!("UPDATE|{ID}|DOWNLOADING||KB5132061\nUPDATE|{ID}|READY||KB5132061\n"));
        assert_eq!(retried[0].state, DownloadState::Ready);
        // Nothing skips an update because it failed before: only IsDownloaded does.
        assert!(!SCRIPT.contains("FAILED' ) { continue"));
        assert_eq!(SCRIPT.matches("continue").count(), 3, "upgrade, already downloaded, blocked");
    }

    #[test]
    fn lines_that_are_not_well_formed_are_dropped() {
        let stdout = format!("noise\nUPDATE|x');Remove-Item C:\\|READY||bad id\nUPDATE|{ID}|WAT||unknown state\nUPDATE|{ID}|BLOCKED|bogus|bad reason\nUPDATE|{ID}|READY||A | title\n");
        let updates = parse_output(&stdout);
        assert_eq!(updates.len(), 1);
        assert_eq!(updates[0].title, "A | title");
    }

    fn update(state: DownloadState, title: &str) -> UpdateDownload {
        UpdateDownload { id: ID.to_string(), title: title.to_string(), state }
    }

    /// The JSON the server's `ReportUpdateDownloadsCommand` reads: camelCase, the upper-case state words, and
    /// a detail only where the server's validator wants one.
    #[test]
    fn the_report_is_the_shape_and_the_words_the_server_reads() {
        let updates = [
            update(DownloadState::Ready, "KB1"),
            update(DownloadState::Downloading, "KB2"),
            update(DownloadState::Failed("0x80240022".to_string()), "KB3"),
            update(DownloadState::Blocked(Blocked::LowDisk), "KB4"),
        ];

        let json = serde_json::to_value(report_body("S1", &updates, Some(12 * GB))).unwrap();

        assert_eq!(json["serialNumber"], "S1");
        assert_eq!(json["systemDriveFreeBytes"], 12 * GB);
        let unread = serde_json::to_value(report_body("S1", &updates, None)).unwrap();
        assert!(unread.get("systemDriveFreeBytes").is_none(), "a reading that failed is left out, never sent as 0");
        let sent = json["updates"].as_array().unwrap();
        assert_eq!(sent[0], serde_json::json!({ "updateId": ID, "title": "KB1", "state": "READY" }));
        assert_eq!(sent[1]["state"], "DOWNLOADING");
        assert_eq!(sent[2], serde_json::json!({ "updateId": ID, "title": "KB3", "state": "FAILED", "detail": "0x80240022" }));
        assert_eq!(sent[3]["detail"], "low_disk");
        assert!(sent[1].get("detail").is_none(), "no detail where the server wants none");
    }

    /// A failure whose code is not `0x` and hex would be a 400 for the whole report, so it is sent as E_FAIL.
    #[test]
    fn a_failure_without_a_usable_code_is_sent_as_unspecified_so_the_report_is_not_refused() {
        for bad in ["", "not a code", "0x", "0xZZ", "0x123456789012345678"] {
            assert_eq!(to_wire(&update(DownloadState::Failed(bad.to_string()), "KB")).detail.as_deref(), Some(UNKNOWN_ERROR_CODE), "{bad:?}");
        }
        assert!(is_error_code("0x80240022") && is_error_code("0x0"));
    }

    #[test]
    fn titles_are_cut_and_never_empty_and_the_list_is_capped_in_order() {
        assert_eq!(to_wire(&update(DownloadState::Ready, "   ")).title, ID, "an empty title is refused by the server");
        assert_eq!(to_wire(&update(DownloadState::Ready, &"é".repeat(400))).title.len() <= MAX_TITLE_BYTES, true);

        let many: Vec<UpdateDownload> = (0..MAX_REPORTED_UPDATES + 20).map(|i| update(DownloadState::Ready, &format!("KB{i}"))).collect();
        let body = report_body("S1", &many, None);
        assert_eq!(body.updates.len(), MAX_REPORTED_UPDATES);
        assert_eq!(body.updates[0].title, "KB0", "the first, security updates, are the ones kept");

        assert!(report_body("S1", &[], None).updates.is_empty(), "an empty list is sent: it clears what was reported");
    }

    #[test]
    fn the_route_is_the_one_the_server_serves() {
        let config = Config { api_base_url: "https://kintsugi.example.com/".to_string(), fallback_api_base_url: None, api_base_url_from_env: false, enrollment_token: None };
        assert_eq!(config.update_downloads_url(), "https://kintsugi.example.com/api/update-downloads");
    }
}
