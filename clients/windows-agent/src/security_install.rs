//! Windows half of installing a missing security agent. The shared half, with the rules, the wire and the step
//! order, is `install_security_agent.rs` (the same file in all three agents); read its header first.
//!
//! What lives here: the facts of this PC, free disk on the system drive, which security agents the PR 7 check
//! found, "in a call" (the restart policy's own detection), the download folder, and running the installer.
//!
//! **Off unless `security-agent-install-enabled` exists in the state directory** (`config::security_install_flag_path`).
//! Only administrators and SYSTEM can create a file there, so IT turns it on per device while this is tested.
//!
//! The installer is run as `<file> /install /quiet /norestart CID=<id> [ProvToken=<token>]`, the way the vendor
//! documents a silent install of the sensor. Exit 0 is installed; 3010 is installed and a restart is needed, handed to
//! the restart policy through `os_update::note_restart_needed_by_installer`; anything else is a failure.
//! **Not verified against a real sensor installer**: the arguments and exit codes are the vendor's documented ones, and
//! nothing here has run a real one.

use std::io::Read;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::Duration;

use reqwest::blocking::Client;

use crate::config::{self, Config};
use crate::install_security_agent::{
    self as core, AgentStatus, Architecture, Facts, Http, InstallRun, Outcome, PlatformKind, Reply, Secret, Verb, MAX_REPLY_BYTES,
};
use crate::security_agents::{self, Entry, Status};
use crate::{logging, os_update, restart_watch};

/// Provider ids that never count as "another security agent is active": Windows' own, which the sensor puts into
/// passive mode itself. Nothing in the check can yet tell passive from active, so these are never a conflict.
const BUILT_IN_PROVIDERS: &[&str] = &["microsoft_defender", "windows_defender", "defender"];
/// A request that is not the download.
const REQUEST_TIMEOUT: Duration = Duration::from_secs(30);
const DOWNLOAD_TIMEOUT: Duration = Duration::from_secs(20 * 60);
/// What is kept of the installer's text: its end, where it says what went wrong.
const MAX_OUTPUT_BYTES: usize = 64 * 1024;
const SIGNATURE_CHECK_BUDGET: Duration = Duration::from_secs(2 * 60);
/// The certificate's common name on CrowdStrike's code-signing certificate.
const CROWDSTRIKE_SIGNER: &str = "CrowdStrike, Inc.";

/// `status=Valid` and a signer that is exactly CrowdStrike, Inc. (equal, not "contains": "Not CrowdStrike, Inc." fails).
fn signature_is_crowdstrikes(output: &str) -> bool {
    let line = |key: &str| output.lines().find_map(|l| l.trim().strip_prefix(key)).map(str::trim);
    line("status=") == Some("Valid") && line("signer=") == Some(CROWDSTRIKE_SIGNER)
}
const DOWNLOAD_PREFIX: &str = "security-install-";

/// Windows Installer's "success, a restart is needed".
const EXIT_RESTART_REQUIRED: i32 = 3010;

pub fn outcome_for_exit(code: Option<i32>) -> Outcome {
    match code {
        Some(0) => Outcome::Installed,
        Some(EXIT_RESTART_REQUIRED) => Outcome::InstalledRestartRequired,
        other => Outcome::Failed(other),
    }
}

/// `major.minor.build`. Windows 10 and 11 both say 10.0 and are told apart by the build; the registry's numeric
/// version values exist from Windows 10 on, older ones have `CurrentVersion` ("6.1") only.
fn version_string(major: Option<u32>, minor: Option<u32>, current_version: Option<&str>, build: Option<&str>) -> String {
    let (major, minor) = match (major, minor) {
        (Some(major), Some(minor)) => (major.to_string(), minor.to_string()),
        _ => match current_version.and_then(|v| v.trim().split_once('.')) {
            Some((major, minor)) => (major.to_string(), minor.to_string()),
            None => return String::new(),
        },
    };
    format!("{major}.{minor}.{}", build.unwrap_or("").trim())
}

