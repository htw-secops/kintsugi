//! Chrome and Edge with an open known-exploited vulnerability (KEV): get the fixed version onto the PC, and make the
//! person restart the browser when the update is on disk but the running browser is still the old one.
//!
//! **This file is platform-neutral and is the same in all three agents** (`clients/*/src/browser_updates.rs`, byte for
//! byte but for [`log`]). It depends only on `std`, `serde`, `serde_json` and `anyhow`. Everything that touches a PC
//! (finding installs, the running version, starting an updater, the prompt, the state directory) is the platform's own
//! file (`browser_probe.rs` and the tray's prompt on Windows). Change one, change all three.
//!
//! **Server contract** (this file is the agent's half; the route is the server's). After each hourly check-in the
//! service sends `POST {server}/api/browser-updates` over the same mutual-TLS client as `POST /api/security-agents`, body
//! [`plan_request_body`] = `{"serialNumber":"<this host's serial>"}`, and reads (snake_case, [`parse_plan_response`]):
//!
//! ```json
//! {"browsers":[{"app":"chrome","fixed_version":"131.0.6778.108","cves":["CVE-2026-0001"]}]}
//! ```
//!
//! `app` is `chrome` or `edge`, anything else is ignored. `fixed_version` is 2 to 4 numeric parts or the entry is dropped.
//! `cves` (at most 50) must match `^CVE-[0-9]{4}-[0-9]{4,7}$` or are dropped; they only appear in the prompt text and
//! never reach a command line. At most 4 entries are read, one per browser. **Fail open**: a failed request or an
//! empty list does nothing, and nothing the server did not list is ever acted on.
//!
//! **What happens per install** ([`decide`], pure, over an [`Install`] the platform describes):
//! - on disk older than fixed (not downloaded): [`Verdict::RunUpdater`], the browser's own updater with
//!   [`UPDATER_ARGS`], at most once per [`UPDATER_COOLDOWN_SECS`] per updater ([`due_updaters`]). A per-user install's
//!   updater must run as that person ([`Scope::User`]), never as the privileged account against its own profile;
//! - on disk at or above fixed and a running process older than fixed: [`Verdict::Relaunch`];
//! - anything else: nothing. A version that cannot be parsed is [`Verdict::Unparseable`]: nothing is done and it is
//!   logged. Versions are compared as numbers part by part ([`compare`]), never as text.
//!
//! **The relaunch cycle.** The first time a relaunch became pending is kept ([`Cycle::required_at`]). From it: reminders
//! at most every [`REMINDER_SECS`], a final warning in the last [`FINAL_WARNING_SECS`], a countdown of
//! [`COUNTDOWN_SECS`] at the deadline [`DEADLINE_SECS`] (three days), then the relaunch. A snooze never goes past the
//! start of the final warning. A deadline that arrives while the person is presenting moves once by [`CALL_GRACE_SECS`].
//! A relaunch is ordered only after a countdown was shown and has run, so a laptop that slept through the deadline gets
//! a fresh one. [`answer_with`] handles the tray's request; a request is **a prompt, never an instruction**: honoured
//! only while a cycle is open and it carries no parameters (the cycle, not the request, says which browsers).
//! The platform shows the words ("the browser will close and reopen, and your tabs are restored"), closes the browser
//! gracefully and reopens it with its session restored: never a kill.

use std::collections::{BTreeMap, HashSet};
use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};

/// The one line that differs between the agents: where a log message goes.
fn log(message: &str) {
    crate::logging::info(message)
}

// -------------------------------------------------------------------------------------------------
// Constants
// -------------------------------------------------------------------------------------------------

/// The server sends at most this many entries and this many CVE ids per entry; the rest is ignored.
pub const MAX_ENTRIES: usize = 4;
pub const MAX_CVES: usize = 50;
/// How many CVE ids a prompt names.
pub const SHOWN_CVES: usize = 5;

/// An updater is not started again within this long. A little under an hour, so an hourly pass that runs a few minutes
/// early still starts it.
pub const UPDATER_COOLDOWN_SECS: i64 = 55 * 60;

/// How many times an updater is started for one (browser, fixed version) before it is left alone: about six hours of hourly
/// passes. A host the updater cannot bring to that version (the server's version is parsed from free text and can name a
/// build this host never gets) would otherwise run it every hour for ever. A new fixed version, or a plan that no longer
/// names the browser, starts the count afresh.
pub const MAX_UPDATER_ATTEMPTS: u32 = 6;
/// The arguments both browsers' updaters get: update everything now, as the scheduled task would.
pub const UPDATER_ARGS: [&str; 3] = ["/ua", "/installsource", "scheduler"];
/// A plan older than this is not acted on (the server has not been reachable for two days).
pub const PLAN_MAX_AGE_SECS: i64 = 48 * 60 * 60;

pub const HOUR: i64 = 3600;
/// How long after it first became pending a relaunch is forced.
pub const DEADLINE_SECS: i64 = 3 * 24 * HOUR;
/// The last stretch before the deadline, with its own warning.
pub const FINAL_WARNING_SECS: i64 = HOUR;
/// The countdown at the deadline, which cannot be put away.
pub const COUNTDOWN_SECS: i64 = 5 * 60;
/// The least time between two reminders nobody answered.
pub const REMINDER_SECS: i64 = HOUR;
/// Extra time given once when the deadline arrives while the person is presenting.
pub const CALL_GRACE_SECS: i64 = 30 * 60;
/// Scans that find nothing pending, in a row, before a cycle ends (one bad read must not restart a deadline).
pub const CLEAR_SCANS: u32 = 2;
/// A relaunch is not ordered again within this long: the tray is still closing and starting the browser.
pub const ORDER_REPEAT_SECS: i64 = 10 * 60;
/// A countdown handed out this recently is "still being shown"; older, and the PC slept or the tray was away.
pub const COUNTDOWN_FRESH_SECS: i64 = 3 * 60;
/// Quiet hours for "Tonight", in device local minutes: 22:00 to 05:00.
const QUIET_START: u32 = 22 * 60;
const QUIET_END: u32 = 5 * 60;

// -------------------------------------------------------------------------------------------------
// The plan
// -------------------------------------------------------------------------------------------------

/// A browser this feature acts on. Nothing else is ever listed or acted on.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum App {
    Chrome,
    Edge,
}

impl App {
    pub const ALL: [App; 2] = [App::Chrome, App::Edge];

    /// `chrome` or `edge`: the word on the wire.
    pub fn parse(text: &str) -> Option<Self> {
        match text {
            "chrome" => Some(App::Chrome),
            "edge" => Some(App::Edge),
            _ => None,
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            App::Chrome => "chrome",
            App::Edge => "edge",
        }
    }

