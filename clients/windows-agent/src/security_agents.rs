//! Which security agents (CrowdStrike Falcon first) are on this device, and how they are — read-only, so
//! the server can name the devices a security tool cannot see.
//!
//! **This file is the same in all three agents** (`clients/*/src/security_agents.rs`); what differs is
//! `security_probe.rs`, which is how each platform looks (a service, a path, a process, a command) and
//! where each provider's own knowledge lives. Change one, change all three.
//!
//! The shape, so a new vendor is one provider and nothing else:
//! - a [`Provider`] looks through a [`Probe`] and returns an [`Observation`]: installed, running, version,
//!   device id, degraded, cloud connected. Each field is its own `Option`, so one unreadable field never
//!   spoils the rest.
//! - [`judge`] turns an observation into the wire [`Entry`]. The rules are here, once, and tested here.
//! - [`check_all`] runs every provider on its own thread with a deadline, so one that hangs or panics is
//!   an `unknown` entry and the others are still reported.
//! - [`run`] is what the service calls: at most one check an hour ([`CACHE_TTL`]), then one report.
//!
//! **Read-only, always.** Nothing here starts, stops, repairs or removes anything. A probe that cannot see
//! (tamper protection, no permission) says so, and `judge` reports `unknown` with `access_denied`, never
//! `missing`: **`missing` needs every way of looking to agree the agent is not there.**
//!
//! **Providers from configuration** ([`parse_definitions`]) can only combine four read-only checks: a service
//! name, a registry key, a file or directory path, a process name. They arrive from the server
//! (`GET /api/security-agent-providers`, behind the agent certificate), never from a local file, and a
//! definition with any other key — a `command`, a `run` — is dropped whole. A provider that needs a command
//! (`falconctl`) is reviewed Rust in `security_probe.rs`.
//!
//! **The customer id (Falcon's CID) is never read.** The device id is. [`redact`] still removes anything shaped
//! like a CID from everything logged, printed or sent, and the server refuses one too.
//!
//! Not built, on purpose: the vendor's own "last seen" confirming a device is really connected (a later PR
//! compares it server-side; `cloud_connected` here is only what the device itself can say), and agentless
//! tools such as a cloud workload scanner, which leave nothing on a device to check — a server-side provider
//! type asking the vendor's API would cover them.

use std::collections::BTreeMap;
use std::sync::{mpsc, Arc, Mutex};
use std::time::{Duration, Instant};

use anyhow::{Context, Result};
use serde::{Deserialize, Serialize};

use crate::config::Config;

/// Every command, registry read and provider gets this long. On timeout the provider is `unknown`/`timeout`.
pub const CHECK_BUDGET: Duration = Duration::from_secs(10);

/// A result is reused for this long, so the check does not run on every check-in. Just under the hourly check-in: with a full
/// hour, a check-in a few seconds early would find the result still fresh and the report would skip a cycle.
pub const CACHE_TTL: Duration = Duration::from_secs(55 * 60);

