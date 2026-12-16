//! This PC's location, read as accurately as Windows can give it and posted to Kintsugi (IP-1217, this half IP-1219).
//! The server half is IP-1218: `POST /api/host-location` (`HostLocationController`) and the `location` object on the
//! check-in answer, both `{enabled, intervalMinutes}`. Whether any of this runs is that answer's `enabled`, and it is off
//! until an administrator switches it on, for the fleet or for one PC.
//!
//! **The reading** is `location.ps1`: Windows' own `Geolocator` at high accuracy, run by the service as SYSTEM. The HP test
//! (16 Dec 2026, build 26300) showed SYSTEM gets a Wi-Fi fix there whatever the consent settings say, with the all-apps
//! policy removed, `NonPackaged` and the HKLM device switch set to Deny. So **Kintsugi grants no app any permission and
//! never writes a `ConsentStore` key**: a person's own choices for their own apps stay theirs. PowerShell rather than the
//! `windows` crate because this agent has only `windows-sys`, which has no WinRT, and it already drives Windows Update the
//! same way.
//!
//! **The fix-up** ([`fix_up`]) is all that Kintsugi changes, and only before a reading whose last status was not `ok`, at
//! most once an hour: the Geolocation service (`lfsvc`) from Disabled to Manual (Windows' default), and the two
//! machine-wide "turn location off" policies (`DisableLocation`, `DisableWindowsLocationProvider`) from 1 to 0. That takes
//! over the job of Ninja's "enable location services" script. `LetAppsAccessLocation`, `ConsentStore` and `NonPackaged`
//! are never touched. Deliberate (Shane, 16 Dec 2026, on #412's review): this undoes those policies even if someone set them on
//! purpose. Nothing at HTW sets them today, but if a Group Policy or Intune policy ever does, the two will reverse each other
//! every hour; make the fix-up a switch then.
//!
//! **When** (`service::run_loop`, its two-second pass): on the server's interval; 60 s after waking from sleep (two passes
//! more than 120 s apart); and 60 s after the local address changes. Triggered readings are at most one per five minutes,
//! and any reading restarts the interval. Readings run on a thread of their own, one at a time.
//! `shortcut: no SERVICE_CONTROL_POWEREVENT handling; add it if wake readings go missing.`
//! `shortcut: the address is polled every 30 s, not NotifyIpInterfaceChange; switch if changes are missed.`
//!
//! **Never lost to being offline:** each reading is saved to `location-pending.json` (at most 500, none older than 30 days)
//! before it is posted, and cleared only when the server accepted the batch. A 4xx drops the batch, as it is a permanent
//! error; a network error or a 5xx keeps it. A failed reading sends a status-only report, at most once an interval.
//!
//! **Coordinates are never logged**: `service.log` is sent to the server by log collection. They live only in the pending
//! file, which (like the state file) is locked to SYSTEM and Administrators with no inheritance
//! (`identity::restrict_file_to_system_and_administrators`): the state directory itself leaves `Users` read, so a standard
//! user could otherwise read where every PC in the fleet has been.

use std::path::Path;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};
use time::format_description::well_known::Rfc3339;
use time::{OffsetDateTime, UtcOffset};

use crate::config::{self, Config};
use crate::logging;
use crate::os_update;

const SCRIPT: &str = include_str!("location.ps1");

/// The longest one reading may take: the script waits 30 s for a position, and Windows PowerShell takes a few seconds to start.
const READ_BUDGET: Duration = Duration::from_secs(45);
/// The most readings kept for a server that cannot be reached; the oldest go first. The server accepts 500 to a request.
pub const MAX_PENDING: usize = 500;
/// A reading older than this is not worth sending: the server's own retention is shorter.
pub const MAX_PENDING_AGE_SECS: i64 = 30 * 24 * 60 * 60;
/// Two passes of the loop further apart than this mean the PC slept (the loop's own pause is two seconds).
pub const WAKE_GAP_SECS: u64 = 120;
/// How long after waking, or after the address changed, to read: Wi-Fi has to have rejoined.
pub const SETTLE_SECS: u64 = 60;
/// How often the local address is compared with its last value.
pub const NETWORK_POLL_SECS: u64 = 30;
/// A wake or a network change may start a reading at most this often.
pub const TRIGGER_LIMIT_SECS: u64 = 5 * 60;
/// The fix-up runs at most this often.
pub const FIXUP_INTERVAL_SECS: u64 = 60 * 60;

/// What started a reading. The wire words are IP-1218's (`LocationTrigger`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum Trigger {
    Timer,
    Wake,
    NetworkChange,
}

/// The server's effective setting for this PC: the `location` object of the check-in answer and of every post's answer.
#[derive(Debug, Clone, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Setting {
    pub enabled: bool,
    pub interval_minutes: u32,
}

/// One reading as the server takes it (`LocationReadingRequest`). `captured_utc` is RFC 3339 UTC to the millisecond, because
/// the server keeps microseconds: the same text is stored and resent, so a retried batch matches what it stored.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct Reading {
    pub captured_utc: String,
    pub latitude: f64,
    pub longitude: f64,
    pub accuracy_metres: f64,
    pub source: String,
    pub trigger: Trigger,
}

/// The body of `POST /api/host-location` (`RecordHostLocationCommand`). `readings` is empty for a status-only report.
#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct Report<'a> {
    serial_number: &'a str,
    readings: &'a [Reading],
    status: &'a str,
    status_detail: Option<&'a str>,
}

/// The post's answer (`RecordHostLocationResult`); only the setting matters here.
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct Answer {
    #[serde(default)]
    location: Option<Setting>,
}

