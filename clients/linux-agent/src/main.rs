mod api_address;
mod apt_repair;
mod checkin_schedule;
mod config;
mod dialogs;
mod disk_encryption;
mod forced_patch_run;
mod health;
mod identity;
mod input_injection;
mod kernel_cleanup;
mod lock;
mod log_collection;
mod logging;
mod os_catch_up;
mod os_update;
mod patch_cycle;
mod policy;
mod presence;
mod progress_window;
mod pty;
mod queue;
mod retry_state;
mod backend;
mod browser_probe;
mod browser_prompt;
#[allow(dead_code)] // the Windows-only parts of the shared core (UPDATER_ARGS, ...) are unused here
mod browser_updates;
mod remote_control;
mod remote_ipc;
mod remote_protocol;
mod remote_session;
mod running_apps;
mod wayland_backend;
mod schedule;
mod screen_capture;
mod self_removal;
mod self_service;
mod install_security_agent;
mod security_agents;
mod security_install;
mod security_probe;
mod restart_schedule;
mod server_patch;
mod self_update;
mod status;
mod system_info;
mod tray_menu;
mod ubuntu_archive;
mod upgrade;
mod wifi;

use std::collections::{HashMap, HashSet};
use std::sync::mpsc;
use std::time::Duration;

use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};

use config::Config;
use identity::AgentIdentity;
use queue::{Plan, PlannedApp, RequestHandler, RequestKind};
use schedule::ScheduleState;
use status::{AgentStatus, CheckInStatus, MenuAction, StatusReporter, StatusReporterFn};
use system_info::InstalledApp;

/// How often the `--agent` loop wakes to check whether a patch cycle is due. Deliberately not
/// tied to the patching interval itself — this is just the scheduler's own tick rate, small
/// enough that a due time (or a delay elapsing, including one that elapsed while the host was
/// suspended — see `ScheduleState::is_due`) is noticed promptly rather than up to a day late.
const AGENT_POLL_INTERVAL: Duration = Duration::from_secs(60);

/// systemd retries this unit on its own schedule (an hourly timer plus `OnBootSec`); this bounded
/// retry only exists to ride out the short window at boot where the network isn't up yet.
const MAX_ATTEMPTS: u32 = 5;
const INITIAL_BACKOFF: Duration = Duration::from_secs(5);

/// A GET's own retry budget, which is deliberately not the POST one above.
///
/// A POST reports something that has already happened and can afford minutes of backoff; a GET is
/// holding up a patch cycle somebody may be watching. So this takes a per-attempt timeout well
/// under the client's own 15s and a short delay between attempts — a blackholed SYN is not answered
/// by waiting longer, it is answered by a fresh connection. See `get_with_retry`.
const GET_ATTEMPTS: u32 = 3;
const GET_ATTEMPT_TIMEOUT: Duration = Duration::from_secs(10);
const GET_RETRY_DELAY: Duration = Duration::from_millis(500);

/// How long a root invocation waits for another one to finish before giving up — see `lock`. The
/// timer fires hourly, so anything that has to be skipped here is picked back up soon enough.
const PRIVILEGED_LOCK_TIMEOUT: Duration = Duration::from_secs(60);

/// Queue round-trip budgets, from the per-user process's point of view. A plan is one HTTPS call
/// made by an already-running service; an application patch is a package download and install; an
/// OS update is a whole distribution's worth of packages, which on a host that has been switched
/// off for a month genuinely can take hours.
const PLAN_TIMEOUT: Duration = Duration::from_secs(2 * 60);
const APP_PATCH_TIMEOUT: Duration = Duration::from_secs(60 * 60);
const OS_UPDATE_TIMEOUT: Duration = Duration::from_secs(3 * 60 * 60);

#[derive(Debug, Serialize)]
struct RegisterHostRequest {
    hostname: String,
    #[serde(rename = "serialNumber")]
    serial_number: String,
    /// The minute-of-hour (0-59) this host currently checks in on — see `checkin_schedule`. Sent
    /// on every check-in so the server can track load per minute and, in its response, tell this
    /// host to move to a different one if its current minute is carrying more than its share.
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
    /// os-release's `ID` and `VERSION_ID` — mirrors `CreateHostCommand.OperatingSystemId` /
    /// `OperatingSystemVersionId`. Sent alongside `operating_system`, not instead of it: that one
    /// is `PRETTY_NAME`, which is prose a human reads and `PlatformBucket.From` buckets on, while
    /// these are the stable tokens the server's vulnerability assessment hangs a CPE mapping off
    /// (see `OperatingSystemSubject`). Omitted when os-release does not carry them, which the
    /// server reports as a host whose operating system it cannot assess rather than guessing.
    #[serde(rename = "operatingSystemId", skip_serializing_if = "Option::is_none")]
    operating_system_id: Option<String>,
    #[serde(rename = "operatingSystemVersionId", skip_serializing_if = "Option::is_none")]
    operating_system_version_id: Option<String>,
    /// Whether the host needs a restart for updates it has already installed, and what for —
    /// mirrors `CreateHostCommand.RestartRequired` / `RestartBecause`. Sent on every check-in so the
    /// server also learns when the host has restarted and the need has cleared. Omitted when this
    /// host cannot say, which the server reads as "leave what you have".
    #[serde(rename = "restartRequired", skip_serializing_if = "Option::is_none")]
    restart_required: Option<bool>,
    #[serde(rename = "restartBecause", skip_serializing_if = "Option::is_none")]
    restart_because: Option<String>,
    /// Who is logged on (every `loginctl` user, SSH sessions included) — mirrors
    /// `CreateHostCommand.LoggedInUser`, so the Hosts screen can find this machine by its user.
    /// Omitted when nobody is, which the server reads as "keep the last one".
    #[serde(rename = "loggedInUser", skip_serializing_if = "Option::is_none")]
    logged_in_user: Option<String>,
    /// Whether `/` sits on a LUKS device: `"on"`, `"off"` or `"unknown"` — mirrors
    /// `CreateHostCommand.DiskEncryption`. Always sent by this build; it is `Option` only so the
    /// request can be built without it, the way an older agent's arrives, which the server reads as
    /// "keep the last answer". See `disk_encryption::state`.
    #[serde(rename = "diskEncryption", skip_serializing_if = "Option::is_none")]
    disk_encryption: Option<String>,
    /// Whether this host is a server (`system_info::server_answer`: no `graphical.target` with a display manager enabled) —
    /// mirrors `CreateHostCommand.IsServer`, kept as `Host.Role` (IP-1128). `true` or `false` when `systemctl` answered;
    /// **omitted when it could not**, as an older agent's request omits it, which the server reads as "keep the stored
    /// role". Sending `false` for a failed read would turn a known server back into an end-user device. The agent has
    /// already acted on it: see `UnattendedPlan`.
    #[serde(rename = "isServer", skip_serializing_if = "Option::is_none")]
    is_server: Option<bool>,
    /// When this server last finished a server patch run, RFC 3339 UTC (`server_patch::load_finished`) — mirrors
    /// `CreateHostCommand.ServerRunFinishedUtc` (IP-1131). It is how the server clears a Do now and shows Last patched.
    /// Omitted when there has been no run (every desktop), which the server reads as "keep what is stored".
    #[serde(rename = "serverRunFinishedUtc", skip_serializing_if = "Option::is_none")]
    server_run_finished_utc: Option<String>,
    /// When the host last booted, RFC 3339 UTC (`system_info::last_boot_utc`, `btime` in `/proc/stat`) — mirrors
    /// `CreateHostCommand.LastBootUtc` (IP-1131), which the Servers view shows as uptime, so an administrator can see
    /// whether a run's restart happened. Omitted when it could not be read, which keeps the stored value.
    #[serde(rename = "lastBootUtc", skip_serializing_if = "Option::is_none")]
    last_boot_utc: Option<String>,
    /// The kernel this host is running, `uname -r` (`/proc/sys/kernel/osrelease`) — mirrors `CreateHostCommand.RunningKernel`
    /// (IP-1340). The server counts a kernel package of any other ABI as "installed, not running". Omitted when it could not be
    /// read, which keeps the stored value.
    #[serde(rename = "runningKernel", skip_serializing_if = "Option::is_none")]
    running_kernel: Option<String>,
}

/// Mirrors the backend's `CreateHostResult` — see
/// Kintsugi.Application/Hosts/Commands/CreateHost/CreateHostCommand.cs. Fields this agent has no
/// use for (host, wasCreated) stay omitted, the same way `self_update`'s `AgentPackageInfo` omits
/// ones it doesn't need.
#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RegisterHostResponse {
    #[serde(default)]
    suggested_check_in_minute: Option<u8>,
    /// Set once an admin has requested this host be removed (see
    /// Kintsugi.Domain.Entities.Host.RemovalRequested) — tells this check-in to uninstall the
    /// agent completely instead of continuing on to application registration and everything else
    /// below it. See `self_removal::run`.
    #[serde(default)]
    removal_requested: bool,
    /// The address the server wants its agents to use (`CreateHostResult.AgentApiBaseUrl`), followed by `api_address::follow`.
    /// Absent from a server that predates it, or that has no `AGENT_API_BASE_URL`, which leaves the address alone.
    #[serde(default)]
    agent_api_base_url: Option<String>,
    /// For a server only (`CreateHostResult.ServerPatching`, IP-1130): whether it may patch now, decided by the server.
    /// Absent for a desktop and from an older server, and ignored on a desktop either way. See `server_patch`.
    #[serde(default)]
    server_patching: Option<server_patch::ServerPatching>,
}

struct ApplicationInventory {
    apps: Vec<InstalledApp>,
    complete: bool,
}

impl ApplicationInventory {
    fn combine((flatpak, flatpak_ok): (Vec<InstalledApp>, bool), (snap, snap_ok): (Vec<InstalledApp>, bool)) -> Self {
        let mut seen = HashSet::new();
        let apps = flatpak.into_iter().chain(snap).filter(|app| seen.insert(app.clone())).collect();
        Self { apps, complete: flatpak_ok && snap_ok }
    }
}

#[derive(Debug, Serialize)]
struct RegisterApplicationsRequest {
    #[serde(rename = "serialNumber")]
    serial_number: String,
    applications: Vec<InstalledApp>,
    #[serde(rename = "applicationInventoryComplete")]
    applications_complete: bool,
    /// This host's operating-system packages, by **source** package name — mirrors
    /// `RegisterApplicationsCommand.Packages`.
    ///
    /// Sent by this agent only; macOS and Windows have no equivalent inventory and the field is
    /// optional server-side for that reason. It is deliberately a *separate* list from
    /// `applications` rather than more entries in it: these are for vulnerability assessment and
    /// nothing else, they land in their own table, and they must never reach the Applications
    /// screen, `upgrade_paths`, the AI or a patch cycle. See `InstalledPackage` on the server.
    ///
    /// It also does not make apt or dnf a package manager this system patches through — that
    /// decision is unchanged and is about something else entirely (see clients/CLAUDE.md).
    ///
    /// Omitted on an incomplete scan and on the applications-only re-report in `report_inventory`.
    /// Older servers replace all stored packages whenever this array is present, even if empty.
    #[serde(skip_serializing_if = "Option::is_none")]
    packages: Option<Vec<system_info::OsPackage>>,
    #[serde(rename = "packageInventoryComplete", skip_serializing_if = "Option::is_none")]
    package_inventory_complete: Option<bool>,
}

impl RegisterApplicationsRequest {
    // A post-install application check never attempted package enumeration.
    fn applications_only(serial_number: &str, applications: ApplicationInventory) -> Self {
        Self { package_inventory_complete: None, ..Self::new(serial_number, applications, None) }
    }

    fn new(serial_number: &str, applications: ApplicationInventory, packages: Option<Vec<system_info::OsPackage>>) -> Self {
        Self {
            serial_number: serial_number.to_string(),
            applications: applications.apps,
            applications_complete: applications.complete,
            package_inventory_complete: Some(packages.is_some()),
            packages,
        }
    }
}

