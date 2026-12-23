//! Runs the restart policy ([`crate::restart_policy`]) in the service, against the real machine. By default **a dry
//! run**: it reads what is true, decides, logs what it would do, and does nothing else. A restart that is wrong costs
//! somebody's open work, so what the policy *would* do is watched on real devices first. Two switches turn on more: the
//! prompts ([`prompts_enabled`], see `restart_prompt`) and the policy restarting the host itself ([`enforcement_enabled`]).
//! Each is on where the fleet's rollout says so (the admin UI's Restart Policy page, sent in the check-in answer and kept by
//! `restart_config`) or where an administrator created its file in the state directory for this host alone
//! (`restart-prompts-enabled`, `restart-enforcement-enabled`).
//!
//! **Enforcement.** With it on, a quiet restart (idle, quiet hours, no call) is ordered silently, and at the deadline a
//! forced one, through [`os_update::restart`]: `shutdown.exe /r /t 60`, so Windows shows its own last minute. This is
//! the policy's own authority and does not go through `queue::restart_decision`, which only restarts within ten minutes
//! of an install and defers for a locked session: a quiet restart is for the locked, idle laptop at night, and the
//! deadline is three days of warnings old. What stands in the way instead:
//! - **A forced restart needs the prompts on**, or nobody would ever have been warned.
//! - **A restart is never ordered before the person has had a whole countdown.** A laptop that slept through the deadline
//!   wakes to a fresh countdown, not an instant restart (`Saved::warned_since`).
//! - **Both are re-checked right before the restart**: the switch still exists and Windows still says one is needed.
//!   The kill switch is the rollout set back to Off (reaching each host at its next check-in) and, on a host switched on
//!   by hand, deleting `restart-enforcement-enabled`.
//! - **Never under Kintsugi's own servicing**: while it downloads or installs Windows updates (a feature upgrade, a repair
//!   install and a `wusa` package included) the restart waits, and the next tick orders it ([`servicing_under_way`]). The tray's
//!   Restart now waits for the same thing, and no reminder, warning or countdown is shown meanwhile (`Snapshot::servicing`).
//! - **Once per ten minutes**: an order is not repeated while Windows' own countdown runs.
//! - A host whose tray is not running gets the same schedule as a plain Windows message ([`fallback_notice`]).
//!
//! **Why the service.** The deadline is enforced even when the tray is not running, and only the service can
//! restart the host, so the engine lives here. The tray will be the display and the buttons.
//!
//! What it reads, once a minute ([`TICK_SECONDS`]):
//! - **A restart is needed**: [`os_update::reboot_pending`], the registry keys Windows itself sets, or the host has been up
//!   for the policy's `maxUptimeDays` ([`up_too_long`]; off at 0). Uptime is `GetTickCount64`, which counts sleep and is
//!   not reset by a shutdown with Fast Startup, so only a real restart ends that cycle. The reminder then says how many
//!   days, not that updates are installed (`PromptView::Notify::up_days`).
//! - **Idle**: no keyboard or mouse for [`IDLE_AFTER_SECS`] in any session, read per session from Windows
//!   (`presence::idle_seconds`). Nobody logged on is idle. Unreadable counts as busy.
//! - **A call**: the camera or microphone in use, from each signed-in person's own privacy settings
//!   ([`call_in_progress`]). Presentation and full-screen detection needs the person's own session, so it comes
//!   with the tray. Unreadable counts as no call, which is the one input where that errs towards restarting;
//!   it matters only when enforcement is switched on.
//! - **Device local time**, for quiet hours.
//! - **Groups**: a Windows Server is in `servers`. Meeting rooms and the rest come from the server's policy later.
//!
//! A *cycle* starts when Windows has asked for a restart for [`OPEN_AFTER_TICKS`] (15) readings in a row, and its
//! deadline counts from the first of them. Not the first reading (IP-1221): Windows holds its restart key for 25 s to
//! 9 min 5 s while it services itself and then drops it with no restart (13 times in one working day on one PC), and
//! each of those used to start a reminder. A real pending restart stays until the reboot, so the wait costs nothing;
//! the accepted costs are that a restart Kintsugi's own install needs is reminded 15 minutes later, and the policy's
//! quiet-hours restart of an idle PC waits 15 readings too. The admin UI may still show "Restart needed" for a blip,
//! because registration reads the key directly. A run that stops short is logged once and forgotten.
//! A cycle ends when Windows no longer says one is needed.
//! The flag has to be clear for [`CLEAR_TICKS_TO_END`] ticks in a row, so one unreadable key cannot end a cycle and
//! start a fresh deadline. The cycle and the last report are kept in `restart-policy.json`.
//!
//! The report cannot yet tell the person's restart from their shutdown; both read as a restart ended it.
//!
//! **The prompts.** Alongside the log, each tick leaves the screen the tray should show (`Saved::view`) and the tray
//! polls for it ([`answer`], from `queue::RequestKind::RestartPrompt`; see `restart_prompt`). The poll also carries
//! whether the person is presenting, which feeds the "in a call" input for the next [`TICK_SECONDS`]. A choice from the
//! tray is honoured only while a cycle is active, and none of it happens unless [`prompts_enabled`].

use serde::{Deserialize, Serialize};

use std::sync::atomic::{AtomicBool, AtomicI64, Ordering};
use std::sync::Mutex;

use crate::queue::{self, RestartDecision};
use crate::restart_policy::{Action, Decision, Inputs, Method, RestartPolicy, RestartReport, RestartState, Surface, UserEnd};
use crate::restart_prompt::{self, Command, PromptView, Reply};
use crate::{config, logging, os_update, presence, restart_config};

/// Whether the policy may restart this host itself: where the fleet's rollout is `enforce` (set on the admin UI's Restart
/// Policy page and saved from the check-in, see `restart_config`), or where an administrator has created
/// `restart-enforcement-enabled` in the state directory to switch this one host on. Off everywhere else, so nothing restarts
/// by surprise.
pub fn enforcement_enabled() -> bool {
    config::restart_enforcement_flag_path().exists() || restart_config::current_rollout().enforces()
}

/// An order is not repeated within this long: Windows' own countdown is running, and a second `shutdown.exe` would
/// only be refused. A restart that was aborted by the person is ordered again after it.
const ORDER_REPEAT_SECS: i64 = 10 * 60;

/// A plain-message notice for a host with no tray is sent at most this often while the final warning and the countdown last.
const NOTICE_REPEAT_SECS: i64 = 5 * 60;

/// How often the service looks.
pub const TICK_SECONDS: u64 = 60;

/// No input for this long is idle.
const IDLE_AFTER_SECS: i64 = 15 * 60;

/// A camera or microphone that has been "in use" for longer than this is a stale record (a program that crashed
/// holding it), not a call.
const MAX_CALL_AGE_SECS: i64 = 12 * 60 * 60;

/// Consecutive ticks with no restart pending before the cycle is over.
const CLEAR_TICKS_TO_END: u32 = 2;

/// Consecutive ticks with a restart pending before a cycle opens (IP-1221). Windows holds its restart key for a few
/// seconds to a few minutes while it services itself and then drops it with no restart: on one PC on 15 Dec 2026 that
/// happened 13 times in a working day, for 25 s to 9 min 5 s each, and every one started a reminder. The longest was
/// 9 min 5 s, so 15 readings clears it with room to spare. A real pending restart stays until the reboot, so waiting
/// costs nothing; this is [`CLEAR_TICKS_TO_END`]'s idea at the start of a cycle.
const OPEN_AFTER_TICKS: u32 = 15;

/// How long a reminder waits for the tray to collect it. It is delivered once: a tray that is not running at the time
/// simply never shows it, and the next one comes with the next reminder.
const NOTIFY_VALID_SECS: i64 = 10 * 60;

/// How long a warning or countdown screen stays current after the tick that set it; every tick sets it again.
const WARNING_VALID_SECS: i64 = 3 * 60;

/// The final warning comes back at most this often if it is closed.
const FINAL_WARNING_REPEAT_SECS: i64 = 5 * 60;

/// How long a "presenting" answer from the tray counts as a call. The tray asks every 30 seconds.
const PRESENTING_VALID_SECS: i64 = 3 * 60;

/// Until when (Unix seconds) the person was last reported to be presenting or full-screen. Set by [`answer`].
static PRESENTING_UNTIL: AtomicI64 = AtomicI64::new(0);

/// Held for every load-modify-save of `restart-policy.json`, so a tick and a prompt request never write over each
/// other's change. Both run on the worker thread today; the lock keeps that from being a thing to remember.
static STATE_LOCK: Mutex<()> = Mutex::new(());

/// When the policy last ordered a restart (Unix seconds, 0 for none), kept in memory for [`watch_kill_switch`].
static ORDERED_AT: AtomicI64 = AtomicI64::new(0);

/// How long after an order the kill switch can still abort it: Windows' countdown is `MIN_RESTART_DELAY_SECONDS` long.
const ABORT_WINDOW_SECS: i64 = crate::queue::MIN_RESTART_DELAY_SECONDS as i64;

/// Set when this host has been removed from the fleet: the worker stops ticking.
static STOPPED: AtomicBool = AtomicBool::new(false);

/// Stops the worker's ticks (the host was removed).
pub fn stop() {
    STOPPED.store(true, Ordering::SeqCst);
}

/// Starts the restart worker: the policy's once-a-minute [`tick`] and the answers to the tray's prompt requests, on a
/// thread of their own. They used to run on the service's main loop, which a check-in, a pre-download or a patch can
/// hold for many minutes; a tray whose poll or "I'm busy" goes unanswered that long gives up and drops the choice.
/// The queue is looked at every second, as the tray itself polls for a result once a second.
pub fn spawn_worker(shutdown: std::sync::Arc<AtomicBool>) {
    std::thread::spawn(move || {
        let mut next_tick_at = now_epoch() + TICK_SECONDS as i64;
        while !shutdown.load(Ordering::SeqCst) && !STOPPED.load(Ordering::SeqCst) {
            crate::queue::process_restart_prompts(&config::queue_dir(), &|body| Ok(answer(body)));
            crate::queue::process_browser_prompts(&config::queue_dir(), &|body| Ok(crate::browser_probe::answer(body)));
            watch_kill_switch();
            if now_epoch() >= next_tick_at {
                tick();
                next_tick_at = now_epoch() + TICK_SECONDS as i64;
            }
            std::thread::sleep(std::time::Duration::from_secs(1));
        }
    });
}

/// Whether the prompts are switched on: where the fleet's rollout is `prompts` or `enforce`, or where an administrator has
/// created `restart-prompts-enabled` in the state directory (which a standard user cannot write) for this host alone. Off
/// everywhere else, so a release changes nothing for the fleet until the server says so.
pub fn prompts_enabled() -> bool {
    config::restart_prompts_flag_path().exists() || restart_config::current_rollout().prompts()
}

