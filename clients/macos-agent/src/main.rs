mod api_address;
mod branding;
// UPDATER_ARGS and a few helpers are the Windows half of a file the three agents share byte for byte.
#[allow(dead_code)]
mod browser_updates;
mod browser_probe;
mod browser_prompt;
mod browser_service;
mod chat_window;
mod checkin_schedule;
mod config;
mod dialogs;
mod disk_encryption;
mod forced_patch_run;
mod health;
mod identity;
mod input_injection;
mod log_collection;
mod logging;
mod os_update;
mod patch_cycle;
mod policy;
mod popup;
mod presence;
mod preview;
mod progress_window;
mod pty;
mod queue;
mod retry_state;
mod remote_control;
mod remote_protocol;
mod remote_shell;
mod running_apps;
mod schedule;
mod screen_capture;
mod install_security_agent;
mod security_agents;
mod security_install;
mod security_probe;
mod self_removal;
mod self_service;
mod self_update;
mod status;
mod system_info;
mod tray_menu;
mod tray_popup;
mod upgrade;
mod wifi;

use std::collections::HashSet;
use std::sync::mpsc;
use std::time::Duration;

use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};

use config::Config;
use schedule::ScheduleState;
use status::{AgentStatus, CheckInStatus, MenuAction, StatusReporter, StatusReporterFn};
use system_info::InstalledApp;

/// How often the `--agent` loop wakes to check whether a patch cycle is due. Deliberately not
/// tied to the patching interval itself — this is just the scheduler's own tick rate, small
/// enough that a due time (or a delay elapsing, including one that elapsed while the Mac was
/// asleep — see `ScheduleState::is_due`) is noticed promptly rather than up to a day late.
const AGENT_POLL_INTERVAL: Duration = Duration::from_secs(60);

/// How long a cached patching policy is trusted before the `--agent` loop bothers re-fetching it
/// — the policy changes rarely, so there's no need to hit the server every poll tick.
const POLICY_REFRESH_INTERVAL: u64 = 60 * 60;

/// How long after each hourly check-in the silent pass (`patch_cycle::run_silent`) starts. After,
/// rather than at, for two reasons. The check-in may apply an agent self-update, which restarts
/// this process — and a restart in the middle of a `brew upgrade` leaves Homebrew half way through
/// one. And the root daemon defers a self-update for any invocation that served something other
/// than a check-in (see `queue::process_queue`); the silent pass's `AppPatch` requests arriving on
/// the hourly invocation itself would put the agent's own update off hour after hour, where
/// arriving minutes later they wake a separate invocation and the hourly one stays clean.
const SILENT_PASS_DELAY: u64 = 5 * 60;

/// The `--agent` process's HTTP client timeout — named because the client is built in two places:
/// at startup, and again by `refresh_identity` whenever the root daemon (re-)enrolls.
const UI_AGENT_HTTP_TIMEOUT: Duration = Duration::from_secs(30);

/// launchd retries this job on its own schedule (RunAtLoad + hourly
/// StartCalendarInterval); this bounded retry only exists to ride out the
/// short window at boot where the network isn't up yet.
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
    /// The console user — mirrors `CreateHostCommand.LoggedInUser`, so the Hosts screen can find
    /// this Mac by its user. Omitted at the login window, which the server reads as "keep the last
    /// one". See `self_removal::console_username`.
    #[serde(rename = "loggedInUser", skip_serializing_if = "Option::is_none")]
    logged_in_user: Option<String>,
    /// FileVault's state: `"on"`, `"off"` or `"unknown"` — mirrors `CreateHostCommand.DiskEncryption`.
    /// Always sent by this build; it is `Option` only so the request can be built without it, the way
    /// an older agent's arrives, which the server reads as "keep the last answer". See
    /// `disk_encryption::state`.
    #[serde(rename = "diskEncryption", skip_serializing_if = "Option::is_none")]
    disk_encryption: Option<String>,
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
}

#[derive(Debug, Serialize)]
struct RegisterApplicationsRequest {
    #[serde(rename = "serialNumber")]
    serial_number: String,
    applications: Vec<InstalledApp>,
}

/// Which of this binary's entry points a command line asks for.
#[derive(Debug, PartialEq, Eq)]
enum Mode {
    /// No arguments: the root LaunchDaemon's check-in — see `run_daemon`.
    Daemon,
    /// `--agent`: the per-user LaunchAgent and its menu bar icon — see `run_ui_agent`.
    UiAgent,
    /// `--remote-shell`: the remote-shell LaunchDaemon — see `run_remote_shell`.
    RemoteShell,
    /// `--version`: print this build's version and exit, touching nothing.
    Version,
    /// `--diagnose-security-agents`: print what the security agent check finds on this Mac, read-only, and
    /// write no log file — see `security_agents::diagnose`.
    DiagnoseSecurityAgents,
    /// `--diagnose-security-install`: print what installing a missing security agent would do on this Mac,
    /// read-only, and send and write nothing — see `security_install::diagnose`.
    DiagnoseSecurityInstall,

    /// `--diagnose-browsers [fixed_version]`: print the Chrome and Edge installs found, their on-disk and running versions,
    /// the updater that would run and the decision, read-only and with no log file — see `browser_service::diagnose`.
    DiagnoseBrowsers(Option<String>),
    /// `--preview-popups [--organisation NAME] [--logo FILE.png]`: show every window a user can be
    /// shown, with sample content, and change nothing — see `preview`.
    PreviewPopups(Vec<String>),
}

const USAGE: &str =
    "usage: kintsugi-agent [--agent | --remote-shell | --version | --diagnose-security-agents | --diagnose-security-install | --diagnose-browsers [FIXED_VERSION] | --preview-popups [--organisation NAME] [--logo FILE.png]]";

/// Reads the command line (without the program name) strictly: exactly one known flag, or none.
///
/// It used to look for `--agent` and `--remote-shell` anywhere and treat everything else as "no
/// arguments", which made the bare root check-in the answer to any typo. That is the one mode that
/// does real work — it registers the host, reports its inventory and drains the patch queue — so
/// `kintsugi-agent --version`, typed by somebody wanting a version number, ran a full check-in
/// instead. Every launchd job passes exactly one flag or none (see `packaging/*.plist`,
/// `remote_shell::LAUNCHD_JOB_PLIST` and `checkin_schedule`'s own plist), so nothing legitimate
/// is turned away by refusing the rest — including bare words like `version`, which are no less a
/// mistake for lacking a dash.
fn parse_mode(args: &[String]) -> std::result::Result<Mode, String> {
    match args {
        [] => Ok(Mode::Daemon),
        // The one mode that takes arguments, and the one no launchd job ever passes.
        [first, rest @ ..] if first == "--preview-popups" => Ok(Mode::PreviewPopups(rest.to_vec())),
        [flag] if flag == "--diagnose-browsers" => Ok(Mode::DiagnoseBrowsers(None)),
        [flag, fixed] if flag == "--diagnose-browsers" => Ok(Mode::DiagnoseBrowsers(Some(fixed.clone()))),
        [flag] => match flag.as_str() {
            "--agent" => Ok(Mode::UiAgent),
            "--remote-shell" => Ok(Mode::RemoteShell),
            "--version" => Ok(Mode::Version),
            "--diagnose-security-agents" => Ok(Mode::DiagnoseSecurityAgents),
            "--diagnose-security-install" => Ok(Mode::DiagnoseSecurityInstall),
            other => Err(format!("unrecognised argument: {other}")),
        },
        _ => Err(format!("expected at most one argument, got {}: {}", args.len(), args.join(" "))),
    }
}

fn main() -> Result<()> {
    // Before anything else — logging, config, the panic hook — so a mistyped command line and
    // `--version` leave no trace anywhere and change nothing. Exit code 2 is the usual one for
    // a usage error, and distinct from the 1 a mode that ran and failed returns.
    let args: Vec<String> = std::env::args().skip(1).collect();
    let mode = match parse_mode(&args) {
        Ok(Mode::Version) => {
            println!("kintsugi-agent {}", env!("CARGO_PKG_VERSION"));
            return Ok(());
        }
        // Also before logging is set up: nothing here may write to the Mac being looked at (for capturing test
        // fixtures; see "Security agent health" in CLAUDE.md).
        Ok(Mode::DiagnoseSecurityAgents) => {
            println!("{}", security_agents::diagnose());
            return Ok(());
        }
        Ok(Mode::DiagnoseSecurityInstall) => {
            println!("{}", security_install::diagnose());
            return Ok(());
        }
        // Same rule: no log file, nothing started or closed.
        Ok(Mode::DiagnoseBrowsers(fixed)) => {
            println!("{}", browser_service::diagnose(fixed.as_deref()));
            return Ok(());
        }
        Ok(mode) => mode,
        Err(err) => {
            eprintln!("kintsugi-agent: {err}\n{USAGE}");
            std::process::exit(2);
        }
    };

    // reqwest's rustls backend needs a process-wide default crypto provider installed before any
    // TLS connection is made; with exactly one provider feature compiled in (ring — see
    // Cargo.toml) higher-level callers usually do this themselves, but installing it explicitly,
    // once, up front removes any doubt — install_default() is a harmless no-op error (ignored
    // here) if something else already installed one first.
    let _ = rustls::crypto::ring::default_provider().install_default();

    // A panic in the scheduler thread would otherwise only ever reach the default panic hook's
    // raw stderr — captured by launchd into /tmp/kintsugi-agent-ui.err.log (see the LaunchAgent
    // plist) for the --agent process, but never into agent.log itself, since a panic bypasses
    // logging::error entirely. Routing it through the same logger means a silent-looking failure
    // (the scheduler thread dying, with the menu bar just never updating again) always leaves a
    // trace in the one file this agent's own docs point people at first.
    std::panic::set_hook(Box::new(|info| logging::error(&format!("panic: {info}"))));

    match mode {
        Mode::UiAgent => run_ui_agent(),
        // A root shell session, started by launchd's `WatchPaths` on the remote-shell queue rather
        // than on a schedule. Its own mode and its own job because it runs for as long as somebody
        // is typing: launchd will not run two instances of one job, so sharing the check-in
        // daemon's would stall this host's check-ins for the length of a support call. See
        // `remote_shell`.
        Mode::RemoteShell => run_remote_shell(),
        Mode::Daemon => run_daemon(),
        Mode::PreviewPopups(args) => preview::run(&args),
        Mode::Version | Mode::DiagnoseSecurityAgents | Mode::DiagnoseSecurityInstall | Mode::DiagnoseBrowsers(_) => unreachable!("answered before anything else ran"),
    }
}

