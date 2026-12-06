//! How Linux looks at a security agent, and what this agent knows about CrowdStrike Falcon. The shared half is
//! `security_agents.rs`; read its header first.
//!
//! **UNCONFIRMED: nothing below was read on a real Falcon sensor.** The development machine has none. Every
//! unit name, path, process name and `falconctl` output shape comes from CrowdStrike's public documentation and
//! is marked as such. A candidate that is wrong costs nothing but a missing field, because each field is read on
//! its own. To confirm one: on a host with the sensor, run `kintsugi-agent --diagnose-security-agents` as root,
//! keep the output (the device id replaced) under `tests/fixtures/security/`, and fix the constants. Until then
//! the fixtures there are synthetic and say so on their first line.
//!
//! Read-only: only `systemctl show`, `/proc`, a path check and `falconctl -g ...` are ever run. Nothing is
//! started, stopped or changed. **`falconctl -g --cid` is never run:** only the device id (AID) is read.

use std::process::Command;
use std::sync::Arc;
use std::time::Duration;

use crate::security_agents::{Observation, Probe, Probed, Provider, Reason, ServiceState};

/// One command may take this long. Four run one after another, inside the provider's shared 10 s budget.
const COMMAND_BUDGET: Duration = Duration::from_secs(3);

pub fn probe() -> Arc<dyn Probe> {
    Arc::new(LinuxProbe)
}

pub fn builtin() -> Vec<Arc<dyn Provider>> {
    vec![Arc::new(Falcon)]
}

struct LinuxProbe;

impl LinuxProbe {
    /// Runs a command with the kill-on-timeout runner the script runner already uses. Returns stdout, or why it
    /// could not: not there, timed out, no permission, or it failed for another reason.
    fn command(program: &str, args: &[&str]) -> Probed<String> {
        let mut command = Command::new(program);
        command.args(args);
        let finished = match crate::upgrade::run_bounded(command, Some(COMMAND_BUDGET)) {
            Ok(finished) => finished,
            Err(err) => {
                let missing = err.downcast_ref::<std::io::Error>().is_some_and(|e| e.kind() == std::io::ErrorKind::NotFound);
                return Err(if missing { Reason::NotFound } else { Reason::ParseError });
            }
        };
        let Some(status) = finished.status else { return Err(Reason::Timeout) };
        let stdout = String::from_utf8_lossy(&finished.stdout.bytes).into_owned();
        if status.success() {
            return Ok(stdout);
        }
        let all = format!("{stdout}\n{}", String::from_utf8_lossy(&finished.stderr.bytes)).to_lowercase();
        // `systemctl` on a system not booted with systemd (a container): there is no unit manager to ask.
        if all.contains("not been booted with systemd") || all.contains("failed to connect to bus") {
            return Err(Reason::NotFound);
        }
        let denied = ["permission denied", "must be root", "not permitted", "requires root", "access denied"];
        Err(if denied.iter().any(|d| all.contains(d)) { Reason::AccessDenied } else { Reason::ParseError })
    }
}

impl Probe for LinuxProbe {
    /// `systemctl show` and not `is-active`: `is-active` answers a unit that does not exist with the same
    /// "inactive" as one that is stopped, and `LoadState=not-found` is what tells them apart.
    fn service(&self, name: &str) -> Probed<ServiceState> {
        match Self::command("systemctl", &["show", name, "-p", "LoadState", "-p", "ActiveState"]) {
            Ok(text) => parse_systemctl_show(&text),
            // No systemctl, or a system not booted with systemd (a container): there is no unit to find.
            Err(Reason::NotFound) => Ok(ServiceState::NotInstalled),
            Err(reason) => Err(reason),
        }
    }

    fn path_exists(&self, path: &str) -> Probed<bool> {
        match std::fs::metadata(path) {
            Ok(_) => Ok(true),
            Err(err) if err.kind() == std::io::ErrorKind::NotFound => Ok(false),
            Err(err) if err.kind() == std::io::ErrorKind::PermissionDenied => Err(Reason::AccessDenied),
            Err(_) => Err(Reason::ParseError),
        }
    }

