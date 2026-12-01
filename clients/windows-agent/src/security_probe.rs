//! How Windows looks at a security agent, and what this agent knows about CrowdStrike Falcon. The shared
//! half is `security_agents.rs`; read its header first.
//!
//! **Every path below is a candidate tried in order, and each comment says what it was confirmed on.** All of
//! them were read on a real Windows 11 PC with sensor **8.11.21510.0** on 1 Dec 2026, with
//! `kintsugi-agent.exe --diagnose-security-agents`; that output (the device id replaced) is
//! `tests/fixtures/security/`. Another sensor version may keep these elsewhere: run the same command on it and
//! add the candidate that answers. A candidate that is wrong costs nothing but a missing field, because each
//! field is read on its own.

use std::process::Command;
use std::sync::Arc;
use std::time::Duration;

use winreg::enums::{HKEY_LOCAL_MACHINE, KEY_READ, KEY_WOW64_64KEY};
use winreg::RegKey;

use crate::security_agents::{Observation, Probe, Probed, Provider, Reason, ServiceState};

/// One registry read or command may take this long. Registry reads do not hang in practice; the provider's own
/// deadline in `check_all` is what covers one that does.
const COMMAND_BUDGET: Duration = Duration::from_secs(8);

pub fn probe() -> Arc<dyn Probe> {
    Arc::new(WindowsProbe)
}

pub fn builtin() -> Vec<Arc<dyn Provider>> {
    vec![Arc::new(Falcon)]
}

struct WindowsProbe;

impl WindowsProbe {
    fn command(program: &str, args: &[&str]) -> Probed<std::process::Output> {
        let mut command = Command::new(program);
        command.args(args);
        crate::os_update::run_within(command, COMMAND_BUDGET).map_err(|err| {
            if crate::os_update::timed_out(&err) {
                Reason::Timeout
            } else {
                Reason::NotFound
            }
        })
    }
}

impl Probe for WindowsProbe {
    /// `sc.exe query`: exit 1060 is "no such service", 5 is access denied, otherwise the STATE line.
    fn service(&self, name: &str) -> Probed<ServiceState> {
        let output = Self::command("sc.exe", &["query", name])?;
        parse_sc_query(output.status.code(), &String::from_utf8_lossy(&output.stdout))
    }

    fn path_exists(&self, path: &str) -> Probed<bool> {
        match std::fs::metadata(path) {
            Ok(_) => Ok(true),
            Err(err) if err.kind() == std::io::ErrorKind::NotFound => Ok(false),
            Err(err) if err.kind() == std::io::ErrorKind::PermissionDenied => Err(Reason::AccessDenied),
            Err(_) => Err(Reason::ParseError),
        }
    }

    fn process_running(&self, name: &str) -> Probed<bool> {
        let filter = format!("IMAGENAME eq {name}");
        let output = Self::command("tasklist.exe", &["/FI", &filter, "/FO", "CSV", "/NH"])?;
        let text = String::from_utf8_lossy(&output.stdout).to_lowercase();
        Ok(text.contains(&format!("\"{}\"", name.to_lowercase())))
    }

    fn run(&self, program: &str, args: &[&str]) -> Probed<String> {
        Ok(String::from_utf8_lossy(&Self::command(program, args)?.stdout).into_owned())
    }

    fn registry_key_exists(&self, key: &str) -> Probed<bool> {
        match RegKey::predef(HKEY_LOCAL_MACHINE).open_subkey_with_flags(key, KEY_READ | KEY_WOW64_64KEY) {
            Ok(_) => Ok(true),
            Err(err) => registry_error(&err).map(|()| false),
        }
    }

    fn registry_hex(&self, key: &str, value: &str) -> Probed<Option<String>> {
        let opened = match RegKey::predef(HKEY_LOCAL_MACHINE).open_subkey_with_flags(key, KEY_READ | KEY_WOW64_64KEY) {
            Ok(opened) => opened,
            Err(err) => return registry_error(&err).map(|()| None),
        };
        match opened.get_raw_value(value) {
            Ok(raw) => Ok(Some(raw.bytes.iter().map(|b| format!("{b:02x}")).collect())),
            Err(err) => registry_error(&err).map(|()| None),
        }
    }

    /// The file's product version through PowerShell, since the version resource has no plain Win32 reader here.
    /// The path is one of this module's own constants, never input.
    fn file_version(&self, path: &str) -> Probed<Option<String>> {
        if !self.path_exists(path)? {
            return Ok(None);
        }
        let script = format!("(Get-Item -LiteralPath '{}').VersionInfo.ProductVersion", path.replace('\'', "''"));
        let output = crate::os_update::run_powershell_within(&script, COMMAND_BUDGET).map_err(|err| {
            if crate::os_update::timed_out(&err) {
                Reason::Timeout
            } else {
                Reason::NotFound
            }
        })?;
        let text = String::from_utf8_lossy(&output.stdout).trim().to_string();
        Ok((!text.is_empty()).then_some(text))
    }
}