/// One invocation of the remote-shell daemon: run whatever sessions are queued, then exit.
///
/// Deliberately does **not** check in, register, or touch the patch queue. It is a second root entry
/// point that exists only to hold a PTY on a socket, and giving it any of the daemon's other work
/// would mean a support call could trigger a patch cycle.
fn run_remote_shell() -> Result<()> {
    // Into the daemon's own log, not the per-user agent's: this runs as root and its lines belong
    // beside the check-in daemon's. Without this call `logging::info` here would reach only the
    // stderr launchd captures, which is the file nobody is pointed at first.
    logging::init(&config::daemon_log_path());

    let config = Config::load();
    let serial_number = system_info::serial_number().context("could not determine serial number")?;

    remote_shell::run(&config, &serial_number)
}

/// What a check-in leaves behind for the schedule step in `run_daemon`.
enum CheckInOutcome {
    /// Registered; the server may have handed back a different minute because this host's is
    /// carrying more load than others.
    Completed { suggested_check_in_minute: Option<u8> },
    /// The server had marked this host for removal and `self_removal` has torn the jobs down —
    /// there is no plist left to schedule.
    Uninstalled,
}

/// The root LaunchDaemon's job: registers this host and its installed applications (as it always
/// has), then drains any pending request left by the `--agent` process — an OS update to install,
/// or an AI-researched application script to run as root — see `queue::process_queue`. Runs once
/// per invocation; launchd re-invokes it at boot and, hourly, at this host's own assigned check-in
/// minute (see `checkin_schedule`) — plus, via the LaunchDaemon's `WatchPaths`, on demand whenever a
/// request appears, since both of those need root and the `--agent` deliberately doesn't have that.
fn run_daemon() -> Result<()> {
    let config = Config::load();
    logging::init(&config::daemon_log_path());
    logging::info(&format!(
        "kintsugi-agent starting; api_base_url={} (config file: {})",
        config.api_base_url,
        config::default_config_path().display()
    ));

    // Before anything that can fail over the network: put right what a self-update cannot. All of
    // these are repairs rather than installations, and all exist because `self_update` runs under
    // the *old* binary and never re-runs packaging/install.sh — so a host in the field has no other
    // path back to a correct state. The first restores `root:wheel` on the binary launchd executes
    // as root and on `kintsugi-mas`; the second strips the quarantine flag macOS 27's launchd
    // refuses to load a plist under, which has to happen while this daemon still loads at all; the
    // next three are what let a standard (non-administrator) user's menu bar process work — the
    // server address it can read, the identity in `staff`, and the queue as a `staff` drop-box;
    // the last makes sure a terminal session has a job to be served by, and puts its drop-box
    // right too. Silent on the overwhelming majority of check-ins, where there is nothing to do.
    // A poll from the tray's browser relaunch notice wakes this job like any request. It needs no check-in: answer it and
    // stop (the hourly and boot firings do everything else).
    if queue::only_browser_prompts(&config::queue_dir()) {
        queue::process_queue(&config::queue_dir(), &mut BrowserPromptOnly);
        return Ok(());
    }

    self_update::repair_installed_ownership();
    self_update::repair_quarantine_flags();
    config::repair_config_file_mode();
    config::write_server_file(&config.api_base_url);
    identity::repair_access(&config::identity_dir());
    queue::repair_drop_box(&config::queue_dir());
    remote_shell::ensure_job_installed();

    let checkin_schedule_path = config::checkin_schedule_path();
    let checkin_minute = checkin_schedule::load_or_assign(&checkin_schedule_path);

    let outcome = register_and_report(&config, checkin_minute);

    // Last of all, and whether or not the check-in succeeded: reconcile the on-disk plist with the
    // minute this host should be using — its own already-assigned one, or a different one the
    // server just handed back (see checkin_schedule::apply for why this has to be the very last
    // thing a check-in does). The failure path matters as much as the success path. The packaged
    // plist carries no `StartCalendarInterval` (see packaging/au.com.sharpblue.kintsugiagent.plist),
    // only `RunAtLoad` and `WatchPaths`, so until this writes one the daemon has no hourly schedule
    // at all — and a first run that failed (a blank enrollment token, a server that was down) used
    // to return before reaching this point, leaving the host with nothing to retry it until a
    // reboot, a queue request or a human ran `launchctl kickstart`. The one exception is a host the
    // server has told to uninstall: `self_removal` has just deleted the plist, and rewriting it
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
/// it to the plist, split out so `run_daemon` can run the schedule step on every exit path.
fn register_and_report(config: &Config, checkin_minute: u8) -> Result<CheckInOutcome> {
    let hostname = system_info::hostname().context("could not determine hostname")?;
    let serial_number = system_info::serial_number().context("could not determine serial number")?;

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
        .inspect_err(|err| logging::warn(&format!("could not check for macOS updates: {err}")))
        .ok();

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

    // Before the registration POST, deliberately — see `settle_pending_install` for the ordering.
    settle_pending_install(&client, config, &serial_number, operating_system.as_deref());

    let host_request = RegisterHostRequest {
        hostname,
        serial_number: serial_number.clone(),
        check_in_minute: checkin_minute,
        operating_system,
        ip_address,
        operating_system_update_available: os_update_status.as_ref().map(|s| s.available),
        operating_system_latest_version: os_update_status.and_then(|s| s.latest_version),
        agent_version: env!("CARGO_PKG_VERSION"),
        logged_in_user: self_removal::console_username(),
        disk_encryption: Some(disk_encryption.to_string()),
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
    if current.api_base_url != config.api_base_url {
        config::write_server_file(&current.api_base_url);
    }
    let config = &current;

    if host_response.removal_requested {
        logging::info("the server has marked this host for removal — uninstalling instead of continuing this check-in");
        self_removal::run(&client, config, &serial_number);
        return Ok(CheckInOutcome::Uninstalled);
    }

    report_inventory(&client, config, &serial_number)?;

    // The privileged steps the (non-root) `--agent` process hands off here: installing a pending
    // macOS software update, and running an AI-researched application's upgrade script, whose
    // target in /Applications is routinely root-owned — see `queue`. Cheap to check on every
    // invocation — normally a no-op, since `WatchPaths` (see the LaunchDaemon plist) is what
    // actually wakes this daemon promptly when a request is dropped, rather than this being polled
    // on a schedule.
    let served = queue::process_queue(
        &config::queue_dir(),
        &mut DaemonRequestHandler {
            client: &client,
            config,
            serial_number: &serial_number,
            identity: agent_identity.as_ref(),
        },
    );

    // Last, and only after everything above has already succeeded: check whether a newer build of
    // this agent itself has been published, and install it in place if so — see `self_update`.
    // Runs on every check-in (RunAtLoad + hourly + on-demand), the same cadence as registration
    // itself, since there's no separate patching policy governing the agent's own updates.
    //
    // **Not while a patch cycle is mid-flight.** Applying an update restarts both launchd jobs, and
    // the per-user one is the half running the cycle — so the restart kills it wherever it had got
    // to. On `htw-m5pro-hobleyd` that was one second after the password prompt it had spent nine
    // hours of downloading to earn:
    //
    // ```text
    // 19:29:26  OsDownload request finished: success=true
    // 19:29:26  self-update available: 0.14.1 -> 0.14.2
    // 19:29:27  asking david.hobley to authorize the macOS install
    // 19:29:28  restarting gui/501/au.com.sharpblue.kintsugiagent-ui to pick up the new binary
    // ```
    //
    // Serving anything but a `CheckIn` means the per-user process is in the middle of something and
    // waiting on us: an `AppPatch` has more applications behind it, an `OsUpdate` reboots the Mac
    // from inside the call anyway, and an `OsDownload` — which only an agent older than 0.14.3 now
    // sends — is followed by the authorization prompt. The
    // update is not lost — this daemon is re-invoked hourly, and the next check-in with a quiet
    // queue applies it.
    //
    // The software-title pass goes first, ahead of the update check, so an install that changes
    // what is on this Mac is reported by an agent that has not just been restarted underneath it.
    // It is gated harder than the update check: it runs only on an invocation that served no
    // request at all and has none waiting — the hourly `StartCalendarInterval` firing or the one at
    // boot. A "Check In Now" is a `CheckIn` request, so it never installs anything (the person who
    // clicked it is waiting on an answer, and an install can take `upgrade::ACTION_TIMEOUT`), and
    // launchd runs one copy of this job at a time, so a long install here would hold every request
    // behind it. The Windows service and the Linux timer unit tell the two apart with a flag
    // instead; see `upgrade::act_on_assigned`.
    if served.is_empty() && !queue::has_pending_request(&config::queue_dir()) {
        // Wi-Fi networks from the admin UI (IP-1266): timer firing only, with an identity, before any install can restart us.
        wifi::run(&client, config, agent_identity.as_ref(), &serial_number);
        if let Some(identity) = agent_identity.as_ref() {
            upgrade::act_on_assigned(&client, config, &serial_number, identity, &config::self_service_path(), &mut || {
                if let Err(err) = report_inventory(&client, config, &serial_number) {
                    logging::warn(&format!("could not re-report the inventory after acting on software titles: {err:#}"));
                }
            });
        }
    }

    if let Some(kind) = served.iter().find(|kind| **kind != queue::RequestKind::CheckIn) {
        logging::info(&format!(
            "deferring the agent's own update check: a patch cycle is mid-flight (just served a {kind:?} request)"
        ));
    } else {
        self_update::check_and_apply(&client, config, agent_identity.as_ref(), env!("CARGO_PKG_VERSION"));
    }

    health::report_new_events(&client, config, &serial_number);

    // Not gated on a request, as on Windows and Linux: the check is cached for an hour, so a "Check In Now" pays
    // for it at most once an hour. Needs the identity (the report is authenticated); without one there is nothing
    // to send. Never fails the check-in — see `security_agents::run`.
    if agent_identity.is_some() {
        security_agents::run(&client, config, &serial_number);
        // Off unless the switch file exists; does something only when Falcon is missing — see `security_install`.
        security_install::run(&client, config, &serial_number);
    }

    // Gates: an identity (the plan request is authenticated), and not on an invocation that served a request or while one
    // waits in the queue (a person is waiting on that answer). Unlike the hourly-only reading this once claimed, a requested
    // check-in that served nothing runs it too, as the security agent report above does. Fail open: see `browser_service::run`. May take up to the updater's 10 minute bound.
    if agent_identity.is_some() && served.is_empty() && !queue::has_pending_request(&config::queue_dir()) {
        browser_service::run(&client, config, &serial_number);
    }

    log_collection::collect_and_upload_if_requested(&client, config, &serial_number);

    prefetch_os_updates();

    // Gated like the software-title pass above: the hourly firing or the boot one, never a request.
    if served.is_empty() && !queue::has_pending_request(&config::queue_dir()) {
        install_updates_without_restart();
        if let Some(identity) = agent_identity.as_ref() {
            if running_apps::nobody_signed_in() {
                logging::info("nobody is signed in, so patching the applications that run as root without asking");
                patch_applications_at_login_window(&client, config, &serial_number, identity);
            } else {
                logging::info("somebody is signed in (or it could not be told), so the login-window pass is left to their agent");
            }
        }
    }

    Ok(CheckInOutcome::Completed {
        suggested_check_in_minute: host_response.suggested_check_in_minute,
    })
}

/// Scans this Mac's applications and reports them — every check-in, and again straight after a
/// software title was installed or removed, so the server sees the change now rather than at the
/// next hour (see `upgrade::act_on_assigned`).
fn report_inventory(client: &reqwest::blocking::Client, config: &Config, serial_number: &str) -> Result<()> {
    let applications = collect_installed_applications();
    logging::info(&format!("reporting {} installed application(s)", applications.len()));

    let applications_request = RegisterApplicationsRequest {
        serial_number: serial_number.to_string(),
        applications,
    };
    let _: serde_json::Value = post_with_retry(client, &config.register_applications_url(), &applications_request)
        .context("failed to register installed applications")?;
    Ok(())
}

/// Installs the pending updates that need no restart and are named for an application in
/// `/Applications` (Safari) without asking anybody, unless that application is open. One that names
/// no application (Command Line Tools, XProtect) stays with the prompt, since nothing here can tell
/// whether it is in use (`running_apps::is_installed_application`). The counterpart of the
/// Windows service's `os_update::install_without_restart`; see "Patching what nobody has open" in
/// `clients/CLAUDE.md`. Here, not in `patch_cycle::run_silent`, because installing one is root's
/// work. A macOS update always restarts, so it stays with the prompt.
///
/// Failures are logged, not reported: the due cycle's `-i -a` installs the same label and reports
/// there. Each label is tried once (`running_apps::SilentAttempts`, as for applications), so a
/// failing one is not retried every hour; a new version is a new label, and so a new attempt.
fn install_updates_without_restart() {
    let updates = match os_update::list_without_restart() {
        Ok(updates) => updates,
        Err(err) => {
            logging::warn(&format!("could not list the pending updates that need no restart: {err:#}"));
            return;
        }
    };
    let attempts_path = config::silent_os_attempts_path();
    let mut attempts = running_apps::SilentAttempts::load(&attempts_path);
    attempts.retain_pending(updates.iter().map(|update| (update.label.as_str(), None)));
    attempts.save(&attempts_path);
    for update in updates {
        if attempts.already_tried(&update.label, None, None, schedule::now_epoch()) {
            logging::info(&format!("already tried '{}' without asking, so it is left for the next patch cycle", update.label));
            continue;
        }
        if queue::has_pending_request(&config::queue_dir()) {
            logging::info("leaving the updates that need no restart for the next check-in: somebody is waiting on a queued request");
            return;
        }
        if !running_apps::is_installed_application(&update.name) {
            logging::info(&format!("not installing '{}' without asking: {} is not an application whose use can be checked", update.label, update.name));
            continue;
        }
        if running_apps::is_bundle_open(&update.name) != Some(false) {
            logging::info(&format!("not installing '{}' without asking: {} is open", update.label, update.name));
            continue;
        }
        logging::info(&format!("{} is not open, so installing '{}' without asking", update.name, update.label));
        attempts.record(&update.label, None, None, schedule::now_epoch());
        attempts.save(&attempts_path);
        if let Err(err) = os_update::install_without_restart(&update.label) {
            logging::warn(&format!("could not install '{}' without asking; the next patch cycle's prompt has it: {err:#}", update.label));
        }
    }
}

/// The rows the login-window pass may run: AI-researched applications (`package_manager` is `None`)
/// that root may run and that pass `patchable` (`upgrade::is_patchable`, the signature check
/// `plan_applications` uses). Software titles are `act_on_assigned`'s. Homebrew rows are left out
/// because Homebrew refuses to run as root, and App Store rows because their script does
/// `launchctl asuser` and needs a signed-in user's store session; both wait for the per-user pass,
/// within the hour after somebody signs in. Pure, with the signature check as a closure, so it is testable.
fn login_window_rows(statuses: Vec<upgrade::UpgradeStatus>, patchable: impl Fn(&upgrade::UpgradeStatus) -> bool) -> Vec<upgrade::UpgradeStatus> {
    statuses
        .into_iter()
        .filter(|status| !status.is_action() && status.package_manager.is_none() && upgrade::runs_as_root(status) && patchable(status))
        .collect()
}

/// The daemon's own silent pass, for a Mac nobody is signed in to: patches each AI-researched
/// application nobody has open, which until now waited for somebody to sign in because the silent
/// pass (`patch_cycle::run_silent`) lives in the per-user `--agent` process. Gated by the caller on
/// `running_apps::nobody_signed_in`; see "The login-window pass" in `clients/macos-agent/CLAUDE.md`.
///
/// Each row is tried once per `(version, signature)` (`config::login_window_attempts_path`, recorded
/// and saved before it runs). Before every row the whole pass stops if a request is queued or somebody
/// has signed in meanwhile, since their agent takes over. A row is run only when
/// `running_apps::Probe` says it is shut. Outcomes are reported as `DaemonRequestHandler::patch_application`
/// does, and the inventory is re-reported once if anything was attempted, so the server's rows move now.
fn patch_applications_at_login_window(client: &reqwest::blocking::Client, config: &Config, serial_number: &str, identity: &identity::AgentIdentity) {
    let statuses = match upgrade::fetch_upgrade_statuses(client, config, serial_number) {
        Ok(statuses) => statuses,
        Err(err) => {
            logging::warn(&format!("could not fetch the upgrade paths for the login-window pass: {err:#}"));
            return;
        }
    };
    let rows = login_window_rows(statuses, |status| upgrade::is_patchable(status, identity));
    let attempts_path = config::login_window_attempts_path();
    let mut attempts = running_apps::SilentAttempts::load(&attempts_path);
    attempts.retain_pending(rows.iter().map(|row| (row.application_name.as_str(), row.latest_version.as_deref())));
    attempts.save(&attempts_path);
    let probe = running_apps::Probe::new(&rows);
    let mut attempted = false;
    for row in &rows {
        if attempts.already_tried(&row.application_name, row.latest_version.as_deref(), row.run_signature(), schedule::now_epoch()) {
            logging::info(&format!("login-window pass: already tried {}, so it is skipped", row.application_name));
            continue;
        }
        if queue::has_pending_request(&config::queue_dir()) {
            logging::info("login-window pass: stopping, somebody is waiting on a queued request");
            break;
        }
        if !running_apps::nobody_signed_in() {
            logging::info("login-window pass: stopping, somebody has signed in and their agent takes over");
            break;
        }
        if probe.is_open(row) != Some(false) {
            logging::info(&format!("login-window pass: skipping {}, it is open or could not be checked", row.application_name));
            continue;
        }
        logging::info(&format!("login-window pass: patching {} as root", row.application_name));
        attempts.record(&row.application_name, row.latest_version.as_deref(), row.run_signature(), schedule::now_epoch());
        attempts.save(&attempts_path);
        attempted = true;
        let outcome = upgrade::patch_one(row, identity);
        match &outcome {
            Ok(()) => logging::info(&format!("login-window pass: patched {}", row.application_name)),
            Err(err) => logging::warn(&format!("login-window pass: could not patch {}: {err:#}", row.application_name)),
        }
        upgrade::report_outcome(client, config, serial_number, row, &outcome);
    }
    if attempted {
        if let Err(err) = report_inventory(client, config, serial_number) {
            logging::warn(&format!("could not re-report the inventory after the login-window pass: {err:#}"));
        }
    }
}

/// Fetches the bits of any pending macOS update, so that the patch cycle — when it eventually runs
/// — has nothing left to do but ask for a password and install.
///
/// **This is the download, moved out of the patch cycle.** It used to be step one of
/// `patch_cycle::run_os_update`, submitted as a queue request the per-user process then blocked on.
/// That blocked the wrong thing: `MenuState::refresh_actions` disables "Check In Now" and "Patch
/// Now" for as long as a cycle is running, so a fetch of this host's 15GB of pending updates left
/// the menu bar dead for hours with "Downloading the macOS update" behind it and no way to so much
/// as check in. Nothing about the fetch needs a user — it is root-only work requiring no
/// authorization to *start* — so it does not belong behind a dialog.
///
/// Three things keep it from becoming its own nuisance:
///
/// - **It runs last.** Registration, the inventory, the queue drain and the self-update have all
///   finished by now, so an invocation that spends an hour here has already done everything a
///   check-in is for.
/// - **It stands aside for anybody waiting.** launchd will not run two copies of this job, so a
///   request arriving mid-fetch waits for it. Skipping the fetch whenever the queue is non-empty
///   means a person who clicked "Patch Now" is never behind an hour of downloading that could just
///   as well happen on the next invocation.
/// - **It re-confirms what it believes it already has, every check-in.** See
///   `os_update::needs_prefetch`: `softwareupdate -d` on an asset that is still there comes back in
///   seconds, and macOS discards staged assets on its own schedule — 26.7 went missing from this
///   fleet's Mac within three days of being confirmed, and the install downloaded it again after
///   the password had been typed. The gigabytes are spent only when they are needed.
fn prefetch_os_updates() {
    let offered = match os_update::list_labels() {
        Ok(offered) => offered,
        // Not an error worth reporting: no listing means no pre-fetch, and the next invocation is
        // an hour away. `check`'s own call answers the server's question about this host separately.
        Err(err) => {
            logging::warn(&format!("could not list the pending updates to pre-fetch: {err:#}"));
            return;
        }
    };

    let state_path = config::os_download_state_path();
    let staged = os_update::read_staged(&state_path);
    if !os_update::needs_prefetch(&offered, staged.as_ref(), now_epoch()) {
        return;
    }

    if queue::has_pending_request(&config::queue_dir()) {
        logging::info("not pre-fetching the macOS updates this invocation: somebody is waiting on a queued request");
        return;
    }

    logging::info(&format!(
        "pre-fetching {} pending update(s), or confirming they are still on disk, so the install has nothing to download",
        offered.len()
    ));
    // Published for the menu bar, which is in the other process — see `os_update::DownloadProgress`
    // and the tick in `run_scheduler` that reads it. Cleared below whichever way this ends, so a
    // finished download does not leave a bar on screen; the reader's staleness check covers a
    // daemon that is killed before it gets there.
    let progress_path = config::os_download_progress_path();
    let publish = |progress| os_update::write_progress(&progress_path, &progress);
    let outcome = os_update::download(&publish);
    os_update::clear_progress(&progress_path);
    match outcome {
        Ok(result) => {
            // A record is written whichever way it went, and the failures go in it. Writing one
            // only on success meant a failed attempt left nothing behind — and nothing behind is
            // indistinguishable from nothing staged, so the next hourly invocation re-fetched all
            // 15GB, and the one after that, for as long as the failure lasted. See
            // `os_update::StagedDownloads::refreshed` for what is carried over from the previous
            // record, and `os_update::needs_prefetch`, which is what then holds the retries apart.
            let record = os_update::StagedDownloads::refreshed(staged.as_ref(), &offered, &result, now_epoch());
            let complete = result.failed.is_empty();
            os_update::write_staged(&state_path, &record);

            if complete {
                logging::info(&format!(
                    "pre-fetch finished: {} update(s) on disk; the patch cycle can now ask for authorization and install",
                    record.labels.len()
                ));
            } else {
                // Logged, not reported to the server as a patch failure: nobody asked for this and
                // nobody is waiting on it. The update is still pending and the host still says so at
                // its next check-in, which is how this stays visible without the Failed Updates
                // screen filling up with work nobody requested.
                logging::warn(&format!(
                    "pre-fetch did not finish; retrying no sooner than {}s from now (failure {})",
                    os_update::retry_delay_secs_for(record.failure_count),
                    record.failure_count
                ));
            }
        }
        Err(err) => logging::warn(&format!("could not pre-fetch the pending macOS updates: {err:#}")),
    }
}

/// Sends the success report that an install which rebooted this Mac could not send for itself.
///
/// `install_os_updates` writes an `os_update::PendingInstall` before running `softwareupdate`,
/// because the ordinary macOS outcome is a reboot from inside that call and nothing after it runs.
/// This is the other half: on the next invocation — the `RunAtLoad` one straight after the reboot —
/// read the note back and judge it against the version this host is on now. A host that moved
/// finished its install, and that is reported; a host that booted and did not move did not, and
/// the note is dropped without a word; anything else is still in progress and left alone. See
/// `os_update::judge_pending_install` for those three, with tests.
///
/// **It runs before the registration POST, and the order matters.** The server's
/// `RecordOperatingSystemPatched` clears the host's pending flag and target version; registration
/// then sets both from *this* boot's `softwareupdate -l`, which on a host that was offered 26.7 and
/// 27 together correctly says 27 is still pending. Reported the other way round, the success would
/// wipe the fresh answer and the dashboard would show nothing pending until the next check-in.
///
/// Why report at all, when the next check-in re-derives the pending state anyway: the server only
/// closes a Failed Updates row filed under `macOS` when it hears that an install *succeeded*
/// (`ReportOperatingSystemPatchedCommandHandler`), and a reboot inside `softwareupdate` meant it
/// never heard. On this fleet's Mac a download failure from 17 September outlived the successful
/// install on the 22nd for exactly that reason.
fn settle_pending_install(client: &reqwest::blocking::Client, config: &Config, serial_number: &str, current_version: Option<&str>) {
    let path = config::os_install_pending_path();
    let Some(pending) = os_update::read_pending_install(&path) else {
        return;
    };
    let Some(current_version) = current_version else {
        // Cannot judge it this time; the note keeps until an invocation that can.
        return;
    };

    match os_update::judge_pending_install(&pending, current_version, queue::boot_epoch()) {
        os_update::PendingInstallVerdict::Installed => {
            logging::info(&format!(
                "the macOS install that began on {} finished: this host is now on {current_version} — reporting it",
                pending.from_version
            ));
            os_update::report_patched(client, config, serial_number);
            os_update::clear_pending_install(&path);
        }
        os_update::PendingInstallVerdict::DidNotTake => {
            logging::warn(&format!(
                "this Mac has rebooted since the macOS install began and is still on {current_version}: the update did not take, and nothing is reported"
            ));
            os_update::clear_pending_install(&path);
        }
        os_update::PendingInstallVerdict::StillPending => {}
    }
}

fn now_epoch() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|since| since.as_secs())
        .unwrap_or_default()
}

