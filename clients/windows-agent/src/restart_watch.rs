//! Runs the restart policy ([`crate::restart_policy`]) in the service, against the real machine, **as a dry
//! run**: it reads what is true, decides, logs what it would do, and does nothing else. No prompt is shown and
//! nothing is restarted. That is deliberate. A restart that is wrong costs somebody's open work, so what the
//! policy *would* do is watched on real devices first; the prompts and the restart itself are separate changes.
//!
//! **Why the service.** The deadline is enforced even when the tray is not running, and only the service can
//! restart the host, so the engine lives here. The tray will be the display and the buttons.
//!
//! What it reads, once a minute ([`TICK_SECONDS`]):
//! - **A restart is needed**: [`os_update::reboot_pending`], the registry keys Windows itself sets.
//! - **Idle**: no keyboard or mouse for [`IDLE_AFTER_SECS`] in any session, read per session from Windows
//!   (`presence::idle_seconds`). Nobody logged on is idle. Unreadable counts as busy.
//! - **A call**: the camera or microphone in use, from each signed-in person's own privacy settings
//!   ([`call_in_progress`]). Presentation and full-screen detection needs the person's own session, so it comes
//!   with the tray. Unreadable counts as no call, which is the one input where that errs towards restarting;
//!   it matters only when enforcement is switched on.
//! - **Device local time**, for quiet hours.
//! - **Groups**: a Windows Server is in `servers`. Meeting rooms and the rest come from the server's policy later.
//!
//! A *cycle* starts when a restart first becomes necessary and ends when Windows no longer says one is needed.
//! The flag has to be clear for [`CLEAR_TICKS_TO_END`] ticks in a row, so one unreadable key cannot end a cycle and
//! start a fresh deadline. The cycle and the last report are kept in `restart-policy.json`.
//!
//! The report cannot yet tell the person's restart from their shutdown; both read as a restart ended it.

use serde::{Deserialize, Serialize};

use crate::restart_policy::{Action, Decision, Inputs, RestartPolicy, RestartReport, RestartState, UserEnd};
use crate::{config, logging, os_update, presence};

/// While this is true nothing but a log line comes out of the policy. The change that shows prompts and the one
/// that restarts replace it with a policy switch.
pub const DRY_RUN: bool = true;

/// How often the service looks.
pub const TICK_SECONDS: u64 = 60;

/// No input for this long is idle.
const IDLE_AFTER_SECS: i64 = 15 * 60;

/// A camera or microphone that has been "in use" for longer than this is a stale record (a program that crashed
/// holding it), not a call.
const MAX_CALL_AGE_SECS: i64 = 12 * 60 * 60;

/// Consecutive ticks with no restart pending before the cycle is over.
const CLEAR_TICKS_TO_END: u32 = 2;

/// Everything kept between ticks.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct Saved {
    #[serde(default)]
    pub state: Option<RestartState>,
    #[serde(default)]
    pub clear_ticks: u32,
    /// What was last logged, so the same decision is not logged every minute.
    #[serde(default)]
    pub last_logged: Option<String>,
    #[serde(default)]
    pub last_report: Option<RestartReport>,
}

impl Saved {
    fn load(path: &std::path::Path) -> Self {
        std::fs::read_to_string(path).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default()
    }

    fn save(&self, path: &std::path::Path) {
        if let Err(err) = serde_json::to_string(self).map_err(anyhow::Error::from).and_then(|text| std::fs::write(path, text).map_err(Into::into)) {
            logging::warn(&format!("could not save the restart policy state: {err:#}"));
        }
    }
}

/// What was read this tick.
#[derive(Debug, Clone)]
pub struct Snapshot {
    pub now: i64,
    pub local_minute_of_day: u32,
    pub restart_pending: bool,
    pub idle: bool,
    pub in_call: bool,
    pub tray_running: bool,
    pub groups: Vec<String>,
}

impl Snapshot {
    fn inputs(&self) -> Inputs {
        Inputs {
            now: self.now,
            local_minute_of_day: self.local_minute_of_day,
            idle: self.idle,
            in_call_or_presenting: self.in_call,
            tray_running: self.tray_running,
            ended: None,
            host_groups: self.groups.clone(),
        }
    }
}

