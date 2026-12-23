use std::path::{Path, PathBuf};

use anyhow::{Context, Result};
use serde::Deserialize;

/// Default backend base URL, used when no config file or environment override is present. Kept in
/// step with the macOS agent's own `DEFAULT_API_BASE_URL`.
const DEFAULT_API_BASE_URL: &str = "https://kintsugi.example.com:8443";

const ENV_OVERRIDE: &str = "PATCHING_AGENT_API_BASE_URL";
const ENROLLMENT_TOKEN_ENV_OVERRIDE: &str = "PATCHING_AGENT_ENROLLMENT_TOKEN";

/// Everything machine-wide this agent owns lives under one directory, the way the macOS agent uses
/// `/Library/Application Support/kintsugi-agent` — so `self_removal` can delete one tree rather
/// than hunting individual files. `%ProgramData%` rather than a hardcoded `C:\ProgramData` because
/// the system drive is not guaranteed to be C:.
fn program_data_root() -> PathBuf {
    let program_data = std::env::var("ProgramData")
        .ok()
        .filter(|v| !v.trim().is_empty())
        .unwrap_or_else(|| r"C:\ProgramData".to_string());
    PathBuf::from(program_data).join(r"Kintsugi\kintsugi-agent")
}

/// Where this agent installs itself — also its own self-update target: `self_update::check_and_apply`
/// replaces exactly this path. `%ProgramFiles%` for the same reason as above.
fn program_files_root() -> PathBuf {
    let program_files = std::env::var("ProgramFiles")
        .ok()
        .filter(|v| !v.trim().is_empty())
        .unwrap_or_else(|| r"C:\Program Files".to_string());
    PathBuf::from(program_files).join("Kintsugi")
}

/// The Windows service name the SYSTEM half of this agent is registered under (see
/// packaging/install.ps1) — the counterpart to the macOS agent's `DAEMON_LAUNCHD_LABEL`. Kept here
/// rather than only in the installer script so `self_update` and `self_removal` can address the
/// service by name once they've replaced or removed the binary behind it.
pub const SERVICE_NAME: &str = "KintsugiAgent";