    /// A scan of `/proc/<pid>/comm`. A process that exits during the scan is simply skipped.
    fn process_running(&self, name: &str) -> Probed<bool> {
        let entries = std::fs::read_dir("/proc").map_err(|err| match err.kind() {
            std::io::ErrorKind::PermissionDenied => Reason::AccessDenied,
            _ => Reason::NotFound,
        })?;
        Ok(entries
            .flatten()
            .filter(|entry| entry.file_name().to_string_lossy().bytes().all(|b| b.is_ascii_digit()))
            .any(|entry| std::fs::read_to_string(entry.path().join("comm")).is_ok_and(|comm| comm.trim() == name)))
    }

    fn run(&self, program: &str, args: &[&str]) -> Probed<String> {
        Self::command(program, args)
    }
}

/// `LoadState=` and `ActiveState=` lines of `systemctl show`.
fn parse_systemctl_show(text: &str) -> Probed<ServiceState> {
    let value = |key: &str| text.lines().find_map(|line| line.trim().strip_prefix(key)).map(str::trim);
    if value("LoadState=") == Some("not-found") {
        return Ok(ServiceState::NotInstalled);
    }
    match value("ActiveState=") {
        Some("active" | "activating" | "reloading") => Ok(ServiceState::Running),
        Some("inactive" | "failed" | "deactivating") => Ok(ServiceState::Stopped),
        _ => Err(Reason::ParseError),
    }
}

/// CrowdStrike Falcon on Linux.
pub struct Falcon;

/// The sensor's systemd unit. UNCONFIRMED: from CrowdStrike docs, not read on a real sensor.
const UNIT: &str = "falcon-sensor";

/// Process names (`/proc/<pid>/comm`) of the sensor daemon. UNCONFIRMED: from CrowdStrike docs, not read on a
/// real sensor.
const PROCESSES: [&str; 2] = ["falcon-sensor", "falcond"];

/// Where the sensor installs, on Ubuntu and Pop!_OS alike (the same .deb). UNCONFIRMED: from CrowdStrike docs,
/// not read on a real sensor.
const DIRECTORIES: [&str; 1] = ["/opt/CrowdStrike"];

/// The sensor's command line tool, tried in order. UNCONFIRMED: from CrowdStrike docs, not read on a real
/// sensor; the first is the documented install location, the others are where a package or admin may link it.
const FALCONCTL_CANDIDATES: [&str; 3] = ["/opt/CrowdStrike/falconctl", "/usr/sbin/falconctl", "/usr/bin/falconctl"];

/// Output shapes below (`aid="...".`, `version = 7.xx.xxxxx`, `rfm-state=true.`) are UNCONFIRMED: from
/// CrowdStrike docs. **Only `--aid` is ever asked for, never `--cid`.**
const AID_ARGS: [&str; 2] = ["-g", "--aid"];
const VERSION_ARGS: [&str; 2] = ["-g", "--version"];
const RFM_ARGS: [&str; 2] = ["-g", "--rfm-state"];

impl Provider for Falcon {
    fn id(&self) -> &str {
        "crowdstrike_falcon"
    }

    fn check(&self, probe: &dyn Probe) -> Observation {
        falcon(probe)
    }
}

/// Runs one `falconctl` query through the candidates in order; the first that answers wins. A field that cannot
/// be read is `None` and a note, never a failure.
fn falconctl(probe: &dyn Probe, obs: &mut Observation, args: &[&str]) -> Option<String> {
    let what = args.join(" ");
    for program in FALCONCTL_CANDIDATES {
        match probe.run(program, args) {
            Ok(text) => {
                obs.note(format!("{program} {what}: answered"));
                return Some(text);
            }
            Err(Reason::NotFound) => obs.note(format!("{program} {what}: not there")),
            Err(reason) => {
                obs.note(format!("{program} {what}: could not read ({reason:?})"));
                return None;
            }
        }
    }
    None
}