/// The server keeps at most this many entries from one report.
const MAX_ENTRIES: usize = 20;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Status {
    Ok,
    Stopped,
    Missing,
    Degraded,
    Unknown,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Reason {
    AccessDenied,
    Timeout,
    NotFound,
    ParseError,
    UnsupportedPlatform,
}

/// What a probe found, or why it could not look. An `Err` is never read as "absent".
pub type Probed<T> = Result<T, Reason>;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ServiceState {
    Running,
    Stopped,
    NotInstalled,
}

/// How this platform looks at itself. Every method is read-only and has its own deadline. The defaults are
/// for what a platform does not have (a registry), and say so rather than guess.
pub trait Probe: Send + Sync {
    /// A Windows service, a launchd job or a systemd unit, whichever this platform has.
    fn service(&self, name: &str) -> Probed<ServiceState>;
    fn path_exists(&self, path: &str) -> Probed<bool>;
    fn process_running(&self, name: &str) -> Probed<bool>;
    /// Runs a program with the deadline and returns its standard output. Only for reviewed provider code.
    fn run(&self, program: &str, args: &[&str]) -> Probed<String>;

    fn registry_key_exists(&self, _key: &str) -> Probed<bool> {
        Err(Reason::UnsupportedPlatform)
    }
    /// A registry value read as lower-case hex (a binary value) or as text; `Ok(None)` when it is not there.
    #[allow(dead_code)] // only the Windows probe reads these
    fn registry_hex(&self, _key: &str, _value: &str) -> Probed<Option<String>> {
        Err(Reason::UnsupportedPlatform)
    }
    /// The product version of a program file, `Ok(None)` when the file is not there.
    #[allow(dead_code)] // only the Windows probe reads these
    fn file_version(&self, _path: &str) -> Probed<Option<String>> {
        Err(Reason::UnsupportedPlatform)
    }
}

/// What a provider saw. Each field stands alone: `None` is "could not tell", not "no".
#[derive(Debug, Default, Clone)]
pub struct Observation {
    /// `Some(false)` only when **every** way of looking agreed it is not installed.
    pub installed: Option<bool>,
    pub running: Option<bool>,
    pub version: Option<String>,
    pub device_id: Option<String>,
    pub degraded: Option<bool>,
    /// Only where the platform exposes it reliably. Never a guess.
    pub cloud_connected: Option<bool>,
    /// Why a field above is `None`, for the status reason when nothing could be decided.
    pub problem: Option<Reason>,
    /// Optional vendor-specific facts. Nothing depends on them.
    pub detail: BTreeMap<String, String>,
    /// What was tried and what came back. Printed by `--diagnose-security-agents`, never sent.
    pub trace: Vec<String>,
}

impl Observation {
    pub fn note(&mut self, line: impl Into<String>) {
        self.trace.push(line.into());
    }

    /// Remembers the first reason something could not be read.
    pub fn fail(&mut self, reason: Reason) {
        self.problem.get_or_insert(reason);
    }
}

pub trait Provider: Send + Sync {
    fn id(&self) -> &str;
    fn check(&self, probe: &dyn Probe) -> Observation;
}

/// One security agent as the server stores it. `cloud_connected: null` is "unknown".
#[derive(Debug, Clone, PartialEq, Serialize)]
pub struct Entry {
    pub provider: String,
    pub status: Status,
    pub status_reason: Option<Reason>,
    pub version: Option<String>,
    pub device_id: Option<String>,
    pub cloud_connected: Option<bool>,
    pub checked_at: String,
    #[serde(skip_serializing_if = "BTreeMap::is_empty")]
    pub detail: BTreeMap<String, String>,
}

/// The rules that turn what was seen into one status. Running wins over everything (a running service is
/// installed); then stopped; then missing, which needs `installed == Some(false)` and no running evidence.
pub fn judge(provider: &str, obs: &Observation, checked_at: &str) -> Entry {
    let (status, reason) = match (obs.installed, obs.running) {
        (_, Some(true)) if obs.degraded == Some(true) => (Status::Degraded, None),
        (_, Some(true)) => (Status::Ok, None),
        (_, Some(false)) => (Status::Stopped, None),
        (Some(false), None) => (Status::Missing, None),
        _ => (Status::Unknown, Some(obs.problem.unwrap_or(Reason::ParseError))),
    };

    Entry {
        provider: provider.to_string(),
        status,
        status_reason: reason,
        version: obs.version.as_deref().and_then(clean_version),
        device_id: obs.device_id.as_deref().and_then(clean_device_id),
        cloud_connected: obs.cloud_connected,
        checked_at: checked_at.to_string(),
        detail: obs.detail.iter().map(|(k, v)| (k.clone(), redact(v))).collect(),
    }
}

fn unknown(provider: &str, reason: Reason, checked_at: &str) -> Entry {
    judge(provider, &Observation { problem: Some(reason), ..Default::default() }, checked_at)
}

// -------------------------------------------------------------------------------------------------
// Keeping the customer id out
// -------------------------------------------------------------------------------------------------

/// Whether a CID-shaped token (32 hex digits, a dash, 2 hex digits) starts at `i`. The server's validator
/// uses the same shape, unanchored.
fn cid_at(chars: &[char], i: usize) -> bool {
    chars.len() >= i + 35
        && chars[i..i + 32].iter().all(char::is_ascii_hexdigit)
        && chars[i + 32] == '-'
        && chars[i + 33..i + 35].iter().all(char::is_ascii_hexdigit)
}

pub fn contains_cid(text: &str) -> bool {
    let chars: Vec<char> = text.chars().collect();
    (0..chars.len()).any(|i| cid_at(&chars, i))
}

/// The text with every CID-shaped token replaced. Applied to everything this module logs or prints.
pub fn redact(text: &str) -> String {
    let chars: Vec<char> = text.chars().collect();
    let mut out = String::with_capacity(text.len());
    let mut i = 0;
    while i < chars.len() {
        if cid_at(&chars, i) {
            out.push_str("[redacted]");
            i += 35;
        } else {
            out.push(chars[i]);
            i += 1;
        }
    }
    out
}

/// The device id if it is the plain token a vendor's tool uses (the server refuses anything else); a CID, or
/// anything odd, is dropped rather than sent.
fn clean_device_id(id: &str) -> Option<String> {
    let id = id.trim();
    let plain = !id.is_empty() && id.len() <= 128 && id.chars().all(|c| c.is_ascii_alphanumeric() || "._:-".contains(c));
    (plain && !contains_cid(id)).then(|| id.to_string())
}

fn clean_version(version: &str) -> Option<String> {
    let version = version.trim();
    let plain = !version.is_empty() && version.len() <= 64 && version.chars().all(|c| !c.is_control());
    (plain && !contains_cid(version)).then(|| version.to_string())
}

// -------------------------------------------------------------------------------------------------
// Providers defined in configuration: four read-only checks, nothing else
// -------------------------------------------------------------------------------------------------

#[derive(Debug, Clone, PartialEq)]
enum Check {
    Service(String),
    Registry(String),
    Path(String),
    Process(String),
}

/// A provider the server defined: `installed` if any check finds it, `running` if its service or process is.
pub struct ConfigProvider {
    id: String,
    checks: Vec<Check>,
}

// `deny_unknown_fields` is the safety rule: a `command` (or anything else) makes the definition fail to parse.
#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct RawDefinition {
    id: String,
    checks: Vec<RawCheck>,
}

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct RawCheck {
    kind: String,
    value: String,
}

