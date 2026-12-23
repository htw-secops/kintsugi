use std::ffi::CStr;
use std::fs;
use std::os::unix::fs::PermissionsExt;
use std::path::{Path, PathBuf};

use anyhow::{Context, Result};
use serde::Deserialize;

/// Default backend base URL, used when no config file or environment
/// override is present. This will change once the backend has a stable,
/// non-development address.
const DEFAULT_API_BASE_URL: &str = "https://kintsugi.example.com:8443";

/// Configuration and mutable state live in two different places here, where the macOS agent keeps
/// both under one `/Library/Application Support/kintsugi-agent`. That's the FHS: `/etc` is for
/// configuration a human (or a config-management tool) edits, `/var/lib` is for state a program
/// owns and rewrites. Keeping them apart is also what lets the packaging mark `/etc` as
/// configuration and leave it alone on an upgrade while `/var/lib` — the enrolled identity in
/// particular — survives untouched.
const CONFIG_PATH: &str = "/etc/kintsugi-agent/config.toml";
const CONFIG_DIR: &str = "/etc/kintsugi-agent";
const STATE_DIR: &str = "/var/lib/kintsugi-agent";

/// The modes `packaging/install.sh` gives the two directories the privilege split rests on, kept
/// here as well because the installer is not the only thing that has to get them right — see
/// `repair_directory_modes`, which re-asserts them on every check-in.
///
/// `0711` on the state directory is traverse-only: root remains the only one who can *list* it or
/// read the identity inside it, but any user can walk through it to reach the queue below. It has
/// to be at least that, because a `0700` parent makes the queue's own `1733` meaningless — the
/// drop-box is unreachable no matter what mode it carries, and the per-user process cannot write a
/// request or a heartbeat into it. That shipped in 0.5.0, and the visible symptom was the
/// misleading "the root service is not installed" warning in `main::run_ui_agent`.
pub const STATE_DIR_MODE: u32 = 0o711;

/// See `QUEUE_DIR` and `queue`'s module documentation for what each bit of this is carrying.
pub const QUEUE_DIR_MODE: u32 = 0o1733;

/// The mode `packaging/install.sh` gives `config.toml`, re-asserted beside the two directory modes
/// above. `0600`, because the file carries the enrollment token — a credential that enrolls a host
/// into the fleet — until this host enrolls, and nothing outside root needs to read it: the
/// per-user process makes no network call, `Config::load` treats an unreadable file as absent, and
/// the only field it would have shown is `api_base_url` in its own log line. The macOS agent's
/// `config.toml` is `root:admin 0640` instead, because there the per-user process does talk to the
/// server. It shipped `0644` here, which handed the token to every local account.
pub const CONFIG_FILE_MODE: u32 = 0o600;

const ENV_OVERRIDE: &str = "PATCHING_AGENT_API_BASE_URL";
const ENROLLMENT_TOKEN_ENV_OVERRIDE: &str = "PATCHING_AGENT_ENROLLMENT_TOKEN";

/// Where this agent's mutual-TLS identity (certificate, private key, pinned CA and
/// artifact-signing public key — see `identity`) is persisted once enrolled.
///
/// Owned `root:root 0700`, tighter than the macOS agent's `root:admin 0770`, and deliberately so:
/// there, the per-user process talks to the server itself and so has to be able to read this. Here
/// it never does — every privileged action and every authenticated request belongs to the root
/// service, and the per-user process reaches them through `queue` instead. Nothing outside root
/// has any reason to read this directory, so nothing outside root can. See packaging/install.sh.
const IDENTITY_DIR: &str = "/var/lib/kintsugi-agent/identity";

/// Shared handoff directory between the root service and the per-user `--agent` process — see
/// `queue`, which explains at length why on Linux (as on Windows, and unlike macOS) *everything*
/// privileged goes through here rather than only OS updates. Owned `root:root 1733` by the
/// installer: any logged-in user may drop a request in, nobody but root may list or read the
/// directory, and the sticky bit stops one user removing another's request.
const QUEUE_DIR: &str = "/var/lib/kintsugi-agent/queue";