/// The daemon's answers to the per-user process's requests — see `queue`. Holds what the requests
/// deliberately do not carry: the authenticated client, and this host's identity with the pinned
/// artifact-signing key every script is verified against.
struct DaemonRequestHandler<'a> {
    client: &'a reqwest::blocking::Client,
    config: &'a Config,
    serial_number: &'a str,
    identity: Option<&'a identity::AgentIdentity>,
}

impl queue::RequestHandler for DaemonRequestHandler<'_> {
    /// Runs one application's upgrade as root.
    ///
    /// The work list is re-fetched from the server here rather than trusted from the request, which
    /// is the property that makes the queue safe: the request named an application, and everything
    /// actually executed — the script, its signature, the identifier it's addressed by — comes from
    /// the server and is verified against the pinned artifact-signing key. A request that names an
    /// application with no signed, patchable upgrade path simply fails. So does one naming a row
    /// `upgrade::runs_as_root` says belongs to the logged-in user: the per-user process never asks
    /// for those, and Homebrew must not be run as root on anybody's say-so. (An App Store row is
    /// root's — see `runs_as_root` for why — so it passes this gate and its script does the
    /// `launchctl asuser` work itself.) Same shape as the Windows service's `patch_application`.
    ///
    /// A software title's action row is accepted here as well as an upgrade — every one of them
    /// runs as root (`runs_as_root`) — and that is the whole of what "Run now" and an Install
    /// button in the menu bar popup needed on this side: both arrive as this same request, carrying a
    /// name, and `upgrade::find_runnable` verifies the action and its secrets like the script.
    fn patch_application(&mut self, application_name: &str) -> Result<()> {
        let identity = self.identity.context("this agent has not enrolled an identity yet")?;

        let statuses = upgrade::fetch_upgrade_statuses(self.client, self.config, self.serial_number)?;
        let status = upgrade::find_runnable(&statuses, application_name, identity)
            .cloned()
            .with_context(|| format!("'{application_name}' has no signed, patchable upgrade path or software title"))?;

        if !upgrade::runs_as_root(&status) {
            anyhow::bail!(
                "'{}' is managed by {} and runs as the logged-in user, not as root — refusing",
                status.application_name,
                status.package_manager.as_deref().unwrap_or("a package-manager command")
            );
        }

        logging::info(&format!("attempting to patch {} (method {:?}) as root", status.application_name, status.method));
        if let Err(err) = upgrade::patch_one(&status, identity) {
            // Reported from here rather than by the per-user process, for the same reason the
            // success below is: this is the side that ran the script and saw its output. The
            // per-user process deliberately skips reporting anything that came back through
            // `queue`, so a root-run failure is recorded exactly once.
            //
            // Note what sits *above* this line and so is never reported: no enrolled identity, no
            // signed patchable path, and the `runs_as_root` refusal. Those are configuration
            // problems rather than bugs in a script, and the Failed Updates screen exists for the
            // ones a human or the AI can fix.
            let outcome = Err(err);
            upgrade::report_outcome(self.client, self.config, self.serial_number, &status, &outcome);
            return outcome;
        }
        logging::info(&format!("patched {} successfully", status.application_name));
        upgrade::report_outcome(self.client, self.config, self.serial_number, &status, &Ok(()));

        // An install or an uninstall changes what is on this Mac, so the server is told now rather
        // than at the next hourly check-in — the same as `upgrade::act_on_assigned` does.
        if status.is_action() {
            if let Err(err) = report_inventory(self.client, self.config, self.serial_number) {
                logging::warn(&format!("could not re-report the inventory after {}: {err:#}", status.application_name));
            }
        }

        Ok(())
    }

    /// Answers a [`queue::RequestKind::OsDownload`]: fetch the bits, install nothing, reboot
    /// nothing.
    ///
    /// **Nothing submits one any more** — the fetch is the daemon's own work now, see
    /// [`prefetch_os_updates`]. This is kept, rather than the kind deleted, for the window a
    /// self-update opens: the restart replaces both jobs, and a per-user process from before that
    /// release can already have a request in the queue. A daemon that did not recognise it would
    /// leave that process blocked for the full six-hour bound with a dialog on screen, where
    /// answering it costs nothing. Delete both once no fleet runs an agent older than 0.14.3.
    ///
    /// Reported to the server on failure the same way an install is — a host that can never finish
    /// downloading its OS update is exactly as stuck as one that cannot install it, and before any
    /// of this existed both were invisible outside this Mac's own log.
    ///
    /// An asset that downloaded but could not be *prepared* is not such a host, and does not come
    /// through here as an error: `os_update::download` returns it as success, because the bits are
    /// on disk and the preparation is the authorized install's to do. It used to file a Failed
    /// Updates row every cycle for exactly that, on this machine, while the download itself had
    /// been finishing in eight seconds.
    fn download_os_updates(&mut self) -> Result<String> {
        // The pre-fetch's own progress file is not touched here: this path only exists for an agent
        // older than 0.14.3 still submitting the request, and two writers would fight over it.
        if let Err(err) = os_update::download(&|_progress| {}) {
            let attempted_version = os_update::check().ok().and_then(|status| status.latest_version);
            os_update::report_failed(self.client, self.config, self.serial_number, attempted_version.as_deref(), &err);
            return Err(err);
        }

        Ok("downloaded pending macOS updates".to_string())
    }

    fn install_os_updates(&mut self, auth: Option<os_update::InstallAuth>) -> Result<String> {
        // Written *before* the install, because the ordinary macOS outcome is a reboot from inside
        // `softwareupdate` after which nothing here runs. The next invocation reads it back — see
        // `settle_pending_install` — and that is the only way a success ever reaches the server for
        // an install that rebooted, and so the only way an earlier attempt's Failed Updates row
        // ever closes.
        let pending_path = config::os_install_pending_path();
        match system_info::operating_system() {
            Ok(from_version) => os_update::write_pending_install(
                &pending_path,
                &os_update::PendingInstall {
                    from_version,
                    epoch: now_epoch(),
                },
            ),
            Err(err) => logging::warn(&format!(
                "could not read this Mac's version before installing, so a reboot inside the install will go unreported: {err:#}"
            )),
        }

        let outcome = match os_update::install(auth.as_ref()) {
            Ok(outcome) => outcome,
            Err(err) => {
                os_update::clear_pending_install(&pending_path);
                // Read here rather than before the install, so the success path does not pay for a
                // `softwareupdate -l` it never uses. Still accurate: an install that failed left the
                // update listed, which is the whole reason it is being reported.
                let attempted_version = os_update::check().ok().and_then(|status| status.latest_version);
                // Reported from here rather than by the per-user process, the same rule the patch
                // result and `upgrade::report_patch_failure` follow: this is the side that ran it
                // and holds its output. Before this existed, an OS-update failure was logged on the
                // host and nowhere else, so the admin UI showed a Mac that simply never updated.
                os_update::report_failed(self.client, self.config, self.serial_number, attempted_version.as_deref(), &err);
                return Err(err);
            }
        };

        if outcome.restart_required {
            // Deliberately *not* reported as patched: the update is staged, this host is still on
            // the old version, and saying otherwise cleared the pending flag only for the next
            // check-in's `softwareupdate -l` to set it again. The pending-install note is kept for
            // the same reason: `settle_pending_install` reports once the version has moved.
            return Ok(format!("installed pending macOS updates — {} to finish", os_update::RESTART_REQUIRED_MARKER));
        }

        // Reported from here rather than by the per-user process, the same as the patch result
        // above: this is the side that knows the install finished.
        os_update::clear_pending_install(&pending_path);
        os_update::report_patched(self.client, self.config, self.serial_number);
        Ok("installed pending macOS updates".to_string())
    }

    /// Answers a [`queue::RequestKind::CheckIn`]. There is nothing left to do: this invocation of
    /// the daemon was started by `WatchPaths` when the request landed, and `run_daemon` registered
    /// the host and reported the inventory before it reached the queue. The agent's own update check
    /// follows the queue drain — see `checkin_schedule::request_now` for why that ordering is what
    /// the per-user process expects.
    fn check_in(&mut self) -> Result<String> {
        Ok(format!("checked in as {} (agent {})", self.serial_number, env!("CARGO_PKG_VERSION")))
    }

    fn browser_prompt(&mut self, body: &str) -> String {
        browser_service::answer(body)
    }
}

