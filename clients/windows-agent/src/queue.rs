use std::fs;
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};

use crate::forced_patch_run::ForcedPatchRun;

/// The privilege handoff between this agent's two halves, and the reason it exists at all.
///
/// The macOS agent's handoff is partial: its per-user process holds this host's identity and runs
/// Homebrew upgrades itself (Homebrew refuses to run as root), handing the daemon only what needs
/// root — an OS update, and an AI-researched script against a root-owned `/Applications` bundle
/// (see its `upgrade::runs_as_root`). On Windows nothing of that is possible unprivileged:
///
/// - **Running an upgrade** writes to `%ProgramFiles%` and the machine-wide registry. `msiexec /qn`,
///   `winget upgrade` for a machine-scope package, and anything `choco` does all need elevation,
///   and there is no per-user equivalent that would work instead.
/// - **Asking what's pending** needs this host's mutual-TLS identity, and that identity is
///   deliberately locked to SYSTEM and Administrators (see `config::identity_dir`) so the client
///   private key isn't readable by whoever happens to be logged in.
///
/// So on Windows the tray process performs no privileged action and makes no network call at all:
/// it decides *when* to patch (policy, schedule, the confirm/delay dialog, progress) and asks the
/// service to do each step. The security property the macOS queue was built around is preserved
/// exactly, and in fact strengthened: **a request never carries anything executable**. An app-patch
/// request names an application and nothing else; the service independently fetches that
/// application's upgrade path from the server and verifies its signature before running anything
/// (see `upgrade::patch_one`). A malicious or corrupted request file can, at worst, cause an
/// already-approved upgrade to run early — never arbitrary code as SYSTEM.
///
/// The directory is writable by `BUILTIN\Users` and acted on only by the service, mirroring the
/// macOS queue's `root:admin 0770` — see packaging/install.ps1.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RequestKind {
    /// "What is there to patch right now?" — answered from the server, with this host's identity.
    Plan,
    /// "Run the (already server-signed) upgrade for this one application." Body: the application
    /// name, exactly as reported in the inventory.
    AppPatch,
    /// "Install pending Windows updates." No body — the service always runs the same fixed
    /// install, so this can never carry instructions of its own.
    OsUpdate,
    /// "Check in with the server now" — the menu's "Check In Now", see
    /// `checkin_schedule::request_now`. No body — the service runs the same check-in it runs on
    /// the hour (`service::Agent::check_in`), just now.
    CheckIn,
    /// "Has an administrator forced a patch run against this host?" — asked once a scheduler tick,
    /// because the tray holds no mutual-TLS identity and so cannot ask the server itself. No body,
    /// and nothing a forged one could influence: the service asks the server about *this* host and
    /// no other, the same as for a `Plan`.
    ///
    /// Note what a forged request can still do, since it is the one thing here that is not merely
    /// an early read: the server marks the instructions collected as it answers, so a request the
    /// real tray never sees consumes them. That costs a local user nothing they did not already
    /// have — the tray process is theirs to kill, which stops patching altogether — but it is worth
    /// knowing before this kind is given a body or a second reader.
    ForcedPatchRuns,
    /// "Restart this host to finish the Windows update you just installed." Sent only after an
    /// administrator's forced Windows update has installed and said it needs a restart.
    ///
    /// The queue directory is writable by every local user, so this request is treated as a
    /// *prompt*, never an instruction. Nothing in it is honoured: the body (a delay, which trays
    /// before 0.12.7 needed to send and still do) is ignored, and the service decides both
    /// *whether* and *when* for itself — see [`restart_decision`]:
    ///
    /// - **Only after its own install.** The service restarts only within
    ///   [`RESTART_AUTHORISATION_WINDOW`] of a Windows update *it* installed reporting that a
    ///   restart is required, and only once per install ([`RestartAuthorisation`]). A planted
    ///   request at any other time restarts nothing.
    /// - **Never under somebody's unsaved work.** The service reads every interactive session on
    ///   the host (`presence::logged_on_sessions`), not just the requesting tray's. Anybody logged
    ///   on but locked or disconnected defers the restart; everyone at their desk gets
    ///   [`RESTART_DELAY_ATTENDED`] with Windows' own countdown.
    /// - **Never instantly.** Every delay it can choose is at least [`MIN_RESTART_DELAY_SECONDS`],
    ///   and `os_update::restart` refuses anything outside the bounds as a last line.
    Restart,
    /// "Is there a restart prompt for me to show, and here is what the person chose." The body is one of a short list of
    /// words (`restart_prompt::request_body`) and nothing else is read. A prompt, never an instruction: the service
    /// honours a choice only while a restart is actually pending and its policy has a cycle open, a snooze never moves the
    /// deadline, and "restart now" still goes through the restart safeguards. Does nothing at all unless the prompts have
    /// been switched on for this host (`restart_watch::prompts_enabled`). The answer is a JSON `restart_prompt::Reply` in
    /// `output`.
    RestartPrompt,
    /// The same conversation for the browser relaunch prompt (`browser_prompt`).
    /// The body is the same short list of words (`restart_prompt::request_body`) and nothing else is read. A prompt, never
    /// an instruction: honoured only while a browser relaunch is actually pending, and the answer is a JSON
    /// `browser_updates::BrowserReply`, answered by `browser_probe::answer`. Does nothing unless `browser-relaunch-enabled` exists in the state directory.
    BrowserPrompt,
}

/// What the service answers an [`RequestKind::OsUpdate`] with when Windows said the updates it
/// installed need a restart to finish. The tray reads it back with [`reboot_required`]. In the output
/// rather than a field of its own because [`RequestResult`] is built literally in a lot of places, and
/// a tray and a service at different versions — normal for the seconds around a self-update — then
/// still understand each other: an older service simply never says it.
pub const REBOOT_REQUIRED_OUTPUT: &str = "installed pending Windows updates; a restart is required to finish";

/// Whether the service said the Windows updates it installed need a restart.
///
/// Also true for a *failed* install whose output says a restart is needed: one update failed and another installed and
/// asked for one. The failure is reported as such; the restart is not lost with it.
pub fn reboot_required(result: &RequestResult) -> bool {
    result.output == REBOOT_REQUIRED_OUTPUT || (!result.success && result.output.contains(crate::os_update::REBOOT_REQUIRED_MARKER))
}

/// The longest restart notice the service will start, in seconds.
pub const MAX_RESTART_DELAY_SECONDS: u64 = 10 * 60;

/// The shortest restart notice the service will start, in seconds. Zero is the dangerous value — a
/// restart with no countdown closes every open application with no chance to save — so nothing
/// below this reaches `shutdown.exe`, whoever asked (`os_update::restart` checks [`restart_delay_in_bounds`]).
pub const MIN_RESTART_DELAY_SECONDS: u64 = 60;

/// The notice when everybody logged on is at their desk: the same five minutes the warning before
/// patching gives (`patch_cycle::WARNING_PERIOD`), shown by Windows' own countdown.
pub const RESTART_DELAY_ATTENDED: u64 = 5 * 60;

/// The notice when nobody at all is logged on to the host: nobody to lose work, so only long enough
/// for the install's result to have been reported, and still the minimum.
pub const RESTART_DELAY_NOBODY_LOGGED_ON: u64 = MIN_RESTART_DELAY_SECONDS;

/// How long after the service's own Windows update install a [`RequestKind::Restart`] is still
/// honoured. The tray asks within seconds of reading the install's result; this is generous slack
/// for a slow tray, and short enough that an install from hours ago cannot be used to restart the
/// host later.
pub const RESTART_AUTHORISATION_WINDOW: Duration = Duration::from_secs(10 * 60);

