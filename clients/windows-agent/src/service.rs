use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};

use crate::baseline;
use crate::config::{self, Config};
use crate::forced_patch_run::{self, ForcedPatchRun};
use crate::health;
use crate::identity::{self, AgentIdentity};
use crate::log_collection;
use crate::logging;
use crate::msix_inventory;
use crate::os_update;
use crate::policy;
use crate::queue::{self, Plan, PlannedApp, RequestHandler};
use crate::restart_watch;
use crate::running_apps;
use crate::self_removal;
use crate::self_update;
use crate::system_info::{self, InstalledApp};
use crate::priority_updates;
use crate::security_agents;
use crate::security_install;
use crate::update_download;
use crate::update_history;
use crate::update_state;
use crate::upgrade;
use crate::{checkin_schedule, GET_ATTEMPTS, GET_ATTEMPT_TIMEOUT, GET_RETRY_DELAY, MAX_ATTEMPTS, INITIAL_BACKOFF};

/// How often the service wakes to look at the queue when no check-in is due.
///
/// The macOS agent's daemon has no loop at all — launchd re-invokes it, and a `WatchPaths` entry on
/// the queue directory wakes it on demand. A Windows service is resident instead, so it owns both:
/// this is the queue's polling interval, kept short because a user is sitting in front of a progress
/// window waiting for the request to be answered.
const QUEUE_POLL_INTERVAL: Duration = Duration::from_secs(2);

/// What the service tells the SCM to expect between a stop request and `Stopped` — see the control
/// handler in `main`. `run_loop` notices the request within `QUEUE_POLL_INTERVAL` when idle, but a
/// stop that lands mid-check-in waits for the check-in (two POSTs with retries, a Windows Update
/// search, a package download), and one that lands mid-queue-request waits for that request, which
/// may be a Windows update install. Nothing that stops this service enforces the hint — the SCM only
/// does so at system shutdown, under its own `WaitToKillServiceTimeout` — so it is an honest
/// estimate for tools that display it, not a deadline.
pub const STOP_WAIT_HINT: Duration = Duration::from_secs(5 * 60);

/// How long a cached patching policy is trusted before the service bothers re-fetching it — the
/// policy changes rarely, so there's no need to hit the server on every check-in.
const POLICY_REFRESH_INTERVAL: u64 = 60 * 60;

/// How often the service asks for an administrator's "Patch now" itself, which it does only while
/// nobody is logged on (`Agent::run_forced_patch_runs_unattended`). The tray's own
/// `main::AGENT_POLL_INTERVAL`, so an empty desk starts as soon as an occupied one would.
const UNATTENDED_FORCED_POLL_INTERVAL: u64 = 60;

/// How long `run_loop` waits before retrying a check-in that failed, per consecutive failure. Once
/// these are spent it falls back to this host's hourly minute.
///
/// A check-in already retries internally (`MAX_ATTEMPTS` with `INITIAL_BACKOFF`), so this is
/// retrying a retry, and the intervals are sized accordingly: long enough that a host with a real
/// problem is not hammering a dead endpoint, short enough that a transient one recovers in minutes
/// rather than within the hour. The hour is the part that hurt. A policy refresh is the last step of
/// a check-in, so *any* earlier failure leaves the per-user tray process with no policy — and it
/// cannot fetch one itself (see `main::wait_for_policy`). A single bad network moment therefore used
/// to cost a full hour of a tray agent that looked uninstalled. That happened on a host dropping
/// about 40% of its connections: five internal attempts spread over two minutes all landed badly,
/// and nothing tried again until the next hour.
///
/// Bounded rather than open-ended deliberately. A host that cannot reach the server at all should
/// settle into the hourly rhythm and leave a log that can be read, not one line every few minutes
/// forever.
const CHECK_IN_RETRY_BACKOFF: [u64; 3] = [2 * 60, 5 * 60, 15 * 60];

/// How long to wait before the next check-in attempt given how many have failed in a row, or `None`
/// to fall back to this host's hourly minute. Its own function so the `wrapping_sub` is testable:
/// zero consecutive failures means the last one succeeded, and `0usize - 1` has to land outside the
/// array rather than at its end.
fn retry_delay(consecutive_failures: usize) -> Option<u64> {
    CHECK_IN_RETRY_BACKOFF.get(consecutive_failures.wrapping_sub(1)).copied()
}

/// A registration can succeed even when an inventory source fails, or before
/// a user's profile is loaded. Allow one follow-up application scan per check-in.
/// It never runs the policies, installations or downloads in the hourly pass.
#[derive(Default)]
struct InventoryRecovery {
    registered: u64,
    build: Option<String>,
    retry_at: Option<u64>,
    waiting_for_user: bool,
}

impl InventoryRecovery {
    fn registered(now: u64, build: Option<String>) -> Self {
        Self { registered: now, build, ..Self::default() }
    }

    fn reported(&mut self, now: u64, complete: bool, waiting_for_user: bool) {
        self.retry_at = (!complete).then_some(now.saturating_add(5 * 60));
        self.waiting_for_user = waiting_for_user;
    }

    fn due(&mut self, now: u64, next_check_in: u64, logged_on: impl FnOnce() -> bool, build: impl FnOnce() -> Option<String>) -> bool {
        if self.build.is_none() || now < self.registered || now - self.registered >= 60 * 60 ||
            next_check_in <= now.saturating_add(5 * 60) {
            return false;
        }
        if !self.retry_at.is_some_and(|at| now >= at) && !(self.waiting_for_user && logged_on()) {
            return false;
        }
        // A different or unreadable build requires a fresh registration first.
        // Consume the attempt before I/O, even if the retry subsequently fails.
        self.build.take() == build()
    }
}

/// Whether the service collects forced patch runs itself: only when nobody at all is logged on.
/// Anybody logged on, locked or disconnected included, has a tray polling for them, and the tray owns
/// the five-minute warning. Sessions that cannot be read count as somebody, as they do for a restart.
fn nobody_logged_on(sessions: &Result<Vec<crate::presence::LogonState>>) -> bool {
    matches!(sessions, Ok(sessions) if sessions.is_empty())
}

/// How long the tray must have gone without asking for a forced run before the service, with everybody signed in away,
/// stops waiting for it: three missed polls (`UNATTENDED_FORCED_POLL_INTERVAL`, the tray's `AGENT_POLL_INTERVAL`). A tray
/// polling normally is never this quiet, and a PC asleep with its tray suspended is. Wall-clock seconds (`now_epoch`),
/// never `Instant`, because time asleep has to count.
const TRAY_SILENT_SECS: u64 = 180;

/// Why the service may collect a forced run itself (`service_may_claim`), which decides what its log line says.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum ClaimCase {
    /// Nobody is logged on, so there is no tray to ask.
    NobodyLoggedOn,
    /// Everybody signed in is away and the tray has been silent for this many seconds.
    EveryoneAway { tray_silent_secs: u64 },
}

/// The gate on the service's own forced-run claim (IP-1244). `Some` when nobody is logged on, as before, or when every
/// session is `Away` and the tray has not polled for `TRAY_SILENT_SECS`: a PC whose user locked it and let it sleep, whose
/// tray (a desktop app) sleeps too, while the service still wakes briefly. Not while anybody is `AtTheDesk` (the tray owns
/// the five-minute warning and would run it twice), not while the tray is polling (the same), and not when the sessions
/// could not be read, which counts as somebody, as for a restart. `None` otherwise: someone `AtTheDesk` with no tray
/// running stays uncovered, because that run would need a warning.
fn service_may_claim(sessions: &Result<Vec<crate::presence::LogonState>>, now: u64, last_tray_poll: u64) -> Option<ClaimCase> {
    use crate::presence::LogonState;
    let sessions = sessions.as_ref().ok()?;
    if sessions.is_empty() {
        return Some(ClaimCase::NobodyLoggedOn);
    }
    let silent = now.saturating_sub(last_tray_poll);
    (sessions.iter().all(|state| *state == LogonState::Away) && silent >= TRAY_SILENT_SECS).then_some(ClaimCase::EveryoneAway { tray_silent_secs: silent })
}

/// What an unattended forced run does with the names it collected: the tray's `run_forced` narrowing.
#[derive(Debug, Default, PartialEq, Eq)]
struct UnattendedRun {
    /// A run named `Windows` (`os_update::OS_FAILURE_APPLICATION_NAME`) installs the Windows update.
    os_update: bool,
    /// Named runs on the work list, spelled as the work list spells them, each once.
    apps: Vec<String>,
    /// Named runs with nothing to do here: current already, or no signed script.
    nothing_to_do: Vec<String>,
}

fn unattended_run(requested: &[ForcedPatchRun], patchable: &[String]) -> UnattendedRun {
    let mut run = UnattendedRun::default();
    for name in requested.iter().map(|forced| &forced.application_name) {
        if name.eq_ignore_ascii_case(os_update::OS_FAILURE_APPLICATION_NAME) {
            run.os_update = true;
        } else if let Some(app) = patchable.iter().find(|app| app.eq_ignore_ascii_case(name)) {
            if !run.apps.contains(app) {
                run.apps.push(app.clone());
            }
        } else {
            run.nothing_to_do.push(name.clone());
        }
    }
    run
}

/// Whether the forced runs collected include Patch now for the host, the run named `Windows`
/// (`os_update::OS_FAILURE_APPLICATION_NAME`): the one that also lifts the feature upgrade's retry pause. An
/// application's forced run does not: it names one title, and a Windows upgrade is not what was asked for.
fn feature_update_requested(runs: &[ForcedPatchRun]) -> bool {
    runs.iter().any(|run| run.application_name.eq_ignore_ascii_case(os_update::OS_FAILURE_APPLICATION_NAME))
}

/// Writes the last known tray state to `config::tray_status_path` for NinjaOne's daily script, which
/// keeps the `kintsugiAgent` field true (see `install.ps1`) and cannot ask the server. `None` writes
/// nothing, so the file keeps the last answer, as the server does. Best-effort: a failure is logged.
/// How long the unattended Windows install waits after one that failed — see
/// `Agent::install_os_update_while_nobody_logged_on`.
const UNATTENDED_OS_RETRY_SECS: u64 = 24 * 60 * 60;

/// What the unattended Windows install keeps between hours: only when it last failed.
#[derive(Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
struct UnattendedOsState {
    #[serde(default)]
    last_failed: Option<u64>,
}

impl UnattendedOsState {
    /// Missing or unreadable is "never failed": the worst that does is one more attempt.
    fn load(path: &std::path::Path) -> Self {
        std::fs::read_to_string(path).ok().and_then(|text| serde_json::from_str(&text).ok()).unwrap_or_default()
    }

    fn save(&self, path: &std::path::Path) {
        if let Err(err) = serde_json::to_string(self).map_err(anyhow::Error::from).and_then(|text| std::fs::write(path, text).map_err(Into::into)) {
            logging::warn(&format!("could not save when the unattended Windows update last failed: {err:#}"));
        }
    }
}

/// Everything [`unattended_os`] decides on, read by the caller.
#[derive(Debug, Clone)]
struct UnattendedOsInputs {
    waiting: bool,
    nobody_logged_on: bool,
    in_maintenance: bool,
    is_server: bool,
    self_update_waiting: bool,
    has_identity: bool,
    /// A feature upgrade is installing (`feature_update`); `os_update::install` would refuse, and that is no failure.
    feature_upgrade_running: bool,
    last_failed: Option<u64>,
    now: u64,
}

#[derive(Debug, PartialEq, Eq)]
enum UnattendedOs {
    Install,
    /// Left alone for this reason, which is logged.
    Skip(&'static str),
    /// The ordinary case (nothing waiting, or somebody logged on, whose tray has it): nothing to log every hour.
    Quiet,
}

/// The unattended install's whole rule, pure so it is pinned by tests.
fn unattended_os(inputs: &UnattendedOsInputs) -> UnattendedOs {
    if !inputs.waiting || !inputs.nobody_logged_on {
        return UnattendedOs::Quiet;
    }
    if inputs.in_maintenance {
        return UnattendedOs::Skip("this host is in maintenance mode");
    }
    if inputs.is_server {
        return UnattendedOs::Skip("this is a Windows Server, whose restarts are its owner's to schedule");
    }
    if inputs.self_update_waiting {
        return UnattendedOs::Skip("a self-update is waiting for this service to restart");
    }
    if inputs.feature_upgrade_running {
        return UnattendedOs::Skip("a Windows feature upgrade is installing");
    }
    if !inputs.has_identity {
        return UnattendedOs::Skip("this agent has no identity, so the result could not be reported");
    }
    if inputs.last_failed.is_some_and(|failed| inputs.now < failed.saturating_add(UNATTENDED_OS_RETRY_SECS)) {
        return UnattendedOs::Skip("it failed less than a day ago, and the failure is on Failed Updates");
    }
    UnattendedOs::Install
}

/// Whether the check-in's silent pass runs, and if not, what to log.
#[derive(Debug, PartialEq, Eq)]
enum SilentPassHold {
    Run,
    /// No identity yet: nothing could be reported, and there is nothing worth logging every hour.
    Quiet,
    Skip(&'static str),
}

/// The silent pass's preconditions, pure so they are pinned by tests (`Agent::patch_shut_applications_silently`).
///
/// **On Windows Server the pass does nothing at all** (IP-1128): not the applications nobody has open, and not the
/// Windows updates that never restart either. It is the one thing this service patched on a server by itself every hour,
/// and a server's patching is its administrators' to start. Its forced runs are untouched (`run_forced_patch_runs_unattended`).
/// `self_update_waiting` is a closure because it touches the disk, and only matters once the others have passed.
fn silent_pass_hold(has_identity: bool, is_server: bool, self_update_waiting: impl FnOnce() -> bool) -> SilentPassHold {
    if !has_identity {
        return SilentPassHold::Quiet;
    }
    if is_server {
        return SilentPassHold::Skip("this is Windows Server, patched only from the admin console");
    }
    // A self-update has just handed off to `--restart-service`, which is waiting for this
    // service to stop; patching now would hold that restart up for the length of the pass.
    if self_update_waiting() {
        return SilentPassHold::Skip("a self-update is waiting for this service to restart");
    }
    SilentPassHold::Run
}

/// What holds a server patch run back (`Agent::run_server_patch`), read by the caller.
#[derive(Debug, Clone, Default)]
struct ServerRunInputs {
    has_identity: bool,
    /// The server already answers `patchNow` false in maintenance mode; this is the agent keeping the same hold if an
    /// answer ever disagreed.
    in_maintenance: bool,
    self_update_waiting: bool,
    /// Windows is shutting down or restarting (`upgrade::shutting_down`).
    shutting_down: bool,
    /// A restart this service ordered is counting down (`os_update::restart_under_way`).
    restart_under_way: bool,
    /// A standalone update package from an earlier repair is still installing (`update_repair::package_install_running`).
    wusa_running: bool,
}

/// The server run's guards, the same ones the service's other unattended installs keep. Pure, so they are pinned by tests.
fn server_run_hold(inputs: &ServerRunInputs) -> Option<&'static str> {
    if !inputs.has_identity {
        return Some("this agent has no identity, so nothing could be fetched or reported");
    }
    if inputs.in_maintenance {
        return Some("this host is in maintenance mode");
    }
    if inputs.self_update_waiting {
        return Some("a self-update is waiting for this service to restart");
    }
    if inputs.shutting_down || inputs.restart_under_way {
        return Some("Windows is restarting");
    }
    if inputs.wusa_running {
        return Some("a standalone update package (wusa) from an earlier repair is still installing");
    }
    None
}

/// The patching policy's Windows feature release (`windowsTargetRelease`), from the cached policy. See `feature_update`.
fn cached_target_release() -> Option<String> {
    policy::load_cached(&config::policy_cache_path()).and_then(|policy| policy.windows_target_release)
}

fn record_tray_state(tray_running: Option<bool>) {
    let Some(running) = tray_running else {
        return;
    };
    let path = config::tray_status_path();
    if let Err(err) = std::fs::write(&path, tray_status_text(running)) {
        logging::warn(&format!("could not write {}: {err}", path.display()));
    }
}

/// The file's whole content. A NinjaOne script compares it, so these two words are a contract.
fn tray_status_text(running: bool) -> &'static str {
    if running {
        "running"
    } else {
        "missing"
    }
}

