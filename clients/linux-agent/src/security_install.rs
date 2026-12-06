//! Linux half of installing a missing security agent. The shared half, with the rules, the wire and the step
//! order, is `install_security_agent.rs` (the same file in all three agents); read its header first.
//!
//! What lives here: the facts of this host (os-release, `uname`, which package tools exist), free disk, which
//! other security agents the PR 7 check found, the download folder, and running the installer.
//!
//! **Off unless `security-agent-install-enabled` exists in the state directory** (`config::security_install_flag_path`).
//! The state directory is root-owned, so only root can switch it on, per host, while this is tested.
//!
//! The server picks the package (`deb` or `rpm`). This agent then runs, as root and in this order:
//! 1. the package manager: `apt-get install -y <file>` (`dpkg -i` only when there is no apt-get); `dnf`, `yum`,
//!    `zypper --non-interactive install`, or `rpm -ivh` when none of those exists. **Signature checks are never
//!    turned off**, but apt, dnf, yum and rpm check no signature on a *local file* by default, so before any of them runs
//!    the agent checks it itself: an rpm with `rpm -K` against CrowdStrike's own public keys, which this agent carries
//!    ([`CROWDSTRIKE_KEYS`]) and loads into a throw-away rpm database, never the host's; a deb against the server's signature
//!    over its SHA-256 ([`LinuxPlatform::check_server_signature`]), because CrowdStrike's own tooling imports a key for rpm only.
//! 2. `/opt/CrowdStrike/falconctl -s -f --cid=<id> [--provisioning-token=<token>]`
//! 3. `systemctl enable --now falcon-sensor` (or `service falcon-sensor start` when systemd is not there)
//! 4. `falconctl -g --rfm-state`: reduced functionality mode means the kernel is not really supported.
//!
//! The customer id and token are in the arguments of step 2 and nowhere else (a test proves it).
//!
//! **Three things the shared core has no hook for**, so they sit in [`LinuxHttp`] (a thin layer over the real one)
//! and the core stays byte-identical:
//! - `unsupported_distro` and `unsupported_kernel` before the claim: when `next` returns a job and this host fails
//!   them, the layer reports `prechecks_failed` itself and hands the core "no job".
//! - After the install, reduced functionality mode is reported as `failed` / `unsupported_kernel` (the layer
//!   rewrites the reason of the `install_failed` report; the core would say `install_failed`).
//!
//! **The kernel check is coarse.** The vendor's `falcon-kernel-check` is only used when it is already on this host
//! (it ships with the sensor, so on a clean host it usually is not). Without it, only a floor (kernel 3.10 or newer)
//! is checked. A kernel that passes the floor but is not on the vendor's list is found out later, by reduced
//! functionality mode.
//!
//! **Busy** is always `false`: this agent has no "in a call or presenting" detection on Linux (`presence` only knows
//! about a locked screen, per user session, which the root service cannot read). So the install never waits.
//! **Restart**: none is needed on Linux, so `note_restart_needed` does nothing.
//!
//! **Not verified**: no real sensor, package manager, or distro install has run this; the commands are the vendor's
//! documented ones.

use std::cell::Cell;
use std::ffi::CStr;
use std::io::Read;
use std::os::unix::fs::{DirBuilderExt, OpenOptionsExt, PermissionsExt};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::sync::mpsc;
use std::time::{Duration, Instant};

use reqwest::blocking::Client;

use crate::config::{self, Config};
use crate::install_security_agent::{
    self as core, AgentStatus, Architecture, Facts, Http, InstallRun, InstallerKind, Outcome, PlatformKind, Reason, Reply, Secret, Verb,
    MAX_REPLY_BYTES,
};
use crate::logging;
use crate::security_agents::{self, Entry, Status};

/// Distributions the sensor supports at all (os-release `ID`). The server also picks by distribution; this is a second
/// check on the host. A distro that is not here is `unsupported_distro`.
const DISTROS: &[&str] = &["ubuntu", "debian", "rhel", "centos", "rocky", "almalinux", "ol", "amzn", "sles"];
/// The lowest kernel this agent lets through without the vendor's checker (`major`, `minor`). Coarse on purpose.
const KERNEL_FLOOR: (u32, u32) = (3, 10);
/// Where tools are looked for. Fixed, not `$PATH`: this runs as root.
const TOOL_DIRS: &[&str] = &["/usr/local/sbin", "/usr/local/bin", "/usr/sbin", "/usr/bin", "/sbin", "/bin", "/opt/CrowdStrike"];
const FALCONCTL: &str = "/opt/CrowdStrike/falconctl";
const SERVICE: &str = "falcon-sensor";
const REQUEST_TIMEOUT: Duration = Duration::from_secs(30);
const DOWNLOAD_TIMEOUT: Duration = Duration::from_secs(20 * 60);
const KERNEL_CHECK_TIMEOUT: Duration = Duration::from_secs(60);
const SHORT_STEP_TIMEOUT: Duration = Duration::from_secs(120);

/// `rpm -K` says "digests signatures OK" only when a signature was checked against a key in the rpm database. "digests OK"
/// alone (unsigned, or the key is missing: NOKEY) is not enough. Older rpm prints "... gpg OK" instead.
fn rpm_signature_is_good(output: &str) -> bool {
    let lower = output.to_ascii_lowercase();
    !["nokey", "not ok", "missing", "bad"].iter().any(|bad| lower.contains(bad)) && (lower.contains("signatures ok") || lower.trim_end().ends_with("gpg ok") || lower.trim_end().ends_with("pgp ok"))
}

/// `rpm -K` against CrowdStrike's pinned keys only: they go into a new rpm database in a `0700` folder that is deleted
/// afterwards. Needs `rpm`; a host without it refuses (it could not install an rpm anyway, but `dnf` and `yum` can).
fn check_rpm_against_pinned_keys(installer: &Path) -> Result<(), String> {
    let Some(rpm) = find_tool("rpm") else {
        return Err("rpm is not installed, so the package's signature cannot be checked".to_string());
    };
    let base = config::security_install_dir();
    let nanos = std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map(|d| d.as_nanos()).unwrap_or(0);
    let scratch = base.join(format!("{DOWNLOAD_PREFIX}keys-{}-{nanos}", std::process::id()));
    std::fs::create_dir_all(&base).map_err(|e| format!("{}: {e}", base.display()))?;
    std::fs::DirBuilder::new().mode(0o700).create(&scratch).map_err(|e| format!("{}: {e}", scratch.display()))?;
    let result = rpm_check_in(&rpm, installer, &scratch);
    let _ = std::fs::remove_dir_all(&scratch);
    result
}