/// The start of what the service answers a [`RequestKind::Restart`] with when it decided not to
/// restart. Read back by the tray with [`restart_deferred`]; an older service never says it.
pub const RESTART_DEFERRED_OUTPUT: &str = "not restarting";

/// Whether the service declined a restart request rather than starting one.
pub fn restart_deferred(result: &RequestResult) -> bool {
    result.output.starts_with(RESTART_DEFERRED_OUTPUT)
}

/// Whether `seconds` is a restart notice the service may start.
pub fn restart_delay_in_bounds(seconds: u64) -> bool {
    (MIN_RESTART_DELAY_SECONDS..=MAX_RESTART_DELAY_SECONDS).contains(&seconds)
}

/// Remembers that the service itself just installed a Windows update that needs a restart, which is
/// the only thing that makes a [`RequestKind::Restart`] worth acting on. Held in the service's memory
/// only — never on disk, where the same local users who can write the queue could write it too — so
/// a service restart forgets it, which is the safe direction.
#[derive(Debug, Default)]
pub struct RestartAuthorisation {
    granted_at: Option<Instant>,
}

impl RestartAuthorisation {
    fn grant(&mut self, now: Instant) {
        self.granted_at = Some(now);
    }

    /// Whether a restart is authorised at `now`, consuming the authorisation either way: one
    /// install buys at most one restart request, honoured or deferred.
    fn take(&mut self, now: Instant) -> bool {
        self.granted_at
            .take()
            .is_some_and(|granted| now.saturating_duration_since(granted) <= RESTART_AUTHORISATION_WINDOW)
    }
}

/// What the service does with a [`RequestKind::Restart`].
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum RestartDecision {
    /// Start `shutdown.exe /r` with this many seconds' notice.
    RestartIn(u64),
    /// Restart nothing; the reason is logged and returned to the tray.
    Defer(String),
}

/// The whole restart rule, pure so it is pinned by tests. `sessions` is every interactive logon
/// on the host (`presence::logged_on_sessions`), read when the request arrives — i.e. after the
/// install, right before the restart, not once before an install that can take an hour.
pub fn restart_decision(authorised: bool, sessions: &anyhow::Result<Vec<crate::presence::LogonState>>) -> RestartDecision {
    use crate::presence::LogonState;

    if !authorised {
        return RestartDecision::Defer(format!(
            "{RESTART_DEFERRED_OUTPUT}: this service has not just installed a Windows update that needs a restart"
        ));
    }
    match sessions {
        Err(err) => RestartDecision::Defer(format!(
            "{RESTART_DEFERRED_OUTPUT}: could not tell who is logged on ({err:#}), so somebody may have unsaved work"
        )),
        Ok(sessions) if sessions.is_empty() => RestartDecision::RestartIn(RESTART_DELAY_NOBODY_LOGGED_ON),
        Ok(sessions) if sessions.iter().any(|s| *s == LogonState::Away) => RestartDecision::Defer(format!(
            "{RESTART_DEFERRED_OUTPUT}: somebody is logged on but locked or disconnected and could lose unsaved work; \
             Windows will finish the update at the next restart"
        )),
        Ok(_) => RestartDecision::RestartIn(RESTART_DELAY_ATTENDED),
    }
}

/// The rule for "Restart now" on a restart card (`restart_watch::restart_now`): [`restart_decision`]'s, except that when
/// exactly one person is signed in and at their desk, Windows' minimum [`MIN_RESTART_DELAY_SECONDS`] rather than
/// [`RESTART_DELAY_ATTENDED`]. That person asked for it, after a card telling them to save their work, so five more
/// minutes was only waiting: on 11 Dec 2026 (IP-1180) a person setting up new PCs, which restart several times, saved and
/// closed everything, clicked Restart now and then watched Windows count down five minutes each time. Everything else is
/// [`restart_decision`]'s: anybody locked, disconnected or unreadable still defers, and a second person at the desk, who
/// did not click anything, still gets the full five minutes. The admin's "Patch now" restart ([`RequestKind::Restart`])
/// does not come here: nobody at the desk asked for that one.
pub fn restart_now_decision(sessions: &anyhow::Result<Vec<crate::presence::LogonState>>) -> RestartDecision {
    match (restart_decision(true, sessions), sessions) {
        (RestartDecision::RestartIn(_), Ok(sessions)) if sessions.len() == 1 => RestartDecision::RestartIn(MIN_RESTART_DELAY_SECONDS),
        (decision, _) => decision,
    }
}

impl RequestKind {
    /// The file extension a request of this kind is written with. Part of the on-disk protocol
    /// between the two halves: the service dispatches on it (see `process_queue`), so these strings
    /// are load-bearing rather than cosmetic.
    fn extension(self) -> &'static str {
        match self {
            RequestKind::Plan => "plan.request",
            RequestKind::AppPatch => "app-patch.request",
            RequestKind::OsUpdate => "os-update.request",
            RequestKind::CheckIn => "check-in.request",
            RequestKind::ForcedPatchRuns => "forced-patch-runs.request",
            RequestKind::Restart => "restart.request",
            RequestKind::RestartPrompt => "restart-prompt.request",
            RequestKind::BrowserPrompt => "browser-prompt.request",
        }
    }

    fn from_file_name(file_name: &str) -> Option<Self> {
        for kind in [
            RequestKind::Plan,
            RequestKind::AppPatch,
            RequestKind::OsUpdate,
            RequestKind::CheckIn,
            RequestKind::ForcedPatchRuns,
            RequestKind::Restart,
            RequestKind::RestartPrompt,
            RequestKind::BrowserPrompt,
        ] {
            if file_name.ends_with(kind.extension()) {
                return Some(kind);
            }
        }
        None
    }
}

/// What the service writes back for a completed request. `data` carries a `Plan`'s answer and is
/// absent for the two action kinds, which have nothing to report beyond success and output;
/// `forced` carries a [`RequestKind::ForcedPatchRuns`] answer and is empty for everything else.
///
/// Two fields rather than one polymorphic payload, because the two answers are different shapes and
/// a tray process reading the wrong one would be a silent mismatch rather than a parse error. Both
/// are defaulted on read, so a tray process and a service at different versions — which is the
/// normal state of affairs for the seconds around a self-update — still understand each other.
#[derive(Debug, Serialize, Deserialize)]
pub struct RequestResult {
    pub success: bool,
    pub output: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub data: Option<Plan>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    pub forced: Vec<ForcedPatchRun>,
}

/// One application the server says is patchable on this host, reduced to just what the tray process
/// needs to show progress. Deliberately not the full `UpgradeStatus`: the tray never sees a script,
/// a command, or a signature, because it never runs one.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct PlannedApp {
    pub application_name: String,
    pub latest_version: Option<String>,
    /// Whether the service found the application open when it made this plan — `None` when it
    /// could not tell, which `running_apps::partition` reads as open. The tray cannot read the
    /// image path of an elevated process or another session's, so it takes the service's word.
    /// `serde(default)` because a tray can briefly be newer than the service it asks (a self-update
    /// restarts both, separately); an older service's plan then reads as "could not tell", which is
    /// the prompt every row got before.
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub open: Option<bool>,
    /// `"Install"` or `"Uninstall"` when this item is a software title rather than an upgrade —
    /// see `upgrade::act_on_assigned`. Only a forced run ("Run now") keeps such an item; a
    /// scheduled cycle drops it (`Plan::without_actions`). `#[serde(default)]` because a plan
    /// crosses the queue between two processes that may be different versions for the minutes a
    /// self-update takes. Never anything secret: the tray never sees a secret, and this queue
    /// directory is writable by `Users`.
    #[serde(default)]
    pub action: Option<String>,
}

