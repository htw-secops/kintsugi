//! macOS half of installing a missing security agent. The shared half, with the rules, the wire and the step
//! order, is `install_security_agent.rs` (the same file in all three agents); read its header first.
//!
//! What lives here: the facts of this Mac, free disk of the volume holding the state directory, which security
//! agents the PR 7 check found, the MDM check, the download folder, and running the installer.
//!
//! **Off unless `security-agent-install-enabled` exists in the state directory** (`config::security_install_flag_path`),
//! so IT turns it on per Mac while this is tested. Runs in the root daemon only (same gate as the security agent
//! report: the hourly or boot firing, never a request).
//!
//! **MDM check (required).** The Falcon sensor needs its system extension and Full Disk Access approved by an MDM
//! profile; nobody can click them through on a managed Mac without a person. Before `claim` this reads the installed
//! profiles (`profiles -P -o stdout-xml`) and, when either approval is missing, reports `prechecks_failed` with
//! `mdm_profile_missing` and installs nothing. The shared core has no hook for a check of its own, so it is done in
//! [`MacHttp::post`] when the core is about to send `claim`: the report is sent from there and the core is told to
//! stop. If the profiles cannot be read at all, nothing is sent and nothing is installed.
//!
//! **UNCONFIRMED, from memory, never run on a real Mac:** the payload shapes the parser looks for
//! (`com.apple.system-extension-policy` listing a bundle id that starts with `com.crowdstrike.falcon`;
//! `com.apple.TCC.configuration-profile-policy` with a `SystemPolicyAllFiles` entry for it, not `Allowed` false),
//! the output of `profiles -P -o stdout-xml`, `falconctl license <CID> [<token>]`, and `falconctl stats` as the
//! proof that the sensor is there. Nothing from the profile text is ever executed; it is only read as text.
//!
//! The install is `/usr/sbin/installer -pkg <file> -target /`, then `falconctl license <CID> [<token>]`, then
//! `falconctl stats` (exit 0 means installed). The customer id and token are only ever the `falconctl license`
//! arguments, never the installer command. Nobody is "in a call" here: this agent has no such detection (the
//! popup `presence` module only says whether a dialog would be seen), so `busy` is always false.

use std::ffi::OsString;
use std::io::Read;
use std::path::{Path, PathBuf};
use std::process::Command;
use std::time::{Duration, Instant};

use reqwest::blocking::Client;

use crate::config::{self, Config};
use crate::install_security_agent::{
    self as core, AgentStatus, Architecture, Facts, Http, InstallRun, Outcome, PlatformKind, Reply, Secret, Verb, MAX_REPLY_BYTES,
};
use crate::security_agents::{self, Entry, Status};
use crate::{logging, upgrade};

/// A request that is not the download.
const REQUEST_TIMEOUT: Duration = Duration::from_secs(30);
const DOWNLOAD_TIMEOUT: Duration = Duration::from_secs(20 * 60);
/// What is kept of one command's text: its end, where it says what went wrong.
const MAX_OUTPUT_BYTES: usize = 32 * 1024;
const DOWNLOAD_PREFIX: &str = "security-install-";
const SHORT_COMMAND: Duration = Duration::from_secs(20);

// ---- PURE BEGIN (copied into the scratch crate that is tested on Linux; no macOS API below this line) ----

const INSTALLER_PROGRAM: &str = "/usr/sbin/installer";
const PKGUTIL_PROGRAM: &str = "/usr/sbin/pkgutil";
const SIGNATURE_CHECK_BUDGET: Duration = Duration::from_secs(2 * 60);
/// The leaf of the signing chain `pkgutil --check-signature` prints: CrowdStrike's Developer ID Installer certificate,
/// with its Apple Team ID.
const CROWDSTRIKE_SIGNER_LINE: &str = "1. Developer ID Installer: CrowdStrike, Inc. (X9E956P446)";