    /// The name people know it by, for prompt text.
    pub fn display_name(self) -> &'static str {
        match self {
            App::Chrome => "Google Chrome",
            App::Edge => "Microsoft Edge",
        }
    }
}

/// One thing the server listed: the browser, the version that fixes it, and CVE ids for the prompt text.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct Entry {
    pub app: App,
    pub fixed_version: String,
    pub cves: Vec<String>,
}

#[derive(Deserialize)]
struct RawEntry {
    app: String,
    fixed_version: String,
    #[serde(default)]
    cves: Vec<serde_json::Value>,
}

#[derive(Deserialize)]
struct RawResponse {
    #[serde(default)]
    browsers: Vec<serde_json::Value>,
}

/// The request body: `{"serialNumber":"..."}`.
pub fn plan_request_body(serial_number: &str) -> String {
    serde_json::json!({ "serialNumber": serial_number }).to_string()
}

/// The safe entries of the server's JSON answer. An answer that is not JSON of that shape is an error (and the caller does
/// nothing); an entry that is not valid is dropped on its own.
pub fn parse_plan_response(body: &str) -> anyhow::Result<Vec<Entry>> {
    let response: RawResponse = serde_json::from_str(body)?;
    Ok(parse_plan(&response.browsers))
}

/// `CVE-` four digits, a dash, four to seven digits.
pub fn is_cve_id(text: &str) -> bool {
    let Some(rest) = text.strip_prefix("CVE-") else { return false };
    let Some((year, number)) = rest.split_once('-') else { return false };
    year.len() == 4 && (4..=7).contains(&number.len()) && year.bytes().chain(number.bytes()).all(|b| b.is_ascii_digit())
}

fn parse_entry(value: &serde_json::Value) -> Option<Entry> {
    let raw: RawEntry = serde_json::from_value(value.clone()).ok()?;
    let app = App::parse(&raw.app)?;
    parse_version(&raw.fixed_version)?;
    let cves = raw.cves.iter().take(MAX_CVES).filter_map(|v| v.as_str()).filter(|c| is_cve_id(c)).map(str::to_string).collect();
    Some(Entry { app, fixed_version: raw.fixed_version.trim().to_string(), cves })
}

/// The safe entries of the server's list: the first [`MAX_ENTRIES`], one per browser, each bad one dropped on its own.
pub fn parse_plan(values: &[serde_json::Value]) -> Vec<Entry> {
    let mut plan: Vec<Entry> = Vec::new();
    for value in values.iter().take(MAX_ENTRIES) {
        match parse_entry(value) {
            Some(entry) if !plan.iter().any(|e| e.app == entry.app) => plan.push(entry),
            Some(_) => {}
            None => log("ignoring a browser update entry that is not chrome or edge with a numeric fixed version"),
        }
    }
    plan
}

// -------------------------------------------------------------------------------------------------
// Versions
// -------------------------------------------------------------------------------------------------

/// 2 to 4 numeric parts (`131.0.6778.108`), each at most nine digits. Anything else is `None`: never compared as text.
pub fn parse_version(text: &str) -> Option<Vec<u32>> {
    let parts: Option<Vec<u32>> = text
        .trim()
        .split('.')
        .map(|part| (!part.is_empty() && part.len() <= 9 && part.bytes().all(|b| b.is_ascii_digit())).then(|| part.parse().ok()).flatten())
        .collect();
    parts.filter(|parts| (2..=4).contains(&parts.len()))
}

/// Part by part, a missing part counting as 0 (`131.0` equals `131.0.0.0`).
pub fn compare(a: &[u32], b: &[u32]) -> std::cmp::Ordering {
    (0..a.len().max(b.len())).map(|i| a.get(i).unwrap_or(&0).cmp(b.get(i).unwrap_or(&0))).find(|o| o.is_ne()).unwrap_or(std::cmp::Ordering::Equal)
}

// -------------------------------------------------------------------------------------------------
// One install, and what it needs
// -------------------------------------------------------------------------------------------------

/// Whose install it is: the whole PC's, or one person's.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Scope {
    Machine,
    /// One person's own install; their updater must be started as them. `profile` is their home folder.
    User { profile: PathBuf },
}

/// What the platform found about one install of a browser.
#[derive(Debug, Clone)]
pub struct Install {
    pub app: App,
    pub scope: Scope,
    /// The folder the install lives in, for display and as the platform's own handle.
    pub dir: PathBuf,
    /// The browser's own updater for this scope, when one was found.
    pub updater: Option<PathBuf>,
    /// The newest version on disk.
    pub disk: String,
    /// The versions of this install's processes that are running now. Empty when nothing runs or none could be read.
    pub running: Vec<String>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Verdict {
    NoAction,
    /// The fixed version is on disk but an older one is still running.
    Relaunch,
    /// The fixed version is not on disk: the browser's own updater should fetch it.
    RunUpdater,
    /// A version that is not 2 to 4 numbers: nothing is done.
    Unparseable,
}

/// What one install needs. Pure: no file, process or clock. A running version that cannot be read or parsed does not
/// count as old, so nobody is prompted on a guess.
pub fn decide(disk: &str, running: &[String], fixed: &str) -> Verdict {
    let (Some(disk), Some(fixed)) = (parse_version(disk), parse_version(fixed)) else { return Verdict::Unparseable };
    if compare(&disk, &fixed).is_lt() {
        return Verdict::RunUpdater;
    }
    if running.iter().filter_map(|version| parse_version(version)).any(|version| compare(&version, &fixed).is_lt()) {
        Verdict::Relaunch
    } else {
        Verdict::NoAction
    }
}

/// An updater to start: which, and in whose context. `key` is what the cool-down is kept under.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UpdaterRun {
    pub key: String,
    pub app: App,
    /// What the plan wanted when this was listed, so attempts are counted per (browser, fixed version).
    pub fixed_version: String,
    pub scope: Scope,
    pub updater: PathBuf,
}

/// What a pass found.
#[derive(Debug, Default)]
pub struct Scan {
    /// Browsers with a relaunch pending, in plan order.
    pub relaunch: Vec<App>,
    pub updaters: Vec<UpdaterRun>,
    /// What was left alone and why, for the log.
    pub notes: Vec<String>,
}

fn lower(path: &Path) -> String {
    path.to_string_lossy().to_lowercase()
}

fn scope_word(scope: &Scope) -> &'static str {
    match scope {
        Scope::Machine => "machine install",
        Scope::User { .. } => "per-user install",
    }
}