/// One step of the dry run: updates `saved` and returns the lines to log. Pure, so every case is tested.
pub fn advance(policy: &RestartPolicy, saved: &mut Saved, snapshot: &Snapshot) -> Vec<String> {
    let mut log = Vec::new();

    if !snapshot.restart_pending {
        if let Some(state) = saved.state.as_mut() {
            saved.clear_ticks += 1;
            if saved.clear_ticks >= CLEAR_TICKS_TO_END {
                policy.step(state, &Inputs { ended: Some(UserEnd::Restart), ..snapshot.inputs() });
                let report = policy.report(state);
                log.push(format!("restart policy (dry run): the restart is done ({:?})", report.method));
                saved.last_report = Some(report);
                saved.state = None;
                saved.clear_ticks = 0;
                saved.last_logged = None;
            }
        }
        return log;
    }
    saved.clear_ticks = 0;

    let state = saved.state.get_or_insert_with(|| {
        log.push("restart policy (dry run): a restart is needed".to_string());
        RestartState::new(snapshot.now)
    });
    let decision = policy.step(state, &snapshot.inputs());
    if DRY_RUN {
        // Nothing was restarted, so a later restart is not this policy's.
        state.restart_issued = None;
    }

    // A prompt is raised once per reminder period, so each one is logged. The warning and the countdown last, so
    // they are logged when they start. "Nothing yet" after a prompt is just the gap between two, and is logged
    // only as the first word of a cycle.
    let key = describe(&decision);
    let changed = saved.last_logged.as_deref() != Some(key.as_str());
    let worth_logging = match decision.action {
        Action::Notify => true,
        Action::Nothing => saved.last_logged.is_none(),
        _ => changed,
    };
    if worth_logging {
        log.push(format!(
            "{key} (idle={} in_call={} local_minute={} tray={} deadline={})",
            snapshot.idle,
            snapshot.in_call,
            snapshot.local_minute_of_day,
            snapshot.tray_running,
            policy.deadline(state)
        ));
        saved.last_logged = Some(key);
    }
    log
}

fn describe(decision: &Decision) -> String {
    let what = match &decision.action {
        Action::Nothing => "nothing to do yet".to_string(),
        Action::RestartQuietly => "would restart quietly now".to_string(),
        Action::Notify => "would show the restart prompt".to_string(),
        Action::FinalWarning { restart_at } => format!("would show the final warning, restart at {restart_at}"),
        Action::Countdown { restart_at } => format!("would show the countdown, restart at {restart_at}"),
        Action::ForceRestart => "would force the restart now".to_string(),
    };
    format!("restart policy (dry run): {what} via {:?}", decision.surface)
}

/// Seconds since 1970 for a Windows FILETIME (100 ns ticks since 1601).
fn filetime_to_unix(filetime: u64) -> i64 {
    (filetime / 10_000_000) as i64 - 11_644_473_600
}

/// A privacy-settings record says an app is using the device when it has started and not stopped, and that start
/// is recent enough to be a call and not a leftover.
fn in_use(last_used_start: u64, last_used_stop: u64, now: i64) -> bool {
    last_used_start > 0 && last_used_stop == 0 && now - filetime_to_unix(last_used_start) <= MAX_CALL_AGE_SECS
}

/// Whether any signed-in person's camera or microphone is in use right now. Windows records it under each
/// person's own `CapabilityAccessManager\ConsentStore`, one key per app, with `LastUsedTimeStart` and
/// `LastUsedTimeStop`; the stop is 0 while the device is open. Desktop (unpackaged) apps are one level down under
/// `NonPackaged`. The service reads the loaded hives under `HKEY_USERS`.
fn call_in_progress(now: i64) -> bool {
    use winreg::enums::{HKEY_USERS, KEY_READ, KEY_WOW64_64KEY};
    use winreg::RegKey;

    let users = RegKey::predef(HKEY_USERS);
    for sid in users.enum_keys().flatten().filter(|sid| !sid.ends_with("_Classes") && sid.starts_with("S-1-")) {
        for device in ["webcam", "microphone"] {
            let path = format!(r"{sid}\Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\{device}");
            let Ok(store) = users.open_subkey_with_flags(&path, KEY_READ | KEY_WOW64_64KEY) else { continue };
            let app_used = |app: &RegKey| {
                let start: u64 = app.get_value("LastUsedTimeStart").unwrap_or(0);
                let stop: u64 = app.get_value("LastUsedTimeStop").unwrap_or(0);
                in_use(start, stop, now)
            };
            for name in store.enum_keys().flatten() {
                let Ok(entry) = store.open_subkey_with_flags(&name, KEY_READ | KEY_WOW64_64KEY) else { continue };
                if name == "NonPackaged" {
                    if entry.enum_keys().flatten().any(|inner| entry.open_subkey_with_flags(&inner, KEY_READ | KEY_WOW64_64KEY).is_ok_and(|app| app_used(&app))) {
                        return true;
                    }
                } else if app_used(&entry) {
                    return true;
                }
            }
        }
    }
    false
}