/// A signed package whose first certificate is CrowdStrike's, matched as a whole line.
fn pkg_signature_is_crowdstrikes(output: &str) -> bool {
    output.lines().any(|l| l.trim().starts_with("Status: signed")) && output.lines().any(|l| l.trim() == CROWDSTRIKE_SIGNER_LINE)
}
const FALCONCTL: &str = "/Applications/Falcon.app/Contents/Resources/falconctl";
/// The Falcon bundle ids are `com.crowdstrike.falcon.Agent` (the app) and `com.crowdstrike.falcon` (the family).
const FALCON_BUNDLE_PREFIX: &str = "com.crowdstrike.falcon";

/// Apple silicon says so by its sysctl even to a process running under Rosetta, where `uname -m` says `x86_64`.
fn architecture_from(apple_silicon: bool, machine: &str) -> Architecture {
    if apple_silicon {
        return Architecture::Arm64;
    }
    match machine.trim() {
        "x86_64" => Architecture::X64,
        "arm64" => Architecture::Arm64,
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

/// Any OTHER provider the PR 7 check found `ok`. Apple's own protection is not a provider in that check.
fn conflicting_from(entries: &[Entry]) -> Option<String> {
    entries.iter().find(|e| e.provider != core::PROVIDER && e.status == Status::Ok).map(|e| e.provider.clone())
}

fn installer_args(package: &Path) -> Vec<OsString> {
    vec!["-pkg".into(), package.as_os_str().to_owned(), "-target".into(), "/".into()]
}

/// The only place the customer id and token are put into a command line.
fn license_args(customer_id: &Secret, provisioning_token: Option<&Secret>) -> Vec<String> {
    let mut args = vec!["license".to_string(), customer_id.expose().to_string()];
    if let Some(token) = provisioning_token {
        args.push(token.expose().to_string());
    }
    args
}

/// The last `max` bytes of `text`, cut on a character boundary.
fn tail(text: &str, max: usize) -> String {
    let mut start = text.len().saturating_sub(max);
    while !text.is_char_boundary(start) {
        start += 1;
    }
    text[start..].to_string()
}

/// What the installed profiles approve for the Falcon sensor.
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct MdmApproval {
    pub system_extension: bool,
    pub full_disk_access: bool,
}

impl MdmApproval {
    fn complete(self) -> bool {
        self.system_extension && self.full_disk_access
    }

    fn missing_text(self) -> String {
        let mut missing = Vec::new();
        if !self.system_extension {
            missing.push("system extension approval");
        }
        if !self.full_disk_access {
            missing.push("Full Disk Access (SystemPolicyAllFiles)");
        }
        format!("no MDM profile gives the Falcon sensor: {}", missing.join(", "))
    }
}

#[derive(Default)]
struct Frame {
    payload_type: Option<String>,
    /// Every string value in this dictionary and the ones inside it.
    strings: Vec<String>,
    /// Every key in this dictionary and the ones inside it.
    keys: Vec<String>,
    last_key: Option<String>,
    /// An `Allowed` key set to false somewhere inside.
    denied: bool,
}

/// Reads the text of `profiles -P -o stdout-xml` (property list XML) as text, with a small tag scanner. Nothing in
/// it is executed or followed. A "payload" is a dictionary with its own `PayloadType`; its keys and strings are those
/// of everything inside it, so the order the keys come in does not matter. A dictionary is `<dict>`..`</dict>`, so
/// `<dict/>` is empty and ignored. Text that is not that XML gives "nothing approved".
/// UNCONFIRMED shapes: see the module header.
pub fn parse_mdm_profiles(text: &str) -> MdmApproval {
    let mut approval = MdmApproval::default();
    let mut stack: Vec<Frame> = Vec::new();
    let mut rest = text;
    while let Some(open) = rest.find('<') {
        rest = &rest[open + 1..];
        let Some(close) = rest.find('>') else { break };
        let tag = &rest[..close];
        rest = &rest[close + 1..];
        // The text up to the closing tag, for `<key>` and `<string>`.
        let mut inner = |name: &str| -> String {
            let end = rest.find(&format!("</{name}>")).unwrap_or(rest.len());
            let value = rest[..end].trim().to_string();
            rest = &rest[end..];
            value
        };
        match tag {
            "dict" => stack.push(Frame::default()),
            "key" => {
                let key = inner("key");
                if let Some(frame) = stack.last_mut() {
                    frame.keys.push(key.clone());
                    frame.last_key = Some(key);
                }
            }
            "string" => {
                let value = inner("string");
                if let Some(frame) = stack.last_mut() {
                    if frame.last_key.as_deref() == Some("PayloadType") && frame.payload_type.is_none() {
                        frame.payload_type = Some(value);
                    } else {
                        frame.strings.push(value);
                    }
                    frame.last_key = None;
                }
            }
            "false/" => {
                if let Some(frame) = stack.last_mut() {
                    frame.denied |= frame.last_key.as_deref() == Some("Allowed");
                    frame.last_key = None;
                }
            }
            "true/" => {
                if let Some(frame) = stack.last_mut() {
                    frame.last_key = None;
                }
            }
            "/dict" => {
                let Some(done) = stack.pop() else { continue };
                let falcon = done.strings.iter().any(|s| s.starts_with(FALCON_BUNDLE_PREFIX));
                match done.payload_type.as_deref() {
                    Some("com.apple.system-extension-policy") if falcon => approval.system_extension = true,
                    Some("com.apple.TCC.configuration-profile-policy") if falcon && !done.denied && done.keys.iter().any(|k| k == "SystemPolicyAllFiles") => {
                        approval.full_disk_access = true;
                    }
                    _ => {}
                }
                if let Some(parent) = stack.last_mut() {
                    parent.strings.extend(done.strings);
                    parent.keys.extend(done.keys);
                    parent.denied |= done.denied;
                }
            }
            _ => {}
        }
    }
    approval
}

/// The `report` body for a Mac without the approvals. Nothing secret is in it.
fn mdm_report_body(serial: &str, job_id: &str, approval: MdmApproval) -> String {
    serde_json::json!({
        "serialNumber": serial,
        "job_id": job_id,
        "status": "prechecks_failed",
        "reason": "mdm_profile_missing",
        "error": approval.missing_text(),
        "restart_required": false,
    })
    .to_string()
}

/// The job id out of a `claim` body (`{"serialNumber":..,"job_id":..}`).
fn job_id_from_body(body: &str) -> Option<String> {
    serde_json::from_str::<serde_json::Value>(body).ok()?.get("job_id")?.as_str().map(str::to_string)
}

// ---- PURE END ----

/// Where the sensor's own files are, for `falconctl`. A failure to run any step is the install failing.
enum Step {
    Exited(Option<i32>, String),
    TimedOut,
    NotStarted,
}

/// Runs one program with a deadline and keeps the end of its text.
fn run_step(program: &str, args: &[OsString], deadline: Instant) -> Step {
    let left = deadline.saturating_duration_since(Instant::now());
    if left.is_zero() {
        return Step::TimedOut;
    }
    let mut command = Command::new(program);
    command.args(args);
    match upgrade::run_bounded(command, Some(left)) {
        Ok(finished) => match finished.status {
            None => Step::TimedOut,
            Some(status) => {
                let mut text = String::from_utf8_lossy(&finished.stdout.bytes).into_owned();
                text.push_str(&String::from_utf8_lossy(&finished.stderr.bytes));
                Step::Exited(status.code(), tail(&text, MAX_OUTPUT_BYTES))
            }
        },
        Err(_) => Step::NotStarted,
    }
}

/// One short read-only command's standard output.
fn command_text(program: &str, args: &[&str]) -> Option<String> {
    let mut command = Command::new(program);
    command.args(args);
    let finished = upgrade::run_bounded(command, Some(SHORT_COMMAND)).ok()?;
    if !finished.status?.success() {
        return None;
    }
    Some(String::from_utf8_lossy(&finished.stdout.bytes).trim().to_string())
}

/// `Err` when the profiles could not be read: then nothing is decided and nothing is installed.
fn read_mdm() -> Result<MdmApproval, String> {
    let text = command_text("/usr/bin/profiles", &["-P", "-o", "stdout-xml"]).ok_or_else(|| "`profiles` did not give an answer".to_string())?;
    Ok(parse_mdm_profiles(&text))
}

/// Free space for an unprivileged writer on the volume that holds `path`.
fn free_bytes(path: &Path) -> Option<u64> {
    use std::os::unix::ffi::OsStrExt;
    let c_path = std::ffi::CString::new(path.as_os_str().as_bytes()).ok()?;
    // SAFETY: an all-zero `statvfs` is a valid value to be filled in; `c_path` is NUL-terminated and outlives the call.
    let mut stats: libc::statvfs = unsafe { std::mem::zeroed() };
    if unsafe { libc::statvfs(c_path.as_ptr(), &mut stats) } != 0 {
        return None;
    }
    Some((stats.f_bavail as u64).saturating_mul(stats.f_frsize as u64))
}

pub struct MacPlatform<'a> {
    /// What the PR 7 check found, read once when this was made.
    entries: Vec<Entry>,
    /// Where to send the fresh report after an install. `None` in the offline diagnostic.
    report_to: Option<(&'a Client, &'a Config, &'a str)>,
}

impl core::Platform for MacPlatform<'_> {
    fn facts(&self) -> Facts {
        Facts {
            platform: PlatformKind::Macos,
            architecture: architecture_from(crate::os_update::is_apple_silicon(), &command_text("/usr/bin/uname", &["-m"]).unwrap_or_default()),
            os_name: "macOS".to_string(),
            os_version: command_text("/usr/bin/sw_vers", &["-productVersion"]).unwrap_or_default(),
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
        let dir = config::security_install_flag_path();
        free_bytes(dir.parent().unwrap_or(Path::new("/"))).ok_or_else(|| "macOS did not answer".to_string())
    }

    /// This agent has no "in a call" detection (`presence` only says whether a dialog would be seen), and the
    /// install shows nothing to the person, so it is never busy.
    fn busy(&self) -> bool {
        false
    }

    /// In a folder only root can use (made 0700, owned by root, checked every time), as a new 0600 file with a name
    /// made here and never taken from the server, so nobody can swap it between the checksum and the run. Files a
    /// crashed run left behind are removed first.
    fn new_download_file(&self, extension: &str) -> Result<PathBuf, String> {
        use std::os::unix::fs::{DirBuilderExt, MetadataExt, OpenOptionsExt, PermissionsExt};
        let dir = config::security_install_dir();
        std::fs::DirBuilder::new().recursive(true).mode(0o700).create(&dir).map_err(|e| format!("{}: {e}", dir.display()))?;
        std::fs::set_permissions(&dir, std::fs::Permissions::from_mode(0o700)).map_err(|e| format!("{}: {e}", dir.display()))?;
        let meta = std::fs::symlink_metadata(&dir).map_err(|e| format!("{}: {e}", dir.display()))?;
        if !meta.is_dir() || meta.uid() != 0 {
            return Err(format!("{} is not a folder owned by root", dir.display()));
        }
        if let Ok(entries) = std::fs::read_dir(&dir) {
            for entry in entries.flatten() {
                if entry.file_name().to_string_lossy().starts_with(DOWNLOAD_PREFIX) {
                    let _ = std::fs::remove_file(entry.path());
                }
            }
        }
        let nanos = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_nanos()).unwrap_or(0);
        let path = dir.join(format!("{DOWNLOAD_PREFIX}{}-{nanos}.{extension}", std::process::id()));
        std::fs::OpenOptions::new().write(true).create_new(true).mode(0o600).open(&path).map_err(|e| format!("{}: {e}", path.display()))?;
        Ok(path)
    }

    fn check_installer_signature(&self, installer: &Path) -> Result<(), String> {
        let args = [OsString::from("--check-signature"), installer.as_os_str().to_owned()];
        match run_step(PKGUTIL_PROGRAM, &args, Instant::now() + SIGNATURE_CHECK_BUDGET) {
            Step::Exited(Some(0), text) if pkg_signature_is_crowdstrikes(&text) => Ok(()),
            Step::Exited(_, text) => Err(format!("pkgutil did not report a CrowdStrike signature ({})", tail(&text, 300).trim().replace('\n', "; "))),
            Step::TimedOut => Err("pkgutil did not finish".to_string()),
            Step::NotStarted => Err("pkgutil could not be started".to_string()),
        }
    }

    /// Three steps inside one deadline: the package, the license, the proof. The first failing step ends it; its
    /// text goes back raw and the core scrubs it.
    fn run_installer(&self, installer: &Path, customer_id: &Secret, provisioning_token: Option<&Secret>, timeout: Duration) -> InstallRun {
        let deadline = Instant::now() + timeout;
        let license: Vec<OsString> = license_args(customer_id, provisioning_token).into_iter().map(OsString::from).collect();
        let steps: [(&str, &str, Vec<OsString>); 3] = [
            ("installer", INSTALLER_PROGRAM, installer_args(installer)),
            ("falconctl license", FALCONCTL, license),
            ("falconctl stats", FALCONCTL, vec!["stats".into()]),
        ];
        let mut output = String::new();
        for (name, program, args) in &steps {
            match run_step(program, args, deadline) {
                Step::Exited(Some(0), text) => output.push_str(&format!("{name}: {text}\n")),
                Step::Exited(code, text) => return InstallRun { outcome: Outcome::Failed(code), output: format!("{output}{name}: {text}") },
                Step::TimedOut => return InstallRun { outcome: Outcome::TimedOut, output },
                Step::NotStarted => return InstallRun { outcome: Outcome::Failed(None), output: format!("{output}macOS could not start {name}") },
            }
        }
        InstallRun { outcome: Outcome::Installed, output }
    }

    /// The sensor does not ask for a restart, and the core only calls this for `InstalledRestartRequired`, which
    /// this platform never produces.
    fn note_restart_needed(&self) {}

    fn refresh_security_report(&self) {
        if let Some((client, config, serial)) = self.report_to {
            security_agents::refresh_now(client, config, serial);
        }
    }

    fn log(&self, line: &str) {
        logging::info(line);
    }
}

struct MacHttp<'a> {
    client: &'a Client,
    config: &'a Config,
    serial: &'a str,
}

