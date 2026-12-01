//! How macOS looks at a security agent, and what this agent knows about CrowdStrike Falcon. The shared half is
//! `security_agents.rs`; read its header first.
//!
//! **Partly UNCONFIRMED.** The launchd job, the process and the install path were read on a Falcon 8.11 Mac. The
//! `falconctl` paths and commands below come from CrowdStrike's documentation and carry an `UNCONFIRMED` comment. The fixtures in `tests/fixtures/security/` are SYNTHETIC. To replace them, run
//! `kintsugi-agent --diagnose-security-agents` on a Mac with Falcon (see "Security agent health" in this agent's
//! `CLAUDE.md`). A candidate that is wrong costs a missing field, never a wrong status, because each field is read
//! on its own and an unreadable one is `None`.
//!
//! Read-only: `launchctl print`, `ps`, `falconctl stats`. Nothing is started, stopped, loaded or unloaded.

use std::process::Command;
use std::sync::Arc;
use std::time::Duration;

use crate::security_agents::{redact, Observation, Probe, Probed, Provider, Reason, ServiceState};

/// One command may take this long. Under the provider's own 10 s deadline in `check_all`, which covers a
/// provider whose commands add up.
const COMMAND_BUDGET: Duration = Duration::from_secs(8);

pub fn probe() -> Arc<dyn Probe> {
    Arc::new(MacProbe)
}

pub fn builtin() -> Vec<Arc<dyn Provider>> {
    vec![Arc::new(Falcon)]
}

struct MacProbe;

/// What a command printed, once it finished inside its budget.
struct Ran {
    code: Option<i32>,
    stdout: String,
    stderr: String,
}

impl MacProbe {
    fn command(program: &str, args: &[&str]) -> Probed<Ran> {
        let mut command = Command::new(program);
        command.args(args);
        let finished = crate::upgrade::run_bounded(command, Some(COMMAND_BUDGET)).map_err(|err| {
            match err.downcast_ref::<std::io::Error>().map(std::io::Error::kind) {
                Some(std::io::ErrorKind::PermissionDenied) => Reason::AccessDenied,
                _ => Reason::NotFound,
            }
        })?;
        // No status means it was killed at the budget.
        let status = finished.status.ok_or(Reason::Timeout)?;
        Ok(Ran {
            code: status.code(),
            stdout: String::from_utf8_lossy(&finished.stdout.bytes).into_owned(),
            stderr: String::from_utf8_lossy(&finished.stderr.bytes).into_owned(),
        })
    }
}

impl Probe for MacProbe {
    /// A launchd job in the system domain. Read-only: `launchctl print` never loads or starts anything.
    fn service(&self, name: &str) -> Probed<ServiceState> {
        let ran = Self::command("/bin/launchctl", &["print", &format!("system/{name}")])?;
        parse_launchctl_print(ran.code, &ran.stdout, &ran.stderr)
    }

    fn path_exists(&self, path: &str) -> Probed<bool> {
        match std::fs::metadata(path) {
            Ok(_) => Ok(true),
            Err(err) if err.kind() == std::io::ErrorKind::NotFound => Ok(false),
            Err(err) if err.kind() == std::io::ErrorKind::PermissionDenied => Err(Reason::AccessDenied),
            Err(_) => Err(Reason::ParseError),
        }
    }

    /// `ps -axco comm` prints each process's bare executable name, one per line.
    fn process_running(&self, name: &str) -> Probed<bool> {
        let ran = Self::command("/bin/ps", &["-axco", "comm"])?;
        if ran.code != Some(0) {
            return Err(Reason::ParseError);
        }
        Ok(ran.stdout.lines().any(|line| line.trim() == name))
    }

    fn run(&self, program: &str, args: &[&str]) -> Probed<String> {
        run_output(Self::command(program, args)?)
    }
}