/// The root service's own durable action log — a guaranteed location regardless of how the process
/// was invoked. systemd captures stdout/stderr into the journal on top of this, which is where a
/// Linux admin looks first (`journalctl -u kintsugi-agent`); the file exists so the agent's logs
/// are in the same place on every platform, and survive a journal that's volatile by default.
const DAEMON_LOG_PATH: &str = "/var/lib/kintsugi-agent/daemon.log";
const HEALTH_STATE_PATH: &str = "/var/lib/kintsugi-agent/health-reported";

/// This host's assigned check-in minute-of-hour (0-59), persisted so it survives across
/// invocations — see `checkin_schedule`. Deliberately separate from `CONFIG_PATH`: that file is
/// always overwritten wholesale on every install/reinstall (see packaging/install.sh), whereas
/// this needs to survive one.
const CHECKIN_SCHEDULE_PATH: &str = "/var/lib/kintsugi-agent/checkin-schedule.json";

/// Where the systemd timer that drives this host's hourly check-in lives — `checkin_schedule`
/// rewrites this file in place (and reloads it with systemd) whenever this host's assigned
/// check-in minute changes, exactly as the macOS agent rewrites its LaunchDaemon plist.
const TIMER_UNIT_PATH: &str = "/etc/systemd/system/kintsugi-agent.timer";

/// The rest of the units packaging/install.sh installs, listed here (rather than only as shell
/// variables in that script) so `self_removal` can tear down precisely what was installed.
const SERVICE_UNIT_PATH: &str = "/etc/systemd/system/kintsugi-agent.service";
const QUEUE_SERVICE_UNIT_PATH: &str = "/etc/systemd/system/kintsugi-agent-queue.service";
const QUEUE_PATH_UNIT_PATH: &str = "/etc/systemd/system/kintsugi-agent-queue.path";
const UI_UNIT_PATH: &str = "/etc/systemd/user/kintsugi-agent-ui.service";

/// Where the root service installs itself (see packaging/install.sh) — also this agent's own
/// self-update target: `self_update::check_and_apply` replaces exactly this path.
const INSTALLED_BINARY_PATH: &str = "/usr/local/bin/kintsugi-agent";

/// systemd unit names for everything packaging/install.sh installs — kept here (rather than only
/// as shell variables in that script) so `self_update` can restart them by name once it has
/// replaced the binary they all run, and `checkin_schedule` can reload the timer.
pub const SERVICE_UNIT: &str = "kintsugi-agent.service";
pub const TIMER_UNIT: &str = "kintsugi-agent.timer";
pub const QUEUE_PATH_UNIT: &str = "kintsugi-agent-queue.path";
pub const UI_UNIT: &str = "kintsugi-agent-ui.service";

/// The resident root unit that holds the remote control socket.
///
/// A **fourth** systemd unit, and the only long-running root one. The others are a oneshot on a
/// timer, a oneshot on a path watch, and the per-user process; none of them can hold a standing
/// connection, and remote control needs one because the server has to be able to reach the host
/// within seconds rather than at the next hourly check-in.
///
/// It deliberately does **not** take `lock.rs`'s advisory flock. That lock exists to stop two
/// package-manager runs colliding on the dpkg lock, and this unit never installs anything — it
/// relays bytes. Taking the lock would mean a remote session blocked an unattended patch cycle for
/// its whole duration.
/// The Wayland capture and input backend, installed beside the agent binary.
///
/// Named in one place because three of them have to agree: `wayland_backend::helper_path` looks for
/// it, `self_update` installs it out of the archive under this name, and `packaging/install.sh`
/// writes it there. It is optional — an archive built without libpipewire carries no such entry, and
/// an X11 fleet is unaffected.
pub const WAYLAND_BACKEND_BINARY: &str = "kintsugi-agent-wayland";

pub const REMOTE_CONTROL_UNIT: &str = "kintsugi-agent-remote.service";

#[derive(Debug, Deserialize, Default)]
struct FileConfig {
    api_base_url: Option<String>,
    fallback_api_base_url: Option<String>,
    enrollment_token: Option<String>,
}