fn read_os_version() -> String {
    use winreg::enums::{HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_64KEY};
    use winreg::RegKey;
    let Ok(key) = RegKey::predef(HKEY_LOCAL_MACHINE).open_subkey_with_flags(r"SOFTWARE\Microsoft\Windows NT\CurrentVersion", KEY_READ | KEY_WOW64_64KEY) else {
        return String::new();
    };
    version_string(
        key.get_value("CurrentMajorVersionNumber").ok(),
        key.get_value("CurrentMinorVersionNumber").ok(),
        key.get_value::<String, _>("CurrentVersion").ok().as_deref(),
        key.get_value::<String, _>("CurrentBuildNumber").ok().as_deref(),
    )
}

/// `PROCESSOR_ARCHITEW6432` is the real one when a 32-bit process runs on a 64-bit Windows.
fn architecture_from(native: Option<&str>, process: Option<&str>) -> Architecture {
    match native.or(process).map(str::to_ascii_uppercase).as_deref() {
        Some("AMD64") => Architecture::X64,
        Some("ARM64") => Architecture::Arm64,
        Some("X86") => Architecture::X86,
        _ => Architecture::Other,
    }
}

fn status_from(entries: &[Entry]) -> AgentStatus {
    match entries.iter().find(|e| e.provider == core::PROVIDER).map(|e| e.status) {
        Some(Status::Ok) => AgentStatus::Ok,
        Some(Status::Stopped) => AgentStatus::Stopped,
        Some(Status::Missing) => AgentStatus::Missing,
        Some(Status::Degraded) => AgentStatus::Degraded,
        Some(Status::Unknown) | None => AgentStatus::Unknown,
    }
}

fn conflicting_from(entries: &[Entry]) -> Option<String> {
    entries
        .iter()
        .find(|e| e.provider != core::PROVIDER && e.status == Status::Ok && !BUILT_IN_PROVIDERS.contains(&e.provider.as_str()))
        .map(|e| e.provider.clone())
}

pub struct WindowsPlatform<'a> {
    /// What the PR 7 check found, read once when this was made.
    entries: Vec<Entry>,
    /// Where to send the fresh report after an install. `None` in the offline diagnostic.
    report_to: Option<(&'a Client, &'a Config, &'a str)>,
}

