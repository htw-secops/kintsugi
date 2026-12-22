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
use std::sync::atomic::{AtomicU8, Ordering};
use std::time::Duration;

use serde::{Deserialize, Serialize};

use crate::{config, logging};

/// Reserved storage comes back on this long after Kintsugi turned it off, whatever else is true.
pub(crate) const MAX_OFF_SECS: i64 = 7 * 24 * 3600;

/// DISM answers in well under a minute; this stops a hung servicing call holding the service thread.
const DISM_BUDGET: Duration = Duration::from_secs(5 * 60);

/// What this hour's pre-download said: 0 unknown (the pass did not run or failed), 1 no low-disk hold, 2 held for space.
static LOW_DISK_HOLD: AtomicU8 = AtomicU8::new(0);

/// Called by `update_download::run` with whether any update was blocked for low disk this pass.
pub(crate) fn note_download_pass(held_for_space: bool) {
    LOW_DISK_HOLD.store(if held_for_space { 2 } else { 1 }, Ordering::SeqCst);
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub(crate) struct Record {
    pub turned_off_at: i64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum Action {
    Nothing,
    TurnOff,
    TurnOn,
}

/// Pure. `short` is whether an update or repair is held for space (`None`: could not tell), `enabled` what DISM says reserved
/// storage is (`None`: could not tell), `record` what Kintsugi turned off.
pub(crate) fn decide(short: Option<bool>, enabled: Option<bool>, record: Option<Record>, now: i64, is_server: bool) -> Action {
    match record {
        // Never ours to put back without a record.
        None if is_server => Action::Nothing,
        None => {
            if short == Some(true) && enabled == Some(true) {
                Action::TurnOff
            } else {
                Action::Nothing
            }
        }
        Some(record) => {
            let expired = now.abs_diff(record.turned_off_at) >= MAX_OFF_SECS as u64;
            if is_server || short == Some(false) || expired {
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
    let marker = config::repair_short_of_space_marker_path().exists();
    let short = match LOW_DISK_HOLD.load(Ordering::SeqCst) {
        2 => Some(true),
        1 => Some(marker),
        _ => marker.then_some(true),
    };
    // Reading DISM costs a process, so only when the answer can matter.
    let enabled = if record.is_none() && short == Some(true) && !is_server { read_state() } else { None };
    match decide(short, enabled, record, now_epoch(), is_server) {
        Action::Nothing => {}
        Action::TurnOff => {
            if set_state(false) {
                save(&Record { turned_off_at: now_epoch() });
                logging::info("reserved storage turned off: an update is short of space; it goes back on once that is over");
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
    fn off_at(secs_ago: i64) -> Option<Record> {
        Some(Record { turned_off_at: NOW - secs_ago })
    }

    #[test]
    fn short_of_space_with_it_on_turns_it_off() {
        assert_eq!(decide(Some(true), Some(true), None, NOW, false), Action::TurnOff);
    }

    #[test]
    fn already_off_or_unreadable_or_not_short_changes_nothing() {
        assert_eq!(decide(Some(true), Some(false), None, NOW, false), Action::Nothing);
        assert_eq!(decide(Some(true), None, None, NOW, false), Action::Nothing);
        assert_eq!(decide(Some(false), Some(true), None, NOW, false), Action::Nothing);
        assert_eq!(decide(None, Some(true), None, NOW, false), Action::Nothing);
    }

    #[test]
    fn no_record_means_never_put_back_and_never_on_a_server() {
        assert_eq!(decide(Some(false), Some(false), None, NOW, false), Action::Nothing);
        assert_eq!(decide(Some(true), Some(true), None, NOW, true), Action::Nothing);
    }

    #[test]
    fn installed_puts_it_back() {
        assert_eq!(decide(Some(false), None, off_at(3600), NOW, false), Action::TurnOn);
    }

    #[test]
    fn still_short_or_unknown_inside_seven_days_waits() {
        assert_eq!(decide(Some(true), None, off_at(3600), NOW, false), Action::Nothing);
        assert_eq!(decide(None, None, off_at(3600), NOW, false), Action::Nothing);
    }

    #[test]
    fn seven_days_puts_it_back_whatever_else() {
        assert_eq!(decide(Some(true), None, off_at(MAX_OFF_SECS), NOW, false), Action::TurnOn);
        assert_eq!(decide(None, None, off_at(MAX_OFF_SECS - 1), NOW, false), Action::Nothing);
    }

    #[test]
    fn a_server_with_a_record_gets_it_back() {
        assert_eq!(decide(Some(true), None, off_at(60), NOW, true), Action::TurnOn);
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