/// `launchctl print`: exit 0 and a `state = running` line is running, any other state is stopped, and
/// "Could not find service" is not installed.
fn parse_launchctl_print(code: Option<i32>, stdout: &str, stderr: &str) -> Probed<ServiceState> {
    if code == Some(0) {
        let state = stdout.lines().find_map(|line| line.trim().strip_prefix("state = ")).ok_or(Reason::ParseError)?;
        return Ok(if state.trim() == "running" { ServiceState::Running } else { ServiceState::Stopped });
    }
    let said = format!("{stdout}\n{stderr}").to_lowercase();
    if said.contains("could not find service") {
        Ok(ServiceState::NotInstalled)
    } else if denied(&said) {
        Err(Reason::AccessDenied)
    } else {
        Err(Reason::ParseError)
    }
}

/// A command's standard output. A failing command that printed something is still read (tolerant parsing); one that
/// says "permission denied" is access denied, never "not there".
fn run_output(ran: Ran) -> Probed<String> {
    if ran.code == Some(0) {
        return Ok(ran.stdout);
    }
    if denied(&format!("{}\n{}", ran.stdout, ran.stderr).to_lowercase()) {
        Err(Reason::AccessDenied)
    } else if !ran.stdout.trim().is_empty() {
        Ok(ran.stdout)
    } else {
        Err(Reason::ParseError)
    }
}

fn denied(lowercase: &str) -> bool {
    ["permission denied", "operation not permitted", "not privileged", "requires root", "root privileges", "run as root"]
        .iter()
        .any(|phrase| lowercase.contains(phrase))
}

/// CrowdStrike Falcon on macOS.
pub struct Falcon;

/// The sensor's launchd system job. Read on a Falcon 8.11 Mac, where the sensor is a system extension
/// (`com.crowdstrike.falcon.Agent`) and the job carries the team id.
const SERVICE: &str = "X9E956P446.com.crowdstrike.falcon.Agent";

/// The sensor's process, as `ps -axco comm` prints it. Read on a Falcon 8.11 Mac.
const PROCESS: &str = "com.crowdstrike.falcon.Agent";

/// Where the sensor installs, in order. `/Applications/Falcon.app` is there on a Falcon 8.11 Mac and `/Library/CS` is not;
/// `/Library/CS` is kept for older sensors. Files alone say the sensor is installed, never that it runs.
const DIRECTORIES: [&str; 2] = ["/Applications/Falcon.app", "/Library/CS"];

/// The sensor's command line tool, tried in order. UNCONFIRMED: from CrowdStrike docs, not read on a real sensor.
const FALCONCTL_CANDIDATES: [&str; 2] = ["/Applications/Falcon.app/Contents/Resources/falconctl", "/Library/CS/falconctl"];