impl core::Platform for WindowsPlatform<'_> {
    fn facts(&self) -> Facts {
        Facts {
            platform: PlatformKind::Windows,
            architecture: architecture_from(std::env::var("PROCESSOR_ARCHITEW6432").ok().as_deref(), std::env::var("PROCESSOR_ARCHITECTURE").ok().as_deref()),
            os_name: crate::system_info::operating_system().unwrap_or_else(|_| "Windows".to_string()),
            os_version: read_os_version(),
            distro_id: None,
            distro_version: None,
            kernel: None,
            package_format: None,
        }
    }

    fn agent_status(&self) -> AgentStatus {
        status_from(&self.entries)
    }

    fn conflicting_agent(&self) -> Option<String> {
        conflicting_from(&self.entries)
    }

    fn free_disk_bytes(&self) -> Result<u64, String> {
        crate::update_download::free_bytes_on_system_drive().ok_or_else(|| "Windows did not answer".to_string())
    }

    fn busy(&self) -> bool {
        restart_watch::user_is_busy()
    }

    /// In the state directory, which only administrators and SYSTEM can write to, so nobody can swap the file
    /// between the checksum and the run. Created new, with a name made here and never taken from the server. Files a
    /// crashed run left behind are removed first.
    fn new_download_file(&self, extension: &str) -> Result<PathBuf, String> {
        let dir = config::config_dir();
        if let Ok(entries) = std::fs::read_dir(&dir) {
            for entry in entries.flatten() {
                if entry.file_name().to_string_lossy().starts_with(DOWNLOAD_PREFIX) {
                    let _ = std::fs::remove_file(entry.path());
                }
            }
        }
        let nanos = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_nanos()).unwrap_or(0);
        let path = dir.join(format!("{DOWNLOAD_PREFIX}{}-{nanos}.{extension}", std::process::id()));
        std::fs::OpenOptions::new().write(true).create_new(true).open(&path).map_err(|e| format!("{}: {e}", path.display()))?;
        Ok(path)
    }

    fn check_installer_signature(&self, installer: &Path) -> Result<(), String> {
        crowdstrike_signature_ok(installer)
    }

    fn run_installer(&self, installer: &Path, customer_id: &Secret, provisioning_token: Option<&Secret>, timeout: Duration) -> InstallRun {
        let mut command = Command::new(installer);
        command.args(["/install", "/quiet", "/norestart"]).arg(format!("CID={}", customer_id.expose()));
        if let Some(token) = provisioning_token {
            command.arg(format!("ProvToken={}", token.expose()));
        }
        match os_update::run_within(command, timeout) {
            Ok(output) => {
                let mut text = String::from_utf8_lossy(&output.stdout).into_owned();
                text.push_str(&String::from_utf8_lossy(&output.stderr));
                let mut start = text.len().saturating_sub(MAX_OUTPUT_BYTES);
                while !text.is_char_boundary(start) {
                    start += 1;
                }
                InstallRun { outcome: outcome_for_exit(output.status.code()), output: text[start..].to_string() }
            }
            Err(err) if os_update::timed_out(&err) => InstallRun { outcome: Outcome::TimedOut, output: String::new() },
            Err(_) => InstallRun { outcome: Outcome::Failed(None), output: "Windows could not start it".to_string() },
        }
    }

    fn note_restart_needed(&self) {
        os_update::note_restart_needed_by_installer();
    }

    fn refresh_security_report(&self) {
        if let Some((client, config, serial)) = self.report_to {
            security_agents::refresh_now(client, config, serial);
        }
    }

    fn log(&self, line: &str) {
        logging::info(line);
    }
}

struct WindowsHttp<'a> {
    client: &'a Client,
    config: &'a Config,
}

impl WindowsHttp<'_> {
    fn request(&self, verb: Verb, body: &str, timeout: Duration) -> Result<reqwest::blocking::Response, String> {
        self.client
            .post(self.config.security_agent_install_url(verb.word()))
            .timeout(timeout)
            .header(reqwest::header::CONTENT_TYPE, "application/json")
            .body(body.to_string())
            .send()
            .map_err(|e| format!("the request could not be sent: {e}"))
    }
}

/// Never logs a body: the claim's answer carries the secrets.
impl Http for WindowsHttp<'_> {
    fn post(&self, verb: Verb, body: &str) -> Result<Reply, String> {
        let response = self.request(verb, body, REQUEST_TIMEOUT)?;
        let status = response.status().as_u16();
        let mut text = String::new();
        response.take(MAX_REPLY_BYTES as u64 + 1).read_to_string(&mut text).map_err(|_| "the answer could not be read".to_string())?;
        if text.len() > MAX_REPLY_BYTES {
            return Err("the answer was too large".to_string());
        }
        Ok(Reply { status, body: text })
    }

    fn download(&self, verb: Verb, body: &str, dest: &Path, max_bytes: u64) -> Result<(), String> {
        let response = self.request(verb, body, DOWNLOAD_TIMEOUT)?;
        if !response.status().is_success() {
            return Err(format!("HTTP {}", response.status().as_u16()));
        }
        if response.content_length().is_some_and(|n| n > max_bytes) {
            return Err("the installer is bigger than it was said to be".to_string());
        }
        let mut file = std::fs::OpenOptions::new().write(true).truncate(true).open(dest).map_err(|e| e.to_string())?;
        let written = std::io::copy(&mut response.take(max_bytes + 1), &mut file).map_err(|e| format!("the download was cut off: {e}"))?;
        if written > max_bytes {
            return Err("the installer is bigger than it was said to be".to_string());
        }
        Ok(())
    }
}