/// Answers a queue that holds nothing but browser notice polls, without a check-in: the tray polls every minute while a
/// relaunch is pending, and registering the host and scanning its inventory that often would be absurd.
struct BrowserPromptOnly;

impl queue::RequestHandler for BrowserPromptOnly {
    fn patch_application(&mut self, _: &str) -> Result<()> {
        anyhow::bail!("not served in a browser-prompt-only run")
    }
    fn download_os_updates(&mut self) -> Result<String> {
        anyhow::bail!("not served in a browser-prompt-only run")
    }
    fn install_os_updates(&mut self, _: Option<os_update::InstallAuth>) -> Result<String> {
        anyhow::bail!("not served in a browser-prompt-only run")
    }
    fn check_in(&mut self) -> Result<String> {
        anyhow::bail!("not served in a browser-prompt-only run")
    }
    fn browser_prompt(&mut self, body: &str) -> String {
        browser_service::answer(body)
    }
}

/// The per-user LaunchAgent's job (`--agent`): runs continuously in the logged-in user's own
/// session — not root, so it can show dialogs/notifications directly, no privilege trickery
/// needed — tracking the fleet-wide patching policy and driving the confirm/delay/patch flow
/// once it's due, plus the menu bar icon (progress / next check-in / next due / Check In Now /
/// Patch Now).
///
/// Splits into two threads because of a hard platform requirement: on macOS, any UI — including
/// just a menu bar status item — must live on the main thread and be driven by a running Cocoa
/// event loop, but the scheduler needs to block on HTTP calls, 5-minute warnings, and `osascript`
/// dialogs. So the *scheduler* runs on a background thread (this function's original loop,
/// unchanged in spirit), and the *main* thread runs winit's event loop hosting the tray icon.
/// They talk to each other one direction each: the scheduler pushes `AgentStatus` and
/// `CheckInStatus` updates to the menu (`report`, ultimately a winit `EventLoopProxy`), and a
/// click on "Check In Now" or "Patch Now" sends a `MenuAction` back to the scheduler over
/// `menu_rx` — see `tray_menu` and `status`.
fn run_ui_agent() -> Result<()> {
    let config = Config::load_for_user_agent();
    let state_dir = config::user_state_dir()?;
    logging::init(&state_dir.join("agent.log"));
    logging::info(&format!("kintsugi-agent (--agent) starting; api_base_url={} state_dir={}", config.api_base_url, state_dir.display()));

    let serial_number = system_info::serial_number().context("could not determine serial number")?;

    // Reads the identity the root daemon already enrolled (see run_daemon) — this process never
    // enrolls one itself, since it deliberately doesn't run as root and enrollment's whole point
    // is establishing an identity for the *host*, not a second one for whichever user is logged
    // in. If the daemon hasn't enrolled yet (e.g. very first boot, no enrollment token configured
    // yet), every request below simply gets rejected by nginx until it has — see
    // identity::load_or_enroll's own logging for why.
    let agent_identity = identity::load(&config::identity_dir());
    if agent_identity.is_none() {
        logging::warn("no enrolled agent identity found yet — requests will be rejected until the root daemon enrolls one");
    }
    let client = identity::build_client(UI_AGENT_HTTP_TIMEOUT, agent_identity.as_ref())
        .context("failed to build HTTP client")?;

    let policy_cache_path = config::user_policy_cache_path()?;
    let schedule_state_path = state_dir.join("schedule.json");

    let (menu_tx, menu_rx) = mpsc::channel();
    let report: StatusReporterFn = tray_menu::report_status;

    // Set by the menu bar popup's "End remote session" and cleared by whoever acts on it. Shared
    // rather than a channel because the click has to be meaningful whether or not a session is
    // running at that instant — see `tray_menu::act`.
    let end_remote_session = std::sync::Arc::new(std::sync::atomic::AtomicBool::new(false));

    // A third thread, and the reason it is separate from the scheduler: it spends its whole life
    // blocked on a socket, whereas the scheduler spends its whole life asleep on a timer. Sharing
    // one would mean a session request waiting up to a minute for the next tick, which defeats the
    // point of holding a socket at all.
    //
    // This is the only part of this agent that holds a *standing* connection to the server.
    // Everything else — check-in, policy, patch results — is a request the agent makes when it has
    // something to say. Remote control is the one case where the server needs to reach the host,
    // and an hourly check-in cannot carry "somebody would like to see your screen now".
    let remote_control_serial = serial_number.clone();
    let remote_control_flag = end_remote_session.clone();
    std::thread::spawn(move || remote_control::run(remote_control_serial, remote_control_flag));

    // The policy wait runs here, behind the menu bar icon, rather than ahead of `tray_menu::run`
    // — see `wait_for_policy` for what it cost when it did not. Its reports cannot be lost to an
    // icon that does not exist yet: they are dispatched to the main queue, which runs nothing
    // until `tray_menu::run` reaches `app.run()`, and that function fills `MENU_STATE` first.
    std::thread::spawn(move || {
        let mut client = client;
        let mut agent_identity = agent_identity;
        let current_policy = wait_for_policy(&config, &policy_cache_path, &mut client, &mut agent_identity, &menu_rx, report);
        let state = ScheduleState::load_or_default(&schedule_state_path, &current_policy);
        run_scheduler(client, config, current_policy, state, schedule_state_path, serial_number, agent_identity, policy_cache_path, menu_rx, report)
    });

    // Blocks for the rest of the process's life — this call never returns normally.
    // The browser relaunch notice: polls only while the administrator's switch file exists and a cycle is open.
    browser_prompt::spawn();

    tray_menu::run(menu_tx, end_remote_session)
}