#[derive(Debug, Clone)]
pub struct Config {
    pub api_base_url: String,
    /// The address a check-in tries when `api_base_url` cannot be reached at all, written by the agent itself
    /// once the server has named a second address (see `api_address`).
    pub fallback_api_base_url: Option<String>,
    /// Whether `api_base_url` came from `PATCHING_AGENT_API_BASE_URL`, which `api_address` never overrides.
    pub api_base_url_from_env: bool,
    /// The one-time shared secret this agent presents to enroll (see `identity::enroll`). Only
    /// needed until enrollment succeeds; safe to remove from config.toml afterward, though leaving
    /// it is harmless since it's never used again once an identity exists on disk.
    pub enrollment_token: Option<String>,
}

impl Config {
    /// Resolves configuration in priority order: environment variable,
    /// then config file, then the built-in default. Each field is resolved
    /// independently, so an environment override for one doesn't suppress
    /// the file for the other.
    pub fn load() -> Self {
        Self::load_from(Path::new(CONFIG_PATH))
    }

    fn load_from(config_path: &Path) -> Self {
        let file_config = std::fs::read_to_string(config_path)
            .ok()
            .and_then(|contents| toml::from_str::<FileConfig>(&contents).ok())
            .unwrap_or_default();

        let from_env = std::env::var(ENV_OVERRIDE).ok().filter(|v| !v.trim().is_empty());
        let api_base_url_from_env = from_env.is_some();
        let api_base_url = from_env.or(file_config.api_base_url).unwrap_or_else(|| DEFAULT_API_BASE_URL.to_string());
        let fallback_api_base_url = file_config.fallback_api_base_url.filter(|v| !v.trim().is_empty());

        let enrollment_token = std::env::var(ENROLLMENT_TOKEN_ENV_OVERRIDE)
            .ok()
            .filter(|v| !v.trim().is_empty())
            // The packaged config.toml ships with an empty placeholder (`enrollment_token = ""`)
            // for whoever builds the installer to fill in — filtered here the same as the env
            // override above, so a still-blank placeholder is treated as "not configured" and
            // fails with a clear error, rather than silently POSTing an empty token to the server
            // and getting back a generic, hard-to-diagnose 400.
            .or(file_config.enrollment_token.filter(|v| !v.trim().is_empty()));

        Self { api_base_url, fallback_api_base_url, api_base_url_from_env, enrollment_token }
    }

    /// This config with `api_base_url` set to `base`: how `api_address` sends a check-in to an address it is
    /// trying, with every URL below built the usual way.
    pub fn at(&self, base: &str) -> Config {
        Config { api_base_url: base.to_string(), ..self.clone() }
    }

    pub fn enroll_url(&self) -> String {
        format!("{}/api/host/enroll", self.api_base_url.trim_end_matches('/'))
    }

    pub fn register_host_url(&self) -> String {
        format!("{}/api/host", self.api_base_url.trim_end_matches('/'))
    }

    /// Tells the server which security agents (CrowdStrike Falcon, ...) this host has and how they are — see
    /// `security_agents::run`.
    pub fn security_agents_url(&self) -> String {
        format!("{}/api/security-agents", self.api_base_url.trim_end_matches('/'))
    }

    /// One of the four routes that install a missing security agent: `next`, `claim`, `installer`, `report`. See
    /// `install_security_agent` and Kintsugi.WebApi's security agent install controller.
    pub fn security_agent_install_url(&self, verb: &str) -> String {
        format!("{}/api/security-agent-install/{verb}", self.api_base_url.trim_end_matches('/'))
    }

    /// Which Chrome and Edge builds have an open known-exploited vulnerability on this host — see
    /// `browser_updates` for the contract.
    pub fn browser_updates_url(&self) -> String {
        format!("{}/api/browser-updates", self.api_base_url.trim_end_matches('/'))
    }

    /// The server's own read-only provider definitions, fetched with the agent certificate — see
    /// `security_agents::parse_definitions`.
    pub fn security_agent_providers_url(&self) -> String {
        format!("{}/api/security-agent-providers", self.api_base_url.trim_end_matches('/'))
    }