/// [`decide`] for every install against every plan entry. Pure. One updater serves every install of its scope, so it is
/// listed once.
pub fn evaluate(installs: &[Install], plan: &[Entry]) -> Scan {
    let mut scan = Scan::default();
    for entry in plan {
        for install in installs.iter().filter(|install| install.app == entry.app) {
            let what = format!("{} {} ({} on disk)", install.app.display_name(), scope_word(&install.scope), install.disk);
            match decide(&install.disk, &install.running, &entry.fixed_version) {
                Verdict::NoAction => {}
                Verdict::Relaunch if !scan.relaunch.contains(&entry.app) => scan.relaunch.push(entry.app),
                Verdict::Relaunch => {}
                Verdict::RunUpdater => match &install.updater {
                    Some(updater) => {
                        let key = format!("{}|{}", entry.app.as_str(), lower(updater));
                        if !scan.updaters.iter().any(|run| run.key == key) {
                            scan.updaters.push(UpdaterRun { key, app: entry.app, fixed_version: entry.fixed_version.clone(), scope: install.scope.clone(), updater: updater.clone() });
                        }
                    }
                    None => scan.notes.push(format!("{what} is below {} and no updater was found; nothing to start", entry.fixed_version)),
                },
                Verdict::Unparseable => scan.notes.push(format!("{what}: a version could not be read, so nothing is done")),
            }
        }
    }
    scan
}

/// The updaters not started within [`UPDATER_COOLDOWN_SECS`]. A stamp from the future (the clock was ahead) has expired.
pub fn due_updaters<'a>(runs: &'a [UpdaterRun], started: &BTreeMap<String, i64>, now: i64) -> Vec<&'a UpdaterRun> {
    runs.iter().filter(|run| started.get(&run.key).is_none_or(|at| !(0..UPDATER_COOLDOWN_SECS).contains(&(now - at)))).collect()
}

// -------------------------------------------------------------------------------------------------
// The relaunch cycle: when it began, what is owed, what the person is shown
// -------------------------------------------------------------------------------------------------

/// What a person can answer a reminder with, besides "Relaunch now".
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum Snooze {
    OneHour,
    FourHours,
    /// Until quiet hours open, or, inside them, until they close.
    Tonight,
}

impl Snooze {
    pub const ALL: [Snooze; 3] = [Snooze::OneHour, Snooze::FourHours, Snooze::Tonight];

    pub fn as_str(self) -> &'static str {
        match self {
            Snooze::OneHour => "1h",
            Snooze::FourHours => "4h",
            Snooze::Tonight => "tonight",
        }
    }

    pub fn parse(text: &str) -> Option<Self> {
        Self::ALL.into_iter().find(|choice| choice.as_str() == text)
    }
}

/// What the tray asks. The body on the wire is [`request_body`]; nothing else is read.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Command {
    /// "Is there anything to show me?"
    Poll,
    RelaunchNow,
    Snooze(Snooze),
}

/// `"<word>"` or `"<word> presenting"` (the person has a full-screen app or is presenting).
pub fn request_body(command: Command, presenting: bool) -> String {
    let word = match command {
        Command::Poll => "poll".to_string(),
        Command::RelaunchNow => "relaunch-now".to_string(),
        Command::Snooze(choice) => format!("snooze-{}", choice.as_str()),
    };
    if presenting {
        format!("{word} presenting")
    } else {
        word
    }
}

/// The inverse of [`request_body`]. Anything that is not exactly one of the words is `None`.
pub fn parse_request(body: &str) -> Option<(Command, bool)> {
    let mut words = body.split_whitespace();
    let command = match words.next()? {
        "poll" => Command::Poll,
        "relaunch-now" => Command::RelaunchNow,
        other => Command::Snooze(Snooze::parse(other.strip_prefix("snooze-")?)?),
    };
    let presenting = match words.next() {
        None => false,
        Some("presenting") => true,
        Some(_) => return None,
    };
    words.next().is_none().then_some((command, presenting))
}

/// The screen the tray should show.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "view", rename_all = "snake_case")]
pub enum View {
    #[default]
    None,
    /// The reminder, with the snooze choices (`"1h"`, `"4h"`, `"tonight"`).
    Notify { snoozes: Vec<String> },
    FinalWarning { restart_at: i64 },
    Countdown { restart_at: i64 },
}

/// One relaunch cycle for every pending browser: it began when the first one became pending.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
pub struct Cycle {
    /// When a relaunch first became pending: the start of the deadline. Kept in the state file.
    pub required_at: i64,
    pub apps: Vec<App>,
    snoozed_until: Option<i64>,
    last_notified_at: Option<i64>,
    call_grace_used: bool,
    late_seconds: i64,
    seen: bool,
    /// When the countdown in front of the person began, and when it was last handed to a tray.
    countdown_from: Option<i64>,
    countdown_last: Option<i64>,
    /// When a relaunch was last ordered.
    ordered_at: Option<i64>,
}

/// What the schedule says to do now.
#[derive(Debug, Clone, PartialEq, Eq)]
enum Step {
    Nothing,
    Notify,
    FinalWarning(i64),
    Countdown(i64),
    Relaunch,
}

impl Cycle {
    pub fn new(now: i64) -> Self {
        Self {
            required_at: now,
            apps: Vec::new(),
            snoozed_until: None,
            last_notified_at: None,
            call_grace_used: false,
            late_seconds: 0,
            seen: false,
            countdown_from: None,
            countdown_last: None,
            ordered_at: None,
        }
    }

    /// When the relaunch is due: [`DEADLINE_SECS`] after it became pending, plus a grace if one was used.
    pub fn deadline(&self) -> i64 {
        self.required_at + DEADLINE_SECS + self.late_seconds + if self.call_grace_used { CALL_GRACE_SECS } else { 0 }
    }

    fn ordered_recently(&self, now: i64) -> bool {
        self.ordered_at.is_some_and(|at| (0..ORDER_REPEAT_SECS).contains(&(now - at)))
    }

    fn countdown_fresh(&self, now: i64) -> bool {
        self.countdown_last.is_some_and(|last| (0..=COUNTDOWN_FRESH_SECS).contains(&(now - last)))
    }

    /// Notes that a countdown is being handed out now; it starts over if the last one is stale (the PC slept).
    fn show_countdown(&mut self, now: i64) {
        if !self.countdown_fresh(now) {
            self.countdown_from = Some(now);
        }
        self.countdown_last = Some(now);
    }