/// Blocks until a patching policy is available — fetched, or cached from an earlier run — which is
/// the first thing the scheduler needs. Unlike the Windows and Linux agents' identically-named
/// functions, which can only wait for the root half to publish one, this process holds the agent
/// identity and fetches for itself (see `clients/macos-agent/CLAUDE.md`).
///
/// Ordinarily this returns on the first attempt. What it waits out is a fresh install: install.sh
/// starts this LaunchAgent alongside the root daemon, and the daemon's first run has to enroll
/// before there is an identity to present. Until then `/api/patching-policy`, which is inside
/// nginx's client-certificate regex, answers 403 — and with no cache yet there is nothing to fall
/// back on.
///
/// That used to be invisible twice over. The wait sat ahead of `tray_menu::run`, so there was no
/// menu bar icon at all; and the HTTP client was built once, at startup, from whatever identity
/// was on disk then. Every first install therefore waited forever, presenting no certificate long
/// after the daemon had enrolled, behind nothing but a once-a-minute 403 in agent.log — an agent
/// that looked like it had not installed, fixed by restarting it. The icon now goes up first and
/// this reports `WaitingForPolicy` behind it, re-reading the identity every tick
/// (`refresh_identity`) so the first attempt after enrollment succeeds. The Windows and Linux
/// agents shipped the same icon-first fix in 0.11.2 and 0.12.1; see `clients/CLAUDE.md`.
///
/// Servicing `menu_rx` here rather than sleeping is the other half, as on the other two agents.
/// "Check In Now" asks the root daemon to run, which is what enrolls a host whose first attempt
/// failed — so it is the one action that can end this state from the outside. "Patch Now" is
/// greyed by `AgentStatus::WaitingForPolicy`.
fn wait_for_policy(
    config: &Config,
    policy_cache_path: &std::path::Path,
    client: &mut reqwest::blocking::Client,
    agent_identity: &mut Option<identity::AgentIdentity>,
    menu_rx: &mpsc::Receiver<MenuAction>,
    report: StatusReporterFn,
) -> policy::PatchingPolicy {
    // The first attempt goes out with or without an identity: it falls back to the cache, which
    // is the usual answer on every start after the first.
    if let Some(policy) = policy::load_or_fetch(client, config, policy_cache_path) {
        return policy;
    }

    logging::info("waiting for a patching policy before scheduling anything");
    report(AgentStatus::WaitingForPolicy);
    show_scheduled_check_in();

    loop {
        match menu_rx.recv_timeout(AGENT_POLL_INTERVAL) {
            Ok(MenuAction::CheckInNow) => {
                logging::info("Check In Now clicked while waiting for a policy");
                tray_menu::report_check_in(CheckInStatus::InProgress);
                checkin_schedule::request_now(&config::queue_dir());
                show_scheduled_check_in();
            }
            // Nothing about installing an offered title needs a patching policy — the daemon
            // fetches and verifies the row itself — so this is served here as everywhere else.
            Ok(MenuAction::Install(index)) => install_self_service(index),
            // Greyed while this state is showing, so this only happens for a click already on its
            // way. Saying so beats silence for an action the user just took.
            Ok(MenuAction::PatchNow) => {
                logging::info("Patch Now ignored: no patching policy has reached this host yet");
                dialogs::notify("Not ready yet", "This Mac is still setting up. Try again in a few minutes.");
            }
            Err(mpsc::RecvTimeoutError::Timeout) => {}
            Err(mpsc::RecvTimeoutError::Disconnected) => {
                // As in `run_scheduler`: the sender lives in tray_menu for the life of the process,
                // so this should never happen, but polling beats spinning on an instant error.
                logging::error("menu action channel disconnected unexpectedly");
                std::thread::sleep(AGENT_POLL_INTERVAL);
            }
        }

        refresh_identity(agent_identity, client);
        // Without an identity a fetch can only draw nginx's 403, once a minute, into agent.log —
        // noise rather than news. The cache is still worth a look: it costs a file read.
        let policy = if agent_identity.is_some() {
            policy::load_or_fetch(client, config, policy_cache_path)
        } else {
            policy::load_cached(policy_cache_path)
        };
        if let Some(policy) = policy {
            logging::info("patching policy available; scheduling resumes");
            return policy;
        }
    }
}