/// The body of a scheduled cycle's [`RequestKind::Plan`]: count the Windows update as pending only when one
/// may restart (`os_update::OsUpdateStatus::may_restart`). One that never restarts is the silent pass's, so
/// it is nothing to ask anybody about. Any other body, an older tray's empty one included, counts every
/// update, which is what "Patch Now" and an administrator's forced run want. The macOS `patch_cycle::plan`
/// takes the same flag.
pub const PLAN_RESTARTING_UPDATES_ONLY: &str = "restarting-updates-only";

/// The answer to a [`RequestKind::Plan`] request — the Windows equivalent of what
/// `patch_cycle::plan` computes inline on macOS.
#[derive(Debug, Clone, Default, Serialize, Deserialize)]
pub struct Plan {
    pub apps: Vec<PlannedApp>,
    pub os_update_available: bool,
}

impl Plan {
    /// The names the confirmation dialog lists, in the order they will be patched — see
    /// `dialogs::confirm_card`.
    pub fn app_names(&self) -> Vec<String> {
        self.apps.iter().map(|app| app.application_name.clone()).collect()
    }

    pub fn total(&self) -> usize {
        self.apps.len() + usize::from(self.os_update_available)
    }

    pub fn is_empty(&self) -> bool {
        self.total() == 0
    }

    /// Narrows this plan to the applications an administrator actually forced, and drops the
    /// Windows update with it.
    ///
    /// Both halves matter. "Force this application" names one row on one screen, so a forced run
    /// that also installed every other pending patch — and a Windows update, which reboots — would
    /// do enormously more than was asked, in the one situation where the person asking is least
    /// able to absorb the surprise. And the names are matched case-insensitively because that is
    /// how applications are matched everywhere else in this agent and on the server.
    ///
    /// Lives on `Plan` here rather than in `patch_cycle` (where the other two agents keep it,
    /// on their own `PendingWork`) only because `Plan` is this agent's version of that type and it
    /// lives in this file. Kept identical in behaviour to the other two.
    pub fn narrowed_to(self, application_names: &[String]) -> Plan {
        let apps = self
            .apps
            .into_iter()
            .filter(|app| application_names.iter().any(|name| name.eq_ignore_ascii_case(&app.application_name)))
            .collect();

        Plan { apps, os_update_available: false }
    }

    /// This plan without any software title's install or uninstall items — what a scheduled cycle
    /// (`run`, `run_now`, and on Linux `run_unattended`) works through. Those items belong to the
    /// privileged half's timer check-in (`upgrade::act_on_assigned`), which runs them silently with
    /// nobody needing to be asked, and to a forced run ("Run now"), which keeps them. Dropped
    /// *before* `is_empty` is asked, so a host whose only pending work is an install never puts up a
    /// confirm dialog for it. Kept identical in the other two agents.
    pub fn without_actions(self) -> Plan {
        Plan { apps: self.apps.into_iter().filter(|app| app.action.is_none()).collect(), ..self }
    }

    /// Whether every item is a software title and there is no OS update — a forced run that is
    /// only "Run now" on a title, which runs silently: no five-minute warning, no notifications and
    /// no progress window, the same as the timer check-in would have done it.
    pub fn is_only_actions(&self) -> bool {
        !self.os_update_available && !self.apps.is_empty() && self.apps.iter().all(|app| app.action.is_some())
    }
}

fn now_epoch() -> u64 {
    SystemTime::now().duration_since(UNIX_EPOCH).unwrap_or_default().as_secs()
}

fn result_path_for(request_path: &Path) -> PathBuf {
    let mut path = request_path.as_os_str().to_os_string();
    path.push(".result.json");
    PathBuf::from(path)
}

/// Drops a request into the queue and returns its path. The file name carries the process id and a
/// monotonic counter alongside the timestamp so two requests made inside the same second — which a
/// patch cycle does constantly, one per application — can't collide on a name and read each other's
/// results.
fn write_request(queue_dir: &Path, kind: RequestKind, body: &str) -> Result<PathBuf> {
    use std::sync::atomic::{AtomicU64, Ordering};
    static COUNTER: AtomicU64 = AtomicU64::new(0);

    fs::create_dir_all(queue_dir).with_context(|| format!("could not create queue directory {}", queue_dir.display()))?;

    let sequence = COUNTER.fetch_add(1, Ordering::Relaxed);
    let request_path = queue_dir.join(format!("{}-{}-{sequence}.{}", now_epoch(), std::process::id(), kind.extension()));
    fs::write(&request_path, body).context("could not write the queue request")?;
    Ok(request_path)
}

/// When a request was written and by which process, read back from its file name (`<epoch>-<pid>-<seq>.<kind>`, see
/// [`write_request`]). `None` for a name that doesn't have both, which `process_queue` then handles as before.
pub fn request_origin(path: &Path) -> Option<(u64, u32)> {
    let name = path.file_name()?.to_str()?;
    let mut parts = name.split('.').next()?.split('-');
    let epoch = parts.next()?.parse().ok()?;
    let pid = parts.next()?.parse().ok()?;
    // The sequence must follow, so `<epoch>-<pid>.<kind>` isn't taken for a request that has a pid.
    parts.next()?.parse::<u64>().ok()?;
    Some((epoch, pid))
}

/// Submits a request and blocks (polling) until the service writes a result, or `timeout` elapses.
///
/// Polling rather than a directory-change notification on this side on purpose: the tray process is
/// already blocked on this one step and has nothing else to do, and a 1-second poll of a single
/// known path costs nothing next to the install it's waiting for. The *service* side is the one
/// that can't afford to poll, and doesn't — see `service`'s directory watch.
pub fn submit(queue_dir: &Path, kind: RequestKind, body: &str, timeout: Duration) -> Result<RequestResult> {
    let request_path = write_request(queue_dir, kind, body)?;
    let result_path = result_path_for(&request_path);

    let started = Instant::now();
    loop {
        if let Ok(contents) = fs::read_to_string(&result_path) {
            let _ = fs::remove_file(&result_path);
            return serde_json::from_str(&contents).context("could not parse the queue result written by the service");
        }

        if started.elapsed() >= timeout {
            // Removed so an abandoned request isn't executed long after the tray process stopped
            // caring about it — a patch starting with no progress window and no warning is worse
            // than one that didn't start.
            let _ = fs::remove_file(&request_path);
            anyhow::bail!("timed out waiting for the kintsugi-agent service to answer a {kind:?} request");
        }

        std::thread::sleep(Duration::from_secs(1));
    }
}