    /// The remote control socket's address.
    ///
    /// One path for both sockets — the standing control one (no `session_id`) and a session's media
    /// one (with) — because nginx gates this route with an exact match on a single path segment and
    /// tells the two apart by query string. See nginx/default.conf and RemoteControlController.
    ///
    /// The scheme is rewritten because `api_base_url` is an HTTP address and tungstenite will not
    /// accept one: it requires `ws`/`wss` and refuses the request outright rather than assuming.
    pub fn remote_control_url(&self, serial_number: &str, session_id: Option<&str>) -> String {
        let base = self.api_base_url.trim_end_matches('/');
        let base = match base.split_once("://") {
            Some(("https", rest)) => format!("wss://{rest}"),
            Some(("http", rest)) => format!("ws://{rest}"),
            // Already a socket scheme, or something unrecognised — passed through so a
            // misconfiguration fails at connect time with the address in the message.
            _ => base.to_string(),
        };

        match session_id {
            Some(session_id) => format!("{base}/api/remote-control?serialNumber={serial_number}&sessionId={session_id}"),
            None => format!("{base}/api/remote-control?serialNumber={serial_number}"),
        }
    }

    pub fn register_applications_url(&self) -> String {
        format!("{}/api/applications", self.api_base_url.trim_end_matches('/'))
    }

    /// This host's Wi-Fi networks — see `wifi::run` and Kintsugi.WebApi/Controllers/WifiNetworksController.cs.
    pub fn wifi_networks_url(&self) -> String {
        format!("{}/api/wifi-networks", self.api_base_url.trim_end_matches('/'))
    }

    /// What the agent did with each Wi-Fi network it was served — see `wifi::report`.
    pub fn wifi_results_url(&self) -> String {
        format!("{}/api/wifi-results", self.api_base_url.trim_end_matches('/'))
    }

    /// Base URL only — the caller adds `?serialNumber=` via the HTTP client's own query-building
    /// (`RequestBuilder::query`) rather than manual string formatting, so the serial number gets
    /// properly percent-encoded.
    pub fn upgrade_paths_url(&self) -> String {
        format!("{}/api/upgrade-paths", self.api_base_url.trim_end_matches('/'))
    }

    /// The fleet-wide patching schedule (how often, delay length, max delays) — see
    /// Kintsugi.WebApi/Controllers/PatchingPolicyController.cs.
    pub fn patching_policy_url(&self) -> String {
        format!("{}/api/patching-policy", self.api_base_url.trim_end_matches('/'))
    }

    /// The "patch this application now" instructions an administrator has raised against this host
    /// — see `forced_patch_run::collect` and
    /// Kintsugi.WebApi/Controllers/ForcedPatchRunsController.cs. Base URL only, for the same reason
    /// `upgrade_paths_url` is: the caller adds `?serialNumber=` through the client's own
    /// query-building so it is percent-encoded. Root-side only, like the policy fetch above it.
    pub fn forced_patch_runs_url(&self) -> String {
        format!("{}/api/forced-patch-runs", self.api_base_url.trim_end_matches('/'))
    }

    /// The latest published kintsugi-agent build for one platform — see
    /// Kintsugi.WebApi/Controllers/AgentPackagesController.cs and `self_update`.
    pub fn agent_package_latest_url(&self, platform: &str) -> String {
        format!("{}/api/agent-packages/{platform}/latest", self.api_base_url.trim_end_matches('/'))
    }

    /// Downloads the latest published package file for one platform — see `self_update`.
    pub fn agent_package_download_url(&self, platform: &str) -> String {
        format!("{}/api/agent-packages/{platform}/download", self.api_base_url.trim_end_matches('/'))
    }

    /// Tells the server an application was just successfully patched — see
    /// `upgrade::report_patch_result` and Kintsugi.WebApi/Controllers/ApplicationsController.cs.
    pub fn patch_result_url(&self) -> String {
        format!("{}/api/patch-results", self.api_base_url.trim_end_matches('/'))
    }

    /// Tells the server an upgrade script ran on this host and failed — see
    /// `upgrade::report_patch_failure` and Kintsugi.WebApi/Controllers/ApplicationsController.cs.
    /// The counterpart to `patch_result_url`, and the same in all three agents.
    pub fn patch_failure_url(&self) -> String {
        format!("{}/api/patch-failures", self.api_base_url.trim_end_matches('/'))
    }

    /// Tells the server a pending OS update was just successfully installed — see
    /// `os_update::report_patched` and Kintsugi.WebApi/Controllers/HostsController.cs.
    pub fn os_patch_result_url(&self) -> String {
        format!("{}/api/os-patch-results", self.api_base_url.trim_end_matches('/'))
    }