/// Everything kept between ticks.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct Saved {
    #[serde(default)]
    pub state: Option<RestartState>,
    #[serde(default)]
    pub clear_ticks: u32,
    /// The time of the first reading in the current run of "restart needed" readings while no cycle is open
    /// ([`OPEN_AFTER_TICKS`]). The cycle's deadline counts from here. `#[serde(default)]` so a file written by an
    /// agent before IP-1221 still loads.
    #[serde(default)]
    pub pending_since: Option<i64>,
    /// How many readings in a row that run has had.
    #[serde(default)]
    pub pending_ticks: u32,
    /// What was last logged, so the same decision is not logged every minute.
    #[serde(default)]
    pub last_logged: Option<String>,
    #[serde(default)]
    pub last_report: Option<RestartReport>,
    /// Whether `last_report` has reached the server. Set false when a cycle ends, true once the server took it, so a
    /// failed send is tried again at the next check-in.
    #[serde(default)]
    pub report_sent: bool,
    /// The screen the tray should show, left by the last tick that wanted one, and when it stops being current.
    #[serde(default)]
    pub view: Option<PromptView>,
    #[serde(default)]
    pub view_expires_at: i64,
    /// When the tray last collected `view`; a reminder is collected once.
    #[serde(default)]
    pub view_delivered_at: Option<i64>,
    /// When the final warning or countdown of this deadline was first *delivered*: the tray collected it, or `msg.exe`
    /// showed it. Never set while the prompts are off. Cleared after a sleep ([`note_tick`]) and when the deadline moves
    /// back. A forced restart waits a whole countdown from here, so nobody is restarted who was not warned.
    #[serde(default)]
    pub warned_since: Option<i64>,
    /// When a restart was last ordered, so it is not ordered again while Windows' own countdown runs.
    #[serde(default)]
    pub restart_ordered_at: Option<i64>,
    /// A restart decided this tick and not yet carried out; `tick` takes it. Never left on disk by a finished tick.
    #[serde(default)]
    pub pending_order: Option<Method>,
    /// A plain-message notice decided this tick for a host with no tray; `tick` takes it.
    #[serde(default)]
    pub pending_notice: Option<String>,
    #[serde(default)]
    pub last_notice_at: Option<i64>,
    /// Whether `pending_notice` is a warning (final warning or countdown), which counts as "warned" once shown.
    #[serde(default)]
    pub pending_notice_warns: bool,
    /// When the last tick ran while a cycle was open. A gap much longer than a tick means the host slept.
    #[serde(default)]
    pub last_tick_at: Option<i64>,
    /// Whether "the prompts are off" has been logged for this cycle, so it is said once and not every tick.
    #[serde(default)]
    pub logged_prompts_off: bool,
    /// When Windows' own servicing (TiWorker and the like) was first seen running by an order this cycle, without a break
    /// ([`windows_servicing_verdict`]). Cleared when Windows is idle at an order and when the cycle ends.
    #[serde(default)]
    pub windows_busy_since: Option<i64>,
    /// Whether "Windows has been busy for 2 hours; restarting anyway" has been logged for this run of busy readings.
    #[serde(default)]
    pub windows_busy_cap_logged: bool,
    /// When "held, Windows is still installing" was last logged: at most every [`HELD_LOG_REPEAT_SECS`].
    #[serde(default)]
    pub last_held_log_at: Option<i64>,
    /// When a restart refused by the loop guard was last logged: at most every [`HELD_LOG_REPEAT_SECS`].
    #[serde(default)]
    pub last_refused_log_at: Option<i64>,
    /// The restart last ordered and not yet confirmed ([`confirm_order`]).
    #[serde(default)]
    pub order_check: Option<OrderCheck>,
}

/// A restart the policy ordered, kept until Windows' event log has been asked whether it started.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub struct OrderCheck {
    pub ordered_at: i64,
    /// The event log has been asked (or could not be): once per order.
    pub checked: bool,
    pub fell_back: bool,
}

/// The restart policy's own restart waits this long at most for Windows' servicing to finish: a hung `TiWorker.exe` must
/// not block the restart that usually clears it.
const WINDOWS_BUSY_CAP_SECS: i64 = 2 * 60 * 60;
/// A repeated hold or refusal is logged this often at most.
const HELD_LOG_REPEAT_SECS: i64 = 10 * 60;
/// How long after an order Windows is given to log event 1074 before it is asked.
const CONFIRM_AFTER_SECS: i64 = 120;
/// Image names of Windows' own servicing: while any runs, the policy does not restart.
const SERVICING_PROCESSES: [&str; 6] = ["TiWorker.exe", "TrustedInstaller.exe", "dism.exe", "DismHost.exe", "SetupHost.exe", "setupprep.exe"];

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

/// What the server is told about a finished cycle, as `Kintsugi.Application/RestartPolicy/Commands/ReportRestart` reads it.
/// `method` goes by the variant's name ("Quiet", "User", "Shutdown", "Forced"), which is the server's `RestartMethod`.
#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
struct ReportRestartRequest<'a> {
    serial_number: &'a str,
    required_at_utc: String,
    deadline_at_utc: String,
    method: Method,
    snoozes_used: u32,
    extension_used: bool,
    call_grace_used: bool,
}

fn rfc3339(epoch: i64) -> Option<String> {
    time::OffsetDateTime::from_unix_timestamp(epoch).ok()?.format(&time::format_description::well_known::Rfc3339).ok()
}

fn request<'a>(serial_number: &'a str, report: &RestartReport) -> Option<ReportRestartRequest<'a>> {
    Some(ReportRestartRequest {
        serial_number,
        required_at_utc: rfc3339(report.required_at)?,
        deadline_at_utc: rfc3339(report.deadline_at)?,
        // A cycle with no way of ending recorded has nothing to report.
        method: report.method?,
        snoozes_used: report.snoozes_used,
        extension_used: report.extension_used,
        call_grace_used: report.call_grace_used,
    })
}

/// Hands a finished cycle's report to `send` once, and remembers that it went. A failed send leaves it to be tried again.
/// Pure apart from `send`, so every case is tested.
fn report_if_pending(saved: &mut Saved, serial_number: &str, send: impl FnOnce(&ReportRestartRequest) -> anyhow::Result<()>) -> bool {
    if saved.report_sent {
        return false;
    }
    let Some(report) = saved.last_report.as_ref() else { return false };
    let Some(body) = request(serial_number, report) else {
        saved.report_sent = true;
        return false;
    };
    match send(&body) {
        Ok(()) => {
            saved.report_sent = true;
            true
        }
        Err(err) => {
            logging::warn(&format!("could not report the restart: {err:#}"));
            false
        }
    }
}

/// Tells the server how the last restart cycle ended, if it has not been told. Best-effort, like the health report: a
/// failure is logged and never fails the check-in it rides on. The server keeps one report per cycle, so a repeat is harmless.
pub fn report_to_server(client: &reqwest::blocking::Client, config: &config::Config, serial_number: &str) {
    let path = config::restart_policy_state_path();
    let mut saved = Saved::load(&path);
    let was_sent = saved.report_sent;
    let sent = report_if_pending(&mut saved, serial_number, |body| {
        let response = client.post(config.restart_reports_url()).json(body).send()?;
        if response.status().is_success() {
            Ok(())
        } else {
            anyhow::bail!("the server rejected it (HTTP {})", response.status())
        }
    });
    if sent {
        logging::info("reported the finished restart to the server");
    }
    if saved.report_sent != was_sent {
        // Only the flag changed. Reload so a tick's changes since the load are not overwritten, and set it only if it is
        // still the same cycle's report.
        let mut latest = Saved::load(&path);
        if latest.last_report == saved.last_report {
            latest.report_sent = true;
            latest.save(&path);
        }
    }
}

/// What was read this tick.
#[derive(Debug, Clone)]
pub struct Snapshot {
    pub now: i64,
    pub local_minute_of_day: u32,
    pub restart_pending: bool,
    /// Days up, when the restart is pending only because of them: Windows itself asks for none. For the reminder's words.
    pub up_days: Option<u32>,
    pub idle: bool,
    pub in_call: bool,
    pub tray_running: bool,
    pub groups: Vec<String>,
    /// [`enforcement_enabled`]: whether a restart the policy decides on is carried out, or only logged.
    pub enforce: bool,
    /// [`prompts_enabled`]: whether anybody is being shown the warnings. A forced restart needs it.
    pub prompts_on: bool,
    /// [`servicing_under_way`], read only while a restart is pending: Kintsugi's own Windows servicing, while which the
    /// policy shows and decides nothing.
    pub servicing: Option<&'static str>,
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

/// The tag at the start of every log line: a dry run says so.
fn tag(enforce: bool) -> &'static str {
    if enforce {
        "restart policy"
    } else {
        "restart policy (dry run)"
    }
}

/// Records that a tick ran. After a gap of more than two ticks the host was asleep (or the service was stopped), and a
/// warning delivered before it is no warning at all: the person who closed the lid during the final warning must get a
/// fresh one, not a restart on waking.
fn note_tick(saved: &mut Saved, now: i64) {
    if saved.last_tick_at.is_some_and(|last| now - last > 2 * TICK_SECONDS as i64) {
        saved.warned_since = None;
    }
    saved.last_tick_at = Some(now);
}

