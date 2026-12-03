//! Installs a security agent (CrowdStrike Falcon first) that the device is missing, when the server has a job
//! for this device.
//!
//! **This file is the same in all three agents** (`clients/*/src/install_security_agent.rs`, check with `cmp`);
//! what differs is the platform file beside it, which implements [`Platform`] (facts, free disk, the conflict
//! and busy checks, running the installer). Change one, change all three. Nothing here may use an API of one
//! operating system.
//!
//! The wire contract is the server's `/api/security-agent-install/{next,claim,installer,report}` routes.
//!
//! The order, in [`run_cycle`], and nothing happens out of it:
//! 1. **Gate.** Only when this device's own security agent check says the expected provider is `missing`.
//!    Stopped, degraded and unknown never reach the server: this code never installs over an existing install,
//!    never repairs and never uninstalls.
//! 2. `next`: is there a job? Any answer that is not exactly the documented shape means "do nothing".
//! 3. **Pre-checks**, all before `claim` ([`decide`]): supported OS and architecture, enough free disk, no other
//!    security agent active, nobody in a call. Busy is not a failure: nothing is sent, it is asked again next cycle.
//! 4. `claim`: `wait` means do nothing and ask again later; `go` carries the customer id and the provisioning
//!    token, which live only in [`Secret`]s.
//! 5. Download to a fresh file the platform chose, hash it ourselves and compare with the hash from step 2
//!    (never only the header). A mismatch deletes the file and nothing runs.
//! 6. Run the installer through the platform, then `report`, then (after `installed`) drop the hour cache of the
//!    security agent check and report it again so the server can confirm the device.
//!
//! **Secrets.** [`Secret`] prints `[redacted]`, is overwritten in memory when dropped, is handed to the
//! installer as an argument and goes nowhere else. Every line logged and the `error` sent pass through
//! [`scrub`]. Limits: the installer may echo or keep them itself (its own log), and the operating system shows a
//! process's arguments to administrators while it runs.

use std::io::Read;
use std::path::{Path, PathBuf};
use std::time::Duration;

use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};

/// The only provider this code installs. The server names it in the job and it must match.
pub const PROVIDER: &str = "crowdstrike_falcon";
/// A bigger installer is refused (and so is a download that turns out bigger than it said).
pub const MAX_INSTALLER_BYTES: u64 = 600 * 1024 * 1024;
/// The most characters of the installer's own words that are sent.
pub const MAX_ERROR_CHARS: usize = 1000;
/// How long the installer may run before it is stopped.
pub const INSTALLER_TIMEOUT: Duration = Duration::from_secs(30 * 60);
/// The longest answer read from a route that is not the installer download.
pub const MAX_REPLY_BYTES: usize = 64 * 1024;

const MB: u64 = 1024 * 1024;
const DISK_EXTRA_BYTES: u64 = 500 * MB;
/// What a sample installer weighs for the diagnostic (the real size comes with a job).
const SAMPLE_INSTALLER_BYTES: u64 = 100 * MB;

// -------------------------------------------------------------------------------------------------
// Wire types
// -------------------------------------------------------------------------------------------------

#[allow(dead_code)] // each agent builds only its own platform
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum PlatformKind {
    Windows,
    Macos,
    Linux,
}

#[allow(dead_code)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Architecture {
    X64,
    Arm64,
    X86,
    Other,
}

/// What this device is, sent with `next` so the server can pick the installer that fits. The linux-only fields
/// are `None` elsewhere. Built by the platform; the server decides again.
#[derive(Debug, Clone, PartialEq, Serialize)]
pub struct Facts {
    pub platform: PlatformKind,
    pub architecture: Architecture,
    pub os_name: String,
    pub os_version: String,
    pub distro_id: Option<String>,
    pub distro_version: Option<String>,
    pub kernel: Option<String>,
    /// `deb`, `rpm` or `None`.
    pub package_format: Option<String>,
}

#[allow(dead_code)]
#[derive(Debug, Clone, Copy, PartialEq, Eq, Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum InstallerKind {
    Exe,
    Pkg,
    Deb,
    Rpm,
}

impl InstallerKind {
    /// The file name extension of the download, so the platform can name a fresh file.
    pub fn extension(self) -> &'static str {
        match self {
            Self::Exe => "exe",
            Self::Pkg => "pkg",
            Self::Deb => "deb",
            Self::Rpm => "rpm",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Installer {
    pub file_name: String,
    pub sha256: String,
    pub size_bytes: u64,
    pub kind: InstallerKind,
    /// The server's signature over [`signed_text`], made with the pinned artifact-signing key. Absent from an older server.
    #[serde(default)]
    pub signature: Option<String>,
}

/// What the server signs for an installer: the provider, version, kind and SHA-256, so the signature cannot be moved to
/// another file or version. Mirrors `SecurityAgentInstallSigning.SignedText` on the server; a change on one side alone makes
/// every device refuse every installer that needs it, and only the tests at both ends would say why.
pub fn signed_text(job: &Job) -> String {
    format!("kintsugi-security-installer:v1:{}:{}:{}:{}", job.provider, job.version, job.installer.kind.extension(), job.installer.sha256)
}

#[derive(Debug, Clone, PartialEq, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct Job {
    pub id: String,
    pub provider: String,
    pub version: String,
    pub installer: Installer,
}

/// The words the server accepts as a reason. Nothing else is ever sent.
#[allow(dead_code)] // each platform produces only some of these
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Reason {
    UnsupportedOs,
    UnsupportedArchitecture,
    UnsupportedDistro,
    UnsupportedKernel,
    LowDisk,
    ConflictingAgent,
    MdmProfileMissing,
    HashMismatch,
    SignatureInvalid,
    DownloadFailed,
    InstallFailed,
    InstallerTimeout,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum ReportStatus {
    PrechecksFailed,
    Installed,
    Failed,
}

#[derive(Serialize)]
struct NextRequest<'a> {
    #[serde(rename = "serialNumber")]
    serial_number: &'a str,
    facts: &'a Facts,
}

#[derive(Serialize)]
struct JobRequest<'a> {
    #[serde(rename = "serialNumber")]
    serial_number: &'a str,
    job_id: &'a str,
}

#[derive(Serialize)]
struct ReportRequest<'a> {
    #[serde(rename = "serialNumber")]
    serial_number: &'a str,
    job_id: &'a str,
    status: ReportStatus,
    reason: Option<Reason>,
    error: Option<&'a str>,
    restart_required: bool,
}

// -------------------------------------------------------------------------------------------------
// Secrets
// -------------------------------------------------------------------------------------------------