fn rpm_check_in(rpm: &str, installer: &Path, scratch: &Path) -> Result<(), String> {
    let dbpath = scratch.join("db");
    std::fs::DirBuilder::new().mode(0o700).create(&dbpath).map_err(|e| format!("{}: {e}", dbpath.display()))?;
    for (name, bytes) in CROWDSTRIKE_KEYS {
        let file = scratch.join(name);
        std::fs::write(&file, bytes).map_err(|e| format!("{}: {e}", file.display()))?;
        let args = vec!["--dbpath".to_string(), dbpath.display().to_string(), "--import".to_string(), file.display().to_string()];
        match run_within(rpm, &args, SHORT_STEP_TIMEOUT) {
            Ended::Done { code: Some(0), .. } => {}
            Ended::Done { text, .. } => return Err(format!("rpm could not load CrowdStrike's key {name} ({})", text.trim().replace('\n', "; "))),
            Ended::TimedOut => return Err("rpm did not finish loading CrowdStrike's keys".to_string()),
            Ended::NotStarted(why) => return Err(format!("rpm could not be started: {why}")),
        }
    }
    let args = vec!["--dbpath".to_string(), dbpath.display().to_string(), "-K".to_string(), installer.display().to_string()];
    match run_within(rpm, &args, SHORT_STEP_TIMEOUT) {
        Ended::Done { code: Some(0), text } if rpm_signature_is_good(&text) => Ok(()),
        Ended::Done { text, .. } => Err(format!("rpm did not report a good signature from CrowdStrike's keys ({})", text.trim().replace('\n', "; "))),
        Ended::TimedOut => Err("rpm did not finish checking the signature".to_string()),
        Ended::NotStarted(why) => Err(format!("rpm could not be started: {why}")),
    }
}

/// A deb is accepted only with the server's signature over [`core::signed_text`], from the pinned artifact-signing key.
fn deb_server_signature(identity: &crate::identity::AgentIdentity, job: &core::Job) -> Result<(), String> {
    let Some(signature) = job.installer.signature.as_deref() else {
        return Err("the server sent no signature for this package".to_string());
    };
    crate::identity::verify_artifact_signature(identity, &core::signed_text(job), signature).map_err(|e| format!("{e:#}"))
}

/// CrowdStrike's package-signing public keys, taken from CrowdStrike's own repositories (`falcon-installer`,
/// `pkg/installer/gpgkey.go`, and `ansible_collection_falcon`, `roles/falcon_install/files/`). A list, not one key: they
/// rotate about once a year, and a sensor older than 7.24 is signed with an older one. Each is pinned by SHA-256 in a test.
/// Current (created 2025-03-25, sensor 7.24 and later): fingerprint 40B4B3B82AC91F10CC41DCB4F94CFD1230A0847E.
/// Add the next key here when CrowdStrike publishes it, and keep the older ones for the sensors they signed.
const CROWDSTRIKE_KEYS: &[(&str, &[u8])] = &[
    ("falcon-sensor-2025.asc", include_bytes!("../keys/crowdstrike/falcon-sensor-2025.asc")),
    ("falcon-sensor-2024.asc", include_bytes!("../keys/crowdstrike/falcon-sensor-2024.asc")),
    ("falcon-sensor-2023.asc", include_bytes!("../keys/crowdstrike/falcon-sensor-2023.asc")),
    ("falcon-sensor-2021.asc", include_bytes!("../keys/crowdstrike/falcon-sensor-2021.asc")),
];
/// What is kept of the installer's text: its end, where it says what went wrong.
const MAX_OUTPUT_BYTES: usize = 64 * 1024;
const DOWNLOAD_PREFIX: &str = "security-install-";

// -------------------------------------------------------------------------------------------------
// Pure decisions (tested)
// -------------------------------------------------------------------------------------------------

/// `uname -m` to the wire's architecture word.
pub fn architecture_from_machine(machine: &str) -> Architecture {
    match machine.trim() {
        "x86_64" | "amd64" => Architecture::X64,
        "aarch64" | "arm64" => Architecture::Arm64,
        _ => Architecture::Other,
    }
}

/// `deb` when dpkg exists, else `rpm` when rpm exists, else none.
pub fn package_format(has_dpkg: bool, has_rpm: bool) -> Option<&'static str> {
    if has_dpkg {
        Some("deb")
    } else if has_rpm {
        Some("rpm")
    } else {
        None
    }
}

pub fn distro_allowed(id: Option<&str>) -> bool {
    id.is_some_and(|id| DISTROS.contains(&id.trim().to_ascii_lowercase().as_str()))
}

/// `Ok` when the kernel may be used. `vendor_check` is the exit state of `falcon-kernel-check` when it is on this host
/// (`Some(true)` passed), and `None` when it is not: then only the coarse floor applies.
pub fn kernel_decision(vendor_check: Option<bool>, release: &str) -> Result<(), String> {
    match vendor_check {
        Some(true) => Ok(()),
        Some(false) => Err(format!("the vendor's kernel check (falcon-kernel-check) rejected kernel {release}")),
        None => {
            let mut numbers = release.split(|c: char| !c.is_ascii_digit()).filter(|p| !p.is_empty()).map(|p| p.parse::<u32>().unwrap_or(0));
            match (numbers.next(), numbers.next()) {
                (Some(major), Some(minor)) if (major, minor) >= KERNEL_FLOOR => Ok(()),
                _ => Err(format!("kernel {release} is older than {}.{} or unreadable (coarse check only, falcon-kernel-check is not installed)", KERNEL_FLOOR.0, KERNEL_FLOOR.1)),
            }
        }
    }
}