#[derive(Debug, Serialize)]
struct RegisterHostRequest {
    hostname: String,
    #[serde(rename = "serialNumber")]
    serial_number: String,
    /// The minute-of-hour (0-59) this host currently checks in on — see `checkin_schedule`. Sent on
    /// every check-in so the server can track load per minute and, in its response, tell this host
    /// to move to a different one if its current minute is carrying more than its share.
    #[serde(rename = "checkInMinute")]
    check_in_minute: u8,
    #[serde(rename = "operatingSystem", skip_serializing_if = "Option::is_none")]
    operating_system: Option<String>,
    #[serde(rename = "ipAddress", skip_serializing_if = "Option::is_none")]
    ip_address: Option<String>,
    #[serde(rename = "operatingSystemUpdateAvailable", skip_serializing_if = "Option::is_none")]
    operating_system_update_available: Option<bool>,
    #[serde(rename = "operatingSystemLatestVersion", skip_serializing_if = "Option::is_none")]
    operating_system_latest_version: Option<String>,
    /// This build's own version, so the Hosts screen can show which agent release each host is
    /// running — mirrors `CreateHostCommand.AgentVersion`. Always sent: the agent always knows it.
    #[serde(rename = "agentVersion")]
    agent_version: &'static str,
    /// The build with its update revision, e.g. `"22631.4317"` — mirrors
    /// `CreateHostCommand.OperatingSystemVersionId`. Sent alongside `operating_system`, which
    /// carries only the bare build, because NVD matches Windows CVEs on the revision: without it
    /// the server refuses to assess this host's operating system rather than reporting every CVE
    /// fixed in any revision of the build. See `system_info::operating_system_build`.
    ///
    /// The `operatingSystemId` half of that pair is deliberately never sent from Windows: it is
    /// os-release's `ID`, which only Linux has, and `operating_system` already identifies the
    /// product unambiguously here.
    #[serde(rename = "operatingSystemVersionId", skip_serializing_if = "Option::is_none")]
    operating_system_version_id: Option<String>,
    /// Who is logged on — mirrors `CreateHostCommand.LoggedInUser`, so the Hosts screen can find
    /// this machine by its user. Omitted when nobody is, which the server reads as "keep the last
    /// one". See `presence::logged_on_users`.
    #[serde(rename = "loggedInUser", skip_serializing_if = "Option::is_none")]
    logged_in_user: Option<String>,
    /// Build, update revision, last scan and Windows Update policy — see `update_state`. Additive:
    /// an older server ignores it, and it is omitted when the read failed.
    #[serde(rename = "windowsUpdateState", skip_serializing_if = "Option::is_none")]
    windows_update_state: Option<update_state::UpdateState>,
    /// Whether the person signed in at the console has a tray running — mirrors
    /// `CreateHostCommand.TrayRunning` (IP-994). Omitted when there is nothing to say (nobody signed
    /// in, a sign-in too new, or the processes could not be read), which the server reads as "keep the
    /// last answer". Windows only: the macOS and Linux agents never send it, and neither does an older
    /// Windows agent, which the server shows as unknown. See `presence::console_tray_running`.
    #[serde(rename = "trayRunning", skip_serializing_if = "Option::is_none")]
    tray_running: Option<bool>,
    /// The Windows Update policy and the last update scan — mirrors `CreateHostCommand.WindowsUpdate`, read-only. Sent on
    /// every check-in: the policy is replaced whole by the server, so a key an administrator removed stops showing. An
    /// older server ignores the unknown field. See `update_diagnostics`.
    #[serde(rename = "windowsUpdate")]
    windows_update: crate::update_diagnostics::WindowsUpdateReport,
    /// Whether this host is waiting for a restart to finish installing updates — mirrors
    /// `CreateHostCommand.RestartRequired` / `RestartBecause`, which the Linux agent already sends. Sent on
    /// every check-in so the server also learns when the host has restarted (an explicit `false`).
    /// Read live from the registry, see `os_update::restart_state`; `None` when the keys cannot be read.
    #[serde(rename = "restartRequired", skip_serializing_if = "Option::is_none")]
    restart_required: Option<bool>,
    #[serde(rename = "restartBecause", skip_serializing_if = "Option::is_none")]
    restart_because: Option<String>,
    /// BitLocker's state on `%SystemDrive%`: `"on"`, `"off"`, `"suspended"` or `"unknown"` — mirrors
    /// `CreateHostCommand.DiskEncryption`. Always sent by this build, unlike `trayRunning`: a check
    /// that could not tell says `"unknown"`. It is `Option` only so the request can be built without
    /// it, the way an older agent's arrives, which the server reads as "keep the last answer". See
    /// `disk_encryption::state`.
    #[serde(rename = "diskEncryption", skip_serializing_if = "Option::is_none")]
    disk_encryption: Option<String>,
    /// What this PC is made of (machine, cellular, external monitors), for the server's asset sync — mirrors
    /// `CreateHostCommand.HardwareInventory` (IP-1135). Sent only when it changed since the last one the server accepted,
    /// or that one is a day old; omitted otherwise and when the read failed, which the server reads as "keep what is
    /// held". See `hardware_inventory`.
    #[serde(rename = "hardwareInventory", skip_serializing_if = "Option::is_none")]
    hardware_inventory: Option<crate::hardware_inventory::HardwareInventory>,
    /// Whether this is Windows Server (`system_info::server_answer`) — mirrors `CreateHostCommand.IsServer`, kept as
    /// `Host.Role` (IP-1128). `true` or `false` when `ProductType` was read; **omitted when it could not be**, as an older
    /// agent's request omits it, which the server reads as "keep the stored role". Sending `false` for a failed read
    /// would turn a known server back into an end-user device. The agent has already acted on it: a server's tray and
    /// silent pass patch nothing by themselves.
    #[serde(rename = "isServer", skip_serializing_if = "Option::is_none")]
    is_server: Option<bool>,
    /// When this server last finished a server patch run, RFC 3339 UTC (`server_patch::load_finished`) — mirrors
    /// `CreateHostCommand.ServerRunFinishedUtc` (IP-1131). It is how the server clears a Do now and shows Last patched.
    /// Omitted when there has been no run (every end-user device), which the server reads as "keep what is stored".
    #[serde(rename = "serverRunFinishedUtc", skip_serializing_if = "Option::is_none")]
    server_run_finished_utc: Option<String>,
    /// When Windows last started, RFC 3339 UTC (`system_info::last_boot_utc`) — mirrors `CreateHostCommand.LastBootUtc`
    /// (IP-1131), which the Servers view shows as uptime, so an administrator can see whether a run's restart happened.
    /// Omitted when it could not be worked out, which keeps the stored value.
    #[serde(rename = "lastBootUtc", skip_serializing_if = "Option::is_none")]
    last_boot_utc: Option<String>,
}

/// Mirrors the backend's `CreateHostResult` — see
/// Kintsugi.Application/Hosts/Commands/CreateHost/CreateHostCommand.cs. Fields this agent has no use
/// for (host, wasCreated) stay omitted, the same way `self_update`'s `AgentPackageInfo` omits ones
/// it doesn't need.
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RegisterHostResponse {
    #[serde(default)]
    suggested_check_in_minute: Option<u8>,
    /// Set once an admin has requested this host be removed (see
    /// Kintsugi.Domain.Entities.Host.RemovalRequested) — tells this check-in to uninstall the agent
    /// completely instead of continuing on to application registration and everything else below
    /// it. See `self_removal::run`.
    #[serde(default)]
    removal_requested: bool,
    /// This host's restart policy, resolved by the server from its department (`CreateHostResult.RestartPolicy`). Absent from a
    /// server that predates it, which leaves the agreed defaults. See `restart_config`.
    #[serde(default)]
    restart_policy: Option<crate::restart_config::ServerRestartPolicy>,
    /// The address the server wants its agents to use (`CreateHostResult.AgentApiBaseUrl`), followed by `api_address::follow`.
    /// Absent from a server that predates it, or that has no `AGENT_API_BASE_URL`, which leaves the address alone.
    #[serde(default)]
    agent_api_base_url: Option<String>,
    #[serde(default)]
    host: Option<CheckInHost>,
    /// For a server only (`CreateHostResult.ServerPatching`, IP-1130): whether it may patch now, decided by the server.
    /// Absent for an end-user device and from an older server, and ignored on an end-user device either way. See
    /// `server_patch`.
    #[serde(default)]
    server_patching: Option<crate::server_patch::ServerPatching>,
    /// This PC's effective location setting (IP-1218, `CreateHostResult.Location`). Absent from a server that predates it,
    /// which leaves the saved setting alone. See `location`.
    #[serde(default)]
    location: Option<crate::location::Setting>,
}

/// The part of `CreateHostResult.Host` (the server's `HostDto`) this agent reads. Absent or unreadable is "not in
/// maintenance", which is what every older server meant: it never held this agent's own Windows Update installs.
#[derive(Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
struct CheckInHost {
    /// An administrator's hold on patching this host (`Host.IsInMaintenance`). The server already gives a host in
    /// maintenance an empty work list and no forced runs; this is how the service's own Windows installs hold too.
    #[serde(default)]
    in_maintenance: bool,
    /// The server's word that this PC's Windows build is no longer serviced (`HostDto.WindowsNoLongerServiced`, from
    /// `WindowsPatchCompliance`'s `UNSUPPORTED_OS`), so the rule is not repeated here. Only then may `feature_repair`
    /// upgrade it from Kintsugi's ISO. Absent (an older server) is false.
    #[serde(default)]
    windows_no_longer_serviced: bool,
}

#[derive(Debug, Serialize)]
struct RegisterApplicationsRequest {
    #[serde(rename = "serialNumber")]
    serial_number: String,
    applications: Vec<InstalledApp>,
    #[serde(rename = "additionalApplicationVersions")]
    additional_versions: Vec<system_info::ObservedVersion>,
    #[serde(rename = "applicationPublishers", skip_serializing_if = "Vec::is_empty")]
    publishers: Vec<system_info::ApplicationPublisher>,
    #[serde(rename = "windowsPackageInventory", skip_serializing_if = "Option::is_none")]
    windows_packages: Option<msix_inventory::WindowsPackageInventory>,
    #[serde(rename = "applicationInventoryComplete")]
    inventory_complete: bool,
    #[serde(rename = "allUserProfilesScanned")]
    all_profiles_scanned: bool,
    #[serde(rename = "recentUserProfileInventory", skip_serializing_if = "Option::is_none")]
    recent_profiles: Option<system_info::RecentUserProfileInventory>,
}

/// What started a check-in — which decides whether it acts on software titles.
///
/// Only the hourly one in `run_loop` does (`upgrade::act_on_assigned`). A "Check In Now" runs the
/// same check-in from inside `process_queue`, so an install there would hold every other queued
/// request — Patch Now, a self-service click — behind it, while the tray waits on the check-in for
/// at most `checkin_schedule::CHECK_IN_TIMEOUT` and an install may take `upgrade::ACTION_TIMEOUT`.
/// `--check-in` from a shell counts as requested too: somebody is watching it. The Linux agent
/// passes the same flag; the macOS daemon tells the two apart by whether it served a request.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CheckInTrigger {
    Timer,
    Requested,
}

/// Everything the service needs to answer a queue request or run a check-in, established once at
/// startup and reused for the life of the process.
pub struct Agent {
    config: Config,
    client: reqwest::blocking::Client,
    identity: Option<AgentIdentity>,
    serial_number: String,
    // Only this service instance can reuse a profile reading. Never persisted or used by upgrade verification.
    profile_cache: system_info::ProfileCache,
    inventory_recovery: InventoryRecovery,
    /// This host's assigned check-in minute and where it is persisted — owned here rather than by
    /// `run_loop` because a check-in can now also be asked for over the queue ("Check In Now"), and
    /// both callers have to apply the server's answer the same way. See `check_in`.
    schedule_path: PathBuf,
    check_in_minute: u8,
    /// Set once a check-in response has asked for removal, so the loop stops rather than carrying on
    /// against files it has just deleted.
    removed: bool,
    /// The updates Windows says never restart, from the last check-in's own search, for the silent pass
    /// that follows it — so the pass does not search Windows Update a second time each hour. Taken by
    /// the pass, and `None` when the search failed.
    no_restart_updates: Option<Vec<(String, String)>>,
    /// Whether the last check-in's own search found a Windows update waiting, for the unattended install after it. Taken
    /// like `no_restart_updates`, and `None` when the search failed.
    os_update_waiting: Option<bool>,
    /// Whether the server says this host is in maintenance, from the last check-in that reached it. False until one does.
    in_maintenance: bool,
    /// The feature upgrades the last check-in's search found offered, for `feature_update::tick`.
    offered_upgrades: Vec<(String, String)>,
    /// Whether the server says this PC's build is no longer serviced, from the last check-in that reached it.
    windows_no_longer_serviced: bool,
    /// Whether the last hourly check-in's answer said this Windows Server may patch now (`server_patch::should_run`), for
    /// `run_server_patch` after it. Taken by that run, so one answer starts at most one run. Never set on a PC.
    server_patch_now: bool,
    /// Set when an administrator's Patch now lifted the feature upgrade's retry pause (`feature_update::lift_retry_pause`),
    /// so `run_loop` tries the upgrade straight away rather than at the next hourly check-in. Taken by that try.
    feature_update_now: bool,
    /// When the tray last asked for a forced run through the queue (`RequestHandler::note_tray_forced_poll`), in
    /// wall-clock seconds so sleep counts. Starts at the service's start, so a booting service does not race a tray that
    /// has not started yet. See `service_may_claim`.
    last_tray_forced_poll: u64,
}

impl Agent {
    pub fn new() -> Result<Self> {
        let config = Config::load();
        let serial_number = system_info::serial_number().context("could not determine this machine's identifier")?;

        let schedule_path = config::checkin_schedule_path();
        let check_in_minute = checkin_schedule::load_or_assign(&schedule_path);

        // Enrolls on first run; reuses the same identity from then on, until it needs replacing
        // (e.g. this host was decommissioned and re-provisioned). Every agent-only route is
        // rejected by nginx without the resulting certificate — see nginx/default.conf.
        let identity = identity::load_or_enroll(&config, &serial_number);
        let client = identity::build_client(Duration::from_secs(15), identity.as_ref()).context("failed to build HTTP client")?;

        Ok(Self {
            config,
            client,
            identity,
            serial_number,
            profile_cache: system_info::ProfileCache::default(),
            inventory_recovery: InventoryRecovery::default(),
            schedule_path,
            check_in_minute,
            removed: false,
            no_restart_updates: None,
            os_update_waiting: None,
            in_maintenance: false,
            offered_upgrades: Vec::new(),
            windows_no_longer_serviced: false,
            server_patch_now: false,
            feature_update_now: false,
            last_tray_forced_poll: now_epoch(),
        })
    }

    pub fn serial_number(&self) -> &str {
        &self.serial_number
    }

    pub fn check_in_minute(&self) -> u8 {
        self.check_in_minute
    }

    /// Re-checks disk for an identity this service failed to enroll earlier.
    ///
    /// Enrollment can fail for entirely transient reasons — the machine booted before the network
    /// was up, or the configured token had just been rotated — and without this the service would
    /// stay unenrolled (and so unable to do anything at all) until someone restarted it.
    fn ensure_identity(&mut self) {
        if self.identity.is_some() {
            return;
        }

        self.identity = identity::load_or_enroll(&self.config, &self.serial_number);
        if self.identity.is_some() {
            match identity::build_client(Duration::from_secs(15), self.identity.as_ref()) {
                Ok(client) => {
                    self.client = client;
                    logging::info("agent identity established; resuming normal operation");
                }
                Err(err) => {
                    logging::error(&format!("enrolled an identity but could not build a client with it: {err:#}"));
                    self.identity = None;
                }
            }
        }
    }