impl MacHttp<'_> {
    fn request(&self, verb: Verb, body: &str, timeout: Duration) -> Result<reqwest::blocking::Response, String> {
        self.client
            .post(self.config.security_agent_install_url(verb.word()))
            .timeout(timeout)
            .header(reqwest::header::CONTENT_TYPE, "application/json")
            .body(body.to_string())
            .send()
            .map_err(|e| format!("the request could not be sent: {e}"))
    }

    /// Called when the core is about to send `claim`, which is after every other pre-check and before anything is
    /// claimed or any secret is in hand. `Err` stops the core.
    fn mdm_gate(&self, claim_body: &str) -> Result<(), String> {
        let approval = read_mdm().map_err(|e| format!("the MDM profiles could not be read, so nothing was done: {e}"))?;
        if approval.complete() {
            return Ok(());
        }
        let text = approval.missing_text();
        logging::info(&format!("security agent install: {text}"));
        match job_id_from_body(claim_body) {
            Some(job_id) => {
                let sent = self.request(Verb::Report, &mdm_report_body(self.serial, &job_id, approval), REQUEST_TIMEOUT);
                if !sent.map(|r| r.status().is_success()).unwrap_or(false) {
                    logging::warn("security agent install: the mdm_profile_missing report was not accepted");
                }
            }
            None => logging::warn("security agent install: no job id to report the missing MDM profile against"),
        }
        Err(text)
    }
}