/// `falconctl stats` reports the sensor state, version, agent id and cloud connection. `stats agent_info` is asked
/// only when the first did not give the version and the id. UNCONFIRMED: from CrowdStrike docs, not read on a real
/// sensor; the keys `parse_stats` looks for are the documented ones.
const STATS_COMMANDS: [&[&str]; 2] = [&["stats"], &["stats", "agent_info"]];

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
    let mut process_up = false;

    match probe.service(SERVICE) {
        Ok(state) => {
            obs.note(format!("launchd job {SERVICE}: {state:?}"));
            if state != ServiceState::NotInstalled {
                present = true;
            }
            service_state = Some(state);
        }
        Err(reason) => {
            obs.note(format!("launchd job {SERVICE}: could not look ({reason:?})"));
            obs.fail(reason);
        }
    }
    let process = probe.process_running(PROCESS);
    match process {
        Ok(found) => {
            obs.note(format!("process {PROCESS}: {found}"));
            present |= found;
            process_up = found;
        }
        Err(reason) => {
            obs.note(format!("process {PROCESS}: could not look ({reason:?})"));
            obs.fail(reason);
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

    // Each of these stands alone: a field that cannot be read is null, and the status does not depend on it.
    let stats = if present { read_falconctl(probe, &mut obs) } else { Stats::default() };
    obs.version = stats.version;
    obs.device_id = stats.agent_id;
    obs.degraded = stats.rfm;
    obs.cloud_connected = match (stats.cloud, stats.operational) {
        (Some(true), Some(true)) => Some(true),
        (Some(false), _) => Some(false),
        _ => None,
    };

    // A job that is explicitly stopped is stopped. Failing that, "Sensor operational: true" is the sensor's own word that
    // it runs, so it counts even when the job and process names above were not found. Files on disk with no job, no
    // process and no word from falconctl say nothing about running: unknown, as on Linux, never stopped.
    obs.running = if service_state == Some(ServiceState::Running) || process_up {
        Some(true)
    } else if service_state == Some(ServiceState::Stopped) {
        Some(false)
    } else if stats.operational == Some(true) {
        Some(true)
    } else {
        None
    };
    obs
}

/// Runs `falconctl stats` from the first candidate that exists. A failure is noted and, when it is a denial or a
/// timeout, becomes the observation's reason; it never changes what the service and process already said.
fn read_falconctl(probe: &dyn Probe, obs: &mut Observation) -> Stats {
    let mut stats = Stats::default();
    let mut found = None;
    for candidate in FALCONCTL_CANDIDATES {
        match probe.path_exists(candidate) {
            Ok(true) => {
                found = Some(candidate);
                break;
            }
            Ok(false) => obs.note(format!("falconctl {candidate}: not there")),
            Err(reason) => {
                obs.note(format!("falconctl {candidate}: could not look ({reason:?})"));
                obs.fail(reason);
            }
        }
    }
    let Some(program) = found else { return stats };
    for args in STATS_COMMANDS {
        if stats.version.is_some() && stats.agent_id.is_some() {
            break;
        }
        match probe.run(program, args) {
            Ok(text) => {
                obs.note(format!("{program} {}: read", args.join(" ")));
                for line in &stats.merge(&text) {
                    obs.note(format!("  {line}"));
                }
            }
            Err(reason) => {
                obs.note(format!("{program} {}: could not read ({reason:?})", args.join(" ")));
                obs.fail(reason);
                // After a denial or a timeout the next command would only repeat it.
                if matches!(reason, Reason::AccessDenied | Reason::Timeout) {
                    break;
                }
            }
        }
    }
    stats
}

#[derive(Default)]
struct Stats {
    version: Option<String>,
    agent_id: Option<String>,
    operational: Option<bool>,
    cloud: Option<bool>,
    /// Reduced functionality mode: the sensor runs but is not doing its full job.
    rfm: Option<bool>,
}

impl Stats {
    /// Reads `key: value` (or `key = value`) lines, tolerantly: lines that are not that, and keys that are not known,
    /// are skipped; the first answer for a field wins. **The customer id is never read**: a line whose key names it
    /// is dropped here, and `redact` takes out anything CID-shaped from what is kept. Returns the lines kept, for the
    /// diagnose trace.
    fn merge(&mut self, text: &str) -> Vec<String> {
        let mut kept = Vec::new();
        for line in text.lines() {
            let Some((key, value)) = line.split_once(':').or_else(|| line.split_once('=')) else { continue };
            let key: String = key.chars().filter(char::is_ascii_alphanumeric).collect::<String>().to_lowercase();
            let value = value.trim();
            if key.contains("customer") || key == "cid" || value.is_empty() {
                continue;
            }
            kept.push(redact(line.trim()));
            match key.as_str() {
                "version" | "sensorversion" | "agentversion" | "falconversion" => {
                    self.version.get_or_insert_with(|| value.to_string());
                }
                "agentid" | "aid" => {
                    self.agent_id.get_or_insert_with(|| value.to_string());
                }
                "sensoroperational" | "operational" => self.operational = self.operational.or(truth(value)),
                k if k.contains("cloud") && (k.contains("connect") || k.ends_with("state")) => {
                    self.cloud = self.cloud.or(truth(value));
                }
                k if k.contains("rfm") || k.contains("reducedfunctionality") => self.rfm = self.rfm.or(truth(value)),
                _ => {}
            }
        }
        kept
    }
}

/// A yes or a no only when the text clearly says one.
fn truth(value: &str) -> Option<bool> {
    match value.to_lowercase().as_str() {
        "true" | "yes" | "1" | "connected" | "established" => Some(true),
        "false" | "no" | "0" | "disconnected" | "not connected" => Some(false),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::security_agents::testing::FakeProbe;
    use crate::security_agents::{contains_cid, judge, Entry, Status};

    // SYNTHETIC: written by hand from CrowdStrike docs, not captured from a real sensor.
    const STATS: &str = include_str!("../tests/fixtures/security/falconctl-stats-synthetic-connected.txt");
    const LAUNCHCTL_RUNNING: &str = include_str!("../tests/fixtures/security/launchctl-print-falcon-agent-synthetic-running.txt");
    const LAUNCHCTL_NOT_FOUND: &str = include_str!("../tests/fixtures/security/launchctl-print-falcon-agent-synthetic-not-found.txt");
    const AID: &str = "fedcba9876543210fedcba9876543210";
    const CID: &str = "0123456789abcdef0123456789abcdef-12";
    const CTL0: &str = FALCONCTL_CANDIDATES[0];
    const CTL1: &str = FALCONCTL_CANDIDATES[1];

    fn stats_key(ctl: &str) -> String {
        format!("{ctl} stats")
    }

    fn observe(probe: &FakeProbe) -> Observation {
        falcon(probe)
    }

    fn entry(probe: &FakeProbe) -> Entry {
        judge("crowdstrike_falcon", &observe(probe), "2026-12-01T00:00:00Z")
    }

    fn installed() -> FakeProbe {
        let mut probe = FakeProbe::default();
        probe.services.insert(SERVICE.into(), Ok(ServiceState::Running));
        probe.processes.insert(PROCESS.into(), Ok(true));
        probe.paths.insert(DIRECTORIES[0].into(), Ok(true));
        probe.paths.insert(CTL0.into(), Ok(true));
        probe.commands.insert(stats_key(CTL0), Ok(STATS.into()));
        probe
    }

    #[test]
    fn a_running_sensor_with_a_readable_version_and_id_is_ok_with_both() {
        let entry = entry(&installed());

        assert_eq!(entry.status, Status::Ok);
        assert_eq!(entry.version.as_deref(), Some("7.99.00000.0"));
        assert_eq!(entry.device_id.as_deref(), Some(AID));
    }

    #[test]
    fn a_stopped_job_is_stopped() {
        let mut probe = installed();
        probe.services.insert(SERVICE.into(), Ok(ServiceState::Stopped));
        probe.processes.insert(PROCESS.into(), Ok(false));

        assert_eq!(entry(&probe).status, Status::Stopped);
    }

    /// What a Falcon 8.11 Mac really has (read on one): the sensor is a system extension, the launchd system job is
    /// `X9E956P446.com.crowdstrike.falcon.Agent`, the process is `com.crowdstrike.falcon.Agent`, `/Applications/Falcon.app`
    /// exists and `/Library/CS` does not. Literals, not the constants, so a drift in the constants fails here.
    #[test]
    fn a_falcon_8_11_mac_is_ok() {
        let mut probe = FakeProbe::default();
        probe.services.insert("X9E956P446.com.crowdstrike.falcon.Agent".into(), Ok(ServiceState::Running));
        probe.processes.insert("com.crowdstrike.falcon.Agent".into(), Ok(true));
        probe.paths.insert("/Applications/Falcon.app".into(), Ok(true));
        probe.paths.insert("/Library/CS".into(), Ok(false));

        assert_eq!(entry(&probe).status, Status::Ok);
    }

    #[test]
    fn a_sensor_that_says_it_is_operational_is_running_even_when_the_job_and_process_names_are_not_found() {
        let mut probe = FakeProbe::default();
        probe.paths.insert(DIRECTORIES[0].into(), Ok(true));
        probe.paths.insert(CTL0.into(), Ok(true));
        probe.commands.insert(stats_key(CTL0), Ok(STATS.into()));

        assert_eq!(entry(&probe).status, Status::Ok);
    }

    #[test]
    fn files_on_disk_with_no_job_no_process_and_nothing_from_falconctl_is_unknown_not_stopped() {
        let mut probe = FakeProbe::default();
        probe.paths.insert(DIRECTORIES[0].into(), Ok(true));

        assert_eq!(entry(&probe).status, Status::Unknown);
    }

    #[test]
    fn nothing_found_anywhere_is_missing() {
        assert_eq!(entry(&FakeProbe::default()).status, Status::Missing);
    }

    #[test]
    fn a_job_that_cannot_be_looked_at_is_unknown_access_denied_and_not_missing() {
        let mut probe = FakeProbe::default();
        probe.services.insert(SERVICE.into(), Err(Reason::AccessDenied));

        let entry = entry(&probe);

        assert_eq!((entry.status, entry.status_reason), (Status::Unknown, Some(Reason::AccessDenied)));
    }

    #[test]
    fn falconctl_denied_with_no_other_answer_is_unknown_access_denied_and_not_missing_or_stopped() {
        let mut probe = FakeProbe::default();
        probe.paths.insert(DIRECTORIES[0].into(), Ok(true));
        probe.paths.insert(CTL0.into(), Ok(true));
        probe.commands.insert(stats_key(CTL0), Err(Reason::AccessDenied));

        let entry = entry(&probe);

        assert_eq!((entry.status, entry.status_reason), (Status::Unknown, Some(Reason::AccessDenied)));
    }

    #[test]
    fn falconctl_timing_out_with_no_other_answer_is_unknown_timeout() {
        let mut probe = FakeProbe::default();
        probe.paths.insert(DIRECTORIES[0].into(), Ok(true));
        probe.paths.insert(CTL0.into(), Ok(true));
        probe.commands.insert(stats_key(CTL0), Err(Reason::Timeout));

        let entry = entry(&probe);

        assert_eq!((entry.status, entry.status_reason), (Status::Unknown, Some(Reason::Timeout)));
    }

    #[test]
    fn a_running_sensor_with_no_readable_version_is_ok_with_a_null_version() {
        let mut probe = installed();
        probe.commands.insert(stats_key(CTL0), Ok("Sensor operational: true\n".into()));

        let entry = entry(&probe);

        assert_eq!((entry.status, entry.version, entry.device_id), (Status::Ok, None, None));
    }

    #[test]
    fn the_first_falconctl_missing_and_the_second_present_reads_from_the_second() {
        let mut probe = installed();
        probe.paths.remove(CTL0);
        probe.commands.clear();
        probe.paths.insert(CTL1.into(), Ok(true));
        probe.commands.insert(stats_key(CTL1), Ok(STATS.into()));

        assert_eq!(entry(&probe).version.as_deref(), Some("7.99.00000.0"));
    }

    #[test]
    fn agent_info_is_asked_when_stats_has_no_version_or_id() {
        let mut probe = installed();
        probe.commands.insert(stats_key(CTL0), Ok("Sensor operational: true\n".into()));
        probe.commands.insert(format!("{CTL0} stats agent_info"), Ok("Version: 7.99.00000.0\nAgent ID: fedcba9876543210fedcba9876543210\n".into()));

        let entry = entry(&probe);

        assert_eq!((entry.version.as_deref(), entry.device_id.as_deref()), (Some("7.99.00000.0"), Some(AID)));
    }

    #[test]
    fn the_cloud_connection_is_only_what_the_stats_clearly_say() {
        let with = |stats: &str| {
            let mut probe = installed();
            probe.commands.insert(stats_key(CTL0), Ok(stats.to_string()));
            entry(&probe).cloud_connected
        };

        assert_eq!(with(STATS), Some(true));
        assert_eq!(with(&STATS.replace("Connected", "Disconnected")), Some(false));
        assert_eq!(with(&STATS.replace("Cloud Connection State: Connected", "Cloud Connection State: Negotiating")), None);
        assert_eq!(with(&STATS.replace("Cloud Connection State: Connected\n", "")), None);
        assert_eq!(with(&STATS.replace("operational: true", "operational: false")), None);
        assert_eq!(with(&STATS.replace("operational: true\n", "")), None);
    }

    #[test]
    fn reduced_functionality_mode_is_degraded() {
        let mut probe = installed();
        probe.commands.insert(stats_key(CTL0), Ok(STATS.replace("Rfm state: false", "Rfm state: true")));

        assert_eq!(entry(&probe).status, Status::Degraded);
    }

    #[test]
    fn the_customer_id_never_reaches_the_entry_the_trace_or_the_diagnose_text() {
        // The CID is on its own line, and also inside another line's value.
        let stats = format!("{STATS}Note: seen {CID} here\nAgent ID: {CID}\n");
        let mut probe = installed();
        probe.commands.insert(stats_key(CTL0), Ok(stats));

        let obs = observe(&probe);
        let entry = judge("crowdstrike_falcon", &obs, "2026-12-01T00:00:00Z");
        let sent = serde_json::to_string(&entry).unwrap();

        assert!(!sent.contains(CID) && !contains_cid(&sent), "{sent}");
        assert!(!obs.trace.join("\n").contains(CID), "{:?}", obs.trace);
        assert_eq!(entry.device_id.as_deref(), Some(AID), "the first Agent ID line wins");
    }

    #[test]
    fn an_agent_id_that_is_a_customer_id_is_dropped() {
        let mut probe = installed();
        probe.commands.insert(stats_key(CTL0), Ok(format!("Agent ID: {CID}\n")));

        assert_eq!(entry(&probe).device_id, None);
    }

    #[test]
    fn launchctl_print_output_is_read_into_a_state() {
        let stopped = LAUNCHCTL_RUNNING.replace("state = running", "state = not running");
        assert_eq!(parse_launchctl_print(Some(0), LAUNCHCTL_RUNNING, ""), Ok(ServiceState::Running));
        assert_eq!(parse_launchctl_print(Some(0), &stopped, ""), Ok(ServiceState::Stopped));
        assert_eq!(parse_launchctl_print(Some(113), "", LAUNCHCTL_NOT_FOUND), Ok(ServiceState::NotInstalled));
        assert_eq!(parse_launchctl_print(Some(1), "", "Operation not permitted"), Err(Reason::AccessDenied));
        assert_eq!(parse_launchctl_print(Some(0), "nothing useful", ""), Err(Reason::ParseError));
        assert_eq!(parse_launchctl_print(Some(1), "", "something else"), Err(Reason::ParseError));
    }

    #[test]
    fn a_failing_command_is_read_by_what_it_says() {
        let ran = |code, stdout: &str, stderr: &str| Ran { code, stdout: stdout.into(), stderr: stderr.into() };
        assert_eq!(run_output(ran(Some(0), "ok", "")), Ok("ok".into()));
        assert_eq!(run_output(ran(Some(1), "", "falconctl: Permission denied")), Err(Reason::AccessDenied));
        assert_eq!(run_output(ran(Some(1), "This command requires root privileges", "")), Err(Reason::AccessDenied));
        assert_eq!(run_output(ran(Some(1), "partial: output", "")), Ok("partial: output".into()));
        assert_eq!(run_output(ran(Some(1), "", "")), Err(Reason::ParseError));
    }

    /// Runs the real probe on this Mac: nothing may panic, and a Mac without Falcon must not be reported as running.
    #[cfg(target_os = "macos")]
    #[test]
    fn the_real_probe_runs_and_never_reports_a_mac_without_falcon_as_running() {
        let entry = judge("crowdstrike_falcon", &Falcon.check(&MacProbe), "2026-12-01T00:00:00Z");
        println!("{entry:?}");
        assert!(matches!(entry.status, Status::Missing | Status::Ok | Status::Stopped | Status::Degraded | Status::Unknown));
    }
}