/// What the service does with one request. Implemented by `service` (which owns the HTTP client and
/// this host's identity); kept as a trait so `process_queue`'s dispatch and ordering logic can be
/// tested without any of that.
pub trait RequestHandler {
    /// `restarting_updates_only` is the request body being [`PLAN_RESTARTING_UPDATES_ONLY`].
    fn plan(&mut self, restarting_updates_only: bool) -> Result<Plan>;
    /// Answers a [`RequestKind::ForcedPatchRuns`] — see `forced_patch_run::collect`, which is what
    /// the service's implementation calls.
    fn forced_patch_runs(&mut self) -> Result<Vec<ForcedPatchRun>>;
    /// Whether the process that wrote a request (`pid`, at `requested_epoch`) is still there to receive its answer.
    /// `process_queue` drops a request whose sender has gone, rather than act for a tray that no longer exists. A
    /// default that asks Windows; tests override it so none touches a real process.
    fn requester_alive(&self, pid: u32, requested_epoch: u64) -> bool {
        crate::process::alive_since(pid, requested_epoch)
    }
    /// Called each time `process_queue` answers a [`RequestKind::ForcedPatchRuns`], which only a tray sends: the service
    /// records that a tray is alive and polling (`service::service_may_claim`). A default that does nothing, so the
    /// handlers in tests need not know.
    fn note_tray_forced_poll(&mut self) {}
    fn patch_application(&mut self, application_name: &str) -> Result<()>;
    fn install_os_updates(&mut self) -> Result<crate::os_update::InstallOutcome>;
    /// Starts a restart of this host in `delay_seconds`, with Windows' own on-screen countdown.
    /// Called only once [`restart_decision`] has said so.
    fn restart_host(&mut self, delay_seconds: u64) -> Result<()>;
    /// Every interactive logon on this host — `presence::logged_on_sessions` in the service.
    fn logged_on_sessions(&mut self) -> Result<Vec<crate::presence::LogonState>>;
    /// Answers a [`RequestKind::CheckIn`]. Returns the message the tray process shows.
    fn check_in(&mut self) -> Result<String>;
}

/// The service's half of the handoff: processes every pending request found, oldest first, so a
/// request dropped while the service was already mid-run isn't silently skipped.
///
/// Runs to completion for each request before moving on, deliberately: two `winget upgrade`
/// invocations at once would fight over the same package cache, and the tray process asks for one
/// application at a time anyway.
///
/// `restart` is the service's memory of its own last install, carried across calls — see
/// [`RestartAuthorisation`].
pub fn process_queue(queue_dir: &Path, handler: &mut impl RequestHandler, restart: &mut RestartAuthorisation) {
    // Not the tray's restart-prompt polls: they have their own thread ([`process_restart_prompts`]), because this
    // loop can be busy for many minutes in a check-in, a download or a patch, and a tray that waits that long for
    // an answer gives up and loses the person's choice.
    for (request_path, kind) in pending_requests(queue_dir, |kind| !matches!(kind, RequestKind::RestartPrompt | RequestKind::BrowserPrompt)) {
        // Every sender waits on its answer (`submit`), so a request whose sender has gone has nobody to act for: a
        // forced run collected for a dead tray is lost (the server marks it collected when fetched), and an AppPatch,
        // OsUpdate or Restart is an install or restart nobody announced. Dropped with no result, and before
        // `run_request`, so a dropped ForcedPatchRuns never reaches `note_tray_forced_poll` and a dead tray never holds
        // off the service's own claim. A failed liveness read counts as alive; a name that doesn't parse is processed.
        if let Some((requested_epoch, pid)) = request_origin(&request_path) {
            if !handler.requester_alive(pid, requested_epoch) {
                let file = request_path.file_name().and_then(|name| name.to_str()).unwrap_or_default();
                crate::logging::info(&format!("dropping {kind:?} request {file}: the process that asked ({pid}) has gone"));
                let _ = fs::remove_file(&request_path);
                continue;
            }
        }

        crate::logging::info(&format!("processing {kind:?} request: {}", request_path.display()));

        let body = fs::read_to_string(&request_path).unwrap_or_default();
        let result = run_request(kind, body.trim(), handler, restart);

        crate::logging::info(&format!(
            "{kind:?} request finished: success={} {}",
            result.success,
            result.output.trim()
        ));

        finish_request(&request_path, &result);
    }
}

/// Answers every pending [`RequestKind::RestartPrompt`] with `answer`, which gets the request's body and returns the
/// JSON the tray reads. Run by the restart worker thread, never by [`process_queue`]. Not logged per request: the tray
/// polls every 30 seconds.
pub fn process_restart_prompts(queue_dir: &Path, answer: &dyn Fn(&str) -> Result<String>) {
    answer_prompts(queue_dir, RequestKind::RestartPrompt, answer);
}

/// [`process_restart_prompts`] for the browser relaunch prompt ([`RequestKind::BrowserPrompt`]), on the same thread.
pub fn process_browser_prompts(queue_dir: &Path, answer: &dyn Fn(&str) -> Result<String>) {
    answer_prompts(queue_dir, RequestKind::BrowserPrompt, answer);
}

fn answer_prompts(queue_dir: &Path, wanted: RequestKind, answer: &dyn Fn(&str) -> Result<String>) {
    for (request_path, _) in pending_requests(queue_dir, |kind| kind == wanted) {
        let body = fs::read_to_string(&request_path).unwrap_or_default();
        let result = match answer(body.trim()) {
            Ok(output) => RequestResult { success: true, output, data: None, forced: Vec::new() },
            Err(err) => RequestResult { success: false, output: format!("{err:#}"), data: None, forced: Vec::new() },
        };
        finish_request(&request_path, &result);
    }
}

/// The pending requests of the wanted kinds, oldest first, so a request dropped while the service was already mid-run
/// isn't silently skipped.
fn pending_requests(queue_dir: &Path, wanted: impl Fn(RequestKind) -> bool) -> Vec<(PathBuf, RequestKind)> {
    let Ok(entries) = fs::read_dir(queue_dir) else {
        return Vec::new();
    };

    let mut requests: Vec<(PathBuf, RequestKind)> = entries
        .filter_map(|entry| entry.ok())
        .map(|entry| entry.path())
        .filter_map(|path| {
            let kind = path.file_name().and_then(|name| name.to_str()).and_then(RequestKind::from_file_name)?;
            wanted(kind).then_some((path, kind))
        })
        .collect();
    // Lexicographic order is chronological here because every name starts with a fixed-width epoch
    // — good until the year 2286, by which point the sort key gains a digit.
    requests.sort_by(|a, b| a.0.cmp(&b.0));
    requests
}

/// The request is removed first, and the result written second: the tray process waits on the result file, so
/// writing it while the request still existed would leave a window where a crash here re-runs a request that has
/// already been answered.
fn finish_request(request_path: &Path, result: &RequestResult) {
    let _ = fs::remove_file(request_path);
    if let Ok(json) = serde_json::to_string(result) {
        if let Err(err) = fs::write(result_path_for(request_path), json) {
            crate::logging::warn(&format!("could not write the queue result: {err}"));
        }
    }
}

