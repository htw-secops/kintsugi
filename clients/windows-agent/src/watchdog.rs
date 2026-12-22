//! The service restarts itself when its loop has stopped moving (IP-1336).
//!
//! Item 22 of IP-1273: a PC checked in but never collected its Patch now, and its remote shell was unreachable, until
//! somebody ended the stuck agent by hand (Ninja script 383). Something in `service::run_loop` had stopped, and nothing
//! in the process could be trusted to notice, so a thread beside it does, and the way out is the whole process: it
//! exits with code 1 without reporting Stopped, which the service control manager counts as a failure and answers with
//! the failure actions [`ensure_failure_actions`] sets. That restarts the tray's helpers with it.
//!
//! Not watched: the tray's own forced-run poll (somebody is signed in). The server's "Patch now not picked up" cause
//! (IP-1333) tells a person about that one, and this restart takes the tray with it.

use std::process::Command;
use std::sync::atomic::{AtomicBool, AtomicI64, Ordering};
use std::sync::Arc;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use crate::{config, logging};

/// When `service::run_loop` last finished a pass, in Unix seconds. 0 until it starts.
static LAST_PASS: AtomicI64 = AtomicI64::new(0);

/// How long the loop may go without a pass before it counts as stuck. A feature upgrade runs for hours, but the
/// servicing check below covers that; a check-in with all its work is minutes.
pub const STUCK_AFTER_SECS: i64 = 3 * 60 * 60;
/// How often the watchdog looks.
const CHECK_EVERY_SECS: i64 = 5 * 60;
/// A gap this long between the watchdog's own one-second ticks means the PC slept (the loop's own rule, `location::WAKE_GAP_SECS`).
const SLEPT_GAP_SECS: i64 = 120;

fn now_epoch() -> i64 {
    SystemTime::now().duration_since(UNIX_EPOCH).map(|d| d.as_secs() as i64).unwrap_or(0)
}

/// Called where `run_loop` marks a pass, and once at its start.
pub fn mark_pass(now: i64) {
    LAST_PASS.store(now, Ordering::SeqCst);
}

/// Whether the loop is stuck: no pass for more than [`STUCK_AFTER_SECS`] counted from the latest of the last pass and
/// `quiet_since` (the last time the PC was seen waking or Kintsugi's own servicing was seen, since a sleeping PC and a four-hour
/// feature upgrade are not hangs), and `servicing` is not under way now. A clock that went backwards is never stuck.
pub fn stuck(last_pass: i64, quiet_since: i64, now: i64, servicing: bool) -> bool {
    !servicing && now.saturating_sub(last_pass.max(quiet_since)) > STUCK_AFTER_SECS
}

/// Starts the watchdog thread. Returns at once.
pub fn spawn(shutdown: Arc<AtomicBool>) {
    mark_pass(now_epoch());
    std::thread::spawn(move || {
        let mut quiet_since = now_epoch();
        let mut previous_tick = now_epoch();
        let mut next_check_at = previous_tick + CHECK_EVERY_SECS;
        while !shutdown.load(Ordering::SeqCst) {
            std::thread::sleep(Duration::from_secs(1));
            let now = now_epoch();
            if now - previous_tick > SLEPT_GAP_SECS {
                // Unsure counts as slept: wait another three hours from the wake.
                quiet_since = now;
            }
            previous_tick = now;
            if now < next_check_at {
                continue;
            }
            next_check_at = now + CHECK_EVERY_SECS;
            let last_pass = LAST_PASS.load(Ordering::SeqCst);
            // Cheap first: only a loop that already looks stuck asks what is being serviced (it can start PowerShell).
            if !stuck(last_pass, quiet_since, now, false) {
                continue;
            }
            if let Some(what) = crate::restart_watch::servicing_under_way() {
                logging::info(&format!("watchdog: the service loop has not moved for a while, but {what}; waiting"));
                quiet_since = now;
                continue;
            }
            let minutes = (now - last_pass.max(quiet_since)) / 60;
            logging::error(&format!("watchdog: the service loop has not moved for {minutes} minutes; restarting the service"));
            // No Stopped report: the service control manager sees the process die and runs its failure actions.
            std::process::exit(1);
        }
    });
}