    /// The schedule, one step. `presenting`: the person is presenting or has a full-screen app.
    fn step(&mut self, now: i64, presenting: bool) -> Step {
        let mut due = self.deadline();
        // First seen past its deadline (a restored state, an agent started late): it has had no warning, so it gets a
        // fresh final warning first.
        if !self.seen {
            self.seen = true;
            if now >= due {
                self.late_seconds += now + FINAL_WARNING_SECS - due;
                due = self.deadline();
            }
        }
        // Once: the deadline arrived while presenting. The grace counts from now when that is later.
        if now >= due && presenting && !self.call_grace_used {
            self.call_grace_used = true;
            self.late_seconds += now - due;
            due = self.deadline();
        }
        if now >= due + COUNTDOWN_SECS {
            // A relaunch needs a countdown that was shown and has run, and a tray still there.
            let served = self.countdown_from.is_some_and(|from| now - from >= COUNTDOWN_SECS) && self.countdown_fresh(now);
            return if served && !self.ordered_recently(now) {
                self.ordered_at = Some(now);
                Step::Relaunch
            } else if served {
                Step::Nothing
            } else {
                self.show_countdown(now);
                Step::Countdown(self.countdown_from.unwrap_or(now) + COUNTDOWN_SECS)
            };
        }
        if now >= due {
            self.show_countdown(now);
            return Step::Countdown(due + COUNTDOWN_SECS);
        }
        if now >= due - FINAL_WARNING_SECS {
            return Step::FinalWarning(due);
        }
        if self.snoozed_until.is_some_and(|until| until > now) || self.last_notified_at.is_some_and(|at| now - at < REMINDER_SECS) {
            return Step::Nothing;
        }
        self.last_notified_at = Some(now);
        Step::Notify
    }

    /// The person chose to be reminded later: never later than the start of the final warning. Returns when.
    fn snooze(&mut self, choice: Snooze, now: i64, local_minute_of_day: u32) -> i64 {
        let wanted = now
            + match choice {
                Snooze::OneHour => HOUR,
                Snooze::FourHours => 4 * HOUR,
                Snooze::Tonight => {
                    let minute = local_minute_of_day % 1440;
                    let inside = minute >= QUIET_START || minute < QUIET_END;
                    let target = if inside { QUIET_END } else { QUIET_START };
                    i64::from((target + 1440 - minute) % 1440) * 60
                }
            };
        let until = wanted.min(self.deadline() - FINAL_WARNING_SECS).max(now);
        self.snoozed_until = Some(until);
        until
    }
}

/// Everything kept between passes. The platform stores it as JSON in its state directory (`browser-updates.json`).
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct Saved {
    pub plan: Vec<Entry>,
    pub plan_at: i64,
    pub cycle: Option<Cycle>,
    pub clear_scans: u32,
    pub updater_started: BTreeMap<String, i64>,
    /// Updater starts per "<app>|<fixed version>", see [`MAX_UPDATER_ATTEMPTS`].
    pub updater_attempts: BTreeMap<String, u32>,
    pub scanned_at: i64,
}

impl Saved {
    /// What is on disk, or nothing when it is missing or unreadable.
    pub fn load(path: &Path) -> Self {
        std::fs::read_to_string(path).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default()
    }

    pub fn save(&self, path: &Path) {
        if let Err(err) = serde_json::to_string(self).map_err(std::io::Error::other).and_then(|text| std::fs::write(path, text)) {
            log(&format!("could not save the browser update state: {err}"));
        }
    }

    fn attempt_key(app: App, fixed_version: &str) -> String {
        format!("{}|{fixed_version}", app.as_str())
    }

    /// The updaters to start now: past the cool-down and under [`MAX_UPDATER_ATTEMPTS`].
    pub fn updaters_due<'a>(&self, runs: &'a [UpdaterRun], now: i64) -> Vec<&'a UpdaterRun> {
        due_updaters(runs, &self.updater_started, now)
            .into_iter()
            .filter(|run| self.updater_attempts.get(&Self::attempt_key(run.app, &run.fixed_version)).copied().unwrap_or(0) < MAX_UPDATER_ATTEMPTS)
            .collect()
    }

    /// Records a start for the cool-down and the cap, and says so when it was the last one allowed.
    pub fn note_updater_started(&mut self, run: &UpdaterRun, now: i64) {
        self.updater_started.insert(run.key.clone(), now);
        let attempts = self.updater_attempts.entry(Self::attempt_key(run.app, &run.fixed_version)).or_insert(0);
        *attempts += 1;
        if *attempts == MAX_UPDATER_ATTEMPTS {
            log(&format!(
                "the {} updater has been started {MAX_UPDATER_ATTEMPTS} times and the install is still below {}; it is not started again for this version (the version may be one this host never gets)",
                run.app.display_name(),
                run.fixed_version
            ));
        }
    }

    /// Takes a fresh plan from the server. An empty one ends the cycle at once.
    pub fn set_plan(&mut self, plan: Vec<Entry>, now: i64) {
        let wanted: Vec<String> = plan.iter().map(|entry| Self::attempt_key(entry.app, &entry.fixed_version)).collect();
        self.updater_attempts.retain(|key, _| wanted.contains(key));
        self.plan = plan;
        self.plan_at = now;
        if self.plan.is_empty() {
            self.cycle = None;
        }
    }

    /// The plan to act on: the saved one unless it is older than [`PLAN_MAX_AGE_SECS`].
    pub fn active_plan(&self, now: i64) -> &[Entry] {
        if now - self.plan_at <= PLAN_MAX_AGE_SECS {
            &self.plan
        } else {
            &[]
        }
    }

    /// Records a pass: opens the cycle the first time something is pending (that moment is the start of the deadline) and
    /// ends it after [`CLEAR_SCANS`] clear scans. With the prompt switched off there is no cycle at all, so switching it
    /// on later starts a deadline then, not one already days old.
    pub fn apply_scan(&mut self, pending: &[App], now: i64, prompts_enabled: bool) {
        self.scanned_at = now;
        if !prompts_enabled {
            self.cycle = None;
            self.clear_scans = 0;
        } else if pending.is_empty() {
            self.clear_scans += 1;
            if self.clear_scans >= CLEAR_SCANS {
                self.cycle = None;
            }
        } else {
            self.clear_scans = 0;
            self.cycle.get_or_insert_with(|| Cycle::new(now)).apps = pending.to_vec();
        }
    }
}