/// Overwrites the bytes in a way the compiler may not skip.
fn wipe(bytes: &mut [u8]) {
    for byte in bytes.iter_mut() {
        // SAFETY: `byte` is a valid, aligned, exclusive reference.
        unsafe { std::ptr::write_volatile(byte, 0) };
    }
    std::sync::atomic::compiler_fence(std::sync::atomic::Ordering::SeqCst);
}

/// A value that must not be printed, logged or kept: the customer id and the provisioning token. `Debug` and
/// `Display` print `[redacted]`, there is no `Clone` and no `Serialize`, and the bytes are zeroed on drop.
pub struct Secret(Vec<u8>);

impl Secret {
    pub fn new(value: String) -> Self {
        Self(value.into_bytes())
    }

    /// The value, for the one place that hands it to the installer.
    pub fn expose(&self) -> &str {
        std::str::from_utf8(&self.0).unwrap_or("")
    }
}

impl Drop for Secret {
    fn drop(&mut self) {
        wipe(&mut self.0);
    }
}

impl std::fmt::Debug for Secret {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("[redacted]")
    }
}

impl std::fmt::Display for Secret {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("[redacted]")
    }
}

impl<'de> Deserialize<'de> for Secret {
    fn deserialize<D: serde::Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        String::deserialize(deserializer).map(Secret::new)
    }
}

/// `text` with every secret (any letter case) and anything shaped like a customer id replaced by `[redacted]`.
/// Applied to everything logged and sent. A secret shorter than 4 characters is not searched for (the claim
/// parser refuses such a short one).
pub fn scrub(text: &str, secrets: &[&Secret]) -> String {
    let mut out = text.to_string();
    for secret in secrets {
        let value = secret.expose();
        if value.len() < 4 {
            continue;
        }
        // ASCII lower-casing keeps every byte offset, so the match positions carry over.
        let (lower_value, mut rest) = (value.to_ascii_lowercase(), String::new());
        let mut remaining = out.as_str();
        loop {
            match remaining.to_ascii_lowercase().find(&lower_value) {
                Some(at) => {
                    rest.push_str(&remaining[..at]);
                    rest.push_str("[redacted]");
                    remaining = &remaining[at + value.len()..];
                }
                None => {
                    rest.push_str(remaining);
                    break;
                }
            }
        }
        out = rest;
    }
    crate::security_agents::redact(&out)
}

/// The installer's words as they are sent: scrubbed, control characters turned into spaces, the end kept (that
/// is where an installer says what went wrong), at most [`MAX_ERROR_CHARS`] characters. `None` when nothing is left.
pub fn clean_error(text: &str, secrets: &[&Secret]) -> Option<String> {
    let scrubbed: String = scrub(text, secrets).chars().map(|c| if c.is_control() && c != '\n' { ' ' } else { c }).collect();
    let trimmed = scrubbed.trim();
    let count = trimmed.chars().count();
    let tail: String = trimmed.chars().skip(count.saturating_sub(MAX_ERROR_CHARS)).collect();
    let tail = tail.trim().to_string();
    (!tail.is_empty()).then_some(tail)
}

// -------------------------------------------------------------------------------------------------
// Parsing what the server says. Anything unexpected is an error, and an error means do nothing.
// -------------------------------------------------------------------------------------------------

const BAD_ANSWER: &str = "the server's answer was not the expected one";

fn plain(text: &str, max: usize, extra: &str) -> bool {
    !text.is_empty() && text.len() <= max && text.chars().all(|c| c.is_ascii_alphanumeric() || extra.contains(c))
}

/// `Ok(None)` for `{ "job": null }`, `Ok(Some(job))` for a well-formed job; every other answer is an error.
pub fn parse_next(status: u16, body: &str, platform: PlatformKind) -> Result<Option<Job>, String> {
    if status != 200 {
        return Err(format!("{BAD_ANSWER} (HTTP {status})"));
    }
    let value: serde_json::Value = serde_json::from_str(body).map_err(|_| BAD_ANSWER.to_string())?;
    let object = value.as_object().filter(|o| o.len() == 1).ok_or(BAD_ANSWER)?;
    let job = object.get("job").ok_or(BAD_ANSWER)?;
    if job.is_null() {
        return Ok(None);
    }
    let job: Job = serde_json::from_value(job.clone()).map_err(|_| BAD_ANSWER.to_string())?;
    let rule = rule_for(platform).ok_or(BAD_ANSWER)?;
    let sha_ok = job.installer.sha256.len() == 64 && job.installer.sha256.chars().all(|c| matches!(c, '0'..='9' | 'a'..='f'));
    let valid = job.provider == PROVIDER
        && plain(&job.id, 64, "-")
        && plain(&job.version, 64, "._+-")
        && plain(&job.installer.file_name, 128, "._+-~ ()")
        && sha_ok
        && (1..=MAX_INSTALLER_BYTES).contains(&job.installer.size_bytes)
        && rule.kinds.contains(&job.installer.kind);
    if valid { Ok(Some(job)) } else { Err(BAD_ANSWER.to_string()) }
}

pub enum Claim {
    /// Do nothing now; ask again next cycle.
    Wait,
    Go { customer_id: Secret, provisioning_token: Option<Secret> },
}

impl std::fmt::Debug for Claim {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(match self {
            Claim::Wait => "Claim::Wait",
            Claim::Go { .. } => "Claim::Go([redacted])",
        })
    }
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct RawClaim {
    state: String,
    #[serde(default)]
    customer_id: Option<Secret>,
    #[serde(default)]
    provisioning_token: Option<Secret>,
}

/// Takes the answer's text by value and overwrites it once read. The errors never carry the text.
pub fn parse_claim(status: u16, body: String) -> Result<Claim, String> {
    if status != 200 {
        return Err(format!("{BAD_ANSWER} (HTTP {status})"));
    }
    let mut bytes = body.into_bytes();
    let parsed: Result<RawClaim, _> = serde_json::from_slice(&bytes);
    wipe(&mut bytes);
    let raw = parsed.map_err(|_| BAD_ANSWER.to_string())?;
    match (raw.state.as_str(), raw.customer_id, raw.provisioning_token) {
        ("wait", None, None) => Ok(Claim::Wait),
        ("go", Some(customer_id), token) => {
            let id_ok = (8..=128).contains(&customer_id.expose().len())
                && customer_id.expose().chars().all(|c| c.is_ascii_alphanumeric() || c == '-');
            let token_ok = token.as_ref().is_none_or(|t| (4..=256).contains(&t.expose().len()) && t.expose().chars().all(|c| c.is_ascii_alphanumeric() || "._-".contains(c)));
            if id_ok && token_ok { Ok(Claim::Go { customer_id, provisioning_token: token }) } else { Err(BAD_ANSWER.to_string()) }
        }
        _ => Err(BAD_ANSWER.to_string()),
    }
}