    /// The signed apt repair list (IP-1340) — see `apt_repair` and Kintsugi.WebApi/Controllers/AptRepairListController.cs.
    pub fn apt_repair_list_url(&self) -> String {
        format!("{}/api/apt-repair-list", self.api_base_url.trim_end_matches('/'))
    }

    /// Tells the server what this host's own log says about it shutting down by itself and about hardware
    /// errors — see `health::report_new_events` and Kintsugi.WebApi/Controllers/HostHealthController.cs.
    pub fn health_events_url(&self) -> String {
        format!("{}/api/host-health-events", self.api_base_url.trim_end_matches('/'))
    }

    /// The three routes of on-demand log collection — see `log_collection`. Agent-gated by mTLS like
    /// `health_events_url`; the caller adds `?serialNumber=` (and `collectionId=`) through the client.
    pub fn log_collection_requests_url(&self) -> String {
        format!("{}/api/log-collection-requests", self.api_base_url.trim_end_matches('/'))
    }

    pub fn log_collection_results_url(&self) -> String {
        format!("{}/api/log-collection-results", self.api_base_url.trim_end_matches('/'))
    }

    pub fn log_collection_failures_url(&self) -> String {
        format!("{}/api/log-collection-failures", self.api_base_url.trim_end_matches('/'))
    }

    /// Tells the server this host finished uninstalling itself completely, after a check-in
    /// response marked it for removal — see `self_removal::run` and
    /// Kintsugi.WebApi/Controllers/HostsController.cs.
    pub fn host_removed_url(&self) -> String {
        format!("{}/api/host-removed", self.api_base_url.trim_end_matches('/'))
    }
}

pub fn default_config_path() -> PathBuf {
    PathBuf::from(CONFIG_PATH)
}

/// The root service / per-user agent handoff directory — see `queue`. A plain constant rather than
/// something `Config` resolves, since (unlike `api_base_url`) it isn't meant to be
/// end-user-configurable.
pub fn queue_dir() -> PathBuf {
    PathBuf::from(QUEUE_DIR)
}

pub fn identity_dir() -> PathBuf {
    PathBuf::from(IDENTITY_DIR)
}

/// Where the time of the last health report is kept, so the next one reads only what is new.
pub fn health_state_path() -> PathBuf {
    PathBuf::from(HEALTH_STATE_PATH)
}

pub fn daemon_log_path() -> PathBuf {
    PathBuf::from(DAEMON_LOG_PATH)
}

pub fn checkin_schedule_path() -> PathBuf {
    PathBuf::from(CHECKIN_SCHEDULE_PATH)
}

pub fn timer_unit_path() -> PathBuf {
    PathBuf::from(TIMER_UNIT_PATH)
}

pub fn service_unit_path() -> PathBuf {
    PathBuf::from(SERVICE_UNIT_PATH)
}

pub fn queue_service_unit_path() -> PathBuf {
    PathBuf::from(QUEUE_SERVICE_UNIT_PATH)
}

pub fn queue_path_unit_path() -> PathBuf {
    PathBuf::from(QUEUE_PATH_UNIT_PATH)
}

pub fn remote_control_unit_path() -> PathBuf {
    PathBuf::from("/etc/systemd/system").join(REMOTE_CONTROL_UNIT)
}

/// The local channel between the root service and the per-user process — see `remote_ipc`.
///
/// Inside the state directory, which is `0711`: traverse-only, so an unprivileged process can reach
/// this known path and still cannot list what else is in there (the identity, notably).
pub fn remote_control_socket_path() -> PathBuf {
    state_dir().join("remote-control.sock")
}

pub fn ui_unit_path() -> PathBuf {
    PathBuf::from(UI_UNIT_PATH)
}

pub fn installed_binary_path() -> PathBuf {
    PathBuf::from(INSTALLED_BINARY_PATH)
}

/// Everything under `/etc` this agent owns — just config.toml today, but removed as a directory
/// (see `self_removal`) so a future addition alongside it doesn't need remembering there.
pub fn config_dir() -> PathBuf {
    PathBuf::from(CONFIG_DIR)
}

/// The parent of every mutable path this agent writes as root: the identity, the queue, the daemon
/// log, and the check-in schedule. A full removal (`self_removal`) deletes this one directory
/// rather than each file individually.
pub fn state_dir() -> PathBuf {
    PathBuf::from(STATE_DIR)
}