/// Re-reads the identity the root daemon writes, and rebuilds `client` around it whenever it has
/// appeared or changed since this process last looked.
///
/// The rebuild is the half that was missing. `run_scheduler` already re-read the identity every
/// tick, and logged that it was "now available" — but the client it kept using had been built at
/// startup without one, so every request still went out with no certificate and nginx still
/// answered 403. Only `Patch Now`'s guard noticed the identity at all.
///
/// *Changed*, not just appeared, because the same trap has a second door. Recovering from a
/// regenerated CA means deleting `identity/` and letting the daemon enroll again (see
/// `clients/macos-agent/CLAUDE.md`), and a per-user process that only ever filled an empty slot
/// would go on presenting the old certificate — one nginx no longer trusts — for the rest of its
/// life, which is the same silent 403 until somebody restarts it. Three small file reads a minute
/// is the whole cost of watching for that. See `identity_to_adopt` for the decision itself.
///
/// `identity::enroll` writes its files one after another rather than atomically, so a tick can
/// read a new certificate beside the old key. That is self-correcting rather than dangerous: the
/// torn pair either fails to build (logged, nothing adopted) or builds a client that fails its
/// handshakes, and the next tick reads the finished set, sees it differ again and adopts that.
/// A client that will not build is never adopted, so this process never claims an identity its
/// client is not actually presenting.
fn refresh_identity(agent_identity: &mut Option<identity::AgentIdentity>, client: &mut reqwest::blocking::Client) {
    let Some(found) = identity_to_adopt(agent_identity.as_ref(), identity::load(&config::identity_dir())) else { return };
    match identity::build_client(UI_AGENT_HTTP_TIMEOUT, Some(&found)) {
        Ok(rebuilt) => {
            logging::info(if agent_identity.is_some() {
                "agent identity changed on disk (the root daemon must have re-enrolled); now presenting the new certificate"
            } else {
                "agent identity now available (the root daemon must have enrolled since this process started)"
            });
            *client = rebuilt;
            *agent_identity = Some(found);
        }
        Err(err) => logging::warn(&format!("found an agent identity but could not build a client with it: {err:#}")),
    }
}

/// What `refresh_identity` should switch to, given what it holds and what is on disk now — `None`
/// for "keep what you have".
///
/// Nothing on disk while something is held is deliberately *not* a reason to drop it: that is the
/// moment between deleting `identity/` and the daemon's enrollment finishing, and the old
/// certificate is no worse than none for the minute or so it lasts. It is also what an unreadable
/// key looks like, and throwing away a working client over a permissions blip would be worse.
fn identity_to_adopt(
    held: Option<&identity::AgentIdentity>,
    on_disk: Option<identity::AgentIdentity>,
) -> Option<identity::AgentIdentity> {
    match (held, on_disk) {
        (_, None) => None,
        (Some(held), Some(found)) if *held == found => None,
        (_, Some(found)) => Some(found),
    }
}

/// A click on an Install button in the menu bar popup: asks the root daemon to install the offered
/// title, and tells the person who clicked how it went — in a notification, and on the button's row
/// (`tray_menu::report_install`), which the click itself already set to "Installing…".
///
/// The request is the ordinary `AppPatch`, carrying only the name — the daemon re-fetches the row
/// and verifies the script, the action and every secret before running anything (see
/// `DaemonRequestHandler::patch_application`), so this process never handles a script or a secret.
/// On a thread of its own, because the daemon may take up to `upgrade::ACTION_WAIT` to answer and
/// the scheduler must stay free for the popup meanwhile. Kept in step with the other two agents'
/// `install_self_service`.
fn install_self_service(index: usize) {
    let Some(name) = self_service::shown_name(index) else {
        logging::warn(&format!("Install button {index} no longer names anything; ignoring the click"));
        return;
    };
    logging::info(&format!("asking the root daemon to install the self-service title {name}"));
    dialogs::notify(&format!("Installing {name}"), "You'll be told when it's done.");

    std::thread::spawn(move || match queue::submit(&config::queue_dir(), queue::RequestKind::AppPatch, &name) {
        Ok(result) if result.success => {
            logging::info(&format!("self-service install of {name} finished"));
            tray_menu::report_install(&name, tray_popup::InstallState::Installed);
            dialogs::notify(&format!("{name} is installed"), "It's ready to use.");
        }
        Ok(result) => {
            logging::error(&format!("self-service install of {name} failed: {}", result.output.trim()));
            tray_menu::report_install(&name, tray_popup::InstallState::Failed);
            dialogs::notify(&format!("{name} couldn't be installed"), "If this keeps happening, contact IT.");
        }
        Err(err) => {
            logging::error(&format!("could not ask the root daemon to install {name}: {err:#}"));
            tray_menu::report_install(&name, tray_popup::InstallState::Failed);
            dialogs::notify(&format!("{name} couldn't be installed"), "Try again later.");
        }
    });
}

/// Puts the root daemon's hourly minute back on the menu's "Next check-in" line, which also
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
type CycleFn = fn(
    &reqwest::blocking::Client,
    &Config,
    &policy::PatchingPolicy,
    &mut ScheduleState,
    &str,
    &identity::AgentIdentity,
    &StatusReporter,
);