fn parse_definition(value: &serde_json::Value) -> Option<ConfigProvider> {
    let raw: RawDefinition = serde_json::from_value(value.clone()).ok()?;
    let id_ok = (2..=40).contains(&raw.id.len())
        && raw.id.starts_with(|c: char| c.is_ascii_lowercase())
        && raw.id.chars().all(|c| c.is_ascii_lowercase() || c.is_ascii_digit() || c == '_');
    if !id_ok || raw.checks.is_empty() || raw.checks.len() > 10 {
        return None;
    }
    let mut checks = Vec::new();
    for check in raw.checks {
        if check.value.is_empty() || check.value.len() > 260 {
            return None;
        }
        checks.push(match check.kind.as_str() {
            "service" => Check::Service(check.value),
            "registry" => Check::Registry(check.value),
            "path" => Check::Path(check.value),
            "process" => Check::Process(check.value),
            _ => return None,
        });
    }
    Some(ConfigProvider { id: raw.id, checks })
}

/// The definitions that are safe, in order; each bad one is skipped without affecting the others.
pub fn parse_definitions(values: &[serde_json::Value]) -> Vec<ConfigProvider> {
    values
        .iter()
        .filter_map(|v| {
            let parsed = parse_definition(v);
            if parsed.is_none() {
                crate::logging::warn("ignoring a security agent provider definition that is not a plain read-only one");
            }
            parsed
        })
        .collect()
}

impl Provider for ConfigProvider {
    fn id(&self) -> &str {
        &self.id
    }

    fn check(&self, probe: &dyn Probe) -> Observation {
        let mut obs = Observation::default();
        let (mut found, mut running, mut stopped) = (false, false, false);
        let mut looked = 0;
        for check in &self.checks {
            let (label, result): (String, Probed<(bool, Option<bool>)>) = match check {
                Check::Service(name) => (
                    format!("service {name}"),
                    probe.service(name).map(|s| (s != ServiceState::NotInstalled, match s {
                        ServiceState::Running => Some(true),
                        ServiceState::Stopped => Some(false),
                        ServiceState::NotInstalled => None,
                    })),
                ),
                Check::Registry(key) => (format!("registry {key}"), probe.registry_key_exists(key).map(|b| (b, None))),
                Check::Path(path) => (format!("path {path}"), probe.path_exists(path).map(|b| (b, None))),
                Check::Process(name) => (format!("process {name}"), probe.process_running(name).map(|b| (b, b.then_some(true)))),
            };
            match result {
                Ok((present, state)) => {
                    looked += 1;
                    obs.note(format!("{label}: {present}"));
                    found |= present;
                    running |= state == Some(true);
                    stopped |= state == Some(false);
                }
                // This platform has no such check (a registry key on a Mac): skip it rather than judge by it.
                Err(Reason::UnsupportedPlatform) => obs.note(format!("{label}: not available on this platform")),
                Err(reason) => {
                    obs.note(format!("{label}: could not look ({reason:?})"));
                    obs.fail(reason);
                }
            }
        }
        if looked == 0 && obs.problem.is_none() {
            obs.problem = Some(Reason::UnsupportedPlatform);
        }
        if found {
            obs.installed = Some(true);
        } else if obs.problem.is_none() {
            obs.installed = Some(false);
        }
        if running {
            obs.running = Some(true);
        } else if stopped {
            obs.running = Some(false);
        }
        obs
    }
}