/// One step: updates `saved` and returns the lines to log. A restart or a notice it decides on is left in
/// `saved.pending_order` / `saved.pending_notice` for [`tick`] to carry out. Pure, so every case is tested.
pub fn advance(policy: &RestartPolicy, saved: &mut Saved, snapshot: &Snapshot) -> Vec<String> {
    let mut log = Vec::new();
    let tag = tag(snapshot.enforce);
    if saved.state.is_some() || snapshot.restart_pending {
        note_tick(saved, snapshot.now);
    }

    if !snapshot.restart_pending {
        if saved.state.is_none() && saved.pending_ticks > 0 {
            log.push(format!(
                "{tag}: Windows asked for a restart for {} minute(s), then stopped; no reminder",
                saved.pending_ticks
            ));
            saved.pending_since = None;
            saved.pending_ticks = 0;
            saved.last_tick_at = None;
        }
        if let Some(state) = saved.state.as_mut() {
            saved.clear_ticks += 1;
            if saved.clear_ticks >= CLEAR_TICKS_TO_END {
                policy.step(state, &Inputs { ended: Some(UserEnd::Restart), ..snapshot.inputs() });
                let report = policy.report(state);
                log.push(format!("{tag}: the restart is done ({:?})", report.method));
                saved.last_report = Some(report);
                saved.report_sent = false;
                saved.state = None;
                saved.clear_ticks = 0;
                saved.last_logged = None;
                saved.view = None;
                saved.warned_since = None;
                saved.restart_ordered_at = None;
                saved.last_notice_at = None;
                saved.last_tick_at = None;
                saved.logged_prompts_off = false;
                saved.windows_busy_since = None;
                saved.windows_busy_cap_logged = false;
            }
        }
        return log;
    }
    saved.clear_ticks = 0;
    if snapshot.prompts_on {
        saved.logged_prompts_off = false;
    }

    // No cycle opens on the first reading: Windows holds this flag for minutes while it services itself (IP-1221).
    // Readings are counted, not timed, so a run that spans a sleep is not mistaken for a long one. The deadline counts
    // from the first reading, so the wait never moves a real restart's deadline.
    if saved.state.is_none() {
        let since = *saved.pending_since.get_or_insert(snapshot.now);
        saved.pending_ticks += 1;
        if saved.pending_ticks < OPEN_AFTER_TICKS {
            return log;
        }
        log.push(format!("{tag}: a restart is needed"));
        saved.state = Some(RestartState::new(since));
        saved.pending_since = None;
        saved.pending_ticks = 0;
    }
    let state = saved.state.as_mut().expect("a cycle is open");

    // While Kintsugi installs Windows updates the policy waits: no reminder, warning or countdown, no Windows message, no
    // order, and the policy is not stepped, so a reminder that falls due is raised after the install instead of being used
    // up. On Patch Tuesday, 9 Dec 2026, a person restarted from the Start menu sixteen minutes into Kintsugi's install and
    // cut it short (0x800704C7); the policy's own restart already waited, its cards did not. A warning seen before the install
    // no longer counts, so a deadline that passes meanwhile is a fresh countdown afterwards, not a restart.
    if let Some(what) = snapshot.servicing {
        saved.view = None;
        saved.warned_since = None;
        let key = format!("{tag}: holding the restart prompts: {what}");
        if saved.last_logged.as_deref() != Some(key.as_str()) {
            log.push(key.clone());
            saved.last_logged = Some(key);
        }
        return log;
    }

    let decision = policy.step(state, &snapshot.inputs());
    let now = snapshot.now;

    // The person is warned before they are restarted, however long the host was away. "Warned" is `warned_since`: set
    // only when a final warning or countdown was actually delivered (the tray collected it, or msg.exe showed it), with
    // the prompts on. A forced restart waits a whole countdown from there; with no delivered warning, or one that a sleep
    // cleared, it becomes a fresh countdown first. Back in the ordinary phase (an extension was used, say) the next
    // warning starts afresh.
    let mut action = decision.action.clone();
    match action {
        Action::FinalWarning { .. } | Action::Countdown { .. } => {}
        Action::ForceRestart => {
            if snapshot.enforce && snapshot.prompts_on {
                let countdown = policy.schedule(state).2;
                match saved.warned_since {
                    Some(since) if now - since >= countdown => {}
                    other => {
                        state.restart_issued = None;
                        action = Action::Countdown { restart_at: other.unwrap_or(now) + countdown };
                    }
                }
            }
        }
        _ => saved.warned_since = None,
    }

    // A restart the policy decides on is carried out only when enforcement is on (and, for a forced one, the prompts
    // are on too: nobody would have been warned). Otherwise it is only said, and not claimed.
    match action {
        Action::RestartQuietly | Action::ForceRestart => {
            let method = if action == Action::RestartQuietly { Method::Quiet } else { Method::Forced };
            if snapshot.enforce && (method == Method::Quiet || snapshot.prompts_on) {
                if saved.restart_ordered_at.is_none_or(|at| now - at >= ORDER_REPEAT_SECS) {
                    saved.pending_order = Some(method);
                    saved.restart_ordered_at = Some(now);
                }
            } else {
                state.restart_issued = None;
                if snapshot.enforce && !saved.logged_prompts_off {
                    saved.logged_prompts_off = true;
                    log.push(format!("{tag}: the deadline has come, but the prompts are off, so nobody has been warned; not restarting"));
                }
            }
        }
        _ if !snapshot.enforce => state.restart_issued = None,
        _ => {}
    }

    let shown = Decision { action: action.clone(), surface: decision.surface };
    let view = restart_prompt::view_for(&action, policy, state, now).up_for(snapshot.up_days);

    // A host whose tray is not running gets the same schedule as a plain Windows message, but only where the policy is
    // enforcing too (the prompts switch alone shows nothing outside the tray), and never in the middle of a call.
    if shown.surface == Surface::Notification && snapshot.prompts_on && snapshot.enforce && !snapshot.in_call {
        let due_notice = match &view {
            PromptView::Notify { .. } => true,
            PromptView::FinalWarning { .. } | PromptView::Countdown { .. } => saved.last_notice_at.is_none_or(|at| now - at >= NOTICE_REPEAT_SECS),
            PromptView::None => false,
        };
        if due_notice {
            saved.pending_notice = Some(notice_text(&view, now));
            saved.pending_notice_warns = matches!(view, PromptView::FinalWarning { .. } | PromptView::Countdown { .. });
            saved.last_notice_at = Some(now);
        }
    }

    // A prompt is raised once per reminder period, so each one is logged. The warning and the countdown last, so
    // they are logged when they start. "Nothing yet" after a prompt is just the gap between two, and is logged
    // only as the first word of a cycle.
    let key = describe(&shown, snapshot.enforce);
    let changed = saved.last_logged.as_deref() != Some(key.as_str());
    let worth_logging = match shown.action {
        Action::Notify | Action::HeadsUp => true,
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
    refresh_view(saved, view, now);
    log
}

/// What a plain Windows message says for a host whose tray is not running. The warnings are the same ones, in words.
fn notice_text(view: &PromptView, now: i64) -> String {
    match view {
        PromptView::Notify { restart_at: Some(restart_at), urgent: true, .. } => format!(
            "This PC is more than a week behind on updates. It will restart on {}. Please save your work.",
            restart_prompt::format_local(*restart_at)
        ),
        PromptView::Notify { restart_at: Some(restart_at), up_days: Some(days), .. } => format!(
            "This computer has not restarted in {days} days, and it will restart on {}. If you are deploying software or running a long job, plan around that time, or restart it yourself before then.",
            restart_prompt::format_local(*restart_at)
        ),
        PromptView::Notify { restart_at: Some(restart_at), .. } => format!(
            "Security updates are installed on this computer, and it will restart on {} to finish them. If you are deploying software or running a long job, plan around that time, or restart it yourself before then.",
            restart_prompt::format_local(*restart_at)
        ),
        PromptView::Notify { up_days: Some(days), .. } => {
            format!("This computer has not restarted in {days} days and needs a restart. Please save your work and restart it when you can.")
        }
        PromptView::Notify { .. } => {
            "Security updates are installed on this computer and need a restart. Please save your work and restart it when you can.".to_string()
        }
        PromptView::FinalWarning { restart_at, .. } => format!(
            "This computer will restart in {}. Save your work now. {}",
            restart_prompt::minutes_phrase(restart_prompt::minutes_until(*restart_at, now)),
            restart_prompt::CLOSES_LONG_RUNNING
        ),
        PromptView::Countdown { restart_at } => format!(
            "This computer will restart in about {}. Save your work now. {}",
            restart_prompt::minutes_phrase(restart_prompt::minutes_until(*restart_at, now)),
            restart_prompt::CLOSES_LONG_RUNNING
        ),
        PromptView::None => String::new(),
    }
}

/// The program and arguments that show `text` as a plain Windows message in one session: `msg.exe <session id> /TIME:300
/// <text>`, from System32 by full path. Only the console session: `*` would also reach every disconnected session. Arguments,
/// not a shell line, so the text cannot be anything but the text. `msg.exe` ships with Windows Pro, Enterprise and
/// Education, not Home, and shows a dialog without buttons; a toast would need the person's own session.
fn fallback_notice_command(session_id: u32, text: &str) -> (std::path::PathBuf, Vec<String>) {
    let system_root = std::env::var("SystemRoot").unwrap_or_else(|_| r"C:\Windows".to_string());
    (std::path::Path::new(&system_root).join("System32").join("msg.exe"), vec![session_id.to_string(), "/TIME:300".to_string(), text.to_string()])
}

/// Shows `text` in the console session. Answers whether it was shown, which is what makes a warning count as delivered.
fn fallback_notice(text: &str) -> bool {
    let Some(session_id) = presence::console_session_id() else {
        logging::info("restart policy: no console session to show the restart notice in");
        return false;
    };
    let (program, args) = fallback_notice_command(session_id, text);
    match std::process::Command::new(&program).args(&args).output() {
        Ok(output) if output.status.success() => {
            logging::info("restart policy: showed the restart notice as a Windows message (no tray is running)");
            true
        }
        Ok(output) => {
            logging::warn(&format!("restart policy: msg.exe could not show the restart notice ({}): {}", output.status, String::from_utf8_lossy(&output.stderr).trim()));
            false
        }
        Err(err) => {
            logging::warn(&format!("restart policy: could not show the restart notice, msg.exe is missing or failed ({err})"));
            false
        }
    }
}

/// Leaves `view` for the tray to collect. A reminder is new each time the engine raises it; a warning or countdown is the
/// same screen refreshed every tick, so it is only "undelivered" when it first appears or changes kind.
fn refresh_view(saved: &mut Saved, view: PromptView, now: i64) {
    let expires = match view {
        PromptView::None => return,
        PromptView::Notify { .. } => now + NOTIFY_VALID_SECS,
        PromptView::FinalWarning { .. } | PromptView::Countdown { .. } => now + WARNING_VALID_SECS,
    };
    let same_kind = saved.view.as_ref().is_some_and(|old| std::mem::discriminant(old) == std::mem::discriminant(&view));
    if !same_kind || matches!(view, PromptView::Notify { .. }) {
        saved.view_delivered_at = None;
    }
    saved.view = Some(view);
    saved.view_expires_at = expires;
}

/// What the tray's poll gets: the current screen, or nothing. A reminder once; the final warning again only after
/// [`FINAL_WARNING_REPEAT_SECS`]; the countdown every time, because it cannot be put away.
fn collect_view(saved: &mut Saved, now: i64) -> PromptView {
    let Some(view) = saved.view.clone().filter(|_| saved.view_expires_at > now) else { return PromptView::None };
    let deliver = match &view {
        PromptView::Notify { .. } => saved.view_delivered_at.is_none(),
        PromptView::FinalWarning { .. } => saved.view_delivered_at.is_none_or(|at| now - at >= FINAL_WARNING_REPEAT_SECS),
        PromptView::Countdown { .. } => true,
        PromptView::None => false,
    };
    if !deliver {
        return PromptView::None;
    }
    saved.view_delivered_at = Some(now);
    // The tray has it: from here the person has been warned. (Only reachable with the prompts on: `answer` refuses
    // every request otherwise.)
    if matches!(view, PromptView::FinalWarning { .. } | PromptView::Countdown { .. }) {
        saved.warned_since.get_or_insert(now);
    }
    view
}

/// Handles one prompt request against the saved cycle. A request is honoured only while a restart is actually pending
/// and a cycle is open; `restart` is what "Restart now" does (it decides whether it is safe and says what it did).
pub fn answer_with(
    policy: &RestartPolicy,
    saved: &mut Saved,
    command: Command,
    now: i64,
    local_minute_of_day: u32,
    restart: &mut dyn FnMut() -> String,
) -> Reply {
    let nothing = Reply { view: PromptView::None, message: None, notice: None, installing: false, update: None };
    if !saved.state.as_ref().is_some_and(|state| state.outcome.is_none()) {
        return nothing;
    }

    match command {
        Command::Poll => Reply { view: collect_view(saved, now), message: None, notice: None, installing: false, update: None },
        Command::RestartNow => {
            logging::info("restart policy: the person chose Restart now");
            saved.view = None;
            Reply { view: PromptView::None, message: Some(restart()), notice: None, installing: false, update: None }
        }
        Command::Snooze(choice) => {
            let state = saved.state.as_mut().expect("a cycle is open (checked above)");
            let until = policy.snooze(state, choice, now, local_minute_of_day);
            logging::info(&format!("restart policy: the person chose to be reminded {} (not before {until})", choice.as_str()));
            saved.view = None;
            let when = match choice {
                crate::restart_policy::Snooze::OneHour => "in 1 hour",
                crate::restart_policy::Snooze::FourHours => "in 4 hours",
                crate::restart_policy::Snooze::Tonight => "tonight",
            };
            Reply { view: PromptView::None, message: Some(format!("OK. We will remind you {when}.")), notice: None, installing: false, update: None }
        }
        // Handled by `answer` before it gets here.
        Command::NoticeAnswered(_) => nothing,
        Command::Busy => {
            let state = saved.state.as_mut().expect("a cycle is open (checked above)");
            let message = match policy.request_busy_extension(state, now) {
                Ok(deadline) => {
                    logging::info(&format!("restart policy: the person used the \"I'm busy\" extension; the deadline is now {deadline}"));
                    saved.view = None;
                    format!("OK. The restart is postponed by {} hours.", policy.busy_extension_hours)
                }
                Err(reason) => {
                    logging::info(&format!("restart policy: the \"I'm busy\" extension was refused ({reason:?})"));
                    "The extra time has already been used, or it is too late to ask for it.".to_string()
                }
            };
            Reply { view: PromptView::None, message: Some(message), notice: None, installing: false, update: None }
        }
    }
}

/// What "Restart now" does in the service, after a person asked for it and a restart is pending: the same safeguards as
/// any restart, through `queue::restart_now_decision`. When theirs is the only signed-in session, Windows' own one-minute
/// countdown (the 60-second floor, never `/t 0`); a second person at the desk still gets five minutes, nobody logged on
/// one, and a locked, disconnected or unreadable session defers it. It was five minutes for everybody at the desk, the
/// admin's "Patch now" rule, until IP-1180: the person asked, after a card telling them to save their work, so five more
/// minutes was only waiting. Not while Kintsugi is installing
/// Windows updates ([`servicing_under_way`]): the person is asked to restart once they finish, and the reminders go on.
fn restart_now() -> String {
    if let Some(what) = servicing_under_way() {
        logging::info(&format!("restart policy: Restart now waits: {what}"));
        return "Windows updates are still installing, so your computer is not restarting yet. Please restart in a few minutes, once they have finished.".to_string();
    }
    match queue::restart_now_decision(&presence::logged_on_sessions()) {
        RestartDecision::RestartIn(seconds) => match os_update::restart(seconds, os_update::Origin::Person) {
            Ok(()) => format!("Your computer will restart in {}. Save your work.", restart_prompt::minutes_phrase((seconds as i64 / 60).max(1))),
            Err(err) => {
                logging::warn(&format!("could not start the restart the person asked for: {err:#}"));
                "Could not start the restart. Please restart from the Start menu when you are ready.".to_string()
            }
        },
        RestartDecision::Defer(reason) => {
            logging::info(&format!("restart policy: Restart now was deferred: {reason}"));
            "Not restarting right now: somebody else may have unsaved work on this computer. Please restart when you can.".to_string()
        }
    }
}

/// Answers a [`crate::queue::RequestKind::RestartPrompt`]: the body as the tray wrote it, and a JSON [`Reply`] back.
/// Anything unreadable, or any request while the prompts are off, gets "nothing".
pub fn answer(body: &str) -> String {
    let _state = STATE_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
    let nothing = || serde_json::to_string(&Reply { view: PromptView::None, message: None, notice: None, installing: false, update: None }).unwrap_or_default();
    let Some((command, presenting)) = restart_prompt::parse_request(body) else { return nothing() };
    // Not a restart choice: the person answered a notice's card, whatever the restart prompts are doing. Only the Downloads
    // warning's answer is the disk clean-up's; another card's OK must not start the hour before somebody's files are deleted.
    if let Command::NoticeAnswered(kind) = command {
        if answer_starts_downloads_hour(kind) {
            crate::disk_cleanup::note_answered();
        }
        return nothing();
    }
    let mut reply = Reply { view: PromptView::None, message: None, notice: None, installing: false, update: None };
    if prompts_enabled() {
        let now = now_epoch();
        PRESENTING_UNTIL.store(if presenting { now + PRESENTING_VALID_SECS } else { 0 }, Ordering::SeqCst);

        let path = config::restart_policy_state_path();
        let mut saved = Saved::load(&path);
        reply = answer_with(&restart_config::current_policy(), &mut saved, command, now, local_minute_of_day(), &mut restart_now);
        saved.save(&path);
    }
    // Whatever the prompts are doing: a memory test the investigation scheduled, and Downloads about to be emptied by the
    // disk clean-up, and a laptop that must be plugged in for updates to install, are each told about once, on a poll. One a poll; the others wait the 30 seconds to the next.
    if command == Command::Poll {
        reply.notice = crate::hardware_check::take_notice()
            .or_else(crate::disk_cleanup::take_notice)
            .or_else(crate::battery_notice::take_notice);
    }
    // Whatever the prompts are doing too: the tray warns anybody who shuts down under an install.
    reply.installing = installing_windows();
    // And the card that says so, and then how it ended (IP-1278).
    reply.update = crate::update_notice::notice();
    serde_json::to_string(&reply).unwrap_or_else(|_| nothing())
}

fn describe(decision: &Decision, enforce: bool) -> String {
    let what = match (&decision.action, enforce) {
        (Action::Nothing, _) => "nothing to do yet".to_string(),
        (Action::RestartQuietly, false) => "would restart quietly now".to_string(),
        (Action::RestartQuietly, true) => "restarting quietly now".to_string(),
        (Action::Notify, _) => "would show the restart prompt".to_string(),
        (Action::HeadsUp, _) => "would show the restart heads-up with the time".to_string(),
        (Action::FinalWarning { restart_at }, _) => format!("would show the final warning, restart at {restart_at}"),
        (Action::Countdown { restart_at }, _) => format!("would show the countdown, restart at {restart_at}"),
        (Action::ForceRestart, false) => "would force the restart now".to_string(),
        (Action::ForceRestart, true) => "forcing the restart now".to_string(),
    };
    format!("{}: {what} via {:?}", tag(enforce), decision.surface)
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

/// Whether somebody is in a call or presenting right now: the same two inputs the restart policy uses for "in a call".
/// Used to hold back an install of a security agent.
pub fn user_is_busy() -> bool {
    let now = now_epoch();
    call_in_progress(now) || PRESENTING_UNTIL.load(Ordering::SeqCst) > now
}

/// Whether an answered card of this kind is the Downloads warning's.
/// A bare answer (`None`) is a tray from before kinds, whose only card was that warning's.
pub(crate) fn answer_starts_downloads_hour(kind: Option<restart_prompt::NoticeKind>) -> bool {
    matches!(kind, None | Some(restart_prompt::NoticeKind::Downloads))
}

/// The device's own clock, in minutes since local midnight.
pub(crate) fn local_minute_of_day() -> u32 {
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

/// Days this host has been up, when that has reached the policy's `maxUptimeDays` (see `restart_config::days_up_past_limit`).
fn up_too_long() -> Option<u32> {
    // SAFETY: GetTickCount64 takes no arguments and cannot fail.
    let uptime_secs = unsafe { windows_sys::Win32::System::SystemInformation::GetTickCount64() } / 1000;
    restart_config::days_up_past_limit(uptime_secs, restart_config::current_max_uptime_days())
}

/// Windows asks for a restart, or the host has been up too long.
fn restart_needed() -> bool {
    os_update::reboot_pending() || up_too_long().is_some()
}

fn snapshot() -> Snapshot {
    let now = now_epoch();
    let windows_asks = os_update::reboot_pending();
    let up_days = if windows_asks { None } else { up_too_long() };
    let groups = if crate::system_info::is_server() { vec!["servers".to_string()] } else { vec![] };
    let restart_pending = windows_asks || up_days.is_some();
    Snapshot {
        now,
        local_minute_of_day: local_minute_of_day(),
        restart_pending,
        up_days,
        idle: judge_idle(presence::idle_seconds(), presence::logged_on_sessions()),
        in_call: call_in_progress(now) || PRESENTING_UNTIL.load(Ordering::SeqCst) > now,
        tray_running: presence::console_tray_running().unwrap_or(false),
        groups,
        enforce: enforcement_enabled(),
        prompts_on: prompts_enabled(),
        // Only then: the wusa check runs PowerShell, and with nothing pending there is nothing to hold.
        servicing: if restart_pending { servicing_under_way() } else { None },
    }
}

/// The first of [`SERVICING_PROCESSES`] in a process listing (image paths, any case), by name; a listing that failed counts
/// as busy. Pure over the listing, so it is tested.
fn servicing_in(listing: anyhow::Result<Vec<String>>) -> Option<String> {
    match listing {
        Err(_) => Some("the process list could not be read".to_string()),
        Ok(images) => images.iter().find_map(|image| {
            let name = image.rsplit(['\\', '/']).next().unwrap_or(image);
            SERVICING_PROCESSES.iter().find(|busy| busy.eq_ignore_ascii_case(name)).map(|busy| (*busy).to_string())
        }),
    }
}

/// Windows' own servicing: the file name of the first running `TiWorker.exe`, `TrustedInstaller.exe`, `dism.exe`,
/// `DismHost.exe`, `SetupHost.exe` or `setupprep.exe`. Different from [`servicing_under_way`], which is Kintsugi's own
/// install: this is whatever Windows itself is doing, which a restart would cut short.
fn windows_servicing_busy() -> Option<String> {
    servicing_in(crate::running_apps::running_processes().map(|processes| processes.into_iter().map(|(_, image)| image).collect()))
}

/// What a restart the policy is about to order does about Windows' own servicing.
#[derive(Debug, Clone, PartialEq, Eq)]
enum Servicing {
    /// Windows is idle, or has been busy under the cap: go.
    Go,
    /// Windows is still installing (this process): wait for the next tick.
    Hold(String),
    /// Windows has been busy for [`WINDOWS_BUSY_CAP_SECS`] without a break: restart anyway.
    GoAnyway,
}

/// The rule, pure: the busy process (if any), when the run of busy readings began (if one did) and now, to the verdict and
/// the new "busy since". Idle clears the run; the first busy reading starts it; two hours of it ends the wait.
fn windows_servicing_verdict(busy: Option<String>, busy_since: Option<i64>, now: i64) -> (Servicing, Option<i64>) {
    let Some(name) = busy else { return (Servicing::Go, None) };
    let since = busy_since.unwrap_or(now);
    if now - since >= WINDOWS_BUSY_CAP_SECS {
        (Servicing::GoAnyway, Some(since))
    } else {
        (Servicing::Hold(name), Some(since))
    }
}

/// Whether to order the restart a second way: at least [`CONFIRM_AFTER_SECS`] after the order, Windows' event log says
/// **no** restart was logged since, and this order has not already fallen back. An unknown answer (the query failed) never
/// forces one. Pure.
fn should_fall_back(ordered_at: i64, now: i64, logged: Option<bool>, already_fell_back: bool) -> bool {
    !already_fell_back && now - ordered_at >= CONFIRM_AFTER_SECS && logged == Some(false)
}

/// Asks, once per order and no sooner than [`CONFIRM_AFTER_SECS`] after it, whether Windows logged event 1074 since the
/// order, and if it did not orders the restart another way. `may_act` is "enforcement is still on and a restart is still
/// needed": without it the record is dropped. Returns the lines to log. The query and the fallback are passed in, so this is tested.
fn confirm_order(
    saved: &mut Saved,
    now: i64,
    may_act: bool,
    query: impl FnOnce(i64) -> anyhow::Result<bool>,
    fallback: impl FnOnce() -> anyhow::Result<()>,
) -> Vec<String> {
    let mut log = Vec::new();
    let Some(mut check) = saved.order_check else { return log };
    if !may_act || now - check.ordered_at > 60 * 60 {
        saved.order_check = None;
        return log;
    }
    if check.checked || now - check.ordered_at < CONFIRM_AFTER_SECS {
        return log;
    }
    check.checked = true;
    let logged = match query(check.ordered_at) {
        Ok(logged) => Some(logged),
        Err(err) => {
            log.push(format!("restart policy: could not ask Windows whether the restart ordered {}s ago started: {err:#}", now - check.ordered_at));
            None
        }
    };
    if should_fall_back(check.ordered_at, now, logged, check.fell_back) {
        log.push(format!("restart policy: the restart ordered {}s ago did not start (Windows logged no restart); ordering it another way", now - check.ordered_at));
        check.fell_back = true;
        match fallback() {
            Ok(()) => log.push("restart policy: the restart was ordered through Win32ShutdownTracker, in 60 seconds".to_string()),
            Err(err) => log.push(format!("restart policy: the second way of restarting failed too: {err:#}")),
        }
    } else if logged == Some(true) {
        log.push("restart policy: Windows logged the restart that was ordered".to_string());
    }
    saved.order_check = Some(check);
    log
}

/// Carries out a restart the policy decided on. Re-checks both things that could have changed since the decision:
/// enforcement is still on (the kill switch) and a restart is still needed ([`restart_needed`]).
fn carry_out(method: Method, saved: &mut Saved) {
    if !enforcement_enabled() || !restart_needed() {
        logging::info("restart policy: not restarting after all: enforcement was switched off, or no restart is needed any more");
        forget_order(saved);
        return;
    }
    if let Some(what) = servicing_under_way() {
        logging::info(&format!("restart policy: not restarting yet: {what}; the next tick asks again"));
        forget_order(saved);
        return;
    }
    // Windows' own servicing (a hung TiWorker aside, after two hours): a restart under it cuts the install short.
    let now = now_epoch();
    let (verdict, since) = windows_servicing_verdict(windows_servicing_busy(), saved.windows_busy_since, now);
    saved.windows_busy_since = since;
    match verdict {
        Servicing::Hold(name) => {
            if saved.last_held_log_at.is_none_or(|at| now - at >= HELD_LOG_REPEAT_SECS) {
                logging::info(&format!("restart policy: held, Windows is still installing ({name})"));
                saved.last_held_log_at = Some(now);
            }
            forget_order(saved);
            return;
        }
        Servicing::GoAnyway => {
            if !saved.windows_busy_cap_logged {
                saved.windows_busy_cap_logged = true;
                logging::warn("restart policy: Windows has been busy for 2 hours; restarting anyway");
            }
        }
        Servicing::Go => saved.windows_busy_cap_logged = false,
    }
    logging::info(&format!("restart policy: restarting this host ({method:?})"));
    match os_update::restart(crate::queue::MIN_RESTART_DELAY_SECONDS, os_update::Origin::Policy) {
        Ok(()) => {
            ORDERED_AT.store(now, Ordering::SeqCst);
            saved.order_check = Some(OrderCheck { ordered_at: now, checked: false, fell_back: false });
        }
        Err(err) if err.downcast_ref::<os_update::RestartHeld>().is_some() => {
            // The loop guard: logged now and then, not every tick, and tried (and refused) again next tick.
            if saved.last_refused_log_at.is_none_or(|at| now - at >= HELD_LOG_REPEAT_SECS) {
                logging::warn(&format!("restart policy: not restarting: {err:#}"));
                saved.last_refused_log_at = Some(now);
            }
            forget_order(saved);
        }
        Err(err) => {
            logging::warn(&format!("restart policy: the restart could not be started: {err:#}"));
            // Tried again next tick.
            forget_order(saved);
        }
    }
}

/// An order not carried out: the next tick decides again.
fn forget_order(saved: &mut Saved) {
    saved.restart_ordered_at = None;
    if let Some(state) = saved.state.as_mut() {
        state.restart_issued = None;
    }
}

/// What of Kintsugi's own Windows servicing is under way, if any. This worker runs beside the service thread, and a
/// restart ordered under an install cuts it short. On Patch Tuesday, 9 Dec 2026, ten PCs filed "A system shutdown is in
/// progress" (0x8007045B) or 0x8024001E within two hours, and the two event logs read show Kintsugi's own `shutdown.exe`
/// ordered while Windows Update was still downloading, minutes before the install failed: Windows' restart flag is set by
/// whatever installed before, or early in the same batch, so "a restart is needed" alone says nothing about whether one
/// can happen now. The restart waits; the next tick orders it once the install is done. The hourly pre-download counts
/// too: on the same morning one PC's flag was raised five minutes into one, and Restart now on the reminder cut
/// it short and restarted for nothing. The atomics first: the wusa check runs PowerShell.
pub(crate) fn servicing_under_way() -> Option<&'static str> {
    if os_update::install_running() {
        Some("Kintsugi is installing Windows updates")
    } else if crate::update_download::running() {
        Some("Kintsugi is downloading Windows updates")
    } else if crate::feature_update::running() {
        Some("Kintsugi is installing a Windows feature upgrade")
    } else if crate::repair_install::busy() {
        Some("Windows setup is running an in-place repair install")
    } else if crate::update_repair::package_install_running() {
        Some("a standalone update package (wusa) is installing")
    } else {
        None
    }
}

/// The part of [`servicing_under_way`] that a person's own shutdown would cancel, for the tray's shutdown warning
/// (`restart_prompt::Reply::installing`). Not the download, which Windows keeps, nor the wusa check, which runs PowerShell
/// and every tray asks this every 30 seconds.
fn installing_windows() -> bool {
    os_update::install_running() || crate::feature_update::running() || crate::repair_install::busy()
}

/// Whether a restart this policy ordered should be called off: it was ordered within [`ABORT_WINDOW_SECS`] (Windows is
/// still counting down) and the enforcement switch has since been removed. Pure, so it is tested.
fn should_abort_restart(ordered_at: i64, now: i64, enforcing: bool) -> bool {
    ordered_at > 0 && now - ordered_at <= ABORT_WINDOW_SECS && !enforcing
}

/// The kill switch for a restart already ordered. Switching enforcement off (deleting `restart-enforcement-enabled`, or a
/// check-in bringing the rollout back to Off) stops *new* restarts at the next tick, but a restart ordered a moment ago is Windows' own 60-second countdown and would still happen, so this runs every
/// second from the worker and aborts it (`shutdown /a`).
fn watch_kill_switch() {
    let ordered_at = ORDERED_AT.load(Ordering::SeqCst);
    if ordered_at == 0 {
        return;
    }
    let now = now_epoch();
    if now - ordered_at > ABORT_WINDOW_SECS {
        ORDERED_AT.store(0, Ordering::SeqCst);
    } else if should_abort_restart(ordered_at, now, enforcement_enabled()) {
        ORDERED_AT.store(0, Ordering::SeqCst);
        match os_update::abort_restart() {
            Ok(()) => logging::info("restart policy: enforcement was switched off after a restart was ordered; the restart was aborted"),
            Err(err) => logging::warn(&format!("restart policy: enforcement was switched off, but the ordered restart could not be aborted: {err:#}")),
        }
    }
}

/// One look at the machine. Logs, saves, and, where the switches allow, restarts the host or shows a plain message.
/// Never fails.
pub fn tick() {
    let snapshot = snapshot();
    let _state = STATE_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
    let path = config::restart_policy_state_path();
    let mut saved = Saved::load(&path);
    for line in advance(&restart_config::current_policy(), &mut saved, &snapshot) {
        logging::info(&line);
    }
    if let Some(text) = saved.pending_notice.take() {
        if fallback_notice(&text) && saved.pending_notice_warns {
            saved.warned_since.get_or_insert(snapshot.now);
        }
    }
    // A hold the loop guard put on a build the PC has since left ends here, then it is looked at again.
    os_update::clear_loop_hold_if_build_changed();
    if let Some(method) = saved.pending_order.take() {
        carry_out(method, &mut saved);
    }
    if saved.order_check.is_some() {
        let may_act = enforcement_enabled() && restart_needed();
        for line in confirm_order(&mut saved, snapshot.now, may_act, os_update::restart_logged_since, os_update::restart_fallback) {
            logging::info(&line);
        }
    }
    saved.save(&path);
}

#[cfg(test)]
mod tests {
    #[test]
    fn only_the_downloads_warnings_answer_starts_its_hour() {
        use crate::restart_prompt::NoticeKind;
        assert!(answer_starts_downloads_hour(Some(NoticeKind::Downloads)));
        // A tray from before kinds sends the bare word, and only ever drew that card.
        assert!(answer_starts_downloads_hour(None));
        // The plug-in card's OK must not start the hour before somebody's Downloads is emptied.
        assert!(!answer_starts_downloads_hour(Some(NoticeKind::PlugIn)));
    }

    use super::*;
    use crate::restart_policy::Method;

    const START: i64 = 1_800_000_000;
    const DAY: i64 = 24 * 3600;
    const DAYTIME: u32 = 14 * 60;
    const NIGHT: u32 = 23 * 60;

    fn snap(now: i64, minute: u32, pending: bool, idle: bool, in_call: bool) -> Snapshot {
        Snapshot { now, local_minute_of_day: minute, restart_pending: pending, up_days: None, idle, in_call, tray_running: true, groups: vec![], enforce: false, prompts_on: false, servicing: None }
    }

    /// The same, with enforcement on, and prompts on or off, and the tray running or not.
    fn snap_on(now: i64, minute: u32, idle: bool, in_call: bool, prompts_on: bool, tray_running: bool) -> Snapshot {
        Snapshot { enforce: true, prompts_on, tray_running, ..snap(now, minute, true, idle, in_call) }
    }

    fn policy() -> RestartPolicy {
        RestartPolicy::default()
    }

    /// Seconds from the first reading of a run to the one that opens the cycle.
    const OPEN_SPAN: i64 = (OPEN_AFTER_TICKS as i64 - 1) * 60;
    /// When the first reading of the run is, for a cycle a test opens ending at `START`: the cycle's `required_at`
    /// and so the time its deadline counts from (IP-1221).
    const OPENED: i64 = START - OPEN_SPAN;

    /// Opens a cycle the way the agent now does: [`OPEN_AFTER_TICKS`] pending readings a minute apart, the last at
    /// `at`. Returns the log of that last reading, which is the one that says "a restart is needed".
    fn open_cycle_with(policy: &RestartPolicy, saved: &mut Saved, make: impl Fn(i64) -> Snapshot, at: i64) -> Vec<String> {
        let mut log = Vec::new();
        for i in (0..OPEN_AFTER_TICKS as i64).rev() {
            log = advance(policy, saved, &make(at - i * 60));
        }
        log
    }

    fn open_cycle(saved: &mut Saved, make: impl Fn(i64) -> Snapshot, at: i64) -> Vec<String> {
        open_cycle_with(&policy(), saved, make, at)
    }

    /// The tray collects what the service left for it: this is what makes a warning "delivered".
    fn deliver(saved: &mut Saved, now: i64) {
        answer_with(&policy(), saved, Command::Poll, now, DAYTIME, &mut || unreachable!());
    }

    /// One tick a minute from `from` to `to`, tray running and prompts on, delivering nothing.
    fn ticks(saved: &mut Saved, from: i64, to: i64) {
        let mut now = from;
        while now <= to {
            advance(&policy(), saved, &snap_on(now, DAYTIME, false, false, true, true));
            now += 60;
        }
    }

    #[test]
    fn a_restart_waits_while_kintsugi_installs_windows_updates() {
        let _lock = crate::os_update::MARK_TEST_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        let _installing = crate::os_update::InstallRunning::start();
        assert_eq!(servicing_under_way(), Some("Kintsugi is installing Windows updates"));
    }

    /// The tray's shutdown warning follows the install mark, and nothing else marks it.
    #[test]
    fn the_tray_is_told_while_kintsugi_installs_windows_updates() {
        let _lock = crate::os_update::MARK_TEST_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        assert!(!installing_windows());
        let installing = crate::os_update::InstallRunning::start();
        assert!(installing_windows());
        drop(installing);
        assert!(!installing_windows(), "withdrawn once the install ends");
    }

    #[test]
    fn a_restart_waits_while_kintsugi_downloads_windows_updates() {
        let _lock = crate::os_update::MARK_TEST_LOCK.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        {
            let _downloading = crate::update_download::Running::start();
            assert_eq!(servicing_under_way(), Some("Kintsugi is downloading Windows updates"));
        }
        assert!(!crate::update_download::running());
    }

    /// Patch Tuesday, 9 Dec 2026: a person restarted from the Start menu during Kintsugi's install. Nothing asks them to
    /// while one runs, and what was due is shown once it has finished.
    #[test]
    fn the_prompts_wait_while_kintsugi_installs_windows_updates() {
        let installing = |now, tray_running| Snapshot { servicing: Some("Kintsugi is installing Windows updates"), ..snap_on(now, DAYTIME, false, false, true, tray_running) };
        let mut saved = Saved::default();

        let log = open_cycle(&mut saved, |t| installing(t, true), START);
        assert!(log.iter().any(|line| line.contains("holding the restart prompts")), "{log:?}");
        assert_eq!((saved.view.clone(), saved.pending_notice.clone(), saved.pending_order), (None, None, None));
        advance(&policy(), &mut saved, &installing(START + 60, false));
        assert_eq!(saved.pending_notice, None, "no Windows message for a host with no tray either");

        advance(&policy(), &mut saved, &snap_on(START + 120, DAYTIME, false, false, true, true));
        assert!(matches!(saved.view, Some(PromptView::Notify { .. })), "the reminder was not used up: {:?}", saved.view);

        // The final warning was seen, then an install ran past the deadline: no restart, and a fresh countdown afterwards.
        let due = OPENED + 3 * DAY;
        advance(&policy(), &mut saved, &snap_on(due - 600, DAYTIME, false, false, true, true));
        deliver(&mut saved, due - 600);
        assert_eq!(saved.warned_since, Some(due - 600));
        let mut now = due - 540;
        while now <= due + 600 {
            advance(&policy(), &mut saved, &installing(now, true));
            assert_eq!((saved.view.clone(), saved.pending_order), (None, None), "at {now}");
            now += 60;
        }
        assert_eq!(saved.warned_since, None);
        let done = due + 660;
        advance(&policy(), &mut saved, &snap_on(done, DAYTIME, false, false, true, true));
        assert_eq!(saved.pending_order, None, "not restarted the moment the install ends");
        assert!(matches!(saved.view, Some(PromptView::Countdown { restart_at }) if restart_at == done + 300), "{:?}", saved.view);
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

        let log = open_cycle(&mut saved, |t| snap(t, DAYTIME, true, false, false), START);

        assert_eq!(saved.state.as_ref().unwrap().required_at, OPENED);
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

        let log = open_cycle(&mut saved, |t| snap(t, NIGHT, true, true, false), START);

        assert!(log.iter().any(|l| l.contains("would restart quietly now")), "{log:?}");
        assert_eq!(saved.state.as_ref().unwrap().restart_issued, None);
        assert_eq!(saved.state.as_ref().unwrap().outcome, None);
    }

    #[test]
    fn a_call_stops_the_quiet_restart_and_the_deadline_gets_its_grace() {
        let mut saved = Saved::default();
        open_cycle(&mut saved, |t| snap(t, NIGHT, true, true, true), START);
        let due = OPENED + 3 * DAY;

        // The countdown would start 5 minutes before the deadline: the call holds it, and the restart moves by the grace.
        advance(&policy(), &mut saved, &snap(due - 300, DAYTIME, true, false, true));
        assert!(saved.state.as_ref().unwrap().call_grace_used);
        assert_eq!(policy().deadline(saved.state.as_ref().unwrap()), due + 30 * 60);

        let log = advance(&policy(), &mut saved, &snap(due + 60, DAYTIME, true, false, true));
        assert!(log.iter().any(|l| l.contains("final warning")), "the call moved the restart by the grace: {log:?}");
    }

    #[test]
    fn the_cycle_ends_only_after_the_flag_has_been_clear_for_two_ticks_in_a_row() {
        let mut saved = Saved::default();
        open_cycle(&mut saved, |t| snap(t, DAYTIME, true, false, false), START);

        // One unreadable key: clear once, then pending again. Same cycle, same deadline.
        assert!(advance(&policy(), &mut saved, &snap(START + 60, DAYTIME, false, false, false)).is_empty());
        advance(&policy(), &mut saved, &snap(START + 120, DAYTIME, true, false, false));
        assert_eq!(saved.state.as_ref().unwrap().required_at, OPENED);
        assert_eq!(saved.clear_ticks, 0);

        // Genuinely done.
        advance(&policy(), &mut saved, &snap(START + 180, DAYTIME, false, false, false));
        let log = advance(&policy(), &mut saved, &snap(START + 240, DAYTIME, false, false, false));

        assert!(log[0].contains("the restart is done"));
        assert_eq!(saved.state, None);
        let report = saved.last_report.clone().unwrap();
        assert_eq!((report.required_at, report.method), (OPENED, Some(Method::User)));
    }

    #[test]
    fn a_new_restart_after_a_finished_cycle_starts_a_fresh_deadline() {
        let mut saved = Saved::default();
        open_cycle(&mut saved, |t| snap(t, DAYTIME, true, false, false), START);
        advance(&policy(), &mut saved, &snap(START + 60, DAYTIME, false, false, false));
        advance(&policy(), &mut saved, &snap(START + 120, DAYTIME, false, false, false));

        open_cycle(&mut saved, |t| snap(t, DAYTIME, true, false, false), START + 10 * DAY);

        assert_eq!(saved.state.as_ref().unwrap().required_at, START + 10 * DAY - OPEN_SPAN);
    }

    // ---- IP-1221: a cycle opens only after OPEN_AFTER_TICKS readings in a row

    fn pending(now: i64) -> Snapshot {
        snap(now, DAYTIME, true, false, false)
    }

    fn clear(now: i64) -> Snapshot {
        snap(now, DAYTIME, false, false, false)
    }

    /// Windows holds its restart key for a couple of minutes while it services itself, then drops it with no restart.
    #[test]
    fn a_two_reading_blip_opens_no_cycle_and_is_logged_once() {
        let mut saved = Saved::default();
        let mut log = Vec::new();
        log.extend(advance(&policy(), &mut saved, &pending(START)));
        log.extend(advance(&policy(), &mut saved, &pending(START + 60)));
        assert_eq!((saved.state.is_none(), saved.view.is_none(), saved.pending_notice.is_none(), saved.pending_order), (true, true, true, None));

        log.extend(advance(&policy(), &mut saved, &clear(START + 120)));

        assert_eq!(log, vec!["restart policy (dry run): Windows asked for a restart for 2 minute(s), then stopped; no reminder".to_string()]);
        assert_eq!(saved, Saved::default());
    }

    #[test]
    fn a_nine_reading_blip_opens_no_cycle() {
        let mut saved = Saved::default();
        for i in 0..9 {
            assert!(advance(&policy(), &mut saved, &pending(START + i * 60)).is_empty());
            assert_eq!(saved.state, None);
        }
        let log = advance(&policy(), &mut saved, &clear(START + 9 * 60));
        assert!(log[0].contains("9 minute(s)"), "{log:?}");
        assert_eq!(saved, Saved::default());
    }

    #[test]
    fn fifteen_readings_in_a_row_open_the_cycle_on_the_fifteenth_with_the_deadline_from_the_first() {
        let mut saved = Saved::default();
        for i in 0..(OPEN_AFTER_TICKS as i64 - 1) {
            assert!(advance(&policy(), &mut saved, &pending(START + i * 60)).is_empty(), "reading {}", i + 1);
            assert_eq!(saved.state, None);
        }

        let log = advance(&policy(), &mut saved, &pending(START + 14 * 60));

        assert_eq!(saved.state.as_ref().unwrap().required_at, START);
        assert!(log[0].contains("a restart is needed"), "{log:?}");
        assert!(log.iter().any(|l| l.contains("would show the restart prompt")), "{log:?}");
        assert_eq!((saved.pending_since, saved.pending_ticks), (None, 0));
        assert!(advance(&policy(), &mut saved, &pending(START + 15 * 60)).is_empty(), "the 16th reading says nothing new");
    }

    #[test]
    fn a_run_broken_by_a_clear_reading_starts_the_count_again() {
        let mut saved = Saved::default();
        for i in 0..10 {
            advance(&policy(), &mut saved, &pending(START + i * 60));
        }
        let log = advance(&policy(), &mut saved, &clear(START + 10 * 60));
        assert!(log[0].contains("10 minute(s)"), "{log:?}");

        let second = START + 11 * 60;
        for i in 0..14 {
            advance(&policy(), &mut saved, &pending(second + i * 60));
        }
        assert_eq!(saved.state, None, "14 readings of the second run");

        advance(&policy(), &mut saved, &pending(second + 14 * 60));
        assert_eq!(saved.state.as_ref().unwrap().required_at, second);
    }

    /// A `restart-policy.json` the previous agent wrote has an open cycle and none of the new fields.
    #[test]
    fn a_file_from_the_previous_agent_loads_and_its_open_cycle_carries_on_without_waiting_again() {
        let mut old = Saved::default();
        open_cycle(&mut old, pending, START);
        let mut json = serde_json::to_value(&old).unwrap();
        let fields = json.as_object_mut().unwrap();
        assert!(fields.remove("pending_since").is_some() && fields.remove("pending_ticks").is_some());
        let mut saved: Saved = serde_json::from_value(json).unwrap();
        assert_eq!((saved.pending_since, saved.pending_ticks), (None, 0));
        let required_at = saved.state.as_ref().unwrap().required_at;

        let log = advance(&policy(), &mut saved, &pending(START + 60));

        assert!(!log.iter().any(|l| l.contains("a restart is needed")), "{log:?}");
        assert_eq!(saved.state.as_ref().unwrap().required_at, required_at);
        assert_eq!((saved.pending_since, saved.pending_ticks), (None, 0));
    }

    #[test]
    fn with_a_cycle_open_one_clear_reading_changes_nothing_and_two_end_it() {
        let mut saved = Saved::default();
        open_cycle(&mut saved, pending, START);

        advance(&policy(), &mut saved, &clear(START + 60));
        advance(&policy(), &mut saved, &pending(START + 120));
        assert_eq!(saved.state.as_ref().unwrap().required_at, OPENED, "the same cycle, not a new run to debounce");
        assert_eq!((saved.pending_since, saved.pending_ticks), (None, 0));

        advance(&policy(), &mut saved, &clear(START + 180));
        let log = advance(&policy(), &mut saved, &clear(START + 240));
        assert!(log[0].contains("the restart is done"), "{log:?}");
        assert_eq!(saved.state, None);
    }

    #[test]
    fn a_server_is_left_alone() {
        let mut saved = Saved::default();
        let server = |t| Snapshot { groups: vec!["servers".to_string()], ..snap(t, NIGHT, true, true, false) };

        let log = open_cycle(&mut saved, server, START + 3 * DAY);

        assert!(log.iter().any(|l| l.contains("nothing to do yet")), "{log:?}");
        assert!(!log.iter().any(|l| l.contains("would restart") || l.contains("would force")));
    }

    #[test]
    fn the_saved_state_survives_a_round_trip_and_a_missing_or_damaged_file_starts_clean() {
        let mut saved = Saved::default();
        open_cycle(&mut saved, |t| snap(t, DAYTIME, true, false, false), START);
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

    fn due_pending(saved: &mut Saved, minute: u32) {
        open_cycle(saved, |t| snap(t, minute, true, false, false), START);
    }

    /// Up past the limit opens the same cycle as a restart Windows asks for, with the days in the reminder, and a restart
    /// (uptime back to nothing) ends it like any other.
    #[test]
    fn a_host_up_past_the_limit_gets_the_same_cycle_with_the_days_in_the_reminder() {
        let mut saved = Saved::default();
        let up = |now| Snapshot { up_days: Some(9), ..snap(now, DAYTIME, true, false, false) };

        open_cycle(&mut saved, up, START);
        let reply = answer_with(&policy(), &mut saved, Command::Poll, START + 10, DAYTIME, &mut || unreachable!());

        assert_eq!(saved.state.as_ref().unwrap().required_at, OPENED, "the deadline counts from the first tick past the limit");
        assert!(matches!(reply.view, PromptView::Notify { up_days: Some(9), .. }), "{reply:?}");
        for now in [START + 60, START + 120] {
            advance(&policy(), &mut saved, &snap(now, DAYTIME, false, false, false));
        }
        assert!(saved.state.is_none() && saved.last_report.is_some(), "restarted: the cycle is over");
    }

    #[test]
    fn a_reminder_is_left_for_the_tray_and_collected_once() {
        let mut saved = Saved::default();
        due_pending(&mut saved, DAYTIME);

        let first = answer_with(&policy(), &mut saved, Command::Poll, START + 10, DAYTIME, &mut || unreachable!());
        let second = answer_with(&policy(), &mut saved, Command::Poll, START + 40, DAYTIME, &mut || unreachable!());

        assert!(matches!(first.view, PromptView::Notify { .. }), "{first:?}");
        assert_eq!(second.view, PromptView::None, "a reminder is collected once");
        // The next reminder, an hour on, is new.
        advance(&policy(), &mut saved, &snap(START + 3600, DAYTIME, true, false, false));
        assert!(matches!(answer_with(&policy(), &mut saved, Command::Poll, START + 3610, DAYTIME, &mut || unreachable!()).view, PromptView::Notify { .. }));
        // And one nobody collected goes stale.
        advance(&policy(), &mut saved, &snap(START + 7200, DAYTIME, true, false, false));
        assert_eq!(answer_with(&policy(), &mut saved, Command::Poll, START + 7200 + NOTIFY_VALID_SECS + 1, DAYTIME, &mut || unreachable!()).view, PromptView::None);
    }

    #[test]
    fn the_countdown_is_collected_every_time_and_the_final_warning_comes_back_only_every_five_minutes() {
        let mut saved = Saved::default();
        let due = OPENED + 3 * DAY;
        due_pending(&mut saved, DAYTIME);

        // The final warning starts 30 minutes before the deadline, the countdown 5 minutes before it.
        advance(&policy(), &mut saved, &snap(due - 1000, DAYTIME, true, false, false));
        let warning = |saved: &mut Saved, at| answer_with(&policy(), saved, Command::Poll, at, DAYTIME, &mut || unreachable!()).view;
        assert!(matches!(warning(&mut saved, due - 990), PromptView::FinalWarning { can_extend: true, .. }));
        assert_eq!(warning(&mut saved, due - 960), PromptView::None, "closed, and not nagged for five minutes");
        advance(&policy(), &mut saved, &snap(due - 680, DAYTIME, true, false, false));
        assert!(matches!(warning(&mut saved, due - 679), PromptView::FinalWarning { .. }));

        advance(&policy(), &mut saved, &snap(due - 270, DAYTIME, true, false, false));
        assert!(matches!(warning(&mut saved, due - 269), PromptView::Countdown { .. }));
        assert!(matches!(warning(&mut saved, due - 265), PromptView::Countdown { .. }), "a countdown that was closed comes straight back");
    }

    #[test]
    fn nothing_is_honoured_without_a_pending_restart() {
        let mut saved = Saved::default();
        for command in [Command::Poll, Command::RestartNow, Command::Busy, Command::Snooze(crate::restart_policy::Snooze::OneHour)] {
            let reply = answer_with(&policy(), &mut saved, command, START, DAYTIME, &mut || panic!("must not restart"));
            assert_eq!(reply, Reply { view: PromptView::None, message: None, notice: None, installing: false, update: None });
        }
        assert_eq!(saved, Saved::default());
    }

    #[test]
    fn a_snooze_silences_the_reminder_and_never_reaches_past_the_final_warning() {
        let mut saved = Saved::default();
        due_pending(&mut saved, DAYTIME);

        let reply = answer_with(&policy(), &mut saved, Command::Snooze(crate::restart_policy::Snooze::FourHours), START + 60, DAYTIME, &mut || unreachable!());

        assert_eq!(reply.message.as_deref(), Some("OK. We will remind you in 4 hours."));
        assert_eq!(saved.view, None);
        assert_eq!(saved.state.as_ref().unwrap().snoozes_used, 1);
        assert_eq!(saved.state.as_ref().unwrap().snoozed_until, Some(START + 60 + 4 * 3600));
        assert!(advance(&policy(), &mut saved, &snap(START + 3600, DAYTIME, true, false, false)).is_empty(), "snoozed: nothing new to say");
    }

    #[test]
    fn the_busy_extension_is_granted_once_and_logged_and_a_second_request_is_refused() {
        let mut saved = Saved::default();
        due_pending(&mut saved, DAYTIME);
        let due = OPENED + 3 * DAY;

        let first = answer_with(&policy(), &mut saved, Command::Busy, due - 600, DAYTIME, &mut || unreachable!());
        let second = answer_with(&policy(), &mut saved, Command::Busy, due - 500, DAYTIME, &mut || unreachable!());

        assert_eq!(first.message.as_deref(), Some("OK. The restart is postponed by 24 hours."));
        assert!(second.message.unwrap().contains("already been used"));
        assert!(saved.state.as_ref().unwrap().extension_used);
        assert_eq!(policy().deadline(saved.state.as_ref().unwrap()), due + DAY);
    }

    #[test]
    fn restart_now_runs_the_restart_the_service_decides_and_reports_what_it_said() {
        let mut saved = Saved::default();
        due_pending(&mut saved, DAYTIME);
        let mut asked = 0;

        let reply = answer_with(&policy(), &mut saved, Command::RestartNow, START + 60, DAYTIME, &mut || {
            asked += 1;
            "Your computer will restart in 1 minute. Save your work.".to_string()
        });

        assert_eq!(asked, 1);
        assert_eq!(reply.message.as_deref(), Some("Your computer will restart in 1 minute. Save your work."));
        assert_eq!(saved.view, None);
        assert!(saved.state.as_ref().unwrap().outcome.is_none(), "it is done only once Windows says no restart is pending");
    }

    #[test]
    fn a_presenting_answer_counts_as_a_call_for_the_next_few_minutes() {
        PRESENTING_UNTIL.store(START + 100, Ordering::SeqCst);
        assert!(PRESENTING_UNTIL.load(Ordering::SeqCst) > START);
        PRESENTING_UNTIL.store(0, Ordering::SeqCst);
        assert!(!(PRESENTING_UNTIL.load(Ordering::SeqCst) > START));
        assert_eq!(answer("restart-now; shutdown /s"), serde_json::to_string(&Reply { view: PromptView::None, message: None, notice: None, installing: false, update: None }).unwrap());
    }

    // ---- enforcement

    #[test]
    fn a_quiet_restart_is_ordered_only_when_enforcement_is_on_and_is_then_credited_as_quiet() {
        let mut dry = Saved::default();
        open_cycle(&mut dry, |t| snap(t, NIGHT, true, true, false), START);
        assert_eq!(dry.pending_order, None, "dry run: said, not done");

        let mut saved = Saved::default();
        let log = open_cycle(&mut saved, |t| snap_on(t, NIGHT, true, false, false, true), START);

        assert_eq!(saved.pending_order, Some(Method::Quiet));
        assert!(log.iter().any(|l| l.starts_with("restart policy: restarting quietly now")), "{log:?}");
        // It restarted: the flag clears, and the report credits the policy, not the person.
        advance(&policy(), &mut saved, &snap(START + 600, NIGHT, false, true, false));
        advance(&policy(), &mut saved, &snap(START + 660, NIGHT, false, true, false));
        assert_eq!(saved.last_report.unwrap().method, Some(Method::Quiet));
    }

    #[test]
    fn a_quiet_restart_does_not_need_the_prompts_but_a_forced_one_does() {
        let due = OPENED + 3 * DAY;
        let mut saved = Saved::default();
        open_cycle(&mut saved, |t| snap_on(t, NIGHT, true, false, false, true), START);
        assert_eq!(saved.pending_order, Some(Method::Quiet), "quiet, prompts off: allowed");

        let mut saved = Saved::default();
        open_cycle(&mut saved, |t| snap_on(t, DAYTIME, false, false, false, true), START);
        advance(&policy(), &mut saved, &snap_on(due - 600, DAYTIME, false, false, false, true));
        let log = advance(&policy(), &mut saved, &snap_on(due + 60, DAYTIME, false, false, false, true));

        assert_eq!(saved.pending_order, None, "nobody was ever warned, so nobody is restarted");
        assert!(log.iter().any(|l| l.contains("the prompts are off")), "{log:?}");
        assert_eq!(saved.state.as_ref().unwrap().restart_issued, None);
    }

    #[test]
    fn a_forced_restart_follows_the_warning_and_the_countdown_when_they_were_both_shown() {
        let due = OPENED + 3 * DAY;
        let mut saved = Saved::default();
        let at = |saved: &mut Saved, now| advance(&policy(), saved, &snap_on(now, DAYTIME, false, false, true, true));
        open_cycle(&mut saved, |t| snap_on(t, DAYTIME, false, false, true, true), START);

        at(&mut saved, due - 600);
        deliver(&mut saved, due - 600);
        assert_eq!(saved.warned_since, Some(due - 600), "the tray collected the final warning");
        ticks(&mut saved, due - 540, due - 60);
        assert_eq!(saved.pending_order, None, "the countdown is running");
        at(&mut saved, due);

        assert_eq!(saved.pending_order, Some(Method::Forced), "the restart is at the deadline");
        assert_eq!(saved.restart_ordered_at, Some(due));
    }

    /// The final warning was on screen, then the lid was closed for two days. Waking is not "the person was warned".
    #[test]
    fn a_lid_closed_during_the_final_warning_gets_a_fresh_countdown_on_waking() {
        let due = OPENED + 3 * DAY;
        let mut saved = Saved::default();
        open_cycle(&mut saved, |t| snap_on(t, DAYTIME, false, false, true, true), START);
        advance(&policy(), &mut saved, &snap_on(due - 600, DAYTIME, false, false, true, true));
        deliver(&mut saved, due - 600);
        ticks(&mut saved, due - 540, due - 480);
        assert_eq!(saved.warned_since, Some(due - 600));

        let wake = due + 2 * DAY;
        advance(&policy(), &mut saved, &snap_on(wake, DAYTIME, false, false, true, true));
        assert_eq!(saved.pending_order, None, "not restarted on waking");
        assert_eq!(saved.warned_since, None, "the old warning does not count after a sleep");
        assert!(matches!(saved.view, Some(PromptView::Countdown { restart_at }) if restart_at == wake + 300), "{:?}", saved.view);

        deliver(&mut saved, wake);
        assert_eq!(saved.warned_since, Some(wake));
        ticks(&mut saved, wake + 60, wake + 240);
        assert_eq!(saved.pending_order, None, "still counting down");
        advance(&policy(), &mut saved, &snap_on(wake + 300, DAYTIME, false, false, true, true));
        assert_eq!(saved.pending_order, Some(Method::Forced), "and only then");
    }

    #[test]
    fn a_lid_closed_during_the_countdown_gets_a_fresh_countdown_on_waking() {
        let due = OPENED + 3 * DAY;
        let mut saved = Saved::default();
        open_cycle(&mut saved, |t| snap_on(t, DAYTIME, false, false, true, true), START);
        advance(&policy(), &mut saved, &snap_on(due - 600, DAYTIME, false, false, true, true));
        deliver(&mut saved, due - 600);
        ticks(&mut saved, due - 540, due - 120);
        deliver(&mut saved, due - 120);

        let wake = due + DAY;
        advance(&policy(), &mut saved, &snap_on(wake, DAYTIME, false, false, true, true));

        assert_eq!(saved.pending_order, None);
        assert_eq!(saved.warned_since, None);
        assert!(matches!(saved.view, Some(PromptView::Countdown { restart_at }) if restart_at == wake + 300), "{:?}", saved.view);
    }

    /// An administrator creates the prompts file after the deadline: nobody has been warned, so a whole countdown comes first.
    #[test]
    fn prompts_switched_on_after_the_deadline_start_with_a_countdown_not_a_restart() {
        let due = OPENED + 3 * DAY;
        let mut saved = Saved::default();
        let off = |now| snap_on(now, DAYTIME, false, false, false, true);
        open_cycle(&mut saved, off, START);
        advance(&policy(), &mut saved, &off(due - 600));
        advance(&policy(), &mut saved, &off(due + 400));
        assert_eq!((saved.pending_order, saved.warned_since), (None, None));

        let on = due + 460;
        advance(&policy(), &mut saved, &snap_on(on, DAYTIME, false, false, true, true));
        assert_eq!(saved.pending_order, None, "the first thing seen is a countdown");
        assert!(matches!(saved.view, Some(PromptView::Countdown { restart_at }) if restart_at == on + 300), "{:?}", saved.view);

        deliver(&mut saved, on);
        ticks(&mut saved, on + 60, on + 240);
        assert_eq!(saved.pending_order, None);
        advance(&policy(), &mut saved, &snap_on(on + 300, DAYTIME, false, false, true, true));
        assert_eq!(saved.pending_order, Some(Method::Forced));
    }

    #[test]
    fn prompts_are_off_is_logged_once_and_not_every_tick() {
        let due = OPENED + 3 * DAY;
        let mut saved = Saved::default();
        let off = |now| snap_on(now, DAYTIME, false, false, false, true);
        open_cycle(&mut saved, off, START);
        advance(&policy(), &mut saved, &off(due - 600));
        let first = advance(&policy(), &mut saved, &off(due + 60));
        let second = advance(&policy(), &mut saved, &off(due + 400));
        let third = advance(&policy(), &mut saved, &off(due + 460));

        assert!(first.iter().any(|l| l.contains("the prompts are off")), "{first:?}");
        assert!(!second.iter().chain(&third).any(|l| l.contains("the prompts are off")), "{second:?} {third:?}");
    }

    #[test]
    fn a_warning_shown_by_msg_exe_counts_as_delivered_only_through_tick() {
        // `advance` only decides: the notice is pending, and nothing is "warned" until `tick` shows it.
        let due = OPENED + 3 * DAY;
        let mut saved = Saved::default();
        open_cycle(&mut saved, |t| snap_on(t, DAYTIME, false, false, true, false), START);
        advance(&policy(), &mut saved, &snap_on(due - 600, DAYTIME, false, false, true, false));

        assert!(saved.pending_notice.is_some());
        assert!(saved.pending_notice_warns);
        assert_eq!(saved.warned_since, None);
    }

    #[test]
    fn an_order_can_be_called_off_only_while_windows_counts_down_and_only_after_the_switch_is_removed() {
        assert!(should_abort_restart(1_000, 1_030, false));
        assert!(!should_abort_restart(1_000, 1_030, true), "enforcement is still on");
        assert!(!should_abort_restart(1_000, 1_000 + ABORT_WINDOW_SECS + 1, false), "the countdown is over");
        assert!(!should_abort_restart(0, 1_030, false), "nothing was ordered");
    }

    #[test]
    fn an_extension_that_puts_the_deadline_back_starts_the_next_warning_afresh() {
        let due = OPENED + 3 * DAY;
        let mut saved = Saved::default();
        open_cycle(&mut saved, |t| snap_on(t, DAYTIME, false, false, true, true), START);
        advance(&policy(), &mut saved, &snap_on(due - 600, DAYTIME, false, false, true, true));
        deliver(&mut saved, due - 600);
        assert_eq!(saved.warned_since, Some(due - 600));

        answer_with(&policy(), &mut saved, Command::Busy, due - 560, DAYTIME, &mut || unreachable!());
        advance(&policy(), &mut saved, &snap_on(due - 540, DAYTIME, false, false, true, true));

        assert_eq!(saved.warned_since, None, "back in the ordinary phase");
    }

    #[test]
    fn an_order_is_not_repeated_while_windows_counts_down_and_comes_back_if_it_was_aborted() {
        let mut saved = Saved::default();
        open_cycle(&mut saved, |t| snap_on(t, NIGHT, true, false, false, true), START);
        assert_eq!(saved.pending_order.take(), Some(Method::Quiet));

        advance(&policy(), &mut saved, &snap_on(START + 60, NIGHT, true, false, false, true));
        assert_eq!(saved.pending_order, None, "Windows is already counting down");
        advance(&policy(), &mut saved, &snap_on(START + ORDER_REPEAT_SECS, NIGHT, true, false, false, true));
        assert_eq!(saved.pending_order, Some(Method::Quiet), "the person aborted it; it is ordered again");
    }

    #[test]
    fn a_call_still_holds_the_quiet_restart_back_when_enforcing() {
        let mut saved = Saved::default();

        open_cycle(&mut saved, |t| snap_on(t, NIGHT, true, true, false, true), START);

        assert_eq!(saved.pending_order, None);
    }

    #[test]
    fn a_server_is_never_restarted_even_with_enforcement_on() {
        let due = OPENED + 3 * DAY;
        let mut saved = Saved::default();
        let server = |now| Snapshot { groups: vec!["servers".to_string()], ..snap_on(now, NIGHT, true, false, true, true) };
        open_cycle(&mut saved, server, START);
        assert_eq!(saved.pending_order, None);
        for now in [due - 600, due + 400, due + DAY] {
            advance(&policy(), &mut saved, &server(now));
            assert_eq!(saved.pending_order, None);
        }
    }

    // ---- the notice for a host with no tray

    #[test]
    fn a_host_without_a_tray_gets_the_reminder_and_then_the_warnings_as_plain_messages() {
        let due = OPENED + 3 * DAY;
        let mut saved = Saved::default();
        let no_tray = |now| snap_on(now, DAYTIME, false, false, true, false);

        open_cycle(&mut saved, no_tray, START);
        assert!(saved.pending_notice.take().unwrap().contains("need a restart"));

        advance(&policy(), &mut saved, &no_tray(due - 20 * 60));
        let warning = saved.pending_notice.take().unwrap();
        assert!(warning.contains("will restart in 20 minutes"), "{warning}");
        assert!(warning.contains("WSL, Docker and virtual machines"));

        advance(&policy(), &mut saved, &no_tray(due - 16 * 60));
        assert_eq!(saved.pending_notice, None, "at most one every five minutes");
        advance(&policy(), &mut saved, &no_tray(due - 20 * 60 + NOTICE_REPEAT_SECS));
        assert!(saved.pending_notice.is_some());
    }

    #[test]
    fn no_notice_is_sent_while_the_tray_runs_or_the_prompts_are_off() {
        let mut with_tray = Saved::default();
        open_cycle(&mut with_tray, |t| snap_on(t, DAYTIME, false, false, true, true), START);
        assert_eq!(with_tray.pending_notice, None);

        let mut prompts_off = Saved::default();
        open_cycle(&mut prompts_off, |t| snap_on(t, DAYTIME, false, false, false, false), START);
        assert_eq!(prompts_off.pending_notice, None);
    }

    /// msg.exe is for a policy that enforces: the prompts switch alone shows nothing outside the tray. And never in a call.
    #[test]
    fn no_plain_message_with_only_the_prompts_switch_or_during_a_call() {
        let mut prompts_only = Saved::default();
        let snapshot = |t| Snapshot { enforce: false, ..snap_on(t, DAYTIME, false, false, true, false) };
        open_cycle(&mut prompts_only, snapshot, START);
        assert_eq!(prompts_only.pending_notice, None);

        let mut in_call = Saved::default();
        open_cycle(&mut in_call, |t| snap_on(t, DAYTIME, false, true, true, false), START);
        assert_eq!(in_call.pending_notice, None);
    }

    #[test]
    fn the_plain_message_is_msg_exe_from_system32_with_the_text_as_one_argument() {
        let (program, args) = fallback_notice_command(2, "Save \"your\" work; & shutdown /s");

        assert!(program.ends_with("System32/msg.exe") || program.ends_with(r"System32\msg.exe"), "{program:?}");
        assert_eq!(args, vec!["2".to_string(), "/TIME:300".to_string(), "Save \"your\" work; & shutdown /s".to_string()]);
    }

    #[test]
    fn an_advance_notice_host_is_told_the_time_by_a_heads_up_and_is_not_restarted_quietly_even_when_enforcing() {
        let notice = RestartPolicy { treatment: crate::restart_policy::Treatment::AdvanceNotice, advance_notice_hours: 24, deadline_hours: 7 * 24, ..policy() };
        let due = OPENED + 7 * DAY;
        let mut saved = Saved::default();

        open_cycle_with(&notice, &mut saved, |t| snap_on(t, NIGHT, true, false, true, true), START);
        assert_eq!(saved.pending_order, None, "idle at night, enforcing, and still not restarted early");
        assert!(matches!(saved.view, Some(PromptView::Notify { restart_at: Some(at), heads_up: false, .. }) if at == due), "{:?}", saved.view);

        let log = advance(&notice, &mut saved, &snap_on(due - 24 * 3600, DAYTIME, false, false, true, true));
        assert!(log.iter().any(|l| l.contains("heads-up")), "{log:?}");
        assert!(matches!(saved.view, Some(PromptView::Notify { heads_up: true, .. })));
        assert_eq!(saved.view_delivered_at, None, "undelivered: the tray will collect it");
    }

    #[test]
    fn an_exempt_host_never_has_a_prompt_or_a_restart_ordered() {
        let exempt = RestartPolicy { treatment: crate::restart_policy::Treatment::Exempt, ..policy() };
        let due = OPENED + 3 * DAY;
        let mut saved = Saved::default();

        open_cycle_with(&exempt, &mut saved, |t| snap_on(t, NIGHT, true, false, true, false), START);
        for now in [due - 600, due + 400] {
            advance(&exempt, &mut saved, &snap_on(now, NIGHT, true, false, true, false));
            assert_eq!((saved.pending_order.clone(), saved.pending_notice.clone(), saved.view.clone()), (None, None, None));
        }
    }

    #[test]
    fn the_notice_for_a_host_with_no_tray_names_the_time_when_it_is_told_one() {
        let notice = notice_text(&PromptView::Notify { snoozes: vec![], restart_at: Some(START), heads_up: false, up_days: None, urgent: false }, START);
        assert!(notice.contains("will restart on") && notice.contains("plan around that time"), "{notice}");
        assert!(notice_text(&PromptView::Notify { snoozes: vec![], restart_at: None, heads_up: false, up_days: None, urgent: false }, START).contains("need a restart"));
        let up = notice_text(&PromptView::Notify { snoozes: vec![], restart_at: None, heads_up: false, up_days: Some(8), urgent: false }, START);
        assert!(up.contains("has not restarted in 8 days") && !up.contains("updates"), "{up}");
    }

    fn finished(method: Option<Method>) -> Saved {
        let report = RestartReport { required_at: START, deadline_at: START + 3 * DAY, method, snoozes_used: 2, extension_used: true, call_grace_used: false };
        Saved { last_report: Some(report), ..Saved::default() }
    }

    #[test]
    fn a_finished_cycle_is_reported_once_with_the_servers_names() {
        let mut saved = finished(Some(Method::Forced));
        let mut body = None;

        assert!(report_if_pending(&mut saved, "S1", |b| {
            body = Some(serde_json::to_value(b).unwrap());
            Ok(())
        }));
        assert!(saved.report_sent);
        assert_eq!(
            body.unwrap(),
            serde_json::json!({
                "serialNumber": "S1", "requiredAtUtc": "2027-01-15T08:00:00Z", "deadlineAtUtc": "2027-01-18T08:00:00Z",
                "method": "Forced", "snoozesUsed": 2, "extensionUsed": true, "callGraceUsed": false
            })
        );
        // Not again.
        assert!(!report_if_pending(&mut saved, "S1", |_| panic!("sent twice")));
    }

    #[test]
    fn a_failed_send_is_tried_again() {
        let mut saved = finished(Some(Method::User));

        assert!(!report_if_pending(&mut saved, "S1", |_| anyhow::bail!("offline")));
        assert!(!saved.report_sent);
        assert!(report_if_pending(&mut saved, "S1", |_| Ok(())));
    }

    #[test]
    fn nothing_finished_and_a_cycle_with_no_ending_send_nothing() {
        assert!(!report_if_pending(&mut Saved::default(), "S1", |_| panic!("sent")));

        let mut saved = finished(None);
        assert!(!report_if_pending(&mut saved, "S1", |_| panic!("sent")));
        assert!(saved.report_sent, "it is not kept for ever");
    }

    #[test]
    fn windows_own_servicing_is_found_by_image_name_in_any_case_and_an_unreadable_list_is_busy() {
        let list = |images: &[&str]| Ok(images.iter().map(|image| image.to_string()).collect::<Vec<_>>());
        assert_eq!(servicing_in(list(&[r"c:\windows\system32\svchost.exe", r"c:\windows\winsxs\amd64_x\tiworker.exe"])), Some("TiWorker.exe".to_string()));
        for (image, name) in [
            (r"C:\Windows\servicing\TrustedInstaller.exe", "TrustedInstaller.exe"),
            (r"c:\windows\system32\DISM.EXE", "dism.exe"),
            (r"c:\windows\temp\x\dismhost.exe", "DismHost.exe"),
            (r"c:\$windows.~bt\sources\setuphost.exe", "SetupHost.exe"),
            (r"c:\$windows.~bt\sources\setupprep.exe", "setupprep.exe"),
        ] {
            assert_eq!(servicing_in(list(&[image])), Some(name.to_string()), "{image}");
        }
        assert_eq!(servicing_in(list(&[r"c:\windows\explorer.exe", r"c:\tools\mytiworker.exe.bak", r"c:\tiworker\notepad.exe"])), None, "the file name, not a folder or a part of it");
        assert_eq!(servicing_in(list(&[])), None);
        assert_eq!(servicing_in(Err(anyhow::anyhow!("EnumProcesses failed"))), Some("the process list could not be read".to_string()));
    }

    #[test]
    fn a_restart_waits_for_windows_servicing_and_stops_waiting_after_two_hours_without_a_break() {
        let busy = || Some("TiWorker.exe".to_string());
        // Idle: go, and no run of busy readings.
        assert_eq!(windows_servicing_verdict(None, Some(START), START + 5), (Servicing::Go, None));
        // First busy reading starts the run and holds.
        assert_eq!(windows_servicing_verdict(busy(), None, START), (Servicing::Hold("TiWorker.exe".into()), Some(START)));
        // Under two hours: still held, the run keeps its start.
        assert_eq!(windows_servicing_verdict(busy(), Some(START), START + 2 * 3600 - 1), (Servicing::Hold("TiWorker.exe".into()), Some(START)));
        // Two hours: restart anyway.
        assert_eq!(windows_servicing_verdict(busy(), Some(START), START + 2 * 3600), (Servicing::GoAnyway, Some(START)));
        // A break in the middle starts the two hours again.
        let (_, since) = windows_servicing_verdict(None, Some(START), START + 3600);
        assert_eq!(windows_servicing_verdict(busy(), since, START + 3 * 3600), (Servicing::Hold("TiWorker.exe".into()), Some(START + 3 * 3600)));
    }

    #[test]
    fn the_restart_is_ordered_another_way_only_when_windows_logged_none_after_two_minutes_and_only_once() {
        assert!(should_fall_back(START, START + 120, Some(false), false));
        assert!(!should_fall_back(START, START + 119, Some(false), false), "too soon");
        assert!(!should_fall_back(START, START + 600, Some(true), false), "Windows logged it: somebody ran shutdown /a, which is allowed");
        assert!(!should_fall_back(START, START + 600, None, false), "an unknown answer never forces a restart");
        assert!(!should_fall_back(START, START + 600, Some(false), true), "once per order");
    }

    fn ordered(at: i64) -> Saved {
        Saved { order_check: Some(OrderCheck { ordered_at: at, checked: false, fell_back: false }), ..Saved::default() }
    }

    #[test]
    fn confirming_an_order_asks_once_and_falls_back_once() {
        let mut saved = ordered(START);
        let asked = std::cell::Cell::new(0);
        let fell = std::cell::Cell::new(0);
        let run = |saved: &mut Saved, now, logged: anyhow::Result<bool>| {
            let mut answer = Some(logged);
            confirm_order(saved, now, true, |at| {
                assert_eq!(at, START, "asks about events since the order");
                asked.set(asked.get() + 1);
                answer.take().unwrap()
            }, || {
                fell.set(fell.get() + 1);
                Ok(())
            })
        };

        assert!(run(&mut saved, START + 60, Ok(false)).is_empty());
        assert_eq!((asked.get(), fell.get()), (0, 0), "not before 120 seconds");

        let log = run(&mut saved, START + 130, Ok(false));
        assert_eq!((asked.get(), fell.get()), (1, 1));
        assert!(log.iter().any(|line| line.contains("did not start")) && log.iter().any(|line| line.contains("Win32ShutdownTracker")), "{log:?}");

        assert!(run(&mut saved, START + 190, Ok(false)).is_empty());
        assert_eq!((asked.get(), fell.get()), (1, 1), "once per order");
    }

    #[test]
    fn a_restart_windows_logged_or_a_failed_query_orders_nothing_more() {
        for answer in [Ok(true), Err(anyhow::anyhow!("wevtutil exited with 15007"))] {
            let mut saved = ordered(START);
            let mut fell = 0;
            let log = confirm_order(&mut saved, START + 200, true, |_| answer, || {
                fell += 1;
                Ok(())
            });
            assert_eq!(fell, 0, "{log:?}");
            assert!(saved.order_check.is_some_and(|check| check.checked && !check.fell_back));
        }
    }

    #[test]
    fn an_order_nobody_may_act_on_any_more_is_dropped_unchecked() {
        let mut saved = ordered(START);
        let log = confirm_order(&mut saved, START + 200, false, |_| unreachable!("enforcement is off or nothing is needed"), || unreachable!());
        assert!(log.is_empty() && saved.order_check.is_none());

        let mut old = ordered(START);
        confirm_order(&mut old, START + 3 * 3600, true, |_| unreachable!("a stale order is not asked about"), || unreachable!());
        assert!(old.order_check.is_none());
    }
}