/// Whether Windows reports a valid Authenticode signature by CrowdStrike, Inc. on `installer`. The path is put inside single quotes
/// in a PowerShell command, so one that holds a quote, or is not an absolute path, is refused. Used for the installer this agent
/// downloads and, since IP-1342, for Falcon's own cached uninstaller before it runs as SYSTEM (`falcon_uninstall`).
pub(crate) fn crowdstrike_signature_ok(installer: &Path) -> Result<(), String> {
    let shown = installer.display().to_string();
    if shown.contains('\'') || shown.contains('\n') || !installer.is_absolute() {
        return Err("the path is not one a signature can be read from".to_string());
    }
    // SimpleName is the certificate's CN alone, so the comma inside "CrowdStrike, Inc." cannot be mistaken for a separator.
    let script = format!(
        "{}$s = Get-AuthenticodeSignature -LiteralPath '{}'\nWrite-Output (\"status=\" + $s.Status)\nif ($s.SignerCertificate) {{ Write-Output (\"signer=\" + $s.SignerCertificate.GetNameInfo('SimpleName', $false)) }}\n",
        os_update::UTF8_OUTPUT,
        shown
    );
    let output = os_update::run_powershell_within_job(&script, SIGNATURE_CHECK_BUDGET).map_err(|e| format!("the signature could not be read: {e}"))?;
    let text = String::from_utf8_lossy(&output.stdout);
    if signature_is_crowdstrikes(&text) {
        Ok(())
    } else {
        Err(format!("Windows did not report a valid CrowdStrike signature ({})", text.trim().replace('\n', "; ")))
    }
}

/// Whether this host has been switched on for it.
pub fn enabled() -> bool {
    config::security_install_flag_path().exists()
}

/// What the service calls after the security agent report, once per check-in cycle. Does nothing unless the switch
/// file exists. Never fails and never panics out.
pub fn run(client: &Client, config: &Config, serial_number: &str) {
    if !enabled() {
        return;
    }
    let attempt = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let platform = WindowsPlatform { entries: security_agents::latest(client, config), report_to: Some((client, config, serial_number)) };
        let cycle = core::run_cycle(&platform, &WindowsHttp { client, config }, serial_number);
        if cycle != core::Cycle::NotMissing {
            logging::info(&format!("security agent install: this cycle ended with {cycle:?}"));
        }
    }));
    if attempt.is_err() {
        logging::warn("the security agent install failed unexpectedly; the check-in goes on");
    }
}

