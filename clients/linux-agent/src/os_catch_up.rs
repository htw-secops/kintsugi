//! Catch-up after a gap (IP-1339): a desktop that comes back after more than a week installs the
//! operating-system backlog at its first check-in, instead of waiting for the scheduled cycle to
//! ask the person at the keyboard.
//!
//! **Why this exists.** The unattended cycle (`patch_cycle::run_unattended`) runs only on a host
//! nobody is logged in to, and it is gated by the schedule's due time. On a desktop with somebody
//! logged in, the per-user process owns the schedule and asks first (confirm or delay, a
//! five-minute warning), so a laptop that was off for a month still waits for that conversation
//! while its kernel and security updates stay uninstalled. Ninja script 391 did this by hand on
//! 21 Dec. A server is not touched here: it has its own run (`server_patch`).
//!
//! **The rule** ([`should_run`], pure): a desktop, when the last OS update run that succeeded is
//! more than seven days old (or, on an agent that has run before, never recorded), and at most one
//! attempt in 24 hours whatever its result. The time of the last success is kept by
//! `ServiceHandler::install_os_updates`, the one place any OS install runs, so a forced run, a
//! scheduled cycle or this catch-up all reset the clock.
//!
//! Nothing is restarted: a desktop only reports `restartRequired`, as it always has.

use serde::{Deserialize, Serialize};
use std::path::Path;

/// A desktop whose last successful OS update run is older than this catches up.
pub const GAP: u64 = 7 * 24 * 60 * 60;

/// At most one catch-up attempt in this long, whether or not the last one worked, so a host whose
/// install keeps failing is not retried at every hourly check-in.
pub const ATTEMPT_INTERVAL: u64 = 24 * 60 * 60;

#[derive(Debug, Default, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct CatchUpState {
    /// Epoch seconds of the last OS update run that succeeded.
    #[serde(default)]
    pub last_success: Option<u64>,
    /// Epoch seconds of the last catch-up attempt.
    #[serde(default)]
    pub last_attempt: Option<u64>,
}

/// Whether to run the catch-up now. `ran_before` is whether this agent had checked in before this
/// check-in, which is what makes a missing `last_success` mean "a long time ago" rather than "a
/// brand-new host that has not had its first cycle yet".
pub fn should_run(state: &CatchUpState, now: u64, is_server: bool, ran_before: bool) -> bool {
    if is_server {
        return false;
    }
    if state.last_attempt.is_some_and(|attempt| now.saturating_sub(attempt) < ATTEMPT_INTERVAL) {
        return false;
    }
    match state.last_success {
        Some(success) => now.saturating_sub(success) > GAP,
        None => ran_before,
    }
}

/// The notice a signed-in person gets before the catch-up installs: the same five minutes Patch now gives
/// (`patch_cycle::WARNING_PERIOD`), with no Delay and no question. Nobody signed in: no wait.
pub fn warning_for(someone_signed_in: bool) -> std::time::Duration {
    if someone_signed_in {
        crate::patch_cycle::WARNING_PERIOD
    } else {
        std::time::Duration::ZERO
    }
}

/// The text of the notice.
pub fn warning_message() -> String {
    let minutes = crate::patch_cycle::WARNING_PERIOD.as_secs() / 60;
    format!("Operating-system updates will start installing in {minutes} minutes. Please save your work.")
}

/// The `notify-send` command line for one person's desktop, run through `runuser` from the root service: the
/// user's own session bus is at `/run/user/<uid>/bus`, which root's environment does not name.
pub fn notify_command(uid: u32, username: &str, message: &str) -> Vec<String> {
    vec![
        "-u".to_string(),
        username.to_string(),
        "--".to_string(),
        "env".to_string(),
        format!("XDG_RUNTIME_DIR=/run/user/{uid}"),
        format!("DBUS_SESSION_BUS_ADDRESS=unix:path=/run/user/{uid}/bus"),
        "notify-send".to_string(),
        "--app-name".to_string(),
        "Kintsugi".to_string(),
        "Kintsugi Patching".to_string(),
        message.to_string(),
    ]
}