/// When the last OS update run succeeded and when the catch-up last tried (IP-1339), for `os_catch_up`.
/// Written by the root service only.
pub fn os_update_state_path() -> PathBuf {
    state_dir().join("os-update.json")
}

/// The signed apt repair list as the server sent it (IP-1340), re-verified at every use. Root only.
pub fn apt_repair_list_path() -> PathBuf {
    state_dir().join("apt-repair-list.json")
}

/// The apt repairs waiting to be reported as host events (IP-1340), and the problems already reported. Root only.
pub fn apt_repair_events_path() -> PathBuf {
    state_dir().join("apt-repair-events.json")
}

/// The restart a desktop has scheduled for itself (IP-1340), read by the per-user agent for its notices. `0644`, written
/// by the root service only: see `restart_schedule`.
pub fn restart_schedule_path() -> PathBuf {
    state_dir().join("restart-schedule.json")
}

/// The restarts the root service ordered in the last day, for the loop guard. Root only.
pub fn restart_history_path() -> PathBuf {
    state_dir().join("restart-history.json")
}

/// When this server last finished a server patch run (IP-1131), RFC 3339 UTC, sent as `serverRunFinishedUtc` in every
/// registration after it — see `server_patch`. Written by the root service only, and only on a server.
pub fn server_run_finished_path() -> PathBuf {
    state_dir().join("server-run-finished")
}

/// When a server patch run last ordered a restart that is still guarded (IP-1131), in epoch seconds: no second restart
/// is ordered for the same need — see `server_patch::restart_decision`. Removed once the OS stops asking for a restart.
pub fn server_run_restart_ordered_path() -> PathBuf {
    state_dir().join("server-run-restart-ordered")
}

/// Where the root service writes the fleet-wide patching policy it fetched, for the per-user
/// `--agent` process to read. Machine-wide and world-readable rather than per-user, because that
/// process has no identity of its own to fetch it with (see `IDENTITY_DIR`) — and the policy is a
/// schedule, not a secret. This is the Windows agent's arrangement exactly (see its
/// `config::policy_cache_path`); the macOS per-user process is the odd one out, fetching this
/// itself because it holds credentials the other two deliberately withhold.
///
/// `/api/patching-policy` is inside nginx's client-certificate regex (see `nginx/default.conf`),
/// so there is no such thing as fetching it without an identity: 0.5.0 tried, and every Linux host
/// with a graphical session 403'd on it once a minute forever while the root service, having
/// deferred to that process, patched nothing.
pub fn policy_cache_path() -> PathBuf {
    state_dir().join("policy.json")
}

/// Its presence lets this agent install a missing security agent when the server has a job for this host (see
/// `security_install`). Off by default; root creates it per host. The state directory is root-owned.
pub fn security_install_flag_path() -> PathBuf {
    state_dir().join("security-agent-install-enabled")
}

/// Where a downloaded security agent installer is kept while it is checked and run: root only (`0700`).
pub fn security_install_dir() -> PathBuf {
    state_dir().join("security-install")
}

/// What the check-in's silent pass has already tried — see `running_apps::SilentAttempts`.
pub fn silent_attempts_path() -> PathBuf {
    state_dir().join("silent-attempts.json")
}

/// The self-service offers the root service writes for the menu's "Install software" list — see
/// `self_service`. Beside `policy.json`, and `0644` for the same reason: the per-user process reads
/// it and the directory is traverse-only.
pub fn self_service_path() -> PathBuf {
    state_dir().join("self-service.json")
}

/// What `browser_updates` keeps between passes: the server's plan, when a browser relaunch first became pending,
/// snoozes, and when each browser update was last run. Written by the root service only, which is the only reader.
pub fn browser_updates_state_path() -> PathBuf {
    state_dir().join("browser-updates.json")
}

/// The Wi-Fi networks this agent wrote or adopted (`wifi::WifiState`), the only connections it may ever remove. Written by
/// the root service only, mode `0600`.
pub fn wifi_state_path() -> PathBuf {
    state_dir().join("wifi.json")
}

