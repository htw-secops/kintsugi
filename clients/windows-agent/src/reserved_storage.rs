//! Windows' reserved update storage, turned off while an update is short of space and back on after (IP-1335).
//!
//! Reserved storage holds several GB back for updates. On a PC whose update or repair is held for room, turning it off
//! gave one PC 5.6 GB (IP-1273 item 9). So when the agent records that an update is short of space (the pre-download's
//! `Blocked::LowDisk`, or the `repair-short-of-space` marker `disk_cleanup` reads) and reserved storage is on, it runs
//! `DISM /Online /Set-ReservedStorageState /State:Disabled` and keeps `reserved-storage.json` `{ turned_off_at }`.
//!
//! It turns it back on (`/State:Enabled`) when the shortage is gone at the next check-in, or 7 days after, whichever comes
//! first, and on agent removal. **Only what Kintsugi turned off is put back**: no record, no change. DISM refuses the
//! change while servicing is pending; that is "try again next hour", logged, never a failure. Never on Windows Server.
//! DISM's reserved-storage calls could not be run off Windows: only the decision and the output parsing are tested.

use std::process::Command;
use std::sync::Mutex;
use std::time::Duration;

use serde::{Deserialize, Serialize};

use crate::{config, logging};

/// Reserved storage comes back on this long after Kintsugi turned it off, whatever else is true.
pub(crate) const MAX_OFF_SECS: i64 = 7 * 24 * 3600;

/// DISM answers in well under a minute; this stops a hung servicing call holding the service thread.
const DISM_BUDGET: Duration = Duration::from_secs(5 * 60);

/// What this hour's finished pre-download listed: every pending update's id, and the ones blocked for low disk. `None`
/// until a pass finishes: [`begin_pass`] clears it, so a pass that times out or fails leaves "unknown", never last hour's
/// answer (IP-1335 review, finding 3).
#[derive(Debug, Clone, Default, PartialEq, Eq)]
pub(crate) struct Pass {
    pub pending: Vec<String>,
    pub low_disk: Vec<String>,
}

static PASS: Mutex<Option<Pass>> = Mutex::new(None);

/// First thing in `update_download::run`.
pub(crate) fn begin_pass() {
    *PASS.lock().unwrap_or_else(|e| e.into_inner()) = None;
}

/// Called by `update_download::run` with a pass that finished.
pub(crate) fn note_download_pass(updates: &[crate::update_download::UpdateDownload]) {
    use crate::update_download::{Blocked, DownloadState};
    let pass = Pass {
        pending: updates.iter().map(|u| u.id.clone()).collect(),
        low_disk: updates.iter().filter(|u| u.state == DownloadState::Blocked(Blocked::LowDisk)).map(|u| u.id.clone()).collect(),
    };
    *PASS.lock().unwrap_or_else(|e| e.into_inner()) = Some(pass);
}

/// `update_repair::mark_short_of_space` calls this: the repair is short of space. Kept apart from `repair-short-of-space`,
/// which `disk_cleanup::run_live` deletes every run, so a missing marker never reads as "installed" (review, finding 2).
/// Cleared only by [`clear_request`], which `update_repair::clear_gave_up` calls when an install went through.
pub(crate) fn request_for_repair() {
    let _ = std::fs::write(config::reserved_storage_request_path(), "");
}

pub(crate) fn clear_request() {
    let _ = std::fs::remove_file(config::reserved_storage_request_path());
}

/// What Kintsugi turned off, and what it was for: the updates held for space (they must leave the pending list) and whether
/// the repair asked.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub(crate) struct Record {
    pub turned_off_at: i64,
    #[serde(default)]
    pub held_ids: Vec<String>,
    #[serde(default)]
    pub repair: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Action {
    Nothing,
    TurnOff,
    TurnOn,
}

/// Everything [`decide`] reads.
pub(crate) struct Facts<'a> {
    /// This hour's finished pre-download, `None` when it did not finish.
    pub pass: Option<&'a Pass>,
    /// The repair's request file exists.
    pub repair_request: bool,
    /// What DISM says reserved storage is (`None`: could not tell).
    pub enabled: Option<bool>,
    pub record: Option<&'a Record>,
    pub reboot_pending: bool,
    pub now: i64,
    pub is_server: bool,
}

/// Pure. Off only when an update is held for space (this pass) or the repair asked, and it is on. Back on only when what it
/// was turned off for is over: every held update has left this hour's finished pending list, the repair's request is
/// cleared, and no restart is pending (a staged install is not yet installed); or after 7 days; or on a server. An unknown
/// pass never turns it back on.
pub(crate) fn decide(f: &Facts) -> Action {
    match f.record {
        None => {
            let need = f.pass.is_some_and(|p| !p.low_disk.is_empty()) || f.repair_request;
            if need && f.enabled == Some(true) && !f.is_server {
                Action::TurnOff
            } else {
                Action::Nothing
            }
        }
        Some(record) => {
            let expired = f.now.abs_diff(record.turned_off_at) >= MAX_OFF_SECS as u64;
            let updates_installed = match (record.held_ids.is_empty(), f.pass) {
                (true, _) => true,
                (false, Some(pass)) => !record.held_ids.iter().any(|id| pass.pending.contains(id)),
                (false, None) => false,
            };
            let repair_over = !f.repair_request;
            if f.is_server || expired || (updates_installed && repair_over && !f.reboot_pending) {
                Action::TurnOn
            } else {
                Action::Nothing
            }
        }
    }
}

