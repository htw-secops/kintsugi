//! A Linux desktop restarts itself into a new kernel (IP-1340, part A), on the same split as Windows (IP-1331 part G).
//!
//! - **Urgent**: the restart has been waiting **7 days or more** (`needed_since`, below). One hour's schedule: restart at
//!   now + 1 h, notices at T−60, T−30 and T−5, `shutdown -r +5` at T−5, restart at T.
//! - **Regular**: waiting less than 7 days. Restart at now + **8 h**, with an hourly "Restart now" / "Later" question in
//!   between, then the same T−60 / T−30 / T−5 tail. "Later" and a closed dialog do nothing: `restart_at` never moves.
//!
//! Fixed in code: no server setting, no server change, no DTO. Servers never restart here; they keep `server_patch`.
//!
//! **The anchor.** `Schedule.needed_since` is the first time the root tick saw `restart_state()` say a restart is needed for
//! this pending kernel (or for the `because` text when no kernel is named). It is kept across rewrites, agent restarts and
//! power-off, and reset only when the need clears or the pending kernel changes. File times are never used: dpkg keeps a
//! package's build mtime on `/boot` files, which would make a fresh kernel look weeks old.
//!
//! Two halves, joined by `restart-schedule.json` in the state directory:
//!
//! - **The root half** (`root_tick`, once a minute from the resident `--remote-control` unit, the only root unit that is
//!   always running: the hourly timer could not hit "five minutes before") decides with [`decide`], a pure function, and
//!   acts. It is the only writer of the schedule.
//! - **The session half** (`due`, once a minute from each per-user agent) re-reads the file and shows each reminder or
//!   notice once. "Restart now" is a `RequestKind::RestartNow` to the queue service ([`restart_now`]).
//!
//! `shutdown -r +5 "<message>"` is logind's own: it broadcasts the message and performs the restart, so the agent need not be
//! alive at the end. Nobody signed in to a graphical session means nobody can be warned or lose work: `shutdown -r now`.

use std::path::Path;

use serde::{Deserialize, Serialize};

/// The notice at the start of the tail: the restart is this far ahead.
pub const NOTICE_LEAD: u64 = 3600;
/// The second warning.
pub const HALF_HOUR: u64 = 1800;
/// The last warning, and the lead of the `shutdown -r +5` order.
pub const FIVE_MINUTES: u64 = 300;
/// How far a restart is put back each time apt is still busy.
pub const POSTPONE: u64 = 600;
/// At most one order per this long.
pub const ORDER_SPACING: u64 = 1800;
/// A restart waiting this long is urgent.
pub const URGENT_AFTER: u64 = 7 * 24 * 3600;
/// A regular schedule's length.
pub const REGULAR_LEAD: u64 = 8 * 3600;
/// The loop guard: this many orders for the same pending kernel within [`LOOP_WINDOW`] and no more.
pub const LOOP_LIMIT: usize = 3;
pub const LOOP_WINDOW: u64 = 24 * 3600;

/// The message `shutdown -r +5` broadcasts.
pub const SHUTDOWN_MESSAGE: &str =
    "Kintsugi is restarting this computer in 5 minutes to finish installing updates. Please save your work.";

/// `restart-schedule.json`. Written by the root half only.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Schedule {
    /// When the restart is due, epoch seconds.
    #[serde(rename = "restart_at")]
    pub restart_at: u64,
    /// What asked for it (`RestartState::because`), for the log.
    #[serde(default)]
    pub because: Option<String>,
    /// The pending kernel (`linux-image-...` or its release), which the loop guard counts against.
    #[serde(default)]
    pub kernel: Option<String>,
    /// The anchor: when the root tick first saw this restart needed. Kept across rewrites; see the module docs.
    pub needed_since: u64,
    /// The one-hour schedule (waiting 7 days or more, or a schedule that was missed), not the 8-hour one.
    #[serde(default)]
    pub urgent: bool,
    /// Put back because apt was busy: the session shows "waiting for updates" instead of the countdown.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub waiting: bool,
}

/// What the root half remembers between ticks: when it ordered restarts, to stop a loop.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct History {
    /// The running kernel when the orders below were given. A different running kernel clears the lot.
    #[serde(default)]
    pub running_kernel: Option<String>,
    /// Epoch seconds and pending kernel of each order.
    #[serde(default)]
    pub orders: Vec<(u64, Option<String>)>,
    /// The loop failure has been reported for this pending kernel.
    #[serde(default)]
    pub reported: bool,
}

/// What the root half sees at one tick.
#[derive(Debug, Clone)]
pub struct Inputs<'a> {
    pub now: u64,
    pub is_server: bool,
    /// `None`: the host cannot say, so nothing changes.
    pub restart_required: Option<bool>,
    pub because: Option<&'a str>,
    /// What identifies this need: the kernel waiting to be booted when `because` names one, else `because` itself.
    pub pending_kernel: Option<&'a str>,
    pub schedule: Option<&'a Schedule>,
    pub someone_signed_in: bool,
    pub apt_busy: bool,
    pub history: &'a History,
}