/// The device's own clock, in minutes since local midnight.
fn local_minute_of_day() -> u32 {
    use windows_sys::Win32::Foundation::SYSTEMTIME;
    use windows_sys::Win32::System::SystemInformation::GetLocalTime;

    // SAFETY: an all-zero SYSTEMTIME is a valid value, and the call fills it in.
    let mut time: SYSTEMTIME = unsafe { std::mem::zeroed() };
    unsafe { GetLocalTime(&mut time) };
    u32::from(time.wHour) * 60 + u32::from(time.wMinute)
}

fn now_epoch() -> i64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_secs() as i64).unwrap_or(0)
}

/// Idle means: nobody logged on, or every session quiet for [`IDLE_AFTER_SECS`] and nobody at the desk. A session
/// that is connected and unlocked is somebody present, however long since its last input (a video, a read).
/// Anything unreadable is busy.
fn judge_idle(idle: anyhow::Result<Option<i64>>, sessions: anyhow::Result<Vec<presence::LogonState>>) -> bool {
    match (idle, sessions) {
        (Ok(None), Ok(_)) => true,
        (Ok(Some(seconds)), Ok(sessions)) => seconds >= IDLE_AFTER_SECS && !sessions.contains(&presence::LogonState::AtTheDesk),
        _ => false,
    }
}

fn snapshot() -> Snapshot {
    let now = now_epoch();
    let groups = match crate::system_info::operating_system() {
        Ok(os) if os.contains("Server") => vec!["servers".to_string()],
        _ => vec![],
    };
    Snapshot {
        now,
        local_minute_of_day: local_minute_of_day(),
        restart_pending: os_update::reboot_pending(),
        idle: judge_idle(presence::idle_seconds(), presence::logged_on_sessions()),
        in_call: call_in_progress(now),
        tray_running: presence::console_tray_running().unwrap_or(false),
        groups,
    }
}