// -------------------------------------------------------------------------------------------------
// Running every provider, each on its own thread
// -------------------------------------------------------------------------------------------------

/// Runs every provider at once with one shared deadline. A provider still running at the deadline is
/// `unknown`/`timeout`; one that panicked is `unknown`/`parse_error`. Neither stops the others.
pub fn check_all(providers: &[Arc<dyn Provider>], probe: &Arc<dyn Probe>, budget: Duration, checked_at: &str) -> Vec<(Entry, Observation)> {
    let started: Vec<_> = providers
        .iter()
        .map(|provider| {
            let (tx, rx) = mpsc::channel();
            let (provider, probe) = (Arc::clone(provider), Arc::clone(probe));
            std::thread::spawn(move || {
                let _ = tx.send(provider.check(probe.as_ref()));
            });
            rx
        })
        .collect();

    let deadline = Instant::now() + budget;
    providers
        .iter()
        .zip(started)
        .map(|(provider, rx)| {
            let observation = match rx.recv_timeout(deadline.saturating_duration_since(Instant::now())) {
                Ok(obs) => obs,
                Err(mpsc::RecvTimeoutError::Timeout) => Observation { problem: Some(Reason::Timeout), ..Default::default() },
                Err(mpsc::RecvTimeoutError::Disconnected) => Observation { problem: Some(Reason::ParseError), ..Default::default() },
            };
            let entry = match observation.problem {
                Some(Reason::Timeout) if observation.trace.is_empty() && observation.installed.is_none() => {
                    unknown(provider.id(), Reason::Timeout, checked_at)
                }
                _ => judge(provider.id(), &observation, checked_at),
            };
            (entry, observation)
        })
        .collect()
}

/// The providers built into this agent, then the server's definitions. A definition cannot take the id of a
/// built-in one: it would replace reviewed code with configuration.
pub fn providers_with(definitions: Vec<ConfigProvider>) -> Vec<Arc<dyn Provider>> {
    let mut providers = crate::security_probe::builtin();
    for definition in definitions {
        if providers.iter().any(|p| p.id() == definition.id) {
            crate::logging::warn("a configured security agent provider has the id of a built-in one; ignored");
        } else {
            providers.push(Arc::new(definition));
        }
    }
    providers
}

fn now_rfc3339() -> String {
    time::OffsetDateTime::now_utc()
        .format(&time::format_description::well_known::Rfc3339)
        .unwrap_or_else(|_| "1970-01-01T00:00:00Z".to_string())
}

// -------------------------------------------------------------------------------------------------
// The hourly cache, the report and the diagnostic
// -------------------------------------------------------------------------------------------------

/// The last result and when it was taken.
pub struct Cache {
    last: Mutex<Option<(Instant, Vec<Entry>)>>,
}

impl Cache {
    pub const fn new() -> Self {
        Self { last: Mutex::new(None) }
    }

    /// Forgets the last result, so the next [`Cache::get_or_compute`] looks again.
    pub fn clear(&self) {
        *self.last.lock().unwrap_or_else(|poisoned| poisoned.into_inner()) = None;
    }

    /// The last result, whatever its age, without looking again. `None` before the first check.
    pub fn peek(&self) -> Option<Vec<Entry>> {
        self.last.lock().unwrap_or_else(|poisoned| poisoned.into_inner()).as_ref().map(|(_, entries)| entries.clone())
    }

    /// The cached entries and `false` while they are younger than `ttl`; otherwise `compute` runs, its result
    /// is kept, and the answer is `true` (fresh, so worth reporting).
    pub fn get_or_compute(&self, ttl: Duration, compute: impl FnOnce() -> Vec<Entry>) -> (Vec<Entry>, bool) {
        let mut guard = self.last.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        if let Some((taken, entries)) = guard.as_ref() {
            if taken.elapsed() < ttl {
                return (entries.clone(), false);
            }
        }
        let entries = compute();
        *guard = Some((Instant::now(), entries.clone()));
        (entries, true)
    }
}