/// What the root half does about it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Action {
    Nothing,
    /// Write this schedule (a new one, or the old one put back).
    Save(Schedule),
    /// The need has gone, or this is a server: delete the file.
    Delete,
    /// `shutdown -r +5` (someone is signed in) or `shutdown -r now` (nobody is).
    Order { immediate: bool },
    /// The loop guard has tripped: report once, and stop ordering.
    ReportLoop { kernel: String },
}

/// Whether the loop guard has stopped restarts for this pending kernel.
pub fn is_looping(history: &History, now: u64, key: Option<&str>) -> bool {
    history.orders.iter().filter(|(at, k)| now.saturating_sub(*at) < LOOP_WINDOW && k.as_deref() == key).count() >= LOOP_LIMIT
}

/// A new schedule: urgent (an hour) when the need has been waiting 7 days, else regular (8 hours). Nobody signed in means
/// nobody can be warned, so it is due at once.
fn new_schedule(i: &Inputs, needed_since: u64, force_urgent: bool) -> Schedule {
    let urgent = force_urgent || i.now.saturating_sub(needed_since) >= URGENT_AFTER;
    let lead = if urgent { NOTICE_LEAD } else { REGULAR_LEAD };
    Schedule {
        restart_at: if i.someone_signed_in { i.now + lead } else { i.now },
        because: i.because.map(str::to_string),
        kernel: i.pending_kernel.map(str::to_string),
        needed_since,
        urgent,
        waiting: false,
    }
}

/// Pure: what to do at this tick.
pub fn decide(i: &Inputs) -> Action {
    if i.is_server {
        return if i.schedule.is_some() { Action::Delete } else { Action::Nothing };
    }
    match i.restart_required {
        None => return Action::Nothing,
        Some(false) => return if i.schedule.is_some() { Action::Delete } else { Action::Nothing },
        Some(true) => {}
    }

    let looping = is_looping(i.history, i.now, i.pending_kernel);
    let kernel = i.pending_kernel.unwrap_or_default().to_string();
    let report = || if i.history.reported { Action::Nothing } else { Action::ReportLoop { kernel: kernel.clone() } };

    // A schedule for another pending kernel is a different need: the anchor starts again with it.
    let Some(schedule) = i.schedule.filter(|s| s.kernel.as_deref() == i.pending_kernel) else {
        return if looping { report() } else { Action::Save(new_schedule(i, i.now, false)) };
    };

    // Not yet time to order.
    if i.now + FIVE_MINUTES < schedule.restart_at {
        return Action::Nothing;
    }
    // Missed: the device was off or asleep through it. No restart without the hour's notice, so an urgent schedule from now,
    // with the anchor kept.
    if i.now > schedule.restart_at + FIVE_MINUTES {
        return if looping { report() } else { Action::Save(new_schedule(i, schedule.needed_since, true)) };
    }
    // An order is under way, or was cancelled: one per 30 minutes.
    if last_order(i.history).is_some_and(|at| i.now.saturating_sub(at) < ORDER_SPACING) {
        return Action::Nothing;
    }
    if looping {
        return if i.history.reported { Action::Delete } else { report() };
    }
    if i.apt_busy {
        let mut put_back = schedule.clone();
        put_back.restart_at = i.now + FIVE_MINUTES + POSTPONE;
        put_back.waiting = true;
        return Action::Save(put_back);
    }
    Action::Order { immediate: !i.someone_signed_in }
}

fn last_order(history: &History) -> Option<u64> {
    history.orders.iter().map(|(at, _)| *at).max()
}

/// Why a "Restart now" is refused, or `Ok`: only with a schedule, a need and a desktop, never under the loop guard, never
/// while apt is busy.
pub struct RestartNow {
    pub is_server: bool,
    pub restart_required: Option<bool>,
    pub schedule_exists: bool,
    pub looping: bool,
    pub apt_busy: bool,
}

pub fn restart_now_check(r: &RestartNow) -> Result<(), &'static str> {
    if r.is_server {
        Err("this is a server, which Kintsugi never restarts this way")
    } else if !r.schedule_exists {
        Err("no restart is scheduled")
    } else if r.restart_required != Some(true) {
        Err("no restart is needed any more")
    } else if r.looping {
        Err("restarts are stopped: the new kernel did not come up after three tries")
    } else if r.apt_busy {
        Err("updates are still installing")
    } else {
        Ok(())
    }
}

/// History after an order, with the running kernel noted and anything older than the window dropped.
pub fn record_order(history: &History, now: u64, pending_kernel: Option<&str>, running_kernel: Option<&str>) -> History {
    let mut next = reset_if_kernel_changed(history, running_kernel);
    next.orders.retain(|(at, _)| now.saturating_sub(*at) < LOOP_WINDOW);
    next.orders.push((now, pending_kernel.map(str::to_string)));
    next
}

/// "Cleared when the running kernel changes": a different running kernel is the restart that worked.
pub fn reset_if_kernel_changed(history: &History, running_kernel: Option<&str>) -> History {
    if history.running_kernel.as_deref() == running_kernel || running_kernel.is_none() {
        let mut same = history.clone();
        same.running_kernel = running_kernel.map(str::to_string).or(same.running_kernel);
        return same;
    }
    History { running_kernel: running_kernel.map(str::to_string), orders: Vec::new(), reported: false }
}

