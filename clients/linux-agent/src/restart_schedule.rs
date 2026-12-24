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
    /// The first tick of the current unbroken stretch in which somebody was signed in (a fresh per-user heartbeat or a logind
    /// graphical user session). A tick that sees nobody clears it. A restart with a warning (`shutdown -r +5`) is ordered only
    /// when the person has been there for the hour's notice: `watched_since <= restart_at - 60 min`.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub watched_since: Option<u64>,
    /// Put back because apt was busy: the session shows "waiting for updates" instead of the countdown.
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub waiting: bool,
}

/// How an order was given. Only a [`OrderKind::Countdown`] can be cancelled: an immediate restart is already under way.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum OrderKind {
    /// `shutdown -r +5`, the scheduled tail.
    Countdown,
    /// `shutdown -r now`: nobody signed in, or a person's "Restart now". Also what an entry with no kind reads as, the safe default.
    #[default]
    Immediate,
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
    /// How each order (by its time) was given. An order with no entry here, as in a file written before this was recorded, is
    /// [`OrderKind::Immediate`].
    #[serde(default)]
    pub kinds: Vec<(u64, OrderKind)>,
    /// When the newest order was given. The 30-minute spacing reads this, not `orders`: a new running kernel empties `orders` (it is
    /// what the loop guard counts) but never the spacing, because the computer was restarted a moment ago whatever kernel it boots.
    /// `None` in a file written before this existed: the spacing then falls back to the newest of `orders`.
    #[serde(default)]
    pub last_order_at: Option<u64>,
    /// The loop failure has been reported for this pending kernel.
    #[serde(default)]
    pub reported: bool,
    /// The anchor, kept here as well as in the schedule so that deleting the schedule (the loop guard does) does not lose it:
    /// the key it belongs to (the pending kernel, else the `because` text) and when the need was first seen. Reset only when the
    /// need clears or the key changes.
    #[serde(default)]
    pub needed_key: Option<String>,
    #[serde(default)]
    pub needed_since: Option<u64>,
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
    /// A fresh per-user heartbeat, or a live graphical session in logind: either means somebody can be warned.
    pub someone_signed_in: bool,
    /// When the newest live graphical user session began (logind's `REALTIME`, in seconds), when there is at least one and every
    /// one's start could be read. A new session is always a new sign-in, however quickly it followed the last, and on a shared
    /// desktop the latest arrival decides. `None` means no logind session (a heartbeat alone) or an unreadable start: then the
    /// tick-based stretch applies.
    pub session_start: Option<u64>,
    /// A package manager is running or holds its lock.
    pub installer_busy: bool,
    pub history: &'a History,
    /// When the previous root tick ran. `None` (the unit just started, after a boot or an update) or a gap over five minutes
    /// (the computer slept) means the device was not watching the clock.
    pub last_tick: Option<u64>,
    /// When this boot began (`btime` in `/proc/stat`, [`btime_from_stat`]). `None` when unreadable, which cancels nothing.
    pub boot_time: Option<u64>,
    /// `/run/systemd/shutdown/scheduled` exists: a countdown really is pending in systemd.
    pub shutdown_scheduled: bool,
}

/// What the root half does about it.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Action {
    Nothing,
    /// Write this schedule (a new one, or the old one put back).
    Save(Schedule),
    /// The need has gone, or this is a server: delete the file and forget the anchor.
    Delete,
    /// The loop guard has stopped restarts: delete the file, keep the anchor (the need has not changed).
    Stop,
    /// An order is under way (`shutdown -r +5`) and a package manager has started: cancel it with `shutdown -c`, forget the order
    /// (it never happened: neither the spacing nor the loop guard counts it) and save this schedule, put back as waiting.
    CancelOrder(Schedule),
    /// `shutdown -r +5` (someone is signed in) or `shutdown -r now` (nobody is).
    Order { immediate: bool },
    /// The loop guard has tripped: report once, and stop ordering.
    ReportLoop { kernel: String },
}

/// Whether the loop guard has stopped restarts for this pending kernel.
pub fn is_looping(history: &History, now: u64, key: Option<&str>) -> bool {
    history.orders.iter().filter(|(at, k)| now.saturating_sub(*at) < LOOP_WINDOW && k.as_deref() == key).count() >= LOOP_LIMIT
}

/// The anchor for this need: what the history holds for the same key, else the schedule's, else now.
fn anchor(i: &Inputs) -> u64 {
    let same_key = |key: &Option<String>| key.as_deref() == i.pending_kernel;
    if same_key(&i.history.needed_key) {
        if let Some(since) = i.history.needed_since {
            return since;
        }
    }
    i.schedule.filter(|s| s.kernel.as_deref() == i.pending_kernel).map_or(i.now, |s| s.needed_since)
}

/// A new schedule: urgent (an hour) when the need has been waiting 7 days, else regular (8 hours). Nobody signed in means
/// nobody can be warned, so it is due at once (and ordered on the next tick, after the same holds as any other order).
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
        watched_since: i.someone_signed_in.then(|| i.session_start.unwrap_or(i.now)),
    }
}