    /// Starts a location reading when one is due (see `location`). Not before this PC has an identity: the report is
    /// certificate-gated and would only be refused.
    pub fn tick_location(&self, scheduler: &mut crate::location::Scheduler, worker: &crate::location::Worker) {
        if self.identity.is_some() {
            crate::location::tick(scheduler, worker, &self.client, &self.config, &self.serial_number);
        }
    }

    /// One full check-in: register this host and its installed applications, then check for a newer
    /// build of this agent itself, then adopt whichever check-in minute the server wants this host
    /// to use from now on.
    ///
    /// The same sequence the macOS daemon runs per invocation, minus the queue drain — a resident
    /// service handles the queue continuously in its own loop rather than once per check-in. Run on
    /// the hour by `run_loop`, once by `--check-in`, and on demand by a `RequestKind::CheckIn`.
    pub fn check_in(&mut self, trigger: CheckInTrigger) -> Result<()> {
        self.check_in_with_history(trigger, None)
    }

    fn check_in_with_history(
        &mut self,
        trigger: CheckInTrigger,
        scheduled: Option<(&mut update_history::HourlyHistory, &AtomicBool)>,
    ) -> Result<()> {
        self.inventory_recovery = InventoryRecovery::default();
        self.ensure_identity();

        let hostname = system_info::hostname().context("could not determine hostname")?;

        // Best-effort: registration still proceeds with just hostname + serial number if either of
        // these can't be determined.
        let operating_system = system_info::operating_system()
            .inspect_err(|err| logging::warn(&format!("could not determine operating system: {err}")))
            .ok();
        let ip_address = system_info::local_ip_address()
            .inspect_err(|err| logging::warn(&format!("could not determine local IP address: {err}")))
            .ok();

        // Best-effort, same as the OS name/version above: a host that can't run the standard update
        // check for some reason still gets registered, just without this piece reported.
        let os_update_status = os_update::check()
            .inspect_err(|err| logging::warn(&format!("could not check for Windows updates: {err}")))
            .ok();
        // The update card's last word on an install the PC restarted for (IP-1278), from this search: only a search that
        // worked settles it, and a failed one leaves the card to its two-hour limit.
        if let Some(status) = &os_update_status {
            if crate::update_notice::awaiting_check(crate::update_notice::Kind::Updates) {
                crate::update_notice::settle(
                    crate::update_notice::Kind::Updates,
                    crate::update_notice::updates_verdict(os_update::reboot_pending(), status.may_restart()),
                );
            }
        }
        if crate::update_notice::awaiting_check(crate::update_notice::Kind::FeatureUpgrade) {
            crate::update_notice::settle_feature_upgrade();
        }
        // IP-1334: an update installed before a restart and offered again after it rolled back; CBS's log says which step failed.
        if let Some(status) = os_update_status.as_ref().filter(|_| self.identity.is_some()) {
            // Not the feature upgrades' ids: one that rolled back is `feature_update`'s and `repair_install`'s to report.
            if let Some(text) = os_update::settle_pending_after_restart(&status.offered_ids) {
                os_update::report_failed(&self.client, &self.config, &self.serial_number, &anyhow::anyhow!("{text}"));
            }
        }
        self.no_restart_updates = os_update_status.as_ref().map(|status| status.no_restart.clone());
        self.os_update_waiting = os_update_status.as_ref().map(|status| status.available);
        self.offered_upgrades = os_update_status.as_ref().map(|status| status.upgrades.clone()).unwrap_or_default();
        let scan = os_update_status.as_ref().and_then(|status| status.scan);
        let windows_update = crate::update_diagnostics::read(scan);

        // Best-effort and read-only, like the update check above.
        let target_release = cached_target_release();
        let windows_update_state = update_state::collect(os_update_status.as_ref())
            .inspect_err(|err| logging::warn(&format!("could not read the Windows servicing state: {err:#}")))
            .ok()
            .map(|mut state| {
                // The policy as cached before this check-in refreshes it: a target changed on the server shows here one
                // check-in after the tick acts on it.
                state.pending_feature_upgrade = crate::feature_update::report(&self.feature_update_context(target_release.as_deref()));
                state.repair_install = crate::repair_install::report();
                state
            });
        // Before the registration, so NinjaOne's copy is current even when the server cannot be reached.
        let tray_running = crate::presence::console_tray_running();
        record_tray_state(tray_running);
        let disk_encryption = crate::disk_encryption::state();

        logging::info(&format!(
            "registering host: hostname={hostname} serial_number={} operating_system={operating_system:?} ip_address={ip_address:?} os_update_status={os_update_status:?} tray_running={tray_running:?} disk_encryption={disk_encryption}",
            self.serial_number
        ));

        let restart = os_update::restart_state(false);
        let now = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0, |d| d.as_secs() as i64);
        let hardware_inventory = crate::hardware_inventory::to_send(crate::hardware_inventory::collect(), now);
        let host_request = RegisterHostRequest {
            hostname,
            serial_number: self.serial_number.clone(),
            check_in_minute: self.check_in_minute,
            operating_system,
            ip_address,
            operating_system_update_available: os_update_status.as_ref().map(|s| s.available),
            operating_system_latest_version: os_update_status.and_then(|s| s.latest_version),
            agent_version: env!("CARGO_PKG_VERSION"),
            operating_system_version_id: system_info::operating_system_build(),
            logged_in_user: crate::presence::logged_on_users(),
            windows_update_state,
            tray_running,
            windows_update,
            restart_required: restart.required,
            restart_because: restart.because,
            disk_encryption: Some(disk_encryption.to_string()),
            hardware_inventory,
            is_server: system_info::server_answer(),
            server_run_finished_utc: crate::server_patch::load_finished(&config::server_run_finished_path()),
            last_boot_utc: system_info::last_boot_utc(),
        };
        // To the configured address, or the fallback when that cannot be reached; then to the address the server names,
        // if it names another. See `api_address`.
        let config_path = config::default_config_path();
        let send = |base: &str, retry: bool| -> Result<RegisterHostResponse> {
            let url = self.config.at(base).register_host_url();
            post_with_attempts(&self.client, &url, &host_request, if retry { MAX_ATTEMPTS } else { 1 })
        };
        let (host_response, failed_over) =
            crate::api_address::register(&self.config, &config_path, send).context("failed to register host")?;
        // Accepted: not sent again until it changes or a day has passed.
        if let Some(inventory) = &host_request.hardware_inventory {
            crate::hardware_inventory::accepted(inventory, now);
        }
        let current = failed_over.clone().unwrap_or_else(|| self.config.clone());
        let followed = crate::api_address::follow(&current, &config_path, host_response.agent_api_base_url.as_deref(), |base| {
            send(base, false).map(|_| ())
        });
        if let Some(moved) = followed.or(failed_over) {
            self.config = moved;
        }

        if let Some(policy) = &host_response.restart_policy {
            crate::restart_config::store(policy);
        }
        if let Some(setting) = &host_response.location {
            crate::location::apply_setting(setting);
        }
        self.in_maintenance = host_response.host.as_ref().is_some_and(|host| host.in_maintenance);
        self.windows_no_longer_serviced = host_response.host.as_ref().is_some_and(|host| host.windows_no_longer_serviced);
        // The hourly check-in only: a run can take an hour, and "Check In Now" is answered within minutes (see `CheckInTrigger`).
        if trigger == CheckInTrigger::Timer {
            self.server_patch_now = crate::server_patch::should_run(system_info::is_server(), host_response.server_patching.as_ref());
            if let Some(answer) = host_response.server_patching.as_ref().filter(|_| system_info::is_server()) {
                logging::info(&format!("server patching: mode {:?}, patch now {}", answer.mode, answer.patch_now));
            }
        }

        if host_response.removal_requested {
            logging::info("the server has marked this host for removal — uninstalling instead of continuing this check-in");
            self_removal::run(&self.client, &self.config, &self.serial_number);
            self.removed = true;
            return Ok(());
        }

        // Pair history with this registration before inventory or maintenance
        // can consume the five-minute evidence window. Never run on removal.
        if let Some((history, shutdown)) = scheduled {
            if !shutdown.load(Ordering::SeqCst) && !config::self_update_restart_marker_path().exists() {
                history.registered(scan, host_request.operating_system_update_available, host_request.restart_required, || {
                    self.report_update_history()
                });
            }
        }
        self.inventory_recovery = InventoryRecovery::registered(now_epoch(), host_request.operating_system_version_id.clone());
        self.report_inventory()?;

        // Refreshed here rather than by the tray process, which has no identity of its own to fetch
        // it with — the cache file this writes is how the policy reaches it at all. See `queue`.
        let cache_path = config::policy_cache_path();
        let should_refresh = policy::load_cached(&cache_path).is_none_or(|cached| policy::is_stale(&cached, POLICY_REFRESH_INTERVAL));
        if should_refresh {
            policy::refresh(&self.client, &self.config, &cache_path);
        }

        // What this PC's own event log says about it shutting down by itself or logging hardware errors.
        // Best-effort and read-only: it never fails the check-in.
        health::report_new_events(&self.client, &self.config, &self.serial_number);

        // The system volume's BitLocker recovery passwords, escrowed with the server when BitLocker is on or suspended
        // and the server does not already hold them (IP-1158). Best-effort like the line above: it never fails the check-in.
        crate::bitlocker_keys::escrow(&self.client, &self.config, &self.serial_number, disk_encryption);

        // How the last restart cycle ended, if the server has not been told. Best-effort, like the line above.
        restart_watch::report_to_server(&self.client, &self.config, &self.serial_number);
        // A PC the restart policy has stopped restarting (three restarts that changed nothing), filed once on Failed Updates.
        os_update::report_loop_hold(&self.client, &self.config, &self.serial_number);

        // An administrator's request for this PC's event log, if one is waiting. Best-effort and
        // read-only: it never fails the check-in, and with nothing pending it is one cheap GET.
        log_collection::collect_and_upload_if_requested(&self.client, &self.config, self.identity.as_ref(), &self.serial_number, self.in_maintenance);
        // The device baselines assigned to this host, read and reported, and set back only where an
        // enforce item and a compiled-in write list both allow it — including each signed-in person's
        // managed Outlook signature, written as that person (`outlook_signature`). Best-effort like the
        // health report: it never fails the check-in.
        baseline::check_and_report(&self.client, &self.config, self.identity.as_ref(), &self.serial_number);
        // This PC's office printers, installed, adopted and kept right, and reported — see `printers`. The hourly
        // check-in only, and before the software-title pass, so a PC has its printers adopted before a Printer
        // Installer Client removal row runs in the same check-in. Never on Windows Server; best-effort.
        if trigger == CheckInTrigger::Timer {
            crate::printers::run(&self.client, &self.config, self.identity.as_ref(), &self.serial_number);
            // This PC's Wi-Fi networks, written when needed and reported — see `wifi`. Same gates as the printers.
            crate::wifi::run(&self.client, &self.config, self.identity.as_ref(), &self.serial_number);
        }

        // Another try at deleting a `.exe.old` the startup cleanup could not (an antivirus scanner
        // holding it open, say). Quiet when there is nothing to delete.
        self_update::retry_clean_up_previous_update();
        // The software-title pass: Required and Prohibited titles acted on silently, and the
        // self-service offers cached for the tray — see `upgrade::act_on_assigned`. The hourly
        // check-in only (see `CheckInTrigger`), and ahead of the agent's own update, so an install
        // is never interrupted by the service restarting underneath it.
        if trigger == CheckInTrigger::Timer {
            if let Some(identity) = self.identity.as_ref() {
                upgrade::act_on_assigned(&self.client, &self.config, &self.serial_number, identity, &config::self_service_path(), &mut || {
                    if let Err(err) = report_inventory(&self.client, &self.config, &self.serial_number, &mut self.profile_cache,
                        &mut self.inventory_recovery) {
                        logging::warn(&format!("could not re-report the inventory after acting on software titles: {err:#}"));
                    }
                });
            }
        }

        // Last, and only after everything above has already succeeded: check whether a newer build
        // of this agent itself has been published, and install it in place if so — see
        // `self_update`. There's no policy/schedule governing the agent's own updates.
        // Not while Windows setup runs for a repair install: the service restart would lose its result.
        if crate::repair_install::busy() {
            logging::info("not checking for a newer agent: an in-place repair install of Windows is running");
        } else if crate::feature_update::running() {
            logging::info("not checking for a newer agent: a Windows feature upgrade is installing");
        } else {
            self_update::check_and_apply(&self.client, &self.config, self.identity.as_ref(), env!("CARGO_PKG_VERSION"));
        }

        // Applied last, matching the macOS ordering, so a minute change never lands halfway through
        // a check-in.
        let target_minute = host_response.suggested_check_in_minute.unwrap_or(self.check_in_minute);
        self.check_in_minute = checkin_schedule::apply(&self.schedule_path, self.check_in_minute, target_minute);