/// What identifies a restart need: the pending kernel's release out of `RestartState::because`
/// ("linux-image-6.8.0-52-generic, linux-base" gives "6.8.0-52-generic"), else `because` itself, else `None`. A different key is a
/// different need: the anchor and the loop guard start again.
pub fn pending_kernel(because: Option<&str>) -> Option<String> {
    let because = because?.trim();
    because
        .split(',')
        .map(str::trim)
        .find_map(|name| name.strip_prefix("linux-image-"))
        .map(|release| release.trim_end_matches(" and").to_string())
        .filter(|release| !release.is_empty())
        .or_else(|| (!because.is_empty()).then(|| because.to_string()))
}

/// The text of the loop failure, filed under "Linux" on Failed Updates.
pub fn loop_message(kernel: &str) -> String {
    format!("Kintsugi restarted this computer {LOOP_LIMIT} times in 24 hours and the new kernel {kernel} is still not running")
}

// ----- the session half -----

/// What the session half shows, in the order they come: the hourly question (regular schedule only; the number is the hour
/// slot), the three notices, and the one that replaces the last while apt is busy.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
pub enum Notice {
    /// "Restart now / Later", once per hour slot from the schedule's start while more than an hour remains.
    Reminder(u64),
    Hour,
    HalfHour,
    FiveMinutes,
    Waiting,
}

/// What is due now and not yet shown, for the schedule's `restart_at`. Only the latest one due is returned, so a per-user
/// agent that starts late is not given a backlog. `shown` is the last one this agent showed for this `restart_at`. After
/// `restart_at` nothing is due: the restart is under way, or the root half has moved it on.
pub fn due(schedule: &Schedule, now: u64, shown: Option<Notice>) -> Option<Notice> {
    let remaining = schedule.restart_at.saturating_sub(now);
    let due = if schedule.waiting {
        Notice::Waiting
    } else if now >= schedule.restart_at {
        return None;
    } else if remaining <= FIVE_MINUTES {
        Notice::FiveMinutes
    } else if remaining <= HALF_HOUR {
        Notice::HalfHour
    } else if remaining <= NOTICE_LEAD {
        Notice::Hour
    } else if schedule.urgent {
        // An urgent schedule is the one-hour one: it opens at T−60 and has no questions.
        return None;
    } else {
        Notice::Reminder(now.saturating_sub(schedule.restart_at.saturating_sub(REGULAR_LEAD)) / 3600)
    };
    (shown.is_none_or(|already| due > already)).then_some(due)
}

/// The words of a notice. `at` is the local clock time, "HH:MM".
pub fn notice_text(notice: Notice, at: &str) -> String {
    match notice {
        Notice::Reminder(_) => format!("Updates are installed and this computer needs a restart to finish them. Kintsugi will restart it at {at}. Restart now?"),
        Notice::Hour => format!(
            "Updates are installed. Kintsugi will restart this computer at {at} to finish them. Please save your work before then."
        ),
        Notice::HalfHour => format!("Kintsugi will restart this computer in 30 minutes, at {at}, to finish installing updates."),
        Notice::FiveMinutes => "Kintsugi will restart this computer in 5 minutes. Save your work now.".to_string(),
        Notice::Waiting => "Kintsugi is waiting for updates to finish installing before it restarts this computer.".to_string(),
    }
}

/// "HH:MM" on this computer's own clock.
pub fn local_hhmm(epoch: u64) -> String {
    let time = epoch as libc::time_t;
    // SAFETY: `localtime_r` writes only into the `tm` we hand it, and reads the `time_t` by reference.
    let mut parts: libc::tm = unsafe { std::mem::zeroed() };
    let filled = unsafe { !libc::localtime_r(&time, &mut parts).is_null() };
    if filled { format!("{:02}:{:02}", parts.tm_hour, parts.tm_min) } else { "the time shown by your clock".to_string() }
}

// ----- files -----

pub fn load(path: &Path) -> Option<Schedule> {
    serde_json::from_str(&std::fs::read_to_string(path).ok()?).ok()
}

pub fn save(path: &Path, schedule: &Schedule) -> std::io::Result<()> {
    write_world_readable(path, &serde_json::to_string(schedule).map_err(std::io::Error::other)?)
}

pub fn load_history(path: &Path) -> History {
    std::fs::read_to_string(path).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default()
}

pub fn save_history(path: &Path, history: &History) -> std::io::Result<()> {
    std::fs::write(path, serde_json::to_string(history).map_err(std::io::Error::other)?)
}

/// 0644, so the per-user agent can read it through the traverse-only state directory (as `policy.json` is).
fn write_world_readable(path: &Path, text: &str) -> std::io::Result<()> {
    use std::os::unix::fs::PermissionsExt;
    let temporary = path.with_extension("json.tmp");
    std::fs::write(&temporary, text)?;
    std::fs::set_permissions(&temporary, std::fs::Permissions::from_mode(0o644))?;
    std::fs::rename(&temporary, path)
}

// ----- apt busy -----