/// Pure: what to do at this tick.
pub fn decide(i: &Inputs) -> Action {
    if i.is_server {
        return if i.schedule.is_some() { Action::Delete } else { Action::Nothing };
    }
    match i.restart_required {
        None => return Action::Nothing,
        Some(false) => return if i.schedule.is_some() || i.history.needed_key.is_some() { Action::Delete } else { Action::Nothing },
        Some(true) => {}
    }

    let looping = is_looping(i.history, i.now, i.pending_kernel);
    let kernel = i.pending_kernel.unwrap_or_default().to_string();
    let report = || if i.history.reported { Action::Nothing } else { Action::ReportLoop { kernel: kernel.clone() } };

    // A schedule for another pending kernel is a different need: the anchor starts again with it.
    let Some(schedule) = i.schedule.filter(|s| s.kernel.as_deref() == i.pending_kernel) else {
        return if looping { report() } else { Action::Save(new_schedule(i, anchor(i), false)) };
    };

    // Who has been watching: the stretch starts at the first tick somebody is signed in and ends at a tick nobody is. A schedule
    // action below carries it; with nothing else to do, a change is saved on its own.
    // A heartbeat alone never carries a stretch on from logind's view: only logind's session start, else the ticks, decide it.
    let watched = if !i.someone_signed_in {
        None
    } else if let Some(start) = i.session_start {
        Some(start)
    } else {
        schedule.watched_since.or(Some(i.now))
    };
    match decide_for(i, schedule, looping, &report, watched) {
        Action::Nothing if watched != schedule.watched_since => Action::Save(Schedule { watched_since: watched, ..schedule.clone() }),
        // A put-back keeps the schedule it was cut from, so it carries the stretch as well.
        Action::Save(next) if next.waiting => Action::Save(Schedule { watched_since: watched, ..next }),
        other => other,
    }
}

fn decide_for(i: &Inputs, schedule: &Schedule, looping: bool, report: &dyn Fn() -> Action, watched: Option<u64>) -> Action {
    // A `shutdown -r +5` is counting down and an installer has started since: the restart would land in the middle of it.
    if i.installer_busy && may_cancel(i.history, i.now, i.boot_time, i.shutdown_scheduled) {
        let mut put_back = schedule.clone();
        put_back.restart_at = i.now + FIVE_MINUTES + POSTPONE;
        put_back.waiting = true;
        put_back.watched_since = watched;
        return Action::CancelOrder(put_back);
    }
    // More than the notice's hour to go: nothing to do yet.
    if i.now + NOTICE_LEAD < schedule.restart_at {
        return Action::Nothing;
    }
    // An order is under way, or was cancelled: one per 30 minutes, whichever way it was ordered.
    if spacing_holds(i.history, i.now) {
        return Action::Nothing;
    }
    // Woke or booted inside the last hour with somebody signed in: they have not had the hour's notice. Treated as missed.
    let unwatched = i.last_tick.is_none_or(|t| i.now.saturating_sub(t) > FIVE_MINUTES);
    if i.someone_signed_in && unwatched {
        return if looping { report() } else { Action::Save(new_schedule(i, schedule.needed_since, true)) };
    }
    if i.now + FIVE_MINUTES < schedule.restart_at {
        return Action::Nothing;
    }
    // Missed: the device was off or asleep through it. No restart without the hour's notice, so an urgent schedule from now,
    // with the anchor kept.
    if i.now > schedule.restart_at + FIVE_MINUTES {
        return if looping { report() } else { Action::Save(new_schedule(i, schedule.needed_since, true)) };
    }
    if looping {
        return if i.history.reported { Action::Stop } else { report() };
    }
    // Every order, `shutdown -r now` for nobody signed in included, waits for the package manager.
    if i.installer_busy {
        let mut put_back = schedule.clone();
        put_back.restart_at = i.now + FIVE_MINUTES + POSTPONE;
        put_back.waiting = true;
        return Action::Save(put_back);
    }
    if !i.someone_signed_in {
        return Action::Order { immediate: true };
    }
    // A person is there, so the order is `shutdown -r +5`, which needs the hour's notice to have been seen: they must have been
    // signed in since T-60. Somebody who arrived (or booted, or signed out and in again) after that has had none: the hour
    // starts now, with the anchor kept.
    if watched.is_none_or(|since| since + NOTICE_LEAD > schedule.restart_at) {
        return if looping { report() } else { Action::Save(new_schedule(i, schedule.needed_since, true)) };
    }
    Action::Order { immediate: false }
}

/// How long into a `shutdown -r +5` a cancel is still allowed: five minutes less 30 seconds. Past that the countdown is about to
/// fire (or has), and `shutdown -c` could miss it while the order is struck from the history.
pub const CANCEL_WINDOW: u64 = FIVE_MINUTES - 30;

/// The newest order is under [`CANCEL_WINDOW`] old: a `shutdown -r +5` well short of firing.
pub fn order_is_counting_down(history: &History, now: u64) -> bool {
    last_order(history).is_some_and(|at| now.saturating_sub(at) < CANCEL_WINDOW)
}

/// Whether the newest order may be cancelled: all of these must hold, else no `shutdown -c` and the order stays on record.
/// - it was a [`OrderKind::Countdown`] (an immediate restart, a "Restart now", or an entry with no kind cannot be recalled);
/// - it was given in this boot (later than `btime`: a countdown from before a reboot did not survive it);
/// - it is well before the countdown fires (under 270 seconds old), and systemd has a shutdown scheduled.
pub fn may_cancel(history: &History, now: u64, boot_time: Option<u64>, shutdown_scheduled: bool) -> bool {
    let Some(at) = last_order(history) else { return false };
    let kind = history.kinds.iter().rev().find(|(when, _)| *when == at).map(|(_, kind)| *kind).unwrap_or_default();
    kind == OrderKind::Countdown && boot_time.is_some_and(|boot| at > boot) && shutdown_scheduled && order_is_counting_down(history, now)
}

/// `btime` (seconds since the epoch) from the text of `/proc/stat`.
pub fn btime_from_stat(stat: &str) -> Option<u64> {
    stat.lines().find_map(|line| line.strip_prefix("btime "))?.trim().parse().ok()
}

/// The history without its newest order: a cancelled order never happened.
pub fn cancel_last_order(history: &History) -> History {
    let mut next = history.clone();
    if let Some(at) = last_order(history) {
        if let Some(position) = next.orders.iter().rposition(|(when, _)| *when == at) {
            next.orders.remove(position);
        }
        if let Some(position) = next.kinds.iter().rposition(|(when, _)| *when == at) {
            next.kinds.remove(position);
        }
    }
    next.last_order_at = next.orders.iter().map(|(when, _)| *when).max();
    next
}