/// Its presence switches the browser relaunch notice on for this host (`browser_probe::prompts_enabled`). Not written by
/// the agent, and only root can create it in the state directory. Updating the browser does not depend on it. The
/// per-user agent checks it by name, which the traverse-only state directory allows.
pub fn browser_relaunch_flag_path() -> PathBuf {
    state_dir().join("browser-relaunch-enabled")
}

/// Re-asserts the two directory modes `packaging/install.sh` sets, and the config file's, on every
/// root check-in.
///
/// Not belt-and-braces: `self_update` replaces the binary in place and never re-runs the
/// installer, so a packaging mistake in these modes is otherwise permanent on every host already
/// in the field — there is no upgrade path that would repair it. Doing it here means the fix
/// arrives with the next check-in instead of with a manual reinstall of the whole fleet. The config
/// file is the case in point: it was installed `0644` for a year of releases, and this is how the
/// hosts that installed one of them get `CONFIG_FILE_MODE`.
///
/// Deliberately narrow: only the two directories whose modes the privilege handoff depends on and
/// the one file that holds a credential, only when they differ from what is expected, and never
/// `IDENTITY_DIR` — that one is `0700` on purpose and nothing here should be able to loosen it.
pub fn repair_directory_modes() {
    for (path, mode) in [(state_dir(), STATE_DIR_MODE), (queue_dir(), QUEUE_DIR_MODE), (default_config_path(), CONFIG_FILE_MODE)] {
        repair_mode(&path, mode);
    }
}

/// The testable half of [`repair_directory_modes`] — the paths it works on are absolute and
/// system-owned, so this takes one directory and the mode it is supposed to have. A directory that
/// isn't there is left alone: the installer creates both, and creating one here (as the wrong user,
/// with the wrong owner) would be worse than reporting nothing.
fn repair_mode(path: &Path, mode: u32) {
    let Ok(metadata) = fs::metadata(path) else {
        return;
    };

    let current = metadata.permissions().mode() & 0o7777;
    if current == mode {
        return;
    }

    match fs::set_permissions(path, fs::Permissions::from_mode(mode)) {
        Ok(()) => crate::logging::info(&format!("corrected the mode on {} from {current:04o} to {mode:04o}", path.display())),
        Err(err) => crate::logging::warn(&format!("could not correct the mode on {} (currently {current:04o}): {err}", path.display())),
    }
}

/// Where the `--agent` (per-user) process keeps its own state: the cached patching policy and
/// scheduling state (next due time, delays used). Lives under the invoking user's home directory
/// since, unlike the root service's state, this process never runs as root.
///
/// `$XDG_STATE_HOME` (falling back to `~/.local/state`) rather than `~/.config`, per the XDG base
/// directory spec's own definition: this is state the program itself writes and would regenerate
/// if lost, not user configuration.
///
/// Doesn't rely on `$HOME` alone, for the same reason the macOS agent doesn't: a user service can
/// be started from a context that isn't a full login session, and `$HOME` has been observed
/// missing there. Falling back to the current effective user's actual passwd entry sidesteps
/// environment variables altogether.
pub fn user_state_dir() -> Result<PathBuf> {
    if let Some(xdg_state_home) = std::env::var("XDG_STATE_HOME").ok().filter(|v| v.starts_with('/')) {
        return Ok(PathBuf::from(xdg_state_home).join("kintsugi-agent"));
    }

    let home = std::env::var("HOME")
        .ok()
        .filter(|v| !v.trim().is_empty())
        .map(PathBuf::from)
        .or_else(home_dir_from_passwd)
        .context("could not determine the current user's home directory (checked $XDG_STATE_HOME, $HOME and the passwd database)")?;

    Ok(home.join(".local/state/kintsugi-agent"))
}