/// The checks the core cannot make: distro, then kernel. `None` means this host passes.
pub fn extra_precheck(facts: &Facts, vendor_kernel_check: Option<bool>) -> Option<(Reason, String)> {
    if !distro_allowed(facts.distro_id.as_deref()) {
        return Some((Reason::UnsupportedDistro, format!("distribution {} is not supported", facts.distro_id.as_deref().unwrap_or("unknown"))));
    }
    kernel_decision(vendor_kernel_check, facts.kernel.as_deref().unwrap_or("")).err().map(|text| (Reason::UnsupportedKernel, text))
}

/// One command to run. `Debug` is not derived: `args` may hold a secret.
pub struct Step {
    pub label: &'static str,
    pub program: String,
    pub args: Vec<String>,
}

/// Everything that is run, in order. Build it with [`plan`].
pub struct Plan {
    pub package: Step,
    pub configure: Step,
    /// Tried in order until one works.
    pub start: Vec<Step>,
}

/// `find` answers the full path of a tool when it exists. `None` when no way to install this kind of file exists.
pub fn plan(kind: InstallerKind, file: &Path, customer_id: &str, token: Option<&str>, find: &dyn Fn(&str) -> Option<String>) -> Option<Plan> {
    let file = file.display().to_string();
    let step = |label, program: String, args: &[&str]| Step { label, program, args: args.iter().map(|a| a.to_string()).collect() };
    let package = match kind {
        InstallerKind::Deb => match (find("apt-get"), find("dpkg")) {
            // An absolute path, so apt reads it as a file and not a package name.
            (Some(apt), _) => Step { args: vec!["install".into(), "-y".into(), file], ..step("apt-get", apt, &[]) },
            (None, Some(dpkg)) => Step { args: vec!["-i".into(), file], ..step("dpkg", dpkg, &[]) },
            _ => return None,
        },
        InstallerKind::Rpm => {
            if let Some(dnf) = find("dnf") {
                Step { args: vec!["install".into(), "-y".into(), file], ..step("dnf", dnf, &[]) }
            } else if let Some(yum) = find("yum") {
                Step { args: vec!["install".into(), "-y".into(), file], ..step("yum", yum, &[]) }
            } else if let Some(zypper) = find("zypper") {
                Step { args: vec!["--non-interactive".into(), "install".into(), file], ..step("zypper", zypper, &[]) }
            } else if let Some(rpm) = find("rpm") {
                Step { args: vec!["-ivh".into(), file], ..step("rpm", rpm, &[]) }
            } else {
                return None;
            }
        }
        InstallerKind::Exe | InstallerKind::Pkg => return None,
    };
    let mut configure_args = vec!["-s".to_string(), "-f".to_string(), format!("--cid={customer_id}")];
    if let Some(token) = token {
        configure_args.push(format!("--provisioning-token={token}"));
    }
    let configure = Step { label: "falconctl", program: FALCONCTL.to_string(), args: configure_args };
    let mut start = Vec::new();
    if let Some(systemctl) = find("systemctl") {
        start.push(step("systemctl", systemctl, &["enable", "--now", SERVICE]));
    }
    if let Some(service) = find("service") {
        start.push(step("service", service, &[SERVICE, "start"]));
    }
    Some(Plan { package, configure, start })
}

/// Reads os-release text into `(id, version_id)`. Quotes around values are removed; `ID` is lower case.
pub fn parse_os_release(contents: &str) -> (Option<String>, Option<String>) {
    (
        crate::system_info::parse_os_release_key(contents, "ID").map(|id| id.to_ascii_lowercase()),
        crate::system_info::parse_os_release_key(contents, "VERSION_ID"),
    )
}

// -------------------------------------------------------------------------------------------------
// Looking at this host
// -------------------------------------------------------------------------------------------------

fn find_tool(name: &str) -> Option<String> {
    TOOL_DIRS.iter().map(|dir| Path::new(dir).join(name)).find(|path| path.is_file()).map(|path| path.display().to_string())
}

/// `(machine, release)` from `uname(2)`.
fn uname() -> (String, String) {
    // SAFETY: `utsname` is plain data; `uname` fills it and the fields are NUL terminated.
    unsafe {
        let mut info: libc::utsname = std::mem::zeroed();
        if libc::uname(&mut info) != 0 {
            return (String::new(), String::new());
        }
        (CStr::from_ptr(info.machine.as_ptr()).to_string_lossy().into_owned(), CStr::from_ptr(info.release.as_ptr()).to_string_lossy().into_owned())
    }
}

fn free_bytes(path: &Path) -> Result<u64, String> {
    let c_path = std::ffi::CString::new(path.as_os_str().as_encoded_bytes()).map_err(|e| e.to_string())?;
    // SAFETY: `statvfs` is plain data, filled by the call; `c_path` is a valid C string.
    unsafe {
        let mut info: libc::statvfs = std::mem::zeroed();
        if libc::statvfs(c_path.as_ptr(), &mut info) != 0 {
            return Err(format!("{}: {}", path.display(), std::io::Error::last_os_error()));
        }
        #[allow(clippy::unnecessary_cast)]
        Ok((info.f_bavail as u64).saturating_mul(info.f_frsize as u64))
    }
}

/// Exit state of the vendor's kernel checker: `None` when it is not on this host.
fn vendor_kernel_check() -> Option<bool> {
    let program = find_tool("falcon-kernel-check")?;
    Some(matches!(run_within(&program, &[], KERNEL_CHECK_TIMEOUT), Ended::Done { code: Some(0), .. }))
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
    entries.iter().find(|e| e.provider != core::PROVIDER && e.status == Status::Ok).map(|e| e.provider.clone())
}

// -------------------------------------------------------------------------------------------------
// Running commands
// -------------------------------------------------------------------------------------------------

enum Ended {
    Done { code: Option<i32>, text: String },
    TimedOut,
    NotStarted(String),
}

fn tail(mut text: String) -> String {
    let mut start = text.len().saturating_sub(MAX_OUTPUT_BYTES);
    while !text.is_char_boundary(start) {
        start += 1;
    }
    text.drain(..start);
    text
}