fn main() -> Result<()> {
    // reqwest's rustls backend needs a process-wide default crypto provider installed before any
    // TLS connection is made; with exactly one provider feature compiled in (ring — see
    // Cargo.toml) higher-level callers usually do this themselves, but installing it explicitly,
    // once, up front removes any doubt — install_default() is a harmless no-op error (ignored
    // here) if something else already installed one first.
    let _ = rustls::crypto::ring::default_provider().install_default();

    // A panic in the scheduler thread would otherwise only ever reach the default panic hook's
    // raw stderr — captured by systemd into the journal, but never into agent.log itself, since a
    // panic bypasses logging::error entirely. Routing it through the same logger means a
    // silent-looking failure (the scheduler thread dying, with the menu just never updating
    // again) always leaves a trace in the one file this agent's own docs point people at first.
    std::panic::set_hook(Box::new(|info| logging::error(&format!("panic: {info}"))));

    let args: Vec<String> = std::env::args().collect();

    // What the security agent check finds on this host, read-only, for capturing test fixtures. See `security_agents`.
    if args.iter().any(|arg| arg == "--diagnose-security-agents") {
        // No log file on purpose: nothing here may write to the host being looked at.
        println!("{}", security_agents::diagnose());
        return Ok(());
    }

    // What installing a missing security agent would do on this host, offline and read-only.
    if args.iter().any(|arg| arg == "--diagnose-security-install") {
        println!("{}", security_install::diagnose());
        return Ok(());
    }

    // What the browser update check finds on this host and what it would do, read-only. An optional fixed version
    // (`--diagnose-browsers 999.0.0.0`) shows the decision for it. No log file on purpose. See `browser_updates`.
    if let Some(at) = args.iter().position(|arg| arg == "--diagnose-browsers") {
        let fixed = args.get(at + 1).map(String::as_str).filter(|arg| !arg.starts_with("--"));
        println!("{}", browser_probe::diagnose(fixed));
        return Ok(());
    }

    if args.iter().any(|arg| arg == "--agent") {
        return run_ui_agent();
    }

    if args.iter().any(|arg| arg == "--process-queue") {
        return run_queue_service();
    }

    if args.iter().any(|arg| arg == "--remote-control") {
        return run_remote_control_service();
    }

    run_daemon()
}

/// The resident root unit (`kintsugi-agent-remote.service`): holds the remote control sockets.
///
/// The fourth root entry point and the only long-running one. The other three cannot hold a standing
/// connection — two are oneshots and the third is the per-user process, which has no identity — and
/// remote control needs one, because the server has to reach the host within seconds rather than at
/// the next hourly check-in.
///
/// **It takes no lock.** `lock.rs` exists so a queue-triggered patch cannot land inside an
/// unattended cycle and deadlock two `apt-get` runs on the dpkg lock. This unit installs nothing, so
/// holding that lock would only mean a remote session blocked patching for as long as somebody was
/// watching.
fn run_remote_control_service() -> Result<()> {
    let config = Config::load();
    logging::init(&config::daemon_log_path());

    let serial_number = system_info::serial_number().context("could not determine this machine's identifier")?;

    logging::info(&format!(
        "kintsugi-agent (--remote-control) starting; api_base_url={} serial_number={serial_number}",
        config.api_base_url
    ));

    // This is the one root unit that is always running, so it also keeps a desktop's restart schedule (IP-1340): a tick a
    // minute, because "five minutes before the restart" cannot be hit from an hourly timer. See `restart_schedule`.
    std::thread::spawn(restart_schedule::run_root_loop);

    // Never returns. systemd restarts the unit if it does.
    remote_control::run(serial_number);

    Ok(())
}

/// The root service's job (`kintsugi-agent.service`, driven by `kintsugi-agent.timer`): one
/// check-in — see `check_in` for what that is. Runs once per invocation; systemd re-invokes it
/// shortly after boot and, hourly, at this host's own assigned check-in minute (see
/// `checkin_schedule`).
fn run_daemon() -> Result<()> {
    let config = Config::load();
    logging::init(&config::daemon_log_path());
    logging::info(&format!(
        "kintsugi-agent starting; api_base_url={} (config file: {})",
        config.api_base_url,
        config::default_config_path().display()
    ));

    let policy_cache_path = config::policy_cache_path();
    let mut retries_made = 0usize;

    loop {
        // The lock is scoped to this block rather than to the whole invocation as it used to be, so
        // it is released before the sleep below. Holding it across a backoff would make a
        // queue-triggered patch or a "Check In Now" wait the whole thing out on
        // `kintsugi-agent-queue.service` — the opposite of the point, since the per-user agent's
        // only way out of `wait_for_policy` is exactly that button. See `lock` for what it is held
        // against; nothing inside may run concurrently with a queue-triggered patch.
        let outcome = {
            let Some(_privileged) = lock::acquire(PRIVILEGED_LOCK_TIMEOUT) else {
                logging::info("another kintsugi-agent invocation is already running; skipping this check-in");
                return Ok(());
            };
            let outcome = check_in(&Config::load(), CheckInTrigger::Timer);
            // Only once a policy is cached, which makes it the iteration that leaves the loop
            // below: the retry exists to get the per-user process a schedule, and its safety rests
            // on a check-in without a policy patching nothing. The unattended cycle already no-ops
            // without one; this needs no policy, so the gate has to be stated.
            if policy::load_cached(&policy_cache_path).is_some() {
                // Re-read: the check-in may have moved this agent to another of the server's addresses (`api_address`).
                patch_shut_applications_silently(&Config::load());
            }
            outcome
        };

        // The condition is deliberately "a policy is now on disk", not "that attempt succeeded".
        //
        // It states the *purpose* of the retry rather than a proxy for it: the only thing this loop
        // exists to shorten is a per-user agent left with no schedule at all (see
        // `wait_for_policy`), and `register_and_report` writes the cache before anything that can
        // fail, so a check-in that got far enough to matter has already left one behind. Every
        // other failure waits for the timer, exactly as it always did.
        //
        // It is also what makes the retry safe. `check_in` runs
        // `patch_unattended_if_nobody_is_logged_in`, which can run for hours; re-running it three
        // more times because `self_update` failed afterwards would be a worse bug than the one
        // being fixed. That cycle no-ops without a policy, so gating on a missing cache means this
        // loop can only ever repeat a check-in that patched nothing.
        if policy::load_cached(&policy_cache_path).is_some() {
            return outcome;
        }

        let Some(delay) = retry_delay(retries_made) else {
            logging::warn("this host still has no patching policy and the short retries are spent; waiting for the next scheduled check-in");
            return outcome;
        };
        retries_made += 1;

        logging::info(&format!(
            "this host has no patching policy yet, so the per-user agent has no schedule; retrying the check-in in {}s",
            delay.as_secs()
        ));
        std::thread::sleep(delay);
    }
}

/// The hourly check-in's silent pass — see `patch_cycle::run_silent`. Whatever nobody has open is
/// patched now, with nothing shown, whether or not anybody is logged in; only what is open waits
/// for a prompt (or, with nobody logged in, for `run_unattended` at the next due cycle).
///
/// Here, after `check_in` and under the same lock, rather than inside it, because `check_in` also
/// answers the menu's "Check In Now" (`ServiceHandler::check_in`), whose asker gives up after
/// `checkin_schedule::CHECK_IN_TIMEOUT` — and a pass over a dozen upgrades can take longer than
/// that. A failed check-in does not stop it: it fetches the work list for itself, and a server that
/// cannot be reached simply leaves it nothing to do.
fn patch_shut_applications_silently(config: &Config) {
    // IP-1128: on a server the pass patches nothing — see `UnattendedPlan`, whose reason it shares.
    if let Some(reason) = UnattendedPlan::for_host(system_info::is_server()).stand_down {
        logging::info(&format!("skipping the check-in's silent pass: {reason}"));
        return;
    }
    let Some(identity) = identity::load(&config::identity_dir()) else {
        logging::info("skipping the check-in's silent pass: no enrolled agent identity yet");
        return;
    };
    let serial_number = match system_info::serial_number() {
        Ok(serial_number) => serial_number,
        Err(err) => {
            logging::warn(&format!("skipping the check-in's silent pass: {err:#}"));
            return;
        }
    };
    let client = match identity::build_client(Duration::from_secs(30), Some(&identity)) {
        Ok(client) => client,
        Err(err) => {
            logging::warn(&format!("skipping the check-in's silent pass: could not build an HTTP client: {err:#}"));
            return;
        }
    };
    let mut handler = ServiceHandler::new(&client, config, &serial_number, &identity);
    // The application half of `plan` only: the pass never installs the OS update, and `check_in`
    // has just run `os_update::check` — refreshing the package index again would only hold the lock
    // longer, behind the apt lock wait on a host where unattended-upgrades is running.
    match handler.planned_apps_with_signatures() {
        Ok(planned) => {
            // Beside the plan rather than on it: a `PlannedApp` never carries anything about a
            // script, because the same type crosses the queue to the per-user process.
            let signatures: HashMap<String, String> =
                planned.iter().filter_map(|(app, signature)| Some((app.application_name.clone(), signature.clone()?))).collect();
            // Installs and removals are `act_on_assigned`'s, on the timer check-in; never a silent pass's.
            let apps = planned.into_iter().map(|(app, _)| app).filter(|app| app.action.is_none()).collect();
            patch_cycle::run_silent(&mut handler, apps, &signatures, &config::silent_attempts_path())
        }
        Err(err) => logging::warn(&format!("could not check for pending patches for the check-in's silent pass: {err:#}")),
    }
}

/// How long to wait before retrying a check-in that left this host with no patching policy, given
/// how many retries have already been made, or `None` once they are spent.
///
/// The figures match the Windows service's `service::CHECK_IN_RETRY_BACKOFF` and mean the same
/// thing, but the mechanism could not be shared: there the check-in is a resident loop that simply
/// schedules its next wake, whereas `kintsugi-agent.service` is a `Type=oneshot` on a timer and
/// systemd refuses `Restart=` on a oneshot outright. So the wait lives inside the invocation.
///
/// Which puts a ceiling on these. While this unit is still activating, `kintsugi-agent.timer` skips
/// its firing rather than queueing it; summing to 22 minutes that is precisely what is wanted — no
/// overlapping check-ins — but a total past the hour would quietly make the timer stop being the
/// thing that schedules check-ins at all.
fn retry_delay(retries_made: usize) -> Option<Duration> {
    const BACKOFF_SECONDS: [u64; 3] = [2 * 60, 5 * 60, 15 * 60];

    BACKOFF_SECONDS.get(retries_made).map(|&seconds| Duration::from_secs(seconds))
}

/// What started a check-in — which decides whether it acts on software titles.
///
/// Only the timer's own check-in does (`upgrade::act_on_assigned`). A "Check In Now" runs the same
/// check-in inside the queue service, where the per-user process is waiting on it for at most
/// `checkin_schedule::CHECK_IN_TIMEOUT` and every other queued request waits behind the lock, while
/// an install may take `upgrade::ACTION_TIMEOUT`. The Windows service passes the same flag to its
/// `Agent::check_in`; the macOS daemon tells the two apart by whether it served a request.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum CheckInTrigger {
    Timer,
    Requested,
}

/// What a check-in leaves behind for the schedule step in `check_in`.
enum CheckInOutcome {
    /// Registered; the server may have handed back a different minute because this host's is
    /// carrying more load than others.
    Completed { suggested_check_in_minute: Option<u8> },
    /// The server had marked this host for removal and `self_removal` has torn the units down —
    /// there is no timer left to schedule.
    Uninstalled,
}

/// One full check-in: registers this host and its installed applications, patches unattended if
/// nobody is logged in to be asked, updates this agent itself, and finally reconciles its own
/// check-in schedule. The whole of what the timer-driven root service does, and — since the menu's
/// "Check In Now" — also what the queue service does for a `RequestKind::CheckIn`
/// (`ServiceHandler::check_in`), which is why it is a function of its own rather than the body of
/// `run_daemon`.
///
/// **Must be called with the privileged lock held.** Both callers already hold it for their whole
/// invocation, and nothing in here may run concurrently with another package-manager run.
fn check_in(config: &Config, trigger: CheckInTrigger) -> Result<()> {
    // Before anything else that depends on them: re-assert the two directory modes the privilege
    // handoff rests on. `self_update` replaces the binary and never re-runs the installer, so a
    // host that received the wrong modes from packaging/install.sh would otherwise keep them
    // forever — see `config::repair_directory_modes`.
    config::repair_directory_modes();

    let checkin_schedule_path = config::checkin_schedule_path();
    // Read before the minute is assigned: the file's absence is what says this is the agent's first
    // check-in, which `os_catch_up` must not mistake for a long gap.
    let ran_before = checkin_schedule_path.exists();
    let checkin_minute = checkin_schedule::load_or_assign(&checkin_schedule_path);

    let outcome = register_and_report(config, checkin_minute, trigger, ran_before);

    // Last of all, and whether or not the check-in succeeded: reconcile the on-disk timer with the
    // minute this host should be using — its own already-assigned one, or a different one the
    // server just handed back. The failure path matters as much as the success path. The packaged
    // timer unit carries no `OnCalendar` (see packaging/kintsugi-agent.timer), only `OnBootSec`, so
    // until this writes one the service has no hourly schedule at all — and a first run that
    // failed (a blank enrollment token, a server that was down, a serial number the placeholder
    // screen refused) used to return before reaching this point, leaving the host with nothing to
    // retry it until a reboot or a human ran `systemctl start`. The one exception is a host the
    // server has told to uninstall: `self_removal` has just deleted the timer, and rewriting it
    // would resurrect the schedule for a binary that is no longer there.
    let target_minute = match &outcome {
        Ok(CheckInOutcome::Uninstalled) => return Ok(()),
        Ok(CheckInOutcome::Completed { suggested_check_in_minute }) => {
            suggested_check_in_minute.unwrap_or(checkin_minute)
        }
        Err(_) => checkin_minute,
    };
    checkin_schedule::apply(&checkin_schedule_path, target_minute);

    outcome.map(|_| ())
}