// -------------------------------------------------------------------------------------------------
// Pre-checks: pure decisions
// -------------------------------------------------------------------------------------------------

/// What one platform supports. Data, so a change is one line here and a test, in all three agents.
pub struct SupportRule {
    pub platform: PlatformKind,
    pub architectures: &'static [Architecture],
    /// The lowest `os_version`, compared number by number (`10.0.14393` is the third number, the build).
    /// Empty: no floor here (the server picks by distribution).
    pub min_version: &'static [u32],
    pub kinds: &'static [InstallerKind],
}

/// shortcut: the macOS floor (11) and the arm64 entries for macOS and Linux are the vendor's published
/// support as understood when this was written, and were not checked against a sensor; widen or narrow them
/// here once IT has tested on real devices.
pub const SUPPORT: &[SupportRule] = &[
    SupportRule { platform: PlatformKind::Windows, architectures: &[Architecture::X64], min_version: &[10, 0, 14393], kinds: &[InstallerKind::Exe] },
    SupportRule { platform: PlatformKind::Macos, architectures: &[Architecture::X64, Architecture::Arm64], min_version: &[11], kinds: &[InstallerKind::Pkg] },
    SupportRule { platform: PlatformKind::Linux, architectures: &[Architecture::X64, Architecture::Arm64], min_version: &[], kinds: &[InstallerKind::Deb, InstallerKind::Rpm] },
];

fn rule_for(platform: PlatformKind) -> Option<&'static SupportRule> {
    SUPPORT.iter().find(|rule| rule.platform == platform)
}

fn version_numbers(version: &str) -> Option<Vec<u32>> {
    version.trim().split('.').map(|part| part.parse::<u32>().ok()).collect()
}

/// `Err(reason)` when this OS or architecture is not supported. An unreadable version is not supported.
pub fn check_support(facts: &Facts) -> Result<(), Reason> {
    let rule = rule_for(facts.platform).ok_or(Reason::UnsupportedOs)?;
    if !rule.min_version.is_empty() {
        let version = version_numbers(&facts.os_version).ok_or(Reason::UnsupportedOs)?;
        let width = rule.min_version.len();
        let mut padded = version;
        padded.resize(width.max(padded.len()), 0);
        if padded[..width] < *rule.min_version {
            return Err(Reason::UnsupportedOs);
        }
    }
    if rule.architectures.contains(&facts.architecture) { Ok(()) } else { Err(Reason::UnsupportedArchitecture) }
}

/// What the installer needs free: three times its size (download, unpack, install) and 500 MB.
pub fn disk_needed(installer_bytes: u64) -> u64 {
    installer_bytes.saturating_mul(3).saturating_add(DISK_EXTRA_BYTES)
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Verdict {
    Go,
    /// Reported as `prechecks_failed`, with this reason and these words.
    Fail(Reason, String),
    /// In a call or presenting: nothing is sent, it is not a failure; ask again next cycle.
    Busy,
}

/// All the pre-checks, in order: OS and architecture, disk, another active security agent, then busy.
pub fn decide(facts: &Facts, installer_bytes: u64, free_disk: u64, conflicting: Option<&str>, busy: bool) -> Verdict {
    if let Err(reason) = check_support(facts) {
        let text = match reason {
            Reason::UnsupportedArchitecture => format!("architecture {:?} is not supported", facts.architecture),
            _ => format!("operating system version {} is not supported", facts.os_version),
        };
        return Verdict::Fail(reason, text);
    }
    let needed = disk_needed(installer_bytes);
    if free_disk < needed {
        return Verdict::Fail(Reason::LowDisk, format!("{} MB free, {} MB needed", free_disk / MB, needed / MB));
    }
    if let Some(name) = conflicting {
        return Verdict::Fail(Reason::ConflictingAgent, format!("another security agent is active: {name}"));
    }
    if busy { Verdict::Busy } else { Verdict::Go }
}

// -------------------------------------------------------------------------------------------------
// What a platform and the network provide
// -------------------------------------------------------------------------------------------------

/// What this device's own security agent check says about the expected provider.
#[allow(dead_code)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum AgentStatus {
    Ok,
    Stopped,
    Missing,
    Degraded,
    Unknown,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Outcome {
    Installed,
    /// Installed, and the platform says a restart is needed to finish.
    InstalledRestartRequired,
    /// The installer ended with an error (the code, when it has one).
    Failed(Option<i32>),
    TimedOut,
}

/// What running the installer produced. `output` is the installer's own text, raw: the core scrubs it.
pub struct InstallRun {
    pub outcome: Outcome,
    pub output: String,
}

pub trait Platform {
    fn facts(&self) -> Facts;
    /// The check for [`PROVIDER`] from this device's own security agent check.
    fn agent_status(&self) -> AgentStatus;
    /// The name of any OTHER security provider that check found active, if one is. A passive built-in one is fine.
    fn conflicting_agent(&self) -> Option<String>;
    fn free_disk_bytes(&self) -> Result<u64, String>;
    /// In a call or presenting (the detection the restart prompts use).
    fn busy(&self) -> bool;
    /// A new, empty file in a folder only administrators can write, named by the platform (never by the server).
    fn new_download_file(&self, extension: &str) -> Result<PathBuf, String>;
    /// Whether the downloaded file carries the vendor's own signature (Windows: Authenticode signed by CrowdStrike, Inc.;
    /// macOS: `pkgutil --check-signature` with CrowdStrike's Team ID). The SHA-256 only says the file is the one the server
    /// listed; this says CrowdStrike made it, so a server pointed at another source cannot make the fleet run its file.
    /// `Err` carries a plain reason and nothing is run.
    fn check_installer_signature(&self, installer: &Path) -> Result<(), String>;
    /// Whether the server's own signature over [`signed_text`] is good, for a platform that has no vendor signature to
    /// check (Linux `.deb`: CrowdStrike's own tooling imports a key for rpm only). Windows and macOS check the vendor's
    /// signature instead, so the default accepts. `Err` carries a plain reason and nothing is run.
    fn check_server_signature(&self, _job: &Job) -> Result<(), String> {
        Ok(())
    }
    /// Runs the installer silently with both secrets as arguments, for at most `timeout`, and captures its text.
    fn run_installer(&self, installer: &Path, customer_id: &Secret, provisioning_token: Option<&Secret>, timeout: Duration) -> InstallRun;
    /// After a successful install: hand the "restart needed" to the restart policy.
    fn note_restart_needed(&self);
    /// After a successful install: drop the hour cache of the security agent check and send that report now.
    fn refresh_security_report(&self);
    fn log(&self, line: &str);
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Verb {
    Next,
    Claim,
    Installer,
    Report,
}

impl Verb {
    /// The last part of `/api/security-agent-install/<word>`.
    pub fn word(self) -> &'static str {
        match self {
            Self::Next => "next",
            Self::Claim => "claim",
            Self::Installer => "installer",
            Self::Report => "report",
        }
    }
}

pub struct Reply {
    pub status: u16,
    pub body: String,
}

/// POSTs with the agent's own identity. Must never log a body. `post` reads at most [`MAX_REPLY_BYTES`].
pub trait Http {
    fn post(&self, verb: Verb, body: &str) -> Result<Reply, String>;
    /// Writes the answer into the existing file `dest`, at most `max_bytes`; an error when it is more or the
    /// status is not a success.
    fn download(&self, verb: Verb, body: &str, dest: &Path, max_bytes: u64) -> Result<(), String>;
}

// -------------------------------------------------------------------------------------------------
// The step order
// -------------------------------------------------------------------------------------------------

/// How a cycle ended, for the log and the tests.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Cycle {
    /// The gate was closed: no request was made.
    NotMissing,
    NoJob,
    Busy,
    PrechecksFailed(Reason),
    Waited,
    Installed { restart_required: bool },
    Failed(Reason),
    /// Something unexpected (an odd answer, an error): nothing ran.
    Stopped(String),
}