        Ok(())
    }

    /// Frees space on the system drive when the patching policy's clean-up is on and the drive is short of it, at most once a
    /// day, and reports a run the server has not heard about. On this thread, for up to an hour: see `disk_cleanup`.
    pub fn clean_up_disk_if_due(&self) {
        crate::disk_cleanup::tick(&crate::disk_cleanup::Context {
            client: &self.client,
            config: &self.config,
            serial_number: &self.serial_number,
            has_identity: self.identity.is_some(),
            in_maintenance: self.in_maintenance,
        });
    }

    /// Moves an in-place repair install of Windows on, if one is wanted or under way — see `repair_install`. Its
    /// download and setup run on a thread of their own, so this returns at once.
    pub fn tick_repair_install(&mut self) {
        let target = policy::load_cached(&config::policy_cache_path()).and_then(|policy| policy.windows_target_release);
        let gate = crate::repair_install::Gate {
            target_release: target.as_deref(),
            in_maintenance: self.in_maintenance,
            is_server: system_info::is_server(),
        };
        let repaired = crate::repair_install::tick(&self.config, self.identity.as_ref(), gate);
        // IP-1334: a repair just recorded as REPAIRED has the pending Windows updates installed now, the cumulative update included,
        // rather than at the tray's next cycle. Same hold as the silent pass (no identity, a server, a self-update waiting) and not
        // in maintenance mode.
        let hold = silent_pass_hold(self.identity.is_some(), system_info::is_server(), || config::self_update_restart_marker_path().exists());
        if install_straight_after_repair(repaired, &hold, self.in_maintenance) {
            self.install_os_updates_after_repair();
        }
        // After a restart: whether a maker BIOS the hardware check staged took, and BitLocker back on. No network.
        crate::maker_bios::tick();
    }

    /// Keeps the record of how long Windows updates have waited only for mains power, which `battery_notice` turns into a card
    /// asking the person to plug in. Held by battery means: on battery, room on the disk (a full disk is its own hold, which
    /// plugging in does not mend) and a Windows update or feature upgrade waiting. The check-in's search says what waits;
    /// an unreadable search counts as nothing waiting, so a failing search never nags. Never on a server: nothing
    /// there patches by itself and nobody is asked.
    pub fn tick_battery_notice(&self) {
        if system_info::is_server() {
            return;
        }
        let on_battery = update_download::battery().is_some_and(|(on_battery, _)| on_battery);
        let room = update_download::free_bytes_on_system_drive().is_none_or(|free| free >= update_download::MIN_FREE_BYTES);
        let target = cached_target_release().as_deref().and_then(crate::feature_update::parse_release);
        let waiting = crate::battery_notice::updates_waiting(
            self.os_update_waiting,
            !self.offered_upgrades.is_empty(),
            target,
            crate::feature_update::current_release(),
        );
        crate::battery_notice::tick(on_battery && room && waiting, on_battery, now_epoch());
    }

    /// The install a collected Windows forced run does (`install_os_update_unattended`), minus its restart: the repair install's
    /// restart has just settled, and a restart for these updates is the restart policy's, on its own hourly schedule
    /// (`os_update::reboot_pending` stays true). `RequestHandler::install_os_updates` keeps the PC awake, puts priority updates first,
    /// repairs and retries a failure, reports either outcome, and never installs a feature upgrade, so `tick_feature_update` still
    /// runs after it as usual. It shows the tray's update progress card, which is progress, not a warning. A refusal, or a failure
    /// that left a restart to make, is only logged: a failure is already reported, and the next install tries again.
    fn install_os_updates_after_repair(&mut self) {
        match os_update::check() {
            Ok(status) if status.available => {}
            Ok(_) => {
                logging::info("the repair install took, and no Windows update is pending");
                return;
            }
            Err(err) => {
                logging::warn(&format!("could not check for Windows updates after the repair install: {err:#}"));
                return;
            }
        }
        logging::info("the repair install took; installing the pending Windows updates now");
        match RequestHandler::install_os_updates(self) {
            Ok(outcome) => logging::info(&format!("Windows updates installed after the repair install (restart needed: {})", outcome.reboot_required)),
            Err(err) if os_update::is_restart_refusal(&err) => logging::info(&format!("Windows updates were not installed after the repair install: {err:#}")),
            Err(err) if os_update::failure_needs_restart(&err) => {
                logging::error(&format!("some Windows updates failed after the repair install, and one that installed needs a restart: {err:#}"))
            }
            Err(err) => logging::error(&format!("could not install Windows updates after the repair install: {err:#}")),
        }
    }

    /// Starts a Windows feature upgrade, if the patching policy names a newer release than this PC's and nothing comes
    /// first — see `feature_update`. It runs on a thread of its own, so this returns at once.
    pub fn tick_feature_update(&self) {
        let target = cached_target_release();
        crate::feature_update::tick(self.feature_update_context(target.as_deref()));
    }

    /// The feature upgrade's try after a Patch now lifted its retry pause, once: `run_loop` calls this every pass, and it
    /// does something only on the pass after `RequestHandler::forced_patch_runs` set `feature_update_now`. The same
    /// [`Agent::tick_feature_update`] as the hourly one, so every other rule still holds; when one does (the Windows
    /// updates Patch now is installing go first, a restart, battery), the next hourly tick tries again, the pause gone.
    pub fn tick_feature_update_if_lifted(&mut self) {
        if std::mem::take(&mut self.feature_update_now) {
            logging::info("an administrator's Patch now lifted the feature upgrade's retry pause; trying it now");
            self.tick_feature_update();
        }
    }

    /// What `feature_update` decides on, for the check-in's report of it and for the tick after.
    fn feature_update_context<'a>(&'a self, target: Option<&'a str>) -> crate::feature_update::Context<'a> {
        crate::feature_update::Context {
            config: &self.config,
            client: &self.client,
            serial_number: &self.serial_number,
            has_identity: self.identity.is_some(),
            target,
            in_maintenance: self.in_maintenance,
            // Unknown (the search failed) counts as waiting: the ordinary updates go first, and an unread one may be there.
            quality_update_waiting: self.os_update_waiting.unwrap_or(true),
            offered: &self.offered_upgrades,
            unserviced: self.windows_no_longer_serviced,
        }
    }

    /// Downloads the pending Windows updates ahead of the install and tells the server where each stands. The
    /// download goes ahead without an identity (it needs no server); the report needs one. See `update_download`.
    pub fn predownload_windows_updates(&self) {
        let report_to = self.identity.is_some().then(|| (&self.client, &self.config, self.serial_number.as_str()));
        update_download::run(report_to);
    }

    /// Sends Windows' own update history, once an hour. Needs an identity for the report. See `update_history`.
    pub fn report_update_history(&self) {
        if self.identity.is_some() {
            update_history::run(&self.client, &self.config, &self.serial_number);
        }
    }

    /// Looks for the security agents and tells the server, at most once an hour. Needs an identity for the report;
    /// without one there is nothing to send, so it is skipped. See `security_agents`.
    pub fn report_security_agents(&self) {
        if self.identity.is_some() {
            security_agents::run(&self.client, &self.config, &self.serial_number);
            // The CrowdStrike repair route (IP-1342) ends its hold on the install switch once Falcon reports ok again.
            security_agents::cached().iter().for_each(|entries| crate::falcon_uninstall::after_probe(entries));
        }
    }

    /// Installs a missing security agent when the server has a job for this PC and the switch file exists, once per
    /// check-in cycle, right after the report above (it reads that check's result). See `security_install`.
    pub fn install_missing_security_agent(&self) {
        if self.identity.is_some() {
            security_install::run(&self.client, &self.config, &self.serial_number);
        }
    }

    /// Asks the server which browsers have a known-exploited vulnerability open here and starts their own updaters; at
    /// most once an hour like the check. Needs an identity. See `browser_updates`.
    pub fn update_browsers(&self) {
        if self.identity.is_some() {
            crate::browser_probe::run(&self.client, &self.config, &self.serial_number, system_info::is_server());
        }
    }

    /// The hourly check-in's silent pass: patches every pending application nobody has open, with
    /// nothing shown in any session, and leaves everything else for the tray's next due cycle and
    /// its prompt. Run by `run_loop` after each scheduled check-in — whether or not anybody is
    /// logged on, which is the one thing a Windows host does with nobody logged on (every other
    /// patch is started by the tray).
    ///
    /// What it does not do is as deliberate as what it does:
    ///
    /// - **Only the Windows updates that never restart** (`install_windows_updates_without_restart`),
    ///   each tried once. One that restarts, or only may, stays with the due cycle and its prompt. A
    ///   failure is logged, not reported: the due cycle installs the same update and reports it there.
    /// - **No schedule change.** The schedule is the tray's, and this patches what happened to be
    ///   shut, not the host; the next due cycle prompts for whatever is open.
    /// - **Failures are reported, not shown.** `patch_application` reports to the server exactly as
    ///   for a prompted cycle.
    ///
    /// Not part of `check_in` itself, because `check_in` also answers the tray's "Check In Now",
    /// whose asker gives up after `checkin_schedule::CHECK_IN_TIMEOUT` — and a pass over a dozen
    /// upgrades can take longer. `keep_going` is the service's shutdown flag: the queue is not
    /// drained while this runs, so a stop has to be noticed between applications rather than after
    /// them all. Kept identical in the other two agents — see "Patching what nobody has open" in
    /// `clients/CLAUDE.md`.
    pub fn patch_shut_applications_silently(&mut self, keep_going: &dyn Fn() -> bool) {
        match silent_pass_hold(self.identity.is_some(), system_info::is_server(), || config::self_update_restart_marker_path().exists()) {
            SilentPassHold::Run => {}
            SilentPassHold::Quiet => return,
            SilentPassHold::Skip(reason) => {
                logging::info(&format!("skipping the check-in's silent pass: {reason}"));
                return;
            }
        }
        // First, because it needs no server: the applications below are skipped when it cannot be reached.
        if let Some(no_restart) = self.no_restart_updates.take() {
            if keep_going() {
                install_windows_updates_without_restart(&no_restart);
            }
        }
        let apps = match self.runnable() {
            // Upgrades only: a software title's install or removal is `act_on_assigned`'s, on the timer check-in.
            Ok(apps) => apps.into_iter().filter(|status| !status.is_action()).collect::<Vec<_>>(),
            Err(err) => {
                logging::warn(&format!("could not check for pending patches for the check-in's silent pass: {err:#}"));
                return;
            }
        };

        // A row already tried at this target is the due cycle's — see `running_apps::SilentAttempts`.
        let attempts_path = config::silent_attempts_path();
        let mut attempts = running_apps::SilentAttempts::load(&attempts_path);
        attempts.retain_pending(apps.iter().map(|app| (app.application_name.as_str(), app.latest_version.as_deref())));
        let now = now_epoch();
        let (tried, apps): (Vec<_>, Vec<_>) = apps
            .into_iter()
            .partition(|app| attempts.already_tried(&app.application_name, app.latest_version.as_deref(), app.run_signature(), now));
        if !tried.is_empty() {
            logging::info(&format!(
                "already tried by an earlier silent pass, so left for the next patch cycle: {}",
                tried.iter().map(|app| app.application_name.as_str()).collect::<Vec<_>>().join(", ")
            ));
        }

        let (shut, mut open) = running_apps::partition(apps, running_apps::is_open);
        for app in shut {
            if !keep_going() {
                break;
            }
            // Before the attempt is recorded, so what a restart cut short is tried again by the pass after it.
            if upgrade::shutting_down() {
                logging::info("Windows is shutting down, so the rest of the check-in's silent pass waits for the next one");
                break;
            }
            // Asked again now: an upgrade can take minutes, and the next application may have been
            // opened in the meantime.
            if running_apps::is_open(&app) != Some(false) {
                open.push(app);
                continue;
            }
            logging::info(&format!("{} is not open, so patching it without asking", app.application_name));
            attempts.record(&app.application_name, app.latest_version.as_deref(), app.run_signature(), now_epoch());
            attempts.save(&attempts_path);
            // `patch_application` re-fetches and re-verifies, and reports either outcome itself.
            if let Err(err) = RequestHandler::patch_application(self, &app.application_name) {
                logging::error(&format!("failed to patch {}: {err:#}", app.application_name));
            }
        }
        attempts.save(&attempts_path);
        if !open.is_empty() {
            logging::info(&format!(
                "left for the next patch cycle because they are open: {}",
                open.iter().map(|app| app.application_name.as_str()).collect::<Vec<_>>().join(", ")
            ));
        }
    }

    /// "Patch now" on a host nobody is logged on to, run by the service itself.
    ///
    /// The tray is what collects a forced run (`forced_patch_run::spawn_poller`), and a tray runs only
    /// in somebody's session, so a host nobody was logged on to kept the request for its 24 hours and
    /// let it expire. That is the host an administrator most needs it for: no scheduled cycle runs
    /// there either, because the schedule is the tray's too. This does what the tray's
    /// `patch_cycle::run_forced` does, from here, and only when `service_may_claim` says so: nobody logged on, or (IP-1244)
    /// everybody signed in is away and their tray has been silent for `TRAY_SILENT_SECS`, as on a locked PC that has slept:
    ///
    /// - **The same narrowing.** Only the named applications on this host's verified work list, less
    ///   self-service titles as the tray's `plan` leaves them out, and the Windows update only for a
    ///   run named `Windows`. `patch_application` re-fetches and re-verifies the script and reports
    ///   either outcome itself: an urgency override, never a trust override, as on the tray's path.
    /// - **No warning.** The five-minute "save your work" is for the person at the desk, and there is
    ///   nobody; the tray's own Windows run already skips it for a screen nobody would see.
    /// - **A restart only through `queue::restart_decision`**, with the sessions read again after the
    ///   install, since somebody may sign in during an install that can take an hour.
    /// - **No retry.** A failure is on Failed Updates like any other; `RetryList` is the tray's.
    ///
    /// Nothing is collected while a self-update waits for this service to restart, so the request is
    /// still on the server for the restarted one. `keep_going` is the shutdown flag, as for the silent
    /// pass; a stop between applications drops the rest, which the server has already marked collected.
    pub fn run_forced_patch_runs_unattended(&mut self, keep_going: &dyn Fn() -> bool) {
        let Some(case) = service_may_claim(&crate::presence::logged_on_sessions(), now_epoch(), self.last_tray_forced_poll) else {
            return;
        };
        if config::self_update_restart_marker_path().exists() {
            return;
        }
        // From the claim to the end of the run, so a PC that wakes briefly is not let sleep mid-install. See `keep_awake`.
        let _awake = crate::keep_awake::KeepAwake::acquire();
        let requested = match RequestHandler::forced_patch_runs(self) {
            Ok(requested) if requested.is_empty() => return,
            Ok(requested) => requested,
            Err(err) => {
                logging::warn(&format!("could not check for forced patch runs while nobody is logged on: {err:#}"));
                return;
            }
        };
        let names = requested.iter().map(|run| run.application_name.as_str()).collect::<Vec<_>>().join(", ");
        match case {
            ClaimCase::NobodyLoggedOn => logging::info(&format!("nobody is logged on, so the service runs this forced patch run itself, with no warning: {names}")),
            ClaimCase::EveryoneAway { tray_silent_secs } => logging::info(&format!(
                "everyone signed in is away and the tray hasn't asked for {tray_silent_secs} s, so the service runs this forced patch run itself, with no warning: {names}"
            )),
        }

        let patchable = match self.runnable() {
            Ok(statuses) => statuses.into_iter().filter(|status| !status.self_service).map(|status| status.application_name).collect::<Vec<_>>(),
            Err(err) => {
                // As on the tray's path: the server has already marked these collected.
                logging::warn(&format!("could not check what to patch for a forced run, so it has been dropped: {err:#}"));
                return;
            }
        };
        let run = unattended_run(&requested, &patchable);
        if !run.nothing_to_do.is_empty() {
            logging::info(&format!("forced patch run has nothing to do for {}: nothing patchable matched", run.nothing_to_do.join(", ")));
        }
        for name in &run.apps {
            if !keep_going() {
                logging::warn(&format!("the service is stopping, so this forced patch run has been dropped from {name} on"));
                return;
            }
            if let Err(err) = RequestHandler::patch_application(self, name) {
                logging::error(&format!("failed to patch {name}: {err:#}"));
            }
        }
        if run.os_update && keep_going() {
            self.install_os_update_unattended();
        }
    }

    /// A forced run's Windows update with nobody logged on: the tray's `run_patches` Windows step and
    /// `request_restart`, without the notifications nobody would see.
    fn install_os_update_unattended(&mut self) {
        match os_update::check() {
            Ok(status) if status.available => {}
            Ok(_) => {
                logging::info("forced patch run for Windows has nothing to do: no Windows update is pending");
                return;
            }
            Err(err) => {
                logging::warn(&format!("could not check for Windows updates for a forced run: {err:#}"));
                return;
            }
        }
        // Reports either outcome to the server itself.
        let outcome = match RequestHandler::install_os_updates(self) {
            Ok(outcome) => outcome,
            // One update failed and another installed and asked for a restart: the failure is already reported, and
            // the restart is still due.
            Err(err) if os_update::failure_needs_restart(&err) => {
                logging::error(&format!("some Windows updates failed for a forced run, and one that installed needs a restart: {err:#}"));
                os_update::InstallOutcome { reboot_required: true }
            }
            Err(err) => {
                logging::error(&format!("could not install Windows updates for a forced run: {err:#}"));
                return;
            }
        };
        if !outcome.reboot_required {
            logging::info("Windows updates installed for a forced run; Windows needs no restart");
            return;
        }
        match queue::restart_decision(true, &crate::presence::logged_on_sessions()) {
            queue::RestartDecision::RestartIn(delay) => {
                logging::info(&format!("restarting in {delay}s to finish the forced run's Windows update"));
                if let Err(err) = os_update::restart(delay, os_update::Origin::Policy) {
                    logging::error(&format!("could not restart after the forced run's Windows update: {err:#}"));
                }
            }
            queue::RestartDecision::Defer(reason) => logging::info(&format!("not restarting after the forced run's Windows update: {reason}")),
        }
    }

    /// The scheduled Windows update on a PC nobody is logged on to, installed by the service itself, after the hourly
    /// check-in. The scheduled cycle is the tray's, and a tray runs only in somebody's session, so before this a PC that
    /// nobody signed in to (a spare, a meeting-room PC, one left at the sign-in screen) installed Windows updates only when
    /// an administrator pressed Patch now. NinjaOne's patching covered those; this is what covers them without it.
    ///
    /// - **Only with nobody logged on at all** (`nobody_logged_on`, the forced run's rule): a locked or disconnected
    ///   session is somebody's, and their tray runs the scheduled cycle and asks them.
    /// - **Held by maintenance mode**, which the server sends in the check-in answer; and **never on Windows Server**,
    ///   where nobody logged on is the normal state and a restart is its owner's decision.
    /// - **A failure waits a day** ([`UNATTENDED_OS_RETRY_SECS`]): it is on Failed Updates already, and a PC nobody uses
    ///   would otherwise download and fail the same update every hour.
    /// - **A restart only if the PC is still empty after the install** (it can take an hour), through
    ///   `queue::restart_decision`'s delay for nobody logged on. Somebody who signed in meanwhile is not restarted under:
    ///   the restart policy asks them, as it asks anyone whose PC is waiting for a restart.
    ///
    /// The check-in's own search says whether anything is waiting, so this searches Windows Update no second time.
    pub fn install_os_update_while_nobody_logged_on(&mut self, keep_going: &dyn Fn() -> bool) {
        let waiting = self.os_update_waiting.take().unwrap_or(false);
        let path = config::unattended_os_update_path();
        let mut state = UnattendedOsState::load(&path);
        let inputs = UnattendedOsInputs {
            waiting,
            // Read only when it matters: an update is waiting.
            nobody_logged_on: waiting && nobody_logged_on(&crate::presence::logged_on_sessions()),
            in_maintenance: self.in_maintenance,
            is_server: system_info::is_server(),
            self_update_waiting: config::self_update_restart_marker_path().exists(),
            has_identity: self.identity.is_some(),
            feature_upgrade_running: crate::feature_update::running(),
            last_failed: state.last_failed,
            now: now_epoch(),
        };
        match unattended_os(&inputs) {
            UnattendedOs::Quiet => return,
            UnattendedOs::Skip(reason) => {
                logging::info(&format!("a Windows update is waiting and nobody is logged on, but the service leaves it: {reason}"));
                return;
            }
            UnattendedOs::Install => {}
        }
        if !keep_going() {
            return;
        }
        logging::info("nobody is logged on and a Windows update is waiting, so the service installs it now");
        // Reports either outcome to the server itself.
        let outcome = match RequestHandler::install_os_updates(self) {
            Ok(outcome) => {
                state.last_failed = None;
                outcome
            }
            // A restart is already on its way, so nothing was tried and there is no day to wait.
            Err(err) if os_update::is_restart_refusal(&err) => return,
            // One update failed and another installed and asked for a restart: wait a day for the failed one, restart for the other.
            Err(err) if os_update::failure_needs_restart(&err) => {
                logging::error(&format!("some Windows updates failed with nobody logged on, and one that installed needs a restart: {err:#}"));
                state.last_failed = Some(now_epoch());
                os_update::InstallOutcome { reboot_required: true }
            }
            Err(err) => {
                logging::error(&format!("could not install Windows updates with nobody logged on; trying again in a day: {err:#}"));
                state.last_failed = Some(now_epoch());
                state.save(&path);
                return;
            }
        };
        state.save(&path);
        if !outcome.reboot_required {
            logging::info("Windows updates installed with nobody logged on; Windows needs no restart");
            return;
        }
        let sessions = crate::presence::logged_on_sessions();
        if !nobody_logged_on(&sessions) {
            logging::info("Windows updates installed, but somebody signed in during the install, so the restart is left to the restart policy");
            return;
        }
        match queue::restart_decision(true, &sessions) {
            queue::RestartDecision::RestartIn(delay) => {
                logging::info(&format!("restarting in {delay}s to finish the Windows update installed with nobody logged on"));
                if let Err(err) = os_update::restart(delay, os_update::Origin::Policy) {
                    logging::error(&format!("could not restart after the Windows update installed with nobody logged on: {err:#}"));
                }
            }
            queue::RestartDecision::Defer(reason) => logging::info(&format!("not restarting after the unattended Windows update: {reason}")),
        }
    }

    /// The server patch run (IP-1131), after the hourly check-in whose answer said `serverPatching.patchNow` on Windows
    /// Server. See `server_patch` for the order and the restart rule; this supplies the Windows steps:
    ///
    /// - **Windows updates** through the same WUA install every other path uses (`RequestHandler::install_os_updates`, which
    ///   reports either outcome), so feature upgrades stay out: the install script skips the Upgrades category.
    /// - **Every pending application** on the verified work list, upgrades only (a software title's install or removal is
    ///   `act_on_assigned`'s, already run by this check-in), and **without** the silent pass's "is it open" check: a run
    ///   was asked for. `patch_application` re-fetches, re-verifies and reports each one, as for a forced run.
    /// - **A restart only if `os_update::reboot_pending()`**, through `os_update::restart` (`shutdown /r /t 60`), with no
    ///   restart policy and no prompt: a server's restart was the administrator's decision when they chose the mode.
    ///
    /// Everything else a server stands down from (feature upgrades, disk clean-up, BIOS and drivers, repair installs,
    /// printers, the Windows Update policy, restart prompts) is untouched by this. `keep_going` is the shutdown flag.
    pub fn run_server_patch(&mut self, keep_going: &dyn Fn() -> bool) {
        if !std::mem::take(&mut self.server_patch_now) {
            return;
        }
        let mut steps = WindowsServerRun { agent: self, keep_going, interrupted: false };
        let outcome = crate::server_patch::run(&mut steps, || i64::try_from(now_epoch()).unwrap_or_default());
        log_server_run(&outcome);
    }

    pub fn was_removed(&self) -> bool {
        self.removed
    }

    /// Scans this machine's applications and reports them — every check-in, and again straight
    /// after a software title was installed or removed (see `upgrade::act_on_assigned`).
    fn report_inventory(&mut self) -> Result<()> {
        report_inventory(&self.client, &self.config, &self.serial_number, &mut self.profile_cache, &mut self.inventory_recovery)
    }

    /// This host's upgrade statuses, filtered to what is actually runnable — the same
    /// `is_patchable` gate the macOS agent applies, run here rather than in the UI process because
    /// verifying a signature needs the pinned artifact-signing key, which lives with the identity.
    /// A software title's action row counts too when `is_actionable` says so, self-service ones
    /// included; `plan` leaves those out. `patch_application` asks `upgrade::find_runnable` instead,
    /// which applies the same two gates.
    fn runnable(&self) -> Result<Vec<upgrade::UpgradeStatus>> {
        let identity = self.identity.as_ref().context("this agent has not enrolled an identity yet")?;
        let statuses = upgrade::fetch_upgrade_statuses(&self.client, &self.config, &self.serial_number)?;
        Ok(statuses
            .into_iter()
            .filter(|status| if status.is_action() { upgrade::is_actionable(status, identity) } else { upgrade::is_patchable(status, identity) })
            .collect())
    }
}