/// The body of a check-in — everything between reading this host's check-in minute and applying
/// it to the timer, split out so `check_in` can run the schedule step on every exit path.
fn register_and_report(config: &Config, checkin_minute: u8, trigger: CheckInTrigger, ran_before: bool) -> Result<CheckInOutcome> {
    let hostname = system_info::hostname().context("could not determine hostname")?;
    // Deliberately fatal, unlike everything else below: without a unique identity this host would
    // share a certificate — and so a host record, and so its data — with every other host whose
    // firmware ships the same placeholder. See `system_info::serial_number`.
    let serial_number = system_info::serial_number().context("could not determine a unique identity for this host")?;

    // Best-effort: registration still proceeds with just hostname + serial
    // number if either of these can't be determined.
    let operating_system = system_info::operating_system()
        .inspect_err(|err| logging::warn(&format!("could not determine operating system: {err}")))
        .ok();
    let ip_address = system_info::local_ip_address()
        .inspect_err(|err| logging::warn(&format!("could not determine local IP address: {err}")))
        .ok();

    // Best-effort, same as the OS name/version above: a host that can't run the standard update
    // check for some reason still gets registered, just without this piece reported.
    let os_update_status = os_update::check()
        .inspect_err(|err| logging::warn(&format!("could not check for OS updates: {err}")))
        .ok();

    let os_update_available = os_update_status.as_ref().map(|s| s.available);

    let disk_encryption = disk_encryption::state();

    logging::info(&format!(
        "registering host: hostname={hostname} serial_number={serial_number} operating_system={operating_system:?} ip_address={ip_address:?} os_update_status={os_update_status:?} disk_encryption={disk_encryption}"
    ));

    // Every request below needs to authenticate as this host — see nginx/default.conf, which
    // rejects /api/host, /api/applications, /api/patching-policy, and /api/upgrade-paths outright
    // without a valid client certificate. Enrolls on first run; reuses the same identity from then
    // on, until it needs replacing (e.g. this host was decommissioned and re-provisioned).
    let agent_identity = identity::load_or_enroll(config, &serial_number);
    let client = identity::build_client(Duration::from_secs(15), agent_identity.as_ref())
        .context("failed to build HTTP client")?;

    // Deliberately before the registration below, and unconditional: this write is the *only* way
    // the per-user process ever obtains a patching policy (see `config::policy_cache_path`), so
    // anything that could fail between here and there — a registration that 4xxs, an inventory the
    // server rejects — would starve that process of a schedule for as long as the failure lasted,
    // while the host went on reporting healthy check-ins. Cheap enough to be unconditional: one
    // GET per hourly invocation.
    let patching_policy = policy::refresh(&client, config, &config::policy_cache_path());

    let (operating_system_id, operating_system_version_id) = system_info::os_release_identity();

    // Pulled out before `os_update_status` is consumed below: `scan_os_packages` needs the
    // pending binary-package names to attribute an `update_available` verdict to each source
    // package it reports, and that happens after `os_update_status` is moved into the host
    // request.
    let pending_packages = os_update_status.as_ref().and_then(|s| s.pending_package_names.clone());
    let restart = os_update::restart_state();
    let logged_in: Vec<String> = self_update::logged_in_users().into_iter().map(|(_, name)| name).collect();
    // Once per check-in: the answer is sent to the server below (omitted when systemctl could not say), and what
    // `patch_unattended_if_nobody_is_logged_in` acts on, where no answer counts as a desktop, as `is_server` does.
    let server_answer = system_info::server_answer();
    let is_server = server_answer.unwrap_or(false);

    let host_request = RegisterHostRequest {
        hostname,
        serial_number: serial_number.clone(),
        check_in_minute: checkin_minute,
        operating_system,
        ip_address,
        operating_system_update_available: os_update_status.as_ref().map(|s| s.available),
        operating_system_latest_version: os_update_status.and_then(|s| s.latest_version),
        agent_version: env!("CARGO_PKG_VERSION"),
        operating_system_id,
        operating_system_version_id,
        restart_required: restart.as_ref().map(|r| r.required),
        restart_because: restart.and_then(|r| r.because),
        logged_in_user: (!logged_in.is_empty()).then(|| logged_in.join(", ")),
        disk_encryption: Some(disk_encryption.to_string()),
        is_server: server_answer,
        server_run_finished_utc: server_patch::load_finished(&config::server_run_finished_path()),
        last_boot_utc: system_info::last_boot_utc(),
        running_kernel: system_info::running_kernel(),
    };
    // To the configured address, or the fallback when that cannot be reached; then to the address the server names,
    // if it names another. Everything after this uses whichever answered. See `api_address`.
    let config_path = config::default_config_path();
    let send = |base: &str, retry: bool| -> Result<RegisterHostResponse> {
        post_with_attempts(&client, &config.at(base).register_host_url(), &host_request, if retry { MAX_ATTEMPTS } else { 1 })
    };
    let (host_response, failed_over) = api_address::register(config, &config_path, send).context("failed to register host")?;
    let current = failed_over.unwrap_or_else(|| config.clone());
    let current = api_address::follow(&current, &config_path, host_response.agent_api_base_url.as_deref(), |base| {
        send(base, false).map(|_| ())
    })
    .unwrap_or(current);
    let config = &current;

    if host_response.removal_requested {
        logging::info("the server has marked this host for removal — uninstalling instead of continuing this check-in");
        self_removal::run(&client, config, &serial_number);
        return Ok(CheckInOutcome::Uninstalled);
    }

    let applications = collect_installed_applications();
    logging::info(&format!("reporting {} installed application(s)", applications.apps.len()));

    let packages = match system_info::scan_os_packages(host_request.operating_system_id.as_deref(), pending_packages.as_deref()) {
        Ok(packages) => {
            logging::info(&format!("reporting {} operating-system source package(s)", packages.len()));
            Some(packages)
        }
        Err(err) => {
            logging::warn(&format!("omitting incomplete operating-system package inventory: {err:#}"));
            None
        }
    };
    let applications_request = RegisterApplicationsRequest::new(&serial_number, applications, packages);
    let _: serde_json::Value = post_with_retry(&client, &config.register_applications_url(), &applications_request)
        .context("failed to register installed applications")?;

    // What this host's own log says about it shutting down by itself or logging hardware errors. Best-effort
    // and read-only: it never fails the check-in.
    health::report_new_events(&client, config, &serial_number);

    // Known-bad apt sources and vendor keys (IP-1340): refresh the signed repair list, and send what past repairs did.
    // Root half only, with an identity (the list's signature is checked against the key pinned at enrolment).
    if let Some(identity) = agent_identity.as_ref() {
        if os_update::detect().is_some_and(|(manager, _)| manager == os_update::PackageManager::Apt) {
            apt_repair::fetch(&client, config, &serial_number, identity);
        }
    }
    apt_repair::report_pending(&client, config, &serial_number);

    // An administrator's on-demand request for this host's log, if one is pending. Best-effort and
    // read-only (journalctl only), time-boxed, and never fails the check-in.
    log_collection::collect_and_upload_if_requested(&client, config, &serial_number);

    // Which security agents (CrowdStrike Falcon, ...) this host has, at most once an hour. Root half only, and
    // only with an identity: the report is authenticated. Best-effort: never fails the check-in.
    if agent_identity.is_some() {
        security_agents::run(&client, config, &serial_number);
        // Installs a missing Falcon when the server has a job and the switch file exists. See `security_install`.
        security_install::run(&client, config, &serial_number);
    }

    // Chrome and Edge builds with an open known-exploited vulnerability: update the package, and ask for a relaunch when
    // the update is on disk but the old browser is still running. Root half only, with an identity, best-effort: never
    // fails the check-in. See `browser_updates`.
    if agent_identity.is_some() {
        browser_probe::run(&client, config, &serial_number, is_server);
    }

    // A desktop back after more than a week installs the OS backlog now, before the application cycle (IP-1339).
    if let (CheckInTrigger::Timer, Some(identity)) = (trigger, agent_identity.as_ref()) {
        catch_up_operating_system(&client, config, &serial_number, identity, is_server, ran_before, os_update_available);
    }

    patch_unattended_if_nobody_is_logged_in(&client, config, &serial_number, agent_identity.as_ref(), patching_policy.as_ref(), is_server);

    // The software-title pass: Required and Prohibited titles acted on silently, and the
    // self-service offers cached for the menu — see `upgrade::act_on_assigned`. The timer's check-in
    // only (see `CheckInTrigger`), and only once a policy exists: `run_daemon`'s retry loop repeats a
    // check-in that left no policy behind, which is safe only because nothing long runs without one.
    match (trigger, agent_identity.as_ref(), patching_policy.as_ref()) {
        (CheckInTrigger::Timer, Some(identity), Some(_)) => {
            // Wi-Fi networks from the admin UI (IP-1266), under the same gates as the software-title pass below.
            wifi::run(&client, config, Some(identity), &serial_number);
            upgrade::act_on_assigned(&client, config, &serial_number, identity, &config::self_service_path(), &mut || {
                report_inventory(&client, config, &serial_number);
            });
        }
        (CheckInTrigger::Timer, _, None) => logging::info("not acting on software titles: no patching policy is available yet"),
        _ => {}
    }

    // Last, and only after everything above has already succeeded: check whether a newer build of
    // this agent itself has been published, and install it in place if so — see `self_update`.
    // Runs on every check-in, the same cadence as registration itself, since there's no separate
    // patching policy governing the agent's own updates.
    self_update::check_and_apply(&client, config, agent_identity.as_ref(), env!("CARGO_PKG_VERSION"));

    // The server patch run, when the server says this server may patch now (IP-1131). Last, after the agent's own update,
    // because it may end in `systemctl reboot`, and nothing should be half done when that stops this unit. The timer's
    // check-in only (a run can take hours, and "Check In Now" gives up in minutes), and only once a policy exists, for the
    // same reason as the software-title pass above: `run_daemon`'s retry repeats a check-in only while none does.
    if let Some(answer) = host_response.server_patching.as_ref().filter(|_| is_server) {
        logging::info(&format!("server patching: mode {:?}, patch now {}", answer.mode, answer.patch_now));
    }
    if trigger == CheckInTrigger::Timer && server_patch::should_run(is_server, host_response.server_patching.as_ref()) {
        match (agent_identity.as_ref(), patching_policy.as_ref()) {
            (Some(identity), Some(_)) => run_server_patch(&client, config, &serial_number, identity),
            _ => logging::info("the server says patch now, but the run waits: no identity or no patching policy yet"),
        }
    }

    Ok(CheckInOutcome::Completed {
        suggested_check_in_minute: host_response.suggested_check_in_minute,
    })
}