/// Deletes the downloaded installer when it goes out of scope, whatever happens.
struct Downloaded(PathBuf);

impl Drop for Downloaded {
    fn drop(&mut self) {
        for attempt in 0..5 {
            match std::fs::remove_file(&self.0) {
                Ok(()) => return,
                Err(err) if err.kind() == std::io::ErrorKind::NotFound => return,
                // A program that just ended can hold its file for a moment.
                Err(_) if attempt < 4 => std::thread::sleep(Duration::from_millis(500)),
                Err(_) => {}
            }
        }
    }
}

fn sha256_of(path: &Path) -> std::io::Result<String> {
    let mut file = std::fs::File::open(path)?;
    let mut hasher = Sha256::new();
    let mut buffer = vec![0u8; 64 * 1024];
    loop {
        let read = file.read(&mut buffer)?;
        if read == 0 {
            break;
        }
        hasher.update(&buffer[..read]);
    }
    Ok(hasher.finalize().iter().map(|b| format!("{b:02x}")).collect())
}

fn say(platform: &dyn Platform, text: &str, secrets: &[&Secret]) {
    platform.log(&format!("security agent install: {}", scrub(text, secrets)));
}

/// Tells the server how it ended. One try: a report that is lost leaves the job for the server's own timeout.
#[allow(clippy::too_many_arguments)]
fn report(
    platform: &dyn Platform,
    http: &dyn Http,
    serial: &str,
    job_id: &str,
    status: ReportStatus,
    reason: Option<Reason>,
    error: Option<&str>,
    restart_required: bool,
    secrets: &[&Secret],
) -> bool {
    let error = error.and_then(|text| clean_error(text, secrets));
    let body = ReportRequest { serial_number: serial, job_id, status, reason, error: error.as_deref(), restart_required };
    let sent = serde_json::to_string(&body).map_err(|e| e.to_string()).and_then(|json| http.post(Verb::Report, &json));
    match sent {
        Ok(reply) if (200..300).contains(&reply.status) => true,
        Ok(reply) => {
            say(platform, &format!("the report was refused (HTTP {})", reply.status), secrets);
            false
        }
        Err(err) => {
            say(platform, &format!("the report could not be sent: {err}"), secrets);
            false
        }
    }
}