fn home_dir_from_passwd() -> Option<PathBuf> {
    // SAFETY: getuid() cannot fail; getpwuid() returns either a valid pointer into a
    // thread-local static buffer (which we only read from, immediately, before any other libc
    // call in this thread could invalidate it) or null.
    unsafe {
        let passwd = libc::getpwuid(libc::getuid());
        if passwd.is_null() {
            return None;
        }
        let home_dir = CStr::from_ptr((*passwd).pw_dir).to_str().ok()?;
        if home_dir.is_empty() {
            return None;
        }
        Some(PathBuf::from(home_dir))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn scratch_dir(name: &str, mode: u32) -> PathBuf {
        let path = std::env::temp_dir().join(format!("kintsugi-config-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&path);
        fs::create_dir_all(&path).unwrap();
        fs::set_permissions(&path, fs::Permissions::from_mode(mode)).unwrap();
        path
    }

    fn mode_of(path: &Path) -> u32 {
        fs::metadata(path).unwrap().permissions().mode() & 0o7777
    }

    /// The 0.5.0 packaging bug, in the one form that can be tested without root: a state directory
    /// left at 0700 has no execute bit for others, so nothing can traverse into the queue below it
    /// whatever mode that queue carries. Widening it is what makes the drop-box reachable again,
    /// and it has to happen here because `self_update` never re-runs the installer.
    #[test]
    fn repair_mode_widens_a_state_directory_left_at_0700_by_an_older_installer() {
        let path = scratch_dir("repair-0700", 0o700);

        repair_mode(&path, STATE_DIR_MODE);

        assert_eq!(mode_of(&path), 0o711);
        let _ = fs::remove_dir_all(&path);
    }

    /// Including the sticky bit — a queue repaired to a plain 0733 would let one user delete
    /// another's pending request.
    #[test]
    fn repair_mode_restores_the_queues_sticky_bit() {
        let path = scratch_dir("repair-sticky", 0o733);

        repair_mode(&path, QUEUE_DIR_MODE);

        assert_eq!(mode_of(&path), 0o1733);
        let _ = fs::remove_dir_all(&path);
    }

    /// The repair pass runs on every check-in, so the overwhelmingly common case is a directory
    /// that is already right — it must be a no-op there rather than something that logs a
    /// correction once an hour forever.
    #[test]
    fn repair_mode_leaves_a_correct_directory_untouched() {
        let path = scratch_dir("repair-correct", 0o711);

        repair_mode(&path, STATE_DIR_MODE);

        assert_eq!(mode_of(&path), 0o711);
        let _ = fs::remove_dir_all(&path);
    }

    /// Nothing here may create a system directory: it would land with this process's ownership
    /// rather than the installer's, which for the queue is precisely the situation the drop-box
    /// design exists to avoid.
    #[test]
    fn repair_mode_does_not_create_a_directory_that_is_not_there() {
        let missing = std::env::temp_dir().join(format!("kintsugi-config-repair-missing-{}", std::process::id()));
        let _ = fs::remove_dir_all(&missing);

        repair_mode(&missing, STATE_DIR_MODE);

        assert!(!missing.exists());
    }

    #[test]
    fn load_from_falls_back_to_the_built_in_default_when_no_file_exists() {
        let config = Config::load_from(Path::new("/nonexistent/kintsugi-agent/config.toml"));

        assert_eq!(config.api_base_url, DEFAULT_API_BASE_URL);
        assert_eq!(config.enrollment_token, None);
    }

    #[test]
    fn load_from_reads_both_fields_out_of_the_file() {
        let path = std::env::temp_dir().join(format!("kintsugi-config-test-{}.toml", std::process::id()));
        std::fs::write(&path, "api_base_url = \"https://example.test:9443\"\nenrollment_token = \"abc123\"\n").unwrap();

        let config = Config::load_from(&path);

        assert_eq!(config.api_base_url, "https://example.test:9443");
        assert_eq!(config.enrollment_token.as_deref(), Some("abc123"));

        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn load_from_treats_the_blank_packaged_placeholder_as_no_token() {
        let path = std::env::temp_dir().join(format!("kintsugi-config-blank-test-{}.toml", std::process::id()));
        std::fs::write(&path, "enrollment_token = \"\"\n").unwrap();

        assert_eq!(Config::load_from(&path).enrollment_token, None);

        let _ = std::fs::remove_file(&path);
    }

    #[test]
    fn urls_never_double_up_a_slash_when_the_base_url_has_a_trailing_one() {
        let config = Config { api_base_url: "https://example.test:8443/".to_string(), fallback_api_base_url: None, api_base_url_from_env: false, enrollment_token: None };

        assert_eq!(config.register_host_url(), "https://example.test:8443/api/host");
        assert_eq!(config.browser_updates_url(), "https://example.test:8443/api/browser-updates");
        assert_eq!(config.agent_package_latest_url("linux"), "https://example.test:8443/api/agent-packages/linux/latest");
    }
}