/// The catch-up after a gap: see `os_catch_up`. Root half only, the timer's check-in only (an install can
/// outlast "Check In Now"'s patience), a desktop only. The attempt is recorded before the install so a
/// crash or a failure is not retried until tomorrow; the install records its own success
/// (`ServiceHandler::install_os_updates`). A host with nothing waiting is up to date, which counts as
/// a success so the gap is not re-opened every day.
fn catch_up_operating_system(
    client: &reqwest::blocking::Client,
    config: &Config,
    serial_number: &str,
    identity: &AgentIdentity,
    is_server: bool,
    ran_before: bool,
    os_update_available: Option<bool>,
) {
    let path = config::os_update_state_path();
    let now = schedule::now_epoch();
    if !os_catch_up::should_run(&os_catch_up::load(&path), now, is_server, ran_before) {
        return;
    }
    let Some(available) = os_update_available else {
        logging::info("OS update catch-up: the update check failed, so nothing is installed now");
        return;
    };
    os_catch_up::record_attempt(&path, now);
    if !available {
        logging::info("OS update catch-up: nothing is waiting, so the host is up to date");
        os_catch_up::record_success(&path, now);
        return;
    }
    // Somebody signed in gets Patch now's five minutes' notice first, with no Delay and no question; nobody signed in
    // installs at once. The notice is a notification the root service raises on each signed-in user's own desktop.
    let users = self_update::logged_in_users();
    let warning = os_catch_up::warning_for(!users.is_empty());
    if !warning.is_zero() {
        logging::info("OS update catch-up: this desktop has not installed operating-system updates for over a week; warning the signed-in user(s), then installing");
        os_catch_up::notify_users(&users, &os_catch_up::warning_message());
        std::thread::sleep(warning);
    } else {
        logging::info("OS update catch-up: this desktop has not installed operating-system updates for over a week and nobody is signed in; installing now");
    }
    if let Err(err) = ServiceHandler::new(client, config, serial_number, identity).install_os_updates() {
        logging::error(&format!("OS update catch-up failed: {err:#}"));
    }
}

/// Re-reports this host's applications straight after a software title was installed or removed,
/// so the server sees the change now rather than at the next hour. The applications only:
/// `packages` is sent as absent, which the server reads as "leave the stored packages alone"
/// (`RegisterApplicationsCommandHandler`), because re-scanning them needs the pending-update
/// listing only a full check-in has. Best-effort — the next check-in reports everything anyway.
fn report_inventory(client: &reqwest::blocking::Client, config: &Config, serial_number: &str) {
    let applications_request = RegisterApplicationsRequest::applications_only(serial_number, collect_installed_applications());
    let outcome: Result<serde_json::Value> = post_with_retry(client, &config.register_applications_url(), &applications_request);
    if let Err(err) = outcome {
        logging::warn(&format!("could not re-report the inventory after acting on a software title: {err:#}"));
    }
}

/// Drives a patch cycle from the root service when — and only when — no per-user agent has
/// recently claimed this host.
///
/// This is the one piece of this agent with no counterpart on either other platform, and
/// `patch_cycle::run_unattended` explains why it has to exist: a Linux fleet is mostly servers,
/// and a server has no logged-in user to own the schedule. On a desktop this does nothing at all,
/// and the per-user process runs exactly the flow the macOS and Windows agents run.
fn patch_unattended_if_nobody_is_logged_in(
    client: &reqwest::blocking::Client,
    config: &Config,
    serial_number: &str,
    agent_identity: Option<&AgentIdentity>,
    policy: Option<&policy::PatchingPolicy>,
    is_server: bool,
) {
    let queue_dir = config::queue_dir();
    // Named rather than merely noted: deferring is the one decision here that can leave a host
    // permanently unpatched, and it is not an error, so nothing else in the log marks it. Saying
    // *which* session is holding the schedule and *how stale* its claim is turns "nothing
    // happened" into something an administrator can check against `systemctl --user status`.
    if let Some(heartbeat) = queue::live_ui_agent(&queue_dir, queue::HEARTBEAT_MAX_AGE) {
        logging::info(&format!(
            "a per-user agent is running on this host (uid {}, last heartbeat {}s ago); leaving the patching schedule to it",
            heartbeat.uid,
            heartbeat.age.as_secs()
        ));
        return;
    }

    let Some(identity) = agent_identity else {
        logging::info("skipping the unattended patch cycle: no enrolled agent identity yet");
        return;
    };

    // Fetched by the caller, before registration, because the same file is what the per-user
    // process reads — see `run_daemon`. `None` here means neither this check-in's fetch nor any
    // cached copy produced one.
    let Some(policy) = policy else {
        logging::warn("skipping the unattended patch cycle: no patching policy is available yet");
        return;
    };

    // The schedule state stays the root service's own, separate from any user's: they describe
    // different things (this host, versus one person's session) and must not interfere.
    let mut state = ScheduleState::load_or_default(&config::state_dir().join("schedule.json"), policy);
    let mut handler = ServiceHandler::new(client, config, serial_number, identity);

    // An administrator's forced run comes first, and on a headless server this check-in is the only
    // thing that will ever collect one: there is no per-user process here to poll the queue, so the
    // hour between check-ins is this host's whole emergency latency. That is stated in the admin UI
    // rather than left to be discovered.
    //
    // Collected *after* the heartbeat check above, deliberately. On a desktop the per-user process
    // is the one polling, and a second collector would race it for instructions the server hands out
    // exactly once — the one that got there first would patch, the other would find nothing.
    //
    // And note what `run_unattended` below then does, since "a forced run never installs an OS
    // update" is true of the forced run and not of the minute after it: if the scheduled cycle is
    // also due, it runs here as it always has — every application and the OS with them. That is
    // correct (the cycle was due), but it means the narrowing is a property of the forced run
    // rather than a promise about this check-in.
    match forced_patch_run::collect(client, config, serial_number) {
        Ok(forced) if !forced.is_empty() => {
            logging::info(&format!(
                "collected {} forced patch run(s): {}",
                forced.len(),
                forced.iter().map(|run| format!("{} ({})", run.application_name, run.id)).collect::<Vec<_>>().join(", ")
            ));
            let names: Vec<String> = forced.into_iter().map(|run| run.application_name).collect();
            patch_cycle::run_forced_unattended(&mut handler, policy, &mut state, &names);
        }
        Ok(_) => {}
        Err(err) => logging::warn(&format!("could not check for forced patch runs: {err:#}")),
    }

    let plan = UnattendedPlan::for_host(is_server);
    if let Some(reason) = plan.stand_down {
        logging::info(&format!("not running the scheduled patch cycle or retries: {reason}"));
        return;
    }

    patch_cycle::run_unattended(&mut handler, policy, &mut state);

    // Failed patches whose backoff is over. On a server this check-in is the only thing that can
    // retry them, so a 15-minute wait is really "the next hourly check-in". After `run_unattended`
    // so a cycle that was due has already covered them, and not through it, so the retry never
    // touches the schedule. See `retry_state`.
    let retries = state.due_retries();
    if !retries.is_empty() {
        logging::info(&format!("retrying failed patch(es): {}", retries.join(", ")));
        patch_cycle::run_forced_unattended(&mut handler, policy, &mut state, &retries);
    }
}

/// What the root service's unattended check-in runs once it has collected an administrator's forced runs, which it
/// always does. Pure, so it is pinned by tests.
///
/// **On a server, nothing more** (IP-1128). This check-in used to treat a headless server as "nobody logged in" and run
/// the whole scheduled cycle — the `apt`/`dnf` upgrade and every application — whenever it fell due, at any hour, and
/// retry what failed. A server's patching is its administrators' to start from the admin console, and a forced run is
/// exactly that. A desktop nobody is logged in to is unchanged: `stand_down` is `None` and the cycle runs as before.
#[derive(Debug, PartialEq, Eq)]
struct UnattendedPlan {
    /// Why the scheduled cycle and the retries are skipped, logged once per check-in; `None` runs them.
    stand_down: Option<&'static str>,
}

impl UnattendedPlan {
    fn for_host(is_server: bool) -> UnattendedPlan {
        UnattendedPlan { stand_down: is_server.then_some(SERVER_STANDS_DOWN) }
    }
}

/// The log line's reason, shared by `UnattendedPlan` and the silent pass so both say the same thing.
const SERVER_STANDS_DOWN: &str = "this is a server (it does not boot to a graphical login: no graphical.target with a display manager), patched only from the admin console";

/// The server patch run (IP-1131): the server said `serverPatching.patchNow` and this host is a server. See
/// `server_patch` for the order and the restart rule; this supplies the Linux steps. It runs what `run_unattended`
/// would (the package manager's OS upgrade and every pending application, software titles left to `act_on_assigned`),
/// without the `is_due` gate, the per-user heartbeat or the schedule: a run was asked for, and a server's schedule is
/// not used. Each step reports its own outcome, as on every other path. Called with the privileged lock held.
fn run_server_patch(client: &reqwest::blocking::Client, config: &Config, serial_number: &str, identity: &AgentIdentity) {
    let mut steps = LinuxServerRun { handler: ServiceHandler::new(client, config, serial_number, identity), apps: Vec::new() };
    use server_patch::{Outcome, Restart};
    match server_patch::run(&mut steps, || i64::try_from(schedule::now_epoch()).unwrap_or_default()) {
        Outcome::Held(reason) => logging::info(&format!("the server says patch now, but the run waits: {reason}")),
        Outcome::CutShort => logging::info("server patch run cut short; no finish is recorded"),
        Outcome::Ran { restart: Restart::NotNeeded } => logging::info("server patch run finished; no restart is needed"),
        Outcome::Ran { restart: Restart::Order } => logging::info("server patch run finished; restarting"),
        Outcome::Ran { restart: Restart::AlreadyOrdered } => {
            logging::info("server patch run finished; the restart an earlier run ordered has not happened yet, so no second one is ordered")
        }
        Outcome::Ran { restart: Restart::StillNeededAfterRestart } => logging::warn(
            "server patch run finished; a restart is still needed although the host has booted since a run ordered one, \
             so it is not restarted again and is left to an administrator (Restart Needed on the host)",
        ),
    }
}

/// The Linux half of a server patch run.
struct LinuxServerRun<'a> {
    handler: ServiceHandler<'a>,
    /// The work list, fetched with the OS check so the plan is the one `run_unattended` would act on.
    apps: Vec<PlannedApp>,
}

impl server_patch::Steps for LinuxServerRun<'_> {
    /// Nothing on Linux holds it: maintenance is the server's to apply (it answers `patchNow` false), and the privileged
    /// lock this runs under already keeps every other package-manager run out.
    fn hold(&mut self) -> Option<String> {
        None
    }

    fn install_os_updates(&mut self) {
        let work = match self.handler.plan() {
            Ok(work) => work.without_actions(),
            Err(err) => {
                logging::warn(&format!("server patch run: could not fetch the work list, so no applications are patched: {err:#}"));
                // The OS check is the package manager's own, which needs no server.
                Plan { apps: Vec::new(), os_update_available: os_update::check_available().unwrap_or(false) }
            }
        };
        self.apps = work.apps;
        if !work.os_update_available {
            logging::info("server patch run: no OS update is waiting");
            return;
        }
        logging::info("server patch run: installing OS updates");
        // Reports either outcome to the server itself.
        if let Err(err) = self.handler.install_os_updates() {
            logging::error(&format!("server patch run: could not install OS updates: {err:#}"));
        }
    }

    fn patch_applications(&mut self) {
        if self.apps.is_empty() {
            logging::info("server patch run: no application is waiting");
        }
        for app in std::mem::take(&mut self.apps) {
            logging::info(&format!("server patch run: patching {}", app.application_name));
            // Re-fetches, re-verifies and reports either outcome itself; whether it is open is not asked.
            if let Err(err) = self.handler.patch_application(&app.application_name) {
                logging::error(&format!("server patch run: failed to patch {}: {err:#}", app.application_name));
            }
        }
    }

    /// `/var/run/reboot-required` (Debian and Ubuntu, or a newer kernel than the running one where nothing writes that
    /// flag) or `needs-restarting -r` (the RHEL family) — `os_update::restart_state`, the same answer the check-in reports
    /// as `restartRequired`. A host that cannot say is not restarted.
    fn restart_needed(&mut self) -> bool {
        os_update::restart_state().is_some_and(|state| state.required)
    }

    fn last_boot(&mut self) -> Option<i64> {
        system_info::last_boot_epoch()
    }

    fn restart_ordered_at(&mut self) -> Option<i64> {
        server_patch::load_restart_ordered(&config::server_run_restart_ordered_path())
    }

    fn set_restart_ordered_at(&mut self, ordered_at: Option<i64>) {
        if let Err(err) = server_patch::save_restart_ordered(&config::server_run_restart_ordered_path(), ordered_at) {
            logging::warn(&format!("could not keep the server patch run's restart guard: {err}"));
        }
    }

    fn record_finished(&mut self, finished_utc: &str) {
        if let Err(err) = server_patch::save_finished(&config::server_run_finished_path(), finished_utc) {
            logging::warn(&format!("could not keep the server patch run's finish time, so the server is not told of it: {err}"));
        }
    }

    fn restart(&mut self) -> bool {
        match std::process::Command::new("systemctl").arg("reboot").status() {
            Ok(status) if status.success() => true,
            Ok(status) => {
                logging::error(&format!("server patch run: systemctl reboot exited with {status}"));
                false
            }
            Err(err) => {
                logging::error(&format!("server patch run: could not run systemctl reboot: {err}"));
                false
            }
        }
    }
}