/// Runs a command with no terminal input and a clean language setting, captures its text (the end of it) and
/// stops it at `timeout`.
fn run_within(program: &str, args: &[String], timeout: Duration) -> Ended {
    let mut child = match Command::new(program)
        .args(args)
        .env("DEBIAN_FRONTEND", "noninteractive")
        .env("LC_ALL", "C")
        .env("LANG", "C")
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
    {
        Ok(child) => child,
        Err(err) => return Ended::NotStarted(err.to_string()),
    };
    let (sender, receiver) = mpsc::channel::<Vec<u8>>();
    for pipe in [child.stdout.take().map(|p| Box::new(p) as Box<dyn Read + Send>), child.stderr.take().map(|p| Box::new(p) as Box<dyn Read + Send>)].into_iter().flatten() {
        let sender = sender.clone();
        std::thread::spawn(move || {
            let mut pipe = pipe;
            let mut kept = Vec::new();
            let _ = (&mut pipe).take(1024 * 1024).read_to_end(&mut kept);
            let _ = std::io::copy(&mut pipe, &mut std::io::sink());
            let _ = sender.send(kept);
        });
    }
    drop(sender);
    let deadline = Instant::now() + timeout;
    let status = loop {
        match child.try_wait() {
            Ok(Some(status)) => break status,
            Ok(None) if Instant::now() >= deadline => {
                let _ = child.kill();
                let _ = child.wait();
                return Ended::TimedOut;
            }
            Ok(None) => std::thread::sleep(Duration::from_millis(200)),
            Err(err) => return Ended::NotStarted(err.to_string()),
        }
    };
    // A child that left a background process holding the pipe must not hold this up: wait a few seconds only.
    let mut text = String::new();
    while let Ok(bytes) = receiver.recv_timeout(Duration::from_secs(5)) {
        text.push_str(&String::from_utf8_lossy(&bytes));
    }
    Ended::Done { code: status.code(), text: tail(text) }
}

// -------------------------------------------------------------------------------------------------
// Platform
// -------------------------------------------------------------------------------------------------

pub struct LinuxPlatform<'a> {
    /// What the PR 7 check found, read once when this was made.
    entries: Vec<Entry>,
    /// Where to send the fresh report after an install. `None` in the offline diagnostic.
    report_to: Option<(&'a Client, &'a Config, &'a str)>,
    /// Set when the sensor started in reduced functionality mode: [`LinuxHttp`] then reports `unsupported_kernel`.
    reduced_functionality: Cell<bool>,
}

impl LinuxPlatform<'_> {
    /// The distro and kernel checks the core has no hook for.
    fn extra_precheck(&self) -> Option<(Reason, String)> {
        let facts = core::Platform::facts(self);
        // The vendor's checker only runs for a host whose distro passed.
        let vendor = if distro_allowed(facts.distro_id.as_deref()) { vendor_kernel_check() } else { None };
        extra_precheck(&facts, vendor)
    }
}

impl core::Platform for LinuxPlatform<'_> {
    fn facts(&self) -> Facts {
        let (machine, release) = uname();
        let (distro_id, distro_version) = crate::system_info::os_release_identity();
        Facts {
            platform: PlatformKind::Linux,
            architecture: architecture_from_machine(&machine),
            os_name: crate::system_info::operating_system().unwrap_or_else(|_| "Linux".to_string()),
            os_version: distro_version.clone().unwrap_or_default(),
            distro_id,
            distro_version,
            kernel: Some(release).filter(|r| !r.is_empty()),
            package_format: package_format(find_tool("dpkg").is_some(), find_tool("rpm").is_some()).map(str::to_string),
        }
    }

    fn agent_status(&self) -> AgentStatus {
        status_from(&self.entries)
    }

    fn conflicting_agent(&self) -> Option<String> {
        conflicting_from(&self.entries)
    }

    /// The smaller of the free space where the installer is kept and on `/opt`, where the sensor goes.
    fn free_disk_bytes(&self) -> Result<u64, String> {
        let dir = config::security_install_dir();
        let here = free_bytes(&if dir.exists() { dir } else { config::state_dir() })?;
        Ok(match free_bytes(Path::new("/opt")) {
            Ok(opt) => here.min(opt),
            Err(_) => here,
        })
    }

    /// No call or presentation detection exists in this agent on Linux, so this never holds the install back.
    fn busy(&self) -> bool {
        false
    }

    /// In a root-only directory (`0700`) under the state directory, so nobody can swap the file between the checksum and
    /// the run. A new file (`0600`) with a name made here and never taken from the server. Files a crashed run left
    /// behind are removed first.
    fn new_download_file(&self, extension: &str) -> Result<PathBuf, String> {
        let dir = config::security_install_dir();
        std::fs::create_dir_all(&dir).map_err(|e| format!("{}: {e}", dir.display()))?;
        std::fs::set_permissions(&dir, std::fs::Permissions::from_mode(0o700)).map_err(|e| format!("{}: {e}", dir.display()))?;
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

    /// apt, dnf, yum and rpm do not check the signature of a package given as a local file by default, so it is checked
    /// here, before any of them sees it. An rpm: `rpm -K` against [`CROWDSTRIKE_KEYS`], imported into a throw-away rpm
    /// database (`--dbpath`), so the host's own keys neither help nor get changed, and an rpm signed by anybody else is
    /// refused. A deb has no vendor signature to check (see [`Self::check_server_signature`]); its hash was already checked
    /// by the core, and the server's signature over that hash is checked next.
    fn check_installer_signature(&self, installer: &Path) -> Result<(), String> {
        match installer.extension().and_then(|e| e.to_str()) {
            Some("rpm") => check_rpm_against_pinned_keys(installer),
            Some("deb") => Ok(()),
            _ => Err("this is not a deb or rpm file".to_string()),
        }
    }

    /// A deb: CrowdStrike's own tooling imports a signing key for rpm only, so their debs carry no signature we can check.
    /// The server signs the SHA-256 it got from CrowdStrike's API with the artifact-signing key the agent pinned at
    /// enrollment (the way scripts and agent packages are signed), and the agent checks that signature here. A database
    /// edit or another server cannot produce it. An rpm is checked against CrowdStrike's keys instead, so this accepts.
    fn check_server_signature(&self, job: &core::Job) -> Result<(), String> {
        if job.installer.kind != core::InstallerKind::Deb {
            return Ok(());
        }
        let identity = crate::identity::load(&config::identity_dir()).ok_or("this agent has no enrolled identity to check the signature against")?;
        deb_server_signature(&identity, job)
    }

    fn run_installer(&self, installer: &Path, customer_id: &Secret, provisioning_token: Option<&Secret>, timeout: Duration) -> InstallRun {
        let failed = |code: Option<i32>, text: String| InstallRun { outcome: Outcome::Failed(code), output: text };
        let kind = match installer.extension().and_then(|e| e.to_str()) {
            Some("deb") => InstallerKind::Deb,
            Some("rpm") => InstallerKind::Rpm,
            _ => return failed(None, "this is not a deb or rpm file".to_string()),
        };
        let Some(plan) = plan(kind, installer, customer_id.expose(), provisioning_token.map(Secret::expose), &find_tool) else {
            return failed(None, "no package manager was found for this kind of package".to_string());
        };
        let deadline = Instant::now() + timeout;
        let left = || deadline.saturating_duration_since(Instant::now());
        let mut transcript = String::new();
        for step in [&plan.package, &plan.configure] {
            match run_within(&step.program, &step.args, left()) {
                Ended::Done { code: Some(0), text } => transcript.push_str(&format!("[{}] {text}\n", step.label)),
                Ended::Done { code, text } => return failed(code, format!("{} failed: {text}", step.label)),
                Ended::TimedOut => return InstallRun { outcome: Outcome::TimedOut, output: transcript },
                Ended::NotStarted(why) => return failed(None, format!("{} could not be started: {why}", step.label)),
            }
        }
        let mut started = false;
        for step in &plan.start {
            if let Ended::Done { code: Some(0), .. } = run_within(&step.program, &step.args, left().min(SHORT_STEP_TIMEOUT)) {
                started = true;
                break;
            }
        }
        if !started {
            return failed(None, "the sensor is installed and configured, but its service could not be started".to_string());
        }
        // A kernel the sensor does not support makes it start in reduced functionality mode.
        if let Ended::Done { text, .. } = run_within(FALCONCTL, &["-g".to_string(), "--rfm-state".to_string()], SHORT_STEP_TIMEOUT) {
            if crate::security_probe::parse_rfm(&text) == Some(true) {
                self.reduced_functionality.set(true);
                return failed(None, "the sensor started in reduced functionality mode (the kernel is not supported)".to_string());
            }
        }
        InstallRun { outcome: Outcome::Installed, output: transcript }
    }

    /// Nothing: installing the sensor on Linux needs no restart.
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

/// The real network, plus the two things the core has no hook for (see the module docs). Never logs a body: the
/// claim's answer carries the secrets.
struct LinuxHttp<'a> {
    client: &'a Client,
    config: &'a Config,
    platform: &'a LinuxPlatform<'a>,
}