/// Whether `/proc/locks` shows a lock held on any of `inodes` (the dpkg lock files').
pub fn locks_include(proc_locks: &str, inodes: &[u64]) -> bool {
    proc_locks.lines().any(|line| {
        // "1: FLOCK  ADVISORY  WRITE 1234 08:01:131077 0 EOF": the sixth field is major:minor:inode.
        line.split_whitespace()
            .nth(5)
            .and_then(|id| id.rsplit(':').next())
            .and_then(|inode| inode.parse::<u64>().ok())
            .is_some_and(|inode| inodes.contains(&inode))
    })
}

/// Process names (`/proc/<pid>/comm`, cut to 15 characters) that mean software is being installed.
pub fn is_installer_process(comm: &str) -> bool {
    matches!(comm.trim(), "apt" | "apt-get" | "aptitude" | "dpkg" | "unattended-upgr" | "apt.systemd.dai" | "apt-check")
}

// ----- the root half's side effects -----

#[cfg(target_os = "linux")]
mod system {
    use super::*;
    use std::os::unix::fs::MetadataExt;

    /// The dpkg lock is held, or an apt, dpkg or unattended-upgrades process is running.
    pub fn apt_busy() -> bool {
        let inodes: Vec<u64> = ["/var/lib/dpkg/lock-frontend", "/var/lib/dpkg/lock", "/var/lib/apt/lists/lock"]
            .iter()
            .filter_map(|path| std::fs::metadata(path).ok().map(|m| m.ino()))
            .collect();
        if locks_include(&std::fs::read_to_string("/proc/locks").unwrap_or_default(), &inodes) {
            return true;
        }
        std::fs::read_dir("/proc")
            .into_iter()
            .flatten()
            .filter_map(|entry| entry.ok())
            .filter(|entry| entry.file_name().to_string_lossy().bytes().all(|b| b.is_ascii_digit()))
            .any(|entry| std::fs::read_to_string(entry.path().join("comm")).is_ok_and(|comm| is_installer_process(&comm)))
    }
}

#[cfg(not(target_os = "linux"))]
mod system {
    pub fn apt_busy() -> bool {
        false
    }
}

/// One tick of the root half. Every side effect is here; every decision is in [`decide`].
pub fn root_tick() {
    use crate::{config, logging, os_update, queue, schedule, system_info};

    let schedule_path = config::restart_schedule_path();
    let history_path = config::restart_history_path();
    let current = load(&schedule_path);
    let now = schedule::now_epoch();

    // A server is the cheap answer, and the only one that deletes a stale file: ask only when there is something to
    // decide on, so a desktop with no restart pending runs no `systemctl` once a minute.
    let state = os_update::restart_state();
    let required = state.as_ref().map(|s| s.required);
    if current.is_none() && required != Some(true) {
        return;
    }
    // Restarting is not for a host that cannot say it is a desktop: no answer is no restart, and no change to the schedule.
    let Some(is_server) = system_info::server_answer() else { return };

    let running = std::fs::read_to_string("/proc/sys/kernel/osrelease").ok().map(|s| s.trim().to_string());
    let history = reset_if_kernel_changed(&load_history(&history_path), running.as_deref());
    let because = state.as_ref().and_then(|s| s.because.clone());
    let pending = pending_kernel(because.as_deref());

    let inputs = Inputs {
        now,
        is_server,
        restart_required: required,
        because: because.as_deref(),
        pending_kernel: pending.as_deref(),
        schedule: current.as_ref(),
        someone_signed_in: queue::live_ui_agent(&config::queue_dir(), queue::HEARTBEAT_MAX_AGE).is_some(),
        apt_busy: system::apt_busy(),
        history: &history,
    };
    let action = decide(&inputs);
    let mut history = history.clone();
    let before = history.clone();

    match action {
        Action::Nothing => {}
        Action::Delete => {
            let _ = std::fs::remove_file(&schedule_path);
            logging::info("restart schedule: no longer needed, removed");
        }
        Action::Save(next) => {
            logging::info(&format!(
                "restart schedule: {} at {}{}",
                if next.waiting { "waiting for updates to finish, put back to" } else { "restart due" },
                next.restart_at,
                next.because.as_deref().map(|b| format!(" ({b})")).unwrap_or_default()
            ));
            if let Err(err) = save(&schedule_path, &next) {
                logging::warn(&format!("could not write the restart schedule: {err}"));
                return;
            }
            // A schedule due now (nobody signed in) is ordered on this tick, not the next.
            if next.restart_at <= now + FIVE_MINUTES {
                order(&history_path, &mut history, &next, now, running.as_deref(), !inputs.someone_signed_in);
            }
        }
        Action::Order { immediate } => {
            if let Some(current) = current.as_ref() {
                order(&history_path, &mut history, current, now, running.as_deref(), immediate);
            }
        }
        Action::ReportLoop { kernel } => {
            let message = loop_message(&kernel);
            logging::error(&message);
            history.reported = true;
            let _ = save_history(&history_path, &history);
            report_loop(&message);
            let _ = std::fs::remove_file(&schedule_path);
        }
    }
    if history != before {
        let _ = save_history(&history_path, &history);
    }
}