fn run_request(kind: RequestKind, body: &str, handler: &mut impl RequestHandler, restart: &mut RestartAuthorisation) -> RequestResult {
    match kind {
        RequestKind::Plan => match handler.plan(body == PLAN_RESTARTING_UPDATES_ONLY) {
            Ok(plan) => RequestResult {
                success: true,
                output: format!("{} application(s) pending, os_update_available={}", plan.apps.len(), plan.os_update_available),
                data: Some(plan),
                forced: Vec::new(),
            },
            Err(err) => RequestResult { success: false, output: format!("{err:#}"), data: None, forced: Vec::new() },
        },
        RequestKind::AppPatch => {
            if body.is_empty() {
                return RequestResult { success: false, output: "no application name in the request".to_string(), data: None, forced: Vec::new() };
            }
            match handler.patch_application(body) {
                Ok(()) => RequestResult { success: true, output: format!("patched {body}"), data: None, forced: Vec::new() },
                Err(err) => RequestResult { success: false, output: format!("{err:#}"), data: None, forced: Vec::new() },
            }
        }
        RequestKind::OsUpdate => match handler.install_os_updates() {
            Ok(outcome) => {
                if outcome.reboot_required {
                    restart.grant(Instant::now());
                }
                RequestResult {
                    success: true,
                    output: if outcome.reboot_required { REBOOT_REQUIRED_OUTPUT.to_string() } else { "installed pending Windows updates".to_string() },
                    data: None,
                    forced: Vec::new(),
                }
            }
            Err(err) => {
                // An update that installed and wants a restart still gets one, though another in the batch failed.
                if crate::os_update::failure_needs_restart(&err) {
                    restart.grant(Instant::now());
                }
                RequestResult { success: false, output: format!("{err:#}"), data: None, forced: Vec::new() }
            }
        },
        // The body is deliberately not read — see `RequestKind::Restart`.
        RequestKind::Restart => {
            let authorised = restart.take(Instant::now());
            let sessions = if authorised { handler.logged_on_sessions() } else { Ok(Vec::new()) };
            match restart_decision(authorised, &sessions) {
                RestartDecision::RestartIn(seconds) => match handler.restart_host(seconds) {
                    Ok(()) => RequestResult { success: true, output: format!("restarting in {seconds} second(s)"), data: None, forced: Vec::new() },
                    Err(err) => RequestResult { success: false, output: format!("{err:#}"), data: None, forced: Vec::new() },
                },
                // Success, not failure: declining is the service doing its job, and the tray tells
                // the person to restart when convenient rather than logging an error.
                RestartDecision::Defer(reason) => RequestResult { success: true, output: reason, data: None, forced: Vec::new() },
            }
        }
        // Answered by `process_restart_prompts` on its own thread; `process_queue` never passes one here.
        RequestKind::RestartPrompt | RequestKind::BrowserPrompt => RequestResult { success: false, output: "prompts are answered elsewhere".to_string(), data: None, forced: Vec::new() },
        RequestKind::CheckIn => match handler.check_in() {
            Ok(output) => RequestResult { success: true, output, data: None, forced: Vec::new() },
            Err(err) => RequestResult { success: false, output: format!("{err:#}"), data: None, forced: Vec::new() },
        },
        RequestKind::ForcedPatchRuns => {
            handler.note_tray_forced_poll();
            match handler.forced_patch_runs() {
                Ok(forced) => RequestResult {
                    success: true,
                    output: format!("{} forced patch run(s) collected", forced.len()),
                    data: None,
                    forced,
                },
                Err(err) => RequestResult { success: false, output: format!("{err:#}"), data: None, forced: Vec::new() },
            }
        }
    }
}