impl LinuxHttp<'_> {
    fn request(&self, verb: Verb, body: &str, timeout: Duration) -> Result<reqwest::blocking::Response, String> {
        self.client
            .post(self.config.security_agent_install_url(verb.word()))
            .timeout(timeout)
            .header(reqwest::header::CONTENT_TYPE, "application/json")
            .body(body.to_string())
            .send()
            .map_err(|e| format!("the request could not be sent: {e}"))
    }

    fn raw_post(&self, verb: Verb, body: &str) -> Result<Reply, String> {
        let response = self.request(verb, body, REQUEST_TIMEOUT)?;
        let status = response.status().as_u16();
        let mut text = String::new();
        response.take(MAX_REPLY_BYTES as u64 + 1).read_to_string(&mut text).map_err(|_| "the answer could not be read".to_string())?;
        if text.len() > MAX_REPLY_BYTES {
            return Err("the answer was too large".to_string());
        }
        Ok(Reply { status, body: text })
    }
}

/// `{"job":{"id":..}}` with a plain id: that id. Anything else is left to the core to refuse.
fn job_id_of(reply: &Reply) -> Option<String> {
    let value: serde_json::Value = serde_json::from_str(&reply.body).ok()?;
    let id = value.get("job")?.get("id")?.as_str()?;
    (reply.status == 200 && !id.is_empty() && id.len() <= 64 && id.chars().all(|c| c.is_ascii_alphanumeric() || c == '-')).then(|| id.to_string())
}

/// The `install_failed` report of an install that ended in reduced functionality mode, as `unsupported_kernel`.
fn rewrite_report(body: &str) -> String {
    match serde_json::from_str::<serde_json::Value>(body) {
        Ok(mut value) if value["status"] == "failed" => {
            value["reason"] = serde_json::json!("unsupported_kernel");
            value.to_string()
        }
        _ => body.to_string(),
    }
}

impl Http for LinuxHttp<'_> {
    fn post(&self, verb: Verb, body: &str) -> Result<Reply, String> {
        if verb == Verb::Report && self.platform.reduced_functionality.get() {
            return self.raw_post(verb, &rewrite_report(body));
        }
        let reply = self.raw_post(verb, body)?;
        if verb == Verb::Next {
            if let (Some(job_id), Some((reason, text))) = (job_id_of(&reply), self.platform.extra_precheck().filter(|_| job_id_of(&reply).is_some())) {
                let serial = serde_json::from_str::<serde_json::Value>(body).ok().and_then(|v| v["serialNumber"].as_str().map(str::to_string)).unwrap_or_default();
                let report = serde_json::json!({
                    "serialNumber": serial, "job_id": job_id, "status": "prechecks_failed", "reason": reason, "error": text, "restart_required": false
                });
                logging::info(&format!("security agent install: pre-check failed ({reason:?}): {text}"));
                let _ = self.raw_post(Verb::Report, &report.to_string());
                return Ok(Reply { status: 200, body: "{\"job\":null}".to_string() });
            }
        }
        Ok(reply)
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

/// Whether this host has been switched on for it.
pub fn enabled() -> bool {
    config::security_install_flag_path().exists()
}

/// What the daemon calls after the security agent report, once per check-in. Does nothing unless the switch file
/// exists. Never fails and never panics out.
pub fn run(client: &Client, config: &Config, serial_number: &str) {
    if !enabled() {
        return;
    }
    let attempt = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let platform = LinuxPlatform { entries: security_agents::latest(client, config), report_to: Some((client, config, serial_number)), reduced_functionality: Cell::new(false) };
        let cycle = core::run_cycle(&platform, &LinuxHttp { client, config, platform: &platform }, serial_number);
        if cycle != core::Cycle::NotMissing {
            logging::info(&format!("security agent install: this cycle ended with {cycle:?}"));
        }
    }));
    if attempt.is_err() {
        logging::warn("the security agent install failed unexpectedly; the check-in goes on");
    }
}