/// The scheduled task that starts the per-user tray process in every interactive logon session —
/// the counterpart to the macOS agent's `UI_LAUNCHD_LABEL` LaunchAgent. A logon-triggered task with
/// a group principal is Windows' nearest equivalent to `/Library/LaunchAgents`: one machine-wide
/// definition that launches once per user, in that user's own session and at that user's own
/// privilege level.
pub const UI_TASK_NAME: &str = r"\Kintsugi\Kintsugi Agent UI";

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
    /// Resolves configuration in priority order: environment variable, then config file, then the
    /// built-in default. Each field is resolved independently, so an environment override for one
    /// doesn't suppress the file for the other.
    pub fn load() -> Self {
        Self::load_from(&default_config_path())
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
            // misconfiguration fails at connect time with the address in the message, rather than
            // being silently rewritten into a different one.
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
    /// query-building so it is percent-encoded.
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

    /// The Windows repair media on offer (`repair_install`; WindowsRepairMediaController.cs). Needs this host's
    /// certificate, which nginx checks on that location.
    pub fn repair_media_url(&self) -> String {
        format!("{}/api/agent-packages/windows-media", self.api_base_url.trim_end_matches('/'))
    }

    /// One repair ISO. `file_name` must already have passed `repair_install::is_media_file_name`.
    pub fn repair_media_file_url(&self, file_name: &str) -> String {
        format!("{}/files/{file_name}", self.repair_media_url())
    }

    /// The makers' BIOS packages on offer (`maker_bios`; MakerBiosController.cs). Needs this host's certificate, which
    /// nginx checks on that location.
    pub fn maker_bios_url(&self) -> String {
        format!("{}/api/agent-packages/maker-bios", self.api_base_url.trim_end_matches('/'))
    }

    /// This PC's printers — see `printers::run` and Kintsugi.WebApi/Controllers/PrintersController.cs.
    pub fn printers_url(&self) -> String {
        format!("{}/api/printers", self.api_base_url.trim_end_matches('/'))
    }

    /// This PC's Wi-Fi networks — see `wifi::run` and Kintsugi.WebApi/Controllers/WifiNetworksController.cs.
    pub fn wifi_networks_url(&self) -> String {
        format!("{}/api/wifi-networks", self.api_base_url.trim_end_matches('/'))
    }

    /// What the agent did with each Wi-Fi network it was served — see `wifi::report`.
    pub fn wifi_results_url(&self) -> String {
        format!("{}/api/wifi-results", self.api_base_url.trim_end_matches('/'))
    }

    /// Where this PC posts its location readings — see `location::post` and
    /// Kintsugi.WebApi/Controllers/HostLocationController.cs.
    pub fn host_location_url(&self) -> String {
        format!("{}/api/host-location", self.api_base_url.trim_end_matches('/'))
    }

    /// What the agent did with each printer it was served — see `printers::report`.
    pub fn printer_results_url(&self) -> String {
        format!("{}/api/printer-results", self.api_base_url.trim_end_matches('/'))
    }

    /// One printer driver package, by its SHA-256, which must already have passed `printers::is_sha256`.
    pub fn printer_driver_url(&self, sha256: &str) -> String {
        format!("{}/api/agent-packages/printer-drivers/{sha256}", self.api_base_url.trim_end_matches('/'))
    }

    /// One BIOS package. `file_name` must already have passed `maker_bios::is_package_file_name`.
    pub fn maker_bios_file_url(&self, file_name: &str) -> String {
        format!("{}/files/{file_name}", self.maker_bios_url())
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

    /// Tells the server a pending Windows update was just successfully installed — see
    /// `os_update::report_patched` and Kintsugi.WebApi/Controllers/HostsController.cs.
    pub fn os_patch_result_url(&self) -> String {
        format!("{}/api/os-patch-results", self.api_base_url.trim_end_matches('/'))
    }

    /// Tells the server what this PC's own event log says about it shutting down by itself and about
    /// hardware errors — see `health::report_new_events` and
    /// Kintsugi.WebApi/Controllers/HostHealthController.cs.
    pub fn health_events_url(&self) -> String {
        format!("{}/api/host-health-events", self.api_base_url.trim_end_matches('/'))
    }

    /// Tells the server where each pending Windows update stands in the download ahead of the install — see
    /// `update_download::run` and Kintsugi.WebApi/Controllers/HostUpdateDownloadsController.cs.
    pub fn update_downloads_url(&self) -> String {
        format!("{}/api/update-downloads", self.api_base_url.trim_end_matches('/'))
    }

    /// Sends Windows' own update history — see `update_history::run` and
    /// Kintsugi.WebApi/Controllers/HostUpdateHistoryController.cs.
    pub fn update_history_url(&self) -> String {
        format!("{}/api/update-history", self.api_base_url.trim_end_matches('/'))
    }

    /// Escrows the system volume's BitLocker recovery passwords — see `bitlocker_keys::escrow` and
    /// Kintsugi.WebApi/Controllers/BitLockerKeysController.cs.
    pub fn bitlocker_keys_url(&self) -> String {
        format!("{}/api/bitlocker-keys", self.api_base_url.trim_end_matches('/'))
    }

    /// Tells the server which security agents (CrowdStrike Falcon, ...) this PC has and how they are — see
    /// `security_agents::run` and Kintsugi.WebApi/Controllers/HostSecurityAgentsController.cs.
    pub fn security_agents_url(&self) -> String {
        format!("{}/api/security-agents", self.api_base_url.trim_end_matches('/'))
    }

    /// One of the four routes that install a missing security agent: `next`, `claim`, `installer`, `report`. See
    /// `install_security_agent` and Kintsugi.WebApi's security agent install controller.
    pub fn security_agent_install_url(&self, verb: &str) -> String {
        format!("{}/api/security-agent-install/{verb}", self.api_base_url.trim_end_matches('/'))
    }

    /// Asks the server which Chrome or Edge versions fix an open known-exploited vulnerability on this host — see
    /// `browser_updates` for the contract.
    pub fn browser_updates_url(&self) -> String {
        format!("{}/api/browser-updates", self.api_base_url.trim_end_matches('/'))
    }

    /// The providers the server defines beyond the built-in ones: read-only checks only. See
    /// `security_agents::parse_definitions` and Kintsugi.WebApi/Controllers/SecurityAgentProvidersController.cs.
    pub fn security_agent_providers_url(&self) -> String {
        format!("{}/api/security-agent-providers", self.api_base_url.trim_end_matches('/'))
    }

    /// Windows KB numbers to patch first. See `priority_updates`.
    pub fn priority_updates_url(&self) -> String {
        format!("{}/api/priority-updates", self.api_base_url.trim_end_matches('/'))
    }

    /// A finished restart cycle, told to the server — see `restart_watch::report_to_server` and
    /// Kintsugi.WebApi/Controllers/RestartReportsController.cs.
    pub fn restart_reports_url(&self) -> String {
        format!("{}/api/restart-reports", self.api_base_url.trim_end_matches('/'))
    }

    /// An administrator's request for this PC's event log, claimed by the GET — see
    /// `log_collection::collect_and_upload_if_requested`.
    pub fn log_collection_requests_url(&self) -> String {
        format!("{}/api/log-collection-requests", self.api_base_url.trim_end_matches('/'))
    }

    /// Where the gzipped event log is uploaded — see `log_collection`.
    pub fn log_collection_results_url(&self) -> String {
        format!("{}/api/log-collection-results", self.api_base_url.trim_end_matches('/'))
    }

    /// Where a log that could not be read is reported — see `log_collection`.
    pub fn log_collection_failures_url(&self) -> String {
        format!("{}/api/log-collection-failures", self.api_base_url.trim_end_matches('/'))
    }

    /// The signed device baselines assigned to this host — see `baseline::check_and_report` and
    /// Kintsugi.WebApi/Controllers/BaselineController.cs. Base URL only: the caller adds
    /// `?serialNumber=` through the client's own query-building, as for `upgrade_paths_url`.
    pub fn baseline_url(&self) -> String {
        format!("{}/api/baseline", self.api_base_url.trim_end_matches('/'))
    }

    /// Asks the server who this PC's signed-in sessions are, and gets their managed signature copies —
    /// see `outlook_signature::check_people`.
    pub fn baseline_people_url(&self) -> String {
        format!("{}/api/baseline-people", self.api_base_url.trim_end_matches('/'))
    }

    /// Tells the server what this PC's baseline items read as — see `baseline::check_and_report`.
    pub fn baseline_results_url(&self) -> String {
        format!("{}/api/baseline-results", self.api_base_url.trim_end_matches('/'))
    }

    /// Tells the server this host finished uninstalling itself completely, after a check-in
    /// response marked it for removal — see `self_removal::run` and
    /// Kintsugi.WebApi/Controllers/HostsController.cs.
    pub fn host_removed_url(&self) -> String {
        format!("{}/api/host-removed", self.api_base_url.trim_end_matches('/'))
    }
}

/// The parent of every machine-wide path this agent owns (config, identity, queue, service log,
/// check-in schedule, the shared policy cache) — a full removal (`self_removal`) deletes this one
/// directory rather than each file individually. `Users` may read in it but create nothing outside
/// `queue_dir`, so the service can believe the files it reads here: see
/// `identity::restrict_state_directory_permissions`.
pub fn config_dir() -> PathBuf {
    program_data_root()
}

pub fn default_config_path() -> PathBuf {
    program_data_root().join("config.toml")
}

/// Where this agent's mutual-TLS identity (certificate, private key, pinned CA and
/// artifact-signing public key — see `identity`) is persisted once enrolled.
///
/// Unlike the macOS agent — where the per-user process reads this same identity and the directory
/// therefore has to be group-readable — nothing but the SYSTEM service ever opens this on Windows.
/// The tray process gets what it needs through the queue instead (see `queue`), so this directory
/// is locked to SYSTEM and Administrators and the client private key is never readable by whoever
/// happens to be logged in. See `identity::restrict_identity_permissions`.
pub fn identity_dir() -> PathBuf {
    program_data_root().join("identity")
}

/// Shared handoff directory between the SYSTEM service and the per-user tray process, for
/// everything the tray process is deliberately not privileged enough to do itself: installing
/// Windows updates, running an application's upgrade script, and even asking what's pending (which
/// needs the mutual-TLS identity above). Writable by `BUILTIN\Users` so a logged-in user can drop a
/// request, and acted on only by the service — see `queue` and packaging/install.ps1.
pub fn queue_dir() -> PathBuf {
    program_data_root().join("queue")
}

/// The service's own durable action log — a guaranteed location regardless of how the process was
/// invoked. See `logging`.
pub fn service_log_path() -> PathBuf {
    program_data_root().join("service.log")
}

/// This host's assigned check-in minute-of-hour (0-59), persisted so it survives across service
/// restarts — see `checkin_schedule`. Deliberately separate from the config file: that is always
/// overwritten wholesale on every install/reinstall (see packaging/install.ps1), whereas this needs
/// to survive one.
pub fn checkin_schedule_path() -> PathBuf {
    program_data_root().join("checkin-schedule.json")
}

/// Where the service writes the fleet-wide patching policy it fetched, for the tray process to
/// read. Machine-wide and world-readable rather than per-user, because the tray process has no
/// identity of its own to fetch it with (see `identity_dir`) — and the policy is a schedule, not a
/// secret. The macOS agent's per-user process fetches this itself; here the service is the only
/// thing that talks to the server at all.
pub fn policy_cache_path() -> PathBuf {
    program_data_root().join("policy.json")
}

/// Where the service writes the self-service offers for the tray's "Install Software" submenu —
/// see `self_service`. Beside `policy.json` and readable by the tray for the same reason; names and
/// versions only, never a secret.
pub fn self_service_path() -> PathBuf {
    program_data_root().join("self-service.json")
}

/// Where the service caches the device baselines it last fetched, as `policy_cache_path` does the
/// policy. Every baseline in it is verified again before use, and it holds no secret values.
pub fn baseline_cache_path() -> PathBuf {
    program_data_root().join("baseline.json")
}

/// The hardware inventory the server last accepted, and when (`hardware_inventory::Sent`), so an unchanged one is sent
/// once a day rather than on every check-in. Holds only what the check-in already sent.
pub fn hardware_inventory_state_path() -> PathBuf {
    program_data_root().join("hardware-inventory.json")
}

/// The hardware inventory's PowerShell pass, written for one run and deleted after it (`hardware_inventory::collect`):
/// it runs with `-File`, never inline, because CrowdStrike Falcon blocks SYSTEM PowerShell carrying those recon commands
/// on its command line (IP-1134, 11 Dec 2026). The sibling of [`printers_script_path`], for the same reason of shape.
pub fn hardware_inventory_script_path() -> PathBuf {
    program_data_root().join("hardware-inventory.ps1")
}

/// The optional IIS feature reading has its own short deadline and script. It must
/// never interfere with the registry-only Windows Update report.
pub fn iis_feature_script_path() -> PathBuf {
    program_data_root().join("iis-feature.ps1")
}

/// The unstable-device investigation's hardware check pass, written for one run and deleted after it
/// (`hardware_check::read`, through `os_update::run_powershell_file_within`), for the reason
/// [`hardware_inventory_script_path`] gives. A name of its own, so the two passes never share a file.
pub fn hardware_check_script_path() -> PathBuf {
    program_data_root().join("hardware-check.ps1")
}

/// BitLocker's state on the system drive (`disk_encryption::state`, every check-in), written for one run and deleted after
/// it through `os_update::run_powershell_file_within`, for the reason [`hardware_inventory_script_path`] gives
/// (`Win32_EncryptableVolume` is a WMI read; IP-1166). A name of its own, so no two passes share a file.
pub fn disk_encryption_script_path() -> PathBuf {
    program_data_root().join("disk-encryption.ps1")
}

/// The BitLocker recovery-password read (`bitlocker_keys::read`, every check-in that reports `on` or `suspended`),
/// written for one run and deleted after it through `os_update::run_powershell_file_within`, for the reason
/// [`hardware_inventory_script_path`] gives (`Win32_EncryptableVolume` and `GetKeyProtectorNumericalPassword` are WMI
/// calls Falcon blocks inline; IP-1186). The file holds the script only: the passwords are in its output, never in it.
/// A name of its own, so no two passes share a file.
pub fn bitlocker_keys_script_path() -> PathBuf {
    program_data_root().join("bitlocker-keys.ps1")
}

/// Every BitLocker read and action of the `bitlocker` baseline item (`bitlocker::system::run`: the volume read, the TPM
/// read, add a password, add the TPM protector, encrypt, resume, delete a protector), written for one run and deleted
/// after it through `os_update::run_powershell_file_within`, as [`bitlocker_keys_script_path`] (IP-1186). One path is
/// enough for all of them: a check-in makes these calls one after another, never two at once.
pub fn bitlocker_script_path() -> PathBuf {
    program_data_root().join("bitlocker.ps1")
}

/// The BitLocker suspend after a failed TPM reseal (`repair_install::suspend_bitlocker`), written for one run and deleted
/// after it through `os_update::run_powershell_file_within`, because Falcon blocks BitLocker cmdlets given inline. Its own
/// path, not [`bitlocker_script_path`]'s: it runs after setup's log read, never beside the baseline item's calls.
pub fn repair_bitlocker_suspend_script_path() -> PathBuf {
    program_data_root().join("repair-bitlocker-suspend.ps1")
}

/// The BitLocker resume on the first tick after the restart (`repair_install::resume_bitlocker`), only when this run
/// suspended it; its own file for the same reason as [`repair_bitlocker_suspend_script_path`].
pub fn repair_bitlocker_resume_script_path() -> PathBuf {
    program_data_root().join("repair-bitlocker-resume.ps1")
}

/// The SMBIOS identity fields (`system_info::read_firmware_identity`, only when the registry serial is missing), written
/// for one run and deleted after it, for the reason [`hardware_inventory_script_path`] gives (IP-1166). A name of its own.
pub fn firmware_identity_script_path() -> PathBuf {
    program_data_root().join("firmware-identity.ps1")
}

/// The maker BIOS's after-the-restart read (`maker_bios::tick`: `Win32_BIOS` and BitLocker), written for one run and
/// deleted after it, for the reason [`hardware_inventory_script_path`] gives (IP-1166). A name of its own, and not in
/// the maker BIOS's download folder, which the flash empties.
pub fn maker_bios_check_script_path() -> PathBuf {
    program_data_root().join("maker-bios-check.ps1")
}

/// Where the time of the last health report is kept, so the next one reads only what is new.
pub fn health_state_path() -> PathBuf {
    program_data_root().join("health-reported")
}

/// The last known answer to "does the person at the console have a tray?", `running` or `missing`,
/// written by each check-in that could tell (`service::record_tray_state`, IP-994). Read by NinjaOne's
/// daily script, which keeps the `kintsugiAgent` field true (see `install.ps1`); its age says how
/// recent the answer is.
pub fn tray_status_path() -> PathBuf {
    program_data_root().join("tray-status")
}

/// What the check-in's silent pass has already tried — see `running_apps::SilentAttempts`.
pub fn silent_attempts_path() -> PathBuf {
    program_data_root().join("silent-attempts.json")
}

/// What the silent pass has tried among the Windows updates that need no restart, by update id and
/// revision — see `service::install_windows_updates_without_restart`.
pub fn silent_os_attempts_path() -> PathBuf {
    program_data_root().join("silent-os-attempts.json")
}

/// When the last Windows feature upgrade failed — see `feature_update`. Written by the service only.
pub fn feature_update_state_path() -> PathBuf {
    program_data_root().join("feature-update.json")
}

/// The last download failure of each Windows update, so a second 0x80240034 within three days is told from a first — see
/// `os_update::retry_after_repeated_download_failure`. Written by the service only.
pub fn download_failures_path() -> PathBuf {
    program_data_root().join("download-failures.json")
}

/// Windows updates a restart was needed for, saved until the first check-in after the restart says whether any rolled back — see
/// `os_update::PendingAfterRestart`. Written by the service only.
pub fn pending_after_restart_path() -> PathBuf {
    program_data_root().join("pending-after-restart.json")
}

/// How many times each Windows update has rolled back at restart — see `os_update::settle_pending_after_restart`. Written by
/// the service only.
pub fn rolled_back_updates_path() -> PathBuf {
    program_data_root().join("rolled-back-updates.json")
}

/// `%SystemRoot%\Logs`, where CBS keeps `CBS\CBS.log` and `CbsPersist_*.log`.
pub fn windows_logs_dir() -> PathBuf {
    let root = std::env::var("SystemRoot").ok().filter(|root| !root.trim().is_empty()).unwrap_or_else(|| r"C:\Windows".into());
    PathBuf::from(root).join("Logs")
}

/// A PC Windows Update offers no feature upgrade: what Windows' verdict said and what was done about it — see
/// `feature_repair`. Written by the service only.
pub fn feature_upgrade_repair_path() -> PathBuf {
    program_data_root().join("feature-upgrade-repair.json")
}

/// When the service last failed to install the Windows update on a PC nobody was logged on to — see
/// `service::Agent::install_os_update_while_nobody_logged_on`. Written by the service only.
pub fn unattended_os_update_path() -> PathBuf {
    program_data_root().join("unattended-os-update.json")
}

/// When this server last finished a server patch run (IP-1131), RFC 3339 UTC, sent as `serverRunFinishedUtc` in every
/// registration after it — see `server_patch`. Written by the service only, and only on Windows Server.
pub fn server_run_finished_path() -> PathBuf {
    program_data_root().join("server-run-finished")
}

/// When a server patch run last ordered a restart that is still guarded (IP-1131), in epoch seconds: no second restart
/// is ordered for the same need — see `server_patch::restart_decision`. Removed once the OS stops asking for a restart.
pub fn server_run_restart_ordered_path() -> PathBuf {
    program_data_root().join("server-run-restart-ordered")
}

/// Which Windows Update policy values Kintsugi set, and what was there before — see `windows_update_policy`. Written by
/// the service only, and read on removal and uninstall to put them back.
pub fn windows_update_policy_path() -> PathBuf {
    program_data_root().join("windows-update-policy.json")
}

/// `{ turned_off_at }` while Kintsugi has Windows' reserved storage turned off for an update short of space — see
/// `reserved_storage`. Written by the service only; read on removal to put it back (IP-1335).
pub fn reserved_storage_path() -> PathBuf {
    program_data_root().join("reserved-storage.json")
}

/// Exists while the component-store repair is short of space (`update_repair::mark_short_of_space`) until an install goes
/// through (`clear_gave_up`): asks `reserved_storage` to keep reserved storage off. Not `repair-short-of-space`, which the
/// disk clean-up deletes every run (IP-1335).
pub fn reserved_storage_request_path() -> PathBuf {
    program_data_root().join("reserved-storage-request")
}

/// The last Windows install the tray's update card tells people about (`update_notice::Record`), written by the service
/// only (IP-1278).
pub fn update_notice_path() -> PathBuf {
    program_data_root().join("update-notice.json")
}

/// The in-place repair install's state (`repair_install::State`), written by the service only.
pub fn repair_install_path() -> PathBuf {
    program_data_root().join("repair-install.json")
}

/// Where the repair ISO is downloaded, and where Windows setup copies its logs when it fails — see `repair_install`.
pub fn repair_media_dir() -> PathBuf {
    program_data_root().join("repair-media")
}

/// The maker BIOS step's state (`maker_bios::State`: a staged BIOS, and the packages tried), written by the service only.
pub fn maker_bios_path() -> PathBuf {
    program_data_root().join("maker-bios.json")
}

/// When the `bitlocker` baseline item first saw the system volume suspended with no restart count left
/// (`bitlocker::SuspensionRecord`, IP-1159), which is what its `suspendedDays` is counted from. Written by the service only.
pub fn bitlocker_suspension_path() -> PathBuf {
    program_data_root().join("bitlocker-suspension.json")
}

/// Where a BIOS package is downloaded and unpacked, emptied once HP's flasher has staged it — see `maker_bios`.
pub fn maker_bios_dir() -> PathBuf {
    program_data_root().join("maker-bios")
}

/// The printers this agent installed or adopted (`printers::State`), the only queues it may ever remove. Written by the
/// service only.
pub fn printers_state_path() -> PathBuf {
    program_data_root().join("printers.json")
}

/// The Wi-Fi networks this agent wrote or adopted (`wifi::WifiState`), the only profiles it may ever remove. Written by
/// the service only. It holds no passphrase.
pub fn wifi_state_path() -> PathBuf {
    program_data_root().join("wifi.json")
}

/// The queue the tray makes each signed-in person's default once per sign-in (`printers::DefaultPrinter`). Written by the
/// service, read by the tray through the state directory's `Users` read.
pub fn default_printer_path() -> PathBuf {
    program_data_root().join("default-printer.json")
}

/// Driver packages for printers, one folder per SHA-256 holding the zip and what it unpacks to. Locked to SYSTEM and
/// Administrators on every run that uses it — see `printers::ensure_package`.
pub fn printer_drivers_dir() -> PathBuf {
    program_data_root().join("printer-drivers")
}

/// `printers.ps1` and its JSON input while they run, deleted afterwards, and the last run's output — see `printers::execute`.
pub fn printers_script_path() -> PathBuf {
    program_data_root().join("printers.ps1")
}

pub fn printers_input_path() -> PathBuf {
    program_data_root().join("printers-input.json")
}

pub fn printers_log_path() -> PathBuf {
    program_data_root().join("printers.log")
}

/// The memory test `hardware_check` scheduled, and whether the tray has told the person about it. Written by
/// the service only.
pub fn memory_test_state_path() -> PathBuf {
    program_data_root().join("memory-test.json")
}

/// Where the restart policy keeps the current cycle (when a restart became necessary, snoozes, the extension) and
/// the last report, written by the service only — see `restart_watch`.
pub fn restart_policy_state_path() -> PathBuf {
    program_data_root().join("restart-policy.json")
}

/// The restart policy the server last sent this host in a check-in answer, kept so the minute-by-minute watch needs no
/// network (`restart_config`). Written by the service only.
pub fn restart_policy_config_path() -> PathBuf {
    program_data_root().join("restart-policy-config.json")
}

/// Its presence switches the restart prompts on for this host (`restart_watch::prompts_enabled`). Not written by the agent:
/// the state directory takes new files from administrators and SYSTEM only, so a standard user cannot turn it on.
pub fn restart_prompts_flag_path() -> PathBuf {
    program_data_root().join("restart-prompts-enabled")
}

/// Its presence lets the restart policy restart this host itself (`restart_watch::enforcement_enabled`), quietly in quiet
/// hours or at the deadline. Removing it is the kill switch: it is checked again right before every restart. Not written
/// by the agent, and writable only by administrators and SYSTEM, like [`restart_prompts_flag_path`].
pub fn restart_enforcement_flag_path() -> PathBuf {
    program_data_root().join("restart-enforcement-enabled")
}

/// What `browser_updates` keeps between passes: the server's plan, when a browser relaunch first became pending, snoozes,
/// and when each browser updater was last started. Written by the service only.
pub fn browser_updates_state_path() -> PathBuf {
    program_data_root().join("browser-updates.json")
}

/// Its presence switches the browser relaunch prompt on for this host (`browser_updates::prompts_enabled`). Not written by
/// the agent, and writable only by administrators and SYSTEM, like [`restart_prompts_flag_path`]. Starting the browser's own
/// updater does not depend on it.
pub fn browser_relaunch_flag_path() -> PathBuf {
    program_data_root().join("browser-relaunch-enabled")
}


/// Its presence lets this agent install a missing security agent when the server has a job for this PC
/// (`service::Agent::install_missing_security_agent`). Off by default; an administrator creates it per device, in a
/// directory only administrators and SYSTEM can write to, like [`restart_prompts_flag_path`].
pub fn security_install_flag_path() -> PathBuf {
    program_data_root().join("security-agent-install-enabled")
}

/// The log of Falcon's own uninstaller, run by `falcon_uninstall`. In the state directory, which only administrators and
/// SYSTEM can write, because the uninstaller runs as SYSTEM and appends to whatever path it is given.
pub fn falcon_uninstall_log_path() -> PathBuf {
    program_data_root().join("falcon-uninstall.log")
}

/// Written when an install said a restart is needed to finish; [`crate::os_update::reboot_pending`] counts it until the
/// host has restarted. Service only.
pub fn restart_after_install_marker_path() -> PathBuf {
    program_data_root().join("restart-after-security-install")
}

/// What the repair ladder remembers between check-ins (`update_repair::GaveUp`: a give-up, or a count of interrupted runs),
/// written by the service only.
pub fn update_repair_state_path() -> PathBuf {
    program_data_root().join("update-repair.json")
}

/// When the update repair first found a PC on a metered connection for one update (`update_repair::MeteredSince`: the KB and
/// the time, epoch seconds), so it can run on that line once it has waited `METERED_WAIT_SECS`. Removed when an install goes
/// through. Written by the service only.
pub fn repair_metered_since_path() -> PathBuf {
    program_data_root().join("repair-metered-since.json")
}

/// Where `update_repair` keeps a standalone update package between downloading, checking and installing it. Inside the
/// state directory so a standard user can read but not replace a file after it was checked.
pub fn update_repair_dir() -> PathBuf {
    program_data_root().join("update-repair")
}

/// When Windows updates have been held by battery since, and when the person was last asked to plug in (`battery_notice`). Service only.
pub fn battery_notice_state_path() -> PathBuf {
    program_data_root().join("battery-notice.json")
}

/// When the disk clean-up last ran and the report of it the server has not taken yet (`disk_cleanup::State`). Service only.
pub fn disk_cleanup_state_path() -> PathBuf {
    program_data_root().join("disk-cleanup.json")
}

/// What the location feature remembers across a restart (`location::State`): whether the server has it switched on, how often,
/// and when the last reading was tried.
pub fn location_state_path() -> PathBuf {
    program_data_root().join("location-state.json")
}

/// Readings taken but not yet accepted by the server (`location::Pending`), so being offline loses none.
pub fn location_pending_path() -> PathBuf {
    program_data_root().join("location-pending.json")
}

/// The location reading's script, written just before it runs and removed after, like the disk clean-up's.
pub fn location_script_path() -> PathBuf {
    program_data_root().join("location.ps1")
}

/// The disk clean-up's script, written just before it runs and removed after: inside the state directory, so a standard user
/// can read it but cannot replace it between the write and the run.
pub fn disk_cleanup_script_path() -> PathBuf {
    program_data_root().join("disk-cleanup.ps1")
}

/// Everything the last disk clean-up printed, replaced at each run.
pub fn disk_cleanup_log_path() -> PathBuf {
    program_data_root().join("disk-cleanup.log")
}

/// Written by `update_repair` when the component store repair waited for disk space (`REPAIR_BLOCKED`) and by
/// `os_update::install` when an install failed for it, and removed when an install goes through or the disk clean-up runs:
/// one of the clean-up's triggers. Service only.
pub fn repair_short_of_space_marker_path() -> PathBuf {
    program_data_root().join("repair-short-of-space")
}

pub fn installed_binary_path() -> PathBuf {
    program_files_root().join("kintsugi-agent.exe")
}

/// Written by `self_update` the moment it has put a newer build at `installed_binary_path` and is
/// about to hand the service restart to a helper; removed by `self_update::clean_up_previous_update`
/// when the service next starts. If a check-in finds it still present, the helper never restarted
/// this service and the process reading it is the *displaced* build still running out of
/// `kintsugi-agent.exe.old` — see `self_update::check_and_apply` for why that has to be retried
/// rather than reported. Under the state directory rather than beside the binary because nothing
/// (an antivirus scanner holding `.exe.old` open, say) ever locks a plain text file here.
pub fn self_update_restart_marker_path() -> PathBuf {
    program_data_root().join("self-update-restart-pending")
}

/// Where the per-user tray process (`--agent`) keeps its own state: the scheduling state (next due
/// time, delays used) and its log. Under the invoking user's own profile since, unlike the
/// service's config, this process never runs with elevated rights.
pub fn user_state_dir() -> Result<PathBuf> {
    let local_app_data = std::env::var("LOCALAPPDATA")
        .ok()
        .filter(|v| !v.trim().is_empty())
        .map(PathBuf::from)
        // A scheduled task started in a fresh logon session is not guaranteed the same environment
        // an interactive shell gets — the macOS agent hit exactly this with a missing `$HOME` (see
        // its own config::user_state_dir) — so fall back to composing the path from USERPROFILE
        // before giving up.
        .or_else(|| {
            std::env::var("USERPROFILE")
                .ok()
                .filter(|v| !v.trim().is_empty())
                .map(|profile| PathBuf::from(profile).join(r"AppData\Local"))
        })
        .context("could not determine the current user's local application data directory (checked %LOCALAPPDATA% and %USERPROFILE%)")?;

    Ok(local_app_data.join(r"Kintsugi\kintsugi-agent"))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn urls_are_built_without_a_double_slash_when_the_base_has_a_trailing_one() {
        let config = Config { api_base_url: "https://example.test:8443/".to_string(), fallback_api_base_url: None, api_base_url_from_env: false, enrollment_token: None };

        assert_eq!(config.register_host_url(), "https://example.test:8443/api/host");
        assert_eq!(config.enroll_url(), "https://example.test:8443/api/host/enroll");
        assert_eq!(config.browser_updates_url(), "https://example.test:8443/api/browser-updates");
        assert_eq!(
            config.agent_package_latest_url("windows"),
            "https://example.test:8443/api/agent-packages/windows/latest"
        );
    }

    #[test]
    fn load_from_a_missing_file_falls_back_to_the_built_in_default() {
        let config = Config::load_from(Path::new(r"C:\this\does\not\exist\config.toml"));

        assert_eq!(config.api_base_url, DEFAULT_API_BASE_URL);
        assert!(config.enrollment_token.is_none());
    }

    #[test]
    fn every_machine_wide_path_lives_under_the_one_directory_self_removal_deletes() {
        // self_removal deletes config_dir() as a single tree — anything that escaped it would
        // survive a "complete" uninstall the server asked for. It is also the tree whose ACL stops a
        // standard user planting a file the service reads (restrict_state_directory_permissions).
        let root = config_dir();

        for path in [
            default_config_path(),
            identity_dir(),
            queue_dir(),
            service_log_path(),
            checkin_schedule_path(),
            policy_cache_path(),
            self_service_path(),
            baseline_cache_path(),
            health_state_path(),
            self_update_restart_marker_path(),
            security_install_flag_path(),
            falcon_uninstall_log_path(),
            restart_after_install_marker_path(),
        ] {
            assert!(path.starts_with(&root), "{} is not under {}", path.display(), root.display());
        }
    }
}