/// `Some(true)` for "enabled", `Some(false)` for "disabled", from `DISM /Get-ReservedStorageState`'s sentence. A translated
/// or unrecognised answer is `None`, which changes nothing.
pub(crate) fn parse_state(output: &str) -> Option<bool> {
    let text = output.to_ascii_lowercase();
    if !text.contains("reserved storage") {
        return None;
    }
    if text.contains("disabled") {
        Some(false)
    } else if text.contains("enabled") {
        Some(true)
    } else {
        None
    }
}

fn dism(arguments: &[&str]) -> Option<(bool, String)> {
    let root = std::env::var("SystemRoot").unwrap_or_else(|_| "C:\\Windows".to_string());
    let mut command = Command::new(format!("{root}\\System32\\dism.exe"));
    command.args(arguments);
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        command.creation_flags(0x0800_0000); // CREATE_NO_WINDOW
    }
    match crate::os_update::run_within(command, DISM_BUDGET) {
        Ok(output) => Some((output.status.success(), String::from_utf8_lossy(&output.stdout).into_owned())),
        Err(err) => {
            logging::warn(&format!("reserved storage: DISM did not run: {err:#}"));
            None
        }
    }
}

fn read_state() -> Option<bool> {
    let (ok, text) = dism(&["/Online", "/Get-ReservedStorageState"])?;
    if ok { parse_state(&text) } else { None }
}

fn set_state(enabled: bool) -> bool {
    let argument = if enabled { "/State:Enabled" } else { "/State:Disabled" };
    match dism(&["/Online", "/Set-ReservedStorageState", argument]) {
        Some((true, _)) => true,
        // Servicing pending is the usual refusal: not a failure, the next hour tries again.
        Some((false, _)) => {
            logging::info(&format!("reserved storage: DISM did not take {argument} (servicing may be pending); trying again next hour"));
            false
        }
        None => false,
    }
}

fn load() -> Option<Record> {
    serde_json::from_str(&std::fs::read_to_string(config::reserved_storage_path()).ok()?).ok()
}

fn save(record: &Record) {
    if let Ok(text) = serde_json::to_string(record) {
        if let Err(err) = std::fs::write(config::reserved_storage_path(), text) {
            logging::warn(&format!("reserved storage: could not save its record: {err}"));
        }
    }
}

fn now_epoch() -> i64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_secs() as i64).unwrap_or(0)
}

/// After the hour's pre-download (`service::run_loop`).
pub fn tick() {
    let record = load();
    let is_server = crate::system_info::is_server();
    let pass = PASS.lock().unwrap_or_else(|e| e.into_inner()).clone();
    let repair_request = config::reserved_storage_request_path().exists();
    let need = pass.as_ref().is_some_and(|p| !p.low_disk.is_empty()) || repair_request;
    // Reading DISM or the registry costs something, so only when the answer can matter.
    let enabled = if record.is_none() && need && !is_server { read_state() } else { None };
    let reboot_pending = record.is_some() && crate::os_update::reboot_pending();
    let facts = Facts { pass: pass.as_ref(), repair_request, enabled, record: record.as_ref(), reboot_pending, now: now_epoch(), is_server };
    match decide(&facts) {
        Action::Nothing => {}
        Action::TurnOff => {
            if set_state(false) {
                let held_ids = pass.map(|p| p.low_disk).unwrap_or_default();
                save(&Record { turned_off_at: now_epoch(), held_ids, repair: repair_request });
                logging::info("reserved storage turned off: an update is short of space; it goes back on once that update has installed");
            }
        }
        Action::TurnOn => {
            if set_state(true) {
                let _ = std::fs::remove_file(config::reserved_storage_path());
                logging::info("reserved storage turned back on");
            }
        }
    }
}