/// The log line for what a server patch run did.
fn log_server_run(outcome: &crate::server_patch::Outcome) {
    use crate::server_patch::{Outcome, Restart};
    match outcome {
        Outcome::Held(reason) => logging::info(&format!("the server says patch now, but the run waits: {reason}")),
        Outcome::CutShort => logging::info("server patch run cut short, so no finish is recorded and the next check-in runs it again"),
        Outcome::Ran { restart: Restart::NotNeeded } => logging::info("server patch run finished; Windows needs no restart"),
        Outcome::Ran { restart: Restart::Order } => logging::info("server patch run finished; restarting"),
        Outcome::Ran { restart: Restart::AlreadyOrdered } => {
            logging::info("server patch run finished; the restart an earlier run ordered has not happened yet, so no second one is ordered")
        }
        Outcome::Ran { restart: Restart::StillNeededAfterRestart } => logging::warn(
            "server patch run finished; Windows still says a restart is needed although it has restarted since a run ordered one, \
             so it is not restarted again and is left to an administrator (Restart Needed on the host)",
        ),
    }
}

/// The Windows half of a server patch run (`Agent::run_server_patch`).
struct WindowsServerRun<'a> {
    agent: &'a mut Agent,
    keep_going: &'a dyn Fn() -> bool,
    /// Set when the service stopped or Windows began shutting down part-way: the run then records no finish (so a Do now
    /// stays waiting, and the next check-in runs again) and orders no restart.
    interrupted: bool,
}

/// How long `shutdown /r` counts down after a server run: the card's `shutdown /r /t 60`, the shortest restart this
/// agent orders (`queue::MIN_RESTART_DELAY_SECONDS`), since a server has nobody at it to save work.
const SERVER_RUN_RESTART_DELAY_SECS: u64 = 60;

impl crate::server_patch::Steps for WindowsServerRun<'_> {
    fn hold(&mut self) -> Option<String> {
        if !(self.keep_going)() {
            return Some("the service is stopping".to_string());
        }
        let mut inputs = ServerRunInputs {
            has_identity: self.agent.identity.is_some(),
            in_maintenance: self.agent.in_maintenance,
            self_update_waiting: config::self_update_restart_marker_path().exists(),
            shutting_down: false,
            restart_under_way: os_update::restart_under_way(),
            wusa_running: crate::update_repair::package_install_running(),
        };
        // Read last, and only when nothing else holds the run: it starts PowerShell.
        if server_run_hold(&inputs).is_none() {
            inputs.shutting_down = upgrade::shutting_down();
        }
        server_run_hold(&inputs).map(str::to_string)
    }

    fn install_os_updates(&mut self) {
        if !(self.keep_going)() {
            self.interrupted = true;
            return;
        }
        logging::info("server patch run: installing Windows updates");
        // Reports either outcome to the server itself; a feature upgrade is never part of this install.
        match RequestHandler::install_os_updates(self.agent) {
            Ok(outcome) => logging::info(&format!("server patch run: Windows updates installed (restart asked for: {})", outcome.reboot_required)),
            Err(err) => logging::error(&format!("server patch run: could not install Windows updates: {err:#}")),
        }
    }

    fn patch_applications(&mut self) {
        if self.interrupted {
            return;
        }
        let apps = match self.agent.runnable() {
            Ok(statuses) => statuses.into_iter().filter(|status| !status.is_action() && !status.self_service).collect::<Vec<_>>(),
            Err(err) => {
                logging::warn(&format!("server patch run: could not fetch the work list, so no applications were patched: {err:#}"));
                return;
            }
        };
        if apps.is_empty() {
            logging::info("server patch run: no application is waiting");
            return;
        }
        for app in apps {
            if !(self.keep_going)() {
                logging::warn(&format!("server patch run: the service is stopping, so {} and any after it wait for the next run", app.application_name));
                self.interrupted = true;
                return;
            }
            if upgrade::shutting_down() {
                logging::info("server patch run: Windows is shutting down, so the remaining applications wait for the next run");
                self.interrupted = true;
                return;
            }
            logging::info(&format!("server patch run: patching {}", app.application_name));
            // Re-fetches and re-verifies, and reports either outcome itself.
            if let Err(err) = RequestHandler::patch_application(self.agent, &app.application_name) {
                logging::error(&format!("server patch run: failed to patch {}: {err:#}", app.application_name));
            }
        }
    }

    fn cut_short(&self) -> bool {
        self.interrupted || !(self.keep_going)()
    }

    fn restart_needed(&mut self) -> bool {
        os_update::reboot_pending()
    }

    fn last_boot(&mut self) -> Option<i64> {
        system_info::last_boot_epoch()
    }

    fn restart_ordered_at(&mut self) -> Option<i64> {
        crate::server_patch::load_restart_ordered(&config::server_run_restart_ordered_path())
    }

    fn set_restart_ordered_at(&mut self, ordered_at: Option<i64>) {
        if let Err(err) = crate::server_patch::save_restart_ordered(&config::server_run_restart_ordered_path(), ordered_at) {
            logging::warn(&format!("could not keep the server patch run's restart guard: {err}"));
        }
    }

    fn record_finished(&mut self, finished_utc: &str) {
        if let Err(err) = crate::server_patch::save_finished(&config::server_run_finished_path(), finished_utc) {
            logging::warn(&format!("could not keep the server patch run's finish time, so the server is not told of it: {err}"));
        }
    }

    fn restart(&mut self) -> bool {
        // `Origin::Person` on purpose, though no person asked: servers are excluded from the restart policy, and the run has its own
        // one-restart-per-need guard (`server_patch::restart_decision`), so the policy's loop guard neither counts nor refuses it.
        match os_update::restart(SERVER_RUN_RESTART_DELAY_SECS, os_update::Origin::Person) {
            Ok(()) => true,
            Err(err) => {
                logging::error(&format!("server patch run: could not restart: {err:#}"));
                false
            }
        }
    }
}

/// Whether the tick that recorded a repair install as REPAIRED installs the pending Windows updates at once (IP-1334): yes
/// whenever the silent pass itself would run, so nothing it holds back (a server, a self-update waiting) is installed here,
/// and never in maintenance mode.
fn install_straight_after_repair(repaired: bool, hold: &SilentPassHold, in_maintenance: bool) -> bool {
    repaired && matches!(hold, SilentPassHold::Run) && !in_maintenance
}

/// The silent pass's Windows updates: those Windows says never restart, each tried once per
/// revision (`running_apps::SilentAttempts`, as for applications), so a failing one is left to the
/// due cycle rather than downloaded and failed again every hour. A Defender definitions update keeps
/// its id and moves its revision, so a new revision is a new attempt. Its own file, because the
/// application pass's `retain_pending` would forget these entries. `no_restart` is the check-in's own
/// search (`Agent::no_restart_updates`), not a new one.
fn install_windows_updates_without_restart(no_restart: &[(String, String)]) {
    // Before the attempts are recorded: an install that cannot start under a restart's countdown must not use up its one try.
    if os_update::restart_under_way() {
        return;
    }
    let path = config::silent_os_attempts_path();
    let mut attempts = running_apps::SilentAttempts::load(&path);
    attempts.retain_pending(no_restart.iter().map(|(id, revision)| (id.as_str(), Some(revision.as_str()))));
    let untried: Vec<&str> = no_restart
        .iter()
        .filter(|(id, revision)| !attempts.already_tried(id, Some(revision.as_str()), None, now_epoch()))
        .map(|(id, _)| id.as_str())
        .collect();
    // Written before the attempt, as the application pass does, so one that never returns is not retried either.
    for (id, revision) in no_restart {
        attempts.record(id, Some(revision), None, now_epoch());
    }
    attempts.save(&path);
    if untried.is_empty() {
        return;
    }
    match os_update::install_without_restart(&untried) {
        Ok(outcome) if outcome.reboot_required => {
            logging::warn("a Windows update said it never restarts and then asked for one; the next prompt says a restart is pending")
        }
        Ok(_) => {}
        Err(err) => logging::warn(&format!("could not install the Windows updates that need no restart; the next patch cycle has them: {err:#}")),
    }
}

/// `Agent::report_inventory`, free of `&self` so the action pass's callback can call it while
/// `check_in` holds `self` borrowed.
fn report_inventory(
    client: &reqwest::blocking::Client,
    config: &Config,
    serial_number: &str,
    profile_cache: &mut system_info::ProfileCache,
    recovery: &mut InventoryRecovery,
) -> Result<()> {
    let report = collect_application_inventory(Some(profile_cache));
    let complete = report.complete && report.windows_packages.complete;
    let waiting_for_user = !report.all_profiles_scanned && !report.loaded_user;
    let applications = report.apps;
    logging::info(&format!("reporting {} installed application(s)", applications.len()));

    let mut windows_packages = report.windows_packages;
    let mut publishers = Vec::new();
    if report.complete {
        publishers = system_info::application_publishers(&applications, &report.observations);
        windows_packages.installer_codes = system_info::verified_installer_codes(&applications, &publishers);
    }
    let applications_request = RegisterApplicationsRequest {
        serial_number: serial_number.to_string(),
        publishers,
        additional_versions: system_info::additional_versions(&applications, report.observations),
        windows_packages: report.complete.then_some(windows_packages),
        inventory_complete: report.complete,
        all_profiles_scanned: report.all_profiles_scanned,
        recent_profiles: report.recent_profiles,
        applications,
    };
    let _: serde_json::Value =
        post_with_retry(client, &config.register_applications_url(), &applications_request).context("failed to register installed applications")?;
    recovery.reported(now_epoch(), complete, waiting_for_user);
    Ok(())
}