/// Never logs a body: the claim's answer carries the secrets.
impl Http for MacHttp<'_> {
    fn post(&self, verb: Verb, body: &str) -> Result<Reply, String> {
        if verb == Verb::Claim {
            self.mdm_gate(body)?;
        }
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
        // The file exists already (0600, made by `new_download_file`); no new file, no mode change.
        let mut file = std::fs::OpenOptions::new().write(true).truncate(true).open(dest).map_err(|e| e.to_string())?;
        let written = std::io::copy(&mut response.take(max_bytes + 1), &mut file).map_err(|e| format!("the download was cut off: {e}"))?;
        if written > max_bytes {
            return Err("the installer is bigger than it was said to be".to_string());
        }
        Ok(())
    }
}

/// Whether this Mac has been switched on for it.
pub fn enabled() -> bool {
    config::security_install_flag_path().exists()
}

/// What the daemon calls after the security agent report, once per check-in cycle. Does nothing unless the switch
/// file exists. Never fails and never panics out.
pub fn run(client: &Client, config: &Config, serial_number: &str) {
    if !enabled() {
        return;
    }
    let attempt = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let platform = MacPlatform { entries: security_agents::latest(client, config), report_to: Some((client, config, serial_number)) };
        let cycle = core::run_cycle(&platform, &MacHttp { client, config, serial: serial_number }, serial_number);
        if cycle != core::Cycle::NotMissing {
            logging::info(&format!("security agent install: this cycle ended with {cycle:?}"));
        }
    }));
    if attempt.is_err() {
        logging::warn("the security agent install failed unexpectedly; the check-in goes on");
    }
}