/// What survives a restart, in `location-state.json`: the server's setting, when the last reading was tried (so a restart
/// resets nothing), and the last status, fix-up and status report.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub struct State {
    pub enabled: bool,
    pub interval_minutes: u32,
    pub last_attempt_epoch: u64,
    pub last_status: String,
    pub last_fixup_epoch: u64,
    pub last_status_report_epoch: u64,
}

impl State {
    fn interval_secs(&self) -> u64 {
        u64::from(self.interval_minutes.max(1)) * 60
    }

    /// The interval has run out: due when now is at least the last attempt plus the interval. Always, before the first attempt.
    pub fn timer_due(&self, now: u64) -> bool {
        self.enabled && now >= self.last_attempt_epoch.saturating_add(self.interval_secs())
    }

    /// Every attempt, whatever started it, restarts the interval.
    pub fn record_attempt(&mut self, now: u64) {
        self.last_attempt_epoch = now;
    }

    fn fixup_due(&self, now: u64) -> bool {
        self.last_status != "ok" && now >= self.last_fixup_epoch.saturating_add(FIXUP_INTERVAL_SECS)
    }

    fn status_report_due(&self, now: u64) -> bool {
        now >= self.last_status_report_epoch.saturating_add(self.interval_secs())
    }
}

/// Decides, each pass of the service's loop, whether a reading is due and why. In memory only: the interval is in
/// [`State`], and a restart forgetting a pending wake costs one reading at most.
#[derive(Debug, Default)]
pub struct Scheduler {
    last_pass: Option<u64>,
    wake_at: Option<u64>,
    last_address: Option<String>,
    address_checked_at: u64,
    network_at: Option<u64>,
    last_triggered_at: Option<u64>,
}

impl Scheduler {
    /// The reading that is due now, if any. `address` is asked only every [`NETWORK_POLL_SECS`]. Call it at the top of the
    /// loop and [`Scheduler::mark_pass`] at the bottom, so a long check-in in between is not mistaken for sleep.
    pub fn due(&mut self, now: u64, state: &State, address: &dyn Fn() -> Option<String>) -> Option<Trigger> {
        if !state.enabled {
            self.wake_at = None;
            self.network_at = None;
            self.last_address = None;
            return None;
        }
        if self.last_pass.is_some_and(|last| now > last.saturating_add(WAKE_GAP_SECS)) {
            self.wake_at.get_or_insert(now + SETTLE_SECS);
        }
        if now >= self.address_checked_at.saturating_add(NETWORK_POLL_SECS) {
            self.address_checked_at = now;
            if let Some(current) = address() {
                if self.last_address.as_ref().is_some_and(|last| *last != current) {
                    self.network_at.get_or_insert(now + SETTLE_SECS);
                }
                self.last_address = Some(current);
            }
        }

        if state.timer_due(now) {
            return Some(Trigger::Timer);
        }
        let may_trigger = self.last_triggered_at.is_none_or(|at| now >= at.saturating_add(TRIGGER_LIMIT_SECS));
        if !may_trigger {
            return None;
        }
        if self.wake_at.is_some_and(|at| now >= at) {
            return Some(Trigger::Wake);
        }
        if self.network_at.is_some_and(|at| now >= at) {
            return Some(Trigger::NetworkChange);
        }
        None
    }

    pub fn mark_pass(&mut self, now: u64) {
        self.last_pass = Some(now);
    }

    /// A reading has started: whatever was waiting is answered by it, and a triggered one counts against the limit.
    pub fn started(&mut self, now: u64, trigger: Trigger) {
        self.wake_at = None;
        self.network_at = None;
        if trigger != Trigger::Timer {
            self.last_triggered_at = Some(now);
        }
    }
}

// ---------------------------------------------------------------------------------------------------------------------
// What the script printed
// ---------------------------------------------------------------------------------------------------------------------

/// What `location.ps1` printed, checked. `reading` is set only with status `ok`.
#[derive(Debug, Clone, PartialEq)]
pub struct Outcome {
    pub status: String,
    pub detail: String,
    pub reading: Option<ReadingFix>,
}