/// The queue-draining service's job (`kintsugi-agent-queue.service`, triggered by
/// `kintsugi-agent-queue.path` the moment a request file appears). Deliberately *not* the same
/// unit as the check-in above: a per-user process asks for one application at a time, and running
/// a whole registration pass per application would make patching a dozen applications a dozen
/// full check-ins.
///
/// This is where the macOS agent's `WatchPaths` idea ends up. There, the path watch re-runs the
/// entire daemon, which is affordable because the queue only ever carries one kind of request and
/// only once per cycle. The one request that *does* ask for a full check-in is
/// `RequestKind::CheckIn` — the menu's "Check In Now" — and it gets exactly one, from
/// `ServiceHandler::check_in`.
fn run_queue_service() -> Result<()> {
    let config = Config::load();
    logging::init(&config::daemon_log_path());

    let Some(_privileged) = lock::acquire(PRIVILEGED_LOCK_TIMEOUT) else {
        // Not an error, and not a dropped request either: the path unit re-triggers as long as a
        // request file is still there, so whatever is waiting gets served on the next pass.
        logging::info("another kintsugi-agent invocation is already running; leaving the queue for the next trigger");
        return Ok(());
    };

    let serial_number = system_info::serial_number().context("could not determine a unique identity for this host")?;

    // Reads the identity the check-in already enrolled — this entry point never enrolls one
    // itself, since enrollment belongs with the registration it is part of.
    let Some(identity) = identity::load(&config::identity_dir()) else {
        logging::warn("no enrolled agent identity yet; leaving queued requests for a later trigger");
        return Ok(());
    };

    let client = identity::build_client(Duration::from_secs(30), Some(&identity)).context("failed to build HTTP client")?;
    let mut handler = ServiceHandler::new(&client, &config, &serial_number, &identity);

    queue::process_queue(&config::queue_dir(), &mut handler);

    Ok(())
}

/// The root service's implementation of the queue protocol: the half that holds this host's
/// identity and the privileges to act.
///
/// Used from both root entry points — answering a per-user process's requests in
/// `run_queue_service`, and driving the cycle directly in
/// `patch_unattended_if_nobody_is_logged_in`. That reuse is the point of `RequestHandler` being a
/// trait: `patch_cycle` runs the identical sequence either way, and only the thing on the far side
/// of each call differs.
struct ServiceHandler<'a> {
    client: &'a reqwest::blocking::Client,
    config: &'a Config,
    serial_number: &'a str,
    identity: &'a AgentIdentity,
}

impl<'a> ServiceHandler<'a> {
    fn new(client: &'a reqwest::blocking::Client, config: &'a Config, serial_number: &'a str, identity: &'a AgentIdentity) -> Self {
        Self { client, config, serial_number, identity }
    }

    /// The application half of [`RequestHandler::plan`], without the OS update check — the macOS
    /// agent's `patch_cycle::plan_applications`.
    fn planned_apps(&self) -> Result<Vec<PlannedApp>> {
        Ok(self.planned_apps_with_signatures()?.into_iter().map(|(app, _)| app).collect())
    }

    /// [`Self::planned_apps`], each with the signature over what its row runs
    /// (`UpgradeStatus::run_signature`), which only the silent pass reads.
    fn planned_apps_with_signatures(&self) -> Result<Vec<(PlannedApp, Option<String>)>> {
        let statuses = upgrade::fetch_upgrade_statuses(self.client, self.config, self.serial_number)?;
        // One pass over /proc for the whole plan; each silent patch re-checks its own row
        // immediately before running (see `patch_cycle::run_silent`).
        let running = running_apps::Snapshot::take()
            .inspect_err(|err| logging::warn(&format!("could not read /proc, so every application is treated as open: {err:#}")))
            .ok();
        Ok(statuses
            .into_iter()
            // A software title's actionable install or uninstall is included — not a self-service
            // one, which only the person at the keyboard asks for — so a forced run ("Run now") can
            // find it; the scheduled cycles drop it again with `Plan::without_actions`.
            .filter(|status| {
                if status.is_action() {
                    !status.self_service && upgrade::is_actionable(status, self.identity)
                } else {
                    upgrade::is_patchable(status, self.identity)
                }
            })
            .map(|status| {
                let signature = status.run_signature().map(str::to_string);
                let app = PlannedApp {
                    open: running.as_ref().and_then(|running| running.is_open(status.application_identifier.as_deref())),
                    application_name: status.application_name,
                    latest_version: status.latest_version,
                    application_identifier: status.application_identifier,
                    action: status.action,
                };
                (app, signature)
            })
            .collect())
    }
}

impl RequestHandler for ServiceHandler<'_> {
    fn plan(&mut self) -> Result<Plan> {
        let apps = self.planned_apps()?;

        let os_update_available = os_update::check_available().unwrap_or_else(|err| {
            logging::warn(&format!("could not check for OS updates: {err:#}"));
            false
        });

        Ok(Plan { apps, os_update_available })
    }

    /// Asks the server what an administrator has forced against this host, and consumes it in the
    /// same call — see `forced_patch_run::collect`. This side is the one that can ask: the per-user
    /// process holds no identity and makes no network call at all, so it relays this through the
    /// queue exactly as it does a plan.
    ///
    /// Nothing is *run* here. The answer is a list of names, and the per-user process turns it into
    /// an ordinary `AppPatch` request per application, which comes straight back to
    /// `patch_application` below — where the work list is re-fetched from the server and every
    /// signature re-verified. That is what keeps a forced run an urgency override rather than a
    /// trust override.
    fn forced_patch_runs(&mut self) -> Result<Vec<forced_patch_run::ForcedPatchRun>> {
        forced_patch_run::collect(self.client, self.config, self.serial_number)
    }

    /// Re-fetches this host's upgrade paths and verifies the signature before running anything —
    /// the request that got here named an application and nothing more, so this is where that name
    /// becomes something runnable, against the server's answer rather than the requester's.
    ///
    /// A software title's action row is accepted as well as an upgrade (`upgrade::find_runnable`),
    /// which is all "Run now" and a click in the menu's "Install software" list needed on this side:
    /// both arrive as this same request.
    fn patch_application(&mut self, application_name: &str) -> Result<()> {
        let statuses = upgrade::fetch_upgrade_statuses(self.client, self.config, self.serial_number)?;
        let status = upgrade::find_runnable(&statuses, application_name, self.identity)
            .with_context(|| format!("the server has no signed, patchable upgrade path or software title for {application_name}"))?;

        if let Err(err) = upgrade::patch_one(status, self.identity) {
            // Reported from here rather than by the per-user process, for the same reason the
            // success below is: this is the one place a script actually runs, and the only side
            // holding the identity every agent-only route requires. `QueueClient` merely relays
            // the verdict, so a failure is recorded exactly once.
            //
            // Note what sits *above* this line and so is never reported: an unreachable server, and
            // an application with no signed, patchable upgrade path. Those are configuration
            // problems rather than bugs in a script, and the Failed Updates screen exists for the
            // ones a human or the AI can fix.
            let outcome = Err(err);
            upgrade::report_outcome(self.client, self.config, self.serial_number, status, &outcome);
            return outcome;
        }
        upgrade::report_outcome(self.client, self.config, self.serial_number, status, &Ok(()));

        // An install or an uninstall changes what is on this host, so the server is told now
        // rather than at the next hourly check-in — the same as `upgrade::act_on_assigned` does.
        if status.is_action() {
            report_inventory(self.client, self.config, self.serial_number);
        }

        Ok(())
    }

    fn install_os_updates(&mut self) -> Result<()> {
        if let Err(err) = os_update::install() {
            // Reported from here, the one place the install runs, so the admin UI can say why a host
            // is not updating rather than showing it as merely waiting. See `os_update::report_failed`.
            os_update::report_failed(self.client, self.config, self.serial_number, &err);
            return Err(err);
        }
        // Read after the install, so a kernel that was just updated is reported as needing a
        // restart straight away rather than at the next hourly check-in.
        os_update::report_patched(self.client, self.config, self.serial_number, os_update::restart_state().as_ref());
        os_catch_up::record_success(&config::os_update_state_path(), schedule::now_epoch());
        Ok(())
    }

    /// Answers a [`RequestKind::CheckIn`]: the same check-in the timer runs on the hour, brought
    /// forward. Legitimate here because `run_queue_service` holds the privileged lock for its whole
    /// invocation, exactly as `run_daemon` does — see `check_in`'s own requirement. Builds its own
    /// client rather than reusing `self.client`, because a check-in may *enroll* (the identity this
    /// handler was given could be one the server has since refused) and the client has to follow.
    fn restart_now(&mut self) -> Result<String> {
        restart_schedule::restart_now()
    }

    fn browser_prompt(&mut self, body: &str) -> Result<String> {
        Ok(browser_probe::answer(body))
    }

    fn check_in(&mut self) -> Result<String> {
        check_in(self.config, CheckInTrigger::Requested)?;
        Ok(format!("checked in as {} (agent {})", self.serial_number, env!("CARGO_PKG_VERSION")))
    }
}

/// The per-user process's implementation of the same protocol: every call is a round-trip through
/// the queue to the root service. It holds no identity, makes no network call, and never sees a
/// script or a signature.
struct QueueClient {
    queue_dir: std::path::PathBuf,
}

impl RequestHandler for QueueClient {
    fn plan(&mut self) -> Result<Plan> {
        let result = queue::submit(&self.queue_dir, RequestKind::Plan, "", PLAN_TIMEOUT)?;
        if !result.success {
            anyhow::bail!("the kintsugi-agent service could not work out what is pending: {}", result.output.trim());
        }
        result.data.context("the service answered a plan request without a plan")
    }

    /// Present for the trait, and not what actually polls.
    ///
    /// A forced run is collected on its own thread (`forced_patch_run::spawn_poller`) rather than
    /// from inside a cycle, because it is what *starts* one — so nothing in `patch_cycle` calls
    /// this. Both go through `forced_patch_run::ask_service`, so there is one shape on the wire
    /// whichever side asks.
    fn forced_patch_runs(&mut self) -> Result<Vec<forced_patch_run::ForcedPatchRun>> {
        forced_patch_run::ask_service(&self.queue_dir)
    }

    fn patch_application(&mut self, application_name: &str) -> Result<()> {
        let result = queue::submit(&self.queue_dir, RequestKind::AppPatch, application_name, APP_PATCH_TIMEOUT)?;
        if !result.success {
            anyhow::bail!("{}", result.output.trim());
        }
        Ok(())
    }

    fn run_action(&mut self, application_name: &str) -> Result<()> {
        let result = queue::submit(&self.queue_dir, RequestKind::AppPatch, application_name, upgrade::ACTION_WAIT)?;
        if !result.success {
            anyhow::bail!("{}", result.output.trim());
        }
        Ok(())
    }

    fn install_os_updates(&mut self) -> Result<()> {
        let result = queue::submit(&self.queue_dir, RequestKind::OsUpdate, "", OS_UPDATE_TIMEOUT)?;
        if !result.success {
            anyhow::bail!("{}", result.output.trim());
        }
        Ok(())
    }

    fn check_in(&mut self) -> Result<String> {
        let result = queue::submit(&self.queue_dir, RequestKind::CheckIn, "", checkin_schedule::CHECK_IN_TIMEOUT)?;
        if !result.success {
            anyhow::bail!("{}", result.output.trim());
        }
        Ok(result.output)
    }
}