/// Runs one patch cycle on its own thread, handing it the schedule state for the duration and
/// getting it back when it finishes.
///
/// A thread rather than a plain call, because the confirmation dialog stands there for a whole
/// delay period and the scheduler used to be parked inside it for all of it: the "Next check-in"
/// line stopped updating, and a menu click sat in the channel until the dialog came down, which
/// from the menu bar looks like the item did nothing. (The Linux agent had a third and worse
/// symptom — see its own copy of this comment.)
///
/// The state goes *with* the cycle rather than being shared behind a lock: a mutex held for the
/// hours a dialog can stand there would have moved the block rather than removed it, since
/// `is_due` would then be the thing waiting. So `state` being `None` in `run_scheduler`'s loop is
/// exactly "a cycle is in flight", and it is what stops a second one starting.
///
/// Everything else is cheap to hand over — the `Client` shares its connection pool with the
/// clone, `report` is a function pointer — and each cycle works from the policy and identity as
/// they were when it started. That is no different from before: the loop's re-reads only ever
/// affected the *next* cycle, and neither a policy nor a certificate changes mid-cycle in a way
/// this one would want to act on.
fn spawn_cycle(
    cycle: CycleFn,
    client: &reqwest::blocking::Client,
    config: &Config,
    policy: &policy::PatchingPolicy,
    mut state: ScheduleState,
    serial_number: &str,
    identity: &identity::AgentIdentity,
    report: StatusReporterFn,
) -> std::thread::JoinHandle<ScheduleState> {
    let (client, config, policy) = (client.clone(), config.clone(), policy.clone());
    let (serial_number, identity) = (serial_number.to_string(), identity.clone());
    std::thread::spawn(move || {
        cycle(&client, &config, &policy, &mut state, &serial_number, &identity, &report);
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
    client: &reqwest::blocking::Client,
    config: &Config,
    policy: &policy::PatchingPolicy,
    mut state: ScheduleState,
    serial_number: &str,
    identity: &identity::AgentIdentity,
    report: StatusReporterFn,
    application_names: Vec<String>,
) -> std::thread::JoinHandle<ScheduleState> {
    let (client, config, policy) = (client.clone(), config.clone(), policy.clone());
    let (serial_number, identity) = (serial_number.to_string(), identity.clone());
    std::thread::spawn(move || {
        patch_cycle::run_forced(&client, &config, &policy, &mut state, &serial_number, &identity, &report, &application_names);
        state
    })
}

/// `spawn_forced_cycle` for a retry of a failed patch — see `patch_cycle::run_retry`, which is why
/// it is not the same function: a retry shows nothing, and an administrator's forced run does.
///
/// Kept identical in the other two agents.
fn spawn_retry_cycle(
    client: &reqwest::blocking::Client,
    config: &Config,
    policy: &policy::PatchingPolicy,
    mut state: ScheduleState,
    serial_number: &str,
    identity: &identity::AgentIdentity,
    report: StatusReporterFn,
    application_names: Vec<String>,
) -> std::thread::JoinHandle<ScheduleState> {
    let (client, config, policy) = (client.clone(), config.clone(), policy.clone());
    let (serial_number, identity) = (serial_number.to_string(), identity.clone());
    std::thread::spawn(move || {
        patch_cycle::run_retry(&client, &config, &policy, &mut state, &serial_number, &identity, &report, &application_names);
        state
    })
}

/// Whether a due cycle may start now, which turns on whether its confirmation dialog would be
/// seen — see `presence`. Logs the hold when it begins and again when it lifts, and nothing in
/// between: `held_for` is the reason last logged, kept by the caller across ticks.
///
/// Only the automatic entry point asks. "Patch Now" is a click, so somebody is looking; a forced
/// run is an administrator's decision that the interruption is warranted, and it shows nothing
/// that needs an answer (see `patch_cycle::run_forced`). Kept identical in the other two agents.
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
/// thread. Reports its state to the menu bar via `report` at every meaningful transition, and
/// treats a "Patch Now" click the same as a naturally due cycle except it skips the confirm/delay
/// step entirely (see `patch_cycle::run_now`). A "Check In Now" click goes to the root daemon
/// through the queue (see `checkin_schedule::request_now`).
fn run_scheduler(
    mut client: reqwest::blocking::Client,
    config: Config,
    mut current_policy: policy::PatchingPolicy,
    state: ScheduleState,
    schedule_state_path: std::path::PathBuf,
    serial_number: String,
    // Whatever `identity::load` found (or didn't) at process startup — this process never enrolls
    // one itself (see run_ui_agent's own comment on that), but it's not necessarily *permanently*
    // unenrolled either: the root daemon enrolls independently and asynchronously, and this
    // per-user process is long-running (KeepAlive), so it can easily already be up and running
    // from before the daemon ever got there (first boot, a delayed enrollment token, ...). So
    // the loop below re-checks disk on every tick rather than giving up for
    // the rest of this process's life — cheap (a few local file reads, no network) next to the
    // alternative of the menu bar silently refusing to work until someone thinks to restart it.
    // `wait_for_policy` has usually picked it up already; and finding it means rebuilding `client`
    // too, which is why the two travel together through `refresh_identity` — which also notices a
    // re-enrollment replacing an identity this process already holds.
    mut agent_identity: Option<identity::AgentIdentity>,
    policy_cache_path: std::path::PathBuf,
    menu_rx: mpsc::Receiver<MenuAction>,
    report: StatusReporterFn,
) {
    report(AgentStatus::Idle { next_due_epoch: state.next_due_epoch() });

    // `None` for exactly as long as a cycle owns the schedule state — see `spawn_cycle`, which is
    // also why this loop can be sure it is never running two.
    let mut state = Some(state);
    let mut in_flight: Option<std::thread::JoinHandle<ScheduleState>> = None;

    // The daemon's schedule, as last shown in the menu. Re-read every tick — the daemon persists a
    // minute on its first run and the server may move it on any check-in — but only pushed to the
    // menu when the answer changes, which is once an hour: `tray_menu::format_due` shells out to
    // `date`, and there is no reason to do that once a minute for a line that has not moved.
    let checkin_schedule_path = config::checkin_schedule_path();
    let mut shown_check_in: Option<CheckInStatus> = None;

    // Why a due cycle is being held rather than started — see `prompt_can_be_seen`. Kept across
    // ticks only so the hold is logged when it begins and when it ends, not once a minute.
    let mut held_for: Option<String> = None;

    let os_download_progress_path = config::os_download_progress_path();
    let mut shown_prefetch: Option<AgentStatus> = None;

    // When the check-in's silent pass next runs — `SILENT_PASS_DELAY` after the next check-in, as
    // the daemon's schedule predicts it. `None` until the schedule is known, and again right after
    // a pass starts, so the next tick sets it from the check-in after that.
    let mut silent_pass_epoch: Option<u64> = None;

    // The popup's "Install software" list, as last pushed to it. The root daemon rewrites the cache
    // at its hourly check-in; re-reading it every tick costs one small file read, and the popup is
    // only told when the list actually changed.
    let self_service_path = config::self_service_path();
    let mut shown_offers: Option<Vec<self_service::Offer>> = None;

    loop {
        // Takes the schedule state back from a cycle that has finished, and says so. Reporting
        // here rather than trusting the cycle to is what covers its early returns — an
        // unreachable server, nothing to patch, a dialog that would not launch — since those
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

        refresh_identity(&mut agent_identity, &mut client);

        if policy::is_stale(&current_policy, POLICY_REFRESH_INTERVAL) {
            if let Some(refreshed) = policy::load_or_fetch(&client, &config, &policy_cache_path) {
                current_policy = refreshed;
            }
        }

        let next_check_in_epoch = checkin_schedule::next_check_in_epoch(&checkin_schedule_path);
        if silent_pass_epoch.is_none() {
            silent_pass_epoch = next_check_in_epoch.map(|epoch| epoch + SILENT_PASS_DELAY);
        }

        let next_check_in = CheckInStatus::Scheduled { next_epoch: next_check_in_epoch };
        if shown_check_in != Some(next_check_in) {
            tray_menu::report_check_in(next_check_in);
            shown_check_in = Some(next_check_in);
        }

        let offers = self_service::load(&self_service_path);
        if shown_offers.as_ref() != Some(&offers) {
            tray_menu::report_self_service(offers.clone());
            shown_offers = Some(offers);
        }

        // The daemon's background pre-fetch, surfaced in the menu bar. It runs in the *other*
        // process, so a file is the only way this one hears about it at all — and without this the
        // menu would say "next patch due" while 15GB came down behind it, which is how a user ends
        // up asking whether the thing is working.
        //
        // Only while this process has nothing of its own to report: a running cycle owns the status
        // line, and the daemon's pre-fetch stands aside for queued requests anyway, so the two
        // should not overlap for long. `report_prefetch` keeps the last value it pushed so an
        // unchanged percentage does not redraw the menu on every tick.
        if in_flight.is_none() {
            let progress = os_update::read_progress(&os_download_progress_path, schedule::now_epoch());
            let reported = progress.as_ref().map(|progress| AgentStatus::PreFetching {
                current: progress.describe(),
                percent: progress.overall_percent(),
            });
            if reported != shown_prefetch {
                // Coming *out* of a pre-fetch hands the line back to the idle state rather than
                // leaving the last percentage sitting there.
                match (&reported, state.as_ref()) {
                    (Some(status), _) => report(status.clone()),
                    (None, Some(current)) => report(AgentStatus::Idle { next_due_epoch: current.next_due_epoch() }),
                    (None, None) => {}
                }
                shown_prefetch = reported;
            }
        }

        // Waits on the channel rather than sleeping and polling it once per iteration — a click
        // in the menu bar wakes this immediately instead of sitting unnoticed for up to
        // AGENT_POLL_INTERVAL, which from the menu bar just looks like the button did nothing.
        match menu_rx.recv_timeout(AGENT_POLL_INTERVAL) {
            Ok(MenuAction::PatchNow) => {
                logging::info("scheduler received the Patch Now signal");
                // Every branch that declines has to say so out loud: unlike a naturally-due cycle
                // finding nothing to do (silent by design — see patch_cycle::run), this is an
                // explicit action the user just took, so it must never look like nothing happened
                // even when there's a real reason it can't proceed.
                match (state.take(), &agent_identity) {
                    (Some(owned), Some(identity)) => {
                        in_flight = Some(spawn_cycle(
                            patch_cycle::run_now,
                            &client,
                            &config,
                            &current_policy,
                            owned,
                            &serial_number,
                            identity,
                            report,
                        ));
                    }
                    (Some(owned), None) => {
                        state = Some(owned);
                        logging::warn("Patch Now ignored: no enrolled agent identity yet");
                        dialogs::notify("Not ready yet", "This Mac is still setting up. Try again in a few minutes.");
                    }
                    // The menu greys both actions whenever this can happen, so getting here means
                    // a click was already on its way.
                    (None, _) => {
                        logging::info("Patch Now ignored: a patch cycle is already running");
                        dialogs::notify("Already updating", "Updates are already being installed.");
                    }
                }
            }
            Ok(MenuAction::Install(index)) => install_self_service(index),
            Ok(MenuAction::CheckInNow) => {
                logging::info("scheduler received the Check In Now signal");
                tray_menu::report_check_in(CheckInStatus::InProgress);
                checkin_schedule::request_now(&config::queue_dir());
                // Forces the schedule line back at the top of the next tick, whatever it now says
                // — the server may just have moved this host's minute.
                shown_check_in = None;
            }
            Err(mpsc::RecvTimeoutError::Timeout) => {
                // An administrator's forced run is collected before the due check and takes
                // precedence over it, because this is the emergency path and the two cannot run at
                // once — the schedule state goes *into* a cycle by ownership (see `spawn_cycle`).
                // Nothing is lost by the ordering: a forced run does not register a completed cycle
                // (see `patch_cycle::run_forced`), so a cycle that was due stays due and the next
                // tick starts it.
                //
                // Polled once a tick, which is the whole latency budget of an emergency patch on a
                // host somebody is logged in to: a minute, against the hours a patching interval
                // takes. The cost is one small GET per minute per logged-in host; the server
                // answers an empty list, which is the usual answer.
                //
                // Gated on an identity because the request needs this host's client certificate to
                // get past nginx at all, and a 403 once a minute would be noise rather than news.
                let forced = match (state.as_ref(), &agent_identity) {
                    (Some(_), Some(_)) => match forced_patch_run::collect(&client, &config, &serial_number) {
                        Ok(runs) => runs,
                        Err(err) => {
                            logging::warn(&format!("could not check for forced patch runs: {err:#}"));
                            Vec::new()
                        }
                    },
                    _ => Vec::new(),
                };

                if !forced.is_empty() {
                    logging::info(&format!(
                        "collected {} forced patch run(s): {}",
                        forced.len(),
                        forced.iter().map(|run| format!("{} ({})", run.application_name, run.id)).collect::<Vec<_>>().join(", ")
                    ));

                    let application_names = forced.into_iter().map(|run| run.application_name).collect();
                    // Both are Some — that is what the match above just established, and neither
                    // can have changed since: this is the same loop iteration.
                    let owned = state.take().expect("a forced run is only collected when the state is here");
                    let identity = agent_identity.as_ref().expect("a forced run is only collected when an identity is here");
                    in_flight = Some(spawn_forced_cycle(
                        &client,
                        &config,
                        &current_policy,
                        owned,
                        &serial_number,
                        identity,
                        report,
                        application_names,
                    ));
                } else if state.as_ref().is_some_and(|current| current.is_due()) && prompt_can_be_seen(&mut held_for) {
                    match &agent_identity {
                        Some(identity) => {
                            let owned = state.take().expect("just checked that the state is here");
                            in_flight = Some(spawn_cycle(
                                patch_cycle::run,
                                &client,
                                &config,
                                &current_policy,
                                owned,
                                &serial_number,
                                identity,
                                report,
                            ));
                        }
                        None => logging::warn("patch cycle due, but skipped: no enrolled agent identity yet"),
                    }
                } else if let (Some(names), Some(identity)) = (
                    state.as_ref().filter(|current| !current.is_due()).map(|current| current.due_retries()).filter(|names| !names.is_empty()),
                    &agent_identity,
                ) {
                    // A failed patch whose backoff is over, while the scheduled cycle is not due. It
                    // goes through `run_retry`: no confirm/delay dialog (the person already agreed to
                    // this patch, so a retry must neither ask again nor spend the delay budget), no
                    // `register_completed` (the real cycle keeps its own time) and nothing shown at
                    // all: it patches only what is shut, so there is nothing to save, and the failure
                    // is already on Failed Updates. See `retry_state` and `patch_cycle::run_retry`.
                    // Not held for `prompt_can_be_seen`: it shows nothing, and a locked Mac is the
                    // best time for it.
                    logging::info(&format!("retrying failed patch(es): {}", names.join(", ")));
                    let owned = state.take().expect("just checked that the state is here");
                    in_flight = Some(spawn_retry_cycle(&client, &config, &current_policy, owned, &serial_number, identity, report, names));
                } else if silent_pass_epoch.is_some_and(|epoch| schedule::now_epoch() >= epoch) && shown_prefetch.is_none() {
                    // Last of the three, and only when the state is free. A due cycle patches
                    // everything shut before it prompts (`patch_shut_applications`), so it leaves
                    // this nothing to do; a forced run is an emergency and goes first, and the
                    // pass simply starts on a later tick. Not held for `prompt_can_be_seen` — it
                    // shows nothing; see `run_silent`.
                    //
                    // Held while the daemon pre-fetches a macOS update, though. A daemon-run row is
                    // an `AppPatch` request, launchd will not start a second daemon while the one
                    // downloading is still running, and `PatchingInBackground` greys the menu — so
                    // starting now would put back the menu left dead for hours behind a download
                    // that `prefetch_os_updates` was moved out of the cycle to remove. The epoch is
                    // left set, so the pass starts on the first tick after the fetch ends.
                    if let (Some(_), Some(identity)) = (state.as_ref(), &agent_identity) {
                        silent_pass_epoch = None;
                        let owned = state.take().expect("just checked that the state is here");
                        in_flight = Some(spawn_cycle(
                            patch_cycle::run_silent,
                            &client,
                            &config,
                            &current_policy,
                            owned,
                            &serial_number,
                            identity,
                            report,
                        ));
                    }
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

/// Combines the bundle scan (/Applications, one folder deep, and the JDKs
/// under /Library/Java — see `system_info::APPLICATIONS_DIR`) with Homebrew
/// formulae/casks. A cask-installed GUI app also lives under /Applications,
/// so the scan is told which bundle paths Homebrew already accounts for
/// (`cask_bundle_paths`) and skips those, keeping the Homebrew-tagged
/// entry as the single source of truth for that app rather than also
/// reporting it as a separate, unmanaged application. The scan itself
/// tells App Store installs apart from standalone bundles by their receipt
/// (see `system_info::read_app_bundle`). Any remaining exact
/// (name, version, ...) duplicates are still deduplicated, since the
/// backend rejects duplicate (host, name, version) rows in a single report.
fn collect_installed_applications() -> Vec<InstalledApp> {
    let homebrew = system_info::scan_homebrew();

    let mut seen = HashSet::new();
    system_info::scan_installed_bundles(&homebrew.cask_bundle_paths)
        .into_iter()
        .chain(homebrew.apps)
        .filter(|app| seen.insert(app.clone()))
        .collect()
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

    fn upgrade_row(name: &str, package_manager: Option<&str>, action: Option<&str>) -> upgrade::UpgradeStatus {
        upgrade::UpgradeStatus {
            application_name: name.to_string(),
            installed_version: "1.0".to_string(),
            latest_version: Some("2.0".to_string()),
            update_available: true,
            method: upgrade::UpgradeMethod::Script,
            application_identifier: Some("com.example.app".to_string()),
            command: None,
            notes: None,
            script: Some("#!/bin/bash\n".to_string()),
            script_signature: Some("sig".to_string()),
            command_signature: None,
            package_manager: package_manager.map(str::to_string),
            action: action.map(str::to_string),
            self_service: false,
            action_signature: None,
            secrets: Vec::new(),
        }
    }

    /// Only an AI-researched, signed row runs at the login window: Homebrew refuses root, App Store needs a
    /// user's store session, software titles are `act_on_assigned`'s, and an unverified row never runs.
    #[test]
    fn the_login_window_pass_keeps_only_signed_ai_researched_rows() {
        let rows = vec![
            upgrade_row("Ollama", None, None),
            upgrade_row("Firefox", Some("Homebrew"), None),
            upgrade_row("Slack", Some("App Store"), None),
            upgrade_row("Zoom", None, Some("Install")),
            upgrade_row("Unsigned", None, None),
        ];
        let kept = login_window_rows(rows, |status| status.application_name != "Unsigned");
        assert_eq!(kept.iter().map(|row| row.application_name.as_str()).collect::<Vec<_>>(), ["Ollama"]);
    }

    fn parse(args: &[&str]) -> std::result::Result<Mode, String> {
        parse_mode(&args.iter().map(|arg| arg.to_string()).collect::<Vec<_>>())
    }

    #[test]
    fn every_launchd_job_command_line_is_accepted() {
        assert_eq!(parse(&[]), Ok(Mode::Daemon));
        assert_eq!(parse(&["--agent"]), Ok(Mode::UiAgent));
        assert_eq!(parse(&["--remote-shell"]), Ok(Mode::RemoteShell));
    }

    #[test]
    fn version_is_its_own_mode() {
        assert_eq!(parse(&["--version"]), Ok(Mode::Version));
        assert_eq!(parse(&["--diagnose-security-agents"]), Ok(Mode::DiagnoseSecurityAgents));
        assert_eq!(parse(&["--diagnose-security-install"]), Ok(Mode::DiagnoseSecurityInstall));
    }

    #[test]
    fn diagnose_browsers_takes_an_optional_fixed_version() {
        assert_eq!(parse(&["--diagnose-browsers"]), Ok(Mode::DiagnoseBrowsers(None)));
        assert_eq!(parse(&["--diagnose-browsers", "999.0.0.0"]), Ok(Mode::DiagnoseBrowsers(Some("999.0.0.0".to_string()))));
        assert!(parse(&["--diagnose-browsers", "1", "2"]).is_err());
    }

    #[test]
    fn preview_popups_takes_its_own_options() {
        assert_eq!(parse(&["--preview-popups"]), Ok(Mode::PreviewPopups(Vec::new())));
        assert_eq!(
            parse(&["--preview-popups", "--organisation", "Example IT"]),
            Ok(Mode::PreviewPopups(vec!["--organisation".to_string(), "Example IT".to_string()]))
        );
    }

    /// Each of these used to fall through to the root check-in — see `parse_mode`.
    #[test]
    fn anything_else_is_refused_rather_than_run_as_a_check_in() {
        for args in [
            &["-v"][..],
            &["-V"],
            &["--help"],
            &["version"],
            &["--agnet"],
            &[""],
            &["--agent", "--remote-shell"],
            &["--agent", "--version"],
            &["--remote-shell", "extra"],
        ] {
            assert!(parse(args).is_err(), "{args:?} should have been refused");
        }
    }

    fn identity(certificate: &str) -> identity::AgentIdentity {
        identity::AgentIdentity {
            certificate_pem: certificate.to_string(),
            private_key_pem: "key".to_string(),
            artifact_signing_public_key_pem: "pub".to_string(),
        }
    }

    #[test]
    fn an_identity_appearing_is_adopted() {
        assert_eq!(identity_to_adopt(None, Some(identity("new"))), Some(identity("new")));
    }

    #[test]
    fn nothing_on_disk_is_nothing_to_adopt() {
        assert_eq!(identity_to_adopt(None, None), None);
    }

    #[test]
    fn the_identity_already_held_is_not_adopted_again() {
        assert_eq!(identity_to_adopt(Some(&identity("same")), Some(identity("same"))), None);
    }

    /// The CA-regeneration case: `identity/` deleted and enrolled again under this process.
    #[test]
    fn a_re_enrollment_replaces_the_held_identity() {
        assert_eq!(identity_to_adopt(Some(&identity("old")), Some(identity("new"))), Some(identity("new")));
    }

    /// Mid re-enrollment, or a key that could not be read: keep the client that works.
    #[test]
    fn an_identity_vanishing_from_disk_keeps_the_one_held() {
        assert_eq!(identity_to_adopt(Some(&identity("old")), None), None);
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
            logged_in_user: None,
            disk_encryption: disk_encryption.map(str::to_string),
        };
        let json = |disk_encryption| serde_json::to_value(request(disk_encryption)).unwrap();

        assert_eq!(json(Some("on"))["diskEncryption"], serde_json::json!("on"));
        assert_eq!(json(Some("unknown"))["diskEncryption"], serde_json::json!("unknown"));
        assert!(json(None).get("diskEncryption").is_none());
    }
}