/// One pass. Called once per check-in cycle. Never panics out and never installs unless every step before it
/// agreed; see the module header for the order.
pub fn run_cycle(platform: &dyn Platform, http: &dyn Http, serial: &str) -> Cycle {
    if platform.agent_status() != AgentStatus::Missing {
        return Cycle::NotMissing;
    }
    let facts = platform.facts();

    // 2. Is there a job?
    let asked = serde_json::to_string(&NextRequest { serial_number: serial, facts: &facts })
        .map_err(|e| e.to_string())
        .and_then(|json| http.post(Verb::Next, &json))
        .and_then(|reply| parse_next(reply.status, &reply.body, facts.platform));
    let job = match asked {
        Ok(Some(job)) => job,
        Ok(None) => return Cycle::NoJob,
        Err(err) => {
            say(platform, &format!("asking for a job failed: {err}"), &[]);
            return Cycle::Stopped(err);
        }
    };
    say(platform, &format!("job {} for version {}", job.id, job.version), &[]);

    // 3. Pre-checks, all before the claim.
    let free_disk = match platform.free_disk_bytes() {
        Ok(bytes) => bytes,
        Err(err) => {
            say(platform, &format!("free disk space could not be read, so nothing was done: {err}"), &[]);
            return Cycle::Stopped(err);
        }
    };
    match decide(&facts, job.installer.size_bytes, free_disk, platform.conflicting_agent().as_deref(), platform.busy()) {
        Verdict::Busy => {
            say(platform, "somebody is in a call or presenting; trying again next cycle", &[]);
            return Cycle::Busy;
        }
        Verdict::Fail(reason, text) => {
            say(platform, &format!("pre-check failed ({reason:?}): {text}"), &[]);
            report(platform, http, serial, &job.id, ReportStatus::PrechecksFailed, Some(reason), Some(&text), false, &[]);
            return Cycle::PrechecksFailed(reason);
        }
        Verdict::Go => {}
    }

    // 4. Claim.
    let job_body = match serde_json::to_string(&JobRequest { serial_number: serial, job_id: &job.id }) {
        Ok(body) => body,
        Err(err) => return Cycle::Stopped(err.to_string()),
    };
    let claim = match http.post(Verb::Claim, &job_body).and_then(|reply| parse_claim(reply.status, reply.body)) {
        Ok(claim) => claim,
        Err(err) => {
            say(platform, &format!("the claim failed: {err}"), &[]);
            return Cycle::Stopped(err);
        }
    };
    let (customer_id, token) = match claim {
        Claim::Wait => {
            say(platform, "the server said wait; asking again next cycle", &[]);
            return Cycle::Waited;
        }
        Claim::Go { customer_id, provisioning_token } => (customer_id, provisioning_token),
    };
    let secrets: Vec<&Secret> = std::iter::once(&customer_id).chain(token.as_ref()).collect();
    let fail = |reason: Reason, text: &str| -> Cycle {
        say(platform, &format!("failed ({reason:?}): {text}"), &secrets);
        report(platform, http, serial, &job.id, ReportStatus::Failed, Some(reason), Some(text), false, &secrets);
        Cycle::Failed(reason)
    };

    // 5. Download, then hash it ourselves.
    let path = match platform.new_download_file(job.installer.kind.extension()) {
        Ok(path) => path,
        Err(err) => return fail(Reason::DownloadFailed, &format!("no place to save the installer: {err}")),
    };
    let file = Downloaded(path);
    if let Err(err) = http.download(Verb::Installer, &job_body, &file.0, job.installer.size_bytes.min(MAX_INSTALLER_BYTES)) {
        return fail(Reason::DownloadFailed, &format!("the download failed: {err}"));
    }
    match sha256_of(&file.0) {
        Ok(hash) if hash == job.installer.sha256 => {}
        Ok(_) => {
            // Deleted now, not only at the end, so it is gone before anything else can happen.
            drop(file);
            return fail(Reason::HashMismatch, "the downloaded installer did not match the expected checksum");
        }
        Err(err) => return fail(Reason::DownloadFailed, &format!("the installer could not be read back: {err}")),
    }

    // The server's signature over the hash, for a platform that needs it (see `check_server_signature`).
    if let Err(err) = platform.check_server_signature(&job) {
        drop(file);
        return fail(Reason::SignatureInvalid, &format!("the server's signature on the installer was not accepted: {err}"));
    }

    // The vendor's own signature, checked on the file that was hashed and is about to run, before anything runs it.
    if let Err(err) = platform.check_installer_signature(&file.0) {
        drop(file);
        return fail(Reason::SignatureInvalid, &format!("the installer's signature was not accepted: {err}"));
    }

    // 6. Install, report, refresh.
    say(platform, "the installer matches its checksum and its signature; running it", &[]);
    let run = platform.run_installer(&file.0, &customer_id, token.as_ref(), INSTALLER_TIMEOUT);
    drop(file);
    let words = |prefix: String| format!("{prefix}{}", run.output);
    let result = match run.outcome {
        Outcome::Installed | Outcome::InstalledRestartRequired => {
            let restart = run.outcome == Outcome::InstalledRestartRequired;
            say(platform, &format!("installed{}", if restart { " (a restart is needed)" } else { "" }), &secrets);
            // The values are done with: overwritten before the network is used again.
            let sent = report(platform, http, serial, &job.id, ReportStatus::Installed, None, None, restart, &secrets);
            drop(secrets);
            drop((customer_id, token));
            if restart {
                platform.note_restart_needed();
            }
            if !sent {
                say(platform, "the installed report was not accepted", &[]);
            }
            platform.refresh_security_report();
            return Cycle::Installed { restart_required: restart };
        }
        Outcome::TimedOut => fail(Reason::InstallerTimeout, &words("the installer did not finish in time. ".to_string())),
        Outcome::Failed(code) => fail(
            Reason::InstallFailed,
            &words(match code {
                Some(code) => format!("exit code {code}: "),
                None => "the installer could not be started: ".to_string(),
            }),
        ),
    };
    result
}

/// The `--diagnose-security-install` text: what this device is, what each pre-check says, and what would be
/// done, without calling the server. A sample installer size stands in for a job's.
pub fn describe(platform: &dyn Platform) -> String {
    let facts = platform.facts();
    let status = platform.agent_status();
    let free = platform.free_disk_bytes();
    let conflicting = platform.conflicting_agent();
    let busy = platform.busy();
    let mut out = String::from("Security agent install diagnosis (read-only; nothing is sent)\n");
    out.push_str(&format!("  facts: {}\n", serde_json::to_string(&facts).unwrap_or_default()));
    out.push_str(&format!("  support: {:?}\n", check_support(&facts)));
    out.push_str(&format!("  {PROVIDER} check says: {status:?}\n"));
    out.push_str(&format!("  free disk: {}\n", free.as_ref().map(|b| format!("{} MB", b / MB)).unwrap_or_else(|e| format!("unreadable ({e})"))));
    out.push_str(&format!("  disk needed for a {} MB installer: {} MB (3 x size + 500 MB)\n", SAMPLE_INSTALLER_BYTES / MB, disk_needed(SAMPLE_INSTALLER_BYTES) / MB));
    out.push_str(&format!("  other security agent active: {conflicting:?}\n  in a call or presenting: {busy}\n"));
    let plan = if status != AgentStatus::Missing {
        "ask the server for nothing: it only asks when the provider is missing".to_string()
    } else if let Err(err) = free {
        format!("stop: free disk could not be read ({err})")
    } else {
        let verdict = decide(&facts, SAMPLE_INSTALLER_BYTES, free.unwrap_or(0), conflicting.as_deref(), busy);
        format!(
            "ask the server for a job; if one comes, the pre-checks say {verdict:?}. Go: claim, download, check the checksum, install, report, send a fresh security agent report. Fail: report prechecks_failed. Busy: nothing, try next cycle"
        )
    };
    out.push_str(&format!("  would do: {plan}\n"));
    crate::security_agents::redact(&out)
}

// -------------------------------------------------------------------------------------------------
// Tests, with a fake platform and a fake network. The same tests run in all three agents.
// -------------------------------------------------------------------------------------------------

#[cfg(test)]
mod tests {
    use super::*;
    use std::cell::RefCell;

    const CID: &str = "0123456789ABCDEF0123456789ABCDEF-7A";
    const TOKEN: &str = "tok3nSecretValue99";
    const GOOD_BYTES: &[u8] = b"pretend installer";

    fn sha(bytes: &[u8]) -> String {
        Sha256::digest(bytes).iter().map(|b| format!("{b:02x}")).collect()
    }

    fn windows_facts() -> Facts {
        Facts {
            platform: PlatformKind::Windows,
            architecture: Architecture::X64,
            os_name: "Windows 11 Pro".into(),
            os_version: "10.0.22631".into(),
            distro_id: None,
            distro_version: None,
            kernel: None,
            package_format: None,
        }
    }

    struct FakePlatform {
        facts: Facts,
        status: AgentStatus,
        free: Result<u64, String>,
        conflict: Option<String>,
        busy: bool,
        run: RefCell<Option<InstallRun>>,
        echo_arguments: bool,
        ran: RefCell<u32>,
        logs: RefCell<Vec<String>>,
        files: RefCell<Vec<PathBuf>>,
        restart_noted: RefCell<bool>,
        refreshed: RefCell<bool>,
        signature: Result<(), String>,
        server_signature: Result<(), String>,
    }