fn order(
    history_path: &Path,
    history: &mut History,
    schedule: &Schedule,
    now: u64,
    running: Option<&str>,
    immediate: bool,
) {
    use crate::logging;
    // Recorded before the order: a `shutdown` can stop this unit before a later write.
    *history = record_order(history, now, schedule.kernel.as_deref(), running);
    let _ = save_history(history_path, history);
    let mut command = std::process::Command::new("shutdown");
    if immediate {
        command.args(["-r", "now"]);
    } else {
        command.args(["-r", "+5", SHUTDOWN_MESSAGE]);
    }
    match command.output() {
        Ok(output) if output.status.success() => {
            logging::info(&format!("restart ordered ({})", if immediate { "now: nobody is signed in" } else { "in 5 minutes" }))
        }
        Ok(output) => logging::warn(&format!("shutdown refused: {}", String::from_utf8_lossy(&output.stderr).trim())),
        Err(err) => logging::warn(&format!("could not run shutdown: {err}")),
    }
}

/// "Restart now" from a person who answered the hourly question: the queue service's answer (`RequestKind::RestartNow`).
/// Refuses unless [`restart_now_check`] allows it; otherwise orders `shutdown -r now` and records it like any order, so the loop
/// guard counts it. Returns what to tell the person.
pub fn restart_now() -> anyhow::Result<String> {
    use crate::{config, logging, os_update, schedule, system_info};
    let schedule_path = config::restart_schedule_path();
    let history_path = config::restart_history_path();
    let current = load(&schedule_path);
    let now = schedule::now_epoch();
    let state = os_update::restart_state();
    let running = std::fs::read_to_string("/proc/sys/kernel/osrelease").ok().map(|s| s.trim().to_string());
    let history = reset_if_kernel_changed(&load_history(&history_path), running.as_deref());
    let key = pending_kernel(state.as_ref().and_then(|s| s.because.as_deref()));
    let check = RestartNow {
        // No answer about the role is no restart.
        is_server: system_info::server_answer() != Some(false),
        restart_required: state.as_ref().map(|s| s.required),
        schedule_exists: current.is_some(),
        looping: is_looping(&history, now, key.as_deref()),
        apt_busy: system::apt_busy(),
    };
    if let Err(why) = restart_now_check(&check) {
        logging::info(&format!("Restart now refused: {why}"));
        anyhow::bail!("{why}");
    }
    let mut history = history;
    history = record_order(&history, now, key.as_deref(), running.as_deref());
    let _ = save_history(&history_path, &history);
    let output = std::process::Command::new("shutdown").args(["-r", "now"]).output()?;
    if !output.status.success() {
        anyhow::bail!("shutdown refused: {}", String::from_utf8_lossy(&output.stderr).trim());
    }
    logging::info("restart ordered now, at the person's request");
    Ok("restarting".to_string())
}

/// Files the loop failure under "Linux" on Failed Updates, once. Best-effort: with no identity it is only logged.
fn report_loop(message: &str) {
    use crate::{config, identity, logging, os_update, system_info, upgrade};
    let config = config::Config::load();
    let Some(agent_identity) = identity::load(&config::identity_dir()) else { return };
    let (Ok(client), Ok(serial)) =
        (identity::build_client(std::time::Duration::from_secs(30), Some(&agent_identity)), system_info::serial_number())
    else {
        return;
    };
    let version = system_info::operating_system().unwrap_or_else(|_| "unknown".to_string());
    upgrade::report_failure(&client, &config, &serial, os_update::OS_FAILURE_APPLICATION_NAME, &version, None, &anyhow::anyhow!("{message}"));
    logging::info("restart loop reported to the server");
}