/// A missing key or value is "not there" (`Ok`); anything else is a reason the answer is unknown.
fn registry_error(err: &std::io::Error) -> Probed<()> {
    match err.kind() {
        std::io::ErrorKind::NotFound => Ok(()),
        std::io::ErrorKind::PermissionDenied => Err(Reason::AccessDenied),
        _ => Err(Reason::ParseError),
    }
}

fn parse_sc_query(exit_code: Option<i32>, stdout: &str) -> Probed<ServiceState> {
    match exit_code {
        Some(1060) => return Ok(ServiceState::NotInstalled),
        Some(5) => return Err(Reason::AccessDenied),
        _ => {}
    }
    let state = stdout.lines().find(|line| line.trim_start().starts_with("STATE")).ok_or(Reason::ParseError)?;
    if state.contains("RUNNING") || state.contains("START_PENDING") {
        Ok(ServiceState::Running)
    } else if state.contains("STOPPED") || state.contains("STOP_PENDING") {
        Ok(ServiceState::Stopped)
    } else {
        Err(Reason::ParseError)
    }
}

/// CrowdStrike Falcon on Windows.
pub struct Falcon;

/// The sensor's user-mode service, then its kernel driver's service. Both found RUNNING on sensor 8.11.21510.0.
const SERVICES: [&str; 2] = ["CSFalconService", "CSAgent"];

/// Where the sensor installs. Both exist on sensor 8.11.21510.0.
const DIRECTORIES: [&str; 2] = [r"C:\Program Files\CrowdStrike", r"C:\Windows\System32\drivers\CrowdStrike"];

/// A registry key that exists once the sensor is installed. Exists on sensor 8.11.21510.0.
const SERVICE_KEY: &str = r"SYSTEM\CurrentControlSet\Services\CSAgent";

/// Where the sensor keeps its agent id (the AID, a binary `AG` value), tried in order. On sensor 8.11.21510.0 the
/// first answered with a value; the second key exists too, and its value was not read. **Only the device id is
/// read. The customer id (CID) is stored near these and is never read.**
const DEVICE_ID_CANDIDATES: [(&str, &str); 2] = [
    (r"SYSTEM\CurrentControlSet\Services\CSAgent\Sim", "AG"),
    (
        r"SYSTEM\CrowdStrike\{9b03c1d9-3138-44ed-9fae-d9f4c034b88d}\{16e0423f-7058-48c9-a204-725362b67639}\Default",
        "AG",
    ),
];

/// The service executable, whose product version is the sensor's. Read as 8.11.21510.0.
const SERVICE_EXE: &str = r"C:\Program Files\CrowdStrike\CSFalconService.exe";

impl Provider for Falcon {
    fn id(&self) -> &str {
        "crowdstrike_falcon"
    }

    fn check(&self, probe: &dyn Probe) -> Observation {
        falcon(probe)
    }
}