    impl FakePlatform {
        fn new() -> Self {
            Self {
                facts: windows_facts(),
                status: AgentStatus::Missing,
                free: Ok(10 * 1024 * MB),
                conflict: None,
                busy: false,
                run: RefCell::new(Some(InstallRun { outcome: Outcome::Installed, output: "done".into() })),
                echo_arguments: false,
                ran: RefCell::new(0),
                logs: RefCell::new(vec![]),
                files: RefCell::new(vec![]),
                restart_noted: RefCell::new(false),
                refreshed: RefCell::new(false),
                signature: Ok(()),
                server_signature: Ok(()),
            }
        }
    }

    impl Platform for FakePlatform {
        fn facts(&self) -> Facts {
            self.facts.clone()
        }
        fn agent_status(&self) -> AgentStatus {
            self.status
        }
        fn conflicting_agent(&self) -> Option<String> {
            self.conflict.clone()
        }
        fn free_disk_bytes(&self) -> Result<u64, String> {
            self.free.clone()
        }
        fn busy(&self) -> bool {
            self.busy
        }
        fn new_download_file(&self, extension: &str) -> Result<PathBuf, String> {
            static COUNTER: std::sync::atomic::AtomicU32 = std::sync::atomic::AtomicU32::new(0);
            let n = COUNTER.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
            let path = std::env::temp_dir().join(format!("kintsugi-install-test-{}-{n}.{extension}", std::process::id()));
            std::fs::write(&path, b"").map_err(|e| e.to_string())?;
            self.files.borrow_mut().push(path.clone());
            Ok(path)
        }
        fn check_installer_signature(&self, _installer: &Path) -> Result<(), String> {
            self.signature.clone()
        }
        fn check_server_signature(&self, _job: &Job) -> Result<(), String> {
            self.server_signature.clone()
        }
        fn run_installer(&self, _installer: &Path, customer_id: &Secret, token: Option<&Secret>, _timeout: Duration) -> InstallRun {
            *self.ran.borrow_mut() += 1;
            let mut run = self.run.borrow_mut().take().expect("the installer ran twice");
            if self.echo_arguments {
                // A fake installer that prints its own arguments, as a noisy real one might.
                run.output = format!("installer.exe /install /quiet /norestart CID={} ProvToken={} (lower: {})", customer_id.expose(), token.map(Secret::expose).unwrap_or(""), customer_id.expose().to_lowercase());
            }
            run
        }
        fn note_restart_needed(&self) {
            *self.restart_noted.borrow_mut() = true;
        }
        fn refresh_security_report(&self) {
            *self.refreshed.borrow_mut() = true;
        }
        fn log(&self, line: &str) {
            self.logs.borrow_mut().push(line.to_string());
        }
    }

    /// Answers from a script and keeps everything it was asked.
    struct FakeHttp {
        next: Result<Reply, String>,
        claim: Result<Reply, String>,
        installer_bytes: Vec<u8>,
        sent: RefCell<Vec<(Verb, String)>>,
    }

    fn reply(status: u16, body: &str) -> Result<Reply, String> {
        Ok(Reply { status, body: body.to_string() })
    }

    fn job_json(bytes: &[u8], size: u64) -> String {
        format!(
            r#"{{"job":{{"id":"11111111-2222-3333-4444-555555555555","provider":"crowdstrike_falcon","version":"7.18.17106","installer":{{"file_name":"sensor.exe","sha256":"{}","size_bytes":{size},"kind":"exe"}}}}}}"#,
            sha(bytes)
        )
    }