impl RequestHandler for Agent {
    fn plan(&mut self, restarting_updates_only: bool) -> Result<Plan> {
        self.ensure_identity();

        // A software title's actionable install or uninstall is included — not a self-service one,
        // which only the person at the keyboard asks for — so a forced run ("Run now") can find
        // it; the scheduled cycles drop it again with `Plan::without_actions`.
        let apps = self
            .runnable()?
            .into_iter()
            .filter(|status| !status.self_service)
            .map(|status| PlannedApp {
                open: running_apps::is_open(&status),
                application_name: status.application_name,
                latest_version: status.latest_version,
                action: status.action,
            })
            .collect();

        // A scheduled cycle asks only about an update that may restart; see `queue::PLAN_RESTARTING_UPDATES_ONLY`.
        let pending = |status: os_update::OsUpdateStatus| if restarting_updates_only { status.may_restart() } else { status.available };
        let os_update_available = os_update::check().map(pending).unwrap_or_else(|err| {
            logging::warn(&format!("could not check for Windows updates: {err:#}"));
            false
        });

        Ok(Plan { apps, os_update_available })
    }

    /// Asks the server what an administrator has forced against this host, and consumes it in the
    /// same call — see `forced_patch_run::collect`. The service is the half that can ask: the tray
    /// holds no mutual-TLS identity, so it relays this through the queue exactly as it does a plan.
    ///
    /// Nothing is *run* here. The answer is a list of names, and the tray turns it into an ordinary
    /// `AppPatch` request per application, which comes straight back to `patch_application` above —
    /// where the work list is re-fetched from the server and every signature re-verified. That is
    /// what keeps a forced run an urgency override rather than a trust override.
    fn note_tray_forced_poll(&mut self) {
        self.last_tray_forced_poll = now_epoch();
    }

    fn forced_patch_runs(&mut self) -> Result<Vec<ForcedPatchRun>> {
        self.ensure_identity();

        // Empty rather than an error, and that distinction is the difference between a quiet log
        // and a line a minute. This is polled once per scheduler tick for the life of the tray
        // process, so a host that has not enrolled yet — or has just been un-enrolled — would
        // otherwise write a 403 into the log sixty times an hour saying nothing an administrator
        // can act on. There is genuinely nothing forced against a host the server does not know.
        if self.identity.is_none() {
            return Ok(Vec::new());
        }

        let runs = forced_patch_run::collect(&self.client, &self.config, &self.serial_number)?;
        // Patch now for the host (the run named "Windows") also lifts the feature upgrade's three-day retry pause: an
        // administrator asking for the PC's Windows updates now asks for its upgrade too. Here, where both the tray's poll
        // and the unattended one collect it, and in the service, which owns the state file. Only the pause: the upgrade
        // still waits for everything else `feature_update::decide` and its host checks wait for.
        if feature_update_requested(&runs) {
            os_update::clear_loop_hold();
        }
        if feature_update_requested(&runs) && crate::feature_update::lift_retry_pause() {
            self.feature_update_now = true;
        }
        Ok(runs)
    }

    /// Runs one application's upgrade.
    ///
    /// The work list is re-fetched from the server here rather than trusted from the request, which
    /// is the property that makes the queue safe: the request named an application, and everything
    /// actually executed — the script, its signature, the identifier it's addressed by — comes from
    /// the server and is verified against the pinned artifact-signing key. A request that names an
    /// application with no signed, patchable upgrade path simply fails. See `queue`.
    ///
    /// A software title's action row is accepted as well as an upgrade, which is all "Run now" and
    /// a click in the "Install Software" submenu needed on this side: both arrive as this same
    /// request, and `upgrade::is_actionable` verifies the action and its secrets like the script.
    fn patch_application(&mut self, application_name: &str) -> Result<()> {
        // The one place an application's script runs, for the tray's forced run as for the rest. See `keep_awake`.
        let _awake = crate::keep_awake::KeepAwake::acquire();
        self.ensure_identity();
        let identity = self.identity.as_ref().context("this agent has not enrolled an identity yet")?;

        let statuses = upgrade::fetch_upgrade_statuses(&self.client, &self.config, &self.serial_number)?;
        let status = upgrade::find_runnable(&statuses, application_name, identity)
            .cloned()
            .with_context(|| format!("'{application_name}' has no signed, patchable upgrade path or software title"))?;

        logging::info(&format!("attempting to patch {} (method {:?})", status.application_name, status.method));
        if let Err(err) = upgrade::patch_one(&status, identity) {
            // Reported from here rather than by the tray process, for the same reason the success
            // below is: this is the one place a script actually runs, and the only side holding the
            // identity every agent-only route requires. The tray merely relays the verdict through
            // `queue`, so a failure is recorded exactly once.
            //
            // Note what sits *above* this line and so is never reported: no enrolled identity, and
            // an application with no signed, patchable upgrade path. Those are configuration
            // problems rather than bugs in a script, and the Failed Updates screen exists for the
            // ones a human or the AI can fix.
            let outcome = Err(err);
            upgrade::report_outcome(&self.client, &self.config, &self.serial_number, &status, &outcome);
            return outcome;
        }
        logging::info(&format!("patched {} successfully", status.application_name));
        upgrade::report_outcome(&self.client, &self.config, &self.serial_number, &status, &Ok(()));

        // An install or an uninstall changes what is on this machine, so the server is told now
        // rather than at the next hourly check-in — the same as `upgrade::act_on_assigned` does.
        if status.is_action() {
            if let Err(err) = self.report_inventory() {
                logging::warn(&format!("could not re-report the inventory after {}: {err:#}", status.application_name));
            }
        }

        Ok(())
    }

    fn restart_host(&mut self, delay_seconds: u64) -> Result<()> {
        // The service answers `queue::RequestKind::Restart` (a forced run's restart, decided by `queue::restart_decision`).
        os_update::restart(delay_seconds, os_update::Origin::Policy)
    }

    /// Every session on the host, read from session 0 — the service is the one place that can see
    /// them all, which is why the restart decision is made here and not by the tray that asked.
    fn logged_on_sessions(&mut self) -> Result<Vec<crate::presence::LogonState>> {
        crate::presence::logged_on_sessions()
    }

    fn install_os_updates(&mut self) -> Result<os_update::InstallOutcome> {
        // Every Windows install passes through here: the tray's forced run, the unattended ones and the server patch run.
        let _awake = crate::keep_awake::KeepAwake::acquire();
        // Once for this install; fail open to the normal order. See `priority_updates`.
        priority_updates::refresh(&self.client, &self.config);
        let outcome = match os_update::install() {
            Ok(outcome) => outcome,
            // Nothing ran, so there is no failure to report: the install after the restart takes the update.
            Err(err) if os_update::is_restart_refusal(&err) => {
                logging::info(&format!("Windows updates were not installed: {err:#}"));
                return Err(err);
            }
            Err(err) => {
                // Reported from here, the one place the install runs, so the admin UI can say why a
                // host is not updating rather than showing it as merely waiting. See
                // `os_update::report_failed`.
                os_update::report_failed(&self.client, &self.config, &self.serial_number, &err);
                return Err(err);
            }
        };
        // Reported from here, not from the tray process, for the same reason the patch result above
        // is: this is the side holding the identity every agent-only route requires.
        os_update::report_patched(&self.client, &self.config, &self.serial_number, outcome.reboot_required);
        Ok(outcome)
    }

    /// Answers a [`queue::RequestKind::CheckIn`]: the same check-in `run_loop` runs on the hour,
    /// brought forward. `run_loop` leaves its own next wake-up where it was — an extra check-in at
    /// the hour costs two requests and nothing else, and the tray's "Next check-in" line predicts
    /// that hourly firing rather than this one.
    fn check_in(&mut self) -> Result<String> {
        Agent::check_in(self, CheckInTrigger::Requested)?;
        Ok(format!("checked in as {} (agent {})", self.serial_number, env!("CARGO_PKG_VERSION")))
    }
}

/// Combines the uninstall-registry scan with the package managers'. A winget- or Chocolatey-managed
/// application also has an uninstall-registry entry, so the registry scan is told which keys the
/// managers already account for (`managed_keys`) and skips those, keeping the manager-tagged entry
/// as the single source of truth for that application rather than also reporting it as a separate,
/// unmanaged one. Any remaining exact duplicates are still
/// deduplicated, since the backend rejects duplicate (host, name, version) rows in a single report.
///
/// Structurally identical to the macOS agent's `collect_installed_applications`, with winget and
/// Chocolatey in Homebrew's place.
pub fn collect_installed_applications() -> Vec<InstalledApp> {
    collect_application_inventory(None).apps
}

fn collect_application_inventory(profile_cache: Option<&mut system_info::ProfileCache>) -> system_info::ProgramInventory {
    use std::collections::HashSet;

    let managers = system_info::scan_package_managers();

    let mut seen = HashSet::new();
    let mut report = system_info::scan_program_inventory(&managers.managed_keys, profile_cache);
    let mut apps: Vec<InstalledApp> = report.apps.into_iter()
        .chain(managers.apps)
        .chain(system_info::scan_microsoft_store())
        .filter(|app| seen.insert(app.clone()))
        .collect();
    let (msix, families) = msix_inventory::scan();
    apps.extend(msix_rows_not_already_reported(&apps, msix));
    if let Some(families) = families {
        report.windows_packages = families.bind(&apps);
    }
    report.apps = apps;
    report
}

/// The MSIX rows (`msix_inventory`, IP-1179) whose name no other source has already reported, ignoring case. The
/// registry, winget and the Store row each know their own applications better, and the server refuses a report that
/// carries one name twice at one version, so a name already present stays with the row that has it.
fn msix_rows_not_already_reported(reported: &[InstalledApp], msix: Vec<InstalledApp>) -> Vec<InstalledApp> {
    let names: std::collections::HashSet<String> = reported.iter().map(|app| app.name.trim().to_lowercase()).collect();
    msix.into_iter().filter(|app| !names.contains(&app.name.trim().to_lowercase())).collect()
}

/// A GET that survives the moment of packet loss a POST already survives.
///
/// `post_with_retry` has retried since this agent was written, so an intermittently lossy path to
/// the server is invisible on every POST — enrollment, inventory, patch results — and was fatal on
/// every GET, each of which had exactly one attempt. On one host that cost a whole patch cycle to a
/// bad minute: `upgrade::fetch_upgrade_statuses` is called once per application, deliberately, so
/// five applications in a row each spent the client's full timeout and reported "operation timed
/// out". The same link on the same evening is what `remote_control`'s session-socket retry exists
/// for; this is the third place the asymmetry showed up, and the two halves now sit together so a
/// fourth is harder to write.
///
/// The response is returned whatever its status. Every caller already tells a rejection apart from
/// a failure to reach the server, and a 4xx is not going to fix itself on retry.
pub fn get_with_retry(
    description: &str,
    build: impl Fn() -> reqwest::blocking::RequestBuilder,
) -> Result<reqwest::blocking::Response> {
    let mut last_error = None;

    for attempt in 1..=GET_ATTEMPTS {
        match build().timeout(GET_ATTEMPT_TIMEOUT).send() {
            Ok(response) => return Ok(response),
            Err(err) => {
                // {err:#} for the cause chain, the same reason post_with_retry does it.
                logging::warn(&format!("attempt {attempt}/{GET_ATTEMPTS} to fetch {description} failed: {err:#}"));
                last_error = Some(err);
            }
        }

        if attempt < GET_ATTEMPTS {
            std::thread::sleep(GET_RETRY_DELAY);
        }
    }

    Err(anyhow::anyhow!(
        "could not fetch {description} after {GET_ATTEMPTS} attempts: {}",
        last_error.map(|err| err.to_string()).unwrap_or_default()
    ))
}

pub fn post_with_retry<T: Serialize, R: serde::de::DeserializeOwned>(client: &reqwest::blocking::Client, url: &str, body: &T) -> Result<R> {
    post_with_attempts(client, url, body, MAX_ATTEMPTS)
}

/// `post_with_retry` with its own number of attempts: one, for a check-in sent to a second address (`api_address`),
/// which should say quickly whether that address works rather than spend the whole backoff finding out.
fn post_with_attempts<T: Serialize, R: serde::de::DeserializeOwned>(
    client: &reqwest::blocking::Client,
    url: &str,
    body: &T,
    attempts: u32,
) -> Result<R> {
    let mut backoff = INITIAL_BACKOFF;
    let mut last_error = None;

    for attempt in 1..=attempts {
        match client.post(url).json(body).send() {
            Ok(response) if response.status().is_success() => {
                let status = response.status();
                let body = response.text().unwrap_or_default();
                logging::info(&format!("POST {url} succeeded (HTTP {status}): {body}"));
                return serde_json::from_str(&body).context("could not parse response body");
            }
            Ok(response) => {
                let status = response.status();
                let body = response.text().unwrap_or_default();
                // A 4xx is not going to fix itself on retry (bad payload, validation failure); fail
                // fast instead of burning the retry budget.
                anyhow::bail!("request rejected (HTTP {status}): {body}");
            }
            Err(err) => {
                // {err:#}, not {err}: anyhow's plain Display prints only the outermost
                // message, and reqwest's outermost message for any connection failure is the
                // bare "error sending request for url (...)" — identical whether the host is
                // unreachable, the TLS handshake was rejected, or DNS failed. The cause chain is
                // where "invalid peer certificate: UnknownIssuer" lives, and without it a server
                // presenting an untrusted certificate is indistinguishable in this log from a
                // network outage. That cost real time to diagnose once; don't drop the `#`.
                logging::warn(&format!("attempt {attempt}/{attempts} to {url} failed: {err:#}"));
                last_error = Some(err);
            }
        }

        if attempt < attempts {
            std::thread::sleep(backoff);
            backoff *= 2;
        }
    }

    Err(anyhow::anyhow!(
        "failed after {attempts} attempts: {}",
        last_error.map(|e| e.to_string()).unwrap_or_default()
    ))
}

fn now_epoch() -> u64 {
    SystemTime::now().duration_since(UNIX_EPOCH).unwrap_or_default().as_secs()
}