/// `--diagnose-security-install`: the facts, each pre-check, the MDM approvals and what would be done. Offline:
/// nothing is sent, and no file is written. Reads the profiles, which needs root to be complete.
pub fn diagnose() -> String {
    let providers = security_agents::providers_with(Vec::new());
    let probe = crate::security_probe::probe();
    let entries = security_agents::check_all(&providers, &probe, security_agents::CHECK_BUDGET, "diagnose").into_iter().map(|(e, _)| e).collect();
    let platform = MacPlatform { entries, report_to: None };
    let mdm = match read_mdm() {
        Ok(approval) => format!("system extension {}, Full Disk Access {}", approval.system_extension, approval.full_disk_access),
        Err(err) => format!("unreadable ({err})"),
    };
    format!(
        "{}  MDM approvals for Falcon: {mdm} (both are needed, checked just before claim)\n  switch file {}: {}\n  (the install runs only when that file exists)\n",
        core::describe(&platform),
        config::security_install_flag_path().display(),
        if enabled() { "present" } else { "absent" }
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_a_signed_package_whose_leaf_is_crowdstrike_is_accepted() {
        let good = "Package \"falcon.pkg\":\n   Status: signed by a developer certificate issued by Apple for distribution\n   Certificate Chain:\n    1. Developer ID Installer: CrowdStrike, Inc. (X9E956P446)\n       SHA256 Fingerprint: AA\n    2. Developer ID Certification Authority\n";
        assert!(pkg_signature_is_crowdstrikes(good));
        assert!(!pkg_signature_is_crowdstrikes("Package \"x.pkg\":\n   Status: no signature\n"));
        assert!(!pkg_signature_is_crowdstrikes(&good.replace("X9E956P446", "ABCDE12345")));
        assert!(!pkg_signature_is_crowdstrikes(&good.replace("1. Developer ID Installer: CrowdStrike, Inc.", "1. Developer ID Installer: Not CrowdStrike, Inc.")));
        // A CrowdStrike line deeper in the chain is not the signer.
        assert!(!pkg_signature_is_crowdstrikes("   Status: signed by a developer certificate issued by Apple for distribution\n    1. Developer ID Installer: Someone (AAAAAAAAAA)\n    2. Developer ID Installer: CrowdStrike, Inc. (X9E956P446)\n"));
    }
    use crate::install_security_agent::{check_support, Reason};
    use std::collections::BTreeMap;

    // ---- TESTS BEGIN (copied into the scratch crate) ----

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
        Facts { platform: PlatformKind::Macos, architecture, os_name: "macOS".into(), os_version: version.into(), distro_id: None, distro_version: None, kernel: None, package_format: None }
    }

    /// UNCONFIRMED shape (see the module header): a profile with both approvals, keys in the order a plist prints them.
    const GOOD: &str = r#"<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
<key>ProfileItems</key><array>
 <dict>
  <key>PayloadContent</key><array>
   <dict>
    <key>AllowedSystemExtensions</key><dict><key>TEAMID1234</key><array><string>com.crowdstrike.falcon.Agent</string></array></dict>
    <key>PayloadType</key><string>com.apple.system-extension-policy</string>
   </dict>
   <dict>
    <key>PayloadType</key><string>com.apple.TCC.configuration-profile-policy</string>
    <key>Services</key><dict><key>SystemPolicyAllFiles</key><array><dict>
      <key>Allowed</key><true/><key>Identifier</key><string>com.crowdstrike.falcon.Agent</string><key>IdentifierType</key><string>bundleID</string>
    </dict></array></dict>
   </dict>
  </array>
  <key>PayloadType</key><string>Configuration</string>
 </dict>
</array></dict></plist>"#;

    #[test]
    fn a_profile_with_both_approvals_passes() {
        let approval = parse_mdm_profiles(GOOD);
        assert_eq!(approval, MdmApproval { system_extension: true, full_disk_access: true });
        assert!(approval.complete());
    }

    #[test]
    fn each_missing_approval_is_named() {
        let only_extension = r#"<dict><key>PayloadType</key><string>com.apple.system-extension-policy</string><key>AllowedSystemExtensions</key><dict><key>T</key><array><string>com.crowdstrike.falcon.Agent</string></array></dict></dict>"#;
        let approval = parse_mdm_profiles(only_extension);
        assert_eq!(approval, MdmApproval { system_extension: true, full_disk_access: false });
        assert!(!approval.complete());
        assert!(approval.missing_text().contains("Full Disk Access"));
        assert!(!approval.missing_text().contains("system extension"));
        let only_disk = r#"<dict><key>PayloadType</key><string>com.apple.TCC.configuration-profile-policy</string><key>Services</key><dict><key>SystemPolicyAllFiles</key><array><dict><key>Identifier</key><string>com.crowdstrike.falcon</string><key>Allowed</key><true/></dict></array></dict></dict>"#;
        assert_eq!(parse_mdm_profiles(only_disk), MdmApproval { system_extension: false, full_disk_access: true });
        assert_eq!(parse_mdm_profiles(""), MdmApproval::default());
        assert_eq!(parse_mdm_profiles("There are no configuration profiles installed"), MdmApproval::default());
    }

    #[test]
    fn other_vendors_other_services_and_denials_do_not_count() {
        // Another vendor's sensor in both payloads.
        let other = GOOD.replace("com.crowdstrike.falcon.Agent", "com.example.other.Agent");
        assert_eq!(parse_mdm_profiles(&other), MdmApproval::default());
        // Falcon named under another privacy service, not full disk access.
        let camera = GOOD.replace("SystemPolicyAllFiles", "Camera");
        assert_eq!(parse_mdm_profiles(&camera), MdmApproval { system_extension: true, full_disk_access: false });
        // Allowed false.
        let denied = GOOD.replace("<key>Allowed</key><true/>", "<key>Allowed</key><false/>");
        assert_eq!(parse_mdm_profiles(&denied), MdmApproval { system_extension: true, full_disk_access: false });
        // The bundle id in a payload of the wrong type.
        let wrong = GOOD.replace("com.apple.system-extension-policy", "com.apple.dock");
        assert_eq!(parse_mdm_profiles(&wrong), MdmApproval { system_extension: false, full_disk_access: true });
    }

    #[test]
    fn broken_or_hostile_text_is_only_read_never_followed() {
        for text in ["<dict><key>", "</dict></dict></dict>", "<string>com.crowdstrike.falcon.Agent", "<<<>>>", "<dict><key>PayloadType</key><string>com.apple.system-extension-policy</string>"] {
            assert_eq!(parse_mdm_profiles(text), MdmApproval::default(), "{text}");
        }
        let hostile = format!("<!-- run: rm -rf / --><string>$(reboot)</string>{GOOD}");
        assert!(parse_mdm_profiles(&hostile).complete());
    }

    #[test]
    fn the_mdm_report_is_the_documented_one_and_has_no_secret() {
        let body = mdm_report_body("SERIAL1", "job-1", MdmApproval::default());
        let value: serde_json::Value = serde_json::from_str(&body).unwrap();
        assert_eq!(value["serialNumber"], "SERIAL1");
        assert_eq!(value["job_id"], "job-1");
        assert_eq!(value["status"], "prechecks_failed");
        assert_eq!(value["reason"], "mdm_profile_missing");
        assert_eq!(value["restart_required"], false);
        assert_eq!(job_id_from_body(r#"{"serialNumber":"S","job_id":"abc"}"#).as_deref(), Some("abc"));
        assert_eq!(job_id_from_body("nonsense"), None);
        assert_eq!(job_id_from_body(r#"{"job_id":5}"#), None);
    }

    #[test]
    fn the_customer_id_is_only_a_falconctl_argument() {
        let cid = Secret::new("0123456789ABCDEF0123456789ABCDEF-12".to_string());
        let token = Secret::new("TOKEN-VALUE-1".to_string());
        let package = installer_args(Path::new("/Library/Application Support/kintsugi-agent/security-install/security-install-1.pkg"));
        let package: Vec<String> = package.iter().map(|a| a.to_string_lossy().into_owned()).collect();
        assert_eq!(package[0], "-pkg");
        assert_eq!(&package[2..], ["-target", "/"]);
        assert!(package.iter().all(|a| !a.contains("0123456789ABCDEF") && !a.contains("TOKEN-VALUE")));
        assert_eq!(license_args(&cid, Some(&token)), ["license", "0123456789ABCDEF0123456789ABCDEF-12", "TOKEN-VALUE-1"]);
        assert_eq!(license_args(&cid, None), ["license", "0123456789ABCDEF0123456789ABCDEF-12"]);
        assert!(!format!("{cid:?}{token}").contains("0123456789"));
    }

    #[test]
    fn the_macos_support_rule() {
        assert_eq!(check_support(&facts("14.5", Architecture::Arm64)), Ok(()));
        assert_eq!(check_support(&facts("11.0", Architecture::X64)), Ok(()));
        assert_eq!(check_support(&facts("15", Architecture::X64)), Ok(()));
        assert_eq!(check_support(&facts("10.15.7", Architecture::X64)), Err(Reason::UnsupportedOs));
        assert_eq!(check_support(&facts("", Architecture::X64)), Err(Reason::UnsupportedOs), "an unreadable version is unsupported");
        assert_eq!(check_support(&facts("14.5", Architecture::Other)), Err(Reason::UnsupportedArchitecture));
    }

    #[test]
    fn apple_silicon_wins_over_rosetta() {
        assert_eq!(architecture_from(true, "x86_64"), Architecture::Arm64);
        assert_eq!(architecture_from(false, "x86_64\n"), Architecture::X64);
        assert_eq!(architecture_from(false, "arm64"), Architecture::Arm64);
        assert_eq!(architecture_from(false, ""), Architecture::Other);
    }

    #[test]
    fn only_a_missing_falcon_opens_the_gate_and_only_another_active_provider_conflicts() {
        assert_eq!(status_from(&[entry("crowdstrike_falcon", Status::Missing)]), AgentStatus::Missing);
        assert_eq!(status_from(&[entry("crowdstrike_falcon", Status::Stopped)]), AgentStatus::Stopped);
        assert_eq!(status_from(&[entry("crowdstrike_falcon", Status::Degraded)]), AgentStatus::Degraded);
        assert_eq!(status_from(&[entry("crowdstrike_falcon", Status::Unknown)]), AgentStatus::Unknown);
        assert_eq!(status_from(&[]), AgentStatus::Unknown, "no answer is never missing");
        assert_eq!(conflicting_from(&[entry("crowdstrike_falcon", Status::Missing), entry("other_edr", Status::Stopped)]), None);
        assert_eq!(conflicting_from(&[entry("crowdstrike_falcon", Status::Missing), entry("other_edr", Status::Ok)]).as_deref(), Some("other_edr"));
    }

    #[test]
    fn tail_keeps_the_end_on_a_character_boundary() {
        assert_eq!(tail("abcdef", 3), "def");
        assert_eq!(tail("ab", 10), "ab");
        assert_eq!(tail("a\u{e9}\u{e9}", 3), "\u{e9}");
    }

    // ---- TESTS END ----

    #[test]
    fn the_switch_file_and_download_folder_live_under_the_state_directory() {
        assert!(config::security_install_flag_path().ends_with("security-agent-install-enabled"));
        let state = config::queue_dir().parent().unwrap().to_path_buf();
        assert!(config::security_install_flag_path().starts_with(&state));
        assert!(config::security_install_dir().starts_with(&state));
    }
}