/// What the service answers a tray: what to show, which browsers and CVEs it is about, and which browsers to relaunch now.
#[derive(Debug, Clone, Default, PartialEq, Eq, Serialize, Deserialize)]
pub struct BrowserReply {
    #[serde(default)]
    pub view: View,
    /// `chrome` / `edge`, for the words.
    #[serde(default)]
    pub apps: Vec<String>,
    #[serde(default)]
    pub cves: Vec<String>,
    /// Browsers the tray should close and reopen now. Only ever a browser of the open cycle.
    #[serde(default)]
    pub relaunch: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub message: Option<String>,
}

/// Handles one request against the saved cycle: nothing unless a cycle is open. A poll advances the schedule.
pub fn answer_with(saved: &mut Saved, command: Command, now: i64, local_minute_of_day: u32, presenting: bool) -> BrowserReply {
    let Saved { plan, cycle, .. } = saved;
    let Some(cycle) = cycle.as_mut() else { return BrowserReply::default() };
    let mut reply = BrowserReply { apps: cycle.apps.iter().map(|app| app.as_str().to_string()).collect(), ..BrowserReply::default() };
    let mut cves: Vec<String> = plan.iter().filter(|entry| cycle.apps.contains(&entry.app)).flat_map(|entry| entry.cves.clone()).collect();
    cves.dedup();
    cves.truncate(SHOWN_CVES);
    reply.cves = cves;

    match command {
        Command::Poll => match cycle.step(now, presenting) {
            Step::Nothing => {}
            Step::Notify => reply.view = View::Notify { snoozes: Snooze::ALL.iter().map(|s| s.as_str().to_string()).collect() },
            Step::FinalWarning(restart_at) => reply.view = View::FinalWarning { restart_at },
            Step::Countdown(restart_at) => reply.view = View::Countdown { restart_at },
            Step::Relaunch => reply.relaunch = reply.apps.clone(),
        },
        Command::RelaunchNow if cycle.ordered_recently(now) => reply.message = Some("Your browser is already restarting.".to_string()),
        Command::RelaunchNow => {
            log("browser relaunch: the person chose Relaunch now");
            cycle.ordered_at = Some(now);
            reply.relaunch = reply.apps.clone();
            reply.message = Some("Your browser will close and reopen now. Your tabs are restored.".to_string());
        }
        Command::Snooze(choice) => {
            let until = cycle.snooze(choice, now, local_minute_of_day);
            log(&format!("browser relaunch: the person chose to be reminded {} (not before {until})", choice.as_str()));
            reply.apps.clear();
            reply.message = Some(
                match choice {
                    Snooze::OneHour => "OK. We will remind you in 1 hour.",
                    Snooze::FourHours => "OK. We will remind you in 4 hours.",
                    Snooze::Tonight => "OK. We will remind you tonight.",
                }
                .to_string(),
            );
        }
    }
    reply
}

// -------------------------------------------------------------------------------------------------
// --diagnose-browsers text
// -------------------------------------------------------------------------------------------------

/// The text of the platform's `--diagnose-browsers [fixed-version]`: each install found, and what would be decided for
/// `fixed`. Pure, so every platform prints the same words.
pub fn describe(installs: &[Install], fixed: Option<&str>, prompts_on: bool) -> String {
    let mut out = String::from("Browser update diagnosis (read-only: nothing is started, closed or changed, and no log is written)\n");
    let fixed_ok = fixed.filter(|f| parse_version(f).is_some());
    match fixed {
        None => out.push_str("No fixed version given: pass one to see the decision, for example --diagnose-browsers 999.0.0.0\n"),
        Some(f) if fixed_ok.is_none() => out.push_str(&format!("{f:?} is not a version (2 to 4 numbers separated by dots); only the installs are listed\n")),
        Some(f) => out.push_str(&format!("Decisions below are for a fixed version of {f}\n")),
    }
    out.push_str(&format!("Relaunch prompt switch (browser-relaunch-enabled): {}\n", if prompts_on { "present" } else { "absent, so no prompt would be shown" }));
    for app in App::ALL {
        out.push_str(&format!("\n[{}]\n", app.as_str()));
        let mine: Vec<&Install> = installs.iter().filter(|install| install.app == app).collect();
        if mine.is_empty() {
            out.push_str("  no install found\n");
        }
        for install in mine {
            let place = match &install.scope {
                Scope::Machine => format!("machine install, {}", install.dir.display()),
                Scope::User { profile } => format!("per-user install, profile folder {}", profile.file_name().map(|n| n.to_string_lossy().into_owned()).unwrap_or_default()),
            };
            out.push_str(&format!("  {place}\n    on disk: {}\n", install.disk));
            out.push_str(&format!("    running: {}\n", if install.running.is_empty() { "nothing, or not readable".to_string() } else { install.running.join(", ") }));
            out.push_str(&format!("    updater: {}\n", install.updater.as_ref().map_or("not found".to_string(), |p| p.display().to_string())));
            if let Some(fixed) = fixed_ok {
                let scan = evaluate(std::slice::from_ref(install), &[Entry { app, fixed_version: fixed.to_string(), cves: Vec::new() }]);
                let what = match decide(&install.disk, &install.running, fixed) {
                    Verdict::NoAction => "no action".to_string(),
                    Verdict::Unparseable => "no action: a version could not be read".to_string(),
                    Verdict::Relaunch => format!(
                        "relaunch prompt (3 days to the deadline, with reminders){}",
                        if prompts_on { "" } else { ", but the switch is absent so nothing is shown" }
                    ),
                    Verdict::RunUpdater => match scan.updaters.first() {
                        Some(run) => format!(
                            "start {} {} {}",
                            run.updater.display(),
                            UPDATER_ARGS.join(" "),
                            match run.scope {
                                Scope::Machine => "as the privileged account",
                                Scope::User { .. } => "as the person signed in with this profile (skipped if nobody is)",
                            }
                        ),
                        None => "no action: no updater was found".to_string(),
                    },
                };
                out.push_str(&format!("    decision: {what}\n"));
            }
        }
    }
    out
}