/// The position part of an `ok` outcome, before it is given a trigger.
#[derive(Debug, Clone, PartialEq)]
pub struct ReadingFix {
    pub captured_utc: String,
    pub latitude: f64,
    pub longitude: f64,
    pub accuracy_metres: f64,
    pub source: String,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct ScriptLine {
    #[serde(default)]
    status: String,
    latitude: Option<f64>,
    longitude: Option<f64>,
    accuracy_metres: Option<f64>,
    source: Option<String>,
    captured_utc: Option<String>,
    #[serde(default)]
    detail: String,
}

const STATUSES: [&str; 6] = ["ok", "deviceLocationOff", "serviceDisabled", "accessDenied", "noFix", "error"];
const SOURCES: [&str; 4] = ["satellite", "wifi", "cellular", "ipAddress"];

fn failure(status: &str, detail: &str) -> Outcome {
    Outcome { status: status.to_string(), detail: detail.chars().take(300).collect(), reading: None }
}

/// The script's last JSON line as an outcome. Anything unreadable, or an `ok` without a sane position, is `error`: a bad
/// line must never become a reading.
pub fn parse_output(text: &str) -> Outcome {
    let Some(line) = text.lines().rev().map(str::trim).find(|line| line.starts_with('{')) else {
        return failure("error", "the location script printed no result");
    };
    let Ok(parsed) = serde_json::from_str::<ScriptLine>(line) else {
        return failure("error", "the location script's result could not be read");
    };
    let status = STATUSES.iter().find(|known| known.eq_ignore_ascii_case(&parsed.status));
    let Some(status) = status else {
        return failure("error", &format!("the location script gave an unknown status: {}", parsed.status));
    };
    if *status != "ok" {
        return failure(status, &parsed.detail);
    }
    let (Some(latitude), Some(longitude), Some(accuracy), Some(captured)) =
        (parsed.latitude, parsed.longitude, parsed.accuracy_metres, parsed.captured_utc.as_deref())
    else {
        return failure("error", "the location script said ok without a position");
    };
    let plausible = latitude.is_finite()
        && longitude.is_finite()
        && accuracy.is_finite()
        && (-90.0..=90.0).contains(&latitude)
        && (-180.0..=180.0).contains(&longitude)
        && accuracy >= 0.0;
    let Some(captured_utc) = normalise_time(captured).filter(|_| plausible) else {
        return failure("error", "the location script's position was not usable");
    };
    let source = SOURCES
        .iter()
        .find(|known| parsed.source.as_deref().is_some_and(|given| known.eq_ignore_ascii_case(given)))
        .copied()
        .unwrap_or("unknown");
    Outcome {
        status: "ok".to_string(),
        detail: String::new(),
        reading: Some(ReadingFix { captured_utc, latitude, longitude, accuracy_metres: accuracy, source: source.to_string() }),
    }
}

/// RFC 3339 in, UTC to the millisecond out (`2026-12-16T03:04:05.123Z`), cut not rounded. See [`Reading::captured_utc`].
pub fn normalise_time(text: &str) -> Option<String> {
    let at = OffsetDateTime::parse(text, &Rfc3339).ok()?.to_offset(UtcOffset::UTC);
    Some(format!(
        "{:04}-{:02}-{:02}T{:02}:{:02}:{:02}.{:03}Z",
        at.year(),
        u8::from(at.month()),
        at.day(),
        at.hour(),
        at.minute(),
        at.second(),
        at.millisecond()
    ))
}

fn captured_epoch(text: &str) -> Option<i64> {
    Some(OffsetDateTime::parse(text, &Rfc3339).ok()?.unix_timestamp())
}

// ---------------------------------------------------------------------------------------------------------------------
// The pending buffer
// ---------------------------------------------------------------------------------------------------------------------

/// Drops readings older than 30 days (or with a time that cannot be read), then the oldest beyond [`MAX_PENDING`].
pub fn prune(readings: &mut Vec<Reading>, now_epoch: i64) {
    readings.retain(|reading| captured_epoch(&reading.captured_utc).is_some_and(|at| now_epoch - at <= MAX_PENDING_AGE_SECS));
    if readings.len() > MAX_PENDING {
        let excess = readings.len() - MAX_PENDING;
        readings.drain(..excess);
    }
}

fn load_pending(path: &Path) -> Vec<Reading> {
    std::fs::read_to_string(path).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default()
}

/// Written beside the target and renamed over it, so a crash leaves the old buffer, never half of a new one. An empty
/// buffer is no file.
fn save_pending(path: &Path, readings: &[Reading]) -> Result<()> {
    if readings.is_empty() {
        let _ = std::fs::remove_file(path);
        return Ok(());
    }
    let temp = path.with_extension("json.tmp");
    std::fs::write(&temp, serde_json::to_vec(readings)?).with_context(|| format!("could not write {}", temp.display()))?;
    lock_down(&temp)?;
    std::fs::rename(&temp, path).with_context(|| format!("could not replace {}", path.display()))
}

/// Cuts the file off from the state directory's Users read before it is renamed into place. A file that could not be
/// locked is not kept: the pending file holds positions, and the state file is cheap to rewrite.
fn lock_down(file: &Path) -> Result<()> {
    if crate::identity::restrict_file_to_system_and_administrators(file) {
        Ok(())
    } else {
        let _ = std::fs::remove_file(file);
        anyhow::bail!("could not restrict {} to SYSTEM and Administrators", file.display())
    }
}

fn load_state(path: &Path) -> State {
    std::fs::read_to_string(path).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default()
}

fn save_state(path: &Path, state: &State) {
    let temp = path.with_extension("json.tmp");
    let written = serde_json::to_vec(state)
        .map_err(anyhow::Error::from)
        .and_then(|bytes| Ok(std::fs::write(&temp, bytes)?))
        .and_then(|()| lock_down(&temp));
    if let Err(err) = written.and_then(|()| Ok(std::fs::rename(&temp, path)?)) {
        logging::warn(&format!("could not save the location state: {err:#}"));
    }
}

/// Serialises every read and write of the state and pending files: the check-in thread applies the server's setting while a
/// reading thread is saving its own.
static FILES: Mutex<()> = Mutex::new(());

fn files() -> std::sync::MutexGuard<'static, ()> {
    FILES.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
}

/// Applies the server's setting, from the check-in answer or a post's. Off deletes the pending file: nothing is kept of a
/// feature that is switched off.
pub fn apply_setting(setting: &Setting) {
    let _guard = files();
    apply_setting_at(&config::location_state_path(), &config::location_pending_path(), setting);
}

fn apply_setting_at(state_path: &Path, pending_path: &Path, setting: &Setting) {
    let mut state = load_state(state_path);
    if state.enabled != setting.enabled || state.interval_minutes != setting.interval_minutes {
        logging::info(&format!(
            "location: the server's setting is now {} every {} minutes",
            if setting.enabled { "on" } else { "off" },
            setting.interval_minutes
        ));
        state.enabled = setting.enabled;
        state.interval_minutes = setting.interval_minutes;
        save_state(state_path, &state);
    }
    if !setting.enabled {
        let _ = std::fs::remove_file(pending_path);
    }
}