/// The resident root unit's thread: a tick every minute, for ever.
pub fn run_root_loop() {
    loop {
        root_tick();
        std::thread::sleep(std::time::Duration::from_secs(60));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const NOW: u64 = 1_800_000_000;
    const KERNEL: &str = "6.8.0-52-generic";
    const DAY: u64 = 24 * 3600;

    fn schedule(restart_at: u64) -> Schedule {
        Schedule { restart_at, because: None, kernel: Some(KERNEL.into()), needed_since: NOW - 100, urgent: false, waiting: false }
    }

    struct Case {
        is_server: bool,
        required: Option<bool>,
        signed_in: bool,
        busy: bool,
        history: History,
        schedule: Option<Schedule>,
        now: u64,
        key: Option<&'static str>,
    }

    fn base() -> Case {
        Case { is_server: false, required: Some(true), signed_in: true, busy: false, history: History::default(), schedule: None, now: NOW, key: Some(KERNEL) }
    }

    fn run(case: &Case) -> Action {
        decide(&Inputs {
            now: case.now,
            is_server: case.is_server,
            restart_required: case.required,
            because: Some("linux-image-6.8.0-52-generic"),
            pending_kernel: case.key,
            schedule: case.schedule.as_ref(),
            someone_signed_in: case.signed_in,
            apt_busy: case.busy,
            history: &case.history,
        })
    }

    fn saved(action: Action) -> Schedule {
        let Action::Save(saved) = action else { panic!("expected a schedule, got {action:?}") };
        saved
    }

    fn ordered(times: &[u64], key: &str) -> History {
        History { running_kernel: Some("6.8.0-40-generic".into()), orders: times.iter().map(|t| (*t, Some(key.to_string()))).collect(), reported: false }
    }

    // ----- the two schedules -----

    #[test]
    fn a_new_need_gets_the_regular_eight_hour_schedule() {
        let new = saved(run(&base()));
        assert_eq!(new.restart_at, NOW + 8 * 3600);
        assert!(!new.urgent);
        assert_eq!(new.needed_since, NOW, "the anchor is the first time it was seen");
        assert_eq!(new.kernel.as_deref(), Some(KERNEL));
        assert_eq!(new.because.as_deref(), Some("linux-image-6.8.0-52-generic"));
    }

    #[test]
    fn urgent_at_exactly_seven_days_regular_a_second_short_of_it() {
        let at = |needed_since: u64| {
            let inputs = Inputs {
                now: NOW,
                is_server: false,
                restart_required: Some(true),
                because: None,
                pending_kernel: Some(KERNEL),
                schedule: None,
                someone_signed_in: true,
                apt_busy: false,
                history: &History::default(),
            };
            new_schedule(&inputs, needed_since, false)
        };
        let urgent = at(NOW - 7 * DAY);
        assert!(urgent.urgent);
        assert_eq!(urgent.restart_at, NOW + 3600);
        let regular = at(NOW - 7 * DAY + 1);
        assert!(!regular.urgent);
        assert_eq!(regular.restart_at, NOW + 8 * 3600);
        assert!(!at(NOW - 6 * DAY - 23 * 3600).urgent, "6 days 23 hours is regular");
    }

    #[test]
    fn nobody_signed_in_means_the_restart_is_due_at_once_in_both_schedules() {
        let regular = saved(run(&Case { signed_in: false, ..base() }));
        assert_eq!(regular.restart_at, NOW);
        let due_now = Case { signed_in: false, schedule: Some(regular), ..base() };
        assert_eq!(run(&due_now), Action::Order { immediate: true }, "nobody can be warned, so `shutdown -r now`");
    }

    #[test]
    fn a_regular_schedule_that_turns_urgent_while_open_is_left_alone() {
        let mut open = schedule(NOW + 5 * 3600);
        open.needed_since = NOW - 8 * DAY;
        assert_eq!(run(&Case { schedule: Some(open), ..base() }), Action::Nothing);
    }

    #[test]
    fn a_missed_restart_is_replaced_by_an_hour_from_now_urgent_with_the_anchor_kept() {
        let mut old = schedule(NOW - 301);
        old.needed_since = NOW - 3 * DAY;
        let replaced = saved(run(&Case { schedule: Some(old), ..base() }));
        assert_eq!(replaced.restart_at, NOW + 3600);
        assert!(replaced.urgent);
        assert_eq!(replaced.needed_since, NOW - 3 * DAY);
        // Within five minutes of the time it is still the same schedule, not a missed one.
        let just = schedule(NOW - 300);
        assert_eq!(run(&Case { schedule: Some(just), ..base() }), Action::Order { immediate: false });
    }

    #[test]
    fn needed_since_survives_a_put_back_and_resets_when_the_kernel_changes() {
        let mut held = schedule(NOW + 100);
        held.needed_since = NOW - 3 * DAY;
        let put_back = saved(run(&Case { busy: true, schedule: Some(held.clone()), ..base() }));
        assert_eq!(put_back.needed_since, NOW - 3 * DAY, "kept across a rewrite");
        let other = saved(run(&Case { key: Some("6.8.0-60-generic"), schedule: Some(held), ..base() }));
        assert_eq!(other.needed_since, NOW, "a different pending kernel starts again");
        assert_eq!(other.kernel.as_deref(), Some("6.8.0-60-generic"));
    }

    // ----- the tail, holds and the guard -----

    #[test]
    fn a_server_never_gets_a_schedule_and_loses_a_stale_one() {
        assert_eq!(run(&Case { is_server: true, ..base() }), Action::Nothing);
        assert_eq!(run(&Case { is_server: true, schedule: Some(schedule(NOW + 100)), ..base() }), Action::Delete);
    }

    #[test]
    fn a_restart_nobody_needs_any_more_removes_the_schedule_and_the_anchor_with_it() {
        let had = Case { required: Some(false), schedule: Some(schedule(NOW + 100)), ..base() };
        assert_eq!(run(&had), Action::Delete);
        assert_eq!(run(&Case { required: Some(false), ..base() }), Action::Nothing);
        assert_eq!(run(&Case { required: None, schedule: Some(schedule(NOW + 100)), ..base() }), Action::Nothing, "cannot say: leave it");
    }

    #[test]
    fn the_restart_is_ordered_five_minutes_before_the_time_and_not_earlier() {
        assert_eq!(run(&Case { schedule: Some(schedule(NOW + 301)), ..base() }), Action::Nothing);
        assert_eq!(run(&Case { schedule: Some(schedule(NOW + 300)), ..base() }), Action::Order { immediate: false });
    }

    #[test]
    fn a_held_lock_puts_the_restart_back_ten_minutes_and_says_it_is_waiting() {
        let put_back = saved(run(&Case { busy: true, schedule: Some(schedule(NOW + 300)), ..base() }));
        assert_eq!(put_back.restart_at, NOW + 300 + 600);
        assert!(put_back.waiting);
    }

    #[test]
    fn at_most_one_order_per_thirty_minutes() {
        let sched = Some(schedule(NOW));
        let recent = Case { history: ordered(&[NOW - 600], KERNEL), schedule: sched.clone(), ..base() };
        assert_eq!(run(&recent), Action::Nothing, "an order is under way");
        let old = Case { history: ordered(&[NOW - 1800], KERNEL), schedule: sched, ..base() };
        assert_eq!(run(&old), Action::Order { immediate: false }, "cancelled by hand: order again");
    }

    #[test]
    fn three_orders_in_a_day_for_one_kernel_stop_further_ones_and_report_once() {
        let history = ordered(&[NOW - 7200, NOW - 5400, NOW - 3600], KERNEL);
        let with_schedule = Case { history: history.clone(), schedule: Some(schedule(NOW)), ..base() };
        assert_eq!(run(&with_schedule), Action::ReportLoop { kernel: KERNEL.into() });
        assert_eq!(run(&Case { history: history.clone(), ..base() }), Action::ReportLoop { kernel: KERNEL.into() });
        let reported = History { reported: true, ..history };
        assert_eq!(run(&Case { history: reported.clone(), ..base() }), Action::Nothing, "reported once, then quiet");
        assert_eq!(run(&Case { history: reported, schedule: Some(schedule(NOW)), ..base() }), Action::Delete);
    }

    #[test]
    fn orders_for_another_kernel_or_older_than_a_day_do_not_count() {
        let mut history = ordered(&[NOW - 7200, NOW - 90_000], KERNEL);
        history.orders.push((NOW - 5400, Some("6.5.0-1-generic".into())));
        assert!(matches!(run(&Case { history, ..base() }), Action::Save(_)));
    }

    #[test]
    fn a_new_running_kernel_clears_the_history() {
        let history = History { running_kernel: Some("6.8.0-40-generic".into()), orders: vec![(NOW, None)], reported: true };
        assert_eq!(reset_if_kernel_changed(&history, Some("6.8.0-40-generic")), history);
        let cleared = reset_if_kernel_changed(&history, Some("6.8.0-52-generic"));
        assert!(cleared.orders.is_empty() && !cleared.reported);
    }

    #[test]
    fn recording_an_order_keeps_a_day_of_them() {
        let history = History { running_kernel: Some("a".into()), orders: vec![(NOW - 100_000, None)], reported: false };
        let next = record_order(&history, NOW, Some("k"), Some("a"));
        assert_eq!(next.orders, vec![(NOW, Some("k".to_string()))]);
    }

    #[test]
    fn what_identifies_a_need_is_the_kernel_else_the_reason() {
        assert_eq!(pending_kernel(Some("linux-base, linux-image-6.8.0-52-generic")).as_deref(), Some("6.8.0-52-generic"));
        assert_eq!(pending_kernel(Some("libc6")).as_deref(), Some("libc6"));
        assert_eq!(pending_kernel(None), None);
        assert_eq!(pending_kernel(Some("  ")), None);
    }

    // ----- Restart now -----

    fn fine() -> RestartNow {
        RestartNow { is_server: false, restart_required: Some(true), schedule_exists: true, looping: false, apt_busy: false }
    }

    #[test]
    fn restart_now_is_accepted_only_with_a_schedule_a_need_and_a_desktop() {
        assert_eq!(restart_now_check(&fine()), Ok(()));
        assert!(restart_now_check(&RestartNow { is_server: true, ..fine() }).is_err());
        assert!(restart_now_check(&RestartNow { schedule_exists: false, ..fine() }).is_err());
        assert!(restart_now_check(&RestartNow { restart_required: Some(false), ..fine() }).is_err());
        assert!(restart_now_check(&RestartNow { restart_required: None, ..fine() }).is_err());
    }

    #[test]
    fn restart_now_is_refused_under_the_loop_guard_and_while_apt_is_busy() {
        assert!(restart_now_check(&RestartNow { looping: true, ..fine() }).unwrap_err().contains("stopped"));
        assert!(restart_now_check(&RestartNow { apt_busy: true, ..fine() }).unwrap_err().contains("installing"));
    }

    #[test]
    fn the_loop_guard_counts_only_this_kernel_within_a_day() {
        let history = ordered(&[NOW - 100, NOW - 200, NOW - 300], KERNEL);
        assert!(is_looping(&history, NOW, Some(KERNEL)));
        assert!(!is_looping(&history, NOW, Some("other")));
        assert!(!is_looping(&history, NOW + LOOP_WINDOW, Some(KERNEL)));
    }

    // ----- reminders and notices -----

    fn regular(restart_at: u64) -> Schedule {
        Schedule { urgent: false, ..schedule(restart_at) }
    }

    fn urgent(restart_at: u64) -> Schedule {
        Schedule { urgent: true, ..schedule(restart_at) }
    }

    #[test]
    fn a_regular_schedule_asks_at_creation_and_each_hour_while_more_than_an_hour_remains() {
        let at = NOW + 8 * 3600;
        let s = regular(at);
        assert_eq!(due(&s, NOW, None), Some(Notice::Reminder(0)), "T-8h");
        assert_eq!(due(&s, NOW, Some(Notice::Reminder(0))), None, "once per slot");
        assert_eq!(due(&s, NOW + 3599, Some(Notice::Reminder(0))), None);
        assert_eq!(due(&s, NOW + 3600, Some(Notice::Reminder(0))), Some(Notice::Reminder(1)));
        assert_eq!(due(&s, at - 9000, None), Some(Notice::Reminder(5)), "T-2h30m");
        assert_eq!(due(&s, at - 3601, None), Some(Notice::Reminder(6)), "T-61m: the last question, the one at T-2h");
        assert_eq!(due(&s, at - 3600, Some(Notice::Reminder(6))), Some(Notice::Hour), "and at T-60 the plain notice takes over");
    }

    #[test]
    fn a_missed_slot_shows_only_the_latest_one_due() {
        let s = regular(NOW + 8 * 3600);
        assert_eq!(due(&s, NOW + 4 * 3600 + 50, None), Some(Notice::Reminder(4)));
    }

    #[test]
    fn the_tail_is_the_same_for_both_schedules_and_never_asks() {
        for s in [regular(NOW + 8 * 3600), urgent(NOW + 8 * 3600)] {
            let at = s.restart_at;
            assert_eq!(due(&s, at - 3600, Some(Notice::Reminder(6))), Some(Notice::Hour), "T-60 is the plain notice");
            assert_eq!(due(&s, at - 1800, Some(Notice::Hour)), Some(Notice::HalfHour), "T-30");
            assert_eq!(due(&s, at - 300, Some(Notice::HalfHour)), Some(Notice::FiveMinutes), "T-5");
            assert_eq!(due(&s, at, Some(Notice::FiveMinutes)), None, "the time has come");
        }
    }

    #[test]
    fn an_urgent_schedule_opens_with_the_hour_notice_and_has_no_questions() {
        let s = urgent(NOW + 3600);
        assert_eq!(due(&s, NOW, None), Some(Notice::Hour));
        assert_eq!(due(&urgent(NOW + 7200), NOW, None), None);
    }

    #[test]
    fn an_agent_that_starts_late_shows_only_the_latest_notice_due() {
        let s = urgent(NOW + 3600);
        assert_eq!(due(&s, NOW + 3400, None), Some(Notice::FiveMinutes));
        assert_eq!(due(&s, NOW + 2000, None), Some(Notice::HalfHour));
    }

    #[test]
    fn a_restart_put_back_for_apt_shows_the_waiting_notice_once() {
        let mut waiting = regular(NOW + 900);
        waiting.waiting = true;
        assert_eq!(due(&waiting, NOW, Some(Notice::FiveMinutes)), Some(Notice::Waiting));
        assert_eq!(due(&waiting, NOW, Some(Notice::Waiting)), None);
    }

    #[test]
    fn the_words_are_the_ones_asked_for() {
        assert_eq!(
            notice_text(Notice::Hour, "14:05"),
            "Updates are installed. Kintsugi will restart this computer at 14:05 to finish them. Please save your work before then."
        );
        assert_eq!(notice_text(Notice::HalfHour, "14:05"), "Kintsugi will restart this computer in 30 minutes, at 14:05, to finish installing updates.");
        assert_eq!(notice_text(Notice::FiveMinutes, "14:05"), "Kintsugi will restart this computer in 5 minutes. Save your work now.");
        assert_eq!(
            notice_text(Notice::Reminder(0), "14:05"),
            "Updates are installed and this computer needs a restart to finish them. Kintsugi will restart it at 14:05. Restart now?"
        );
    }

    // ----- apt busy and files -----

    #[test]
    fn a_held_dpkg_lock_shows_in_proc_locks() {
        let locks = "1: POSIX  ADVISORY  WRITE 812 08:01:131077 0 EOF\n2: FLOCK  ADVISORY  WRITE 99 00:19:7 0 EOF\n";
        assert!(locks_include(locks, &[131077]));
        assert!(!locks_include(locks, &[555]));
        assert!(!locks_include("", &[1]));
    }

    #[test]
    fn installer_processes_are_recognised() {
        for name in ["apt-get\n", "dpkg\n", "unattended-upgr\n", "apt\n"] {
            assert!(is_installer_process(name), "{name}");
        }
        assert!(!is_installer_process("kintsugi-agent\n"));
    }

    #[test]
    fn the_schedule_file_round_trips() {
        let s = Schedule { urgent: true, ..schedule(NOW) };
        let text = serde_json::to_string(&s).unwrap();
        assert!(text.contains("\"restart_at\"") && text.contains("\"needed_since\""));
        let dir = std::env::temp_dir().join(format!("kintsugi-restart-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("restart-schedule.json");
        save(&path, &s).unwrap();
        assert_eq!(load(&path), Some(s));
        let _ = std::fs::remove_dir_all(&dir);
    }
}