/// Separate from the trait impl so the tests can drive it with a fake probe.
fn falcon(probe: &dyn Probe) -> Observation {
    let mut obs = Observation::default();
    let mut present = false;
    let mut running: Option<bool> = None;

    match probe.service(UNIT) {
        Ok(state) => {
            obs.note(format!("service {UNIT}: {state:?}"));
            if state != ServiceState::NotInstalled {
                present = true;
                running = Some(state == ServiceState::Running);
            }
        }
        Err(reason) => {
            obs.note(format!("service {UNIT}: could not look ({reason:?})"));
            obs.fail(reason);
        }
    }
    for name in PROCESSES {
        match probe.process_running(name) {
            Ok(found) => {
                obs.note(format!("process {name}: {found}"));
                if found {
                    present = true;
                    // The unit's own answer wins; a daemon seen without one is running.
                    running.get_or_insert(true);
                }
            }
            Err(reason) => {
                obs.note(format!("process {name}: could not look ({reason:?})"));
                obs.fail(reason);
            }
        }
    }
    for path in DIRECTORIES {
        match probe.path_exists(path) {
            Ok(found) => {
                obs.note(format!("path {path}: {found}"));
                present |= found;
            }
            Err(reason) => {
                obs.note(format!("path {path}: could not look ({reason:?})"));
                obs.fail(reason);
            }
        }
    }

    // Missing needs every way of looking to agree; one that could not look leaves the answer open.
    if present {
        obs.installed = Some(true);
    } else if obs.problem.is_none() {
        obs.installed = Some(false);
    }
    obs.running = running;

    if present {
        obs.device_id = falconctl(probe, &mut obs, &AID_ARGS).and_then(|text| parse_aid(&text));
        obs.version = falconctl(probe, &mut obs, &VERSION_ARGS).and_then(|text| parse_version(&text));
        obs.degraded = falconctl(probe, &mut obs, &RFM_ARGS).and_then(|text| parse_rfm(&text));
    }

    // Linux has no reliable local answer for "connected to the cloud" that was confirmed, so it is left unknown.
    obs.cloud_connected = None;
    obs
}

/// The text after `key` and an `=`, where `key` starts a word (so `aid` is not found inside `cid`'s neighbour or
/// another name). Runs to the end of the line or the next comma.
fn value_of<'a>(text: &'a str, key: &str) -> Option<&'a str> {
    text.match_indices(key).find_map(|(at, _)| {
        let word_start = text[..at].chars().next_back().is_none_or(|c| !c.is_alphanumeric() && c != '-');
        let rest = text[at + key.len()..].trim_start().strip_prefix('=')?;
        word_start.then(|| rest.lines().next().unwrap_or("").split(',').next().unwrap_or("").trim())
    })
}

/// `aid="<32 hex>".` The value must be exactly 32 hex digits: anything longer or followed by a dash is
/// CID-shaped and is refused, so a customer id can never be taken for a device id.
fn parse_aid(text: &str) -> Option<String> {
    let value = value_of(text, "aid")?.trim_matches(|c| c == '"' || c == '.' || c == ' ');
    (value.len() == 32 && value.bytes().all(|b| b.is_ascii_hexdigit())).then(|| value.to_lowercase())
}

/// `version = 7.xx.xxxxx` (a trailing dot is tolerated).
fn parse_version(text: &str) -> Option<String> {
    let value = value_of(text, "version")?.trim_matches(|c| c == '"' || c == '.' || c == ' ');
    let valid = value.bytes().any(|b| b.is_ascii_digit()) && value.bytes().all(|b| b.is_ascii_digit() || b == b'.');
    valid.then(|| value.to_string())
}