/// The per-user process's job (`--agent`, run by `kintsugi-agent-ui.service` in the logged-in
/// user's own systemd manager): tracks the fleet-wide patching policy and drives the
/// confirm/delay/patch flow once it's due, plus the notification-area icon (progress / next
/// check-in / next due / Check In Now / Patch Now).
///
/// Like the Windows tray process and unlike the macOS one, it holds no mutual-TLS identity and
/// makes **no network call at all**: it reads the policy out of the cache the root service writes,
/// and asks that service for the work list and for each patch over the queue. See `queue` for why.
///
/// Splits into two threads for the same reason the macOS agent does, though not under the same
/// duress: there, any UI *must* live on the main thread and be driven by a Cocoa event loop. Here
/// nothing imposes that — but the scheduler still needs to block on queue round-trips, 5-minute
/// warnings and modal dialogs, so keeping it off the thread that owns the icon keeps the icon
/// responsive. The two talk one direction each: the scheduler pushes `AgentStatus` and
/// `CheckInStatus` updates to the menu (`report`), and a click on "Check In Now" or "Patch Now"
/// sends a `MenuAction` back over `menu_rx`.
fn run_ui_agent() -> Result<()> {
    let config = Config::load();
    let state_dir = config::user_state_dir()?;
    logging::init(&state_dir.join("agent.log"));
    logging::info(&format!(
        "kintsugi-agent (--agent) starting; api_base_url={} state_dir={}",
        config.api_base_url,
        state_dir.display()
    ));

    // Everything this process exists to do — the confirm/delay dialog, the progress window, the
    // notification-area icon — needs a display to do it on. Without one there is nothing here
    // that the root service isn't already doing better, and staying alive would be actively
    // harmful: this process's heartbeat is what tells the root service to leave the schedule
    // alone (see `patch_unattended_if_nobody_is_logged_in`), so an SSH login to a server would
    // otherwise stop that server patching itself for as long as the session lasted.
    //
    // The unit that starts this is ordered after `graphical-session.target` precisely so this
    // check normally passes; it's here for the case where a session manager reaches that target
    // without importing its environment into systemd, and for anyone running `--agent` by hand.
    if !has_a_display() {
        logging::info("no graphical session (neither DISPLAY nor WAYLAND_DISPLAY is set) — nothing for the per-user agent to do here");
        return Ok(());
    }

    let queue_dir = config::queue_dir();
    if !queue_dir.is_dir() {
        // Not necessarily missing — far more often unreachable. `is_dir` cannot distinguish the
        // two from here: the queue is a drop-box inside a state directory this process is not
        // allowed to *list*, so a parent without its execute bit fails the traversal and reports
        // exactly as an absent directory would. 0.5.0 shipped with that parent at `0700` and this
        // warning claiming the service wasn't installed, on hosts where it was installed and
        // checking in fine. See `config::repair_directory_modes`, which is what now fixes it.
        logging::warn(&format!(
            "the request queue directory {} is not reachable (missing, or a parent directory that cannot be traversed) — nothing can be patched from here until the root service's next check-in repairs it",
            queue_dir.display()
        ));
    }

    let policy_cache_path = config::policy_cache_path();
    let schedule_state_path = state_dir.join("schedule.json");

    let (menu_tx, menu_rx) = mpsc::channel();
    let report: StatusReporterFn = tray_menu::report_status;

    // A third thread, for the display half of remote control: the consent dialog, the screen capture
    // and the input injection, all of which need this session's display and none of which the root
    // side can do. It talks to the root agent over a unix socket rather than to the server, because
    // this process still holds no identity — see `remote_ipc`.
    //
    // It returns immediately on a session it cannot serve (Wayland, or no display), which is what
    // leaves the host reporting as unreachable rather than offering a session that would show a
    // black screen.
    std::thread::spawn(remote_session::run);

    // The browser relaunch notice's two threads: they poll the root service while `browser-relaunch-enabled` exists.
    browser_prompt::spawn_ui();

    // The wait for a first policy happens on the scheduler's thread, not here, so the icon appears
    // immediately — see `wait_for_policy` for what used to happen instead.
    std::thread::spawn(move || {
        let current_policy = wait_for_policy(&policy_cache_path, &queue_dir, &menu_rx, report);
        let state = ScheduleState::load_or_default(&schedule_state_path, &current_policy);
        run_scheduler(current_policy, state, schedule_state_path, queue_dir, policy_cache_path, menu_rx, report);
    });

    // Blocks for the rest of the process's life — this call never returns normally.
    tray_menu::run(menu_tx)
}

/// Blocks until the root service has published a patching policy, which is the first thing the
/// scheduler needs and the one thing this process cannot fetch for itself: it holds no mutual-TLS
/// identity (see `config::identity_dir`) and `/api/patching-policy` is inside nginx's
/// client-certificate regex, so the only thing an attempt from here could produce is a 403.
///
/// Ordinarily this returns on the first look. `register_and_report` fetches the policy *before*
/// registration and unconditionally, precisely so that a later failure cannot starve this process —
/// so on Linux the wait is narrower than the Windows agent's identically-named function, where the
/// refresh is the last step of a check-in and any earlier failure leaves no cache at all. What is
/// left here is the first-ever check-in on a host whose policy GET itself failed with nothing
/// cached to fall back on.
///
/// Narrow, but it used to be silent. This ran in `run_ui_agent` ahead of `tray_menu::run`, so until
/// a policy arrived there was **no notification-area icon at all** — no error, no waiting state,
/// nothing but a line in `agent.log` — and the next root check-in was an hour away. The Windows
/// agent shipped the same shape and it cost an afternoon on a host dropping about 40% of its
/// connections: correct behaviour at every layer that looked, to the person in front of it, like an
/// agent that had not installed. The icon now goes up first and this reports `WaitingForPolicy`
/// behind it.
///
/// Servicing `menu_rx` here rather than sleeping is the other half. "Check In Now" is what asks the
/// root service to try again, so it is the one action that can end this state from the outside;
/// leaving it unanswered would be a live-looking item that did nothing until the wait was already
/// over. "Patch Now" is greyed by `AgentStatus::WaitingForPolicy`.
fn wait_for_policy(
    policy_cache_path: &std::path::Path,
    queue_dir: &std::path::Path,
    menu_rx: &mpsc::Receiver<MenuAction>,
    report: StatusReporterFn,
) -> policy::PatchingPolicy {
    if let Some(policy) = policy::load_cached(policy_cache_path) {
        return policy;
    }

    logging::info("waiting for the kintsugi-agent service to publish the patching policy");
    report(AgentStatus::WaitingForPolicy);
    show_scheduled_check_in();

    loop {
        // Recorded even while waiting, exactly as it was before this wait moved off the main
        // thread: a host whose per-user agent is up but hasn't yet seen its first policy is
        // emphatically not a host the root service should start patching behind its back. See
        // `patch_unattended_if_nobody_is_logged_in`.
        queue::record_heartbeat(queue_dir);

        match menu_rx.recv_timeout(AGENT_POLL_INTERVAL) {
            Ok(MenuAction::CheckInNow) => {
                logging::info("Check In Now clicked while waiting for a policy");
                tray_menu::report_check_in(CheckInStatus::InProgress);
                checkin_schedule::request_now(queue_dir);
                show_scheduled_check_in();
            }
            // Nothing about installing an offered title needs a patching policy — the root service
            // fetches and verifies the row itself — so this is served here as everywhere else.
            Ok(MenuAction::Install(index)) => install_self_service(queue_dir, index),
            // Greyed while this state is showing, so this only happens for a click already on its
            // way. Saying so beats silence for an action the user just took — the same reasoning
            // `run_scheduler` applies to a Patch Now that arrives mid-cycle.
            Ok(MenuAction::PatchNow) => {
                logging::info("Patch Now ignored: no patching policy has reached this host yet");
                dialogs::notify("Kintsugi Patching", "Waiting for the first check-in to fetch this fleet's patching policy.");
            }
            Err(mpsc::RecvTimeoutError::Timeout) => {}
            Err(mpsc::RecvTimeoutError::Disconnected) => {
                // As in `run_scheduler`: the sender lives in tray_menu for the life of the process,
                // so this should never happen, but polling beats spinning on an instant error.
                logging::error("menu action channel disconnected unexpectedly");
                std::thread::sleep(AGENT_POLL_INTERVAL);
            }
        }

        if let Some(policy) = policy::load_cached(policy_cache_path) {
            logging::info("the root service published a patching policy; scheduling resumes");
            return policy;
        }
        logging::info("waiting for the kintsugi-agent service to publish the patching policy");
    }
}

/// A click in the menu's "Install software" list: asks the root service to install the offered
/// title, and tells the person who clicked how it went — in a notification, and in the title's row
/// (`tray_menu::report_install`), which the click itself already set to "Installing…".
///
/// The request is the ordinary `AppPatch`, carrying only the name — the root service re-fetches the
/// row and verifies the script, the action and every secret before running anything (see
/// `ServiceHandler::patch_application`), so this process never handles a script or a secret. On a
/// thread of its own, because the answer can take up to `upgrade::ACTION_WAIT` and the scheduler
/// must stay free for the menu — and the heartbeat — meanwhile. Kept in step with the other two
/// agents' `install_self_service`.
fn install_self_service(queue_dir: &std::path::Path, index: usize) {
    let Some(name) = self_service::shown_name(index) else {
        logging::warn(&format!("Install software item {index} no longer names anything; ignoring the click"));
        return;
    };
    logging::info(&format!("asking the root service to install the self-service title {name}"));
    dialogs::notify("Kintsugi", &format!("Installing {name}. You'll be told when it's done."));

    let queue_dir = queue_dir.to_path_buf();
    std::thread::spawn(move || match queue::submit(&queue_dir, RequestKind::AppPatch, &name, upgrade::ACTION_WAIT) {
        Ok(result) if result.success => {
            logging::info(&format!("self-service install of {name} finished"));
            tray_menu::report_install(&name, tray_menu::InstallState::Installed);
            dialogs::notify("Kintsugi", &format!("{name} is installed."));
        }
        Ok(result) => {
            logging::error(&format!("self-service install of {name} failed: {}", result.output.trim()));
            tray_menu::report_install(&name, tray_menu::InstallState::Failed);
            dialogs::notify("Kintsugi", &format!("{name} couldn't be installed. If this keeps happening, contact IT."));
        }
        Err(err) => {
            logging::error(&format!("could not ask the root service to install {name}: {err:#}"));
            tray_menu::report_install(&name, tray_menu::InstallState::Failed);
            dialogs::notify("Kintsugi", &format!("{name} couldn't be installed. Try again later."));
        }
    });
}

/// The restart notices (IP-1340): re-reads the root service's schedule each tick and shows each notice once per
/// `restart_at`, remembered in `shown`. See `restart_schedule`.
fn show_restart_notice(shown: &mut Option<(u64, restart_schedule::Notice)>) {
    use restart_schedule::Notice;
    let Some(schedule) = restart_schedule::load(&config::restart_schedule_path()) else {
        *shown = None;
        return;
    };
    let already = shown.filter(|(at, _)| *at == schedule.restart_at).map(|(_, notice)| notice);
    // A put-back schedule has a new `restart_at` and is `waiting`: its notice is the Waiting one, said once, not every ten minutes.
    let already = if schedule.waiting && already.is_none() { shown.map(|(_, n)| n).filter(|n| *n == Notice::Waiting) } else { already };
    let Some(notice) = restart_schedule::due(&schedule, schedule::now_epoch(), already) else { return };
    *shown = Some((schedule.restart_at, notice));
    let at = restart_schedule::local_hhmm(schedule.restart_at);
    let text = restart_schedule::notice_text(notice, &at);
    match notice {
        // The hourly question (regular schedule). On a thread of its own: it waits up to ten minutes for an answer, and this
        // tick must go on. "Later", a closed window and the timeout all do nothing: the next question is an hour away and
        // `restart_at` never moves.
        Notice::Reminder(_) => {
            // One question at a time: a second would open beside the first if `restart_at` changed while it was up.
            static QUESTION_OPEN: std::sync::atomic::AtomicBool = std::sync::atomic::AtomicBool::new(false);
            if QUESTION_OPEN.compare_exchange(false, true, std::sync::atomic::Ordering::SeqCst, std::sync::atomic::Ordering::SeqCst).is_err() {
                return;
            }
            std::thread::spawn(move || {
                struct Open;
                impl Drop for Open {
                    fn drop(&mut self) {
                        QUESTION_OPEN.store(false, std::sync::atomic::Ordering::SeqCst);
                    }
                }
                let _open = Open;
                match dialogs::ask_titled("Kintsugi restart", &text, "Restart now", "Later", 600) {
                Ok(Some(true)) => {
                    logging::info("the person chose Restart now");
                    match queue::submit(&config::queue_dir(), RequestKind::RestartNow, "", Duration::from_secs(60)) {
                        Ok(result) if result.success => {}
                        Ok(result) => dialogs::notify("Kintsugi restart", &format!("Kintsugi could not restart this computer now: {}.", result.output.trim())),
                        Err(err) => {
                            logging::warn(&format!("Restart now could not be sent: {err:#}"));
                            dialogs::notify("Kintsugi restart", "Kintsugi could not restart this computer now. It will do it at the time shown.");
                        }
                    }
                }
                Ok(_) => {}
                Err(err) => logging::warn(&format!("could not ask about restarting: {err:#}")),
                }
            });
        }
        _ => dialogs::notify("Kintsugi restart", &text),
    }
}