/// Whether an order was given less than 30 minutes ago.
pub fn spacing_holds(history: &History, now: u64) -> bool {
    history.last_order_at.or_else(|| last_order(history)).is_some_and(|at| now.saturating_sub(at) < ORDER_SPACING)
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
    pub installer_busy: bool,
    /// An order, of either kind, was given less than 30 minutes ago ([`spacing_holds`]).
    pub ordered_recently: bool,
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
    } else if r.ordered_recently {
        Err("a restart was ordered less than 30 minutes ago")
    } else if r.installer_busy {
        Err("updates are still installing")
    } else {
        Ok(())
    }
}

/// History after an order, with the running kernel noted and anything older than the window dropped.
pub fn record_order(history: &History, now: u64, pending_kernel: Option<&str>, running_kernel: Option<&str>, kind: OrderKind) -> History {
    let mut next = reset_if_kernel_changed(history, running_kernel);
    next.orders.retain(|(at, _)| now.saturating_sub(*at) < LOOP_WINDOW);
    next.kinds.retain(|(at, _)| now.saturating_sub(*at) < LOOP_WINDOW);
    next.last_order_at = Some(now);
    next.orders.push((now, pending_kernel.map(str::to_string)));
    next.kinds.push((now, kind));
    next
}

/// "Cleared when the running kernel changes": a different running kernel is the restart that worked, so the loop guard starts again.
/// The 30-minute spacing does not: `last_order_at` stays.
pub fn reset_if_kernel_changed(history: &History, running_kernel: Option<&str>) -> History {
    if history.running_kernel.as_deref() == running_kernel || running_kernel.is_none() {
        let mut same = history.clone();
        same.running_kernel = running_kernel.map(str::to_string).or(same.running_kernel);
        return same;
    }
    // The anchor is about the need, not the running kernel: it stays, and clears only with the need (or a new key).
    History { running_kernel: running_kernel.map(str::to_string), orders: Vec::new(), kinds: Vec::new(), reported: false, last_order_at: history.last_order_at, needed_key: history.needed_key.clone(), needed_since: history.needed_since }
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

// ----- logind: who is signed in -----

/// What one `/run/systemd/sessions/<id>` file says about a session that counts as somebody signed in.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Session {
    /// When it began, in seconds (`REALTIME=` is microseconds since the epoch). `None` when missing or unreadable.
    pub start: Option<u64>,
}

/// A graphical session that is live and somebody's: `TYPE=x11` or `TYPE=wayland`, `STATE=active` or `online` (not `closing`), and a
/// `CLASS` that starts with `user` (`user`, `user-early`, `user-incomplete`, `user-light` and any later ones: counting too many is
/// the safe direction). A greeter (GDM, LightDM, SDDM), a `manager` and a session with no class are nobody at the screen. A person
/// whose per-user agent is not running, or whose heartbeat is stale, still counts: an immediate `shutdown -r now` would lose
/// their work.
pub fn parse_session(text: &str) -> Option<Session> {
    let value = |key: &str| text.lines().find_map(|line| line.strip_prefix(key)).map(str::trim);
    let counts = matches!(value("TYPE="), Some("x11" | "wayland"))
        && matches!(value("STATE="), Some("active" | "online"))
        && value("CLASS=").is_some_and(|class| class.starts_with("user"));
    counts.then(|| Session { start: value("REALTIME=").and_then(|t| t.parse::<u64>().ok()).filter(|t| *t > 0).map(|micros| micros / 1_000_000) })
}

/// The newest start among live sessions, when there is one and every start was readable; else `None`.
pub fn newest_session_start(sessions: &[Session]) -> Option<u64> {
    sessions.iter().map(|s| s.start).collect::<Option<Vec<u64>>>()?.into_iter().max()
}