/// Distinct, lower-cased paths: for a platform that lists one install folder under two names.
pub fn dedupe_paths(paths: Vec<PathBuf>) -> Vec<PathBuf> {
    let mut seen = HashSet::new();
    paths.into_iter().filter(|path| seen.insert(lower(path))).collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    const NOW: i64 = 1_800_000_000;
    const DAY: i64 = 24 * HOUR;
    const FIXED: &str = "131.0.6778.108";

    fn install(app: App, scope: Scope, disk: &str, running: &[&str], updater: Option<&str>) -> Install {
        Install { app, scope, dir: PathBuf::from("dir"), updater: updater.map(PathBuf::from), disk: disk.to_string(), running: running.iter().map(|s| s.to_string()).collect() }
    }

    fn machine(disk: &str, running: &[&str]) -> Install {
        install(App::Chrome, Scope::Machine, disk, running, Some("updater/GoogleUpdate.exe"))
    }

    fn plan(app: App, fixed: &str) -> Vec<Entry> {
        vec![Entry { app, fixed_version: fixed.to_string(), cves: vec!["CVE-2026-0001".to_string()] }]
    }

    #[test]
    fn versions_compare_by_number_part_by_part_never_as_text() {
        let v = |s| parse_version(s).unwrap();
        assert!(compare(&v("131.0.6778.86"), &v("131.0.6778.108")).is_lt(), "86 is less than 108, though \"86\" > \"108\" as text");
        assert!(compare(&v("131.0.6778.108"), &v("131.0.6778.86")).is_gt());
        assert!(compare(&v("9.0.0.0"), &v("10.0.0.0")).is_lt());
        assert!(compare(&v("131.0"), &v("131.0.0.0")).is_eq(), "a missing part is 0");
        assert!(compare(&v("131.0.1"), &v("131.0")).is_gt(), "different part counts");
        for garbage in ["", "131", "131.0.0.0.1", "131..1", "a.b", "131.0.x", "131.0.-1", "1e3.0", "131.0.6778.108-beta", " ", "99999999999.0", "٣.٤"] {
            assert_eq!(parse_version(garbage), None, "{garbage:?}");
        }
        assert_eq!(parse_version(" 131.0.6778.108 "), Some(vec![131, 0, 6778, 108]));
    }

    #[test]
    fn the_decision_per_install() {
        // Update downloaded, old one still running: relaunch.
        assert_eq!(decide("131.0.6778.108", &["131.0.6778.86".into()], FIXED), Verdict::Relaunch);
        // Not downloaded: the updater, whatever is running.
        assert_eq!(decide("131.0.6778.86", &["131.0.6778.86".into()], FIXED), Verdict::RunUpdater);
        // At or above fixed, nothing older running: nothing. Not running, or unreadable: nothing.
        assert_eq!(decide("132.0.1.2", &["131.0.6778.108".into()], FIXED), Verdict::NoAction);
        assert_eq!(decide("132.0.1.2", &["132.0.1.2".into()], FIXED), Verdict::NoAction);
        assert_eq!(decide("132.0.1.2", &[], FIXED), Verdict::NoAction);
        assert_eq!(decide("132.0.1.2", &["garbage".into()], FIXED), Verdict::NoAction);
        // Unparseable: nothing is done.
        assert_eq!(decide("131.0.6778.86", &[], "not-a-version"), Verdict::Unparseable);
        assert_eq!(decide("garbage", &[], FIXED), Verdict::Unparseable);
    }

    #[test]
    fn evaluate_chooses_the_relaunch_or_the_updater_command_and_notes_what_it_skips() {
        let relaunch = evaluate(&[machine("131.0.6778.108", &["131.0.6778.86"])], &plan(App::Chrome, FIXED));
        assert_eq!(relaunch.relaunch, vec![App::Chrome]);
        assert!(relaunch.updaters.is_empty());

        let updater = evaluate(&[machine("131.0.6778.86", &["131.0.6778.86"])], &plan(App::Chrome, FIXED));
        assert!(updater.relaunch.is_empty());
        assert_eq!((updater.updaters[0].scope.clone(), updater.updaters[0].updater.clone()), (Scope::Machine, PathBuf::from("updater/GoogleUpdate.exe")));
        assert_eq!(UPDATER_ARGS, ["/ua", "/installsource", "scheduler"]);

        let none = evaluate(&[machine("131.0.6778.108", &["131.0.6778.108"])], &plan(App::Chrome, FIXED));
        assert!(none.relaunch.is_empty() && none.updaters.is_empty() && none.notes.is_empty());

        let no_updater = evaluate(&[install(App::Chrome, Scope::Machine, "131.0.6778.86", &[], None)], &plan(App::Chrome, FIXED));
        assert!(no_updater.updaters.is_empty() && no_updater.notes[0].contains("no updater"));

        let bad = evaluate(&[machine("131.0.6778.86", &[])], &plan(App::Chrome, "x.y"));
        assert!(bad.relaunch.is_empty() && bad.updaters.is_empty() && bad.notes.len() == 1);

        // Another browser's install is not judged by this entry.
        let other = evaluate(&[install(App::Edge, Scope::Machine, "1.0", &[], Some("u"))], &plan(App::Chrome, FIXED));
        assert!(other.updaters.is_empty());
    }

    #[test]
    fn a_per_user_install_gets_its_own_updater_in_its_own_context_and_each_updater_is_listed_once() {
        let alice = Scope::User { profile: PathBuf::from("Users/alice") };
        let installs = [
            install(App::Chrome, alice.clone(), "131.0.6778.86", &[], Some("Users/alice/Google/Update/GoogleUpdate.exe")),
            machine("131.0.6778.86", &[]),
            machine("131.0.6778.86", &[]),
        ];

        let scan = evaluate(&installs, &plan(App::Chrome, FIXED));

        assert_eq!(scan.updaters.len(), 2, "one per updater, not per install");
        assert_eq!(scan.updaters[0].scope, alice);
        assert_eq!(scan.updaters[1].scope, Scope::Machine);
    }

    #[test]
    fn the_server_entries_are_checked_one_by_one() {
        let values: Vec<serde_json::Value> = serde_json::from_str(
            r#"[
                {"app":"firefox","fixed_version":"130.0","cves":[]},
                {"app":"chrome","fixed_version":"131.0.6778.108; calc","cves":[]},
                {"app":"chrome","fixed_version":"131","cves":[]},
                {"app":"chrome","fixed_version":"131.0.6778.108","cves":["CVE-2026-0001","CVE-26-1","<script>","CVE-2026-12345678","CVE-2026-1234; rm", 7, "cve-2026-0001"]},
                {"app":"chrome","fixed_version":"140.0.0.0","cves":[]},
                {"app":"edge","fixed_version":"131.0.2903.51"},
                {"fixed_version":"1.0"}
            ]"#,
        )
        .unwrap();

        // Only the first four are read: firefox, two bad chromes, the good chrome.
        assert_eq!(parse_plan(&values), vec![Entry { app: App::Chrome, fixed_version: "131.0.6778.108".to_string(), cves: vec!["CVE-2026-0001".to_string()] }]);
        let edge = parse_plan(&values[5..]);
        assert_eq!((edge.len(), edge[0].app, edge[0].cves.len()), (1, App::Edge, 0));
        // A second entry for one browser is ignored.
        assert_eq!(parse_plan(&values[3..5]).len(), 1);

        let many: Vec<String> = (0..80).map(|n| format!("CVE-2026-{:04}", 1000 + n)).collect();
        let big = serde_json::json!([{ "app": "edge", "fixed_version": "1.2", "cves": many }]);
        assert_eq!(parse_plan(big.as_array().unwrap())[0].cves.len(), MAX_CVES);

        assert_eq!(parse_plan_response(r#"{"browsers":[{"app":"edge","fixed_version":"1.2"}]}"#).unwrap().len(), 1);
        assert!(parse_plan_response("{}").unwrap().is_empty());
        assert!(parse_plan_response("<html>").is_err());
        assert_eq!(plan_request_body("SN\"1"), r#"{"serialNumber":"SN\"1"}"#);
    }

    #[test]
    fn the_updater_is_started_once_per_cooldown_and_a_future_stamp_has_expired() {
        let runs = evaluate(&[machine("131.0.6778.86", &[])], &plan(App::Chrome, FIXED)).updaters;
        let mut started = BTreeMap::new();
        assert_eq!(due_updaters(&runs, &started, NOW).len(), 1);
        started.insert(runs[0].key.clone(), NOW);
        assert!(due_updaters(&runs, &started, NOW + 30 * 60).is_empty(), "still cooling down");
        assert_eq!(due_updaters(&runs, &started, NOW + UPDATER_COOLDOWN_SECS).len(), 1);
        assert_eq!(due_updaters(&runs, &started, NOW - DAY).len(), 1, "a stamp from the future does not hold it back");
    }

    #[test]
    fn an_updater_that_never_reaches_the_fixed_version_stops_after_the_cap_and_starts_afresh_for_a_new_version() {
        // The server's fixed version can be one this host never gets (text that names another build). Without a cap the
        // updater would start every hour for ever.
        let runs = evaluate(&[machine("131.0.6778.86", &[])], &plan(App::Chrome, FIXED)).updaters;
        let mut saved = Saved::default();
        let mut now = NOW;
        for _ in 0..MAX_UPDATER_ATTEMPTS {
            assert_eq!(saved.updaters_due(&runs, now).len(), 1);
            saved.note_updater_started(&runs[0], now);
            now += UPDATER_COOLDOWN_SECS;
        }
        assert!(saved.updaters_due(&runs, now).is_empty(), "capped");

        let newer = evaluate(&[machine("131.0.6778.86", &[])], &plan(App::Chrome, "132.0.1.1")).updaters;
        assert_eq!(saved.updaters_due(&newer, now).len(), 1, "a different fixed version is a new attempt");

        saved.set_plan(Vec::new(), now);
        assert!(saved.updater_attempts.is_empty(), "a plan that no longer names the browser forgets the attempts");
    }

    fn opened(now: i64) -> Saved {
        let mut saved = Saved { plan: plan(App::Chrome, FIXED), plan_at: now, ..Saved::default() };
        saved.apply_scan(&[App::Chrome], now, true);
        saved
    }

    fn poll(saved: &mut Saved, now: i64) -> BrowserReply {
        answer_with(saved, Command::Poll, now, 14 * 60, false)
    }

    #[test]
    fn the_first_time_a_relaunch_was_pending_is_kept_and_the_deadline_is_three_days_from_it() {
        let mut saved = opened(NOW);
        saved.apply_scan(&[App::Chrome], NOW + 2 * HOUR, true);
        let cycle = saved.cycle.clone().unwrap();
        assert_eq!(cycle.required_at, NOW, "later scans do not move it");
        assert_eq!(cycle.deadline(), NOW + 3 * DAY);

        let json = serde_json::to_string(&saved).unwrap();
        assert_eq!(serde_json::from_str::<Saved>(&json).unwrap(), saved, "it survives the file");

        saved.apply_scan(&[], NOW + 3 * HOUR, true);
        assert!(saved.cycle.is_some(), "one clear scan does not end it");
        saved.apply_scan(&[App::Chrome], NOW + 3 * HOUR + 60, true);
        saved.apply_scan(&[], NOW + 4 * HOUR, true);
        assert!(saved.cycle.is_some(), "the count started over");
        saved.apply_scan(&[], NOW + 4 * HOUR + 60, true);
        assert_eq!(saved.cycle, None);
    }

    #[test]
    fn a_reminder_then_a_final_warning_in_the_last_hour_then_a_countdown_then_the_relaunch() {
        let mut saved = opened(NOW);
        let deadline = NOW + 3 * DAY;

        let first = poll(&mut saved, NOW);
        assert!(matches!(first.view, View::Notify { .. }));
        assert_eq!((first.apps.clone(), first.cves.clone()), (vec!["chrome".to_string()], vec!["CVE-2026-0001".to_string()]));
        assert_eq!(poll(&mut saved, NOW + 60).view, View::None, "a reminder is raised once per period");

        assert!(matches!(poll(&mut saved, deadline - 61 * 60).view, View::Notify { .. }), "just before the last hour: still a reminder");
        assert_eq!(poll(&mut saved, deadline - 59 * 60).view, View::FinalWarning { restart_at: deadline });

        let countdown = poll(&mut saved, deadline);
        assert_eq!(countdown.view, View::Countdown { restart_at: deadline + 300 });
        assert!(countdown.relaunch.is_empty());

        // Kept in front of the person for five minutes, the way a tray polling every 30 seconds does.
        let mut now = deadline + 30;
        while now < deadline + 300 {
            assert!(poll(&mut saved, now).relaunch.is_empty(), "not before the countdown has run (at +{})", now - deadline);
            now += 30;
        }
        assert_eq!(poll(&mut saved, deadline + 300).relaunch, vec!["chrome".to_string()]);
        assert!(poll(&mut saved, deadline + 330).relaunch.is_empty(), "and is not ordered again while the tray is at it");
    }

    #[test]
    fn a_pc_that_slept_through_the_deadline_gets_a_fresh_countdown_not_a_relaunch() {
        let mut saved = opened(NOW);
        let deadline = NOW + 3 * DAY;
        poll(&mut saved, deadline - 59 * 60);
        let woke = deadline + 2 * HOUR;

        let reply = poll(&mut saved, woke);

        assert!(reply.relaunch.is_empty());
        assert_eq!(reply.view, View::Countdown { restart_at: woke + 300 });
    }

    #[test]
    fn a_cycle_first_seen_past_its_deadline_gets_a_final_warning_first() {
        let mut saved = Saved { plan: plan(App::Chrome, FIXED), plan_at: NOW, ..Saved::default() };
        let mut cycle = Cycle::new(NOW - 10 * DAY);
        cycle.apps = vec![App::Chrome];
        saved.cycle = Some(cycle);

        let reply = poll(&mut saved, NOW);

        assert!(matches!(reply.view, View::FinalWarning { .. }), "{:?}", reply.view);
        assert!(reply.relaunch.is_empty());
    }

    #[test]
    fn a_snooze_never_goes_past_the_deadline() {
        let mut saved = opened(NOW);
        let deadline = NOW + 3 * DAY;

        let reply = answer_with(&mut saved, Command::Snooze(Snooze::FourHours), deadline - 90 * 60, 14 * 60, false);

        assert!(reply.message.unwrap().contains("4 hours"));
        assert_eq!(saved.cycle.as_ref().unwrap().snoozed_until, Some(deadline - HOUR), "cut short of the final warning");
        assert!(matches!(poll(&mut saved, deadline - 59 * 60).view, View::FinalWarning { .. }), "the warning is not snoozed away");
    }

    #[test]
    fn tonight_waits_for_quiet_hours_or_their_end() {
        let mut cycle = Cycle::new(NOW);
        // 14:00 -> 22:00 is eight hours; 23:30 -> 05:00 is five and a half.
        assert_eq!(cycle.snooze(Snooze::Tonight, NOW, 14 * 60), NOW + 8 * HOUR);
        assert_eq!(cycle.snooze(Snooze::Tonight, NOW, 23 * 60 + 30), NOW + 5 * HOUR + HOUR / 2);
    }

    #[test]
    fn a_choice_is_honoured_only_while_a_relaunch_is_pending_and_asks_for_nothing_else() {
        let mut idle = Saved::default();
        for command in [Command::Poll, Command::RelaunchNow, Command::Snooze(Snooze::OneHour)] {
            assert_eq!(answer_with(&mut idle, command, NOW, 0, false), BrowserReply::default(), "{command:?} with nothing pending");
        }
        assert_eq!(idle, Saved::default());

        let mut saved = opened(NOW);
        let now_reply = answer_with(&mut saved, Command::RelaunchNow, NOW + 60, 0, false);
        assert_eq!(now_reply.relaunch, vec!["chrome".to_string()], "the browsers are the cycle's, not the request's");
        assert!(now_reply.message.unwrap().contains("tabs are restored"));
        assert!(answer_with(&mut saved, Command::RelaunchNow, NOW + 120, 0, false).relaunch.is_empty(), "a second press while it happens does nothing");
    }

    #[test]
    fn presenting_defers_the_deadline_once() {
        let mut saved = opened(NOW);
        let deadline = NOW + 3 * DAY;
        poll(&mut saved, NOW); // seen in good time, so the late-start rule does not apply
        let reply = answer_with(&mut saved, Command::Poll, deadline, 0, true);
        assert!(matches!(reply.view, View::None | View::Notify { .. } | View::FinalWarning { .. }), "{:?}", reply.view);
        assert_eq!(saved.cycle.as_ref().unwrap().deadline(), deadline + CALL_GRACE_SECS);
    }

    #[test]
    fn a_plan_that_is_stale_is_not_acted_on_and_an_empty_one_ends_the_cycle() {
        let mut saved = opened(NOW);
        assert_eq!(saved.active_plan(NOW + PLAN_MAX_AGE_SECS).len(), 1);
        assert!(saved.active_plan(NOW + PLAN_MAX_AGE_SECS + 1).is_empty());
        saved.set_plan(Vec::new(), NOW + HOUR);
        assert_eq!(saved.cycle, None);
    }

    #[test]
    fn with_the_switch_off_there_is_no_cycle_and_no_prompt() {
        let mut saved = Saved { plan: plan(App::Chrome, FIXED), plan_at: NOW, ..Saved::default() };
        saved.apply_scan(&[App::Chrome], NOW, false);
        assert_eq!(saved.cycle, None, "no deadline has started");
        assert_eq!(poll(&mut saved, NOW), BrowserReply::default());
    }

    #[test]
    fn requests_and_replies_survive_the_words_and_json_they_cross_the_queue_in() {
        for command in [Command::Poll, Command::RelaunchNow, Command::Snooze(Snooze::OneHour), Command::Snooze(Snooze::FourHours), Command::Snooze(Snooze::Tonight)] {
            for presenting in [false, true] {
                assert_eq!(parse_request(&request_body(command, presenting)), Some((command, presenting)), "{command:?}");
            }
        }
        for bad in ["", "relaunch", "snooze-2h", "snooze-", "poll yes", "poll presenting extra", "relaunch-now; calc", "POLL", "busy"] {
            assert_eq!(parse_request(bad), None, "{bad:?}");
        }
        let reply = BrowserReply { view: View::Countdown { restart_at: 5 }, apps: vec!["edge".into()], cves: vec!["CVE-2026-0001".into()], relaunch: vec!["edge".into()], message: None };
        assert_eq!(serde_json::from_str::<BrowserReply>(&serde_json::to_string(&reply).unwrap()).unwrap(), reply);
        assert_eq!(serde_json::from_str::<BrowserReply>("{}").unwrap(), BrowserReply::default());
    }

    #[test]
    fn the_diagnosis_lists_installs_and_the_decision_and_names_the_context() {
        let installs = [
            install(App::Chrome, Scope::User { profile: PathBuf::from("Users/alice") }, "131.0.6778.86", &[], Some("Users/alice/GoogleUpdate.exe")),
            install(App::Edge, Scope::Machine, "131.0.2903.51", &["130.0.0.1"], Some("EdgeUpdate.exe")),
        ];

        let text = describe(&installs, Some("999.0.0.0"), false);

        assert!(text.contains("per-user install, profile folder alice"), "{text}");
        assert!(text.contains("on disk: 131.0.6778.86"));
        assert!(text.contains("GoogleUpdate.exe /ua /installsource scheduler as the person signed in with this profile"), "{text}");
        assert!(text.contains("EdgeUpdate.exe /ua /installsource scheduler as the privileged account"));
        assert!(describe(&installs, None, true).contains("No fixed version given"));
        assert!(describe(&installs, Some("nope"), true).contains("is not a version"));

        let waiting = [install(App::Chrome, Scope::Machine, "999.0.0.0", &["131.0.6778.86"], None)];
        assert!(describe(&waiting, Some("999.0.0.0"), false).contains("switch is absent"));
        assert!(describe(&waiting, Some("999.0.0.0"), true).contains("relaunch prompt"));
    }
}