/// `--diagnose-security-install`: the facts, each pre-check and what would be done. Offline: nothing is sent, and no
/// file is written.
pub fn diagnose() -> String {
    let providers = security_agents::providers_with(Vec::new());
    let probe = crate::security_probe::probe();
    let entries = security_agents::check_all(&providers, &probe, security_agents::CHECK_BUDGET, "diagnose").into_iter().map(|(e, _)| e).collect();
    let platform = WindowsPlatform { entries, report_to: None };
    format!(
        "{}  switch file {}: {}\n  (the install runs only when that file exists)\n",
        core::describe(&platform),
        config::security_install_flag_path().display(),
        if enabled() { "present" } else { "absent" }
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_a_valid_signature_by_crowdstrike_is_accepted() {
        assert!(signature_is_crowdstrikes("status=Valid\nsigner=CrowdStrike, Inc.\n"));
        assert!(!signature_is_crowdstrikes("status=NotSigned\n"));
        assert!(!signature_is_crowdstrikes("status=HashMismatch\nsigner=CrowdStrike, Inc.\n"));
        assert!(!signature_is_crowdstrikes("status=Valid\nsigner=Not CrowdStrike, Inc.\n"));
        assert!(!signature_is_crowdstrikes("status=Valid\nsigner=Microsoft Corporation\n"));
        assert!(!signature_is_crowdstrikes("status=Valid\n"));
    }
    use crate::install_security_agent::{check_support, Reason};
    use std::collections::BTreeMap;

    fn entry(provider: &str, status: Status) -> Entry {
        Entry {
            provider: provider.into(),
            status,
            status_reason: None,
            version: None,
            device_id: None,
            cloud_connected: None,
            checked_at: "t".into(),
            detail: BTreeMap::new(),
        }
    }

    fn facts(version: &str, architecture: Architecture) -> Facts {
        Facts { platform: PlatformKind::Windows, architecture, os_name: "Windows".into(), os_version: version.into(), distro_id: None, distro_version: None, kernel: None, package_format: None }
    }

    #[test]
    fn exit_codes_map_to_outcomes() {
        assert_eq!(outcome_for_exit(Some(0)), Outcome::Installed);
        assert_eq!(outcome_for_exit(Some(3010)), Outcome::InstalledRestartRequired);
        assert_eq!(outcome_for_exit(Some(1603)), Outcome::Failed(Some(1603)));
        assert_eq!(outcome_for_exit(None), Outcome::Failed(None));
    }

    #[test]
    fn the_windows_support_rule() {
        let version = |major, minor, current: Option<&str>, build: &str| version_string(major, minor, current, Some(build));
        let win11 = version(Some(10), Some(0), Some("6.3"), "22631");
        let win7 = version(None, None, Some("6.1"), "7601");
        let win81 = version(None, None, Some("6.3"), "9600");
        assert_eq!(win11, "10.0.22631");
        assert_eq!(win7, "6.1.7601");
        assert_eq!(check_support(&facts(&win11, Architecture::X64)), Ok(()));
        assert_eq!(check_support(&facts("10.0.14393", Architecture::X64)), Ok(()));
        assert_eq!(check_support(&facts("10.0.10586", Architecture::X64)), Err(Reason::UnsupportedOs));
        assert_eq!(check_support(&facts(&win7, Architecture::X64)), Err(Reason::UnsupportedOs));
        assert_eq!(check_support(&facts(&win81, Architecture::X64)), Err(Reason::UnsupportedOs));
        assert_eq!(check_support(&facts(&win11, Architecture::X86)), Err(Reason::UnsupportedArchitecture));
        assert_eq!(check_support(&facts(&win11, Architecture::Arm64)), Err(Reason::UnsupportedArchitecture));
        assert_eq!(version_string(None, None, None, Some("1")), "", "an unreadable version stays unreadable, so it is unsupported");
        assert_eq!(check_support(&facts("", Architecture::X64)), Err(Reason::UnsupportedOs));
    }

    #[test]
    fn the_architecture_prefers_the_native_value() {
        assert_eq!(architecture_from(Some("AMD64"), Some("x86")), Architecture::X64);
        assert_eq!(architecture_from(None, Some("ARM64")), Architecture::Arm64);
        assert_eq!(architecture_from(None, Some("x86")), Architecture::X86);
        assert_eq!(architecture_from(None, None), Architecture::Other);
    }

    #[test]
    fn only_a_missing_falcon_opens_the_gate_and_only_another_active_provider_conflicts() {
        assert_eq!(status_from(&[entry("crowdstrike_falcon", Status::Missing)]), AgentStatus::Missing);
        assert_eq!(status_from(&[entry("crowdstrike_falcon", Status::Stopped)]), AgentStatus::Stopped);
        assert_eq!(status_from(&[entry("crowdstrike_falcon", Status::Degraded)]), AgentStatus::Degraded);
        assert_eq!(status_from(&[entry("crowdstrike_falcon", Status::Unknown)]), AgentStatus::Unknown);
        assert_eq!(status_from(&[]), AgentStatus::Unknown, "no answer is never missing");
        let entries = [entry("crowdstrike_falcon", Status::Missing), entry("microsoft_defender", Status::Ok), entry("other_edr", Status::Stopped)];
        assert_eq!(conflicting_from(&entries), None);
        let entries = [entry("crowdstrike_falcon", Status::Missing), entry("other_edr", Status::Ok)];
        assert_eq!(conflicting_from(&entries).as_deref(), Some("other_edr"));
    }

    #[test]
    fn the_switch_file_and_marker_live_under_the_state_directory() {
        assert!(config::security_install_flag_path().ends_with("security-agent-install-enabled"));
        assert!(config::security_install_flag_path().starts_with(config::config_dir()));
    }
}