// ---------------------------------------------------------------------------------------------------------------------
// The fix-up
// ---------------------------------------------------------------------------------------------------------------------

const POLICY_KEY: &str = r"SOFTWARE\Policies\Microsoft\Windows\LocationAndSensors";
/// The two machine-wide switches that turn the location service off, and the only registry values this module writes.
const POLICY_VALUES: [&str; 2] = ["DisableLocation", "DisableWindowsLocationProvider"];

/// The value of `sc qc lfsvc`'s `START_TYPE` line: 2 automatic, 3 manual, 4 disabled.
pub fn parse_start_type(text: &str) -> Option<u32> {
    let line = text.lines().find(|line| line.contains("START_TYPE"))?;
    line.split(':').nth(1)?.split_whitespace().next()?.parse().ok()
}

/// Which of the policy values are set to 1, so must be cleared. A value that is absent, 0 or anything else is left alone.
pub fn policies_to_clear(values: &[(&'static str, Option<u32>)]) -> Vec<&'static str> {
    values.iter().filter(|(_, value)| *value == Some(1)).map(|(name, _)| *name).collect()
}

fn sc(args: &[&str]) -> Result<String> {
    let output = std::process::Command::new("sc.exe").args(args).output().context("could not run sc.exe")?;
    // Only an exit of 0 is success, so "changed" and "started" in the log are true.
    if !output.status.success() {
        anyhow::bail!("sc.exe {} exited with {}", args.join(" "), output.status);
    }
    Ok(String::from_utf8_lossy(&output.stdout).into_owned())
}

/// Puts right what keeps location off for the whole machine, and nothing else; returns what it did, for the log.
pub fn fix_up() -> Vec<String> {
    let mut done = Vec::new();
    match sc(&["qc", "lfsvc"]).map(|text| parse_start_type(&text)) {
        Ok(Some(4)) => {
            let changed = sc(&["config", "lfsvc", "start=", "demand"]).is_ok();
            let started = sc(&["start", "lfsvc"]).is_ok();
            done.push(format!("set the Geolocation service (lfsvc) from Disabled to Manual (changed {changed}, started {started})"));
        }
        Ok(_) => {}
        Err(err) => logging::warn(&format!("location: could not read the Geolocation service: {err:#}")),
    }

    use winreg::enums::{HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_64KEY, KEY_WRITE};
    let hklm = winreg::RegKey::predef(HKEY_LOCAL_MACHINE);
    if let Ok(key) = hklm.open_subkey_with_flags(POLICY_KEY, KEY_READ | KEY_WRITE | KEY_WOW64_64KEY) {
        let values: Vec<(&'static str, Option<u32>)> =
            POLICY_VALUES.iter().map(|name| (*name, key.get_value::<u32, _>(name).ok())).collect();
        for name in policies_to_clear(&values) {
            match key.set_value(name, &0u32) {
                Ok(()) => done.push(format!("cleared the policy {name} (it was 1)")),
                Err(err) => logging::warn(&format!("location: could not clear the policy {name}: {err}")),
            }
        }
    }
    done
}

// ---------------------------------------------------------------------------------------------------------------------
// Reading and posting
// ---------------------------------------------------------------------------------------------------------------------

/// One reading, by running the embedded script as a file (never inline: see `os_update::run_powershell_file_within`).
/// Returns the script's whole output, for [`parse_output`].
fn run_script() -> Result<String> {
    let script = format!("{}{SCRIPT}", os_update::UTF8_OUTPUT);
    let output = os_update::run_powershell_file_within(&config::location_script_path(), &script, READ_BUDGET)?;
    Ok(String::from_utf8_lossy(&output.stdout).into_owned())
}

fn read_now() -> Outcome {
    match run_script() {
        Ok(text) => parse_output(&text),
        Err(err) => failure("error", &format!("the reading did not complete: {err:#}")),
    }
}

/// A 4xx is a permanent error and the batch is dropped; anything else (no network, a 5xx, a timeout) keeps it. 408 and 429
/// are the exceptions among the 4xx: they say "try again", so they keep it too. `service::post_with_attempts` words a
/// refusal "request rejected (HTTP 4xx ...)".
pub fn is_permanent_rejection(err: &anyhow::Error) -> bool {
    let text = format!("{err:#}");
    let Some(rest) = text.split("request rejected (HTTP ").nth(1) else { return false };
    let code: String = rest.chars().take_while(char::is_ascii_digit).collect();
    matches!(code.parse::<u16>(), Ok(code) if (400..500).contains(&code) && code != 408 && code != 429)
}

fn now_epoch() -> u64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).unwrap_or_default().as_secs()
}

/// Whether a reading is in progress: never two at once.
#[derive(Debug, Default, Clone)]
pub struct Worker {
    busy: Arc<AtomicBool>,
}

impl Worker {
    pub fn is_busy(&self) -> bool {
        self.busy.load(Ordering::SeqCst)
    }
}

/// Called every pass of the service's loop. Starts a reading on a thread of its own when one is due and none is running.
pub fn tick(
    scheduler: &mut Scheduler,
    worker: &Worker,
    client: &reqwest::blocking::Client,
    config: &Config,
    serial_number: &str,
) {
    let now = now_epoch();
    let state = {
        let _guard = files();
        load_state(&config::location_state_path())
    };
    // A reading in progress answers whatever is due, and waiting for it keeps the pending triggers.
    if worker.is_busy() {
        return;
    }
    let Some(trigger) = scheduler.due(now, &state, &|| crate::system_info::local_ip_address().ok()) else { return };
    if worker.busy.swap(true, Ordering::SeqCst) {
        return;
    }
    scheduler.started(now, trigger);
    let (busy, client, config, serial) = (worker.busy.clone(), client.clone(), config.clone(), serial_number.to_string());
    let spawned = std::thread::Builder::new().name("location".into()).spawn(move || {
        run_once(trigger, &client, &config, &serial);
        busy.store(false, Ordering::SeqCst);
    });
    if let Err(err) = spawned {
        worker.busy.store(false, Ordering::SeqCst);
        logging::warn(&format!("location: could not start the reading: {err}"));
    }
}

fn run_once(trigger: Trigger, client: &reqwest::blocking::Client, config: &Config, serial_number: &str) {
    let (state_path, pending_path) = (config::location_state_path(), config::location_pending_path());
    let now = now_epoch();
    let state = {
        let _guard = files();
        let mut state = load_state(&state_path);
        if !state.enabled {
            return;
        }
        state.record_attempt(now);
        save_state(&state_path, &state);
        state
    };

    if state.fixup_due(now) {
        for action in fix_up() {
            logging::info(&format!("location: {action}"));
        }
        let _guard = files();
        let mut state = load_state(&state_path);
        state.last_fixup_epoch = now;
        save_state(&state_path, &state);
    }

    let outcome = read_now();
    // Never the coordinates: this line goes to the server with the rest of service.log.
    match &outcome.reading {
        Some(fix) => logging::info(&format!(
            "location: read ok ({trigger:?}), source {}, accuracy {:.0} m",
            fix.source, fix.accuracy_metres
        )),
        None => logging::warn(&format!("location: reading failed ({trigger:?}): {} {}", outcome.status, outcome.detail)),
    }

    let (batch, send_status) = {
        let _guard = files();
        let mut state = load_state(&state_path);
        // The server may have switched it off while the reading ran.
        if !state.enabled {
            return;
        }
        state.last_status = outcome.status.clone();
        let mut batch = Vec::new();
        let mut send_status = true;
        match &outcome.reading {
            Some(fix) => {
                batch = load_pending(&pending_path);
                batch.push(Reading {
                    captured_utc: fix.captured_utc.clone(),
                    latitude: fix.latitude,
                    longitude: fix.longitude,
                    accuracy_metres: fix.accuracy_metres,
                    source: fix.source.clone(),
                    trigger,
                });
                prune(&mut batch, now as i64);
                // Saved before it is sent, so a crash or a lost connection keeps it.
                if let Err(err) = save_pending(&pending_path, &batch) {
                    logging::warn(&format!("location: could not keep the reading for later: {err:#}"));
                }
            }
            None => {
                send_status = state.status_report_due(now);
                if send_status {
                    state.last_status_report_epoch = now;
                    // The readings waiting go with the status, so they do not wait for the next `ok` fix.
                    batch = load_pending(&pending_path);
                    prune(&mut batch, now as i64);
                }
            }
        }
        save_state(&state_path, &state);
        (batch, send_status)
    };
    if !send_status {
        return;
    }

    let detail = (!outcome.detail.is_empty()).then_some(outcome.detail.as_str());
    let report = Report { serial_number, readings: &batch, status: &outcome.status, status_detail: detail };
    match crate::service::post_with_retry::<_, Answer>(client, &config.host_location_url(), &report) {
        Ok(answer) => {
            {
                let _guard = files();
                if !batch.is_empty() {
                    // Only this thread writes the buffer, and what it held is what was sent.
                    let _ = std::fs::remove_file(&pending_path);
                }
            }
            if let Some(setting) = answer.location {
                apply_setting(&setting);
            }
        }
        Err(err) if is_permanent_rejection(&err) => {
            logging::warn(&format!("location: the server refused the report, so {} reading(s) were dropped: {err:#}", batch.len()));
            let _guard = files();
            let _ = std::fs::remove_file(&pending_path);
        }
        Err(err) => logging::warn(&format!("location: could not send the report, {} reading(s) kept for later: {err:#}", batch.len())),
    }
}

/// `--diagnose-location`: runs the fix-up check and one reading and prints what happened, so a PC can be checked as SYSTEM
/// before the server half is live. It changes only what [`fix_up`] changes, writes no log and posts nothing. **It prints the
/// position**, so run it by hand and do not paste the output anywhere.
pub fn diagnose() -> String {
    let mut out = String::from("fix-up:\n");
    let done = fix_up();
    if done.is_empty() {
        out.push_str("  nothing needed changing\n");
    }
    for action in done {
        out.push_str(&format!("  {action}\n"));
    }
    out.push_str("reading:\n");
    match run_script() {
        Ok(text) => {
            out.push_str(text.trim_end());
            out.push('\n');
            let outcome = parse_output(&text);
            out.push_str(&format!("parsed: status {}", outcome.status));
            if let Some(fix) = &outcome.reading {
                out.push_str(&format!(", source {}, accuracy {:.0} m", fix.source, fix.accuracy_metres));
            }
            out.push('\n');
        }
        Err(err) => out.push_str(&format!("  the reading did not complete: {err:#}\n")),
    }
    out
}

#[cfg(test)]
mod tests {
    use super::*;

    /// The Sydney Opera House: a public landmark, never a real reading.
    const LANDMARK: (f64, f64) = (-33.8568, 151.2153);

    fn on(interval_minutes: u32, last_attempt_epoch: u64) -> State {
        State { enabled: true, interval_minutes, last_attempt_epoch, ..State::default() }
    }

    fn no_address() -> Option<String> {
        None
    }

    fn reading(captured_utc: &str) -> Reading {
        Reading {
            captured_utc: captured_utc.to_string(),
            latitude: LANDMARK.0,
            longitude: LANDMARK.1,
            accuracy_metres: 66.0,
            source: "wifi".to_string(),
            trigger: Trigger::Timer,
        }
    }

    #[test]
    fn the_timer_is_due_once_the_interval_has_run_out_and_not_before() {
        let state = on(30, 1_000);
        assert!(!state.timer_due(1_000 + 30 * 60 - 1));
        assert!(state.timer_due(1_000 + 30 * 60));
        assert!(on(30, 0).timer_due(1_800_000_000), "never tried: due at once");
        assert!(!State { enabled: false, ..on(30, 0) }.timer_due(u64::MAX / 2), "off is never due");
    }

    #[test]
    fn an_interval_of_zero_is_a_minute_not_a_busy_loop() {
        assert!(!on(0, 1_000).timer_due(1_059));
        assert!(on(0, 1_000).timer_due(1_060));
    }

    #[test]
    fn two_passes_more_than_120_seconds_apart_mean_a_wake_read_60_seconds_later() {
        let mut scheduler = Scheduler::default();
        let state = on(60, 10_000);
        assert_eq!(scheduler.due(10_002, &state, &no_address), None);
        scheduler.mark_pass(10_002);
        // Asleep: the next pass is 500 s on.
        assert_eq!(scheduler.due(10_502, &state, &no_address), None, "Wi-Fi needs a minute to rejoin");
        scheduler.mark_pass(10_502);
        assert_eq!(scheduler.due(10_561, &state, &no_address), None);
        assert_eq!(scheduler.due(10_562, &state, &no_address), Some(Trigger::Wake));
    }

    #[test]
    fn a_normal_two_second_gap_is_not_a_wake() {
        let mut scheduler = Scheduler::default();
        let state = on(60, 10_000);
        for now in (10_000..10_600).step_by(2) {
            assert_eq!(scheduler.due(now, &state, &no_address), None);
            scheduler.mark_pass(now);
        }
    }

    #[test]
    fn a_changed_address_is_read_60_seconds_later_and_the_first_sight_is_not_a_change() {
        let mut scheduler = Scheduler::default();
        let state = on(600, 10_000);
        let office = || Some("192.0.2.10".to_string());
        let cafe = || Some("198.51.100.20".to_string());
        assert_eq!(scheduler.due(10_000, &state, &office), None, "the first address is only noted");
        assert_eq!(scheduler.due(10_030, &state, &cafe), None);
        assert_eq!(scheduler.due(10_089, &state, &cafe), None);
        assert_eq!(scheduler.due(10_090, &state, &cafe), Some(Trigger::NetworkChange));
    }

    #[test]
    fn the_address_is_compared_every_30_seconds_not_every_pass() {
        let mut scheduler = Scheduler::default();
        let state = on(600, 10_000);
        let asked = std::cell::Cell::new(0);
        let counting = || {
            asked.set(asked.get() + 1);
            Some("192.0.2.10".to_string())
        };
        for now in 10_000..10_029 {
            scheduler.due(now, &state, &counting);
        }
        assert_eq!(asked.get(), 1);
        scheduler.due(10_030, &state, &counting);
        assert_eq!(asked.get(), 2);
    }

    #[test]
    fn a_triggered_reading_is_limited_to_one_per_five_minutes_and_waits_rather_than_vanishing() {
        let mut scheduler = Scheduler::default();
        let state = on(600, 10_000);
        scheduler.started(10_100, Trigger::Wake);
        // A network change wants a reading 100 s after that one.
        scheduler.network_at = Some(10_200);
        assert_eq!(scheduler.due(10_250, &state, &no_address), None, "inside the five minutes");
        assert_eq!(scheduler.due(10_100 + TRIGGER_LIMIT_SECS - 1, &state, &no_address), None);
        assert_eq!(scheduler.due(10_100 + TRIGGER_LIMIT_SECS, &state, &no_address), Some(Trigger::NetworkChange));
    }

    #[test]
    fn a_timer_reading_is_not_held_back_by_the_trigger_limit_and_answers_what_waits() {
        let mut scheduler = Scheduler::default();
        let state = on(1, 0);
        scheduler.started(100, Trigger::Wake);
        scheduler.wake_at = Some(150);
        assert_eq!(scheduler.due(160, &state, &no_address), Some(Trigger::Timer));
        scheduler.started(160, Trigger::Timer);
        assert_eq!(scheduler.wake_at, None);
        assert_eq!(scheduler.last_triggered_at, Some(100), "a timer reading is not a triggered one");
    }

    #[test]
    fn a_triggered_reading_restarts_the_timer() {
        let mut state = on(30, 1_000);
        assert!(state.timer_due(1_000 + 30 * 60));
        state.record_attempt(1_000 + 20 * 60); // a wake reading, ten minutes before the timer was due
        assert!(!state.timer_due(1_000 + 30 * 60));
        assert!(state.timer_due(1_000 + 50 * 60));
    }

    #[test]
    fn off_gives_no_readings_and_forgets_what_was_waiting() {
        let mut scheduler = Scheduler::default();
        scheduler.wake_at = Some(5);
        scheduler.network_at = Some(5);
        assert_eq!(scheduler.due(1_000, &State::default(), &no_address), None);
        assert_eq!((scheduler.wake_at, scheduler.network_at), (None, None));
    }

    #[test]
    fn the_buffer_keeps_500_and_drops_the_oldest() {
        let mut readings: Vec<Reading> = (0..510)
            .map(|n| reading(&format!("2026-12-16T{:02}:{:02}:00.000Z", n / 60, n % 60)))
            .collect();
        let now = captured_epoch("2026-12-16T23:59:00.000Z").unwrap();
        prune(&mut readings, now);
        assert_eq!(readings.len(), MAX_PENDING);
        assert_eq!(readings[0].captured_utc, "2026-12-16T00:10:00.000Z", "the first ten went");
        assert_eq!(readings[MAX_PENDING - 1].captured_utc, "2026-12-16T08:29:00.000Z");
    }

    #[test]
    fn the_buffer_drops_readings_older_than_30_days_and_ones_it_cannot_date() {
        let now = captured_epoch("2026-12-16T00:00:00.000Z").unwrap();
        let mut readings = vec![
            reading("2026-11-15T23:59:59.000Z"), // 30 days and a second
            reading("2026-11-16T00:00:00.000Z"), // exactly 30 days: kept
            reading("not a time"),
            reading("2026-12-15T00:00:00.000Z"),
        ];
        prune(&mut readings, now);
        let kept: Vec<&str> = readings.iter().map(|r| r.captured_utc.as_str()).collect();
        assert_eq!(kept, ["2026-11-16T00:00:00.000Z", "2026-12-15T00:00:00.000Z"]);
    }

    #[test]
    fn the_buffer_survives_a_save_and_load_and_an_empty_one_is_no_file() {
        let dir = std::env::temp_dir().join(format!("kintsugi-location-test-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("location-pending.json");
        let readings = vec![reading("2026-12-16T03:04:05.123Z")];
        save_pending(&path, &readings).unwrap();
        assert_eq!(load_pending(&path), readings);
        save_pending(&path, &[]).unwrap();
        assert!(!path.exists());
        assert!(load_pending(&path).is_empty());
        let _ = std::fs::remove_dir_all(&dir);
    }

    fn ok_line(source: &str) -> String {
        format!(
            r#"{{"status":"ok","latitude":{},"longitude":{},"accuracyMetres":66.0,"source":"{source}","capturedUtc":"2026-12-16T03:04:05.123Z","detail":""}}"#,
            LANDMARK.0, LANDMARK.1
        )
    }

    #[test]
    fn an_ok_line_becomes_a_reading_and_every_source_is_mapped() {
        for (given, wanted) in [
            ("satellite", "satellite"),
            ("wifi", "wifi"),
            ("cellular", "cellular"),
            ("ipAddress", "ipAddress"),
            ("unknown", "unknown"),
            ("Obfuscated", "unknown"),
        ] {
            let outcome = parse_output(&format!("noise\n{}\n", ok_line(given)));
            assert_eq!(outcome.status, "ok");
            let fix = outcome.reading.unwrap();
            assert_eq!(fix.source, wanted);
            assert_eq!(fix.captured_utc, "2026-12-16T03:04:05.123Z");
            assert_eq!((fix.latitude, fix.longitude, fix.accuracy_metres), (LANDMARK.0, LANDMARK.1, 66.0));
        }
    }

    #[test]
    fn every_failure_status_is_kept_with_its_detail_and_no_reading() {
        for status in ["deviceLocationOff", "serviceDisabled", "accessDenied", "noFix", "error"] {
            let outcome = parse_output(&format!(r#"{{"status":"{status}","detail":"why"}}"#));
            assert_eq!(outcome, Outcome { status: status.to_string(), detail: "why".to_string(), reading: None });
        }
    }

    #[test]
    fn anything_unreadable_is_an_error_never_a_reading() {
        for text in [
            "",
            "no json here",
            "{not json}",
            r#"{"status":"flying"}"#,
            r#"{"status":"ok"}"#,
            r#"{"status":"ok","latitude":95,"longitude":0,"accuracyMetres":1,"capturedUtc":"2026-12-16T03:04:05.123Z"}"#,
            r#"{"status":"ok","latitude":0,"longitude":181,"accuracyMetres":1,"capturedUtc":"2026-12-16T03:04:05.123Z"}"#,
            r#"{"status":"ok","latitude":0,"longitude":0,"accuracyMetres":-1,"capturedUtc":"2026-12-16T03:04:05.123Z"}"#,
            r#"{"status":"ok","latitude":0,"longitude":0,"accuracyMetres":1,"capturedUtc":"yesterday"}"#,
        ] {
            let outcome = parse_output(text);
            assert_eq!(outcome.status, "error", "{text}");
            assert!(outcome.reading.is_none(), "{text}");
        }
    }

    #[test]
    fn a_time_is_sent_in_utc_to_the_millisecond() {
        assert_eq!(normalise_time("2026-12-16T14:04:05.123456789+11:00").unwrap(), "2026-12-16T03:04:05.123Z");
        assert_eq!(normalise_time("2026-12-16T03:04:05Z").unwrap(), "2026-12-16T03:04:05.000Z");
        assert!(normalise_time("2026-12-16").is_none());
    }

    #[test]
    fn the_script_names_every_status_and_source_the_contract_has() {
        for word in STATUSES.iter().filter(|s| **s != "ok") {
            assert!(SCRIPT.contains(&format!("'{word}'")), "location.ps1 never says {word}");
        }
        for word in SOURCES {
            assert!(SCRIPT.contains(&format!("'{word}'")), "location.ps1 never says {word}");
        }
        assert!(SCRIPT.is_ascii(), "Windows PowerShell 5.1 reads the file in the ANSI code page");
        assert!(!SCRIPT.contains("ConsentStore"), "the script never reads or writes consent");
        assert!(!SCRIPT.contains("Set-ItemProperty") && !SCRIPT.contains("New-ItemProperty"), "the script changes nothing");
    }

    #[test]
    fn the_script_runs_from_its_own_file() {
        crate::os_update::assert_runs_from_its_own_file(&config::location_script_path(), "location.ps1", SCRIPT);
    }

    #[test]
    fn the_state_and_pending_files_are_locked_to_system_and_administrators() {
        let dir = std::env::temp_dir().join(format!("kintsugi-location-acl-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("location-pending.json");
        save_pending(&path, &[reading("2026-12-16T03:04:05.123Z")]).unwrap();
        let acl = std::process::Command::new("icacls").arg(&path).output().unwrap();
        let acl = String::from_utf8_lossy(&acl.stdout).to_string();
        assert!(acl.contains("NT AUTHORITY\\SYSTEM") || acl.contains("SYSTEM:"), "{acl}");
        assert!(!acl.contains("Users:"), "no Users entry: {acl}");
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn the_request_matches_the_servers_contract() {
        let readings = [Reading { trigger: Trigger::NetworkChange, source: "ipAddress".to_string(), ..reading("2026-12-16T03:04:05.123Z") }];
        let body = serde_json::to_value(Report { serial_number: "SN1", readings: &readings, status: "ok", status_detail: None }).unwrap();
        assert_eq!(
            body,
            serde_json::json!({
                "serialNumber": "SN1",
                "readings": [{
                    "capturedUtc": "2026-12-16T03:04:05.123Z",
                    "latitude": LANDMARK.0,
                    "longitude": LANDMARK.1,
                    "accuracyMetres": 66.0,
                    "source": "ipAddress",
                    "trigger": "networkChange",
                }],
                "status": "ok",
                "statusDetail": null,
            })
        );
        for (trigger, word) in [(Trigger::Timer, "timer"), (Trigger::Wake, "wake"), (Trigger::NetworkChange, "networkChange")] {
            assert_eq!(serde_json::to_value(trigger).unwrap(), word);
        }
        let status_only = serde_json::to_value(Report { serial_number: "SN1", readings: &[], status: "noFix", status_detail: Some("x") }).unwrap();
        assert_eq!(status_only["readings"], serde_json::json!([]));
    }

    #[test]
    fn the_servers_answer_is_read_and_an_older_one_without_location_is_not_an_error() {
        let answer: Answer =
            serde_json::from_str(r#"{"accepted":1,"skipped":0,"location":{"enabled":true,"intervalMinutes":30}}"#).unwrap();
        assert_eq!(answer.location, Some(Setting { enabled: true, interval_minutes: 30 }));
        let bare: Answer = serde_json::from_str(r#"{"accepted":0,"skipped":0}"#).unwrap();
        assert_eq!(bare.location, None);
    }

    #[test]
    fn a_4xx_drops_the_batch_but_a_5xx_a_timeout_and_a_lost_network_keep_it() {
        let rejected = |code: &str| anyhow::anyhow!("request rejected (HTTP {code}): body");
        assert!(is_permanent_rejection(&rejected("400 Bad Request")));
        assert!(is_permanent_rejection(&rejected("404 Not Found")));
        assert!(!is_permanent_rejection(&rejected("408 Request Timeout")));
        assert!(!is_permanent_rejection(&rejected("429 Too Many Requests")));
        assert!(!is_permanent_rejection(&rejected("503 Service Unavailable")));
        assert!(!is_permanent_rejection(&anyhow::anyhow!("failed after 3 attempts: error sending request")));
    }

    #[test]
    fn the_fix_up_reads_the_service_start_type_and_clears_only_policies_set_to_one() {
        let qc = "[SC] QueryServiceConfig SUCCESS\n\nSERVICE_NAME: lfsvc\n        TYPE               : 20  WIN32_SHARE_PROCESS\n        START_TYPE         : 4   DISABLED\n";
        assert_eq!(parse_start_type(qc), Some(4));
        assert_eq!(parse_start_type(&qc.replace("4   DISABLED", "3   DEMAND_START")), Some(3));
        assert_eq!(parse_start_type("nothing"), None);
        assert_eq!(
            policies_to_clear(&[("DisableLocation", Some(1)), ("DisableWindowsLocationProvider", Some(0))]),
            ["DisableLocation"]
        );
        assert!(policies_to_clear(&[("DisableLocation", None), ("DisableWindowsLocationProvider", Some(2))]).is_empty());
        // The only values this module may ever write: never the consent policy or store.
        assert_eq!(POLICY_VALUES, ["DisableLocation", "DisableWindowsLocationProvider"]);
    }

    #[test]
    fn the_servers_setting_is_kept_and_off_deletes_the_pending_file() {
        let dir = std::env::temp_dir().join(format!("kintsugi-location-apply-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let (state_path, pending_path) = (dir.join("state.json"), dir.join("pending.json"));
        save_pending(&pending_path, &[reading("2026-12-16T03:04:05.123Z")]).unwrap();

        apply_setting_at(&state_path, &pending_path, &Setting { enabled: true, interval_minutes: 15 });
        let state = load_state(&state_path);
        assert!(state.enabled && state.interval_minutes == 15);
        assert!(pending_path.exists(), "on keeps what is waiting");

        apply_setting_at(&state_path, &pending_path, &Setting { enabled: false, interval_minutes: 15 });
        assert!(!load_state(&state_path).enabled);
        assert!(!pending_path.exists(), "off deletes it");
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn a_restart_keeps_the_interval_and_the_switch() {
        let dir = std::env::temp_dir().join(format!("kintsugi-location-state-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("state.json");
        let state = State { enabled: true, interval_minutes: 20, last_attempt_epoch: 123, last_status: "ok".into(), ..State::default() };
        save_state(&path, &state);
        assert_eq!(load_state(&path), state);
        assert_eq!(load_state(&dir.join("missing.json")), State::default());
        let _ = std::fs::remove_dir_all(&dir);
    }
}