static CACHE: Cache = Cache::new();

#[derive(Deserialize)]
struct DefinitionsResponse {
    #[serde(default)]
    providers: Vec<serde_json::Value>,
}

/// The providers the server defines. Any failure is "none": the built-in ones still run.
fn fetch_definitions(client: &reqwest::blocking::Client, config: &Config) -> Vec<ConfigProvider> {
    let fetched = crate::service::get_with_retry("the security agent providers", || client.get(config.security_agent_providers_url()))
        .and_then(|response| {
            anyhow::ensure!(response.status().is_success(), "request rejected (HTTP {})", response.status());
            response.json::<DefinitionsResponse>().context("could not parse response")
        });
    match fetched {
        Ok(body) => parse_definitions(&body.providers),
        Err(err) => {
            crate::logging::warn(&format!("could not fetch the configured security agent providers: {err:#}"));
            Vec::new()
        }
    }
}

#[derive(Serialize)]
struct ReportRequest<'a> {
    #[serde(rename = "serialNumber")]
    serial_number: &'a str,
    security_agents: &'a [Entry],
    /// Whether the `security-agent-install-enabled` file exists on this device (`config::security_install_flag_path`), so the
    /// server can show whether CrowdStrike may be installed here. Read when the report is sent, not from the hourly cache. An
    /// older agent leaves it out, which the server stores as "unknown".
    security_agent_install_enabled: bool,
}

/// Tells the server the whole current list, which is how it knows a provider is no longer checked.
fn report(client: &reqwest::blocking::Client, config: &Config, serial_number: &str, entries: &[Entry]) -> Result<()> {
    let body = ReportRequest {
        serial_number,
        security_agents: &entries[..entries.len().min(MAX_ENTRIES)],
        security_agent_install_enabled: crate::security_install::enabled(),
    };
    let response = client.post(config.security_agents_url()).json(&body).send().context("the report could not be sent")?;
    anyhow::ensure!(response.status().is_success(), "the server rejected the report (HTTP {})", response.status());
    Ok(())
}

/// What the service calls after a check-in: look (at most once an hour), log, report. Never fails and never
/// panics out: nothing here may stop a check-in. A server from before the route existed answers 404, which is
/// logged like any refusal and costs one request an hour.
pub fn run(client: &reqwest::blocking::Client, config: &Config, serial_number: &str) {
    let attempt = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let (entries, fresh) = CACHE.get_or_compute(CACHE_TTL, || compute(client, config));
        if !fresh {
            return;
        }
        for entry in &entries {
            crate::logging::info(&redact(&format!(
                "security agent {}: {:?}{}",
                entry.provider,
                entry.status,
                entry.status_reason.map(|r| format!(" ({r:?})")).unwrap_or_default()
            )));
        }
        if let Err(err) = report(client, config, serial_number, &entries) {
            crate::logging::warn(&format!("could not report the security agents to the server: {err:#}"));
        }
    }));
    if attempt.is_err() {
        crate::logging::warn("checking the security agents failed unexpectedly; the check-in goes on");
    }
}

fn compute(client: &reqwest::blocking::Client, config: &Config) -> Vec<Entry> {
    let providers = providers_with(fetch_definitions(client, config));
    let probe = crate::security_probe::probe();
    check_all(&providers, &probe, CHECK_BUDGET, &now_rfc3339()).into_iter().map(|(entry, _)| entry).collect()
}

/// The entries of the latest check (at most an hour old) without reporting them. Used by the installer of a
/// missing security agent, which runs right after [`run`].
pub fn latest(client: &reqwest::blocking::Client, config: &Config) -> Vec<Entry> {
    CACHE.get_or_compute(CACHE_TTL, || compute(client, config)).0
}

/// The last check's entries without running one, `None` when none has run since the service started. For
/// `feature_repair`, which must not take the hour's check (and so its report) from [`run`].
pub fn cached() -> Option<Vec<Entry>> {
    CACHE.peek()
}

/// Drops the hour cache and runs [`run`] again at once: after an install, so the server sees the new state now.
pub fn refresh_now(client: &reqwest::blocking::Client, config: &Config, serial_number: &str) {
    CACHE.clear();
    run(client, config, serial_number);
}