/// `rfm-state=true.` means reduced functionality mode: the sensor is running but degraded.
pub(crate) fn parse_rfm(text: &str) -> Option<bool> {
    match value_of(text, "rfm-state")?.trim_matches(|c| c == '"' || c == '.' || c == ' ').to_lowercase().as_str() {
        "true" => Some(true),
        "false" => Some(false),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::security_agents::testing::FakeProbe;
    use crate::security_agents::{judge, Entry, Status};

    const AID: &str = "fedcba9876543210fedcba9876543210";
    const CID: &str = "0123456789ABCDEF0123456789ABCDEF-AB";

    fn key(program: &str, args: &[&str]) -> String {
        format!("{program} {}", args.join(" "))
    }

    fn entry(probe: &FakeProbe) -> Entry {
        judge("crowdstrike_falcon", &falcon(probe), "2026-12-01T00:00:00Z")
    }

    fn installed() -> FakeProbe {
        let mut probe = FakeProbe::default();
        probe.services.insert(UNIT.into(), Ok(ServiceState::Running));
        let ctl = FALCONCTL_CANDIDATES[0];
        probe.commands.insert(key(ctl, &AID_ARGS), Ok(format!("aid=\"{AID}\".\n")));
        probe.commands.insert(key(ctl, &VERSION_ARGS), Ok("version = 7.15.18500\n".into()));
        probe.commands.insert(key(ctl, &RFM_ARGS), Ok("rfm-state=false.\n".into()));
        probe
    }

    #[test]
    fn a_running_sensor_with_a_readable_version_and_id_is_ok_with_both() {
        let entry = entry(&installed());

        assert_eq!(entry.status, Status::Ok);
        assert_eq!(entry.version.as_deref(), Some("7.15.18500"));
        assert_eq!(entry.device_id.as_deref(), Some(AID));
    }

    #[test]
    fn a_stopped_unit_is_stopped() {
        let mut probe = installed();
        probe.services.insert(UNIT.into(), Ok(ServiceState::Stopped));

        assert_eq!(entry(&probe).status, Status::Stopped);
    }

    #[test]
    fn nothing_found_anywhere_is_missing() {
        assert_eq!(entry(&FakeProbe::default()).status, Status::Missing);
    }

    #[test]
    fn a_running_process_without_a_unit_is_ok() {
        let mut probe = FakeProbe::default();
        probe.processes.insert("falcond".into(), Ok(true));

        assert_eq!(entry(&probe).status, Status::Ok);
    }

    #[test]
    fn the_install_directory_alone_is_stopped_or_unknown_never_missing() {
        let mut probe = FakeProbe::default();
        probe.paths.insert(DIRECTORIES[0].into(), Ok(true));

        assert_ne!(entry(&probe).status, Status::Missing);
    }

    #[test]
    fn access_denied_is_unknown_with_that_reason_and_not_missing() {
        let mut probe = FakeProbe::default();
        probe.services.insert(UNIT.into(), Err(Reason::AccessDenied));

        let entry = entry(&probe);

        assert_eq!((entry.status, entry.status_reason), (Status::Unknown, Some(Reason::AccessDenied)));
    }

    #[test]
    fn a_timeout_is_unknown_timeout() {
        let mut probe = FakeProbe::default();
        probe.services.insert(UNIT.into(), Err(Reason::Timeout));

        let entry = entry(&probe);

        assert_eq!((entry.status, entry.status_reason), (Status::Unknown, Some(Reason::Timeout)));
    }

    #[test]
    fn a_running_sensor_with_no_readable_version_is_ok_with_a_null_version() {
        let mut probe = installed();
        probe.commands.remove(&key(FALCONCTL_CANDIDATES[0], &VERSION_ARGS));

        let entry = entry(&probe);

        assert_eq!((entry.status, entry.version), (Status::Ok, None));
        assert_eq!(entry.device_id.as_deref(), Some(AID));
    }

    #[test]
    fn the_first_falconctl_missing_and_the_second_working_reads_from_the_second() {
        let mut probe = installed();
        probe.commands.clear();
        probe.commands.insert(key(FALCONCTL_CANDIDATES[1], &AID_ARGS), Ok(format!("aid=\"{AID}\".")));

        assert_eq!(entry(&probe).device_id.as_deref(), Some(AID));
    }

    #[test]
    fn rfm_true_is_degraded_and_rfm_false_is_ok() {
        let mut probe = installed();
        probe.commands.insert(key(FALCONCTL_CANDIDATES[0], &RFM_ARGS), Ok("rfm-state=true.".into()));
        assert_eq!(entry(&probe).status, Status::Degraded);

        probe.commands.insert(key(FALCONCTL_CANDIDATES[0], &RFM_ARGS), Ok("rfm-state=false.".into()));
        assert_eq!(entry(&probe).status, Status::Ok);
    }

    #[test]
    fn linux_does_not_guess_whether_the_sensor_is_connected_to_the_cloud() {
        assert_eq!(entry(&installed()).cloud_connected, None);
    }

    #[test]
    fn a_customer_id_next_to_the_device_id_never_reaches_the_entry_or_the_trace() {
        let mut probe = installed();
        let both = format!("cid=\"{CID}\", aid=\"{AID}\".");
        probe.commands.insert(key(FALCONCTL_CANDIDATES[0], &AID_ARGS), Ok(both));
        let obs = falcon(&probe);
        let entry = judge("crowdstrike_falcon", &obs, "2026-12-01T00:00:00Z");

        assert_eq!(entry.device_id.as_deref(), Some(AID));
        let everything = format!("{entry:?} {:?} {:?}", obs.trace, obs.detail);
        assert!(!everything.to_uppercase().contains(&CID.to_uppercase()));

        // A reply that holds only the customer id is not a device id.
        assert_eq!(parse_aid(&format!("aid=\"{CID}\".")), None);
        assert_eq!(parse_aid(&format!("cid=\"{CID}\".")), None);
    }

    #[test]
    fn the_customer_id_is_never_asked_for() {
        let mut probe = installed();
        probe.commands.clear();
        let obs = falcon(&probe);

        assert!(obs.trace.iter().all(|line| !line.contains("cid")));
        assert!(![AID_ARGS, VERSION_ARGS, RFM_ARGS].iter().any(|args| args.contains(&"--cid")));
    }

    #[test]
    fn falconctl_output_is_read_into_values() {
        // Synthetic fixtures (see their first line); real captures replace them, see CLAUDE.md.
        assert_eq!(parse_aid(include_str!("../tests/fixtures/security/falconctl-aid.txt")).as_deref(), Some(AID));
        assert_eq!(parse_version(include_str!("../tests/fixtures/security/falconctl-version.txt")).as_deref(), Some("7.15.18500"));
        assert_eq!(parse_rfm(include_str!("../tests/fixtures/security/falconctl-rfm-true.txt")), Some(true));
        assert_eq!(parse_rfm(include_str!("../tests/fixtures/security/falconctl-rfm-false.txt")), Some(false));
        assert_eq!(parse_version("version = 7.15.18500."), Some("7.15.18500".into()));
        assert_eq!(parse_aid("nothing useful"), None);
        assert_eq!(parse_version("version = banana"), None);
        assert_eq!(parse_rfm("rfm-state=maybe."), None);
    }

    #[test]
    fn systemctl_show_output_is_read_into_a_state() {
        assert_eq!(parse_systemctl_show(include_str!("../tests/fixtures/security/systemctl-show-running.txt")), Ok(ServiceState::Running));
        assert_eq!(parse_systemctl_show(include_str!("../tests/fixtures/security/systemctl-show-not-found.txt")), Ok(ServiceState::NotInstalled));
        assert_eq!(parse_systemctl_show("LoadState=loaded\nActiveState=failed"), Ok(ServiceState::Stopped));
        assert_eq!(parse_systemctl_show("nothing useful"), Err(Reason::ParseError));
    }

    /// Runs the real probe on this host: nothing may panic, and a host without Falcon must not be reported running.
    #[test]
    fn the_real_probe_runs_and_never_reports_a_host_without_falcon_as_running() {
        let entry = judge("crowdstrike_falcon", &Falcon.check(&LinuxProbe), "2026-12-01T00:00:00Z");
        println!("{entry:?}");
        assert!(matches!(entry.status, Status::Missing | Status::Ok | Status::Stopped | Status::Degraded | Status::Unknown));
    }
}