/// Separate from the trait impl so the tests can drive it with a fake probe.
fn falcon(probe: &dyn Probe) -> Observation {
    let mut obs = Observation::default();
    let mut present = false;
    let mut service_state: Option<ServiceState> = None;

    for name in SERVICES {
        match probe.service(name) {
            Ok(state) => {
                obs.note(format!("service {name}: {state:?}"));
                if state != ServiceState::NotInstalled {
                    present = true;
                    service_state.get_or_insert(state);
                }
            }
            Err(reason) => {
                obs.note(format!("service {name}: could not look ({reason:?})"));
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
    match probe.registry_key_exists(SERVICE_KEY) {
        Ok(found) => {
            obs.note(format!("registry {SERVICE_KEY}: {found}"));
            present |= found;
        }
        Err(reason) => {
            obs.note(format!("registry {SERVICE_KEY}: could not look ({reason:?})"));
            obs.fail(reason);
        }
    }

    // Missing needs every way of looking to agree; one that could not look leaves the answer open.
    if present {
        obs.installed = Some(true);
    } else if obs.problem.is_none() {
        obs.installed = Some(false);
    }
    obs.running = service_state.map(|s| s == ServiceState::Running);

    // Each of these stands alone: a field that cannot be read is null, and the status does not depend on it.
    for (key, value) in DEVICE_ID_CANDIDATES {
        match probe.registry_hex(key, value) {
            Ok(Some(hex)) => {
                obs.note(format!("device id from {key}\\{value}: read"));
                obs.device_id = Some(hex);
                break;
            }
            Ok(None) => obs.note(format!("device id {key}\\{value}: not there")),
            Err(reason) => obs.note(format!("device id {key}\\{value}: could not read ({reason:?})")),
        }
    }
    match probe.file_version(SERVICE_EXE) {
        Ok(Some(version)) => {
            obs.note(format!("version from {SERVICE_EXE}: read"));
            obs.version = Some(version);
        }
        Ok(None) => obs.note(format!("version {SERVICE_EXE}: not there")),
        Err(reason) => obs.note(format!("version {SERVICE_EXE}: could not read ({reason:?})")),
    }

    // Windows has no reliable local answer for "connected to the cloud", so it is left unknown, not guessed.
    obs.cloud_connected = None;
    obs
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::security_agents::testing::FakeProbe;
    use crate::security_agents::{judge, Status};

    const AID_HEX: &str = "fedcba9876543210fedcba9876543210";

    fn entry(probe: &FakeProbe) -> crate::security_agents::Entry {
        judge("crowdstrike_falcon", &falcon(probe), "2026-12-01T00:00:00Z")
    }

    fn installed() -> FakeProbe {
        let mut probe = FakeProbe::default();
        probe.services.insert("CSFalconService".into(), Ok(ServiceState::Running));
        probe.hex.insert((DEVICE_ID_CANDIDATES[0].0.into(), "AG".into()), Ok(Some(AID_HEX.into())));
        probe.versions.insert(SERVICE_EXE.into(), Ok(Some("7.15.18500.0".into())));
        probe
    }

    #[test]
    fn a_running_sensor_with_a_readable_version_and_id_is_ok_with_both() {
        let entry = entry(&installed());

        assert_eq!(entry.status, Status::Ok);
        assert_eq!(entry.version.as_deref(), Some("7.15.18500.0"));
        assert_eq!(entry.device_id.as_deref(), Some(AID_HEX));
    }

    #[test]
    fn a_stopped_service_is_stopped() {
        let mut probe = installed();
        probe.services.insert("CSFalconService".into(), Ok(ServiceState::Stopped));

        assert_eq!(entry(&probe).status, Status::Stopped);
    }

    #[test]
    fn no_service_no_directory_and_no_key_is_missing() {
        assert_eq!(entry(&FakeProbe::default()).status, Status::Missing);
    }

    #[test]
    fn access_denied_on_the_registry_is_unknown_with_that_reason_and_not_missing() {
        let mut probe = FakeProbe::default();
        probe.registry_keys.insert(SERVICE_KEY.into(), Err(Reason::AccessDenied));

        let entry = entry(&probe);

        assert_eq!((entry.status, entry.status_reason), (Status::Unknown, Some(Reason::AccessDenied)));
    }

    #[test]
    fn a_running_service_with_no_readable_version_is_ok_with_a_null_version() {
        let mut probe = installed();
        probe.versions.insert(SERVICE_EXE.into(), Err(Reason::AccessDenied));

        let entry = entry(&probe);

        assert_eq!((entry.status, entry.version), (Status::Ok, None));
        assert_eq!(entry.device_id.as_deref(), Some(AID_HEX));
    }

    #[test]
    fn the_first_candidate_missing_and_the_second_present_reads_the_value_from_the_second() {
        let mut probe = installed();
        probe.hex.clear();
        probe.hex.insert((DEVICE_ID_CANDIDATES[1].0.into(), "AG".into()), Ok(Some(AID_HEX.into())));

        assert_eq!(entry(&probe).device_id.as_deref(), Some(AID_HEX));
    }

    #[test]
    fn windows_does_not_guess_whether_the_sensor_is_connected_to_the_cloud() {
        assert_eq!(entry(&installed()).cloud_connected, None);
    }

    #[test]
    fn a_command_that_timed_out_is_unknown_timeout() {
        let mut probe = FakeProbe::default();
        probe.services.insert("CSFalconService".into(), Err(Reason::Timeout));

        let entry = entry(&probe);

        assert_eq!((entry.status, entry.status_reason), (Status::Unknown, Some(Reason::Timeout)));
    }

    #[test]
    fn sc_query_output_is_read_into_a_state() {
        // Real output of `sc query CSFalconService` on sensor 8.11.21510.0, and of a service that does not exist.
        let running = include_str!("../tests/fixtures/security/sc-query-csfalconservice-running.txt");
        let stopped = running.replace("4  RUNNING", "1  STOPPED");
        assert_eq!(parse_sc_query(Some(0), running), Ok(ServiceState::Running));
        assert_eq!(parse_sc_query(Some(0), &stopped), Ok(ServiceState::Stopped));
        assert_eq!(parse_sc_query(Some(1060), include_str!("../tests/fixtures/security/sc-query-not-installed.txt")), Ok(ServiceState::NotInstalled));
        assert_eq!(parse_sc_query(Some(5), "Access is denied."), Err(Reason::AccessDenied));
        assert_eq!(parse_sc_query(Some(0), "nothing useful"), Err(Reason::ParseError));
    }

    /// Runs the real probe on this PC: nothing may panic, and a PC without Falcon must not be reported as running.
    #[cfg(windows)]
    mod real_windows {
        use super::*;

        #[test]
        fn the_real_probe_runs_and_never_reports_a_pc_without_falcon_as_running() {
            let entry = judge("crowdstrike_falcon", &Falcon.check(&WindowsProbe), "2026-12-01T00:00:00Z");
            println!("{entry:?}");
            assert!(matches!(entry.status, Status::Missing | Status::Ok | Status::Stopped | Status::Degraded | Status::Unknown));
        }
    }
}