/// On removal: puts back what Kintsugi turned off, before `remove_files` deletes the record.
pub fn release() {
    if load().is_some() && set_state(true) {
        let _ = std::fs::remove_file(config::reserved_storage_path());
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const NOW: i64 = 10_000_000;

    fn pass(pending: &[&str], low: &[&str]) -> Pass {
        Pass { pending: pending.iter().map(|s| s.to_string()).collect(), low_disk: low.iter().map(|s| s.to_string()).collect() }
    }
    fn record(ago: i64, held: &[&str], repair: bool) -> Record {
        Record { turned_off_at: NOW - ago, held_ids: held.iter().map(|s| s.to_string()).collect(), repair }
    }
    fn facts<'a>(pass: Option<&'a Pass>, record: Option<&'a Record>) -> Facts<'a> {
        Facts { pass, repair_request: false, enabled: Some(true), record, reboot_pending: false, now: NOW, is_server: false }
    }

    #[test]
    fn short_of_space_with_it_on_turns_it_off() {
        let p = pass(&["a"], &["a"]);
        assert_eq!(decide(&facts(Some(&p), None)), Action::TurnOff);
        // The repair alone asks, with no finished pass.
        assert_eq!(decide(&Facts { repair_request: true, ..facts(None, None) }), Action::TurnOff);
    }

    #[test]
    fn already_off_unreadable_or_nothing_held_changes_nothing() {
        let p = pass(&["a"], &["a"]);
        assert_eq!(decide(&Facts { enabled: Some(false), ..facts(Some(&p), None) }), Action::Nothing);
        assert_eq!(decide(&Facts { enabled: None, ..facts(Some(&p), None) }), Action::Nothing);
        let none_held = pass(&["a"], &[]);
        assert_eq!(decide(&facts(Some(&none_held), None)), Action::Nothing);
        assert_eq!(decide(&facts(None, None)), Action::Nothing);
        assert_eq!(decide(&Facts { is_server: true, ..facts(Some(&p), None) }), Action::Nothing);
    }

    #[test]
    fn no_record_means_nothing_is_put_back() {
        let p = pass(&[], &[]);
        assert_eq!(decide(&facts(Some(&p), None)), Action::Nothing);
    }

    #[test]
    fn it_stays_off_while_the_held_update_is_still_pending_even_with_room_again() {
        // Freeing room lifts the drive over 10 GB, so the update is Ready, not Blocked: still pending, still off (finding 1).
        let r = record(3600, &["a"], false);
        let ready = pass(&["a", "b"], &[]);
        assert_eq!(decide(&facts(Some(&ready), Some(&r))), Action::Nothing);
    }

    #[test]
    fn it_comes_back_once_every_held_update_has_left_the_list_and_no_restart_waits() {
        let r = record(3600, &["a"], false);
        // An unrelated new update does not keep it off.
        let other = pass(&["z"], &[]);
        assert_eq!(decide(&facts(Some(&other), Some(&r))), Action::TurnOn);
        // A staged install waiting for its restart is not installed.
        assert_eq!(decide(&Facts { reboot_pending: true, ..facts(Some(&other), Some(&r)) }), Action::Nothing);
    }

    #[test]
    fn an_unfinished_pass_never_puts_it_back() {
        let r = record(3600, &["a"], false);
        assert_eq!(decide(&facts(None, Some(&r))), Action::Nothing);
    }

    #[test]
    fn a_repair_request_keeps_it_off_until_the_repair_clears_it() {
        let r = record(3600, &[], true);
        // The marker `disk_cleanup` deletes is not what decides this: only the request file.
        assert_eq!(decide(&Facts { repair_request: true, ..facts(None, Some(&r)) }), Action::Nothing);
        assert_eq!(decide(&facts(None, Some(&r))), Action::TurnOn);
    }

    #[test]
    fn seven_days_puts_it_back_whatever_else() {
        let p = pass(&["a"], &["a"]);
        let r = record(MAX_OFF_SECS, &["a"], true);
        assert_eq!(decide(&Facts { repair_request: true, reboot_pending: true, ..facts(Some(&p), Some(&r)) }), Action::TurnOn);
        let young = record(MAX_OFF_SECS - 1, &["a"], false);
        assert_eq!(decide(&facts(Some(&p), Some(&young))), Action::Nothing);
    }

    #[test]
    fn a_server_with_a_record_gets_it_back() {
        let p = pass(&["a"], &["a"]);
        let r = record(60, &["a"], false);
        assert_eq!(decide(&Facts { is_server: true, ..facts(Some(&p), Some(&r)) }), Action::TurnOn);
    }

    #[test]
    fn an_old_record_without_ids_reads() {
        let r: Record = serde_json::from_str(r#"{"turned_off_at":5}"#).unwrap();
        assert_eq!(r, Record { turned_off_at: 5, held_ids: vec![], repair: false });
    }

    #[test]
    fn a_pass_that_did_not_finish_leaves_unknown() {
        note_download_pass(&[]);
        begin_pass();
        assert!(PASS.lock().unwrap().is_none());
    }

    #[test]
    fn parses_dism_sentences() {
        assert_eq!(parse_state("Deployment Image Servicing\r\nReserved storage is enabled.\r\n"), Some(true));
        assert_eq!(parse_state("Reserved storage is disabled."), Some(false));
        assert_eq!(parse_state("something else"), None);
    }

    #[test]
    fn dism_is_run_from_system32_with_fixed_arguments() {
        let source = include_str!("reserved_storage.rs");
        assert!(source.contains("\\\\System32\\\\dism.exe"));
        assert!(source.contains("\"/Get-ReservedStorageState\""));
        assert!(source.contains("\"/Set-ReservedStorageState\""));
    }
}