/// The service's whole working life: check in immediately, then alternate between serving the queue
/// and checking in once an hour at this host's own assigned minute.
///
/// `shutdown` is set by the Service Control Manager handler (see `windows_service`); every wait in
/// here is short enough that a stop request is honoured promptly rather than after an hour.
pub fn run_loop(shutdown: Arc<AtomicBool>) {
    logging::init(&config::service_log_path());

    // First, so a standard user can no longer plant a file the service reads in its state directory
    // (the restart marker self-update believes, say). Every start, for hosts install.ps1 never re-ran on.
    identity::restrict_state_directory_permissions(&config::config_dir());

    // Anything left from before a restart or a reboot has an owner that is long gone; acting on it
    // would start an unannounced patch cycle with nothing showing progress.
    queue::discard_stale(&config::queue_dir());
    // In memory only, so a service restart forgets any install that would have authorised a restart
    // — see `queue::RestartAuthorisation`.
    let mut restart_authorisation = queue::RestartAuthorisation::default();
    // The first moment nothing can still be running the copy a previous self-update displaced — and
    // the proof that the restart that update was waiting for has happened.
    self_update::clean_up_previous_update();
    // On its own thread: it starts PowerShell, and nothing below should wait for that.
    std::thread::spawn(self_update::refresh_ui_task);

    let mut agent = match Agent::new() {
        Ok(agent) => agent,
        Err(err) => {
            // Nothing this service does is possible without an identifier for the host, and no
            // amount of retrying changes that — see `system_info::serial_number` for why this
            // refuses to invent one.
            logging::error(&format!("could not start the kintsugi-agent service: {err:#}"));
            return;
        }
    };

    logging::info(&format!(
        "kintsugi-agent service starting; api_base_url={} check_in_minute=:{:02}",
        Config::load().api_base_url,
        agent.check_in_minute()
    ));

    // Remote control gets a thread of its own, and it is the only standing outbound connection this
    // agent has. Everything else here is a request the service makes when it has something to say;
    // remote control is the one case where the *server* needs to reach the host, and an hourly
    // check-in cannot carry "somebody would like to see your screen now".
    //
    // Separate from this loop because it spends its life blocked on a pipe and then on sockets,
    // whereas this loop spends its life asleep on a two-second timer. Sharing one would mean a
    // session request waiting for the next tick, and a frame stream inside the queue's poll.
    {
        let remote_serial = agent.serial_number().to_string();
        let remote_shutdown = shutdown.clone();
        std::thread::spawn(move || crate::remote_control::run(remote_serial, remote_shutdown));
    }

    // Runs immediately at startup — the counterpart to the macOS LaunchDaemon's RunAtLoad, and what
    // makes a freshly installed agent appear in the fleet within seconds rather than within an hour.
    let mut next_check_in_at = now_epoch();
    let mut failures: usize = 0;
    // A minute after starting, as the tray's poller sleeps first.
    let mut next_forced_poll_at = now_epoch() + UNATTENDED_FORCED_POLL_INTERVAL;
    // The restart policy and the tray's prompt requests have a thread of their own, so a long check-in or patch
    // above cannot hold up a person's "I'm busy".
    // A restart loop guard that held on a build the PC has since moved off (an update installed while the service was down).
    os_update::clear_loop_hold_if_build_changed();
    restart_watch::spawn_worker(shutdown.clone());
    // Beside it: ends this process, for the service control manager to restart, if this loop stops moving for three
    // hours. Its restart actions are set after it starts. See `watchdog` (IP-1336).
    // The watchdog first, so a `sc.exe` that hangs is itself watched.
    crate::watchdog::spawn(shutdown.clone());
    crate::watchdog::ensure_failure_actions();
    // Readings run on threads of their own, one at a time, so nothing below waits for Windows' location service.
    let mut location_scheduler = crate::location::Scheduler::default();
    let location_worker = crate::location::Worker::default();

    while !shutdown.load(Ordering::SeqCst) {
        // Before the check-in, and `mark_pass` at the bottom: the gap between them is the loop's own pause, so a long
        // check-in is not mistaken for the PC sleeping.
        if !agent.was_removed() {
            agent.tick_location(&mut location_scheduler, &location_worker);
        }

        if now_epoch() >= next_check_in_at {
            let mut history = update_history::HourlyHistory::default();
            match agent.check_in_with_history(CheckInTrigger::Timer, Some((&mut history, &shutdown))) {
                Ok(()) => failures = 0,
                Err(err) => {
                    failures += 1;
                    logging::warn(&format!("check-in failed ({failures}): {err:#}"));
                }
            }
            // Whether or not the check-in succeeded, as on Linux: the pass fetches its own work
            // list, and a server that cannot be reached simply leaves it nothing to do.
            if !agent.was_removed() {
                // Off the policy the check-in just refreshed, so a change on the server reaches the registry within the hour.
                crate::windows_update_policy::tick();
                // Before the silent pass, so what it fetches can be installed in the same hour. Download
                // only, bounded to ten minutes, and skipped while a self-update waits for this service
                // to restart, like the pass. See `update_download`.
                if !config::self_update_restart_marker_path().exists() && !shutdown.load(Ordering::SeqCst) {
                    // First: it empties Windows Update's download folder and must not run beside an install of Windows,
                    // which the two ticks after it may start on threads of their own. See `disk_cleanup`.
                    agent.clean_up_disk_if_due();
                    // Kept standalone packages: a week old, or the drive low (IP-1182 review). See `update_repair`.
                    crate::update_repair::tidy_kept_packages();
                    agent.tick_repair_install();
                    agent.tick_battery_notice();
                    agent.tick_feature_update();
                    agent.predownload_windows_updates();
                    // After the pre-download, whose low-disk hold it reads: reserved storage off while short of space.
                    crate::reserved_storage::tick();
                    history.send_once(|| agent.report_update_history());
                }
                agent.report_security_agents();
                if !shutdown.load(Ordering::SeqCst) {
                    agent.install_missing_security_agent();
                }

                agent.update_browsers();
                agent.patch_shut_applications_silently(&|| !shutdown.load(Ordering::SeqCst));
                // After the silent pass, which may have installed the updates that need no restart already.
                agent.install_os_update_while_nobody_logged_on(&|| !shutdown.load(Ordering::SeqCst));
                // Last: on Windows Server everything above stands down, and this is the run the server asked for, which
                // may end in a restart. See `server_patch`.
                agent.run_server_patch(&|| !shutdown.load(Ordering::SeqCst));
            }

            next_check_in_at = now_epoch()
                + match retry_delay(failures) {
                    // The tray's "Next check-in" line does not move for these: it is computed from
                    // the persisted hourly minute (see checkin_schedule::next_check_in_epoch), which
                    // stays true — a retry is an extra attempt, not a rescheduling. Writing retry
                    // times into that file would make the line flap and would give a file documented
                    // as carrying nothing but a minute a second meaning.
                    Some(backoff) => {
                        logging::info(&format!("retrying the check-in in {backoff}s rather than waiting for the next scheduled time"));
                        backoff
                    }
                    // Either it succeeded, or the short retries are spent and something is wrong
                    // that retrying every few minutes will not fix.
                    None => checkin_schedule::seconds_until(now_epoch(), agent.check_in_minute()),
                };
        }

        let polled = now_epoch() >= next_forced_poll_at;
        if polled {
            if !agent.was_removed() {
                agent.run_forced_patch_runs_unattended(&|| !shutdown.load(Ordering::SeqCst));
            }
            next_forced_poll_at = now_epoch() + UNATTENDED_FORCED_POLL_INTERVAL;
        }

        queue::process_queue(&config::queue_dir(), &mut agent, &mut restart_authorisation);

        // After both places a Patch now is collected (the unattended poll above, the tray's through the queue), and under
        // the hourly tick's own conditions: not while a self-update waits for this service to restart, nor when stopping.
        if !agent.was_removed() && !config::self_update_restart_marker_path().exists() && !shutdown.load(Ordering::SeqCst) {
            agent.tick_feature_update_if_lifted();
            if polled && !crate::repair_install::busy() && agent.inventory_recovery.due(
                now_epoch(), next_check_in_at,
                || crate::presence::logged_on_sessions().is_ok_and(|sessions| !sessions.is_empty()),
                system_info::operating_system_build,
            ) {
                logging::info("rechecking application inventory after a partial scan or sign-in");
                if let Err(err) = agent.report_inventory() {
                    logging::warn(&format!("could not refresh the application inventory: {err:#}"));
                }
            }
        }

        // After the queue rather than only after the hourly check-in: a queue-triggered check-in
        // (see `RequestHandler::check_in`) can learn of a removal too. A drain against the directory
        // `self_removal` has just deleted is a no-op, so nothing is lost by checking once, here.
        if agent.was_removed() {
            logging::info("this host has been removed; the service is stopping");
            restart_watch::stop();
            return;
        }

        location_scheduler.mark_pass(now_epoch());
        crate::watchdog::mark_pass(now_epoch() as i64);
        std::thread::sleep(QUEUE_POLL_INTERVAL);
    }

    logging::info("kintsugi-agent service stopping");
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn incomplete_inventory_and_sign_in_recover_once_without_replaying_the_check_in() {
        let build = || Some("26100.1234".to_owned());
        let mut partial = InventoryRecovery::registered(10, build());
        partial.reported(20, false, false);
        assert!(!partial.due(319, 2000, || false, build));
        assert!(partial.due(320, 2000, || false, build));
        partial.reported(350, false, true);
        assert!(!partial.due(800, 2000, || true, build));
        let mut signed_out = InventoryRecovery::registered(10, build());
        signed_out.reported(20, true, true);
        assert!(!signed_out.due(100, 2000, || false, build));
        assert!(signed_out.due(160, 2000, || true, build));
        assert!(!signed_out.due(220, 2000, || true, build));
    }

    #[test]
    fn recovery_never_reuses_an_old_registration_or_races_the_next_check_in() {
        let build = || Some("26100.1234".to_owned());
        let mut recovery = InventoryRecovery::registered(100, build());
        recovery.reported(150, false, true);
        assert!(!recovery.due(90, 4000, || true, build));
        assert!(!recovery.due(3700, 5000, || true, build));
        assert!(!recovery.due(460, 750, || true, build));
        assert!(!recovery.due(500, 4000, || true, || Some("26100.1235".into())));
        assert!(!recovery.due(560, 4000, || true, build));
        let mut recovered = InventoryRecovery::registered(100, build());
        recovered.reported(120, false, true);
        recovered.reported(140, true, false);
        assert!(!recovered.due(500, 4000, || panic!(), || panic!()));
    }

    #[test]
    fn a_cold_inventory_omits_profile_history_without_certifying_signed_out_profiles() {
        let request = RegisterApplicationsRequest {
            serial_number: "test-host".into(),
            applications: Vec::new(),
            additional_versions: Vec::new(),
            publishers: Vec::new(),
            windows_packages: None,
            inventory_complete: true,
            all_profiles_scanned: false,
            recent_profiles: None,
        };
        assert_eq!(serde_json::to_value(request).unwrap(), serde_json::json!({
            "serialNumber": "test-host", "applications": [], "additionalApplicationVersions": [],
            "applicationInventoryComplete": true, "allUserProfilesScanned": false
        }));
    }

    #[test]
    fn a_successful_check_in_waits_for_the_hourly_minute() {
        // Not the first backoff: `0 - 1` must fall outside the array rather than wrap onto its last
        // entry, or every success would schedule the next check-in 15 minutes out.
        assert_eq!(retry_delay(0), None);
    }

    #[test]
    fn consecutive_failures_back_off_and_then_stop_retrying() {
        assert_eq!(retry_delay(1), Some(2 * 60));
        assert_eq!(retry_delay(2), Some(5 * 60));
        assert_eq!(retry_delay(3), Some(15 * 60));
        // Bounded on purpose - see CHECK_IN_RETRY_BACKOFF. A host that cannot reach the server at
        // all settles into the hourly rhythm rather than logging every few minutes forever.
        assert_eq!(retry_delay(4), None);
        assert_eq!(retry_delay(400), None);
    }

    /// IP-1179: an MSIX row whose name another source already reported is dropped, ignoring case, so one name
    /// never reaches the server twice; every other MSIX row is added.
    #[test]
    fn an_msix_row_is_added_only_when_no_other_source_has_its_name() {
        let app = |name: &str, version: &str| InstalledApp {
            name: name.to_string(),
            version: version.to_string(),
            package_manager: None,
            application_identifier: None,
            available_version: None,
            update_available: None,
            per_user_only: None,
        };
        let reported = [app("Claude", "1.0.0"), app("Mozilla Firefox", "153.0")];
        let msix = vec![app("claude", "1.0.0.0"), app("OpenAI.Codex", "26.1201.5006.0")];
        let added = msix_rows_not_already_reported(&reported, msix);
        let names: Vec<&str> = added.iter().map(|app| app.name.as_str()).collect();
        assert_eq!(names, ["OpenAI.Codex"]);
    }

    /// The whole inventory as the check-in uploads it, printed as JSON. Ignored: it runs winget and PowerShell. Run it
    /// as SYSTEM (a one-off scheduled task) to see what the service would send:
    /// `<test exe> --ignored --exact service::tests::real_inventory_as_the_check_in_sends_it --nocapture`.
    #[cfg(windows)]
    #[test]
    #[ignore]
    fn real_inventory_as_the_check_in_sends_it() {
        let apps = collect_installed_applications();
        println!("{}", serde_json::to_string_pretty(&apps).expect("the inventory serialises"));
    }

    /// IP-994: `trayRunning` is left off when there is nothing to say, so the server keeps its last
    /// answer, and the NinjaOne file holds the two words its script compares.
    #[test]
    fn the_tray_state_is_sent_only_when_known() {
        let request = |tray_running| RegisterHostRequest {
            hostname: "h".to_string(),
            serial_number: "S1".to_string(),
            check_in_minute: 7,
            operating_system: None,
            ip_address: None,
            operating_system_update_available: None,
            operating_system_latest_version: None,
            agent_version: "0.0.0",
            operating_system_version_id: None,
            logged_in_user: None,
            windows_update_state: None,
            tray_running,
            windows_update: Default::default(),
            restart_required: None,
            restart_because: None,
            disk_encryption: None,
            hardware_inventory: None,
            is_server: None,
            server_run_finished_utc: None,
            last_boot_utc: None,
        };
        let json = |tray_running| serde_json::to_value(request(tray_running)).unwrap();

        assert_eq!(json(Some(false))["trayRunning"], serde_json::json!(false));
        assert_eq!(json(Some(true))["trayRunning"], serde_json::json!(true));
        assert!(json(None).get("trayRunning").is_none());
        assert_eq!((tray_status_text(true), tray_status_text(false)), ("running", "missing"));
    }

    /// The restart state rides on every check-in under the Linux agent's own field names, and is left off
    /// only when it is not known (an older agent, a test), which the server reads as "change nothing".
    #[test]
    fn the_restart_state_is_sent_under_the_servers_field_names() {
        let request = |restart_required, restart_because: Option<&str>| RegisterHostRequest {
            hostname: "h".to_string(),
            serial_number: "S1".to_string(),
            check_in_minute: 7,
            operating_system: None,
            ip_address: None,
            operating_system_update_available: None,
            operating_system_latest_version: None,
            agent_version: "0.0.0",
            operating_system_version_id: None,
            logged_in_user: None,
            windows_update_state: None,
            tray_running: None,
            windows_update: Default::default(),
            restart_required,
            restart_because: restart_because.map(str::to_string),
            disk_encryption: None,
            hardware_inventory: None,
            is_server: None,
            server_run_finished_utc: None,
            last_boot_utc: None,
        };

        let needed = serde_json::to_value(request(Some(true), Some("Windows Update is waiting for a restart"))).unwrap();
        assert_eq!(needed["restartRequired"], serde_json::json!(true));
        assert_eq!(needed["restartBecause"], serde_json::json!("Windows Update is waiting for a restart"));

        let restarted = serde_json::to_value(request(Some(false), None)).unwrap();
        assert_eq!(restarted["restartRequired"], serde_json::json!(false), "an explicit false is how the server learns of the restart");
        assert!(restarted.get("restartBecause").is_none());

        let unknown = serde_json::to_value(request(None, None)).unwrap();
        assert!(unknown.get("restartRequired").is_none());
    }

    /// `diskEncryption` goes out under the server's name, and is left off only by a request built
    /// without it (an older agent), which the server reads as "keep the last answer".
    #[test]
    fn the_disk_encryption_state_is_sent_under_the_servers_field_name() {
        let request = |disk_encryption: Option<&str>| RegisterHostRequest {
            hostname: "h".to_string(),
            serial_number: "S1".to_string(),
            check_in_minute: 7,
            operating_system: None,
            ip_address: None,
            operating_system_update_available: None,
            operating_system_latest_version: None,
            agent_version: "0.0.0",
            operating_system_version_id: None,
            logged_in_user: None,
            windows_update_state: None,
            tray_running: None,
            windows_update: Default::default(),
            restart_required: None,
            restart_because: None,
            disk_encryption: disk_encryption.map(str::to_string),
            hardware_inventory: None,
            is_server: None,
            server_run_finished_utc: None,
            last_boot_utc: None,
        };
        let json = |disk_encryption| serde_json::to_value(request(disk_encryption)).unwrap();

        assert_eq!(json(Some("suspended"))["diskEncryption"], serde_json::json!("suspended"));
        assert_eq!(json(Some("unknown"))["diskEncryption"], serde_json::json!("unknown"));
        assert!(json(None).get("diskEncryption").is_none());
    }

    /// `hardwareInventory` goes out under the server's name (`CreateHostCommand.HardwareInventory`), and a check-in that is
    /// not sending one leaves the key off, which the server reads as "keep what is held".
    #[test]
    fn the_hardware_inventory_is_sent_under_the_servers_field_name() {
        let request = |inventory: Option<crate::hardware_inventory::HardwareInventory>| RegisterHostRequest {
            hostname: "h".to_string(),
            serial_number: "S1".to_string(),
            check_in_minute: 7,
            operating_system: None,
            ip_address: None,
            operating_system_update_available: None,
            operating_system_latest_version: None,
            agent_version: "0.0.0",
            operating_system_version_id: None,
            logged_in_user: None,
            windows_update_state: None,
            tray_running: None,
            windows_update: Default::default(),
            restart_required: None,
            restart_because: None,
            disk_encryption: None,
            hardware_inventory: inventory,
            is_server: None,
            server_run_finished_utc: None,
            last_boot_utc: None,
        };
        let inventory = crate::hardware_inventory::HardwareInventory { monitors: Some(Vec::new()), ..Default::default() };
        let json = serde_json::to_value(request(Some(inventory))).unwrap();
        assert_eq!(json["hardwareInventory"], serde_json::json!({ "monitors": [] }));
        assert!(serde_json::to_value(request(None)).unwrap().get("hardwareInventory").is_none());
    }

    /// IP-1128: the server's own field name, sent both ways, and left off when the read failed.
    #[test]
    fn whether_this_is_a_server_is_sent_as_is_server() {
        let request = |is_server| RegisterHostRequest {
            hostname: "h".to_string(),
            serial_number: "S1".to_string(),
            check_in_minute: 7,
            operating_system: None,
            ip_address: None,
            operating_system_update_available: None,
            operating_system_latest_version: None,
            agent_version: "0.0.0",
            operating_system_version_id: None,
            logged_in_user: None,
            windows_update_state: None,
            tray_running: None,
            windows_update: Default::default(),
            restart_required: None,
            restart_because: None,
            disk_encryption: None,
            is_server,
            server_run_finished_utc: None,
            last_boot_utc: None,
            hardware_inventory: None,
        };
        assert_eq!(serde_json::to_value(request(Some(true))).unwrap()["isServer"], serde_json::json!(true));
        assert_eq!(serde_json::to_value(request(Some(false))).unwrap()["isServer"], serde_json::json!(false));
        // A ProductType that could not be read: omitted, so the server keeps the role it has.
        assert!(serde_json::to_value(request(None)).unwrap().get("isServer").is_none());
    }

    /// IP-1131: the finish time and the boot time go out under `CreateHostCommand`'s names, and each is omitted when
    /// there is nothing to say, which the server reads as "keep what is stored".
    #[test]
    fn the_run_finish_and_the_boot_time_are_sent_under_the_servers_names_and_omitted_when_unknown() {
        let request = |finished: Option<&str>, booted: Option<&str>| RegisterHostRequest {
            hostname: "h".to_string(),
            serial_number: "S1".to_string(),
            check_in_minute: 7,
            operating_system: None,
            ip_address: None,
            operating_system_update_available: None,
            operating_system_latest_version: None,
            agent_version: "0.0.0",
            operating_system_version_id: None,
            logged_in_user: None,
            windows_update_state: None,
            tray_running: None,
            windows_update: Default::default(),
            restart_required: None,
            restart_because: None,
            disk_encryption: None,
            is_server: Some(true),
            server_run_finished_utc: finished.map(str::to_string),
            last_boot_utc: booted.map(str::to_string),
            hardware_inventory: None,
        };
        let sent = serde_json::to_value(request(Some("2026-12-10T06:00:00Z"), Some("2026-12-10T06:02:00Z"))).unwrap();
        assert_eq!(sent["serverRunFinishedUtc"], serde_json::json!("2026-12-10T06:00:00Z"));
        assert_eq!(sent["lastBootUtc"], serde_json::json!("2026-12-10T06:02:00Z"));
        let omitted = serde_json::to_value(request(None, None)).unwrap();
        assert!(omitted.get("serverRunFinishedUtc").is_none());
        assert!(omitted.get("lastBootUtc").is_none());
    }

    /// `serverPatching` is read at the top level of the check-in answer, where `CheckInAnswerShapeTests` pins it, and an
    /// answer without it (an end-user device's, or an older server's) starts no run.
    #[test]
    fn server_patching_is_read_at_the_top_level_and_absent_means_no_run() {
        let server: RegisterHostResponse =
            serde_json::from_str(r#"{"host":{"inMaintenance":false},"serverPatching":{"mode":"Anytime","patchNow":true}}"#).unwrap();
        assert!(crate::server_patch::should_run(true, server.server_patching.as_ref()));
        assert!(!crate::server_patch::should_run(false, server.server_patching.as_ref()), "a PC ignores it");
        let pc: RegisterHostResponse = serde_json::from_str(r#"{"host":{"inMaintenance":false},"serverPatching":null}"#).unwrap();
        assert!(!crate::server_patch::should_run(true, pc.server_patching.as_ref()));
        let older: RegisterHostResponse = serde_json::from_str(r#"{"host":{}}"#).unwrap();
        assert!(!crate::server_patch::should_run(true, older.server_patching.as_ref()));
    }

    #[test]
    fn a_server_run_keeps_the_services_other_guards() {
        let clear = ServerRunInputs { has_identity: true, ..Default::default() };
        assert_eq!(server_run_hold(&clear), None);
        for held in [
            ServerRunInputs { has_identity: false, ..clear.clone() },
            ServerRunInputs { in_maintenance: true, ..clear.clone() },
            ServerRunInputs { self_update_waiting: true, ..clear.clone() },
            ServerRunInputs { shutting_down: true, ..clear.clone() },
            ServerRunInputs { restart_under_way: true, ..clear.clone() },
            ServerRunInputs { wusa_running: true, ..clear.clone() },
        ] {
            assert!(server_run_hold(&held).is_some(), "{held:?}");
        }
    }

    /// IP-1128: a server's silent pass returns before anything, and does not even look for a waiting self-update.
    #[test]
    fn the_silent_pass_does_nothing_on_a_server() {
        assert!(matches!(silent_pass_hold(true, true, || panic!("looked further on a server")), SilentPassHold::Skip(_)));
        assert_eq!(silent_pass_hold(false, true, || false), SilentPassHold::Quiet);
    }

    /// The unchanged path: on a PC the pass runs exactly when it did before IP-1128.
    #[test]
    fn the_silent_pass_on_a_pc_is_unchanged() {
        assert_eq!(silent_pass_hold(true, false, || false), SilentPassHold::Run);
        assert_eq!(silent_pass_hold(false, false, || false), SilentPassHold::Quiet);
        assert!(matches!(silent_pass_hold(true, false, || true), SilentPassHold::Skip(_)));
    }

    /// IP-1334: REPAIRED recorded on this tick means the pending Windows updates are installed now, wherever the silent pass would
    /// run; nothing else does, and nothing the pass holds back does.
    #[test]
    fn a_repair_recorded_as_repaired_installs_the_updates_now() {
        assert!(install_straight_after_repair(true, &SilentPassHold::Run, false));
        assert!(!install_straight_after_repair(false, &SilentPassHold::Run, false), "no repair settled this tick");
        assert!(!install_straight_after_repair(true, &SilentPassHold::Quiet, false), "no identity");
        assert!(!install_straight_after_repair(true, &SilentPassHold::Skip("a server"), false), "held like the pass");
        assert!(!install_straight_after_repair(true, &SilentPassHold::Run, true), "maintenance mode");
    }

    fn empty_pc_with_an_update() -> UnattendedOsInputs {
        UnattendedOsInputs {
            waiting: true,
            nobody_logged_on: true,
            in_maintenance: false,
            is_server: false,
            self_update_waiting: false,
            has_identity: true,
            feature_upgrade_running: false,
            last_failed: None,
            now: 1_000_000,
        }
    }

    #[test]
    fn a_waiting_update_on_a_pc_nobody_is_logged_on_to_is_installed() {
        assert_eq!(unattended_os(&empty_pc_with_an_update()), UnattendedOs::Install);
    }

    #[test]
    fn nothing_waiting_or_somebody_logged_on_is_left_quietly() {
        assert_eq!(unattended_os(&UnattendedOsInputs { waiting: false, ..empty_pc_with_an_update() }), UnattendedOs::Quiet);
        assert_eq!(unattended_os(&UnattendedOsInputs { nobody_logged_on: false, ..empty_pc_with_an_update() }), UnattendedOs::Quiet);
    }

    #[test]
    fn maintenance_a_server_a_pending_self_update_and_no_identity_each_hold_it() {
        for held in [
            UnattendedOsInputs { in_maintenance: true, ..empty_pc_with_an_update() },
            UnattendedOsInputs { is_server: true, ..empty_pc_with_an_update() },
            UnattendedOsInputs { self_update_waiting: true, ..empty_pc_with_an_update() },
            UnattendedOsInputs { has_identity: false, ..empty_pc_with_an_update() },
            UnattendedOsInputs { feature_upgrade_running: true, ..empty_pc_with_an_update() },
        ] {
            assert!(matches!(unattended_os(&held), UnattendedOs::Skip(_)), "{held:?}");
        }
    }

    #[test]
    fn a_failure_waits_a_day_and_then_it_is_tried_again() {
        let now = empty_pc_with_an_update().now;
        let failed = |ago: u64| UnattendedOsInputs { last_failed: Some(now - ago), ..empty_pc_with_an_update() };
        assert!(matches!(unattended_os(&failed(3600)), UnattendedOs::Skip(_)));
        assert!(matches!(unattended_os(&failed(UNATTENDED_OS_RETRY_SECS - 1)), UnattendedOs::Skip(_)));
        assert_eq!(unattended_os(&failed(UNATTENDED_OS_RETRY_SECS)), UnattendedOs::Install);
    }

    #[test]
    fn the_unattended_state_round_trips_and_an_unreadable_file_is_a_clean_start() {
        let dir = std::env::temp_dir().join(format!("kintsugi-unattended-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        let path = dir.join("unattended-os-update.json");
        UnattendedOsState { last_failed: Some(42) }.save(&path);
        assert_eq!(UnattendedOsState::load(&path), UnattendedOsState { last_failed: Some(42) });
        std::fs::write(&path, "not json").unwrap();
        assert_eq!(UnattendedOsState::load(&path), UnattendedOsState::default());
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn maintenance_is_read_from_the_host_in_the_check_in_answer_and_absent_is_not_in_maintenance() {
        let held: RegisterHostResponse = serde_json::from_str(r#"{"host":{"id":"x","inMaintenance":true},"wasCreated":false}"#).unwrap();
        assert!(held.host.is_some_and(|host| host.in_maintenance));
        let older: RegisterHostResponse = serde_json::from_str(r#"{"host":{"id":"x"},"wasCreated":false}"#).unwrap();
        assert!(!older.host.unwrap().in_maintenance);
        let bare: RegisterHostResponse = serde_json::from_str(r#"{"wasCreated":true}"#).unwrap();
        assert!(bare.host.is_none());
    }

    #[test]
    fn a_build_no_longer_serviced_is_the_servers_word_and_absent_is_serviced() {
        let unserviced: RegisterHostResponse = serde_json::from_str(r#"{"host":{"id":"x","windowsNoLongerServiced":true},"wasCreated":false}"#).unwrap();
        assert!(unserviced.host.unwrap().windows_no_longer_serviced);
        let older: RegisterHostResponse = serde_json::from_str(r#"{"host":{"id":"x"},"wasCreated":false}"#).unwrap();
        assert!(!older.host.unwrap().windows_no_longer_serviced);
    }

    #[test]
    fn the_service_collects_forced_runs_only_when_nobody_at_all_is_logged_on() {
        use crate::presence::LogonState;
        assert!(nobody_logged_on(&Ok(vec![])));
        // Locked or disconnected is somebody: their tray polls, and owns the warning.
        assert!(!nobody_logged_on(&Ok(vec![LogonState::Away])));
        assert!(!nobody_logged_on(&Ok(vec![LogonState::AtTheDesk])));
        assert!(!nobody_logged_on(&Err(anyhow::anyhow!("WTSEnumerateSessionsW failed"))));
    }

    #[test]
    fn the_service_claims_a_forced_run_only_when_nobody_is_there_or_the_tray_has_gone_silent() {
        use crate::presence::LogonState::{Away, AtTheDesk};
        let now = 1_000_000;
        let started = now - 10_000;
        // Nobody signed in: as before, whatever the tray did.
        assert_eq!(service_may_claim(&Ok(vec![]), now, now), Some(ClaimCase::NobodyLoggedOn));
        // Everyone away and the tray silent for 180 s exactly, and for longer (the PC slept).
        assert_eq!(service_may_claim(&Ok(vec![Away]), now, now - 180), Some(ClaimCase::EveryoneAway { tray_silent_secs: 180 }));
        assert_eq!(service_may_claim(&Ok(vec![Away, Away]), now, started), Some(ClaimCase::EveryoneAway { tray_silent_secs: 10_000 }));
        // The tray polled 60 s ago, or 179 s ago: it is alive and owns the run, and a second claim would run it twice.
        assert_eq!(service_may_claim(&Ok(vec![Away]), now, now - 60), None);
        assert_eq!(service_may_claim(&Ok(vec![Away]), now, now - 179), None);
        // Somebody at the desk needs the warning only the tray gives: never, however silent the tray is.
        assert_eq!(service_may_claim(&Ok(vec![AtTheDesk]), now, started), None);
        assert_eq!(service_may_claim(&Ok(vec![Away, AtTheDesk]), now, started), None);
        // Sessions that cannot be read count as somebody.
        assert_eq!(service_may_claim(&Err(anyhow::anyhow!("WTSEnumerateSessionsW failed")), now, started), None);
    }

    #[test]
    fn a_service_that_has_just_started_leaves_the_tray_three_minutes_to_poll() {
        use crate::presence::LogonState::Away;
        // `Agent::new` starts the clock at the service's start.
        let start = 5_000_000;
        assert_eq!(service_may_claim(&Ok(vec![Away]), start, start), None);
        assert_eq!(service_may_claim(&Ok(vec![Away]), start + 179, start), None);
        assert!(service_may_claim(&Ok(vec![Away]), start + 180, start).is_some());
        // A clock that moved back is not a silent tray.
        assert_eq!(service_may_claim(&Ok(vec![Away]), start - 5, start), None);
    }

    #[test]
    fn an_unattended_forced_run_is_narrowed_like_the_trays() {
        let forced = |name: &str| ForcedPatchRun { id: name.to_string(), application_name: name.to_string(), platform: "pm:winget".to_string() };
        let requested = [forced("libreoffice 7.6.7.2"), forced("WINDOWS"), forced("LibreOffice 7.6.7.2"), forced("Zoom")];
        let patchable = vec!["Google Chrome".to_string(), "LibreOffice 7.6.7.2".to_string()];

        assert_eq!(
            unattended_run(&requested, &patchable),
            UnattendedRun {
                os_update: true,
                apps: vec!["LibreOffice 7.6.7.2".to_string()],
                nothing_to_do: vec!["Zoom".to_string()],
            }
        );
        assert_eq!(unattended_run(&[], &patchable), UnattendedRun::default());
    }

    #[test]
    fn only_patch_now_for_the_host_lifts_the_feature_upgrades_retry_pause() {
        let forced = |name: &str| ForcedPatchRun { id: name.to_string(), application_name: name.to_string(), platform: "Windows".to_string() };
        assert!(feature_update_requested(&[forced("Zoom"), forced("windows")]));
        assert!(!feature_update_requested(&[forced("Zoom"), forced("Windows App")]), "an application's run is not Patch now for the host");
        assert!(!feature_update_requested(&[]));
    }
}