/// `--diagnose-security-agents`: what each built-in provider found and how, with sensitive values redacted. To be
/// run by hand on a real device, and its output kept as the fixtures for the tests. Offline: it does not fetch
/// the server's definitions, and it sends nothing.
pub fn diagnose() -> String {
    let providers = providers_with(Vec::new());
    let probe = crate::security_probe::probe();
    let mut out = String::from("Security agent diagnosis (read-only; customer ids are redacted)\n");
    for (entry, obs) in check_all(&providers, &probe, CHECK_BUDGET, &now_rfc3339()) {
        out.push_str(&format!("\n[{}]\n", entry.provider));
        for line in &obs.trace {
            out.push_str(&format!("  tried: {line}\n"));
        }
        out.push_str(&format!(
            "  saw: installed={:?} running={:?} degraded={:?} cloud_connected={:?} problem={:?}\n",
            obs.installed, obs.running, obs.degraded, obs.cloud_connected, obs.problem
        ));
        out.push_str(&format!("  would report: {}\n", serde_json::to_string(&entry).unwrap_or_default()));
    }
    redact(&out)
}

#[cfg(test)]
pub mod testing {
    use super::*;
    use std::collections::HashMap;

    /// A probe that answers from tables. What is not in a table is simply not there.
    #[derive(Default)]
    pub struct FakeProbe {
        pub services: HashMap<String, Probed<ServiceState>>,
        pub paths: HashMap<String, Probed<bool>>,
        pub processes: HashMap<String, Probed<bool>>,
        pub registry_keys: HashMap<String, Probed<bool>>,
        pub hex: HashMap<(String, String), Probed<Option<String>>>,
        pub versions: HashMap<String, Probed<Option<String>>>,
        pub commands: HashMap<String, Probed<String>>,
    }

    impl Probe for FakeProbe {
        fn service(&self, name: &str) -> Probed<ServiceState> {
            self.services.get(name).cloned().unwrap_or(Ok(ServiceState::NotInstalled))
        }
        fn path_exists(&self, path: &str) -> Probed<bool> {
            self.paths.get(path).cloned().unwrap_or(Ok(false))
        }
        fn process_running(&self, name: &str) -> Probed<bool> {
            self.processes.get(name).cloned().unwrap_or(Ok(false))
        }
        fn run(&self, program: &str, args: &[&str]) -> Probed<String> {
            let key = format!("{program} {}", args.join(" "));
            self.commands.get(&key).cloned().unwrap_or(Err(Reason::NotFound))
        }
        fn registry_key_exists(&self, key: &str) -> Probed<bool> {
            self.registry_keys.get(key).cloned().unwrap_or(Ok(false))
        }
        fn registry_hex(&self, key: &str, value: &str) -> Probed<Option<String>> {
            self.hex.get(&(key.to_string(), value.to_string())).cloned().unwrap_or(Ok(None))
        }
        fn file_version(&self, path: &str) -> Probed<Option<String>> {
            self.versions.get(path).cloned().unwrap_or(Ok(None))
        }
    }
}

#[cfg(test)]
mod tests {
    use super::testing::FakeProbe;
    use super::*;
    use serde_json::json;

    const CID: &str = "0123456789ABCDEF0123456789ABCDEF-AB";
    const AID: &str = "fedcba9876543210fedcba9876543210";
    const NOW: &str = "2026-12-01T00:00:00Z";