    fn go_json() -> String {
        format!(r#"{{"state":"go","customer_id":"{CID}","provisioning_token":"{TOKEN}"}}"#)
    }

    impl FakeHttp {
        fn new() -> Self {
            Self {
                next: reply(200, &job_json(GOOD_BYTES, GOOD_BYTES.len() as u64)),
                claim: reply(200, &go_json()),
                installer_bytes: GOOD_BYTES.to_vec(),
                sent: RefCell::new(vec![]),
            }
        }
        fn verbs(&self) -> Vec<Verb> {
            self.sent.borrow().iter().map(|(v, _)| *v).collect()
        }
        fn report_body(&self) -> serde_json::Value {
            let sent = self.sent.borrow();
            let (_, body) = sent.iter().find(|(v, _)| *v == Verb::Report).expect("no report was sent");
            serde_json::from_str(body).unwrap()
        }
    }

    impl Http for FakeHttp {
        fn post(&self, verb: Verb, body: &str) -> Result<Reply, String> {
            self.sent.borrow_mut().push((verb, body.to_string()));
            let scripted = match verb {
                Verb::Next => &self.next,
                Verb::Claim => &self.claim,
                Verb::Report => return reply(204, ""),
                Verb::Installer => panic!("the installer is downloaded, not posted"),
            };
            scripted.as_ref().map(|r| Reply { status: r.status, body: r.body.clone() }).map_err(Clone::clone)
        }
        fn download(&self, verb: Verb, body: &str, dest: &Path, _max: u64) -> Result<(), String> {
            self.sent.borrow_mut().push((verb, body.to_string()));
            std::fs::write(dest, &self.installer_bytes).map_err(|e| e.to_string())
        }
    }

    fn cycle(platform: &FakePlatform, http: &FakeHttp) -> Cycle {
        run_cycle(platform, http, "SERIAL-1")
    }

    #[test]
    fn the_happy_path_runs_every_step_in_order_and_refreshes_the_report() {
        let (platform, http) = (FakePlatform::new(), FakeHttp::new());
        assert_eq!(cycle(&platform, &http), Cycle::Installed { restart_required: false });
        assert_eq!(http.verbs(), vec![Verb::Next, Verb::Claim, Verb::Installer, Verb::Report]);
        let report = http.report_body();
        assert_eq!(report["status"], "installed");
        assert_eq!(report["restart_required"], false);
        assert_eq!(report["serialNumber"], "SERIAL-1");
        assert!(*platform.refreshed.borrow());
        assert!(platform.files.borrow().iter().all(|f| !f.exists()), "the installer file is deleted");
    }

    #[test]
    fn a_checksum_mismatch_deletes_the_file_and_never_runs_the_installer() {
        let (platform, mut http) = (FakePlatform::new(), FakeHttp::new());
        http.installer_bytes = b"tampered".to_vec();
        assert_eq!(cycle(&platform, &http), Cycle::Failed(Reason::HashMismatch));
        assert_eq!(*platform.ran.borrow(), 0);
        assert!(platform.files.borrow().iter().all(|f| !f.exists()));
        let report = http.report_body();
        assert_eq!((report["status"].as_str(), report["reason"].as_str()), (Some("failed"), Some("hash_mismatch")));
        assert!(!*platform.refreshed.borrow());
    }

    #[test]
    fn a_file_without_the_vendors_signature_is_deleted_and_never_run() {
        let (mut platform, http) = (FakePlatform::new(), FakeHttp::new());
        platform.signature = Err("signed by somebody else".into());
        assert_eq!(cycle(&platform, &http), Cycle::Failed(Reason::SignatureInvalid));
        assert_eq!(*platform.ran.borrow(), 0);
        assert!(platform.files.borrow().iter().all(|f| !f.exists()));
        let report = http.report_body();
        assert_eq!((report["status"].as_str(), report["reason"].as_str()), (Some("failed"), Some("signature_invalid")));
        assert!(!*platform.refreshed.borrow());
    }

    #[test]
    fn a_file_the_server_did_not_sign_is_deleted_and_never_run() {
        let (mut platform, http) = (FakePlatform::new(), FakeHttp::new());
        platform.server_signature = Err("no signature".into());
        assert_eq!(cycle(&platform, &http), Cycle::Failed(Reason::SignatureInvalid));
        assert_eq!(*platform.ran.borrow(), 0);
        assert!(platform.files.borrow().iter().all(|f| !f.exists()));
        let report = http.report_body();
        assert_eq!((report["status"].as_str(), report["reason"].as_str()), (Some("failed"), Some("signature_invalid")));
    }

    #[test]
    fn the_signed_text_names_provider_version_kind_and_hash() {
        let job = Job {
            id: "j".into(),
            provider: "crowdstrike_falcon".into(),
            version: "7.18.17106".into(),
            installer: Installer { file_name: "x.deb".into(), sha256: "ab".repeat(32), size_bytes: 1, kind: InstallerKind::Deb, signature: None },
        };
        assert_eq!(signed_text(&job), format!("kintsugi-security-installer:v1:crowdstrike_falcon:7.18.17106:deb:{}", "ab".repeat(32)));
    }

    #[test]
    fn a_failed_pre_check_reports_and_never_claims() {
        let cases: Vec<(&str, Box<dyn Fn(&mut FakePlatform)>, Reason)> = vec![
            ("old os", Box::new(|p| p.facts.os_version = "6.1.7601".into()), Reason::UnsupportedOs),
            ("windows 8.1", Box::new(|p| p.facts.os_version = "6.3.9600".into()), Reason::UnsupportedOs),
            ("32-bit", Box::new(|p| p.facts.architecture = Architecture::X86), Reason::UnsupportedArchitecture),
            ("arm64", Box::new(|p| p.facts.architecture = Architecture::Arm64), Reason::UnsupportedArchitecture),
            ("low disk", Box::new(|p| p.free = Ok(400 * MB)), Reason::LowDisk),
            ("conflict", Box::new(|p| p.conflict = Some("other_edr".into())), Reason::ConflictingAgent),
        ];
        for (name, tweak, reason) in cases {
            let (mut platform, http) = (FakePlatform::new(), FakeHttp::new());
            tweak(&mut platform);
            assert_eq!(cycle(&platform, &http), Cycle::PrechecksFailed(reason), "{name}");
            assert_eq!(http.verbs(), vec![Verb::Next, Verb::Report], "{name}: no claim, no download");
            let report = http.report_body();
            assert_eq!(report["status"], "prechecks_failed", "{name}");
            assert_eq!(*platform.ran.borrow(), 0, "{name}");
        }
    }

    #[test]
    fn the_support_table_and_disk_rule() {
        let mut facts = windows_facts();
        assert_eq!(check_support(&facts), Ok(()));
        facts.os_version = "10.0.14393".into();
        assert_eq!(check_support(&facts), Ok(()), "build 14393 is the floor");
        facts.os_version = "10.0.10240".into();
        assert_eq!(check_support(&facts), Err(Reason::UnsupportedOs));
        facts.os_version = "garbage".into();
        assert_eq!(check_support(&facts), Err(Reason::UnsupportedOs), "unreadable is not supported");
        assert_eq!(disk_needed(100 * MB), 800 * MB);
        assert_eq!(decide(&windows_facts(), 100 * MB, 800 * MB, None, false), Verdict::Go);
        assert!(matches!(decide(&windows_facts(), 100 * MB, 800 * MB - 1, None, false), Verdict::Fail(Reason::LowDisk, _)));
    }

    #[test]
    fn busy_does_nothing_and_reports_nothing() {
        let (mut platform, http) = (FakePlatform::new(), FakeHttp::new());
        platform.busy = true;
        assert_eq!(cycle(&platform, &http), Cycle::Busy);
        assert_eq!(http.verbs(), vec![Verb::Next], "only the question; no claim and no report");
    }

    #[test]
    fn a_claim_that_says_wait_runs_nothing() {
        let (platform, mut http) = (FakePlatform::new(), FakeHttp::new());
        http.claim = reply(200, r#"{"state":"wait"}"#);
        assert_eq!(cycle(&platform, &http), Cycle::Waited);
        assert_eq!(http.verbs(), vec![Verb::Next, Verb::Claim]);
        assert_eq!(*platform.ran.borrow(), 0);
        assert!(platform.files.borrow().is_empty());
    }

    #[test]
    fn an_unexpected_server_answer_runs_nothing() {
        let bad_next = [
            (200, "not json".to_string()),
            (200, r#"{"job":null,"extra":1}"#.to_string()),
            (200, "{}".to_string()),
            (500, r#"{"job":null}"#.to_string()),
            (200, job_json(GOOD_BYTES, GOOD_BYTES.len() as u64).replace("crowdstrike_falcon", "other_vendor")),
            (200, job_json(GOOD_BYTES, GOOD_BYTES.len() as u64).replace(r#""kind":"exe""#, r#""kind":"deb""#)),
            (200, job_json(GOOD_BYTES, GOOD_BYTES.len() as u64).replace(&sha(GOOD_BYTES), "ABC")),
            (200, job_json(GOOD_BYTES, MAX_INSTALLER_BYTES + 1)),
            (200, job_json(GOOD_BYTES, 0)),
            (200, job_json(GOOD_BYTES, 5).replace(r#""kind":"exe""#, r#""kind":"exe","unexpected":true"#)),
        ];
        for (status, body) in bad_next {
            let (platform, mut http) = (FakePlatform::new(), FakeHttp::new());
            http.next = reply(status, &body);
            assert!(matches!(cycle(&platform, &http), Cycle::Stopped(_)), "{status} {body}");
            assert_eq!(http.verbs(), vec![Verb::Next]);
            assert_eq!(*platform.ran.borrow(), 0);
        }
        let bad_claim = [
            (200, r#"{"state":"maybe"}"#.to_string()),
            (200, r#"{"state":"go"}"#.to_string()),
            (200, format!(r#"{{"state":"go","customer_id":"{CID}","surprise":1}}"#)),
            (200, format!(r#"{{"state":"wait","customer_id":"{CID}"}}"#)),
            (200, r#"{"state":"go","customer_id":"has space and ; odd"}"#.to_string()),
            (429, go_json()),
        ];
        for (status, body) in bad_claim {
            let (platform, mut http) = (FakePlatform::new(), FakeHttp::new());
            http.claim = reply(status, &body);
            assert!(matches!(cycle(&platform, &http), Cycle::Stopped(_)), "{status} {body}");
            assert_eq!(*platform.ran.borrow(), 0);
            assert!(!http.verbs().contains(&Verb::Installer));
        }
        let (platform, mut http) = (FakePlatform::new(), FakeHttp::new());
        http.next = Err("connection reset".into());
        assert!(matches!(cycle(&platform, &http), Cycle::Stopped(_)));
    }

    #[test]
    fn stopped_degraded_unknown_and_ok_send_no_request_at_all() {
        for status in [AgentStatus::Stopped, AgentStatus::Degraded, AgentStatus::Unknown, AgentStatus::Ok] {
            let (mut platform, http) = (FakePlatform::new(), FakeHttp::new());
            platform.status = status;
            assert_eq!(cycle(&platform, &http), Cycle::NotMissing);
            assert!(http.sent.borrow().is_empty(), "{status:?}");
        }
    }

    #[test]
    fn an_installer_that_echoes_its_arguments_leaves_no_secret_in_the_log_or_the_error() {
        let (mut platform, http) = (FakePlatform::new(), FakeHttp::new());
        platform.echo_arguments = true;
        platform.run = RefCell::new(Some(InstallRun { outcome: Outcome::Failed(Some(1603)), output: String::new() }));
        assert_eq!(cycle(&platform, &http), Cycle::Failed(Reason::InstallFailed));
        let report = http.report_body();
        let error = report["error"].as_str().unwrap();
        assert!(error.contains("exit code 1603") && error.contains("[redacted]"), "{error}");
        let everything = format!("{} {}", platform.logs.borrow().join("\n"), http.sent.borrow().iter().filter(|(v, _)| *v == Verb::Report).map(|(_, b)| b.clone()).collect::<String>());
        for secret in [CID, TOKEN, &CID.to_lowercase(), &TOKEN.to_lowercase()] {
            // The message names no value: a failing assert must not print the secret it found.
            assert!(!everything.to_lowercase().contains(&secret.to_lowercase()), "a secret leaked into the log or the error");
        }
    }

    #[test]
    fn a_secret_prints_as_redacted_and_scrub_removes_it_in_any_letter_case() {
        let (id, token) = (Secret::new(CID.to_string()), Secret::new(TOKEN.to_string()));
        assert_eq!(format!("{id:?} {id} {token:?}"), "[redacted] [redacted] [redacted]");
        assert_eq!(format!("{:?}", Claim::Go { customer_id: Secret::new("x".into()), provisioning_token: None }), "Claim::Go([redacted])");
        let text = format!("a {} b {} c {} d", CID, TOKEN.to_uppercase(), TOKEN);
        let scrubbed = scrub(&text, &[&id, &token]);
        assert_eq!(scrubbed, "a [redacted] b [redacted] c [redacted] d");
        // A customer-id-shaped token is removed even if it is not the one we hold.
        assert!(!scrub("seen 00112233445566778899aabbccddeeff-01 here", &[]).contains("00112233"));
    }

    #[test]
    fn a_secret_is_zeroed_before_it_is_released() {
        let mut secret = Secret::new("abcdefgh".into());
        wipe(&mut secret.0);
        assert!(secret.0.iter().all(|b| *b == 0));
    }

    #[test]
    fn the_error_is_trimmed_to_the_end_of_the_installers_words() {
        let long = format!("{}{}", "x".repeat(5000), "the real problem");
        let error = clean_error(&long, &[]).unwrap();
        assert_eq!(error.chars().count(), MAX_ERROR_CHARS);
        assert!(error.ends_with("the real problem"));
        assert_eq!(clean_error("   \t ", &[]), None);
        assert_eq!(clean_error("a\u{0}b", &[]).as_deref(), Some("a b"));
    }

    #[test]
    fn exit_code_for_a_needed_restart_is_reported_and_handed_over() {
        let (platform, http) = (FakePlatform::new(), FakeHttp::new());
        *platform.run.borrow_mut() = Some(InstallRun { outcome: Outcome::InstalledRestartRequired, output: String::new() });
        assert_eq!(cycle(&platform, &http), Cycle::Installed { restart_required: true });
        let report = http.report_body();
        assert_eq!((report["status"].as_str(), report["restart_required"].as_bool()), (Some("installed"), Some(true)));
        assert!(*platform.restart_noted.borrow());
        assert!(*platform.refreshed.borrow());
    }

    #[test]
    fn a_timeout_is_reported_as_installer_timeout() {
        let (platform, http) = (FakePlatform::new(), FakeHttp::new());
        *platform.run.borrow_mut() = Some(InstallRun { outcome: Outcome::TimedOut, output: String::new() });
        assert_eq!(cycle(&platform, &http), Cycle::Failed(Reason::InstallerTimeout));
        assert_eq!(http.report_body()["reason"], "installer_timeout");
    }

    #[test]
    fn the_diagnostic_says_what_it_would_do_and_sends_nothing() {
        let mut platform = FakePlatform::new();
        let text = describe(&platform);
        assert!(text.contains("ask the server for a job") && text.contains("Go"), "{text}");
        platform.status = AgentStatus::Degraded;
        assert!(describe(&platform).contains("ask the server for nothing"));
    }

    #[test]
    fn the_request_bodies_have_the_documented_shape() {
        let (platform, http) = (FakePlatform::new(), FakeHttp::new());
        cycle(&platform, &http);
        let sent = http.sent.borrow();
        let next: serde_json::Value = serde_json::from_str(&sent[0].1).unwrap();
        assert_eq!(next["serialNumber"], "SERIAL-1");
        assert_eq!(next["facts"]["platform"], "windows");
        assert_eq!(next["facts"]["architecture"], "x64");
        assert!(next["facts"]["distro_id"].is_null());
        let claim: serde_json::Value = serde_json::from_str(&sent[1].1).unwrap();
        assert_eq!(claim["job_id"], "11111111-2222-3333-4444-555555555555");
    }
}