/// Puts the root service's hourly minute back on the menu's "Next check-in" line, which also
/// un-greys both actions after a `CheckInStatus::InProgress`. `run_scheduler` gets this for free by
/// clearing `shown_check_in` and letting its next tick recompute; the wait above has no such tick.
fn show_scheduled_check_in() {
    tray_menu::report_check_in(CheckInStatus::Scheduled {
        next_epoch: checkin_schedule::next_check_in_epoch(&config::checkin_schedule_path()),
    });
}


/// How a patch cycle is started — `patch_cycle::run` for a naturally due one, `run_now` for a
/// "Patch Now" click. Their signatures are identical, so `spawn_cycle` is handed whichever one is
/// meant rather than a flag to branch on.
type CycleFn = fn(&mut QueueClient, &policy::PatchingPolicy, &mut ScheduleState, &StatusReporter);

/// Runs one patch cycle on its own thread, handing it the schedule state for the duration and
/// getting it back when it finishes.
///
/// A thread rather than a plain call, because the confirmation dialog stands there for a whole
/// delay period and the scheduler used to be parked inside it for all of it. Three things went
/// wrong while it was: the "Next check-in" line stopped updating, a menu click sat in the channel
/// until the dialog came down (which from the menu looks like the item did nothing — the reason
/// this changed), and — Linux's own, and the worst of them — the heartbeat above lapsed after
/// `queue::HEARTBEAT_MAX_AGE`, so the root service concluded nobody was logged in and patched
/// *unattended* under a user who had the prompt open.
///
/// The state goes *with* the cycle rather than being shared behind a lock: a mutex held for the
/// hours a dialog can stand there would have moved the block rather than removed it, since
/// `is_due` would then be the thing waiting. So `state` being `None` in `run_scheduler`'s loop is
/// exactly "a cycle is in flight", and it is what stops a second one starting.
///
/// Everything else is cheap to hand over: the policy is a small struct, `report` is a function
/// pointer, and the queue client is a directory path. A cycle therefore works from the policy as
/// it was when it started, which is the same thing the previous arrangement did — the loop's
/// re-read only ever affected the *next* cycle.
fn spawn_cycle(
    cycle: CycleFn,
    queue_dir: &std::path::Path,
    policy: &policy::PatchingPolicy,
    mut state: ScheduleState,
    report: StatusReporterFn,
) -> std::thread::JoinHandle<ScheduleState> {
    let mut handler = QueueClient { queue_dir: queue_dir.to_path_buf() };
    let policy = policy.clone();
    std::thread::spawn(move || {
        cycle(&mut handler, &policy, &mut state, &report);
        state
    })
}

/// `spawn_cycle` for a forced run — see `patch_cycle::run_forced`.
///
/// A second function rather than another `CycleFn`, because a forced run carries something the
/// other two do not: the list of applications an administrator named. `CycleFn` is a plain function
/// pointer precisely so the scheduler hands over *which* cycle without a flag to branch on, and
/// widening it to a closure to carry one argument would cost that everywhere. Everything else here
/// — the thread, the state by ownership, the join site — is `spawn_cycle`'s, for its reasons.
///
/// Kept identical in the other two agents.
fn spawn_forced_cycle(
    queue_dir: &std::path::Path,
    policy: &policy::PatchingPolicy,
    mut state: ScheduleState,
    report: StatusReporterFn,
    application_names: Vec<String>,
) -> std::thread::JoinHandle<ScheduleState> {
    let mut handler = QueueClient { queue_dir: queue_dir.to_path_buf() };
    let policy = policy.clone();
    std::thread::spawn(move || {
        patch_cycle::run_forced(&mut handler, &policy, &mut state, &report, &application_names);
        state
    })
}

/// `spawn_forced_cycle` for a retry of a failed patch — see `patch_cycle::run_retry`, which is why
/// it is not the same function: a retry shows nothing, and an administrator's forced run does.
///
/// Kept identical in the other two agents.
fn spawn_retry_cycle(
    queue_dir: &std::path::Path,
    policy: &policy::PatchingPolicy,
    mut state: ScheduleState,
    report: StatusReporterFn,
    application_names: Vec<String>,
) -> std::thread::JoinHandle<ScheduleState> {
    let mut handler = QueueClient { queue_dir: queue_dir.to_path_buf() };
    let policy = policy.clone();
    std::thread::spawn(move || {
        patch_cycle::run_retry(&mut handler, &policy, &mut state, &report, &application_names);
        state
    })
}

/// Whether a due cycle may start now, which turns on whether its confirmation dialog would be
/// seen — see `presence`. Logs the hold when it begins and again when it lifts, and nothing in
/// between: `held_for` is the reason last logged, kept by the caller across ticks.
///
/// Only the automatic entry point asks. "Patch Now" is a click, so somebody is looking; a forced
/// run is an administrator's decision that the interruption is warranted, and it shows nothing
/// that needs an answer (see `patch_cycle::run_forced`). The root service's unattended cycle
/// never asks either: it runs precisely because nobody is logged in to see anything. Kept
/// identical in the other two agents.
fn prompt_can_be_seen(held_for: &mut Option<String>) -> bool {
    match presence::obstruction() {
        Some(reason) => {
            if held_for.as_deref() != Some(reason.as_str()) {
                logging::info(&format!("patch cycle is due, but held until its prompt can be seen: {reason}"));
                *held_for = Some(reason);
            }
            false
        }
        None => {
            if held_for.take().is_some() {
                logging::info("the screen can be seen again; starting the held patch cycle");
            }
            true
        }
    }
}

/// The background half of `run_ui_agent` — see its doc comment for why this is a separate
/// thread. Reports its state to the notification area via `report` at every meaningful
/// transition, and treats a "Patch Now" click the same as a naturally due cycle except it skips
/// the confirm/delay step entirely (see `patch_cycle::run_now`). A "Check In Now" click goes to
/// the root service through the queue (see `checkin_schedule::request_now`).
fn run_scheduler(
    mut current_policy: policy::PatchingPolicy,
    state: ScheduleState,
    schedule_state_path: std::path::PathBuf,
    queue_dir: std::path::PathBuf,
    policy_cache_path: std::path::PathBuf,
    menu_rx: mpsc::Receiver<MenuAction>,
    report: StatusReporterFn,
) {
    report(AgentStatus::Idle { next_due_epoch: state.next_due_epoch() });

    // `None` for exactly as long as a cycle owns the schedule state — see `spawn_cycle`, which is
    // also why this loop can be sure it is never running two.
    let mut state = Some(state);
    let mut in_flight: Option<std::thread::JoinHandle<ScheduleState>> = None;

    // Forced patch runs are collected on a thread of their own, and less often than a tick — see
    // `forced_patch_run::spawn_poller` and `POLL_INTERVAL` for why the systemd unit behind the queue
    // makes both true here and in neither of the other two agents.
    let forced_rx = forced_patch_run::spawn_poller(forced_patch_run::POLL_INTERVAL);

    // What the poller has collected and no cycle has run yet. A buffer rather than a straight read,
    // because the poller keeps collecting while a cycle is in flight — the schedule state is inside
    // that cycle (see `spawn_cycle`), so there is nothing to start a second one with — and an
    // instruction the server has already marked collected has nowhere else to come back from.
    let mut pending_forced: Vec<String> = Vec::new();

    // The root service's schedule, as last shown in the menu. Re-read every tick — the service
    // persists a minute on its first run and the server may move it on any check-in — but only
    // pushed to the menu when the answer changes, which is once an hour: `tray_menu::format_due`
    // shells out to `date`, and there is no reason to do that once a minute for a line that has
    // not moved.
    let checkin_schedule_path = config::checkin_schedule_path();
    let mut shown_check_in: Option<CheckInStatus> = None;

    // Why a due cycle is being held rather than started — see `prompt_can_be_seen`. Kept across
    // ticks only so the hold is logged when it begins and when it ends, not once a minute.
    let mut held_for: Option<String> = None;

    // The menu's "Install software" list, as last pushed to the menu. The root service rewrites the
    // cache at its hourly check-in; re-reading it every tick costs one small file read, and the
    // menu is only touched when the list actually changed.
    let self_service_path = config::self_service_path();
    let mut shown_offers: Option<Vec<self_service::Offer>> = None;
    let mut shown_restart_notice: Option<(u64, restart_schedule::Notice)> = None;

    loop {
        // Tells the root service this host has somebody driving it, so it doesn't start patching
        // unattended underneath a user who is sitting right there — see
        // `patch_unattended_if_nobody_is_logged_in`. First thing each tick, and the cycle below
        // runs on its own thread, so neither an hour-long confirmation dialog nor a long patch
        // run can let it lapse.
        queue::record_heartbeat(&queue_dir);

        // Takes the schedule state back from a cycle that has finished, and says so. Reporting
        // here rather than trusting the cycle to is what covers its early returns — an
        // unreachable service, nothing to patch, a dialog that would not launch — since those
        // report nothing and would otherwise leave the menu greyed on "waiting for your answer"
        // for a prompt that is no longer there.
        if in_flight.as_ref().is_some_and(|handle| handle.is_finished()) {
            match in_flight.take().expect("just checked that a handle is there").join() {
                Ok(finished) => state = Some(finished),
                Err(_) => {
                    // Nothing in a cycle is expected to panic, but a scheduler that quietly
                    // stopped scheduling would be the worst possible way to find out: reload from
                    // disk (the state is saved on every change, so disk is the freshest copy) and
                    // carry on, so a repeating panic shows up as a repeating log line rather than
                    // as a host that silently never patches again.
                    logging::error("the patch cycle thread panicked; reloading the schedule from disk and carrying on");
                    state = Some(ScheduleState::load_or_default(&schedule_state_path, &current_policy));
                }
            }
            // Reported only when the cycle is over *and* nothing is pending. An unanswered
            // dialog deliberately leaves the state due right now (see
            // `ScheduleState::register_unanswered_prompt`), so the next tick re-asks within the
            // minute — and announcing "next patch due: <a moment ago>" with both actions enabled
            // in between would flicker the menu once per delay period for the whole budget.
            if let Some(current) = state.as_ref().filter(|current| !current.is_due()) {
                report(AgentStatus::Idle { next_due_epoch: current.next_due_epoch() });
            }
        }

        // Re-read rather than re-fetch: the root service refreshes this file on its own schedule
        // (see `run_daemon`), so picking up a policy change here is a local file read, not a
        // network call this process could not make anyway.
        if let Some(refreshed) = policy::load_cached(&policy_cache_path) {
            current_policy = refreshed;
        }

        let next_check_in = CheckInStatus::Scheduled { next_epoch: checkin_schedule::next_check_in_epoch(&checkin_schedule_path) };
        if shown_check_in != Some(next_check_in) {
            tray_menu::report_check_in(next_check_in);
            shown_check_in = Some(next_check_in);
        }

        show_restart_notice(&mut shown_restart_notice);

        let offers = self_service::load(&self_service_path);
        if shown_offers.as_ref() != Some(&offers) {
            tray_menu::report_self_service(offers.clone());
            shown_offers = Some(offers);
        }

        // Waits on the channel rather than sleeping and polling it once per iteration — a click in
        // the menu wakes this immediately instead of sitting unnoticed for up to
        // AGENT_POLL_INTERVAL, which from the menu just looks like the item did nothing.
        match menu_rx.recv_timeout(AGENT_POLL_INTERVAL) {
            Ok(MenuAction::PatchNow) => {
                logging::info("scheduler received the Patch Now signal");
                match state.take() {
                    Some(owned) => in_flight = Some(spawn_cycle(patch_cycle::run_now, &queue_dir, &current_policy, owned, report)),
                    // The menu greys both actions whenever this can happen, so getting here means
                    // a click was already on its way — which is worth saying, since this is an
                    // explicit action the user just took and silence would read as it being lost.
                    None => {
                        logging::info("Patch Now ignored: a patch cycle is already running");
                        dialogs::notify("Kintsugi Patching", "A patch cycle is already running.");
                    }
                }
            }
            Ok(MenuAction::Install(index)) => install_self_service(&queue_dir, index),
            Ok(MenuAction::CheckInNow) => {
                logging::info("scheduler received the Check In Now signal");
                tray_menu::report_check_in(CheckInStatus::InProgress);
                checkin_schedule::request_now(&queue_dir);
                // Forces the schedule line back at the top of the next tick, whatever it now says
                // — the server may just have moved this host's minute.
                shown_check_in = None;
            }
            Err(mpsc::RecvTimeoutError::Timeout) => {
                for collected in forced_rx.try_iter() {
                    logging::info(&format!(
                        "collected {} forced patch run(s): {}",
                        collected.len(),
                        collected.iter().map(|run| format!("{} ({})", run.application_name, run.id)).collect::<Vec<_>>().join(", ")
                    ));
                    pending_forced.extend(collected.into_iter().map(|run| run.application_name));
                }

                // An administrator's forced run takes precedence over a naturally due cycle, because
                // this is the emergency path and the two cannot run at once — the schedule state
                // goes *into* a cycle by ownership (see `spawn_cycle`). Nothing is lost by the
                // ordering: a forced run does not register a completed cycle (see
                // `patch_cycle::run_forced`), so a cycle that was due stays due and the next tick
                // starts it.
                if !pending_forced.is_empty() && state.is_some() {
                    let owned = state.take().expect("just checked that the state is here");
                    in_flight = Some(spawn_forced_cycle(&queue_dir, &current_policy, owned, report, std::mem::take(&mut pending_forced)));
                } else if state.as_ref().is_some_and(|current| current.is_due()) && prompt_can_be_seen(&mut held_for) {
                    let owned = state.take().expect("just checked that the state is here");
                    in_flight = Some(spawn_cycle(patch_cycle::run, &queue_dir, &current_policy, owned, report));
                } else if let Some(names) = state.as_ref().filter(|current| !current.is_due()).map(|current| current.due_retries()).filter(|names| !names.is_empty()) {
                    // A failed patch whose backoff is over, while the scheduled cycle is not due. It
                    // goes through `run_retry`: no confirm/delay dialog (the person already agreed to
                    // this patch, so a retry must neither ask again nor spend the delay budget), no
                    // `register_completed` (the real cycle keeps its own time) and nothing shown at
                    // all: it patches only what is shut, so there is nothing to save, and the failure
                    // is already on Failed Updates. See `retry_state` and `patch_cycle::run_retry`.
                    // Not held for `prompt_can_be_seen`: it shows nothing, and a locked screen is the
                    // best time for it.
                    logging::info(&format!("retrying failed patch(es): {}", names.join(", ")));
                    let owned = state.take().expect("just checked that the state is here");
                    in_flight = Some(spawn_retry_cycle(&queue_dir, &current_policy, owned, report, names));
                }
            }
            Err(mpsc::RecvTimeoutError::Disconnected) => {
                // The sender lives in tray_menu::run for the whole life of the process, so this
                // should never happen — but if it does, fall back to plain polling rather than
                // spin-looping on an instantly-erroring recv.
                logging::error("menu action channel disconnected unexpectedly");
                std::thread::sleep(AGENT_POLL_INTERVAL);
            }
        }
    }
}