/// One look at the machine. Logs and saves; never fails and never acts.
pub fn tick() {
    let path = config::restart_policy_state_path();
    let mut saved = Saved::load(&path);
    for line in advance(&RestartPolicy::default(), &mut saved, &snapshot()) {
        logging::info(&line);
    }
    saved.save(&path);
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::restart_policy::Method;

    const START: i64 = 1_800_000_000;
    const DAY: i64 = 24 * 3600;
    const DAYTIME: u32 = 14 * 60;
    const NIGHT: u32 = 23 * 60;

    fn snap(now: i64, minute: u32, pending: bool, idle: bool, in_call: bool) -> Snapshot {
        Snapshot { now, local_minute_of_day: minute, restart_pending: pending, idle, in_call, tray_running: true, groups: vec![] }
    }

    fn policy() -> RestartPolicy {
        RestartPolicy::default()
    }

    #[test]
    fn idle_needs_quiet_input_and_nobody_at_the_desk_and_unreadable_is_busy() {
        use presence::LogonState::{AtTheDesk, Away};
        let long = IDLE_AFTER_SECS + 1;
        assert!(judge_idle(Ok(None), Ok(vec![])));
        assert!(judge_idle(Ok(Some(long)), Ok(vec![Away])));
        assert!(!judge_idle(Ok(Some(long)), Ok(vec![Away, AtTheDesk])), "somebody unlocked is at the desk");
        assert!(!judge_idle(Ok(Some(IDLE_AFTER_SECS - 1)), Ok(vec![Away])));
        assert!(!judge_idle(Ok(Some(long)), Err(anyhow::anyhow!("x"))));
        assert!(!judge_idle(Err(anyhow::anyhow!("x")), Ok(vec![])));
    }

    #[test]
    fn nothing_pending_and_no_cycle_does_nothing_at_all() {
        let mut saved = Saved::default();

        let log = advance(&policy(), &mut saved, &snap(START, DAYTIME, false, false, false));

        assert!(log.is_empty());
        assert_eq!(saved, Saved::default());
    }

    #[test]
    fn a_pending_restart_starts_a_cycle_and_says_what_it_would_do() {
        let mut saved = Saved::default();

        let log = advance(&policy(), &mut saved, &snap(START, DAYTIME, true, false, false));

        assert_eq!(saved.state.as_ref().unwrap().required_at, START);
        assert!(log[0].contains("a restart is needed"));
        assert!(log[1].contains("would show the restart prompt"), "{log:?}");
        // The same decision a minute later is not logged again.
        assert!(advance(&policy(), &mut saved, &snap(START + 60, DAYTIME, true, false, false)).is_empty());
    }

    /// A dry run never claims a restart: what the engine marked as issued is cleared, so a later restart by the
    /// person is not credited to the policy.
    #[test]
    fn idle_at_night_would_restart_quietly_but_nothing_is_marked_as_done() {
        let mut saved = Saved::default();

        let log = advance(&policy(), &mut saved, &snap(START, NIGHT, true, true, false));

        assert!(log.iter().any(|l| l.contains("would restart quietly now")), "{log:?}");
        assert_eq!(saved.state.as_ref().unwrap().restart_issued, None);
        assert_eq!(saved.state.as_ref().unwrap().outcome, None);
    }

    #[test]
    fn a_call_stops_the_quiet_restart_and_the_deadline_gets_its_grace() {
        let mut saved = Saved::default();
        advance(&policy(), &mut saved, &snap(START, NIGHT, true, true, true));
        let due = START + 3 * DAY;

        let log = advance(&policy(), &mut saved, &snap(due, DAYTIME, true, false, true));

        assert!(log.iter().any(|l| l.contains("final warning")), "the call moved the deadline by the grace: {log:?}");
        assert!(saved.state.as_ref().unwrap().call_grace_used);
    }

    #[test]
    fn the_cycle_ends_only_after_the_flag_has_been_clear_for_two_ticks_in_a_row() {
        let mut saved = Saved::default();
        advance(&policy(), &mut saved, &snap(START, DAYTIME, true, false, false));

        // One unreadable key: clear once, then pending again. Same cycle, same deadline.
        assert!(advance(&policy(), &mut saved, &snap(START + 60, DAYTIME, false, false, false)).is_empty());
        advance(&policy(), &mut saved, &snap(START + 120, DAYTIME, true, false, false));
        assert_eq!(saved.state.as_ref().unwrap().required_at, START);
        assert_eq!(saved.clear_ticks, 0);

        // Genuinely done.
        advance(&policy(), &mut saved, &snap(START + 180, DAYTIME, false, false, false));
        let log = advance(&policy(), &mut saved, &snap(START + 240, DAYTIME, false, false, false));

        assert!(log[0].contains("the restart is done"));
        assert_eq!(saved.state, None);
        let report = saved.last_report.clone().unwrap();
        assert_eq!((report.required_at, report.method), (START, Some(Method::User)));
    }

    #[test]
    fn a_new_restart_after_a_finished_cycle_starts_a_fresh_deadline() {
        let mut saved = Saved::default();
        advance(&policy(), &mut saved, &snap(START, DAYTIME, true, false, false));
        advance(&policy(), &mut saved, &snap(START + 60, DAYTIME, false, false, false));
        advance(&policy(), &mut saved, &snap(START + 120, DAYTIME, false, false, false));

        advance(&policy(), &mut saved, &snap(START + 10 * DAY, DAYTIME, true, false, false));

        assert_eq!(saved.state.as_ref().unwrap().required_at, START + 10 * DAY);
    }

    #[test]
    fn a_server_is_left_alone() {
        let mut saved = Saved::default();
        let server = Snapshot { groups: vec!["servers".to_string()], ..snap(START + 3 * DAY, NIGHT, true, true, false) };

        let log = advance(&policy(), &mut saved, &server);

        assert!(log.iter().any(|l| l.contains("nothing to do yet")), "{log:?}");
        assert!(!log.iter().any(|l| l.contains("would restart") || l.contains("would force")));
    }

    #[test]
    fn the_saved_state_survives_a_round_trip_and_a_missing_or_damaged_file_starts_clean() {
        let mut saved = Saved::default();
        advance(&policy(), &mut saved, &snap(START, DAYTIME, true, false, false));
        let dir = std::env::temp_dir().join(format!("kintsugi-restart-watch-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("restart-policy.json");

        saved.save(&path);
        assert_eq!(Saved::load(&path), saved);
        std::fs::write(&path, "not json").unwrap();
        assert_eq!(Saved::load(&path), Saved::default());
        assert_eq!(Saved::load(&dir.join("missing.json")), Saved::default());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_device_is_in_use_only_while_started_and_not_stopped_and_recent() {
        let now = START;
        let ft = |unix: i64| ((unix + 11_644_473_600) as u64) * 10_000_000;

        assert!(in_use(ft(now - 600), 0, now), "open for ten minutes");
        assert!(!in_use(ft(now - 600), ft(now - 300), now), "stopped");
        assert!(!in_use(0, 0, now), "never used");
        assert!(!in_use(ft(now - 13 * 3600), 0, now), "a record from 13 hours ago is a leftover, not a call");
        assert_eq!(filetime_to_unix(ft(START)), START);
    }
}