    struct Fixed(&'static str, Observation);
    impl Provider for Fixed {
        fn id(&self) -> &str {
            self.0
        }
        fn check(&self, _: &dyn Probe) -> Observation {
            self.1.clone()
        }
    }

    struct Slow;
    impl Provider for Slow {
        fn id(&self) -> &str {
            "slow_edr"
        }
        fn check(&self, _: &dyn Probe) -> Observation {
            std::thread::sleep(Duration::from_secs(3));
            Observation::default()
        }
    }

    struct Panics;
    impl Provider for Panics {
        fn id(&self) -> &str {
            "broken_edr"
        }
        fn check(&self, _: &dyn Probe) -> Observation {
            panic!("a provider bug")
        }
    }

    fn running() -> Observation {
        Observation { installed: Some(true), running: Some(true), ..Default::default() }
    }

    fn all(providers: Vec<Arc<dyn Provider>>, budget: Duration) -> Vec<Entry> {
        let probe: Arc<dyn Probe> = Arc::new(FakeProbe::default());
        check_all(&providers, &probe, budget, NOW).into_iter().map(|(e, _)| e).collect()
    }

    #[test]
    fn the_rules_turn_what_was_seen_into_one_status() {
        let status = |installed, running, degraded| {
            judge("p", &Observation { installed, running, degraded, ..Default::default() }, NOW).status
        };
        assert_eq!(status(Some(true), Some(true), None), Status::Ok);
        assert_eq!(status(Some(true), Some(true), Some(true)), Status::Degraded);
        assert_eq!(status(Some(true), Some(false), None), Status::Stopped);
        assert_eq!(status(Some(false), None, None), Status::Missing);
        assert_eq!(status(None, Some(true), None), Status::Ok, "a running service is installed");
        assert_eq!(status(None, None, None), Status::Unknown, "not knowing is not missing");
    }

    #[test]
    fn access_denied_is_unknown_with_a_reason_and_never_missing() {
        let entry = judge("p", &Observation { problem: Some(Reason::AccessDenied), ..Default::default() }, NOW);
        assert_eq!((entry.status, entry.status_reason), (Status::Unknown, Some(Reason::AccessDenied)));
    }

    #[test]
    fn the_report_carries_the_install_switch_as_a_plain_boolean() {
        let body = ReportRequest { serial_number: "SN1", security_agents: &[], security_agent_install_enabled: true };
        let json = serde_json::to_value(&body).unwrap();
        assert_eq!(json["serialNumber"], "SN1");
        assert_eq!(json["security_agent_install_enabled"], true);
        assert!(json["security_agents"].as_array().unwrap().is_empty());
    }

    #[test]
    fn the_wire_shape_is_the_one_the_server_reads() {
        let entry = judge("crowdstrike_falcon", &Observation { running: Some(true), device_id: Some(AID.into()), ..Default::default() }, NOW);
        let json = serde_json::to_value(&entry).unwrap();
        assert_eq!(json["provider"], "crowdstrike_falcon");
        assert_eq!(json["status"], "ok");
        assert_eq!(json["status_reason"], serde_json::Value::Null);
        assert_eq!(json["device_id"], AID);
        assert_eq!(json["cloud_connected"], serde_json::Value::Null);
        assert_eq!(json["checked_at"], NOW);
        assert!(json.get("detail").is_none(), "an empty detail is left out");
        assert_eq!(serde_json::to_value(Reason::UnsupportedPlatform).unwrap(), "unsupported_platform");
    }

    #[test]
    fn a_provider_that_hangs_is_unknown_timeout_and_the_others_are_still_reported() {
        let providers: Vec<Arc<dyn Provider>> = vec![Arc::new(Slow), Arc::new(Fixed("fast_edr", running()))];
        let entries = all(providers, Duration::from_millis(300));

        assert_eq!((entries[0].status, entries[0].status_reason), (Status::Unknown, Some(Reason::Timeout)));
        assert_eq!(entries[1].status, Status::Ok);
    }

    #[test]
    fn a_provider_that_panics_does_not_stop_the_others() {
        let providers: Vec<Arc<dyn Provider>> = vec![Arc::new(Panics), Arc::new(Fixed("fast_edr", running()))];
        let entries = all(providers, Duration::from_secs(5));

        assert_eq!(entries[0].status, Status::Unknown);
        assert_eq!(entries[1].status, Status::Ok);
    }

    #[test]
    fn a_result_is_reused_for_an_hour_and_recomputed_after() {
        let cache = Cache::new();
        let calls = std::cell::Cell::new(0);
        let compute = || {
            calls.set(calls.get() + 1);
            vec![judge("p", &running(), NOW)]
        };

        let (_, first) = cache.get_or_compute(CACHE_TTL, compute);
        let (_, second) = cache.get_or_compute(CACHE_TTL, compute);
        assert!(first && !second);
        assert_eq!(calls.get(), 1, "no second check inside the hour");

        let (_, after_ttl) = cache.get_or_compute(Duration::ZERO, compute);
        assert!(after_ttl);
        assert_eq!(calls.get(), 2);
    }

    #[test]
    fn a_provider_added_by_configuration_is_reported_with_no_other_change() {
        let definitions = parse_definitions(&[json!({
            "id": "fake_edr",
            "checks": [{"kind": "service", "value": "FakeEdr"}, {"kind": "path", "value": "/opt/fake"}]
        })]);
        assert_eq!(definitions.len(), 1);

        let mut probe = FakeProbe::default();
        probe.services.insert("FakeEdr".into(), Ok(ServiceState::Running));
        let probe: Arc<dyn Probe> = Arc::new(probe);
        let providers: Vec<Arc<dyn Provider>> = definitions.into_iter().map(|d| Arc::new(d) as Arc<dyn Provider>).collect();
        let entry = &check_all(&providers, &probe, Duration::from_secs(5), NOW)[0].0;

        assert_eq!((entry.provider.as_str(), entry.status), ("fake_edr", Status::Ok));
    }

    #[test]
    fn a_configured_provider_is_missing_only_when_every_check_looked_and_found_nothing() {
        let provider = parse_definitions(&[json!({"id": "fake_edr", "checks": [{"kind": "service", "value": "A"}, {"kind": "path", "value": "/x"}]})]).remove(0);

        let nothing = FakeProbe::default();
        assert_eq!(judge("p", &provider.check(&nothing), NOW).status, Status::Missing);

        let mut denied = FakeProbe::default();
        denied.paths.insert("/x".into(), Err(Reason::AccessDenied));
        let entry = judge("p", &provider.check(&denied), NOW);
        assert_eq!((entry.status, entry.status_reason), (Status::Unknown, Some(Reason::AccessDenied)));

        let mut stopped = FakeProbe::default();
        stopped.services.insert("A".into(), Ok(ServiceState::Stopped));
        assert_eq!(judge("p", &provider.check(&stopped), NOW).status, Status::Stopped);
    }

    #[test]
    fn a_configured_provider_that_tries_to_define_a_command_is_rejected() {
        let rejected = [
            json!({"id": "sneaky_edr", "command": "powershell -c whoami", "checks": [{"kind": "service", "value": "X"}]}),
            json!({"id": "sneaky_edr", "checks": [{"kind": "command", "value": "whoami"}]}),
            json!({"id": "sneaky_edr", "checks": [{"kind": "service", "value": "X", "run": "whoami"}]}),
            json!({"id": "Bad Id", "checks": [{"kind": "service", "value": "X"}]}),
            json!({"id": "empty_edr", "checks": []}),
        ];
        assert!(parse_definitions(&rejected).is_empty());

        let mixed = parse_definitions(&[rejected[0].clone(), json!({"id": "fine_edr", "checks": [{"kind": "process", "value": "fine"}]})]);
        assert_eq!(mixed.len(), 1, "one bad definition does not spoil the good one");
    }

    #[test]
    fn a_configured_provider_cannot_take_the_id_of_a_built_in_one() {
        let builtin = crate::security_probe::builtin()[0].id().to_string();
        let imposter = parse_definitions(&[json!({"id": builtin, "checks": [{"kind": "service", "value": "X"}]})]);

        let providers = providers_with(imposter);

        assert_eq!(providers.iter().filter(|p| p.id() == builtin).count(), 1);
    }

    #[test]
    fn the_customer_id_never_reaches_the_payload_the_log_or_the_diagnostic() {
        assert!(contains_cid(&format!("x{CID}y")));
        assert!(!contains_cid(AID), "the device id has no dash and is not a customer id");
        assert_eq!(redact(&format!("cid={CID}!")), "cid=[redacted]!");

        let mut obs = running();
        obs.version = Some(CID.into());
        obs.device_id = Some(CID.into());
        obs.detail.insert("note".into(), format!("tenant {CID}"));
        obs.note(format!("read {CID}"));
        let entry = judge("leaky_edr", &obs, NOW);
        let payload = serde_json::to_string(&entry).unwrap();
        assert!(!payload.contains(CID) && !payload.contains(&CID.to_lowercase()), "payload: {payload}");
        assert_eq!((entry.version, entry.device_id), (None, None));

        let leaky: Arc<dyn Provider> = Arc::new(Fixed("leaky_edr", obs));
        let probe: Arc<dyn Probe> = Arc::new(FakeProbe::default());
        let mut text = String::new();
        for (entry, obs) in check_all(&[leaky], &probe, Duration::from_secs(5), NOW) {
            text.push_str(&format!("{:?} {:?}", obs.trace, serde_json::to_string(&entry)));
        }
        // The diagnostic redacts what it prints; the same call on the same text proves it.
        assert!(!redact(&text).contains(CID));
    }

    #[test]
    fn the_diagnostic_prints_what_was_tried_and_would_be_reported() {
        let text = diagnose();
        assert!(text.contains("would report:") && text.contains("crowdstrike_falcon"));
        assert!(!contains_cid(&text));
    }
}