/// `reset= 86400 actions= restart/60000/restart/60000/restart/300000`: install.ps1's own values, so the two never disagree.
const RESET_SECS: u32 = 86_400;
const RESTART_DELAYS_MS: [u32; 3] = [60_000, 60_000, 300_000];

/// Whether `sc qfailure`'s output already holds [`RESET_SECS`] and the three restart delays, in that order. Only the
/// numbers are read, so it does not depend on the language Windows prints the labels in.
pub fn failure_actions_current(qfailure: &str) -> bool {
    let numbers: Vec<u32> = qfailure
        .split(|c: char| !c.is_ascii_digit())
        .filter(|part| !part.is_empty())
        .filter_map(|part| part.parse().ok())
        .collect();
    let mut expected = vec![RESET_SECS];
    expected.extend_from_slice(&RESTART_DELAYS_MS);
    numbers == expected
}

fn sc_path() -> std::path::PathBuf {
    let root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    std::path::Path::new(&root).join("System32").join("sc.exe")
}

/// Makes sure the service control manager restarts this service when it dies, as install.ps1 sets it, so a PC installed
/// before then gets it too. Idempotent; logs once, when it changed something.
pub fn ensure_failure_actions() {
    let name = config::SERVICE_NAME;
    let current = Command::new(sc_path()).args(["qfailure", name]).output();
    if let Ok(output) = &current {
        if output.status.success() && failure_actions_current(&String::from_utf8_lossy(&output.stdout)) {
            return;
        }
    }
    let actions = RESTART_DELAYS_MS.iter().map(|ms| format!("restart/{ms}")).collect::<Vec<_>>().join("/");
    match Command::new(sc_path()).args(["failure", name, "reset=", &RESET_SECS.to_string(), "actions=", &actions]).output() {
        Ok(output) if output.status.success() => logging::info(&format!("set the {name} service to restart itself when it fails: {actions}")),
        Ok(output) => logging::warn(&format!("could not set the {name} failure actions: sc.exe exited {:?}", output.status.code())),
        Err(err) => logging::warn(&format!("could not set the {name} failure actions: {err}")),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const HOUR: i64 = 3600;

    #[test]
    fn a_loop_that_has_passed_within_three_hours_is_not_stuck() {
        assert!(!stuck(1_000_000, 0, 1_000_000 + 3 * HOUR, false), "exactly three hours is still fine");
        assert!(stuck(1_000_000, 0, 1_000_000 + 3 * HOUR + 1, false));
    }

    #[test]
    fn a_wake_or_servicing_seen_since_restarts_the_three_hours() {
        let last_pass = 1_000_000;
        let now = last_pass + 4 * HOUR;
        assert!(stuck(last_pass, 0, now, false));
        assert!(!stuck(last_pass, now - HOUR, now, false), "woke an hour ago");
        assert!(stuck(last_pass, now - 3 * HOUR - 5, now, false), "woke over three hours ago");
    }

    #[test]
    fn nothing_is_stuck_while_windows_servicing_is_under_way() {
        assert!(!stuck(0, 0, 100 * HOUR, true));
    }

    #[test]
    fn a_clock_that_went_backwards_is_not_stuck() {
        assert!(!stuck(2_000_000, 0, 1_000_000, false));
    }

    #[test]
    fn failure_actions_are_current_only_when_all_four_numbers_match() {
        let current = "[SC] QueryServiceConfig2 SUCCESS\n\nSERVICE_NAME: KintsugiAgent\n        RESET_PERIOD (in seconds)    : 86400\n        REBOOT_MESSAGE               : \n        COMMAND_LINE                 : \n        FAILURE_ACTIONS              : RESTART -- Delay = 60000 milliseconds.\n                                       RESTART -- Delay = 60000 milliseconds.\n                                       RESTART -- Delay = 300000 milliseconds.\n";
        assert!(failure_actions_current(current));
        assert!(!failure_actions_current(&current.replace("300000", "60000")), "the third delay differs");
        assert!(!failure_actions_current(&current.replace("86400", "0")), "the reset period differs");
        assert!(!failure_actions_current("SERVICE_NAME: KintsugiAgent\n        RESET_PERIOD (in seconds)    : 0\n"), "none set");
        assert!(!failure_actions_current(""));
    }
}