/// Tells every signed-in user, best-effort: a failed notice is logged and the wait still happens.
pub fn notify_users(users: &[(u32, String)], message: &str) {
    let Some(runuser) = ["/usr/sbin/runuser", "/sbin/runuser", "/usr/bin/runuser"].iter().map(Path::new).find(|p| p.is_file()) else {
        crate::logging::warn("runuser is not installed; the OS update catch-up notice could not be shown");
        return;
    };
    // The warnings name no user: the agent log is uploaded by log collection, and CodeQL counts a username as sensitive.
    for (uid, username) in users {
        match std::process::Command::new(runuser).args(notify_command(*uid, username, message)).output() {
            Ok(output) if output.status.success() => {}
            Ok(output) => crate::logging::warn(&format!("a catch-up notice exited with {}", output.status)),
            Err(err) => crate::logging::warn(&format!("could not show a catch-up notice: {err}")),
        }
    }
}

pub fn load(path: &Path) -> CatchUpState {
    std::fs::read_to_string(path).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default()
}

/// Best-effort: a failed write only means the rule may fire again at the next check-in.
fn save(path: &Path, state: &CatchUpState) {
    match serde_json::to_string(state) {
        Ok(text) => {
            if let Err(err) = std::fs::write(path, text) {
                crate::logging::warn(&format!("could not keep the OS update catch-up state: {err}"));
            }
        }
        Err(err) => crate::logging::warn(&format!("could not write the OS update catch-up state: {err}")),
    }
}

pub fn record_success(path: &Path, now: u64) {
    let mut state = load(path);
    state.last_success = Some(now);
    save(path, &state);
}

pub fn record_attempt(path: &Path, now: u64) {
    let mut state = load(path);
    state.last_attempt = Some(now);
    save(path, &state);
}

#[cfg(test)]
mod tests {
    use super::*;

    const DAY: u64 = 24 * 60 * 60;
    const NOW: u64 = 1_800_000_000;

    fn state(success_days_ago: Option<u64>, attempt_hours_ago: Option<u64>) -> CatchUpState {
        CatchUpState {
            last_success: success_days_ago.map(|d| NOW - d * DAY),
            last_attempt: attempt_hours_ago.map(|h| NOW - h * 3600),
        }
    }

    #[test]
    fn a_desktop_back_after_more_than_a_week_catches_up() {
        assert!(should_run(&state(Some(8), None), NOW, false, true));
        assert!(should_run(&state(Some(60), None), NOW, false, true));
    }

    #[test]
    fn a_desktop_patched_within_the_week_does_not() {
        assert!(!should_run(&state(Some(7), None), NOW, false, true), "exactly seven days is not more than seven");
        assert!(!should_run(&state(Some(1), None), NOW, false, true));
    }

    #[test]
    fn a_missing_time_counts_as_old_only_on_an_agent_that_has_run_before() {
        assert!(should_run(&state(None, None), NOW, false, true));
        assert!(!should_run(&state(None, None), NOW, false, false), "a first check-in is not a gap");
    }

    #[test]
    fn at_most_one_attempt_a_day_whatever_its_result() {
        assert!(!should_run(&state(Some(30), Some(23)), NOW, false, true));
        assert!(should_run(&state(Some(30), Some(25)), NOW, false, true));
    }

    #[test]
    fn a_server_never_catches_up_this_way() {
        assert!(!should_run(&state(Some(30), None), NOW, true, true));
    }

    #[test]
    fn a_signed_in_person_gets_the_five_minute_warning_and_nobody_signed_in_waits_for_nothing() {
        assert_eq!(warning_for(true), std::time::Duration::from_secs(300));
        assert_eq!(warning_for(false), std::time::Duration::ZERO);
        assert!(warning_message().contains("5 minutes"));
    }

    #[test]
    fn the_notice_runs_as_the_user_on_their_own_session_bus_and_takes_the_text_as_one_argument() {
        let args = notify_command(1000, "ann", "text; rm -rf /");
        assert_eq!(&args[..3], ["-u", "ann", "--"]);
        assert!(args.contains(&"DBUS_SESSION_BUS_ADDRESS=unix:path=/run/user/1000/bus".to_string()));
        assert_eq!(args.last().unwrap(), "text; rm -rf /", "never split or interpreted");
    }

    #[test]
    fn the_state_round_trips_and_a_bad_file_reads_as_empty() {
        let dir = std::env::temp_dir().join(format!("kintsugi-catch-up-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("os-update.json");

        assert_eq!(load(&path), CatchUpState::default());
        record_success(&path, 100);
        record_attempt(&path, 200);
        assert_eq!(load(&path), CatchUpState { last_success: Some(100), last_attempt: Some(200) });

        std::fs::write(&path, "not json").unwrap();
        assert_eq!(load(&path), CatchUpState::default());
        let _ = std::fs::remove_dir_all(&dir);
    }
}