/// Combines the two package managers a Linux desktop actually installs applications with. Any
/// exact (name, version, ...) duplicates are deduplicated, since the backend rejects duplicate
/// (host, name, version) rows in a single report.
///
/// **Distribution packages (dpkg/rpm/apk) are deliberately not reported here**, and this is the one
/// place the Linux inventory differs in kind from the macOS one rather than merely in tooling.
/// They aren't unreported, they're reported *as the OS*: `os_update` patches them wholesale, the
/// same way `softwareupdate` covers everything Apple ships. Listing them individually would mean
/// two thousand rows per host that no upgrade path can ever resolve — `PackageManagerCatalog`
/// recognizes a manager only if its catalog can be queried over HTTP from the API server (which
/// is how `--update-version` works at all), and "the latest version of curl in *this host's*
/// repositories" is not a question Flathub-style global catalogs can answer. Flatpak and Snap
/// can, which is exactly why they're the two that are here.
fn collect_installed_applications() -> ApplicationInventory {
    ApplicationInventory::combine(system_info::flatpak_inventory(), system_info::snap_inventory())
}

/// Whether this process is attached to a graphical session — see `run_ui_agent`, its only caller.
/// Both are checked because a Wayland session sets `WAYLAND_DISPLAY` and may or may not also run
/// an X server under `DISPLAY`, while an X11 session sets only the latter.
fn has_a_display() -> bool {
    ["DISPLAY", "WAYLAND_DISPLAY"]
        .iter()
        .any(|name| std::env::var(name).is_ok_and(|value| !value.trim().is_empty()))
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
pub(crate) fn get_with_retry(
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

fn post_with_retry<T: Serialize, R: serde::de::DeserializeOwned>(client: &reqwest::blocking::Client, url: &str, body: &T) -> Result<R> {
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
                // A 4xx is not going to fix itself on retry (bad payload,
                // validation failure); fail fast instead of burning the
                // retry budget.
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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn applications_request_distinguishes_an_omitted_inventory_from_a_complete_empty_one() {
        let empty = || ApplicationInventory::combine((vec![], true), (vec![], true));
        let request = |packages| serde_json::to_value(RegisterApplicationsRequest::new("S1", empty(), packages)).unwrap();
        assert_eq!(
            serde_json::to_value(RegisterApplicationsRequest::applications_only("S1", empty())).unwrap(),
            serde_json::json!({"serialNumber": "S1", "applications": [], "applicationInventoryComplete": true})
        );
        // Older servers preserve their inventory only when the packages key is absent.
        assert_eq!(
            request(None),
            serde_json::json!({"serialNumber": "S1", "applications": [], "applicationInventoryComplete": true, "packageInventoryComplete": false})
        );
        assert_eq!(
            request(Some(vec![])),
            serde_json::json!({"serialNumber": "S1", "applications": [], "applicationInventoryComplete": true, "packageInventoryComplete": true, "packages": []})
        );
        let package = system_info::OsPackage {
            name: "openssl".into(),
            version: "1:3.0.7-27.el9".into(),
            source: "rpm".into(),
            ubuntu_archive: None,
            update_available: Some(false),
        };
        assert_eq!(
            request(Some(vec![package])),
            serde_json::json!({
                "serialNumber": "S1", "applications": [], "applicationInventoryComplete": true, "packageInventoryComplete": true,
                "packages": [{"name": "openssl", "version": "1:3.0.7-27.el9", "source": "rpm", "updateAvailable": false}]
            })
        );
    }

    #[test]
    fn omitting_an_incomplete_package_listing_preserves_the_application_report() {
        let app = InstalledApp {
            name: "Flatpak".into(),
            version: "1.14.10".into(),
            package_manager: None,
            application_identifier: None,
            available_version: None,
            update_available: None,
        };
        let apps = ApplicationInventory::combine((vec![app], true), (vec![], true));
        let request = RegisterApplicationsRequest::new("S1", apps, None);
        assert_eq!(
            serde_json::to_value(request).unwrap(),
            serde_json::json!({
                "serialNumber": "S1", "applicationInventoryComplete": true, "packageInventoryComplete": false,
                "applications": [{"name": "Flatpak", "version": "1.14.10"}]
            })
        );
    }

    #[test]
    fn a_failed_application_listing_does_not_invalidate_a_successful_package_scan() {
        for (flatpak, snap) in [(false, true), (true, false), (false, false)] {
            let apps = ApplicationInventory::combine((vec![], flatpak), (vec![], snap));
            let body = serde_json::to_value(RegisterApplicationsRequest::new("S1", apps, Some(vec![]))).unwrap();
            assert_eq!(body["applicationInventoryComplete"], false);
            assert_eq!(body["packageInventoryComplete"], true);
        }
    }

    #[test]
    fn collect_installed_applications_never_reports_the_same_entry_twice() {
        // On a host with neither manager installed both scans return nothing, which is itself the
        // case worth pinning: an empty inventory is a valid report, not a failure.
        let apps = collect_installed_applications().apps;
        let unique: HashSet<_> = apps.iter().cloned().collect();

        assert_eq!(apps.len(), unique.len());
    }

    #[test]
    fn the_check_in_retry_backs_off_and_then_gives_the_timer_back() {
        assert_eq!(retry_delay(0), Some(Duration::from_secs(2 * 60)));
        assert_eq!(retry_delay(1), Some(Duration::from_secs(5 * 60)));
        assert_eq!(retry_delay(2), Some(Duration::from_secs(15 * 60)));
        // Bounded on purpose, and the bound is what `run_daemon` breaks on - without it the loop
        // would never end on a host that cannot reach the server at all.
        assert_eq!(retry_delay(3), None);
        assert_eq!(retry_delay(300), None);
    }

    #[test]
    fn the_check_in_retries_stay_well_inside_the_hour_between_check_ins() {
        // kintsugi-agent.timer skips a firing while this unit is still activating, so a backoff
        // total past the hour would silently make the timer stop scheduling check-ins at all.
        let total: u64 = (0..).map_while(retry_delay).map(|delay| delay.as_secs()).sum();

        assert!(total < 3600, "the check-in retries total {total}s, which is not inside the hour");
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
            operating_system_id: None,
            operating_system_version_id: None,
            restart_required: None,
            restart_because: None,
            logged_in_user: None,
            disk_encryption: disk_encryption.map(str::to_string),
            is_server: None,
            server_run_finished_utc: None,
            last_boot_utc: None,
            running_kernel: None,
        };
        let json = |disk_encryption| serde_json::to_value(request(disk_encryption)).unwrap();

        assert_eq!(json(Some("on"))["diskEncryption"], serde_json::json!("on"));
        assert_eq!(json(Some("unknown"))["diskEncryption"], serde_json::json!("unknown"));
        assert!(json(None).get("diskEncryption").is_none());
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
            operating_system_id: None,
            operating_system_version_id: None,
            restart_required: None,
            restart_because: None,
            logged_in_user: None,
            disk_encryption: None,
            is_server,
            server_run_finished_utc: None,
            last_boot_utc: None,
            running_kernel: None,
        };
        assert_eq!(serde_json::to_value(request(Some(true))).unwrap()["isServer"], serde_json::json!(true));
        assert_eq!(serde_json::to_value(request(Some(false))).unwrap()["isServer"], serde_json::json!(false));
        // `systemctl` could not answer: omitted, so the server keeps the role it has.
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
            operating_system_id: None,
            operating_system_version_id: None,
            restart_required: None,
            restart_because: None,
            logged_in_user: None,
            disk_encryption: None,
            is_server: Some(true),
            server_run_finished_utc: finished.map(str::to_string),
            last_boot_utc: booted.map(str::to_string),
            running_kernel: None,
        };
        let sent = serde_json::to_value(request(Some("2026-12-10T06:00:00Z"), Some("2026-12-10T06:02:00Z"))).unwrap();
        assert_eq!(sent["serverRunFinishedUtc"], serde_json::json!("2026-12-10T06:00:00Z"));
        assert_eq!(sent["lastBootUtc"], serde_json::json!("2026-12-10T06:02:00Z"));
        let omitted = serde_json::to_value(request(None, None)).unwrap();
        assert!(omitted.get("serverRunFinishedUtc").is_none());
        assert!(omitted.get("lastBootUtc").is_none());
    }

    /// `serverPatching` is read at the top level of the check-in answer, where `CheckInAnswerShapeTests` pins it, and an
    /// answer without it (a desktop's, or an older server's) starts no run.
    #[test]
    fn server_patching_is_read_at_the_top_level_and_absent_means_no_run() {
        let server: RegisterHostResponse = serde_json::from_str(r#"{"serverPatching":{"mode":"Window","patchNow":true}}"#).unwrap();
        assert!(server_patch::should_run(true, server.server_patching.as_ref()));
        assert!(!server_patch::should_run(false, server.server_patching.as_ref()), "a desktop ignores it");
        let desktop: RegisterHostResponse = serde_json::from_str(r#"{"serverPatching":null}"#).unwrap();
        assert!(!server_patch::should_run(true, desktop.server_patching.as_ref()));
        let older: RegisterHostResponse = serde_json::from_str("{}").unwrap();
        assert!(!server_patch::should_run(true, older.server_patching.as_ref()));
    }

    /// IP-1128: on a server the unattended check-in stops after the forced runs, with the reason to log.
    #[test]
    fn a_server_runs_no_scheduled_cycle_or_retries() {
        assert_eq!(UnattendedPlan::for_host(true).stand_down, Some(SERVER_STANDS_DOWN));
    }

    /// The unchanged path: a desktop nobody is logged in to runs the cycle and the retries as before.
    #[test]
    fn a_desktop_runs_the_unattended_cycle_as_before() {
        assert_eq!(UnattendedPlan::for_host(false), UnattendedPlan { stand_down: None });
    }
}