/// `--diagnose-security-install`: the facts, each pre-check and what would be done. Offline: nothing is sent, and no
/// file is written. It may run `falcon-kernel-check` when that is on this host (read-only).
pub fn diagnose() -> String {
    let providers = security_agents::providers_with(Vec::new());
    let probe = crate::security_probe::probe();
    let entries = security_agents::check_all(&providers, &probe, security_agents::CHECK_BUDGET, "diagnose").into_iter().map(|(e, _)| e).collect();
    let platform = LinuxPlatform { entries, report_to: None, reduced_functionality: Cell::new(false) };
    let vendor = vendor_kernel_check();
    format!(
        "{}  distro and kernel (checked by this agent, not the shared core): {:?}\n  falcon-kernel-check: {}\n  switch file {}: {}\n  (the install runs only when that file exists)\n",
        core::describe(&platform),
        platform.extra_precheck().map(|(reason, text)| format!("{reason:?}: {text}")).map_or_else(|| "pass".to_string(), |x| x),
        match vendor {
            Some(true) => "present, passed",
            Some(false) => "present, rejected this kernel",
            None => "not installed (only the coarse kernel floor applies)",
        },
        config::security_install_flag_path().display(),
        if enabled() { "present" } else { "absent" }
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_a_checked_signature_makes_a_package_good() {
        assert!(rpm_signature_is_good("falcon.rpm: digests signatures OK\n"));
        assert!(rpm_signature_is_good("falcon.rpm: (sha1) dsa sha1 md5 gpg OK\n"));
        assert!(!rpm_signature_is_good("falcon.rpm: digests OK\n"));
        assert!(!rpm_signature_is_good("falcon.rpm: digests SIGNATURES NOT OK\n"));
        assert!(!rpm_signature_is_good("falcon.rpm: RSA sha256 (MISSING KEYS: NOKEY) digests signatures OK\n"));
    }

    #[test]
    fn a_deb_needs_the_servers_signature_over_its_own_hash() {
        use base64::Engine;
        use p256::ecdsa::signature::Signer;
        use p256::ecdsa::{Signature, SigningKey};
        use p256::pkcs8::EncodePublicKey;
        let key = SigningKey::from_bytes(&[0x21; 32].into()).unwrap();
        let identity = crate::identity::AgentIdentity {
            certificate_pem: String::new(),
            private_key_pem: String::new(),
            artifact_signing_public_key_pem: key.verifying_key().to_public_key_pem(Default::default()).unwrap(),
        };
        let mut job = core::Job {
            id: "j".into(),
            provider: "crowdstrike_falcon".into(),
            version: "7.18.17106".into(),
            installer: core::Installer { file_name: "x.deb".into(), sha256: "ab".repeat(32), size_bytes: 1, kind: InstallerKind::Deb, signature: None },
        };
        assert!(deb_server_signature(&identity, &job).is_err(), "no signature");
        let sign = |text: &str| {
            let signature: Signature = key.sign(text.as_bytes());
            base64::engine::general_purpose::STANDARD.encode(signature.to_der().as_bytes())
        };
        job.installer.signature = Some(sign(&core::signed_text(&job)));
        assert!(deb_server_signature(&identity, &job).is_ok());
        job.installer.sha256 = "cd".repeat(32);
        assert!(deb_server_signature(&identity, &job).is_err(), "a signature for another hash");
        job.installer.sha256 = "ab".repeat(32);
        job.version = "7.19.0".into();
        assert!(deb_server_signature(&identity, &job).is_err(), "a signature for another version");
    }

    #[test]
    fn the_pinned_crowdstrike_keys_are_the_ones_that_were_checked() {
        // SHA-256 of each key file, taken after its fingerprint was read from CrowdStrike's own repositories. A changed file
        // fails here until a person has looked at the new key's fingerprint.
        use sha2::{Digest, Sha256};
        let expected = [
            ("falcon-sensor-2025.asc", "123dd43dbcba711d6c5c09041736a7fd85cc0ff59b28b59e3bdecb237ca67f24"),
            ("falcon-sensor-2024.asc", "b812fcf24509b6b1e3e0979a1246ab44f7c9790fa7316dc92670ca0cd321ee7d"),
            ("falcon-sensor-2023.asc", "68b95caafbd2f2c2fe0585c8401e8b83f5f6dbf63bdbb18958a266415cb21874"),
            ("falcon-sensor-2021.asc", "ac29fa7d25f591c5c6fecb20874088868a43699e2dd39fb2fc48bf19e277aa70"),
        ];
        assert_eq!(CROWDSTRIKE_KEYS.len(), expected.len());
        for ((name, bytes), (want_name, want_hash)) in CROWDSTRIKE_KEYS.iter().zip(expected) {
            let hash: String = Sha256::digest(bytes).iter().map(|b| format!("{b:02x}")).collect();
            assert_eq!((*name, hash.as_str()), (want_name, want_hash));
            assert!(std::str::from_utf8(bytes).unwrap().starts_with("-----BEGIN PGP PUBLIC KEY BLOCK-----"));
        }
    }
    use std::collections::BTreeMap;

    const CID: &str = "0123456789ABCDEF0123456789ABCDEF-7A";
    const TOKEN: &str = "tok3nSecretValue99";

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

    fn facts(distro: Option<&str>, kernel: &str, architecture: Architecture) -> Facts {
        Facts {
            platform: PlatformKind::Linux,
            architecture,
            os_name: "Ubuntu".into(),
            os_version: "22.04".into(),
            distro_id: distro.map(str::to_string),
            distro_version: Some("22.04".into()),
            kernel: Some(kernel.into()),
            package_format: Some("deb".into()),
        }
    }

    fn have(names: &'static [&'static str]) -> impl Fn(&str) -> Option<String> {
        move |name| names.contains(&name).then(|| format!("/usr/bin/{name}"))
    }

    #[test]
    fn os_release_is_read_with_and_without_quotes() {
        let quoted = "NAME=\"Ubuntu\"\nID=ubuntu\nID_LIKE=debian\nVERSION_ID=\"22.04\"\n";
        assert_eq!(parse_os_release(quoted), (Some("ubuntu".into()), Some("22.04".into())));
        let single = "# a comment\nID='Rocky'\nVERSION_ID='9.3'\n";
        assert_eq!(parse_os_release(single), (Some("rocky".into()), Some("9.3".into())), "the id is lower case");
        assert_eq!(parse_os_release("ID=arch\n"), (Some("arch".into()), None), "a rolling release has no version");
        assert_eq!(parse_os_release("NAME=x\n"), (None, None));
    }

    #[test]
    fn only_the_listed_distros_pass() {
        for id in ["ubuntu", "debian", "rhel", "centos", "rocky", "almalinux", "ol", "amzn", "sles", "Ubuntu"] {
            assert!(distro_allowed(Some(id)), "{id}");
        }
        for id in ["fedora", "arch", "opensuse-leap", "alpine", ""] {
            assert!(!distro_allowed(Some(id)), "{id}");
        }
        assert!(!distro_allowed(None));
    }

    #[test]
    fn the_package_format_prefers_deb() {
        assert_eq!(package_format(true, true), Some("deb"));
        assert_eq!(package_format(false, true), Some("rpm"));
        assert_eq!(package_format(true, false), Some("deb"));
        assert_eq!(package_format(false, false), None);
    }

    #[test]
    fn uname_machines_map_to_architectures() {
        assert_eq!(architecture_from_machine("x86_64"), Architecture::X64);
        assert_eq!(architecture_from_machine("aarch64\n"), Architecture::Arm64);
        assert_eq!(architecture_from_machine("armv7l"), Architecture::Other);
        assert_eq!(architecture_from_machine("i686"), Architecture::Other);
        assert_eq!(architecture_from_machine(""), Architecture::Other);
    }

    #[test]
    fn the_kernel_decision_uses_the_vendor_checker_first_then_a_coarse_floor() {
        assert_eq!(kernel_decision(Some(true), "2.6.32"), Ok(()), "the vendor's checker wins when it passes");
        assert!(kernel_decision(Some(false), "6.8.0-52-generic").is_err(), "and when it fails");
        assert_eq!(kernel_decision(None, "6.8.0-52-generic"), Ok(()));
        assert_eq!(kernel_decision(None, "3.10.0-1160.el7.x86_64"), Ok(()));
        assert_eq!(kernel_decision(None, "5.14.0-362.el9.aarch64"), Ok(()));
        assert!(kernel_decision(None, "3.9.11").is_err());
        assert!(kernel_decision(None, "2.6.32-754.el6").is_err());
        assert!(kernel_decision(None, "").is_err(), "an unreadable kernel is refused");
        assert!(kernel_decision(None, "garbage").is_err());
    }

    #[test]
    fn the_extra_precheck_says_distro_before_kernel() {
        assert_eq!(extra_precheck(&facts(Some("ubuntu"), "6.8.0", Architecture::X64), None), None);
        assert_eq!(extra_precheck(&facts(Some("fedora"), "2.6.0", Architecture::X64), None).map(|(r, _)| r), Some(Reason::UnsupportedDistro));
        assert_eq!(extra_precheck(&facts(None, "6.8.0", Architecture::X64), None).map(|(r, _)| r), Some(Reason::UnsupportedDistro));
        assert_eq!(extra_precheck(&facts(Some("debian"), "6.1.0", Architecture::X64), Some(false)).map(|(r, _)| r), Some(Reason::UnsupportedKernel));
        assert_eq!(extra_precheck(&facts(Some("debian"), "2.6.32", Architecture::X64), None).map(|(r, _)| r), Some(Reason::UnsupportedKernel));
    }

    #[test]
    fn the_support_rule_for_linux_comes_from_the_core() {
        assert_eq!(core::check_support(&facts(Some("ubuntu"), "6.8.0", Architecture::X64)), Ok(()));
        assert_eq!(core::check_support(&facts(Some("ubuntu"), "6.8.0", Architecture::Arm64)), Ok(()));
        assert_eq!(core::check_support(&facts(Some("ubuntu"), "6.8.0", Architecture::Other)), Err(Reason::UnsupportedArchitecture));
    }

    #[test]
    fn package_managers_are_chosen_and_never_see_the_secrets() {
        let file = Path::new("/var/lib/kintsugi-agent/security-install/security-install-1.deb");
        let all = have(&["apt-get", "dpkg", "dnf", "yum", "zypper", "rpm", "systemctl", "service"]);
        let deb = plan(InstallerKind::Deb, file, CID, Some(TOKEN), &all).unwrap();
        assert_eq!((deb.package.label, deb.package.args.as_slice()), ("apt-get", ["install".to_string(), "-y".to_string(), file.display().to_string()].as_slice()));
        let dpkg_only = plan(InstallerKind::Deb, file, CID, None, &have(&["dpkg", "systemctl"])).unwrap();
        assert_eq!((dpkg_only.package.label, dpkg_only.package.args[0].as_str()), ("dpkg", "-i"));
        assert!(plan(InstallerKind::Deb, file, CID, None, &have(&["rpm"])).is_none());

        let rpm_file = Path::new("/x/security-install-1.rpm");
        for (tools, label, first) in [
            (&["dnf", "yum", "zypper", "rpm"][..], "dnf", "install"),
            (&["yum", "zypper", "rpm"][..], "yum", "install"),
            (&["zypper", "rpm"][..], "zypper", "--non-interactive"),
            (&["rpm"][..], "rpm", "-ivh"),
        ] {
            let tools: &'static [&'static str] = Box::leak(tools.to_vec().into_boxed_slice());
            let p = plan(InstallerKind::Rpm, rpm_file, CID, Some(TOKEN), &have(tools)).unwrap();
            assert_eq!((p.package.label, p.package.args[0].as_str()), (label, first));
        }
        assert!(plan(InstallerKind::Rpm, rpm_file, CID, None, &have(&[])).is_none());
        assert!(plan(InstallerKind::Exe, file, CID, None, &all).is_none());

        // Nothing turns a signature check off, and only falconctl ever carries a secret.
        let rpm = plan(InstallerKind::Rpm, rpm_file, CID, Some(TOKEN), &all).unwrap();
        let zypper = plan(InstallerKind::Rpm, rpm_file, CID, Some(TOKEN), &have(&["zypper"])).unwrap();
        for p in [&deb, &rpm, &zypper] {
            let line = |s: &Step| format!("{} {}", s.program, s.args.join(" "));
            for step in std::iter::once(&p.package).chain(&p.start) {
                let text = line(step);
                assert!(!text.contains(CID) && !text.contains(TOKEN), "{text}");
                assert!(!text.contains("nogpgcheck") && !text.contains("allow-unsigned") && !text.contains("--nosignature") && !text.contains("force-bad"), "{text}");
            }
            assert_eq!(p.configure.program, FALCONCTL);
            assert_eq!(p.configure.args, ["-s", "-f", &format!("--cid={CID}"), &format!("--provisioning-token={TOKEN}")]);
        }
    }

    #[test]
    fn the_token_is_left_out_when_there_is_none_and_the_service_start_has_a_fallback() {
        let p = plan(InstallerKind::Deb, Path::new("/x.deb"), CID, None, &have(&["apt-get", "systemctl", "service"])).unwrap();
        assert_eq!(p.configure.args, ["-s", "-f", &format!("--cid={CID}")]);
        assert_eq!(p.start.iter().map(|s| (s.label, s.args.clone())).collect::<Vec<_>>(), vec![("systemctl", vec!["enable".into(), "--now".into(), "falcon-sensor".into()]), ("service", vec!["falcon-sensor".into(), "start".into()])]);
    }

    #[test]
    fn reduced_functionality_mode_is_read_from_falconctl() {
        use crate::security_probe::parse_rfm;
        assert_eq!(parse_rfm("rfm-state=true.\n"), Some(true));
        assert_eq!(parse_rfm("rfm-state=false.\n"), Some(false));
        assert_eq!(parse_rfm("rfm-state=\"TRUE\".\n"), Some(true));
        assert_eq!(parse_rfm("nonsense"), None);
    }

    #[test]
    fn a_reduced_functionality_report_becomes_unsupported_kernel_and_other_reports_stay() {
        let failed = r#"{"serialNumber":"S","job_id":"j","status":"failed","reason":"install_failed","error":"x","restart_required":false}"#;
        let value: serde_json::Value = serde_json::from_str(&rewrite_report(failed)).unwrap();
        assert_eq!(value["reason"], "unsupported_kernel");
        assert_eq!(value["status"], "failed");
        assert_eq!(value["job_id"], "j");
        let installed = r#"{"status":"installed","reason":null}"#;
        assert_eq!(rewrite_report(installed), installed);
        assert_eq!(rewrite_report("not json"), "not json");
    }

    #[test]
    fn a_job_id_is_taken_only_from_a_plain_job_answer() {
        let reply = |status, body: &str| Reply { status, body: body.to_string() };
        assert_eq!(job_id_of(&reply(200, r#"{"job":{"id":"abc-123"}}"#)).as_deref(), Some("abc-123"));
        assert_eq!(job_id_of(&reply(200, r#"{"job":null}"#)), None);
        assert_eq!(job_id_of(&reply(500, r#"{"job":{"id":"abc"}}"#)), None);
        assert_eq!(job_id_of(&reply(200, r#"{"job":{"id":"a b; rm"}}"#)), None);
        assert_eq!(job_id_of(&reply(200, "x")), None);
    }

    #[test]
    fn only_a_missing_falcon_opens_the_gate_and_any_other_active_provider_conflicts() {
        assert_eq!(status_from(&[entry("crowdstrike_falcon", Status::Missing)]), AgentStatus::Missing);
        assert_eq!(status_from(&[entry("crowdstrike_falcon", Status::Stopped)]), AgentStatus::Stopped);
        assert_eq!(status_from(&[]), AgentStatus::Unknown, "no answer is never missing");
        let entries = [entry("crowdstrike_falcon", Status::Missing), entry("other_edr", Status::Stopped)];
        assert_eq!(conflicting_from(&entries), None);
        let entries = [entry("crowdstrike_falcon", Status::Missing), entry("other_edr", Status::Ok)];
        assert_eq!(conflicting_from(&entries).as_deref(), Some("other_edr"));
    }

    #[test]
    fn the_switch_file_and_download_folder_live_under_the_state_directory() {
        assert!(config::security_install_flag_path().ends_with("security-agent-install-enabled"));
        assert!(config::security_install_flag_path().starts_with(config::state_dir()));
        assert!(config::security_install_dir().starts_with(config::state_dir()));
    }

    #[test]
    fn a_command_is_run_captured_and_stopped_at_its_timeout() {
        match run_within("/bin/sh", &["-c".into(), "echo out; echo err >&2; exit 3".into()], Duration::from_secs(10)) {
            Ended::Done { code, text } => {
                assert_eq!(code, Some(3));
                assert!(text.contains("out") && text.contains("err"));
            }
            _ => panic!("should have finished"),
        }
        assert!(matches!(run_within("/bin/sh", &["-c".into(), "sleep 30".into()], Duration::from_millis(300)), Ended::TimedOut));
        assert!(matches!(run_within("/nonexistent/tool", &[], Duration::from_secs(1)), Ended::NotStarted(_)));
    }
}