/// Deletes every request and result left in the queue. Called once by the service at startup: a
/// request written before a reboot has an owner that is long gone, and acting on it would start an
/// unannounced patch cycle with nothing showing progress.
pub fn discard_stale(queue_dir: &Path) {
    let Ok(entries) = fs::read_dir(queue_dir) else {
        return;
    };

    for path in entries.filter_map(|entry| entry.ok()).map(|entry| entry.path()) {
        let is_ours = path
            .file_name()
            .and_then(|name| name.to_str())
            .is_some_and(|name| RequestKind::from_file_name(name).is_some() || name.ends_with(".result.json"));
        if is_ours {
            if let Err(err) = fs::remove_file(&path) {
                crate::logging::warn(&format!("could not discard the stale queue entry {}: {err}", path.display()));
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Records what it was asked to do and answers however the test needs — the whole point of
    /// `RequestHandler` being a trait.
    #[derive(Default)]
    struct RecordingHandler {
        patched: Vec<String>,
        os_updates_installed: usize,
        plans_requested: usize,
        check_ins: usize,
        forced_collections: usize,
        fail_patches: bool,
        install_error: Option<String>,
        restarts: Vec<u64>,
        reboot_required: bool,
        sessions: Vec<crate::presence::LogonState>,
        requester_gone: bool,
        tray_polls: usize,
    }

    impl RequestHandler for RecordingHandler {
        fn requester_alive(&self, _pid: u32, _requested_epoch: u64) -> bool {
            !self.requester_gone
        }

        fn note_tray_forced_poll(&mut self) {
            self.tray_polls += 1;
        }

        fn plan(&mut self, _restarting_updates_only: bool) -> Result<Plan> {
            self.plans_requested += 1;
            Ok(Plan {
                apps: vec![PlannedApp { application_name: "Firefox".to_string(), latest_version: Some("154.0.1".to_string()), ..Default::default() }],
                os_update_available: true,
            })
        }

        fn patch_application(&mut self, application_name: &str) -> Result<()> {
            self.patched.push(application_name.to_string());
            if self.fail_patches {
                anyhow::bail!("the upgrade script exited non-zero");
            }
            Ok(())
        }

        fn install_os_updates(&mut self) -> Result<crate::os_update::InstallOutcome> {
            self.os_updates_installed += 1;
            if let Some(message) = &self.install_error {
                anyhow::bail!("{message}");
            }
            Ok(crate::os_update::InstallOutcome { reboot_required: self.reboot_required })
        }

        fn restart_host(&mut self, delay_seconds: u64) -> Result<()> {
            self.restarts.push(delay_seconds);
            Ok(())
        }

        fn logged_on_sessions(&mut self) -> Result<Vec<crate::presence::LogonState>> {
            Ok(self.sessions.clone())
        }

        fn check_in(&mut self) -> Result<String> {
            self.check_ins += 1;
            Ok("checked in".to_string())
        }

        fn forced_patch_runs(&mut self) -> Result<Vec<ForcedPatchRun>> {
            self.forced_collections += 1;
            Ok(vec![ForcedPatchRun {
                id: "3f1c1d7e-0000-4000-8000-000000000001".to_string(),
                application_name: "Firefox".to_string(),
                platform: "Windows".to_string(),
            }])
        }
    }

    fn scratch_dir(name: &str) -> PathBuf {
        let dir = std::env::temp_dir().join(format!("kintsugi-queue-test-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn request_kind_round_trips_through_its_file_name() {
        for kind in [RequestKind::Plan, RequestKind::AppPatch, RequestKind::OsUpdate, RequestKind::CheckIn, RequestKind::Restart] {
            let name = format!("1700000000-42-0.{}", kind.extension());
            assert_eq!(RequestKind::from_file_name(&name), Some(kind));
        }
    }

    /// The tray's prompt polls are answered by their own thread: the main loop leaves them alone, so a long check-in
    /// or patch cannot make the tray wait.
    #[test]
    fn restart_prompts_are_answered_by_their_own_function_and_left_alone_by_the_main_loop() {
        let dir = scratch_dir("prompts");
        let prompt = write_request(&dir, RequestKind::RestartPrompt, "poll").unwrap();
        let plan = write_request(&dir, RequestKind::Plan, "").unwrap();
        let mut handler = RecordingHandler::default();

        process_queue(&dir, &mut handler, &mut RestartAuthorisation::default());

        assert_eq!(handler.plans_requested, 1);
        assert!(prompt.exists(), "the main loop did not touch the prompt request");
        assert!(!plan.exists());

        let browser = write_request(&dir, RequestKind::BrowserPrompt, "poll").unwrap();
        process_queue(&dir, &mut handler, &mut RestartAuthorisation::default());
        assert!(browser.exists(), "nor the browser prompt");
        process_browser_prompts(&dir, &|body| Ok(format!("browser {body}")));
        assert!(!browser.exists());
        assert!(prompt.exists(), "each prompt function answers only its own kind");

        process_restart_prompts(&dir, &|body| Ok(format!("answered {body}")));

        assert!(!prompt.exists());
        let result: RequestResult = serde_json::from_str(&fs::read_to_string(result_path_for(&prompt)).unwrap()).unwrap();
        assert_eq!((result.success, result.output.as_str()), (true, "answered poll"));
        assert_eq!(handler.plans_requested, 1, "and the prompt function did not run the plan");
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn request_origin_reads_the_epoch_and_pid_from_the_name() {
        let path = Path::new(r"C:\queue\1797410740-7636-1085.forced-patch-runs.request");
        assert_eq!(request_origin(path), Some((1797410740, 7636)));
        assert_eq!(request_origin(Path::new("1700000000-42-0.plan.request")), Some((1700000000, 42)));
    }

    #[test]
    fn request_origin_is_none_for_a_malformed_name_or_one_without_a_pid() {
        for name in ["notes.txt", "abc-42-0.plan.request", "1700000000-xyz-0.plan.request", "1700000000-42.plan.request", "1700000000.plan.request", ""] {
            assert_eq!(request_origin(Path::new(name)), None, "{name}");
        }
    }

    #[test]
    fn process_queue_drops_a_forced_patch_runs_request_from_a_dead_requester() {
        let dir = scratch_dir("dead-forced");
        let request = write_request(&dir, RequestKind::ForcedPatchRuns, "").unwrap();
        let mut handler = RecordingHandler { requester_gone: true, ..Default::default() };

        process_queue(&dir, &mut handler, &mut RestartAuthorisation::default());

        assert_eq!(handler.forced_collections, 0, "nothing was collected for a tray that has gone");
        assert_eq!(handler.tray_polls, 0, "and a dead tray's request does not count as the tray polling");
        assert!(!request.exists());
        assert!(!result_path_for(&request).exists(), "no result is written");
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn process_queue_drops_an_app_patch_request_from_a_dead_requester() {
        let dir = scratch_dir("dead-app-patch");
        let request = write_request(&dir, RequestKind::AppPatch, "Firefox").unwrap();
        let mut handler = RecordingHandler { requester_gone: true, ..Default::default() };

        process_queue(&dir, &mut handler, &mut RestartAuthorisation::default());

        assert!(handler.patched.is_empty());
        assert!(!request.exists());
        assert!(!result_path_for(&request).exists());
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn process_queue_still_answers_requests_from_a_live_requester() {
        let dir = scratch_dir("live-requester");
        let forced = write_request(&dir, RequestKind::ForcedPatchRuns, "").unwrap();
        let patch = write_request(&dir, RequestKind::AppPatch, "Firefox").unwrap();
        let mut handler = RecordingHandler::default();

        process_queue(&dir, &mut handler, &mut RestartAuthorisation::default());

        assert_eq!((handler.forced_collections, handler.tray_polls), (1, 1));
        assert_eq!(handler.patched, vec!["Firefox".to_string()]);
        assert!(result_path_for(&forced).exists() && result_path_for(&patch).exists());
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn process_queue_processes_a_request_whose_name_has_no_pid() {
        let dir = scratch_dir("no-pid");
        let request = dir.join("1700000000.plan.request");
        fs::write(&request, "").unwrap();
        let mut handler = RecordingHandler { requester_gone: true, ..Default::default() };

        process_queue(&dir, &mut handler, &mut RestartAuthorisation::default());

        assert_eq!(handler.plans_requested, 1, "a name that doesn't parse is processed as before");
        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn request_kind_ignores_a_result_file_and_anything_unrelated() {
        // process_queue must never treat its own result files as new work, or answering a request
        // would immediately queue another one.
        assert_eq!(RequestKind::from_file_name("1700000000-42-0.plan.request.result.json"), None);
        assert_eq!(RequestKind::from_file_name("notes.txt"), None);
    }

    #[test]
    fn process_queue_answers_a_plan_request_with_the_handlers_plan() {
        let dir = scratch_dir("plan");
        let request = write_request(&dir, RequestKind::Plan, "").unwrap();
        let mut handler = RecordingHandler::default();

        process_queue(&dir, &mut handler, &mut RestartAuthorisation::default());

        let result: RequestResult = serde_json::from_str(&fs::read_to_string(result_path_for(&request)).unwrap()).unwrap();
        assert!(result.success);
        let plan = result.data.expect("a plan request must answer with a plan");
        assert_eq!(plan.apps.len(), 1);
        assert!(plan.os_update_available);
        assert_eq!(plan.total(), 2);
    }

    /// The two properties a forced run rests on, and the only place either is enforced: it patches
    /// what was named and nothing else, and it never installs an OS update. `execute` and
    /// `run_patches` both read `os_update_available` off the plan, so clearing it here is what
    /// stops a forced run rebooting a machine over one application. Pinned in all three agents.
    #[test]
    fn narrowing_keeps_only_the_named_applications_and_drops_the_os_update() {
        let plan = Plan {
            apps: vec![
                PlannedApp { application_name: "Firefox".to_string(), latest_version: Some("2.0".to_string()), ..Default::default() },
                PlannedApp { application_name: "GIMP".to_string(), latest_version: Some("3.0".to_string()), ..Default::default() },
            ],
            os_update_available: true,
        };

        let narrowed = plan.narrowed_to(&["gimp".to_string()]);

        assert_eq!(narrowed.app_names(), vec!["GIMP".to_string()], "matched case-insensitively");
        assert!(!narrowed.os_update_available, "a forced run patches one application, never the OS");
        assert_eq!(narrowed.total(), 1);
    }

    #[test]
    fn narrowing_to_something_this_host_cannot_patch_leaves_nothing_to_do() {
        let plan = Plan {
            apps: vec![PlannedApp { application_name: "Firefox".to_string(), latest_version: None, ..Default::default() }],
            os_update_available: true,
        };

        assert!(plan.narrowed_to(&["LibreOffice".to_string()]).is_empty());
    }

    #[test]
    fn process_queue_answers_a_forced_patch_runs_request_with_what_the_handler_collected() {
        let dir = scratch_dir("forced");
        let request = write_request(&dir, RequestKind::ForcedPatchRuns, "").unwrap();
        let mut handler = RecordingHandler::default();

        process_queue(&dir, &mut handler, &mut RestartAuthorisation::default());

        let result: RequestResult = serde_json::from_str(&fs::read_to_string(result_path_for(&request)).unwrap()).unwrap();
        assert!(result.success);
        assert_eq!(handler.forced_collections, 1);
        assert_eq!(result.forced.len(), 1);
        assert_eq!(result.forced[0].application_name, "Firefox");
        // The two payload fields are separate for a reason — see `RequestResult`. A forced-run
        // answer must not arrive looking like a plan.
        assert!(result.data.is_none(), "a forced-run answer carries no plan");
    }

    #[test]
    fn process_queue_passes_the_application_name_through_for_an_app_patch() {
        let dir = scratch_dir("patch");
        write_request(&dir, RequestKind::AppPatch, "Mozilla Firefox").unwrap();
        let mut handler = RecordingHandler::default();

        process_queue(&dir, &mut handler, &mut RestartAuthorisation::default());

        assert_eq!(handler.patched, vec!["Mozilla Firefox".to_string()]);
    }

    #[test]
    fn process_queue_reports_a_failed_patch_rather_than_swallowing_it() {
        let dir = scratch_dir("patch-fail");
        let request = write_request(&dir, RequestKind::AppPatch, "Firefox").unwrap();
        let mut handler = RecordingHandler { fail_patches: true, ..Default::default() };

        process_queue(&dir, &mut handler, &mut RestartAuthorisation::default());

        let result: RequestResult = serde_json::from_str(&fs::read_to_string(result_path_for(&request)).unwrap()).unwrap();
        assert!(!result.success);
        assert!(result.output.contains("exited non-zero"));
    }

    #[test]
    fn process_queue_rejects_an_app_patch_with_no_application_name() {
        let dir = scratch_dir("patch-empty");
        let request = write_request(&dir, RequestKind::AppPatch, "  ").unwrap();
        let mut handler = RecordingHandler::default();

        process_queue(&dir, &mut handler, &mut RestartAuthorisation::default());

        let result: RequestResult = serde_json::from_str(&fs::read_to_string(result_path_for(&request)).unwrap()).unwrap();
        assert!(!result.success);
        assert!(handler.patched.is_empty());
    }

    #[test]
    fn process_queue_answers_a_check_in_request_with_the_handlers_message() {
        let dir = scratch_dir("check-in");
        let request = write_request(&dir, RequestKind::CheckIn, "").unwrap();
        let mut handler = RecordingHandler::default();

        process_queue(&dir, &mut handler, &mut RestartAuthorisation::default());

        assert_eq!(handler.check_ins, 1);
        let result: RequestResult = serde_json::from_str(&fs::read_to_string(result_path_for(&request)).unwrap()).unwrap();
        assert!(result.success);
        assert_eq!(result.output, "checked in");
        assert!(result.data.is_none());
    }

    /// The tray's real sequence: an OS update the service installs says it needs a restart, then the
    /// tray asks for one. Everybody at their desk gets the full five minutes, whatever the body says.
    #[test]
    fn a_restart_after_the_services_own_install_gets_the_full_notice_whatever_the_request_says() {
        use crate::presence::LogonState;
        let dir = scratch_dir("restart");
        let mut handler = RecordingHandler { reboot_required: true, sessions: vec![LogonState::AtTheDesk], ..Default::default() };
        let mut authorisation = RestartAuthorisation::default();

        write_request(&dir, RequestKind::OsUpdate, "").unwrap();
        process_queue(&dir, &mut handler, &mut authorisation);
        let request = write_request(&dir, RequestKind::Restart, "0").unwrap();
        process_queue(&dir, &mut handler, &mut authorisation);

        assert_eq!(handler.restarts, vec![RESTART_DELAY_ATTENDED], "a requested 0 is not honoured");
        let result: RequestResult = serde_json::from_str(&fs::read_to_string(result_path_for(&request)).unwrap()).unwrap();
        assert!(result.success);
        assert!(!restart_deferred(&result));
    }

    /// One update in the batch failed and another installed and wants a restart: the install is still reported as failed,
    /// and the restart that follows is still allowed.
    #[test]
    fn a_failed_install_that_also_needs_a_restart_is_a_failure_and_still_allows_the_restart() {
        use crate::presence::LogonState;
        let dir = scratch_dir("restart-after-failure");
        let message = "the Windows Update install exited with exit code: 1: install result code 4, 0x80070005: B\r\na reboot is required to finish\r\nfailed 1 of 2 update(s)";
        let mut handler = RecordingHandler { install_error: Some(message.to_string()), sessions: vec![LogonState::AtTheDesk], ..Default::default() };
        let mut authorisation = RestartAuthorisation::default();

        let install = write_request(&dir, RequestKind::OsUpdate, "").unwrap();
        process_queue(&dir, &mut handler, &mut authorisation);
        let result: RequestResult = serde_json::from_str(&fs::read_to_string(result_path_for(&install)).unwrap()).unwrap();
        assert!(!result.success, "the failure is still a failure");
        assert!(reboot_required(&result), "and the tray still hears that a restart is needed");

        write_request(&dir, RequestKind::Restart, "").unwrap();
        process_queue(&dir, &mut handler, &mut authorisation);
        assert_eq!(handler.restarts, vec![RESTART_DELAY_ATTENDED]);
    }

    /// Finding: the queue is writable by every local user, so a planted request must not restart
    /// anything — instantly or otherwise — unless the service has just installed an update that
    /// needs it.
    #[test]
    fn a_planted_restart_request_restarts_nothing() {
        use crate::presence::LogonState;
        let dir = scratch_dir("restart-planted");
        let too_long = (MAX_RESTART_DELAY_SECONDS + 1).to_string();
        for body in ["0", "", "not a number", "300", too_long.as_str()] {
            write_request(&dir, RequestKind::Restart, body).unwrap();
        }
        let mut handler = RecordingHandler { sessions: vec![LogonState::AtTheDesk], ..Default::default() };

        process_queue(&dir, &mut handler, &mut RestartAuthorisation::default());

        assert!(handler.restarts.is_empty(), "a forged request must not restart the host");
    }

    #[test]
    fn an_install_that_needed_no_restart_authorises_none() {
        use crate::presence::LogonState;
        let dir = scratch_dir("restart-not-needed");
        let mut handler = RecordingHandler { reboot_required: false, sessions: vec![LogonState::AtTheDesk], ..Default::default() };
        let mut authorisation = RestartAuthorisation::default();

        write_request(&dir, RequestKind::OsUpdate, "").unwrap();
        process_queue(&dir, &mut handler, &mut authorisation);
        write_request(&dir, RequestKind::Restart, "300").unwrap();
        process_queue(&dir, &mut handler, &mut authorisation);

        assert!(handler.restarts.is_empty());
    }

    #[test]
    fn one_install_buys_at_most_one_restart() {
        use crate::presence::LogonState;
        let dir = scratch_dir("restart-once");
        let mut handler = RecordingHandler { reboot_required: true, sessions: vec![LogonState::AtTheDesk], ..Default::default() };
        let mut authorisation = RestartAuthorisation::default();

        write_request(&dir, RequestKind::OsUpdate, "").unwrap();
        process_queue(&dir, &mut handler, &mut authorisation);
        write_request(&dir, RequestKind::Restart, "300").unwrap();
        process_queue(&dir, &mut handler, &mut authorisation);
        write_request(&dir, RequestKind::Restart, "300").unwrap();
        process_queue(&dir, &mut handler, &mut authorisation);

        assert_eq!(handler.restarts.len(), 1);
    }

    #[test]
    fn an_authorisation_expires() {
        let mut authorisation = RestartAuthorisation::default();
        let granted = Instant::now();
        authorisation.grant(granted);

        assert!(!authorisation.take(granted + RESTART_AUTHORISATION_WINDOW + Duration::from_secs(1)));
    }

    /// Findings: a locked screen is somebody with possibly unsaved work, and on a shared machine any
    /// other logged-on user counts — not only the session of the tray that asked.
    #[test]
    fn anybody_logged_on_but_away_defers_the_restart() {
        use crate::presence::LogonState::{AtTheDesk, Away};
        for sessions in [vec![Away], vec![AtTheDesk, Away], vec![Away, AtTheDesk]] {
            assert!(
                matches!(restart_decision(true, &Ok(sessions.clone())), RestartDecision::Defer(_)),
                "{sessions:?} must not be restarted"
            );
        }
    }

    #[test]
    fn not_knowing_who_is_logged_on_defers_the_restart() {
        assert!(matches!(restart_decision(true, &Err(anyhow::anyhow!("WTS failed"))), RestartDecision::Defer(_)));
    }

    #[test]
    fn a_deferred_restart_is_reported_as_deferred_and_restarts_nothing() {
        use crate::presence::LogonState;
        let dir = scratch_dir("restart-deferred");
        let mut handler = RecordingHandler { reboot_required: true, sessions: vec![LogonState::Away], ..Default::default() };
        let mut authorisation = RestartAuthorisation::default();

        write_request(&dir, RequestKind::OsUpdate, "").unwrap();
        process_queue(&dir, &mut handler, &mut authorisation);
        let request = write_request(&dir, RequestKind::Restart, "300").unwrap();
        process_queue(&dir, &mut handler, &mut authorisation);

        assert!(handler.restarts.is_empty());
        let result: RequestResult = serde_json::from_str(&fs::read_to_string(result_path_for(&request)).unwrap()).unwrap();
        assert!(restart_deferred(&result));
    }

    /// IP-1180: the person who clicked Restart now, alone at the PC, gets Windows' one minute; anybody else keeps
    /// `restart_decision`'s rule.
    #[test]
    fn restart_now_gives_the_one_person_at_the_desk_one_minute_and_keeps_every_other_rule() {
        use crate::presence::LogonState::{AtTheDesk, Away};
        assert_eq!(MIN_RESTART_DELAY_SECONDS, 60);
        assert_eq!(restart_now_decision(&Ok(vec![AtTheDesk])), RestartDecision::RestartIn(60), "one session at the desk");
        assert_eq!(
            restart_now_decision(&Ok(vec![AtTheDesk, AtTheDesk])),
            RestartDecision::RestartIn(RESTART_DELAY_ATTENDED),
            "a second person at the desk did not ask for it"
        );
        assert!(matches!(restart_now_decision(&Ok(vec![Away])), RestartDecision::Defer(_)), "one session away defers");
        assert!(matches!(restart_now_decision(&Ok(vec![AtTheDesk, Away])), RestartDecision::Defer(_)));
        assert!(
            matches!(restart_now_decision(&Err(anyhow::anyhow!("WTS failed"))), RestartDecision::Defer(_)),
            "unreadable sessions defer"
        );
        assert_eq!(restart_now_decision(&Ok(vec![])), RestartDecision::RestartIn(60), "nobody signed in");
        assert_eq!(
            restart_decision(true, &Ok(vec![AtTheDesk])),
            RestartDecision::RestartIn(RESTART_DELAY_ATTENDED),
            "the admin's Patch now restart keeps its five minutes"
        );
    }

    #[test]
    fn every_delay_the_service_can_choose_is_within_bounds_and_never_instant() {
        use crate::presence::LogonState::AtTheDesk;
        for sessions in [vec![], vec![AtTheDesk], vec![AtTheDesk, AtTheDesk]] {
            match restart_decision(true, &Ok(sessions)) {
                RestartDecision::RestartIn(seconds) => assert!(restart_delay_in_bounds(seconds), "{seconds}"),
                RestartDecision::Defer(reason) => panic!("unexpected deferral: {reason}"),
            }
        }
        assert!(!restart_delay_in_bounds(0));
        assert!(!restart_delay_in_bounds(MIN_RESTART_DELAY_SECONDS - 1));
        assert!(!restart_delay_in_bounds(MAX_RESTART_DELAY_SECONDS + 1));
    }

    #[test]
    fn an_os_update_that_needs_a_restart_says_so_and_one_that_does_not_stays_quiet() {
        for (needs, expected) in [(true, true), (false, false)] {
            let dir = scratch_dir(&format!("os-reboot-{needs}"));
            let request = write_request(&dir, RequestKind::OsUpdate, "").unwrap();
            let mut handler = RecordingHandler { reboot_required: needs, ..Default::default() };

            process_queue(&dir, &mut handler, &mut RestartAuthorisation::default());

            let result: RequestResult = serde_json::from_str(&fs::read_to_string(result_path_for(&request)).unwrap()).unwrap();
            assert!(result.success);
            assert_eq!(reboot_required(&result), expected);
        }
    }

    #[test]
    fn process_queue_removes_every_request_it_handled() {
        // A request left behind would be re-run on the service's next pass — for an app patch, that
        // means installing the same upgrade over and over.
        let dir = scratch_dir("cleanup");
        write_request(&dir, RequestKind::OsUpdate, "").unwrap();
        let mut handler = RecordingHandler::default();

        process_queue(&dir, &mut handler, &mut RestartAuthorisation::default());
        process_queue(&dir, &mut handler, &mut RestartAuthorisation::default());

        assert_eq!(handler.os_updates_installed, 1);
    }

    #[test]
    fn process_queue_handles_requests_oldest_first() {
        let dir = scratch_dir("ordering");
        // Written by hand rather than via write_request so the timestamps are controlled.
        fs::write(dir.join("1700000002-1-0.app-patch.request"), "Third").unwrap();
        fs::write(dir.join("1700000000-1-0.app-patch.request"), "First").unwrap();
        fs::write(dir.join("1700000001-1-0.app-patch.request"), "Second").unwrap();
        let mut handler = RecordingHandler::default();

        process_queue(&dir, &mut handler, &mut RestartAuthorisation::default());

        assert_eq!(handler.patched, vec!["First".to_string(), "Second".to_string(), "Third".to_string()]);
    }

    #[test]
    fn discard_stale_clears_requests_and_results_but_leaves_anything_else() {
        let dir = scratch_dir("discard");
        write_request(&dir, RequestKind::OsUpdate, "").unwrap();
        fs::write(dir.join("1700000000-1-0.plan.request.result.json"), "{}").unwrap();
        fs::write(dir.join("README.txt"), "not ours").unwrap();

        discard_stale(&dir);

        let remaining: Vec<String> = fs::read_dir(&dir)
            .unwrap()
            .filter_map(|e| e.ok())
            .map(|e| e.file_name().to_string_lossy().to_string())
            .collect();
        assert_eq!(remaining, vec!["README.txt".to_string()]);
    }

    #[test]
    fn submit_times_out_and_removes_its_request_when_no_service_is_running() {
        // The failure mode this guards: the service is stopped, so nothing ever answers. The tray
        // process has to give up *and* clean up, or the request would be executed unannounced
        // whenever the service next starts.
        let dir = scratch_dir("timeout");

        let result = submit(&dir, RequestKind::Plan, "", Duration::from_secs(0));

        assert!(result.is_err());
        assert_eq!(fs::read_dir(&dir).unwrap().count(), 0);
    }

    #[test]
    fn two_requests_made_in_the_same_second_do_not_collide() {
        // A patch cycle submits one request per application back to back; colliding names would
        // make one application read another's result.
        let dir = scratch_dir("collision");

        let first = write_request(&dir, RequestKind::AppPatch, "A").unwrap();
        let second = write_request(&dir, RequestKind::AppPatch, "B").unwrap();

        assert_ne!(first, second);
        assert_eq!(fs::read_dir(&dir).unwrap().count(), 2);
    }

    /// A plan crosses the queue between two processes that are different versions for the minutes a
    /// self-update takes, so an item from before software titles must still parse — as an upgrade.
    #[test]
    fn a_planned_app_from_before_software_titles_parses_as_an_upgrade() {
        let app: PlannedApp = serde_json::from_str(r#"{"application_name":"Firefox","latest_version":"2.0"}"#).unwrap();

        assert_eq!(app.action, None);
        let plan = Plan { apps: vec![app], os_update_available: false };
        assert_eq!(plan.without_actions().app_names(), vec!["Firefox".to_string()]);
    }
}