/// Every live graphical user session in `/run/systemd/sessions`.
fn graphical_sessions() -> Vec<Session> {
    std::fs::read_dir("/run/systemd/sessions")
        .into_iter()
        .flatten()
        .filter_map(|entry| entry.ok())
        .filter(|entry| entry.file_name().to_string_lossy().bytes().all(|b| b.is_ascii_digit()))
        .filter_map(|entry| parse_session(&std::fs::read_to_string(entry.path()).ok()?))
        .collect()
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

/// Process names (`/proc/<pid>/comm`, cut to 15 characters) that mean software is being installed: apt and dpkg, and dnf, yum, rpm
/// and PackageKit on the hosts `restart_state()` also answers for.
pub fn is_installer_process(comm: &str) -> bool {
    matches!(
        comm.trim(),
        "apt" | "apt-get" | "aptitude" | "dpkg" | "unattended-upgr" | "apt.systemd.dai" | "apt-check" | "dnf" | "dnf5" | "yum" | "rpm" | "packagekitd"
    )
}

// ----- the root half's side effects -----

#[cfg(target_os = "linux")]
mod system {
    use super::*;
    use std::os::unix::fs::MetadataExt;

    /// A package manager's lock is held, or one of its processes is running (see [`is_installer_process`]).
    pub fn installer_busy() -> bool {
        let inodes: Vec<u64> = ["/var/lib/dpkg/lock-frontend", "/var/lib/dpkg/lock", "/var/lib/apt/lists/lock", "/var/lib/rpm/.rpm.lock"]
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
    pub fn installer_busy() -> bool {
        false
    }
}

/// One tick of the root half. Every side effect is here; every decision is in [`decide`]. `last_tick` is when the previous tick
/// ran (`None` at start-up).
pub fn root_tick(last_tick: Option<u64>) {
    use crate::{config, logging, os_update, queue, schedule, system_info};

    let schedule_path = config::restart_schedule_path();
    let history_path = config::restart_history_path();
    let current = load(&schedule_path);
    let now = schedule::now_epoch();

    // A server is the cheap answer, and the only one that deletes a stale file: ask only when there is something to
    // decide on, so a desktop with no restart pending runs no `systemctl` once a minute.
    let state = os_update::restart_state();
    let required = state.as_ref().map(|s| s.required);
    let running = std::fs::read_to_string("/proc/sys/kernel/osrelease").ok().map(|s| s.trim().to_string());
    let history = reset_if_kernel_changed(&load_history(&history_path), running.as_deref());
    if current.is_none() && required != Some(true) {
        // The need has gone with no schedule left (the loop guard removed it): the anchor goes now.
        if required == Some(false) && history.needed_key.is_some() {
            let _ = save_history(&history_path, &History { needed_key: None, needed_since: None, ..history });
        }
        return;
    }
    // Restarting is not for a host that cannot say it is a desktop: no answer is no restart, and no change to the schedule.
    let Some(is_server) = system_info::server_answer() else { return };

    let because = state.as_ref().and_then(|s| s.because.clone());
    let pending = pending_kernel(because.as_deref());

    let sessions = graphical_sessions();
    let inputs = Inputs {
        now,
        is_server,
        restart_required: required,
        because: because.as_deref(),
        pending_kernel: pending.as_deref(),
        schedule: current.as_ref(),
        someone_signed_in: queue::live_ui_agent(&config::queue_dir(), queue::HEARTBEAT_MAX_AGE).is_some() || !sessions.is_empty(),
        session_start: newest_session_start(&sessions),
        installer_busy: system::installer_busy(),
        history: &history,
        last_tick,
        boot_time: std::fs::read_to_string("/proc/stat").ok().as_deref().and_then(btime_from_stat),
        shutdown_scheduled: Path::new("/run/systemd/shutdown/scheduled").exists(),
    };
    let action = decide(&inputs);
    let mut history = history.clone();
    let before = history.clone();

    match action {
        Action::Nothing => {}
        Action::Delete => {
            let _ = std::fs::remove_file(&schedule_path);
            history.needed_key = None;
            history.needed_since = None;
            logging::info("restart schedule: no longer needed, removed");
        }
        Action::Stop => {
            let _ = std::fs::remove_file(&schedule_path);
            logging::info("restart schedule: removed, restarts are stopped by the loop guard");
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
            history.needed_key = next.kernel.clone();
            history.needed_since = Some(next.needed_since);
            // A schedule due now (nobody signed in) is ordered by the next tick, which applies the same holds as any other.
        }
        Action::CancelOrder(next) => {
            // `-c` only works on a countdown (`+5`); an immediate restart is already under way and the order stays on record.
            let cancelled = std::process::Command::new("shutdown").arg("-c").output().is_ok_and(|output| output.status.success());
            if cancelled {
                logging::info("restart order cancelled: a package manager started during its five minutes; put back");
                history = cancel_last_order(&history);
                if save(&schedule_path, &next).is_err() {
                    logging::warn("could not write the restart schedule after cancelling the order");
                }
            } else {
                logging::warn("could not cancel the restart order (shutdown -c failed)");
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
    let kind = if immediate { OrderKind::Immediate } else { OrderKind::Countdown };
    *history = record_order(history, now, schedule.kernel.as_deref(), running, kind);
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
        installer_busy: system::installer_busy(),
        ordered_recently: spacing_holds(&history, now),
    };
    if let Err(why) = restart_now_check(&check) {
        logging::info(&format!("Restart now refused: {why}"));
        anyhow::bail!("{why}");
    }
    let mut history = history;
    history = record_order(&history, now, key.as_deref(), running.as_deref(), OrderKind::Immediate);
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

/// The resident root unit's thread: a tick every minute, for ever. A panic in a tick is caught and logged, and the loop goes
/// on: without it restarts would stop silently until the unit restarted.
pub fn run_root_loop() {
    let mut last_tick: Option<u64> = None;
    loop {
        let started = crate::schedule::now_epoch();
        let previous = last_tick;
        if let Err(panic) = std::panic::catch_unwind(|| root_tick(previous)) {
            let what = panic.downcast_ref::<&str>().map(|s| s.to_string()).or_else(|| panic.downcast_ref::<String>().cloned()).unwrap_or_default();
            crate::logging::error(&format!("the restart schedule tick panicked and will run again next minute: {what}"));
        }
        last_tick = Some(started);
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
        Schedule { restart_at, because: None, kernel: Some(KERNEL.into()), needed_since: NOW - 100, urgent: false, waiting: false, watched_since: Some(NOW - 100_000) }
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
        last_tick: Option<u64>,
        session_start: Option<u64>,
        boot_time: Option<u64>,
        scheduled: bool,
    }

    fn base() -> Case {
        Case { is_server: false, required: Some(true), signed_in: true, busy: false, history: History::default(), schedule: None, now: NOW, key: Some(KERNEL), last_tick: Some(NOW - 60), session_start: None, boot_time: Some(NOW - 100_000), scheduled: true }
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
            session_start: case.session_start,
            installer_busy: case.busy,
            history: &case.history,
            last_tick: case.last_tick,
            boot_time: case.boot_time,
            shutdown_scheduled: case.scheduled,
        })
    }

    fn saved(action: Action) -> Schedule {
        let Action::Save(saved) = action else { panic!("expected a schedule, got {action:?}") };
        saved
    }

    /// Orders given as countdowns (`+5`); `ordered` gives immediate ones, which is what an entry with no kind reads as.
    fn countdown(times: &[u64], key: &str) -> History {
        History { kinds: times.iter().map(|t| (*t, OrderKind::Countdown)).collect(), ..ordered(times, key) }
    }

    fn ordered(times: &[u64], key: &str) -> History {
        History { running_kernel: Some("6.8.0-40-generic".into()), orders: times.iter().map(|t| (*t, Some(key.to_string()))).collect(), ..History::default() }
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
                session_start: None,
                installer_busy: false,
                history: &History::default(),
                last_tick: Some(NOW),
                boot_time: None,
                shutdown_scheduled: false,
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

    fn session_counts(text: &str) -> bool {
        parse_session(text).is_some()
    }

    // ----- third review round: logind says when a person arrived; a cancelled order never happened -----

    #[test]
    fn the_parser_reads_when_a_session_began() {
        let text = "STATE=active\nTYPE=wayland\nCLASS=user\nREALTIME=1799990000123456\n";
        assert_eq!(parse_session(text), Some(Session { start: Some(1_799_990_000) }));
        assert_eq!(parse_session("STATE=active\nTYPE=x11\nCLASS=user\n"), Some(Session { start: None }), "no start: the ticks decide");
        assert_eq!(parse_session("STATE=active\nTYPE=x11\nCLASS=user\nREALTIME=soon\n"), Some(Session { start: None }));
        assert_eq!(parse_session("STATE=active\nTYPE=x11\nCLASS=user\nREALTIME=0\n"), Some(Session { start: None }));
    }

    #[test]
    fn the_newest_start_decides_and_an_unreadable_one_falls_back_to_the_ticks() {
        let at = |t| Session { start: Some(t) };
        assert_eq!(newest_session_start(&[at(10), at(30), at(20)]), Some(30), "on a shared desktop the latest arrival decides");
        assert_eq!(newest_session_start(&[at(10), Session { start: None }]), None);
        assert_eq!(newest_session_start(&[]), None);
    }

    #[test]
    fn signing_out_and_in_between_two_ticks_gives_a_new_hour() {
        // One session since long ago was there at the last tick; a new one began a minute ago and the old one is gone. No tick saw
        // nobody, but the newest start moved.
        let at = NOW + 300;
        let schedule = Schedule { watched_since: Some(at - 7200), ..schedule(at) };
        let new_session = Case { session_start: Some(NOW - 60), schedule: Some(schedule), ..base() };
        let hour = saved(run(&new_session));
        assert_eq!(hour.restart_at, NOW + 3600);
        assert!(hour.urgent);
    }

    #[test]
    fn a_second_person_signing_in_at_t_minus_10_gives_a_new_hour_but_not_a_new_hour_before_that() {
        let at = NOW + 300;
        let schedule = Schedule { watched_since: Some(at - 7200), ..schedule(at) };
        // At T-10 the second session starts: the stretch moves to it (saved on its own).
        let tenth = Case { now: at - 600, last_tick: Some(at - 660), session_start: Some(at - 600), schedule: Some(schedule), ..base() };
        let moved = saved(run(&tenth));
        assert_eq!(moved.watched_since, Some(at - 600));
        // At T-5 the order needs the hour's notice from the newest arrival: it has not had it.
        let fifth = Case { now: at - 300, last_tick: Some(at - 360), session_start: Some(at - 600), schedule: Some(moved), ..base() };
        assert!(matches!(run(&fifth), Action::Save(Schedule { urgent: true, .. })));
    }

    #[test]
    fn one_session_running_since_before_t_minus_60_is_ordered_at_t_minus_5() {
        let at = NOW + 300;
        let schedule = Schedule { watched_since: Some(at - 7200), ..schedule(at) };
        let case = Case { session_start: Some(at - 7200), schedule: Some(schedule), ..base() };
        assert_eq!(run(&case), Action::Order { immediate: false });
    }

    #[test]
    fn a_heartbeat_alone_does_not_carry_a_stretch_over_logind() {
        // Logind says the person arrived a minute ago, whatever the old stretch in the file says.
        let at = NOW + 300;
        let schedule = Schedule { watched_since: Some(at - 7200), ..schedule(at) };
        let case = Case { session_start: Some(NOW - 60), schedule: Some(schedule), ..base() };
        assert!(!matches!(run(&case), Action::Order { .. }));
    }

    #[test]
    fn a_missing_start_falls_back_to_the_tick_based_stretch() {
        let at = NOW + 300;
        let schedule = Schedule { watched_since: Some(at - 7200), ..schedule(at) };
        assert_eq!(run(&Case { session_start: None, schedule: Some(schedule), ..base() }), Action::Order { immediate: false });
    }

    #[test]
    fn a_package_manager_starting_during_the_five_minutes_cancels_the_order_and_it_never_happened() {
        let at = NOW + 240; // ordered a minute ago for T-5 = NOW-60
        let history = countdown(&[NOW - 60], KERNEL);
        let schedule = Schedule { watched_since: Some(at - 7200), ..schedule(at) };
        let busy = Case { busy: true, history: history.clone(), schedule: Some(schedule.clone()), ..base() };
        let Action::CancelOrder(put_back) = run(&busy) else { panic!("expected the order to be cancelled") };
        assert!(put_back.waiting);
        assert_eq!(put_back.restart_at, NOW + 300 + 600);
        // The order is struck from the history, so neither the spacing nor the guard counts it...
        let after = cancel_last_order(&history);
        assert!(after.orders.is_empty());
        assert!(!spacing_holds(&after, NOW));
        // ...and ten minutes on, with the installer done, the next order is not blocked.
        let later = Case { now: NOW + 600, last_tick: Some(NOW + 540), history: after, schedule: Some(put_back), ..base() };
        assert_eq!(run(&later), Action::Order { immediate: false });
    }

    #[test]
    fn only_a_countdown_of_this_boot_still_pending_in_systemd_is_cancelled() {
        let at = NOW + 240;
        let schedule = Schedule { watched_since: Some(at - 7200), ..schedule(at) };
        let cancels = |history: History, boot_time: Option<u64>, scheduled: bool| {
            matches!(run(&Case { busy: true, history, boot_time, scheduled, schedule: Some(schedule.clone()), ..base() }), Action::CancelOrder(_))
        };
        let boot = Some(NOW - 100_000);
        assert!(cancels(countdown(&[NOW - 60], KERNEL), boot, true), "the in-boot countdown cancel still works");
        assert!(!cancels(ordered(&[NOW - 60], KERNEL), boot, true), "an immediate order cannot be recalled");
        let mut restart_now = countdown(&[NOW - 60], KERNEL);
        restart_now.kinds = vec![(NOW - 60, OrderKind::Immediate)];
        assert!(!cancels(restart_now, boot, true), "nor can a person's Restart now");
        assert!(!cancels(countdown(&[NOW - 60], KERNEL), Some(NOW - 30), true), "a countdown from before this boot did not survive it");
        assert!(!cancels(countdown(&[NOW - 60], KERNEL), None, true), "an unreadable boot time cancels nothing");
        assert!(!cancels(countdown(&[NOW - 60], KERNEL), boot, false), "no scheduled file: nothing is pending in systemd");
        // An order that is not cancelled stays on record, so the spacing holds.
        let kept = Case { busy: true, history: ordered(&[NOW - 60], KERNEL), schedule: Some(schedule.clone()), ..base() };
        assert_eq!(run(&kept), Action::Nothing);
    }

    #[test]
    fn a_cancel_is_only_well_before_the_countdown_fires() {
        let at = NOW + 240;
        let schedule = Schedule { watched_since: Some(at - 7200), ..schedule(at) };
        let cancels = |age: u64| {
            let case = Case { busy: true, history: countdown(&[NOW - age], KERNEL), schedule: Some(schedule.clone()), ..base() };
            matches!(run(&case), Action::CancelOrder(_))
        };
        assert!(cancels(200), "200 s into the five minutes");
        assert!(!cancels(270), "270 s: too close to the countdown");
        assert!(!cancels(300));
        assert!(!cancels(330));
    }

    #[test]
    fn a_new_running_kernel_resets_the_loop_guard_never_the_spacing() {
        // An order 120 s ago under kernel a; b is running now and there is a new need.
        let given = record_order(&History::default(), NOW - 120, Some("a-next"), Some("a"), OrderKind::Immediate);
        let reset = reset_if_kernel_changed(&given, Some("b"));
        assert!(reset.orders.is_empty(), "the loop guard starts again");
        assert_eq!(reset.last_order_at, Some(NOW - 120), "the spacing does not");
        let due = Schedule { restart_at: NOW, ..nobody_watching(NOW) };
        let nobody = |now: u64| Case { now, last_tick: Some(now - 60), signed_in: false, history: reset.clone(), schedule: Some(Schedule { restart_at: now, ..due.clone() }), ..base() };
        assert_eq!(run(&nobody(NOW)), Action::Nothing, "nothing is ordered until 30 minutes after that order");
        assert_eq!(run(&nobody(NOW - 120 + 1799)), Action::Nothing);
        assert_eq!(run(&nobody(NOW - 120 + 1800)), Action::Order { immediate: true }, "after 30 minutes it is ordered");
        // Restart now is held back the same way, and allowed after.
        let check = |now: u64| restart_now_check(&RestartNow { ordered_recently: spacing_holds(&reset, now), ..fine() });
        assert!(check(NOW).is_err());
        assert!(check(NOW - 120 + 1800).is_ok());
    }

    #[test]
    fn a_history_file_from_before_last_order_at_still_holds_the_spacing() {
        let old_file = r#"{"running_kernel":"a","orders":[[1799999940,"k"]],"reported":false}"#;
        let history: History = serde_json::from_str(old_file).unwrap();
        assert_eq!(history.last_order_at, None);
        assert!(spacing_holds(&history, NOW));
        assert!(!spacing_holds(&history, NOW + 1800));
    }

    #[test]
    fn striking_a_cancelled_order_moves_last_order_at_to_the_one_before() {
        let history = countdown(&[NOW - 5000, NOW - 60], KERNEL);
        let with_at = History { last_order_at: Some(NOW - 60), ..history };
        assert_eq!(cancel_last_order(&with_at).last_order_at, Some(NOW - 5000));
        assert_eq!(cancel_last_order(&cancel_last_order(&with_at)).last_order_at, None);
    }

    #[test]
    fn an_entry_with_no_kind_reads_as_immediate() {
        let old_file = r#"{"running_kernel":"a","orders":[[1799999940,"k"]],"reported":false}"#;
        let history: History = serde_json::from_str(old_file).unwrap();
        assert!(history.kinds.is_empty());
        assert!(!may_cancel(&history, NOW, Some(NOW - 100_000), true));
    }

    #[test]
    fn btime_comes_out_of_proc_stat() {
        let stat = "cpu  1 2 3\nintr 5\nbtime 1799900000\nprocesses 99\n";
        assert_eq!(btime_from_stat(stat), Some(1_799_900_000));
        assert_eq!(btime_from_stat("cpu 1\n"), None);
        assert_eq!(btime_from_stat("btime soon\n"), None);
    }

    #[test]
    fn a_cancel_is_only_for_an_order_counting_down_and_only_while_busy() {
        let schedule = Schedule { watched_since: Some(NOW - 100_000), ..schedule(NOW + 240) };
        let old = Case { busy: true, history: countdown(&[NOW - 400], KERNEL), schedule: Some(schedule.clone()), ..base() };
        assert!(!matches!(run(&old), Action::CancelOrder(_)), "over six minutes on, it has landed or been cancelled");
        let idle = Case { busy: false, history: countdown(&[NOW - 60], KERNEL), schedule: Some(schedule), ..base() };
        assert!(!matches!(run(&idle), Action::CancelOrder(_)));
        let mut twice = countdown(&[NOW - 5000, NOW - 60], KERNEL);
        twice = cancel_last_order(&twice);
        assert_eq!(twice.orders.len(), 1, "only the newest is struck");
        assert_eq!(twice.kinds.len(), 1);
    }

    #[test]
    fn any_user_class_counts_and_greeter_manager_and_none_do_not() {
        for class in ["user", "user-early", "user-incomplete", "user-light", "user-future"] {
            assert!(session_counts(&format!("STATE=active\nTYPE=wayland\nCLASS={class}\n")), "{class}");
        }
        for class in ["greeter", "manager", "lock-screen", "background"] {
            assert!(!session_counts(&format!("STATE=active\nTYPE=wayland\nCLASS={class}\n")), "{class}");
        }
        assert!(!session_counts("STATE=active\nTYPE=wayland\n"), "a missing class counts for nothing");
    }

    // ----- second review round: the hour's notice counts from when the person arrived -----

    fn nobody_watching(restart_at: u64) -> Schedule {
        Schedule { watched_since: None, ..schedule(restart_at) }
    }

    #[test]
    fn somebody_who_signs_in_after_the_schedule_was_written_gets_a_new_hour() {
        // Written with nobody signed in (restart_at = then), and a person arrives before the order.
        let written = Schedule { restart_at: NOW, ..nobody_watching(NOW) };
        let arrived = Case { schedule: Some(written), ..base() };
        let hour = saved(run(&arrived));
        assert_eq!(hour.restart_at, NOW + 3600);
        assert!(hour.urgent);
        assert_eq!(hour.watched_since, Some(NOW), "their stretch starts now");
        assert_eq!(hour.needed_since, NOW - 100, "the anchor is kept");
    }

    #[test]
    fn booting_with_nobody_then_somebody_on_the_second_tick_gets_a_new_hour() {
        let first = run(&Case { signed_in: false, last_tick: None, ..base() });
        let written = saved(first);
        assert_eq!((written.restart_at, written.watched_since), (NOW, None));
        let second = Case { now: NOW + 60, last_tick: Some(NOW), schedule: Some(written), ..base() };
        let hour = saved(run(&second));
        assert_eq!(hour.restart_at, NOW + 60 + 3600);
    }

    #[test]
    fn signed_in_throughout_since_t_minus_60_is_ordered_at_t_minus_5() {
        let at = NOW + 300;
        let watched = Schedule { watched_since: Some(at - 3600), ..schedule(at) };
        assert_eq!(run(&Case { schedule: Some(watched), ..base() }), Action::Order { immediate: false });
        let too_late = Schedule { watched_since: Some(at - 3599), ..schedule(at) };
        assert!(matches!(run(&Case { schedule: Some(too_late), ..base() }), Action::Save(Schedule { urgent: true, .. })));
    }

    #[test]
    fn signing_out_and_back_in_at_t_minus_10_starts_a_new_stretch_and_a_new_hour() {
        let at = NOW + 600;
        let watching = Schedule { watched_since: Some(at - 7200), ..schedule(at) };
        // A tick with nobody signed in clears the stretch...
        let out = saved(run(&Case { signed_in: false, schedule: Some(watching), ..base() }));
        assert_eq!(out.watched_since, None);
        // ...the next with somebody starts a new one, and with nothing else to do that is saved on its own...
        let back = saved(run(&Case { now: NOW + 60, last_tick: Some(NOW), schedule: Some(out), ..base() }));
        assert_eq!(back.watched_since, Some(NOW + 60));
        // ...so at T-5 there has been no notice, and the hour starts then.
        let due = Case { now: at - 300, last_tick: Some(at - 360), schedule: Some(back), ..base() };
        let hour = saved(run(&due));
        assert_eq!((hour.restart_at, hour.urgent), (at - 300 + 3600, true));
    }

    #[test]
    fn a_stretch_is_started_once_and_not_rewritten_every_tick() {
        let watched = Schedule { watched_since: Some(NOW - 50), ..regular(NOW + 4 * 3600) };
        assert_eq!(run(&Case { schedule: Some(watched), ..base() }), Action::Nothing);
    }

    #[test]
    fn a_put_back_carries_the_stretch() {
        let at = NOW + 300;
        let watching = Schedule { watched_since: Some(at - 7200), ..schedule(at) };
        let put_back = saved(run(&Case { busy: true, schedule: Some(watching), ..base() }));
        assert!(put_back.waiting);
        assert_eq!(put_back.watched_since, Some(at - 7200));
    }

    #[test]
    fn restart_now_obeys_the_thirty_minute_spacing_including_three_requests_in_ten_minutes() {
        assert!(restart_now_check(&RestartNow { ordered_recently: true, ..fine() }).unwrap_err().contains("30 minutes"));
        // The first goes through and is recorded; the second and third, within ten minutes, are refused and order nothing.
        let mut history = History::default();
        let mut allowed = Vec::new();
        for minute in [0u64, 4, 9] {
            let now = NOW + minute * 60;
            let ok = restart_now_check(&RestartNow { ordered_recently: spacing_holds(&history, now), ..fine() }).is_ok();
            allowed.push(ok);
            if ok {
                history = record_order(&history, now, Some(KERNEL), None, OrderKind::Immediate);
            }
        }
        assert_eq!(allowed, [true, false, false]);
        assert_eq!(history.orders.len(), 1);
        assert!(!spacing_holds(&history, NOW + 30 * 60), "thirty minutes on, it is allowed again");
    }

    #[test]
    fn the_login_screen_is_not_a_person() {
        let greeter = "UID=120\nUSER=gdm\nSTATE=active\nTYPE=wayland\nCLASS=greeter\n";
        assert!(!session_counts(greeter));
        assert!(!session_counts("STATE=online\nTYPE=x11\nCLASS=greeter\n"));
        assert!(!session_counts("STATE=active\nTYPE=wayland\n"), "no class is not a user");
        assert!(session_counts("STATE=active\nTYPE=wayland\nCLASS=user\n"));
    }

    // ----- review round: holds, wake gaps, the anchor, logind -----

    #[test]
    fn nobody_signed_in_still_waits_for_the_package_manager() {
        let due = Case { signed_in: false, busy: true, schedule: Some(schedule(NOW)), ..base() };
        let put_back = saved(run(&due));
        assert!(put_back.waiting);
        assert_eq!(put_back.restart_at, NOW + 300 + 600, "put back ten minutes, not `shutdown -r now` under a running dpkg");
    }

    #[test]
    fn nobody_signed_in_still_keeps_thirty_minutes_between_orders() {
        let due = Case { signed_in: false, history: ordered(&[NOW - 360], KERNEL), schedule: Some(nobody_watching(NOW - 360)), ..base() };
        assert_eq!(run(&due), Action::Nothing, "a restart that did not boot the new kernel is not repeated every six minutes");
        let later = Case { signed_in: false, history: ordered(&[NOW - 1800], KERNEL), schedule: Some(schedule(NOW)), ..base() };
        assert_eq!(run(&later), Action::Order { immediate: true });
    }

    #[test]
    fn a_new_schedule_for_nobody_is_written_not_ordered_in_the_same_tick() {
        assert!(matches!(run(&Case { signed_in: false, busy: true, ..base() }), Action::Save(_)));
    }

    #[test]
    fn waking_inside_the_last_hour_gets_the_hours_notice() {
        let mut open = regular(NOW + 1800);
        open.needed_since = NOW - 3 * DAY;
        let woke = Case { last_tick: Some(NOW - 3 * 3600), schedule: Some(open.clone()), ..base() };
        let again = saved(run(&woke));
        assert_eq!(again.restart_at, NOW + 3600);
        assert!(again.urgent);
        assert_eq!(again.needed_since, NOW - 3 * DAY, "the anchor is kept");
        // Booted (no previous tick): the same.
        assert!(matches!(run(&Case { last_tick: None, schedule: Some(open.clone()), ..base() }), Action::Save(_)));
        // A gap of exactly five minutes is not a gap; nobody signed in is not warned either; and more than an hour away is left alone.
        assert_eq!(run(&Case { last_tick: Some(NOW - 300), schedule: Some(open.clone()), ..base() }), Action::Nothing);
        assert!(!matches!(run(&Case { last_tick: Some(NOW - 3 * 3600), signed_in: false, schedule: Some(open), ..base() }), Action::Save(Schedule { urgent: true, .. })));
        assert_eq!(run(&Case { last_tick: None, schedule: Some(regular(NOW + 2 * 3600)), ..base() }), Action::Nothing);
    }

    #[test]
    fn the_loop_guard_keeps_the_anchor_and_a_schedule_after_it_lifts_starts_from_it() {
        let mut kept = ordered(&[NOW - 7200, NOW - 5400, NOW - 3600], KERNEL);
        kept.needed_key = Some(KERNEL.into());
        kept.needed_since = Some(NOW - 8 * DAY);
        // Stopping removes only the file.
        let stopped = Case { history: History { reported: true, ..kept.clone() }, schedule: Some(schedule(NOW)), ..base() };
        assert_eq!(run(&stopped), Action::Stop);
        // A day on, the guard has lifted: the new schedule is urgent from the old anchor, not regular from now.
        let lifted = Case { now: NOW + LOOP_WINDOW + 1, history: kept.clone(), last_tick: Some(NOW + LOOP_WINDOW - 59), ..base() };
        let new = saved(run(&lifted));
        assert_eq!(new.needed_since, NOW - 8 * DAY);
        assert!(new.urgent);
        // Another kernel starts again; a need that cleared forgets it.
        assert_eq!(saved(run(&Case { key: Some("6.8.0-60-generic"), history: kept.clone(), ..base() })).needed_since, NOW);
        assert_eq!(run(&Case { required: Some(false), history: kept, ..base() }), Action::Delete, "the anchor goes with the need");
    }

    #[test]
    fn a_reset_for_a_new_running_kernel_keeps_the_anchor() {
        let history = History { running_kernel: Some("a".into()), needed_key: Some("k".into()), needed_since: Some(5), ..History::default() };
        let next = reset_if_kernel_changed(&history, Some("b"));
        assert_eq!((next.needed_key.as_deref(), next.needed_since), (Some("k"), Some(5)));
    }

    #[test]
    fn a_live_graphical_logind_session_counts_as_signed_in() {
        let live = "# This is private data.\nUID=1000\nUSER=sam\nSTATE=active\nTYPE=wayland\nCLASS=user\n";
        assert!(session_counts(live));
        assert!(session_counts("STATE=online\nTYPE=x11\nCLASS=user\n"));
        assert!(!session_counts("STATE=closing\nTYPE=x11\nCLASS=user\n"), "closing is on its way out");
        assert!(!session_counts("STATE=active\nTYPE=tty\n"), "a text login is nobody at the screen");
        assert!(!session_counts("STATE=active\nTYPE=unspecified\n"));
        assert!(!session_counts("STATE=active\n"));
        assert!(!session_counts(""));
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
        assert_eq!(run(&Case { history: reported, schedule: Some(schedule(NOW)), ..base() }), Action::Stop, "the file goes, the anchor stays");
    }

    #[test]
    fn orders_for_another_kernel_or_older_than_a_day_do_not_count() {
        let mut history = ordered(&[NOW - 7200, NOW - 90_000], KERNEL);
        history.orders.push((NOW - 5400, Some("6.5.0-1-generic".into())));
        assert!(matches!(run(&Case { history, ..base() }), Action::Save(_)));
    }

    #[test]
    fn a_new_running_kernel_clears_the_history() {
        let history = History { running_kernel: Some("6.8.0-40-generic".into()), orders: vec![(NOW, None)], reported: true, ..History::default() };
        assert_eq!(reset_if_kernel_changed(&history, Some("6.8.0-40-generic")), history);
        let cleared = reset_if_kernel_changed(&history, Some("6.8.0-52-generic"));
        assert!(cleared.orders.is_empty() && !cleared.reported);
    }

    #[test]
    fn recording_an_order_keeps_a_day_of_them() {
        let history = History { running_kernel: Some("a".into()), orders: vec![(NOW - 100_000, None)], ..History::default() };
        let next = record_order(&history, NOW, Some("k"), Some("a"), OrderKind::Countdown);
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
        RestartNow { is_server: false, restart_required: Some(true), schedule_exists: true, looping: false, installer_busy: false, ordered_recently: false }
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
        assert!(restart_now_check(&RestartNow { installer_busy: true, ..fine() }).unwrap_err().contains("installing"));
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
        for name in ["apt-get\n", "dpkg\n", "unattended-upgr\n", "apt\n", "dnf\n", "yum\n", "rpm\n", "packagekitd\n"] {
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
